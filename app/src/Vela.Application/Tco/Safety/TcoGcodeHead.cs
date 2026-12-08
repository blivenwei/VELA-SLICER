using System.Text;
using Vela.Contracts.TcoHeaderCandidate;

namespace Vela.Application.Tco.Safety;

/// <summary>The two TCO lines of a G-code file's leading comment block, verbatim (trailing padding trimmed).</summary>
public sealed record TcoGcodeHead(string? SwitchLine, string? HeaderLine)
{
    public const string HeaderPrefix = "; TCO_HEADER ";

    /// <summary>Scans the leading comment/blank block within the same byte budget as TcoHeaderFileReader; never reads the G-code body.</summary>
    public static async Task<TcoGcodeHead> ReadAsync(string path, CancellationToken ct)
    {
        var buffer = new byte[TcoHeaderFileReader.MaximumHeaderBlockBytes];
        int read = 0;
        await using (var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 65536, FileOptions.Asynchronous | FileOptions.SequentialScan))
            while (read < buffer.Length)
            {
                int n = await file.ReadAsync(buffer.AsMemory(read), ct).ConfigureAwait(false);
                if (n == 0) break;
                read += n;
            }
        return Scan(buffer.AsSpan(0, read));
    }

    public static TcoGcodeHead Scan(ReadOnlySpan<byte> data)
    {
        if (data.StartsWith(new byte[] { 0xef, 0xbb, 0xbf })) data = data[3..];
        string? switches = null, header = null;
        while (!data.IsEmpty)
        {
            int nl = data.IndexOf((byte)'\n');
            if (nl < 0) break; // a truncated last line is not trusted
            var line = data[..nl];
            if (line.Length > 0 && line[^1] == '\r') line = line[..^1];
            if (line.Trim(" \t"u8).Length != 0 && !line.StartsWith(";"u8)) break;
            string text = Encoding.UTF8.GetString(line);
            if (switches is null && text.StartsWith(TcoSwitchLine.LinePrefix, StringComparison.Ordinal)) switches = text.TrimEnd();
            else if (header is null && text.StartsWith(HeaderPrefix, StringComparison.Ordinal)) header = text.TrimEnd();
            data = data[(nl + 1)..];
        }
        return new(switches, header);
    }
}
