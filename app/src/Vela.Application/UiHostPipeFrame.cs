using System.Text;
using System.Text.Json;
using Vela.Contracts;
namespace Vela.Application;
internal sealed class UiHostPipeFrame : IDisposable
{
    private static readonly UTF8Encoding StrictUtf8=new(false,true);
    private readonly Stream stream;
    private readonly StreamReader reader;
    private readonly ProtocolLineReader lines;
    public UiHostPipeFrame(Stream stream)
    {
        this.stream=stream;
        reader=new StreamReader(stream,StrictUtf8,false,4096,leaveOpen:true);
        lines=new(reader,UiHostInputProtocol.MaximumMessageCharacters);
    }
    public async Task<string?> ReadAsync(CancellationToken ct)
    {
        var line=await lines.ReadAsync(ct).ConfigureAwait(false);
        if(line.Oversized)throw new InvalidDataException("Frame exceeds budget.");
        return line.EndOfStream?null:line.Text;
    }
    public async Task WriteAsync<T>(T value,CancellationToken ct)
    {
        var text=JsonSerializer.Serialize(value,UiHostPipeProtocol.JsonOptions);
        if(text.Length>UiHostInputProtocol.MaximumMessageCharacters)throw new InvalidDataException("Frame exceeds budget.");
        var bytes=StrictUtf8.GetBytes(text+"\n");
        await stream.WriteAsync(bytes,ct).ConfigureAwait(false);await stream.FlushAsync(ct).ConfigureAwait(false);
    }
    public void Dispose()=>reader.Dispose();
}
