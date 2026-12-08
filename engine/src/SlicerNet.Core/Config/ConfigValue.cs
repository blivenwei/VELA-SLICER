using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

public enum ValueShape
{
    Scalar,
    Vector,

    /// <summary>Text that is not split into elements (unrecognized key, non-string JSON token, unsplittable vector).</summary>
    Raw,
}

/// <summary>How the value was written in the JSON carrier; <see cref="None"/> when read from single-line text.</summary>
public enum JsonForm
{
    None,
    Text,
    Array,
    Token,
}

/// <summary>The value text of one key: a scalar holds one string, a vector element strings (`nil` is an ordinary element). The
/// written-form record restores the original JSON form on write-back.</summary>
public sealed class ConfigValue : IEquatable<ConfigValue>
{
    private static readonly string[] NoElements = [];
    private readonly string[] elements;
    private readonly string[]? jsonArrayOriginal;

    private ConfigValue(ValueShape shape, string text, string[] elements, JsonForm jsonForm, string[]? jsonArrayOriginal, string? jsonStringOriginal, char separator, bool shapeUnparsed)
    {
        Shape = shape;
        Text = text;
        this.elements = elements;
        JsonForm = jsonForm;
        this.jsonArrayOriginal = jsonArrayOriginal;
        JsonStringOriginal = jsonStringOriginal;
        Separator = separator;
        ShapeUnparsed = shapeUnparsed;
    }

    public ValueShape Shape { get; }

    /// <summary>Scalar value text, or raw text. Empty for vectors (use <see cref="Elements"/>).</summary>
    public string Text { get; }

    public IReadOnlyList<string> Elements => elements;

    public int Count => Shape == ValueShape.Vector ? elements.Length : 1;

    public JsonForm JsonForm { get; }

    /// <summary>Original JSON array of a scalar key folded on read.</summary>
    public IReadOnlyList<string>? JsonArrayOriginal => jsonArrayOriginal;

    /// <summary>Original JSON string of a vector key expanded on read.</summary>
    public string? JsonStringOriginal { get; }

    /// <summary>Separator an enum vector was read with (',' or ';'); '\0' when not applicable.</summary>
    public char Separator { get; }

    /// <summary>The value's shape does not fit the key (scalar key with differing array elements).</summary>
    public bool ShapeUnparsed { get; }

    public static ConfigValue Scalar(string text) => new(ValueShape.Scalar, text, NoElements, JsonForm.None, null, null, '\0', false);

    public static ConfigValue Vector(IReadOnlyList<string> items) => new(ValueShape.Vector, string.Empty, Copy(items), JsonForm.None, null, null, '\0', false);

    public static ConfigValue RawText(string text) => new(ValueShape.Raw, text, NoElements, JsonForm.None, null, null, '\0', false);

    internal static ConfigValue Create(ValueShape shape, string text, string[] items, JsonForm form, string[]? jsonArray, string? jsonString, char separator, bool shapeUnparsed) =>
        new(shape, text, items, form, jsonArray, jsonString, separator, shapeUnparsed);

    internal string[] ElementArray => elements;

    /// <summary>Same value text (shape, text and elements byte-equal; written form ignored).</summary>
    public bool SameText(ConfigValue other)
    {
        ArgumentNullException.ThrowIfNull(other);
        if (Shape != other.Shape || !string.Equals(Text, other.Text, StringComparison.Ordinal) || elements.Length != other.elements.Length)
        {
            return false;
        }

        for (int i = 0; i < elements.Length; i++)
        {
            if (!string.Equals(elements[i], other.elements[i], StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>Value text and written-form record are identical (used to decide "modified").</summary>
    public bool Equals(ConfigValue? other)
    {
        if (other is null || !SameText(other) || JsonForm != other.JsonForm || Separator != other.Separator
            || ShapeUnparsed != other.ShapeUnparsed || !string.Equals(JsonStringOriginal, other.JsonStringOriginal, StringComparison.Ordinal))
        {
            return false;
        }

        if ((jsonArrayOriginal is null) != (other.jsonArrayOriginal is null))
        {
            return false;
        }

        if (jsonArrayOriginal is not null)
        {
            if (jsonArrayOriginal.Length != other.jsonArrayOriginal!.Length)
            {
                return false;
            }

            for (int i = 0; i < jsonArrayOriginal.Length; i++)
            {
                if (!string.Equals(jsonArrayOriginal[i], other.jsonArrayOriginal[i], StringComparison.Ordinal))
                {
                    return false;
                }
            }
        }

        return true;
    }

    public override bool Equals(object? obj) => obj is ConfigValue v && Equals(v);

    public override int GetHashCode() => throw new NotSupportedException("config values are not hash keys (S-GEO-001 D4)");

    public override string ToString() => Shape == ValueShape.Vector ? "[" + string.Join("|", elements) + "]" : Text;

    private static string[] Copy(IReadOnlyList<string> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        if (items.Count == 0)
        {
            return NoElements;
        }

        var a = new string[items.Count];
        for (int i = 0; i < a.Length; i++)
        {
            a[i] = items[i] ?? throw new ArgumentException("null element", nameof(items));
        }

        return a;
    }
}

/// <summary>One configuration: key → value text, in key byte order. Meta fields are kept apart. Immutable once built.</summary>
public sealed class ConfigDocument
{
    private readonly SortedDictionary<string, ConfigValue> values;
    private readonly SortedDictionary<string, ConfigValue> meta;

    internal ConfigDocument(SortedDictionary<string, ConfigValue> values, SortedDictionary<string, ConfigValue> meta)
    {
        this.values = values;
        this.meta = meta;
    }

    public static ConfigDocument Empty { get; } = new(new SortedDictionary<string, ConfigValue>(StringComparer.Ordinal), new SortedDictionary<string, ConfigValue>(StringComparer.Ordinal));

    public int Count => values.Count;

    /// <summary>Configuration keys in byte order.</summary>
    public IEnumerable<KeyValuePair<string, ConfigValue>> Entries => values;

    /// <summary>Meta fields in byte order.</summary>
    public IEnumerable<KeyValuePair<string, ConfigValue>> MetaEntries => meta;

    public IEnumerable<string> Keys => values.Keys;

    public bool TryGet(string key, [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out ConfigValue? value) => values.TryGetValue(key, out value);

    public ConfigValue? Get(string key) => values.TryGetValue(key, out ConfigValue? v) ? v : null;

    public bool Contains(string key) => values.ContainsKey(key);

    public ConfigValue? GetMeta(string field) => meta.TryGetValue(field, out ConfigValue? v) ? v : null;

    /// <summary>Keys that are not in the known-key set, in byte order.</summary>
    public IEnumerable<string> UnrecognizedKeys()
    {
        foreach (string k in values.Keys)
        {
            if (!KeyRegistry.IsKnown(k))
            {
                yield return k;
            }
        }
    }

    public Builder ToBuilder() => new(this);

    public static Builder CreateBuilder() => new(null);

    /// <summary>Mutable builder; <see cref="Build"/> snapshots it.</summary>
    public sealed class Builder
    {
        private readonly SortedDictionary<string, ConfigValue> values;
        private readonly SortedDictionary<string, ConfigValue> meta;

        internal Builder(ConfigDocument? from)
        {
            values = from is null ? new(StringComparer.Ordinal) : new(from.values, StringComparer.Ordinal);
            meta = from is null ? new(StringComparer.Ordinal) : new(from.meta, StringComparer.Ordinal);
        }

        public int Count => values.Count;

        public bool Contains(string key) => values.ContainsKey(key);

        public Builder Set(string key, ConfigValue value)
        {
            ArgumentNullException.ThrowIfNull(key);
            ArgumentNullException.ThrowIfNull(value);
            values[key] = value;
            return this;
        }

        public bool Remove(string key) => values.Remove(key);

        public Builder SetMeta(string field, ConfigValue value)
        {
            ArgumentNullException.ThrowIfNull(field);
            ArgumentNullException.ThrowIfNull(value);
            meta[field] = value;
            return this;
        }

        public bool RemoveMeta(string field) => meta.Remove(field);

        public ConfigDocument Build() => new(new SortedDictionary<string, ConfigValue>(values, StringComparer.Ordinal), new SortedDictionary<string, ConfigValue>(meta, StringComparer.Ordinal));
    }
}
