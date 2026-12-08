using System.Text;
namespace Vela.Contracts;

public sealed record ProtocolLine(bool EndOfStream, bool Oversized, string? Text);

public sealed class ProtocolLineReader
{
    private readonly TextReader reader;
    private readonly int maximum;
    private readonly char[] buffer = new char[4096];
    private int offset, available;

    public ProtocolLineReader(TextReader reader, int maximum = WorkerProtocol.MaxMessageCharacters)
    {
        ArgumentNullException.ThrowIfNull(reader);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(maximum);
        this.reader = reader;
        this.maximum = maximum;
    }

    public async Task<ProtocolLine> ReadAsync(CancellationToken cancellationToken = default)
    {
        var text = new StringBuilder();
        var oversized = false;
        var hasInput = false;
        while (true)
        {
            if (offset == available)
            {
                available = await reader.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                offset = 0;
                if (available == 0)
                    return hasInput ? Finish(text, oversized) : new(true, false, null);
            }
            var character = buffer[offset++];
            hasInput = true;
            if (character == '\n') return Finish(text, oversized);
            if (!oversized)
            {
                if (text.Length >= maximum) { oversized = true; text.Clear(); }
                else text.Append(character);
            }
        }
    }

    private static ProtocolLine Finish(StringBuilder text, bool oversized)
    {
        if (oversized) return new(false, true, null);
        if (text.Length > 0 && text[^1] == '\r') text.Length--;
        return new(false, false, text.ToString());
    }
}
