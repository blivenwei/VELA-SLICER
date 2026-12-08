using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Preview;

/// <summary>移动类型（互操作冻结序号）。本版只写 1、2、4、8、9、10。</summary>
internal enum PreviewMove : byte
{
    None = 0,
    Retract = 1,
    Unretract = 2,
    Seam = 3,
    Toolchange = 4,
    ColorChange = 5,
    Pause = 6,
    CustomGcode = 7,
    Travel = 8,
    Wipe = 9,
    Extrude = 10,
}

/// <summary>文件布局常量与冻结枚举。布局与序号是与既有读取方的互操作约定，原样使用。</summary>
internal static class PreviewFormat
{
    public const string LayoutId = "orca.preview.v1.le112.info64.header80";

    /// <summary>文件头总长 80 字节 = 外层头 16 字节 + 摘要（PreviewInfo）64 字节。</summary>
    public const int HeaderSize = 80;

    /// <summary>外层头长度（magic、文件版本、摘要长度、记录长度）。</summary>
    public const int OuterHeaderSize = 16;

    /// <summary>摘要（PreviewInfo）长度，位于文件偏移 16。</summary>
    public const int SummarySize = 64;

    public const int SummaryOffset = OuterHeaderSize;
    public const int RecordSize = 112;

    /// <summary>记录从偏移 80 起紧接文件头，没有分页、索引或文件尾；文件长度恰为 80 + 112·N。</summary>
    public const int RecordsOffset = HeaderSize;

    /// <summary>外层头 magic：ASCII "OCRP"（字节 4F 43 52 50）。</summary>
    public const uint Magic = 0x5052434F;

    /// <summary>外层头文件版本。</summary>
    public const int FileVersion = 1;

    public const uint StructVersion = 1;

    /// <summary>生成代号：读取方只要求非 0；独立输出写 1。</summary>
    public const ulong Generation = 1;

    /// <summary>标志位：位 0（值 1）仅内部段；位 1（值 2）有可绘线段；位 2（值 4）物理喷头未知。</summary>
    public const byte FlagInternalSegment = 1;
    public const byte FlagDrawable = 2;
    public const byte FlagHeadUnknown = 4;

    /// <summary>物理喷头未知时偏移 106 的值。</summary>
    public const byte UnknownHead = 255;

    /// <summary>挤出角色：第一个 <c>;TYPE:</c> 之前的挤出 / 擦拭记录为"自定义"。</summary>
    public const ushort RoleCustom = 18;

    /// <summary>挤出角色序号表：<c>;TYPE:</c> 原文 → 序号。19（混合）、20（哨兵）不得写入文件。</summary>
    public static readonly IReadOnlyDictionary<string, ushort> Roles = new Dictionary<string, ushort>(StringComparer.Ordinal)
    {
        ["Inner wall"] = 1,
        ["Outer wall"] = 2,
        ["Overhang wall"] = 3,
        ["Sparse infill"] = 4,
        ["Internal solid infill"] = 5,
        ["Top surface"] = 6,
        ["Bottom surface"] = 7,
        ["Ironing"] = 8,
        ["Bridge"] = 9,
        ["Internal Bridge"] = 10,
        ["Gap infill"] = 11,
        ["Skirt"] = 12,
        ["Brim"] = 13,
        ["Support"] = 14,
        ["Support interface"] = 15,
        ["Support transition"] = 16,
        ["Prime tower"] = 17,
        ["Custom"] = 18,
    };

    /// <summary>
    /// binary32 字段的唯一写出转换：binary64 → binary32 就近舍入平局取偶（.NET 的显式转换即此），
    /// 结果为 NaN 或 ±∞ 即内部错误，−0 写为 +0。所有 f32 字段都必须经过这里。
    /// </summary>
    public static float ToF32(double value)
    {
        float f = (float)value;
        if (float.IsNaN(f) || float.IsInfinity(f))
        {
            throw new InvalidOperationException("preview binary32 field is not finite");
        }

        return f == 0 ? 0f : f;
    }
}
