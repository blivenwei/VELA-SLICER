using System;
using System.Text;

namespace SlicerNet.Core.Validation.Parsing;

/// <summary>结构标记的种类。</summary>
public enum MarkerKind : byte
{
    /// <summary>不是标记（含行尾注释里的标记字样）。</summary>
    None,

    /// <summary><c>;LAYER_CHANGE</c>。</summary>
    LayerChange,

    /// <summary><c>;TYPE:</c>…，载荷为角色名（去首尾空白）。</summary>
    Type,

    /// <summary><c>;Z:</c>…，载荷为数值文本。</summary>
    Z,

    /// <summary><c>;HEIGHT:</c>…，载荷为数值文本。</summary>
    Height,

    /// <summary><c>; WIPE_TOWER_START</c>。</summary>
    TowerStart,

    /// <summary><c>; WIPE_TOWER_END</c>。</summary>
    TowerEnd,

    /// <summary><c>; CP TOOLCHANGE START</c>。</summary>
    CpStart,

    /// <summary><c>; CP TOOLCHANGE END</c>。</summary>
    CpEnd,

    /// <summary><c>; CP TOOLCHANGE UNLOAD</c>。</summary>
    CpUnload,

    /// <summary><c>; CP TOOLCHANGE WIPE</c>。</summary>
    CpWipe,

    /// <summary><c>; CP EMPTY GRID START</c>（塔稀疏区起；X-AIR.0 塔稀疏区阈值用）。</summary>
    EmptyGridStart,

    /// <summary><c>; CP EMPTY GRID END</c>。</summary>
    EmptyGridEnd,

    /// <summary><c>; CP PRIMING START</c>（起打前预挤区段起；X-AIR.0 / X-FLOW.2 的预挤口径用）。</summary>
    PrimeStart,

    /// <summary><c>; CP PRIMING END</c>。</summary>
    PrimeEnd,

    /// <summary><c>;WIPE_START</c>（擦嘴段起；V-A.9 (k) 子层段收尾用）。</summary>
    WipeStart,

    /// <summary><c>;WIPE_END</c>。</summary>
    WipeEnd,

    /// <summary><c>; local-z phase-b path passes begin</c>（原版 Local-Z 子层段区起，物体标签外；V-A.9 (k) 扩到 Local-Z 用〔Lix 3bd21e04 GCode.cpp〕）。</summary>
    LocalZPassesBegin,

    /// <summary><c>; local-z phase-b path passes end</c>。</summary>
    LocalZPassesEnd,
}

/// <summary>
/// 结构标记的唯一识别口径，解释器、结构索引与各规则共用（同一种标记不得在两处各自解析、一处认一处不认）。
/// 只认独立的注释行（无命令、只有注释）；命令行的行尾注释里出现同样字样不算标记。
/// 注释去掉 <c>;</c> 与首尾空白后匹配，不分大小写（偏严），<c>; wipe_tower_start</c>、<c>;type:</c> 等变体也认。
/// </summary>
public static class Markers
{
    public static MarkerKind Classify(GcodeLine line, out ReadOnlySpan<byte> payload)
    {
        ArgumentNullException.ThrowIfNull(line);
        payload = default;
        if (!line.HasComment || line.Kind != CommandKind.None)
        {
            return MarkerKind.None;
        }

        var c = line.CommentTrimmed;
        if (Ascii.EqualsIgnoreCase(c, "LAYER_CHANGE"u8))
        {
            return MarkerKind.LayerChange;
        }

        if (StartsWithIgnoreCase(c, "TYPE:"u8))
        {
            payload = GcodeLine.Trim(c["TYPE:"u8.Length..]);
            return MarkerKind.Type;
        }

        if (StartsWithIgnoreCase(c, "Z:"u8))
        {
            payload = GcodeLine.Trim(c["Z:"u8.Length..]);
            return MarkerKind.Z;
        }

        if (StartsWithIgnoreCase(c, "HEIGHT:"u8))
        {
            payload = GcodeLine.Trim(c["HEIGHT:"u8.Length..]);
            return MarkerKind.Height;
        }

        if (Ascii.EqualsIgnoreCase(c, "WIPE_TOWER_START"u8))
        {
            return MarkerKind.TowerStart;
        }

        if (Ascii.EqualsIgnoreCase(c, "WIPE_TOWER_END"u8))
        {
            return MarkerKind.TowerEnd;
        }

        if (Ascii.EqualsIgnoreCase(c, "CP TOOLCHANGE START"u8))
        {
            return MarkerKind.CpStart;
        }

        if (Ascii.EqualsIgnoreCase(c, "CP TOOLCHANGE END"u8))
        {
            return MarkerKind.CpEnd;
        }

        if (Ascii.EqualsIgnoreCase(c, "CP TOOLCHANGE UNLOAD"u8))
        {
            return MarkerKind.CpUnload;
        }

        if (Ascii.EqualsIgnoreCase(c, "CP EMPTY GRID START"u8))
        {
            return MarkerKind.EmptyGridStart;
        }

        if (Ascii.EqualsIgnoreCase(c, "CP EMPTY GRID END"u8))
        {
            return MarkerKind.EmptyGridEnd;
        }

        if (Ascii.EqualsIgnoreCase(c, "CP PRIMING START"u8))
        {
            return MarkerKind.PrimeStart;
        }

        if (Ascii.EqualsIgnoreCase(c, "CP PRIMING END"u8))
        {
            return MarkerKind.PrimeEnd;
        }

        if (Ascii.EqualsIgnoreCase(c, "WIPE_START"u8))
        {
            return MarkerKind.WipeStart;
        }

        if (Ascii.EqualsIgnoreCase(c, "WIPE_END"u8))
        {
            return MarkerKind.WipeEnd;
        }

        if (Ascii.EqualsIgnoreCase(c, "local-z phase-b path passes begin"u8))
        {
            return MarkerKind.LocalZPassesBegin;
        }

        if (Ascii.EqualsIgnoreCase(c, "local-z phase-b path passes end"u8))
        {
            return MarkerKind.LocalZPassesEnd;
        }

        return Ascii.EqualsIgnoreCase(c, "CP TOOLCHANGE WIPE"u8) ? MarkerKind.CpWipe : MarkerKind.None;
    }

    private static bool StartsWithIgnoreCase(ReadOnlySpan<byte> c, ReadOnlySpan<byte> prefix) =>
        c.Length >= prefix.Length && Ascii.EqualsIgnoreCase(c[..prefix.Length], prefix);
}
