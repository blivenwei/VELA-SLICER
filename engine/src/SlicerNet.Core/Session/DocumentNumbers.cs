using System;
using System.Collections.Immutable;

namespace SlicerNet.Core.Session;

/// <summary>
/// 一份 3MF 里各对象、零件、副本、贴花的会话编号，按 <see cref="DocumentImport.AssignIds"/> 的分配次序。会话给写出和读入的每份文件各记一份；
/// 切片与撤销再读同一份文件时取回，编号不变（D-SES-001 第 10 节）。原版切片照抄界面的模型连同 ID，撤销栈按 ID 存取，两处都不换编号
/// 〔Bambu Studio 2.9.2.62 PrintApply.cpp 1726、1873–1874，Model.cpp 1332–1336，UndoRedo.cpp 834–858〕。
/// </summary>
public sealed class DocumentNumbers
{
    private readonly ImmutableArray<ulong> ids;

    /// <summary>每个对象三项：零件、副本、贴花的个数。</summary>
    private readonly ImmutableArray<int> counts;

    private DocumentNumbers(ImmutableArray<ulong> ids, ImmutableArray<int> counts)
    {
        this.ids = ids;
        this.counts = counts;
    }

    public static DocumentNumbers Of(ImmutableArray<DocumentObject> objects)
    {
        var ids = ImmutableArray.CreateBuilder<ulong>();
        foreach (DocumentObject o in objects)
        {
            ids.Add(o.Id);
            foreach (DocumentVolume v in o.Volumes)
            {
                ids.Add(v.Id);
            }

            foreach (DocumentInstance k in o.Instances)
            {
                ids.Add(k.Id);
            }

            foreach (DocumentDecal d in Decals(o))
            {
                ids.Add(d.Id);
            }
        }

        return new DocumentNumbers(ids.ToImmutable(), Counts(objects));
    }

    /// <summary>对象个数与每个对象的零件、副本、贴花个数都与 <paramref name="objects"/> 相同时返回全部编号；有一处不同就返回空（全部换新，不猜哪个对哪个）。</summary>
    internal ImmutableArray<ulong> For(ImmutableArray<DocumentObject> objects) => counts.AsSpan().SequenceEqual(Counts(objects).AsSpan()) ? ids : [];

    /// <summary>两份编号逐项相同（只动摆放、设置的编辑写出的文件编号不变，会话共用一份）。</summary>
    public bool SameAs(DocumentNumbers other)
    {
        ArgumentNullException.ThrowIfNull(other);
        return ids.AsSpan().SequenceEqual(other.ids.AsSpan()) && counts.AsSpan().SequenceEqual(other.counts.AsSpan());
    }

    private static ImmutableArray<int> Counts(ImmutableArray<DocumentObject> objects)
    {
        var counts = ImmutableArray.CreateBuilder<int>(3 * objects.Length);
        foreach (DocumentObject o in objects)
        {
            counts.Add(o.Volumes.Length);
            counts.Add(o.Instances.Length);
            counts.Add(Decals(o).Length);
        }

        return counts.MoveToImmutable();
    }

    private static ImmutableArray<DocumentDecal> Decals(DocumentObject o) => o.Decals.IsDefault ? [] : o.Decals;
}
