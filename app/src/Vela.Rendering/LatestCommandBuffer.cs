namespace Vela.Rendering;

/// <summary>Caller-synchronized keyed latest-input queue; order is kept on change so an idle frame neither sorts nor allocates.</summary>
internal sealed class LatestCommandBuffer<T>
{
    private readonly Dictionary<string, LinkedListNode<(string Key, T Value)>> commands = new(StringComparer.Ordinal);
    private readonly LinkedList<(string Key, T Value)> ordered = new();
    public int Count => commands.Count;

    public void Set(string key, T value)
    {
        if (commands.TryGetValue(key, out var node))
        {
            ordered.Remove(node);
            node.Value = (key, value);
            ordered.AddLast(node);
        }
        else commands.Add(key, ordered.AddLast((key, value)));
    }

    public T[] Drain()
    {
        if (commands.Count == 0) return Array.Empty<T>();
        var result = new T[commands.Count];
        var index = 0;
        for (var node = ordered.First; node is not null; node = node.Next)
            result[index++] = node.Value.Value;
        Clear();
        return result;
    }

    public void Clear()
    {
        commands.Clear();
        ordered.Clear();
    }
}
