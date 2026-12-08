using System.Buffers.Binary;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace Vela.Application.Upload;

public sealed record LanPrinter(string Name, string Host, string? Model, string? SerialNumber, string Source);

/// <summary>Finds printers on the local network, read only: mDNS <c>_snapmaker._tcp.local</c> first, then, when nothing answered,
/// a sweep of the local /24 for Moonraker on port 7125 confirmed by <c>/server/info</c>. Results arrive through <c>found</c> as
/// they come (any thread).</summary>
public static class LanPrinterDiscovery
{
    public const string Service = "_snapmaker._tcp.local";
    private static readonly IPAddress Group = IPAddress.Parse("224.0.0.251");
    private const int MdnsPort = 5353;

    public static async Task<IReadOnlyList<LanPrinter>> FindAsync(Action<LanPrinter>? found, CancellationToken ct)
    {
        var seen = new List<LanPrinter>();
        void Report(LanPrinter p)
        {
            lock (seen)
            {
                if (seen.Exists(x => x.Host == p.Host || (p.SerialNumber is { Length: > 0 } sn && x.SerialNumber == sn))) return;
                seen.Add(p);
            }
            found?.Invoke(p);
        }
        await MdnsAsync(Report, TimeSpan.FromSeconds(4), ct).ConfigureAwait(false);
        bool none;
        lock (seen) none = seen.Count == 0;
        if (none && !ct.IsCancellationRequested) await SweepAsync(Report, ct).ConfigureAwait(false);
        lock (seen) return seen.OrderBy(p => p.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }

    internal static IReadOnlyList<(IPAddress Address, IPAddress Mask)> LocalNetworks()
    {
        var list = new List<(IPAddress, IPAddress)>();
        foreach (var nic in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (nic.OperationalStatus != OperationalStatus.Up || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel) continue;
            foreach (var u in nic.GetIPProperties().UnicastAddresses)
                if (u.Address.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(u.Address) && !u.Address.ToString().StartsWith("169.254.", StringComparison.Ordinal))
                    list.Add((u.Address, u.IPv4Mask));
        }
        return list;
    }

    private static async Task MdnsAsync(Action<LanPrinter> report, TimeSpan duration, CancellationToken ct)
    {
        var sockets = new List<Socket>();
        try
        {
            var listener = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                listener.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                listener.Bind(new IPEndPoint(IPAddress.Any, MdnsPort));
                foreach (var (address, _) in LocalNetworks())
                    try { listener.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, new MulticastOption(Group, address)); } catch (SocketException) { }
                sockets.Add(listener);
            }
            catch (SocketException ex) { listener.Dispose(); Diagnostics.AppLog.Info("lan-find", "mDNS port 5353 not available: " + ex.Message); }
            var senders = new List<Socket>();
            foreach (var (address, _) in LocalNetworks())
            {
                var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                try
                {
                    s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes());
                    s.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 255);
                    s.Bind(new IPEndPoint(address, 0));
                    senders.Add(s); sockets.Add(s);
                }
                catch (SocketException) { s.Dispose(); }
            }
            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stop.CancelAfter(duration);
            var records = new MdnsRecords();
            var receivers = sockets.Select(s => ReceiveAsync(s, records, report, stop.Token)).ToArray();
            var query = Query();
            for (var round = 0; round < 3 && !stop.IsCancellationRequested; round++)
            {
                foreach (var s in senders)
                    try { await s.SendToAsync(query, SocketFlags.None, new IPEndPoint(Group, MdnsPort), stop.Token).ConfigureAwait(false); } catch (SocketException) { }
                try { await Task.Delay(1000, stop.Token).ConfigureAwait(false); } catch (OperationCanceledException) { }
            }
            await Task.WhenAll(receivers).ConfigureAwait(false);
        }
        catch (OperationCanceledException) { }
        finally { foreach (var s in sockets) s.Dispose(); }
    }

    private static async Task ReceiveAsync(Socket socket, MdnsRecords records, Action<LanPrinter> report, CancellationToken ct)
    {
        var buffer = new byte[9000];
        while (!ct.IsCancellationRequested)
        {
            int n;
            try { n = (await socket.ReceiveFromAsync(buffer, SocketFlags.None, new IPEndPoint(IPAddress.Any, 0), ct).ConfigureAwait(false)).ReceivedBytes; }
            catch (OperationCanceledException) { return; }
            catch (SocketException) { return; }
            catch (ObjectDisposedException) { return; }
            IReadOnlyList<LanPrinter> resolved;
            lock (records) resolved = records.Add(buffer.AsSpan(0, n));
            foreach (var p in resolved) report(p);
        }
    }

    internal static byte[] Query()
    {
        var m = new List<byte> { 0, 0, 0, 0, 0, 1, 0, 0, 0, 0, 0, 0 };
        WriteName(m, Service);
        m.AddRange([0, 12, 0x80, 1]);
        return m.ToArray();
    }

    internal static IReadOnlyList<LanPrinter> ParseResponse(ReadOnlySpan<byte> message) => new MdnsRecords().Add(message);

    /// <summary>mDNS records collected over a scan: an instance's SRV, TXT and its target's A record may arrive in separate messages.
    /// <see cref="Add"/> returns the printers that became complete. A record whose data does not fit its declared length is dropped;
    /// a malformed message adds nothing more.</summary>
    internal sealed class MdnsRecords
    {
        private readonly HashSet<string> instances = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> targets = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, Dictionary<string, string>> texts = new(StringComparer.OrdinalIgnoreCase);
        private readonly Dictionary<string, string> addresses = new(StringComparer.OrdinalIgnoreCase);
        private readonly HashSet<string> reported = new(StringComparer.OrdinalIgnoreCase);

        public IReadOnlyList<LanPrinter> Add(ReadOnlySpan<byte> message)
        {
            try { Read(message); }
            catch (Exception ex) when (ex is ArgumentOutOfRangeException or IndexOutOfRangeException or FormatException or ArgumentException) { }
            var result = new List<LanPrinter>();
            foreach (var instance in instances)
            {
                if (reported.Contains(instance)) continue;
                texts.TryGetValue(instance, out var txt);
                txt ??= [];
                targets.TryGetValue(instance, out var target);
                string? host = target is not null && addresses.TryGetValue(target, out var a) ? a : null;
                if (host is null && txt.TryGetValue("ip", out var ip) && IPAddress.TryParse(ip, out var parsed) && parsed.AddressFamily == AddressFamily.InterNetwork) host = parsed.ToString();
                if (host is null) continue;
                reported.Add(instance);
                var hostName = target is { Length: > 0 } ? target.Replace(".local", "", StringComparison.OrdinalIgnoreCase) : null;
                var shown = txt.TryGetValue("device_name", out var device) && device.Length > 0 ? device
                    : hostName is { Length: > 0 } ? hostName : instance[..^(Service.Length + 1)];
                result.Add(new LanPrinter(shown, host, txt.GetValueOrDefault("machine_type"), txt.GetValueOrDefault("sn"), "mDNS"));
            }
            return result;
        }

        private void Read(ReadOnlySpan<byte> message)
        {
            if (message.Length < 12 || (message[2] & 0x80) == 0) return;
            int qd = BinaryPrimitives.ReadUInt16BigEndian(message[4..]), an = BinaryPrimitives.ReadUInt16BigEndian(message[6..]);
            int ns = BinaryPrimitives.ReadUInt16BigEndian(message[8..]), ar = BinaryPrimitives.ReadUInt16BigEndian(message[10..]);
            var at = 12;
            for (var i = 0; i < qd; i++) { ReadName(message, ref at); at += 4; }
            for (var i = 0; i < an + ns + ar; i++)
            {
                var name = ReadName(message, ref at);
                if (at + 10 > message.Length) return;
                int type = BinaryPrimitives.ReadUInt16BigEndian(message[at..]);
                int length = BinaryPrimitives.ReadUInt16BigEndian(message[(at + 8)..]);
                var data = at + 10;
                var end = data + length;
                if (end > message.Length) return;
                switch (type)
                {
                    case 12 when name.Equals(Service, StringComparison.OrdinalIgnoreCase):
                    {
                        var p = data;
                        var instance = ReadName(message, ref p);
                        if (p == end && instance.EndsWith("." + Service, StringComparison.OrdinalIgnoreCase)) instances.Add(instance);
                        break;
                    }
                    case 33 when length >= 7:
                    {
                        var t = data + 6;
                        var target = ReadName(message, ref t);
                        if (t == end) { targets[name] = target; Note(name); }
                        break;
                    }
                    case 16:
                    {
                        var kv = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        var ok = true;
                        for (var q = data; q < end;)
                        {
                            int len = message[q++];
                            if (q + len > end) { ok = false; break; }
                            var entry = Encoding.UTF8.GetString(message.Slice(q, len));
                            q += len;
                            var eq = entry.IndexOf('=');
                            if (eq > 0) kv[entry[..eq]] = entry[(eq + 1)..];
                        }
                        if (ok) { texts[name] = kv; Note(name); }
                        break;
                    }
                    case 1 when length == 4:
                        addresses[name] = new IPAddress(message.Slice(data, 4)).ToString(); break;
                }
                at = end;
            }
        }

        private void Note(string name)
        {
            if (name.EndsWith("." + Service, StringComparison.OrdinalIgnoreCase)) instances.Add(name);
        }
    }

    private static async Task SweepAsync(Action<LanPrinter> report, CancellationToken ct)
    {
        var candidates = new List<IPAddress>();
        foreach (var (address, _) in LocalNetworks())
        {
            var b = address.GetAddressBytes();
            for (var last = 1; last < 255; last++)
            {
                if (last == b[3]) continue;
                candidates.Add(new IPAddress([b[0], b[1], b[2], (byte)last]));
            }
        }
        using var http = new HttpClient(new SocketsHttpHandler { AllowAutoRedirect = false, UseCookies = false, ConnectTimeout = TimeSpan.FromSeconds(1) }) { Timeout = TimeSpan.FromSeconds(3) };
        using var gate = new SemaphoreSlim(64);
        await Task.WhenAll(candidates.Distinct().Select(async ip =>
        {
            await gate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!await PortOpenAsync(ip, PrinterAddress.DefaultPort, ct).ConfigureAwait(false)) return;
                var info = await GetJsonAsync(http, "http://" + ip + ":" + PrinterAddress.DefaultPort + "/server/info", ct).ConfigureAwait(false);
                if (info is not { } server || !(server.TryGetProperty("moonraker_version", out _) || server.TryGetProperty("klippy_state", out _))) return;
                var printer = await GetJsonAsync(http, "http://" + ip + ":" + PrinterAddress.DefaultPort + "/printer/info", ct).ConfigureAwait(false);
                var name = printer is { } p && p.TryGetProperty("hostname", out var h) && h.ValueKind == JsonValueKind.String && h.GetString() is { Length: > 0 } hn ? hn : ip.ToString();
                report(new LanPrinter(name, ip.ToString(), null, null, "Moonraker"));
            }
            catch (OperationCanceledException) { }
            finally { gate.Release(); }
        })).ConfigureAwait(false);
    }

    private static async Task<bool> PortOpenAsync(IPAddress ip, int port, CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(300);
        try { await socket.ConnectAsync(new IPEndPoint(ip, port), timeout.Token).ConfigureAwait(false); return true; }
        catch (Exception ex) when (ex is SocketException or OperationCanceledException) { return false; }
    }

    private static async Task<JsonElement?> GetJsonAsync(HttpClient http, string url, CancellationToken ct)
    {
        try
        {
            using var response = await http.GetAsync(url, ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            using var json = JsonDocument.Parse(await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false));
            return json.RootElement.ValueKind == JsonValueKind.Object && json.RootElement.TryGetProperty("result", out var r) && r.ValueKind == JsonValueKind.Object ? r.Clone() : null;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or JsonException) { return null; }
    }

    private static void WriteName(List<byte> m, string name)
    {
        foreach (var label in name.Split('.', StringSplitOptions.RemoveEmptyEntries))
        {
            var bytes = Encoding.UTF8.GetBytes(label);
            m.Add((byte)bytes.Length); m.AddRange(bytes);
        }
        m.Add(0);
    }

    private static string ReadName(ReadOnlySpan<byte> message, ref int at)
    {
        var labels = new List<string>();
        var position = at;
        var jumped = false;
        for (var hops = 0; hops < 64; hops++)
        {
            int len = message[position];
            if (len == 0) { if (!jumped) at = position + 1; return string.Join('.', labels); }
            if ((len & 0xC0) == 0xC0)
            {
                var pointer = ((len & 0x3F) << 8) | message[position + 1];
                if (!jumped) at = position + 2;
                jumped = true;
                position = pointer;
                continue;
            }
            labels.Add(Encoding.UTF8.GetString(message.Slice(position + 1, len)));
            position += len + 1;
        }
        throw new FormatException("DNS name loop");
    }
}
