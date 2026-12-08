using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using SlicerNet.Core.Session;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// 工程保存写出的内嵌工艺 / 打印机预设（<see cref="ProjectSave.EmbeddedProcess"/>、<see cref="ProjectSave.EmbeddedPrinter"/>）：会话的工艺是读工程时另建的外部预设（或内嵌预设）、所写工程配置用它的名字时，
/// 照原版把它写成 <c>Metadata/process_settings_N.config</c>〔Snapmaker Orca 2.4.1 Plater.cpp、bbs_3mf.cpp〕，重开时凭它认出这个名字。
/// 不认领源包条目：工程模式源包的内嵌预设照拷（<paramref name="sourcePresetsKept"/> 为 true，序号避开它们、已有同名工艺预设时不写），
/// 模型模式源包的内嵌预设由 <see cref="ProjectArtefactParts"/> 丢弃。
/// </summary>
public sealed class EmbeddedProcessParts(byte[]? projectSettings, bool sourcePresetsKept) : IPartPolicy
{
    public string Name => "embedded-process";

    public bool Claims(string entryName) => false;

    public void Write(PackageWriteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        var entries = new List<string>();
        ImmutableArray<ProjectEmbeddedPreset>.Builder presets = ImmutableArray.CreateBuilder<ProjectEmbeddedPreset>();
        if (sourcePresetsKept)
        {
            foreach (string name in context.SourceEntryNames)
            {
                entries.Add(name);
                string normalised = name.Replace('\\', '/');
                if (ProjectArchiveFacts.EmbeddedType(normalised) is var type and not 0 && context.TryReadSourceEntry(name, out byte[] bytes))
                {
                    ProjectArchiveFacts.AddEmbedded(presets, bytes, type);
                }
            }
        }

        if (ProjectSave.EmbeddedProcess(context.State, projectSettings, context.Generator.OrcaFormatVersion, entries, presets.ToImmutable()) is { } embedded)
        {
            context.AddEntry(embedded.Entry, embedded.Bytes);
        }

        // 打印机同理（machine_settings_N.config，原版 get_current_project_embedded_presets 含打印机）。
        if (ProjectSave.EmbeddedPrinter(context.State, projectSettings, context.Generator.OrcaFormatVersion, entries, presets.ToImmutable()) is { } printer)
        {
            context.AddEntry(printer.Entry, printer.Bytes);
        }
    }
}
