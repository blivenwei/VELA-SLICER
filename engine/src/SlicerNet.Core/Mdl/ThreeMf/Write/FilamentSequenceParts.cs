using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// 工程 3MF 的 <c>Metadata/filament_sequence.json</c>〔Lix bbs_3mf.cpp <c>_add_filament_sequence_file_to_archive</c>：写出器每块盘恒写一项；
/// 原版 project-save、model-project-save、全量保存都经 <c>store_bbs_3mf</c> 带盘记录写出〕：<paramref name="carrySource"/> 为 true（工程保存且盘集与打开时相同）时
/// 照源包拷贝；否则按原版形式写每块盘的空序列（会话不承载换料 / 换喷嘴序列与最优分配；模型模式的盘记录是新建的，原版同为空序列）。
/// </summary>
public sealed class FilamentSequenceParts(bool carrySource) : IPartPolicy
{
    private const string EntryName = "Metadata/filament_sequence.json";

    public string Name => "filament-sequence";

    public bool Claims(string entryName) => string.Equals(entryName, EntryName, StringComparison.OrdinalIgnoreCase);

    public void Write(PackageWriteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        if (carrySource)
        {
            foreach (string name in context.SourceEntryNames)
            {
                if (Claims(name) && context.TryReadSourceEntry(name, out byte[] bytes))
                {
                    context.AddEntry(EntryName, bytes);
                    return;
                }
            }
        }

        var keys = new SortedSet<string>(StringComparer.Ordinal);
        for (int i = 0; i < context.State.Plates.Length; i++)
        {
            keys.Add("plate_" + (i + 1).ToString(CultureInfo.InvariantCulture));
        }

        if (keys.Count == 0)
        {
            return;
        }

        var sb = new StringBuilder("{");
        foreach (string key in keys)
        {
            sb.Append(sb.Length > 1 ? "," : string.Empty).Append('"').Append(key).Append("\":{\"nozzle_sequence\":[],\"optimal_assignment\":[],\"sequence\":[]}");
        }

        context.AddEntry(EntryName, Encoding.UTF8.GetBytes(sb.Append('}').ToString()));
    }
}
