using System.Collections.Immutable;
using System.Net;
using Vela.Application.Upload;

namespace Vela.Application.Device.Camera;

/// <summary>Mjpeg / Snapshot: a Moonraker [webcam]. SnapmakerMonitor: the U1's own camera service (camera.start_monitor over the
/// Moonraker websocket, JPEG polled from /server/files/camera/ as Snapmaker Orca does).</summary>
public enum CameraMode { Mjpeg, Snapshot, SnapmakerMonitor }

public enum CameraNote
{
    None,
    /// <summary>Moonraker lists no webcam: the nginx default /webcam/ of the U1 image (Fluidd defaults) is tried.</summary>
    DefaultUrls,
    /// <summary>Moonraker lists no webcam: the Snapmaker camera monitor is used (Snapmaker Orca's way).</summary>
    SnapmakerMonitor,
    AdaptiveSnapshots,
    /// <summary>WebRTC / HLS / IP camera / iframe services are not decoded natively; snapshots are shown.</summary>
    UnsupportedServiceSnapshots,
    /// <summary>The camera is on another host; the page only talks to the printer.</summary>
    OtherHost,
    NoUrl,
    Disabled,
}

/// <summary>Resolved camera URLs for one printer. Only the printer's own host is ever contacted: relative URLs resolve against its
/// web server (port 80 when the address is Moonraker's 7125), loopback hosts in absolute URLs count as the printer, any other host
/// is refused.</summary>
public sealed record CameraEndpoint(string Name, CameraMode Mode, Uri? StreamUri, Uri? SnapshotUri, CameraNote Note, string? Service,
    bool FlipHorizontal = false, bool FlipVertical = false, int Rotation = 0)
{
    public PrinterAddress? Printer { get; init; }
    public const string MonitorFilesPrefix = "/server/files/camera/";
    public const string DefaultStreamPath = "/webcam/?action=stream", DefaultSnapshotPath = "/webcam/?action=snapshot";

    public bool IsUsable => Mode == CameraMode.SnapmakerMonitor ? Printer is not null : (Mode == CameraMode.Mjpeg ? StreamUri : SnapshotUri) is not null;

    /// <summary>Picks the first enabled camera. An empty list (the U1 lists none) means the Snapmaker camera monitor; a printer without
    /// it falls back to <see cref="DefaultFor"/>.</summary>
    public static CameraEndpoint Resolve(PrinterAddress printer, ImmutableArray<WebcamInfo> webcams)
    {
        ArgumentNullException.ThrowIfNull(printer);
        if (webcams.IsDefaultOrEmpty)
            return new("Snapmaker", CameraMode.SnapmakerMonitor, null, null, CameraNote.SnapmakerMonitor, "snapmaker-monitor") { Printer = printer };
        var cam = webcams.FirstOrDefault(w => w.Enabled);
        if (cam is null) return new(webcams[0].Name, CameraMode.Snapshot, null, null, CameraNote.Disabled, webcams[0].Service);
        Uri? stream = cam.StreamUrl is { } s ? Url(printer, s) : null, snapshot = cam.SnapshotUrl is { } p ? Url(printer, p) : null;
        bool foreign = (cam.StreamUrl is not null && stream is null) || (cam.SnapshotUrl is not null && snapshot is null);
        var service = cam.Service.ToLowerInvariant();
        CameraMode mode;
        var note = CameraNote.None;
        if (service is "mjpegstreamer" or "uv4l-mjpeg") mode = CameraMode.Mjpeg;
        else
        {
            mode = CameraMode.Snapshot;
            note = service == "mjpegstreamer-adaptive" ? CameraNote.AdaptiveSnapshots : CameraNote.UnsupportedServiceSnapshots;
        }
        if (mode == CameraMode.Mjpeg && stream is null && snapshot is not null) mode = CameraMode.Snapshot;
        if ((mode == CameraMode.Mjpeg ? stream : snapshot) is null) note = foreign ? CameraNote.OtherHost : CameraNote.NoUrl;
        return new(cam.Name, mode, stream, snapshot, note, cam.Service, cam.FlipHorizontal, cam.FlipVertical, cam.Rotation);
    }

    public static CameraEndpoint DefaultFor(PrinterAddress printer) =>
        new("webcam", CameraMode.Mjpeg, Url(printer, DefaultStreamPath), Url(printer, DefaultSnapshotPath), CameraNote.DefaultUrls, null) { Printer = printer };

    /// <summary>Frame URL of a camera.start_monitor answer, only below <see cref="MonitorFilesPrefix"/> on the printer host; null
    /// otherwise.</summary>
    public static Uri? MonitorFrameUrl(PrinterAddress printer, string? url)
    {
        if (url is not { Length: > 1 } || url[0] != '/' || url.Contains("..", StringComparison.Ordinal) || url.Contains('\\') || url.Contains("//", StringComparison.Ordinal)) return null;
        var uri = Url(printer, "/server" + url);
        return uri is not null && uri.AbsolutePath.StartsWith(MonitorFilesPrefix, StringComparison.Ordinal) && uri.Query.Length == 0 ? uri : null;
    }

    public static Uri? Url(PrinterAddress printer, string url)
    {
        if (string.IsNullOrWhiteSpace(url) || url.Length > 2048) return null;
        var web = printer.Port == PrinterAddress.DefaultPort ? new UriBuilder(Uri.UriSchemeHttp, printer.Host, 80, "/").Uri : printer.BaseUri;
        if (!Uri.TryCreate(url.Trim(), UriKind.RelativeOrAbsolute, out var parsed)) return null;
        if (!parsed.IsAbsoluteUri)
        {
            if (url.StartsWith("//", StringComparison.Ordinal)) return null;
            return Uri.TryCreate(web, parsed, out var joined) ? joined : null;
        }
        if (parsed.Scheme != Uri.UriSchemeHttp && parsed.Scheme != Uri.UriSchemeHttps || parsed.UserInfo.Length != 0) return null;
        if (parsed.IsLoopback || IPAddress.TryParse(parsed.Host, out var ip) && IPAddress.IsLoopback(ip))
            return new UriBuilder(parsed) { Host = printer.Host }.Uri;
        return string.Equals(parsed.Host, printer.Host, StringComparison.OrdinalIgnoreCase) ? parsed : null;
    }
}
