using System;
using SlicerNet.Core.Numerics;

namespace SlicerNet.Core.Pipeline.Stages;

internal static class ConfigMm
{
    /// <summary>
    /// 长度（mm）化为 nm：取整同 <see cref="LengthConversion.ParseMm"/>（全引擎唯一的工具）。不合文法、非有限、越界为 null。
    /// 调用方读的都是原版的 float 键：尾随一个 % 照原版略去、按数读（Lix <c>Config.hpp</c>）；线宽等可写百分数的键由调用方先行处理。
    /// </summary>
    internal static long? Nm(string e, string key)
    {
        ReadOnlySpan<char> t = e.EndsWith('%') ? e.AsSpan(0, e.Length - 1) : e.AsSpan();
        if (t.Contains('%'))
        {
            return null;
        }

        try
        {
            ConversionResult r = LengthConversion.ParseMm(t, key);
            return r.IsOk ? r.Value : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }
}
