using System;
using System.Collections.Generic;
using SlicerNet.Core.Session;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// 贴花条目策略：认领 <c>Metadata/u1_decals.json</c> 与 <c>Metadata/u1_decals.detached-*.json</c>，按会话写出；读入时脱钩的条目原字节写回。
/// 写出前校验写出不变量：不满足只可能是代码缺陷，写出失败。派生零件按普通零件写进模型与 <c>model_settings.config</c>（官方 Orca 打开即见完整结果，忽略本条目）。
/// 本版本条目是写出器的最终条目：其余条目全部写完后按它们的（名字、SHA-256）算包封印，读入时先校验。
/// </summary>
public sealed class DecalParts : IPartPolicy
{
    public string Name => "decals";

    public bool Claims(string entryName) => DecalPersistence.IsDecalEntry(entryName);

    public void Write(PackageWriteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        DocumentState state = context.State;
        if (DecalDerivation.CheckInvariants(state) is { } broken)
        {
            throw new ThreeMfWriteException("internal error: " + broken);
        }

        bool current = DecalPersistence.HasCurrent(state);
        if (current)
        {
            context.SetFinalEntry(DecalPersistence.MainEntry, written => DecalPersistence.Write(state, DecalPersistence.Seal(written)));
        }

        foreach ((string name, byte[] bytes) in DecalPersistence.DetachedLayout(state.DetachedDecalEntries, current))
        {
            context.AddEntry(name, bytes);
        }
    }
}
