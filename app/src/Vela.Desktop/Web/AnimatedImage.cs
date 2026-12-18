using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading.Channels;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using SkiaSharp;

namespace Vela.Desktop.Web;

/// <summary>
/// Animated pictures of the online model pages (owner 12-17): GIF and animated WebP by Skia's decoder (SkiaSharp 3.116 has no APNG
/// frames: an APNG shows its first frame as before). Real covers checked 2026-12-17: Snapmaker Space and MakerWorld serve GIF covers of
/// 1 to 20 MB with up to about 200 frames.
/// </summary>
internal static class AnimatedImageFormat
{
    /// <summary>Most pixels of a decoded frame (the full-size canvas the frames are drawn on).</summary>
    internal const long MostPixels = 16L * 1024 * 1024;

    private static ReadOnlySpan<byte> PngSignature => [0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A];

    /// <summary>The header says the file may move: any GIF, a WebP with the animation flag, a PNG with an acTL chunk before its
    /// pixels. A cheap check before the decoder counts the frames.</summary>
    internal static bool MaybeAnimated(ReadOnlySpan<byte> data)
    {
        if (data.Length >= 6 && data[..3].SequenceEqual("GIF"u8)) return true;
        if (data.Length >= 21 && data[..4].SequenceEqual("RIFF"u8) && data.Slice(8, 4).SequenceEqual("WEBP"u8) && data.Slice(12, 4).SequenceEqual("VP8X"u8))
            return (data[20] & 0x02) != 0;
        if (data.Length < 8 || !data[..8].SequenceEqual(PngSignature)) return false;
        for (var at = 8L; at + 8 <= data.Length;)
        {
            var length = BinaryPrimitives.ReadUInt32BigEndian(data.Slice((int)at, 4));
            var type = data.Slice((int)at + 4, 4);
            if (type.SequenceEqual("acTL"u8)) return true;
            if (type.SequenceEqual("IDAT"u8)) return false;
            at += 12L + length;
        }
        return false;
    }

    /// <summary>More than one frame by the decoder (a GIF of one frame passes <see cref="MaybeAnimated"/> too). Reads the whole
    /// file's frame headers: not on the UI thread.</summary>
    internal static bool IsAnimated(byte[] data)
    {
        if (!MaybeAnimated(data)) return false;
        using var codec = Open(data);
        return codec is not null && codec.FrameCount > 1;
    }

    /// <summary>How long a frame shows: as the browsers, 10 ms and less is 100 ms (many GIFs say 0).</summary>
    internal static int ShownDuration(int milliseconds) => milliseconds <= 10 ? 100 : milliseconds;

    /// <summary>A decoder over the bytes without copying them (they stay pinned until the codec lets go of its data).</summary>
    internal static SKCodec? Open(byte[] data)
    {
        if (data.Length == 0) return null;
        var pin = GCHandle.Alloc(data, GCHandleType.Pinned);
        var wrapped = SKData.Create(pin.AddrOfPinnedObject(), data.Length, (_, _) => pin.Free());
        if (wrapped is null) { pin.Free(); return null; }
        using (wrapped) return SKCodec.Create(wrapped);
    }
}

/// <summary>One frame shown by <see cref="AnimatedPlayer"/>: the picture at the shown width and how long it stays.</summary>
internal sealed record AnimatedFrame(Bitmap Picture, int Duration, bool Kept, int Plays, int Frames);

/// <summary>Draws the frames of an animated picture one after another on a full-size canvas (each frame on top of the one it
/// needs) and scales each to the shown width. Not thread-safe: one decoding thread.</summary>
internal sealed class AnimatedDecoder : IDisposable
{
    private readonly SKCodec codec;
    private readonly SKBitmap canvas;
    private readonly SKCodecFrameInfo[] frames;
    private int held = -1;

    private AnimatedDecoder(SKCodec codec, SKBitmap canvas, PixelSize size)
    {
        this.codec = codec; this.canvas = canvas; Size = size;
        frames = codec.FrameInfo;
        // RepetitionCount: -1 forever, n = n more after the first play.
        Plays = codec.RepetitionCount < 0 ? 0 : codec.RepetitionCount + 1;
    }

    internal PixelSize Size { get; }
    internal int FrameCount => frames.Length;
    /// <summary>Times the whole animation plays; 0 = forever.</summary>
    internal int Plays { get; }
    internal int Duration(int index) => AnimatedImageFormat.ShownDuration(frames[index].Duration);

    /// <summary>A decoder for pictures of more than one frame, drawn at most <paramref name="width"/> wide; null otherwise.</summary>
    internal static AnimatedDecoder? Open(byte[] data, int width)
    {
        var codec = AnimatedImageFormat.Open(data);
        if (codec is null) return null;
        var info = codec.Info;
        if (codec.FrameCount < 2 || info.Width <= 0 || info.Height <= 0 || info.Width > 8192 || info.Height > 8192 || (long)info.Width * info.Height > AnimatedImageFormat.MostPixels)
        {
            codec.Dispose();
            return null;
        }
        var shown = Math.Clamp(width, 1, info.Width);
        var size = new PixelSize(shown, Math.Max(1, (int)Math.Round((double)info.Height * shown / info.Width)));
        SKBitmap? canvas = null;
        try
        {
            canvas = new SKBitmap(new SKImageInfo(info.Width, info.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
            return new AnimatedDecoder(codec, canvas, size);
        }
        catch
        {
            canvas?.Dispose();
            codec.Dispose();
            throw;
        }
    }

    internal Bitmap Decode(int index)
    {
        var frame = frames[index];
        // Drawing on the frame before is cheapest; Skia draws the frames this one needs itself when there is none to draw on.
        var prior = frame.RequiredFrame >= 0 && held == index - 1 && held >= 0 && frames[held].DisposalMethod != SKCodecAnimationDisposalMethod.RestorePrevious ? held : -1;
        if (prior < 0) canvas.Erase(SKColors.Transparent);
        var result = codec.GetPixels(canvas.Info, canvas.GetPixels(), new SKCodecOptions(index, prior));
        held = result is SKCodecResult.Success or SKCodecResult.IncompleteInput ? index : -1;
        // A frame that does not decode ends the animation: no broken frame shows.
        if (held < 0) throw new InvalidOperationException("frame " + index + " did not decode: " + result);
        if (Size.Width == canvas.Width && Size.Height == canvas.Height) return Copy(canvas);
        using var scaled = new SKBitmap(new SKImageInfo(Size.Width, Size.Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (!canvas.ScalePixels(scaled, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear))) throw new InvalidOperationException("frame " + index + " did not scale.");
        return Copy(scaled);
    }

    private static Bitmap Copy(SKBitmap source) =>
        new(PixelFormat.Bgra8888, AlphaFormat.Premul, source.GetPixels(), new PixelSize(source.Width, source.Height), new Vector(96, 96), source.RowBytes);

    public void Dispose()
    {
        canvas.Dispose();
        codec.Dispose();
    }
}

/// <summary>
/// Plays an animated picture on an <see cref="Image"/>: frames are decoded on a worker thread two ahead of the one shown; an
/// animation whose frames fit <see cref="KeptBytes"/> is decoded once and then played from memory. <see cref="Stop"/> puts the
/// picture shown before back (the first frame) and lets go of every frame. UI thread only.
/// </summary>
internal sealed class AnimatedPlayer
{
    /// <summary>Decoded frames one player keeps for its later plays: 48 MB is about 75 frames of a 456 px card cover.</summary>
    internal const long KeptBytes = 48L * 1024 * 1024;

    private static readonly ConditionalWeakTable<Image, AnimatedPlayer> playing = new();
    private readonly Image image;
    private readonly IImage? rest;
    private readonly CancellationTokenSource stop = new();
    private readonly List<Bitmap> owned = [];
    private bool running;

    private AnimatedPlayer(Image image)
    {
        this.image = image;
        rest = image.Source;
    }

    internal bool Playing => !stop.IsCancellationRequested;
    /// <summary>Frames shown so far (tests).</summary>
    internal int Shown { get; private set; }
    internal Image Image => image;

    /// <summary>Starts playing on the image (stopping what played there); nothing changes when the bytes are not an animation.</summary>
    internal static AnimatedPlayer Start(Image image, byte[] data, int width)
    {
        StopOn(image);
        var player = new AnimatedPlayer(image);
        playing.AddOrUpdate(image, player);
        player.running = true;
        _ = player.RunAsync(data, width);
        return player;
    }

    /// <summary>Stops the player of this image, if one plays (a new picture is loaded into it).</summary>
    internal static void StopOn(Image image)
    {
        if (playing.TryGetValue(image, out var player)) player.Stop();
    }

    internal void Stop()
    {
        if (stop.IsCancellationRequested) return;
        if (playing.TryGetValue(image, out var mine) && ReferenceEquals(mine, this)) playing.Remove(image);
        if (Shown > 0 && image.Source is Bitmap b && owned.Contains(b)) image.Source = rest;
        stop.Cancel();
        if (!running) Release();
    }

    private void Release()
    {
        if (image.Source is Bitmap shown && owned.Contains(shown)) image.Source = rest;
        foreach (var picture in owned) picture.Dispose();
        owned.Clear();
        stop.Dispose();
    }

    private async Task RunAsync(byte[] data, int width)
    {
        var token = stop.Token;
        var channel = Channel.CreateBounded<AnimatedFrame>(new BoundedChannelOptions(2) { SingleReader = true, SingleWriter = true, FullMode = BoundedChannelFullMode.Wait });
        var producer = Task.Run(() => Produce(data, width, channel.Writer, token), CancellationToken.None);
        var kept = new List<AnimatedFrame>();
        var plays = 0;
        var frames = 0;
        Bitmap? shown = null;
        try
        {
            await foreach (var frame in channel.Reader.ReadAllAsync(token))
            {
                owned.Add(frame.Picture);
                plays = frame.Plays;
                frames = frame.Frames;
                if (frame.Kept) kept.Add(frame);
                shown = Show(frame, shown);
                await Task.Delay(frame.Duration, token);
            }
            // Every frame kept: the later plays come from memory (not when the decoding stopped part way).
            for (var pass = 1; kept.Count > 0 && kept.Count == frames && (plays == 0 || pass < plays); pass++)
                foreach (var frame in kept)
                {
                    shown = Show(frame, shown);
                    await Task.Delay(frame.Duration, token);
                }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        catch (ChannelClosedException) { }
        finally
        {
            // Cleanup runs whatever ended the producer.
            try { await producer; } catch (Exception) { }
            while (channel.Reader.TryRead(out var left)) left.Picture.Dispose();
            running = false;
            // Played to the end: the last frame stays until Stop.
            if (token.IsCancellationRequested) Release();
        }

        Bitmap Show(AnimatedFrame frame, Bitmap? before)
        {
            // A frame read just before Stop must not show: Stop already put the first frame back.
            token.ThrowIfCancellationRequested();
            image.Source = frame.Picture;
            Shown++;
            // A frame not kept is let go once the next one shows.
            if (before is not null && !ReferenceEquals(before, frame.Picture) && !kept.Exists(k => ReferenceEquals(k.Picture, before)))
            {
                owned.Remove(before);
                before.Dispose();
            }
            return frame.Picture;
        }
    }

    private static async Task Produce(byte[] data, int width, ChannelWriter<AnimatedFrame> writer, CancellationToken token)
    {
        try
        {
            using var decoder = AnimatedDecoder.Open(data, width);
            if (decoder is null) return;
            var keep = (long)decoder.Size.Width * decoder.Size.Height * 4 * decoder.FrameCount <= KeptBytes;
            for (var pass = 0; keep ? pass < 1 : decoder.Plays == 0 || pass < decoder.Plays; pass++)
                for (var i = 0; i < decoder.FrameCount; i++)
                {
                    token.ThrowIfCancellationRequested();
                    var picture = decoder.Decode(i);
                    try { await writer.WriteAsync(new AnimatedFrame(picture, decoder.Duration(i), keep, decoder.Plays, decoder.FrameCount), token).ConfigureAwait(false); }
                    catch { picture.Dispose(); throw; }
                }
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested) { }
        // A broken file: the frames so far played, the rest not.
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or NullReferenceException or OutOfMemoryException) { }
        finally { writer.TryComplete(); }
    }
}

/// <summary>
/// Where one animation at a time plays: the card under the pointer (<see cref="PluginUi.UiBuilder.Hover"/>) or the big picture of a
/// model window. Playing another stops the one before.
/// </summary>
internal sealed class AnimationSlot
{
    private AnimatedPlayer? player;
    private object? request;
    private Image? target;

    internal AnimatedPlayer? Player => player;
    /// <summary>The image asked to play (also while its bytes are still coming).</summary>
    internal Image? Target => target;

    /// <summary>Plays once the picture shows (<paramref name="ready"/>) and its bytes turn out to be an animation; <paramref name="current"/>
    /// says the image still shows that picture.</summary>
    internal void Play(Image image, int width, Task ready, Func<Task<byte[]?>> bytes, Func<bool> current)
    {
        Stop();
        var mine = request = new object();
        target = image;
        _ = Run();

        async Task Run()
        {
            try
            {
                await ready;
                if (!ReferenceEquals(request, mine) || !current() || image.Source is null) return;
                var data = await bytes();
                if (!ReferenceEquals(request, mine) || data is null || !current() || image.Source is null) return;
                player = AnimatedPlayer.Start(image, data, width);
            }
            catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or InvalidOperationException) { }
        }
    }

    internal void Stop()
    {
        request = null;
        target = null;
        player?.Stop();
        player = null;
    }
}
