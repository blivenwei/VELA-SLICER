using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Config;

/// <summary>盘上下文：所选盘的 <c>plater_id</c> 与盘向量下标 <see cref="Index"/> = <c>plater_id</c> − 1。非 3MF 输入为盘 1（由 P1 显式构造，不是缺省值）。<see
/// cref="ConfigView"/> 的构造函数把它作为必填参数，漏传即内部错误。</summary>
public sealed record PlateContext
{
    private PlateContext(int plateId) => PlateId = plateId;

    /// <summary>所选盘的 <c>plater_id</c>（从 1 起；盘号不连续时照原值，不按盘表序号）。</summary>
    public int PlateId { get; }

    /// <summary>盘向量的下标（从 0 起）。</summary>
    public int Index => PlateId - 1;

    /// <summary>盘 <paramref name="plateId"/> 的上下文；<paramref name="plateId"/> &lt; 1 为编程错误。</summary>
    public static PlateContext Of(int plateId) =>
        plateId >= 1 ? new PlateContext(plateId) : throw new ArgumentOutOfRangeException(nameof(plateId), "plater_id starts at 1");
}

/// <summary>盘向量的一次取值：键、元素个数、实际所取下标、是否越界回落第 0 个元素、所取元素（去首尾空白）。元素个数为 0 时 <see cref="Text"/> 为 null；整键缺省时 <see cref="Missing"/> 为真。</summary>
public readonly record struct PlateVectorElement(string Key, int Count, int Index, bool FellBack, string? Text, bool Missing = false);

/// <summary>
/// 盘向量键（<see cref="VectorExpansion.PerPlate"/>；本期只有 <c>wipe_tower_x</c>、<c>wipe_tower_y</c>）的切分与按盘取元素：值文本按 <c>,</c> 切分、
/// 每项去首尾空白（<c>;</c> 不是分隔符）；空文本或缺键为 0 个元素。下标 i = <c>plater_id</c> − 1 不小于元素个数时照原版取第 0 个元素〔Lix：<c>Config.hpp</c> <c>get_at</c>〕。
/// P1、P2、P7t、P8 与回退前预检都经这里取值，不各写一份。
/// </summary>
public static class PlateVector
{
    /// <summary>值文本的元素（按 <c>,</c> 切分、去首尾空白）；null 或空文本为 0 个元素。</summary>
    public static IReadOnlyList<string> Elements(string? lineText)
    {
        if (string.IsNullOrEmpty(lineText))
        {
            return [];
        }

        string[] parts = lineText.Split(',');
        for (int i = 0; i < parts.Length; i++)
        {
            parts[i] = parts[i].Trim();
        }

        return parts;
    }

    /// <summary>按 <paramref name="plate"/> 取 <paramref name="key"/> 的元素（越界取第 0 个，<see cref="PlateVectorElement.FellBack"/> 为真；元素个数为 0 时为假）；<paramref name="lineText"/> 为 null 表示缺键。</summary>
    public static PlateVectorElement Select(string key, string? lineText, PlateContext plate)
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(plate);
        IReadOnlyList<string> e = Elements(lineText);
        if (e.Count == 0)
        {
            // 元素个数为 0 不算越界回落：没有第 0 个元素可写，I-TC-WTPOS-FALLBACK / W-TC-014 不发；空向量由 E-TC-006 / 缺键出口处理。
            return new PlateVectorElement(key, 0, plate.Index, false, null, Missing: lineText is null);
        }

        bool fellBack = plate.Index >= e.Count;
        int i = fellBack ? 0 : plate.Index;
        return new PlateVectorElement(key, e.Count, i, fellBack, e[i]);
    }
}
