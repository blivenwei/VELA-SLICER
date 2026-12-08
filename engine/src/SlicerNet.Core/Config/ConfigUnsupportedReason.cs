using System;
using System.Collections.Generic;
using System.Globalization;

namespace SlicerNet.Core.Config;

/// <summary>
/// One reason a region or task is unsupported. Key, clause and slot identify it; <see cref="Detail"/> is deterministic text built
/// from input-derived data only. <see cref="Key"/> is empty for a whole-configuration reason; <see cref="Slot"/> is the element
/// index, or <see cref="WholeKey"/> (−1) when the reason concerns the whole key.
/// </summary>
public sealed record ConfigUnsupportedReason(string Key, string Clause, int Slot, string Detail)
{
    /// <summary>Slot value of a reason about the whole key.</summary>
    public const int WholeKey = -1;

    /// <summary>De-duplicates by (key, clause, slot), keeping the first; orders by key, clause (UTF-8 byte order) and slot.</summary>
    public static IReadOnlyList<ConfigUnsupportedReason> Merge(IEnumerable<ConfigUnsupportedReason> reasons)
    {
        ArgumentNullException.ThrowIfNull(reasons);
        var map = new SortedDictionary<ConfigUnsupportedReason, ConfigUnsupportedReason>(IdentityOrder.Instance);
        foreach (ConfigUnsupportedReason r in reasons)
        {
            ArgumentNullException.ThrowIfNull(r);
            // A credential key's detail may quote its value; it is redacted here, where every reason list is built.
            map.TryAdd(r, ConfigBlockExclusion.IsCredential(r.Key) ? r with { Detail = ConfigBlockExclusion.RedactedText } : r);
        }

        var list = new ConfigUnsupportedReason[map.Count];
        map.Values.CopyTo(list, 0);
        return list;
    }

    /// <summary>"key[slot] (clause): detail"; the key part is "-" for a configuration-wide reason.</summary>
    public override string ToString() =>
        (Key.Length > 0 ? Key : "-")
        + (Slot >= 0 ? "[" + Slot.ToString(CultureInfo.InvariantCulture) + "]" : string.Empty)
        + " (" + Clause + "): " + Detail;

    /// <summary>Order of the (key, clause, slot) identity: UTF-8 byte order of key and clause, then slot.</summary>
    public sealed class IdentityOrder : IComparer<ConfigUnsupportedReason>
    {
        public static IdentityOrder Instance { get; } = new();

        public int Compare(ConfigUnsupportedReason? x, ConfigUnsupportedReason? y)
        {
            ArgumentNullException.ThrowIfNull(x);
            ArgumentNullException.ThrowIfNull(y);
            int c = Utf8Order.Instance.Compare(x.Key, y.Key);
            if (c == 0)
            {
                c = Utf8Order.Instance.Compare(x.Clause, y.Clause);
            }

            return c != 0 ? c : x.Slot.CompareTo(y.Slot);
        }
    }
}
