using System.Text;

namespace Vela.Application.Device.Camera;

/// <summary>Incremental parser for an MJPEG multipart/x-mixed-replace body. A part's Content-Length is used when present, otherwise
/// the next boundary ends the part. Frames that do not start with SOI or end with EOI, or exceed the size cap, are skipped and
/// counted in <see cref="SkippedFrames"/>. Without a boundary frames are cut at SOI/EOI.</summary>
public sealed class MjpegStreamParser
{
    public const int DefaultMaximumFrameBytes = 8 * 1024 * 1024;
    private const int MaximumHeaderBytes = 16 * 1024;
    private enum Stage { Boundary, Headers, Body }
    private readonly byte[]? boundary;
    private readonly int maximumFrameBytes;
    private byte[] buffer = new byte[64 * 1024];
    private int count;
    private Stage stage = Stage.Boundary;
    private int contentLength = -1;

    public int SkippedFrames { get; private set; }
    public long Frames { get; private set; }

    /// <param name="boundary">Boundary from the Content-Type (with or without leading "--"); null = SOI/EOI scanning.</param>
    public MjpegStreamParser(string? boundary, int maximumFrameBytes = DefaultMaximumFrameBytes)
    {
        if (maximumFrameBytes < 1024) throw new ArgumentOutOfRangeException(nameof(maximumFrameBytes));
        this.maximumFrameBytes = maximumFrameBytes;
        if (!string.IsNullOrEmpty(boundary))
            // RFC 2046: the delimiter is "--" + boundary. Some servers declare the boundary with the dashes already;
            // searching for the declared text then matches both "--b" and "----b".
            this.boundary = Encoding.ASCII.GetBytes(boundary.StartsWith("--", StringComparison.Ordinal) ? boundary : "--" + boundary);
    }

    public static string? BoundaryFromContentType(string? contentType)
    {
        if (contentType is null || !contentType.TrimStart().StartsWith("multipart/", StringComparison.OrdinalIgnoreCase)) return null;
        foreach (var part in contentType.Split(';').Skip(1))
        {
            var kv = part.Trim();
            if (!kv.StartsWith("boundary=", StringComparison.OrdinalIgnoreCase)) continue;
            var value = kv["boundary=".Length..].Trim();
            if (value.Length >= 2 && value[0] == '"' && value[^1] == '"') value = value[1..^1];
            return value.Length is > 0 and <= 200 ? value : null;
        }
        return null;
    }

    public void Append(ReadOnlySpan<byte> data, List<byte[]> frames)
    {
        while (data.Length > 0)
        {
            int take = Math.Min(data.Length, maximumFrameBytes + MaximumHeaderBytes);
            Ensure(count + take);
            data[..take].CopyTo(buffer.AsSpan(count));
            count += take;
            data = data[take..];
            if (boundary is null) ScanMarkers(frames); else ScanParts(frames);
        }
    }

    private void ScanParts(List<byte[]> frames)
    {
        while (true)
        {
            var span = buffer.AsSpan(0, count);
            switch (stage)
            {
                case Stage.Boundary:
                {
                    int at = span.IndexOf(boundary);
                    if (at < 0) { Keep(boundary!.Length - 1); return; }
                    int eol = span[(at + boundary!.Length)..].IndexOf((byte)'\n');
                    if (eol < 0) { Consume(at); return; }
                    Consume(at + boundary.Length + eol + 1);
                    stage = Stage.Headers; contentLength = -1;
                    break;
                }
                case Stage.Headers:
                {
                    if (span.Length >= 2 && span[0] == 0xFF && span[1] == 0xD8) { stage = Stage.Body; break; } // part without headers
                    int end = HeaderEnd(span, out int skip);
                    if (end < 0)
                    {
                        if (count > MaximumHeaderBytes) { SkippedFrames++; stage = Stage.Boundary; Consume(count); }
                        return;
                    }
                    contentLength = ContentLength(span[..end]);
                    Consume(end + skip);
                    stage = Stage.Body;
                    if (contentLength > maximumFrameBytes) { SkippedFrames++; stage = Stage.Boundary; }
                    break;
                }
                case Stage.Body:
                {
                    if (contentLength >= 0)
                    {
                        if (count < contentLength) return;
                        Emit(span[..contentLength], frames);
                        Consume(contentLength);
                        stage = Stage.Boundary;
                        break;
                    }
                    int next = span.IndexOf(boundary);
                    if (next < 0)
                    {
                        if (count > maximumFrameBytes) { SkippedFrames++; stage = Stage.Boundary; Keep(boundary!.Length - 1); }
                        return;
                    }
                    Emit(TrimLineEnd(span[..next]), frames);
                    Consume(next);
                    stage = Stage.Boundary;
                    break;
                }
            }
        }
    }

    private void ScanMarkers(List<byte[]> frames)
    {
        while (true)
        {
            var span = buffer.AsSpan(0, count);
            int start = span.IndexOf([(byte)0xFF, (byte)0xD8, (byte)0xFF]);
            if (start < 0) { Keep(2); return; }
            int end = span[(start + 2)..].IndexOf([(byte)0xFF, (byte)0xD9]);
            if (end < 0)
            {
                if (count - start > maximumFrameBytes) { SkippedFrames++; Consume(count); return; }
                Consume(start);
                return;
            }
            int length = end + 4;
            Emit(span.Slice(start, length), frames);
            Consume(start + length);
        }
    }

    private void Emit(ReadOnlySpan<byte> frame, List<byte[]> frames)
    {
        if (frame.Length < 4 || frame.Length > maximumFrameBytes || frame[0] != 0xFF || frame[1] != 0xD8 || frame[^2] != 0xFF || frame[^1] != 0xD9)
        { SkippedFrames++; return; }
        frames.Add(frame.ToArray());
        Frames++;
    }

    private static ReadOnlySpan<byte> TrimLineEnd(ReadOnlySpan<byte> span)
    {
        while (span.Length > 0 && span[^1] is (byte)'\r' or (byte)'\n') span = span[..^1];
        return span;
    }

    /// <summary>Index of the blank line ending the part headers ("\r\n\r\n" or "\n\n"); <paramref name="skip"/> = its length.</summary>
    private static int HeaderEnd(ReadOnlySpan<byte> span, out int skip)
    {
        int crlf = span.IndexOf("\r\n\r\n"u8), lf = span.IndexOf("\n\n"u8);
        if (crlf >= 0 && (lf < 0 || crlf <= lf)) { skip = 4; return crlf; }
        if (lf >= 0) { skip = 2; return lf; }
        if (span.StartsWith("\r\n"u8)) { skip = 2; return 0; }
        skip = 0;
        return -1;
    }

    private static int ContentLength(ReadOnlySpan<byte> headers)
    {
        foreach (var line in Encoding.ASCII.GetString(headers).Split('\n'))
        {
            int colon = line.IndexOf(':');
            if (colon <= 0 || !line[..colon].Trim().Equals("Content-Length", StringComparison.OrdinalIgnoreCase)) continue;
            return int.TryParse(line[(colon + 1)..].Trim(), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var n) ? n : -1;
        }
        return -1;
    }

    private void Ensure(int size)
    {
        if (size <= buffer.Length) return;
        Array.Resize(ref buffer, Math.Max(size, buffer.Length * 2));
    }

    private void Consume(int n)
    {
        if (n <= 0) return;
        Buffer.BlockCopy(buffer, n, buffer, 0, count - n);
        count -= n;
    }

    private void Keep(int tail) => Consume(Math.Max(0, count - tail));
}
