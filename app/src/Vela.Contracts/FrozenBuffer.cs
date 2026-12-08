using System.Collections;
namespace Vela.Contracts;

/// <summary>Array storage is private; public consumers receive only read-only spans and indexers.</summary>
public sealed class FrozenBuffer<T> : IReadOnlyList<T>
{
    private readonly T[] values;
    public FrozenBuffer(ReadOnlySpan<T> source) => values = source.ToArray();
    internal FrozenBuffer(T[] source, bool takeOwnership) => values = takeOwnership ? source : source.ToArray();
    public int Count => values.Length;
    public int Length => values.Length;
    public long LongLength => values.LongLength;
    public T this[int index] => values[index];
    public ReadOnlySpan<T> AsSpan() => values;
    public ReadOnlySpan<T> AsSpan(int start, int length) => values.AsSpan(start,length);
    public IEnumerator<T> GetEnumerator() => ((IEnumerable<T>)values).GetEnumerator();
    IEnumerator IEnumerable.GetEnumerator() => values.GetEnumerator();
}
