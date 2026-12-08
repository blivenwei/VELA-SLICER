using System;

namespace SlicerNet.Core.GCode;

/// <summary>
/// U1 主机能否按生成行认出切片软件（W-GC-015）。主机按文件头逐个试已知切片软件，我方文件格式只有 PrusaSlicer 一族的解析认得；认出时主机才读出喷嘴直径等元数据交固件做开印前不符检查
/// 〔读取方 u1-moonraker <c>components/file_manager/metadata.py</c>〕。名字之后要有空白、其后还要有空白加 <c>on</c>；BambuStudio 只要求名字出现。本判断只看生成行，头块其余行不含这些名字。
/// </summary>
internal static class U1HostGenerator
{
    /// <summary>其后须跟空格的已知名字（主机的写法里空白记为一个空格；软件名只含可打印 ASCII）。</summary>
    private static readonly string[] SpaceFollowed =
    [
        "PrusaSlicer", "SuperSlicer", "OrcaSlicer", "MomentSlicer", "SliCR-3D", "A3dp-Slicer", "QIDISlicer", "Snapmaker Orca", "Slic3r Prusa Edition",
    ];

    public static bool Recognized(string softwareName, string version)
    {
        ArgumentNullException.ThrowIfNull(softwareName);
        ArgumentNullException.ThrowIfNull(version);

        // 生成行到 "on" 为止的部分；其后的日期时间不含 " on"。
        string text = softwareName + " " + version + " on";
        if (text.Contains("BambuStudio", StringComparison.Ordinal))
        {
            return true;
        }

        foreach (string name in SpaceFollowed)
        {
            if (FollowedByOn(text, name + " ", digit: false))
            {
                return true;
            }
        }

        // Slic3r：名字后为空格再跟数字（主机写法 <c>Slic3r\s(\d.*)\son</c>）。
        return FollowedByOn(text, "Slic3r ", digit: true);
    }

    /// <summary>
    /// 主机写法 <c>名字\s(.*)\son</c>：<paramref name="lead"/>（名字连同其后的空格）出现之后，还有一处 " on"
    /// （名字后的空格不能同时充当 "on" 前的空白）；<paramref name="digit"/> 时 lead 之后紧跟数字。
    /// </summary>
    private static bool FollowedByOn(string text, string lead, bool digit)
    {
        for (int i = text.IndexOf(lead, StringComparison.Ordinal); i >= 0; i = text.IndexOf(lead, i + 1, StringComparison.Ordinal))
        {
            int rest = i + lead.Length;
            if ((!digit || (rest < text.Length && char.IsAsciiDigit(text[rest]))) && text.IndexOf(" on", rest, StringComparison.Ordinal) >= 0)
            {
                return true;
            }
        }

        return false;
    }
}
