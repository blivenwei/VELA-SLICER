using System.Collections.Immutable;
using System.Text;
using System.Text.Json;

namespace Vela.Application;

public enum PaintTarget { Color, Support, Seam, FuzzySkin }

/// <summary>Paint of one block of original triangles: ASCII "index:HEX\n" lines (3MF paint_color strings).
/// Immutable; unchanged blocks are shared between Document versions.</summary>
public sealed class PaintChunk
{
    internal const int Triangles = 1024;
    public int Index { get; }
    public int FacetCount { get; }
    internal byte[] Data { get; }
    internal PaintChunk(int index, byte[] data, int facets) { Index = index; Data = data; FacetCount = facets; }
    internal bool SameContent(PaintChunk other) => Index == other.Index && Data.AsSpan().SequenceEqual(other.Data);
    internal IEnumerable<(int Triangle, string Hex)> Facets()
    {
        var start = 0;
        for (var i = 0; i < Data.Length; i++)
        {
            if (Data[i] != (byte)'\n') continue;
            var line = Encoding.ASCII.GetString(Data, start, i - start);
            var colon = line.IndexOf(':');
            yield return (int.Parse(line.AsSpan(0, colon), System.Globalization.CultureInfo.InvariantCulture), line[(colon + 1)..]);
            start = i + 1;
        }
    }
}

public sealed class VolumePaint
{
    public PaintTarget Target { get; }
    public int ObjectIndex { get; }
    public int VolumeIndex { get; }
    public int TriangleCount { get; }
    public ImmutableArray<PaintChunk> Chunks { get; }
    public int FacetCount { get; }
    internal VolumePaint(int objectIndex, int volumeIndex, int triangleCount, ImmutableArray<PaintChunk> chunks, PaintTarget target = PaintTarget.Color)
    {
        Target = target; ObjectIndex = objectIndex; VolumeIndex = volumeIndex; TriangleCount = triangleCount; Chunks = chunks;
        FacetCount = chunks.Sum(x => x.FacetCount);
    }
    internal long Bytes => Chunks.Sum(x => (long)x.Data.Length);
}

/// <summary>Document paint of a model-mode scene ("orca-paint/1"). Immutable with reference identity; reading a native
/// export reuses every chunk whose content did not change, so undo snapshots only pay for touched chunks.</summary>
public sealed class PaintMap
{
    internal const string Format = "orca-paint/1";
    public static PaintMap Empty { get; } = new(ImmutableSortedDictionary<(int, int, PaintTarget), VolumePaint>.Empty);
    private readonly ImmutableSortedDictionary<(int Object, int Volume, PaintTarget Target), VolumePaint> volumes;
    private PaintMap(ImmutableSortedDictionary<(int, int, PaintTarget), VolumePaint> volumes) => this.volumes = volumes;
    public IEnumerable<VolumePaint> Volumes => volumes.Values;
    public bool IsEmpty => volumes.IsEmpty;
    public VolumePaint? Get(int objectIndex, int volumeIndex, PaintTarget target = PaintTarget.Color) => volumes.GetValueOrDefault((objectIndex, volumeIndex, target));
    internal PaintMap Clear(PaintTarget target, int? objectIndex)
    {
        var keys = volumes.Keys.Where(k => k.Target == target && (objectIndex is null || k.Object == objectIndex)).ToArray();
        return keys.Length == 0 ? this : new(volumes.RemoveRange(keys));
    }
    public static long DistinctBytes(IEnumerable<PaintMap?> maps)
    {
        var seen = new HashSet<PaintChunk>(ReferenceEqualityComparer.Instance);
        long total = 0;
        foreach (var map in maps) if (map is not null)
            foreach (var chunk in map.volumes.Values.SelectMany(x => x.Chunks)) if (seen.Add(chunk)) total += chunk.Data.Length;
        return total;
    }

    /// <summary>The same paint under other part indices (a complete project's plate scene to its summary); parts the
    /// mapping drops are left out. Later keys win when two parts map onto one.</summary>
    internal PaintMap Remap(Func<int, int, (int Object, int Volume)?> map)
    {
        var next = ImmutableSortedDictionary<(int, int, PaintTarget), VolumePaint>.Empty;
        foreach (var volume in volumes.Values)
            if (map(volume.ObjectIndex, volume.VolumeIndex) is { } key)
                next = next.SetItem((key.Object, key.Volume, volume.Target), key == (volume.ObjectIndex, volume.VolumeIndex)
                    ? volume : new VolumePaint(key.Object, key.Volume, volume.TriangleCount, volume.Chunks, volume.Target));
        return new(next);
    }

    /// <summary>Both maps' parts; <paramref name="other"/> wins on a shared part.</summary>
    internal PaintMap Union(PaintMap other)
    {
        var next = volumes;
        foreach (var item in other.volumes) next = next.SetItem(item.Key, item.Value);
        return new(next);
    }

    /// <summary>Replaces the given parts with the export's content (all parts when <paramref name="whole"/>).</summary>
    public PaintMap Merge(PaintMap exported, bool whole, IEnumerable<(int Object, int Volume)> parts)
    {
        var next = whole ? ImmutableSortedDictionary<(int, int, PaintTarget), VolumePaint>.Empty : volumes;
        foreach (var key in whole ? exported.volumes.Keys : parts.SelectMany(p => Enum.GetValues<PaintTarget>().Select(t => (p.Object, p.Volume, t))))
            next = exported.volumes.TryGetValue(key, out var value) ? next.SetItem(key, Share(value)) : next.Remove(key);
        if (next.Count == volumes.Count && next.All(x => volumes.TryGetValue(x.Key, out var old) && ReferenceEquals(old, x.Value))) return this;
        return new(next);
    }

    private VolumePaint Share(VolumePaint fresh)
    {
        if (!volumes.TryGetValue((fresh.ObjectIndex, fresh.VolumeIndex, fresh.Target), out var old) || old.TriangleCount != fresh.TriangleCount) return fresh;
        var byIndex = old.Chunks.ToDictionary(x => x.Index);
        var reused = fresh.Chunks.Select(x => byIndex.TryGetValue(x.Index, out var o) && o.SameContent(x) ? o : x).ToImmutableArray();
        if (reused.Length == old.Chunks.Length && reused.Zip(old.Chunks).All(x => ReferenceEquals(x.First, x.Second))) return old;
        return new(fresh.ObjectIndex, fresh.VolumeIndex, fresh.TriangleCount, reused, fresh.Target);
    }

    /// <summary>Applies a native stroke delta ("orca-paint-delta/1": changed facets of one part, "" = unpainted).
    /// Only touched chunks are rebuilt; an empty delta returns this map.</summary>
    public PaintMap ApplyDelta(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json);
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (root.GetProperty("format").GetString() != "orca-paint-delta/1" || root.EnumerateObject().Count() != (root.TryGetProperty("target", out _) ? 6 : 5))
                throw new InvalidDataException("Paint delta is not orca-paint-delta/1.");
            var o = root.GetProperty("object").GetInt32(); var v = root.GetProperty("volume").GetInt32();
            var triangles = root.GetProperty("triangleCount").GetInt32();
            var target = ReadTarget(root);
            var changes = new SortedDictionary<int, string>();
            foreach (var facet in root.GetProperty("facets").EnumerateArray())
            {
                var t = facet[0].GetInt32(); var hex = facet[1].GetString()!;
                if (facet.GetArrayLength() != 2 || t < 0 || t >= triangles || hex.Any(c => c is not (>= '0' and <= '9' or >= 'A' and <= 'F')) || !changes.TryAdd(t, hex))
                    throw new InvalidDataException("Invalid paint delta facet.");
            }
            if (changes.Count == 0) return this;
            var old = Get(o, v, target);
            if (old is not null && old.TriangleCount != triangles) throw new InvalidDataException("Paint delta triangle count differs from the Document.");
            var chunks = (old?.Chunks ?? []).ToDictionary(x => x.Index);
            foreach (var group in changes.GroupBy(x => x.Key / PaintChunk.Triangles))
            {
                var facets = chunks.TryGetValue(group.Key, out var existing) ? existing.Facets().ToDictionary(x => x.Triangle, x => x.Hex) : [];
                foreach (var (t, hex) in group) { if (hex.Length == 0) facets.Remove(t); else facets[t] = hex; }
                if (facets.Count == 0) { chunks.Remove(group.Key); continue; }
                var buffer = new MemoryStream();
                foreach (var (t, hex) in facets.OrderBy(x => x.Key))
                    buffer.Write(Encoding.ASCII.GetBytes(t.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + hex + "\n"));
                chunks[group.Key] = new(group.Key, buffer.ToArray(), facets.Count);
            }
            var next = chunks.Count == 0 ? volumes.Remove((o, v, target))
                : volumes.SetItem((o, v, target), new(o, v, triangles, chunks.Values.OrderBy(x => x.Index).ToImmutableArray(), target));
            return new(next);
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IndexOutOfRangeException)
        { throw new InvalidDataException("Paint delta is not orca-paint-delta/1: " + ex.Message, ex); }
    }

    public static PaintMap Read(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json);
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object || root.EnumerateObject().Count() != 2
                || !root.TryGetProperty("format", out var format) || format.GetString() != Format
                || !root.TryGetProperty("volumes", out var list) || list.ValueKind != JsonValueKind.Array)
                throw new InvalidDataException("Paint document is not orca-paint/1.");
            var map = ImmutableSortedDictionary.CreateBuilder<(int, int, PaintTarget), VolumePaint>();
            var seen = new HashSet<(int, int, PaintTarget)>();
            foreach (var entry in list.EnumerateArray())
            {
                var o = entry.GetProperty("object").GetInt32(); var v = entry.GetProperty("volume").GetInt32();
                var triangles = entry.GetProperty("triangleCount").GetInt32();
                var target = ReadTarget(entry);
                if (o < 0 || v < 0 || triangles <= 0 || !seen.Add((o, v, target))) throw new InvalidDataException("Invalid paint volume entry.");
                var chunks = ImmutableArray.CreateBuilder<PaintChunk>();
                var buffer = new MemoryStream(); var current = -1; var count = 0; var previous = -1;
                void Flush() { if (count > 0) chunks.Add(new(current, buffer.ToArray(), count)); buffer.SetLength(0); count = 0; }
                foreach (var facet in entry.GetProperty("facets").EnumerateArray())
                {
                    var t = facet[0].GetInt32(); var hex = facet[1].GetString();
                    if (facet.GetArrayLength() != 2 || t <= previous || t >= triangles || string.IsNullOrEmpty(hex) || hex.Any(c => c is not (>= '0' and <= '9' or >= 'A' and <= 'F')))
                        throw new InvalidDataException("Invalid paint facet.");
                    if (t / PaintChunk.Triangles != current) { Flush(); current = t / PaintChunk.Triangles; }
                    var line = Encoding.ASCII.GetBytes(t.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + hex + "\n");
                    buffer.Write(line); count++; previous = t;
                }
                Flush();
                if (chunks.Count > 0) map.Add((o, v, target), new(o, v, triangles, chunks.ToImmutable(), target));
            }
            return map.Count == 0 ? Empty : new(map.ToImmutable());
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or IndexOutOfRangeException)
        { throw new InvalidDataException("Paint document is not orca-paint/1: " + ex.Message, ex); }
    }

    public const int MaxLeafState = 16;

    /// <summary>The paint string of one unsplit triangle in state <paramref name="state"/> (1..16): 2 bits of split sides (0), then 2
    /// bits of the state, or "11" and 4 bits of state - 3; nibbles written from the last character (as TriangleSelector::serialize).
    /// 1 "4", 2 "8", 3 "0C", 4 "1C", 16 "DC".</summary>
    public static string LeafHex(int state) => state switch
    {
        1 => "4",
        2 => "8",
        >= 3 and <= MaxLeafState => "0123456789ABCDEF"[state - 3] + "C",
        _ => throw new ArgumentOutOfRangeException(nameof(state), "A painted triangle state is 1.." + MaxLeafState + "."),
    };

    /// <summary>The state of a whole triangle's paint string; -1 when the triangle is split (painted in pieces).</summary>
    public static int LeafState(string hex) => hex switch
    {
        "4" => 1,
        "8" => 2,
        [var digit, 'C'] when Uri.IsHexDigit(digit) => Convert.ToInt32(digit.ToString(), 16) + 3,
        _ => -1,
    };

    /// <summary>This map with one part's channel set triangle by triangle (<paramref name="states"/>: 0 = unpainted). With
    /// <paramref name="keepZero"/> a 0 leaves the current paint; otherwise the whole channel is replaced. Unchanged chunks stay shared.</summary>
    public PaintMap WithTriangleStates(int objectIndex, int volumeIndex, ReadOnlySpan<byte> states, bool keepZero, PaintTarget target = PaintTarget.Color)
    {
        if (objectIndex < 0 || volumeIndex < 0 || states.Length == 0) throw new ArgumentException("A part and at least one triangle are needed.");
        foreach (var state in states) if (state > MaxLeafState) throw new ArgumentOutOfRangeException(nameof(states), "A painted triangle state is 1.." + MaxLeafState + ".");
        var old = Get(objectIndex, volumeIndex, target);
        if (old is not null && old.TriangleCount != states.Length) old = keepZero
            ? throw new ArgumentException("The part has " + old.TriangleCount + " painted triangles, the states list " + states.Length + ".") : null;
        var oldChunks = old?.Chunks.ToDictionary(c => c.Index) ?? [];
        var chunks = ImmutableArray.CreateBuilder<PaintChunk>();
        var hexes = new string?[MaxLeafState + 1];
        for (var c = 0; c * PaintChunk.Triangles < states.Length; c++)
        {
            var from = c * PaintChunk.Triangles; var to = Math.Min(states.Length, from + PaintChunk.Triangles);
            var kept = keepZero && oldChunks.TryGetValue(c, out var existing) ? existing.Facets().ToDictionary(x => x.Triangle, x => x.Hex) : null;
            var buffer = new MemoryStream(); var count = 0;
            for (var t = from; t < to; t++)
            {
                int state = states[t];
                string? hex = state == 0 ? kept?.GetValueOrDefault(t) : hexes[state] ??= LeafHex(state);
                if (hex is null) continue;
                buffer.Write(Encoding.ASCII.GetBytes(t.ToString(System.Globalization.CultureInfo.InvariantCulture) + ":" + hex + "\n"));
                count++;
            }
            if (count == 0) continue;
            var chunk = new PaintChunk(c, buffer.ToArray(), count);
            chunks.Add(oldChunks.TryGetValue(c, out var same) && same.SameContent(chunk) ? same : chunk);
        }
        var key = (objectIndex, volumeIndex, target);
        if (chunks.Count == 0) return old is null ? this : new(volumes.Remove(key));
        if (old is not null && chunks.Count == old.Chunks.Length && chunks.Zip(old.Chunks).All(x => ReferenceEquals(x.First, x.Second))) return this;
        return new(volumes.SetItem(key, new VolumePaint(objectIndex, volumeIndex, states.Length, chunks.ToImmutable(), target)));
    }

    /// <summary>One state per triangle of a part's channel: 0 unpainted, -1 split (painted in pieces), else the whole triangle's state.</summary>
    public static int[] TriangleStates(VolumePaint? volume, int triangleCount)
    {
        var states = new int[triangleCount];
        if (volume is null) return states;
        foreach (var (t, hex) in volume.Chunks.SelectMany(x => x.Facets())) if (t < triangleCount) states[t] = LeafState(hex);
        return states;
    }

    internal const string DigestFormat = "orca-paint-digest/1";

    /// <summary>Whether <paramref name="json"/>, the engine's whole-model paint (an "orca-paint-digest/1" summary: per painted part and
    /// channel the SHA-256 of its "index:HEX\n" lines; or, from an engine without it, the "orca-paint/1" export itself), describes
    /// exactly this map. Anything unreadable is false.</summary>
    internal bool SameAsEngine(ReadOnlySpan<byte> json)
    {
        try
        {
            var reader = new Utf8JsonReader(json);
            using var document = JsonDocument.ParseValue(ref reader);
            var root = document.RootElement;
            var format = root.TryGetProperty("format", out var f) ? f.GetString() : null;
            if (format == Format)
            {
                var exported = Read(json);
                return exported.volumes.Count == volumes.Count && exported.volumes.All(x => volumes.TryGetValue(x.Key, out var mine)
                    && mine.TriangleCount == x.Value.TriangleCount && mine.Chunks.Length == x.Value.Chunks.Length
                    && mine.Chunks.Zip(x.Value.Chunks).All(c => c.First.SameContent(c.Second)));
            }
            if (format != DigestFormat || !root.TryGetProperty("volumes", out var list) || list.ValueKind != JsonValueKind.Array) return false;
            if (list.GetArrayLength() != volumes.Count) return false;
            foreach (var entry in list.EnumerateArray())
            {
                var key = (entry.GetProperty("object").GetInt32(), entry.GetProperty("volume").GetInt32(), ReadTarget(entry));
                if (!volumes.TryGetValue(key, out var mine) || mine.TriangleCount != entry.GetProperty("triangleCount").GetInt32()
                    || entry.GetProperty("sha256").GetString() != Sha256(mine)) return false;
            }
            return true;
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException or InvalidDataException) { return false; }
    }

    private static string Sha256(VolumePaint volume)
    {
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        foreach (var chunk in volume.Chunks) hash.AppendData(chunk.Data);
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    internal static string TargetName(PaintTarget target) => target switch
    { PaintTarget.Color => "color", PaintTarget.Support => "support", PaintTarget.Seam => "seam", PaintTarget.FuzzySkin => "fuzzy_skin", _ => throw new ArgumentOutOfRangeException(nameof(target)) };
    private static PaintTarget ReadTarget(JsonElement entry) => !entry.TryGetProperty("target", out var target) ? PaintTarget.Color : target.GetString() switch
    { "color" => PaintTarget.Color, "support" => PaintTarget.Support, "seam" => PaintTarget.Seam, "fuzzy_skin" => PaintTarget.FuzzySkin, _ => throw new InvalidDataException("Unknown annotation target.") };

    // A delta is worthwhile only when shared history chunks make it smaller than a complete replacement. Re-imports, empty maps and
    // changed meshes use the full contract.
    internal IReadOnlyList<(VolumePaint? Before, VolumePaint? After)>? ReplayChanges(PaintMap previous)
    {
        var changes = new List<(VolumePaint?, VolumePaint?)>();
        long changedBytes = 0, fullBytes = volumes.Values.Sum(v => v.Bytes);
        foreach (var key in volumes.Keys.Union(previous.volumes.Keys))
        {
            var before = previous.volumes.GetValueOrDefault(key);
            var after = volumes.GetValueOrDefault(key);
            if (ReferenceEquals(before, after)) continue;
            if (before is not null && after is not null && before.TriangleCount != after.TriangleCount) return null;
            changes.Add((before, after));
            var oldChunks = before?.Chunks.ToDictionary(c => c.Index) ?? [];
            var newChunks = after?.Chunks.ToDictionary(c => c.Index) ?? [];
            foreach (var index in oldChunks.Keys.Union(newChunks.Keys))
            {
                var old = oldChunks.GetValueOrDefault(index); var next = newChunks.GetValueOrDefault(index);
                if (!ReferenceEquals(old, next)) changedBytes += (old?.Data.Length ?? 0) + (next?.Data.Length ?? 0);
            }
        }
        return changes.Count == 0 || changedBytes < fullBytes ? changes : null;
    }

    internal static void WriteReplayDelta(Stream output, VolumePaint? before, VolumePaint? after)
    {
        var volume = after ?? before ?? throw new ArgumentException("A paint delta needs a volume.");
        using var writer = new Utf8JsonWriter(output);
        writer.WriteStartObject(); writer.WriteString("format", "orca-paint-delta/1");
        writer.WriteNumber("object", volume.ObjectIndex); writer.WriteNumber("volume", volume.VolumeIndex);
        writer.WriteNumber("triangleCount", volume.TriangleCount);
        if (volume.Target != PaintTarget.Color) writer.WriteString("target", TargetName(volume.Target));
        writer.WriteStartArray("facets");
        var oldChunks = before?.Chunks.ToDictionary(c => c.Index) ?? [];
        var newChunks = after?.Chunks.ToDictionary(c => c.Index) ?? [];
        foreach (var index in oldChunks.Keys.Union(newChunks.Keys).Order())
        {
            var old = oldChunks.GetValueOrDefault(index); var next = newChunks.GetValueOrDefault(index);
            if (ReferenceEquals(old, next)) continue;
            var oldFacets = old?.Facets().ToDictionary(f => f.Triangle, f => f.Hex) ?? [];
            var newFacets = next?.Facets().ToDictionary(f => f.Triangle, f => f.Hex) ?? [];
            foreach (var triangle in oldFacets.Keys.Union(newFacets.Keys).Order())
            {
                var oldHex = oldFacets.GetValueOrDefault(triangle); var newHex = newFacets.GetValueOrDefault(triangle);
                if (oldHex == newHex) continue;
                writer.WriteStartArray(); writer.WriteNumberValue(triangle); writer.WriteStringValue(newHex ?? ""); writer.WriteEndArray();
            }
        }
        writer.WriteEndArray(); writer.WriteEndObject();
    }

    public void Write(Stream output)
    {
        using var writer = new Utf8JsonWriter(output);
        writer.WriteStartObject();
        writer.WriteString("format", Format);
        writer.WriteStartArray("volumes");
        foreach (var volume in volumes.Values)
        {
            writer.WriteStartObject();
            writer.WriteNumber("object", volume.ObjectIndex); writer.WriteNumber("volume", volume.VolumeIndex);
            writer.WriteNumber("triangleCount", volume.TriangleCount);
            if (volume.Target != PaintTarget.Color) writer.WriteString("target", TargetName(volume.Target));
            writer.WriteStartArray("facets");
            foreach (var (triangle, hex) in volume.Chunks.SelectMany(x => x.Facets()))
            { writer.WriteStartArray(); writer.WriteNumberValue(triangle); writer.WriteStringValue(hex); writer.WriteEndArray(); }
            writer.WriteEndArray();
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
        writer.WriteEndObject();
    }
}
