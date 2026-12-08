using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using SlicerNet.Core.Mdl.Zip;
using SlicerNet.Core.Session;

namespace SlicerNet.Core.Mdl.ThreeMf.Write;

/// <summary>
/// 浮雕 SVG 条目策略：只认领被某个零件 <see cref="EmbossPassthrough.Files"/> 记录的路径（当前状态与导入时状态的零件），写出当前状态全部零件
/// <c>Files</c> 的并集（按写出器的折叠名去重）。源包里未被浮雕引用的 <c>3D/*.svg</c> 等条目不认领、照现有规则原样复制；零件删了，它引用过的条目不再带
/// （同原版只为有 <c>emboss_shape</c> 的零件写文件〔Lix bbs_3mf.cpp〕）。同一折叠名两份不同字节（或名字不同）只可能是代码缺陷，写出失败。
/// 原版不为 SVG 登记内容类型，这里也不登记。
/// </summary>
public sealed class EmbossFileParts : IPartPolicy
{
    private readonly HashSet<string> claimed = new(StringComparer.Ordinal);

    public string Name => "emboss-files";

    public bool Claims(string entryName) => claimed.Contains(PartNames.FoldAscii(entryName));

    public void Write(PackageWriteContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        claimed.Clear();
        var written = new Dictionary<string, EmbossFile>(StringComparer.Ordinal);
        foreach (EmbossFile f in Files(context.State))
        {
            string fold = PartNames.FoldAscii(f.Path);
            if (written.TryGetValue(fold, out EmbossFile? prior))
            {
                if (!string.Equals(prior.Path, f.Path, StringComparison.Ordinal) || !prior.Bytes.AsSpan().SequenceEqual(f.Bytes.AsSpan()))
                {
                    throw new ThreeMfWriteException("internal error: two different emboss files share the entry name " + f.Path);
                }

                continue;
            }

            written.Add(fold, f);
            claimed.Add(fold);
            byte[] bytes = [.. f.Bytes];
            context.AddEntry(f.Path, bytes);
        }

        if (context.State.Origin is { } origin)
        {
            foreach (EmbossFile f in Files(origin))
            {
                claimed.Add(PartNames.FoldAscii(f.Path));
            }
        }
    }

    /// <summary>状态里全部零件的透传文件（按对象、零件、文件次序；可有重复）。</summary>
    internal static IEnumerable<EmbossFile> Files(DocumentState state)
    {
        foreach (DocumentObject o in state.Objects)
        {
            foreach (DocumentVolume v in o.Volumes)
            {
                if (v.Emboss is { } e)
                {
                    foreach (EmbossFile f in e.Files)
                    {
                        yield return f;
                    }
                }
            }
        }
    }

    /// <summary>
    /// 状态写出时已占用的条目名：现有零件 <c>Files</c> 的路径 ∪ 源包里写出时会原样复制的条目名（不是写出器自有、不被几何层策略认领、
    /// 不是只被导入时零件引用的浮雕条目）。键为折叠名，值为（实际名字，取字节）。源包读不出时这些条目字节为 null（调用方按"字节不同"处理）。
    /// </summary>
    internal static Dictionary<string, (string Name, Func<byte[]?> Bytes)> Occupied(DocumentState state)
    {
        ArgumentNullException.ThrowIfNull(state);
        var result = new Dictionary<string, (string Name, Func<byte[]?> Bytes)>(StringComparer.Ordinal);
        foreach (EmbossFile f in Files(state))
        {
            string fold = PartNames.FoldAscii(f.Path);
            if (!result.ContainsKey(fold))
            {
                byte[] bytes = [.. f.Bytes];
                result.Add(fold, (f.Path, () => bytes));
            }
        }

        if (state.Source is not { } src)
        {
            return result;
        }

        var originOnly = new HashSet<string>(StringComparer.Ordinal);
        if (state.Origin is { } origin)
        {
            foreach (EmbossFile f in Files(origin))
            {
                originOnly.Add(PartNames.FoldAscii(f.Path));
            }
        }

        SourcePackage? package;
        try
        {
            package = SourcePackage.Open(src);
        }
        catch (ThreeMfWriteException)
        {
            return result; // 源包已变或读不出：写出本身会失败，这里不再追加占用
        }

        PartPolicyTable geometry = PartPolicyTable.Geometry();
        foreach (string name in package.Names)
        {
            string fold = PartNames.FoldAscii(name);
            if (result.ContainsKey(fold) || originOnly.Contains(fold) || ThreeMfPackageWriter.IsWriterOwned(name)
                || geometry.Policies.Any(p => p is not EmbossFileParts && p.Claims(name)))
            {
                continue;
            }

            result.Add(fold, (name, () =>
            {
                try
                {
                    return package.TryRead(name, out byte[] b) ? b : null;
                }
                catch (ThreeMfWriteException)
                {
                    return null;
                }
            }));
        }

        return result;
    }
}
