using System;
using System.Collections.Generic;
using System.Text;

namespace SlicerNet.Core.Config;

/// <summary>Byte order of the UTF-8 encoding, by scalar value so that it does not differ from UTF-16 ordinal order for supplementary
/// characters. Keys are ASCII, where both agree.</summary>
public sealed class Utf8Order : IComparer<string>
{
    public static Utf8Order Instance { get; } = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y))
        {
            return 0;
        }

        if (x is null)
        {
            return -1;
        }

        if (y is null)
        {
            return 1;
        }

        int i = 0;
        int j = 0;
        while (i < x.Length && j < y.Length)
        {
            Rune.DecodeFromUtf16(x.AsSpan(i), out Rune a, out int na);
            Rune.DecodeFromUtf16(y.AsSpan(j), out Rune b, out int nb);
            if (a.Value != b.Value)
            {
                return a.Value < b.Value ? -1 : 1;
            }

            i += na;
            j += nb;
        }

        return (x.Length - i).CompareTo(y.Length - j);
    }
}
