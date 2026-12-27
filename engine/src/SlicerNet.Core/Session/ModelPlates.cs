using System;
using System.Buffers;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using SlicerNet.Core.Mesh;

namespace SlicerNet.Core.Session;

/// <summary>
/// 模型模式盘编辑的共用件（model-plate-op，之后 arrange-model 也用）：按位置归盘、可编辑的盘记录表、盘随网格换位时带走其实例、报告 JSON 的写法。盘布局见 <see cref="PlateLayout"/>；owned
/// 3MF 的盘记录由写出器按状态的 <see cref="DocumentState.Plates"/>与按位置归盘写出（<c>DocumentSessionHost.WriteOwned</c>，同原版 model_plate_records_from
/// ）。
/// </summary>
public static class ModelPlates
{
    /// <summary>原版 MAX_PLATE_COUNT。</summary>
    public const int MaxPlates = PlateLayout.MaxPlates;

    private static readonly JsonWriterOptions ReportOptions = new() { Indented = false, Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };

    /// <summary>各实例所在的盘（下标同 <c>objects[o].Instances[i]</c>；null 为不在任何盘上）。</summary>
    internal static int?[][] Membership(ImmutableArray<DocumentObject> objects, PlateLayout layout)
    {
        ArgumentNullException.ThrowIfNull(layout);
        var result = new int?[objects.Length][];
        for (int o = 0; o < objects.Length; o++)
        {
            result[o] = new int?[objects[o].Instances.Length];
            for (int i = 0; i < objects[o].Instances.Length; i++)
            {
                result[o][i] = layout.PlateOf(objects[o], objects[o].Instances[i]);
            }
        }

        return result;
    }

    /// <summary>
    /// 场景的盘记录作为 <paramref name="count"/> 条可编辑记录：已有的沿用（同一引用），缺的补空记录（名字空、未锁、无盘层配置），实体 ID 从 <paramref name="nextId"/> 续分；多出的（文件盘数超过 36）不
    /// 要。
    /// </summary>
    internal static ImmutableArray<DocumentPlate>.Builder PlateSet(DocumentState state, int count, ref ulong nextId)
    {
        ArgumentNullException.ThrowIfNull(state);
        ImmutableArray<DocumentPlate>.Builder set = ImmutableArray.CreateBuilder<DocumentPlate>(count);
        for (int k = 0; k < count; k++)
        {
            DocumentPlate plate = k < state.Plates.Length ? state.Plates[k] : EmptyPlate(ref nextId);
            if (k == 0 && state.Plates.IsEmpty && state.SyntheticPlateGcodes is { } synthetic)
            {
                // 合成盘的逐层自定义 G-code 随它的盘记录走，否则建盘记录后丢失。
                plate = plate with { CustomGcodes = synthetic };
            }

            set.Add(plate);
        }

        return set;
    }

    /// <summary>一条新的空盘记录（Lix PartPlateList::create_plate 的新盘）。</summary>
    internal static DocumentPlate EmptyPlate(ref ulong nextId) => new(nextId++, string.Empty, false, DocumentState.EmptySettings);

    /// <summary>各盘是否锁定（盘记录标了锁定；无记录的盘不锁）。</summary>
    internal static bool[] Locks(DocumentState state, int count)
    {
        ArgumentNullException.ThrowIfNull(state);
        var locked = new bool[count];
        for (int k = 0; k < count && k < state.Plates.Length; k++)
        {
            locked[k] = state.Plates[k].Locked;
        }

        return locked;
    }

    /// <summary>
    /// 盘换到新布局的格子并带走其实例（偏移 += 新原点 − 旧原点，只动 x、y）。<paramref name="plateOf"/> 为旧布局下的归盘；<paramref name="newIndex"/> 把旧盘号映到新盘号（负数为该盘没了，其实例移到新布局的停放格）。不在任
    /// 何盘上的实例：在旧停放格里的跟到新停放格，其余不动。没动的对象保持同一引用。
    /// </summary>
    internal static ImmutableArray<DocumentObject> MoveWithPlates(ImmutableArray<DocumentObject> objects, int?[][] plateOf, PlateLayout oldLayout, PlateLayout newLayout, Func<int, int> newIndex)
    {
        ArgumentNullException.ThrowIfNull(plateOf);
        ArgumentNullException.ThrowIfNull(oldLayout);
        ArgumentNullException.ThrowIfNull(newLayout);
        ArgumentNullException.ThrowIfNull(newIndex);
        ImmutableArray<DocumentObject>.Builder? b = null;
        for (int o = 0; o < objects.Length; o++)
        {
            DocumentObject obj = objects[o];
            ImmutableArray<DocumentInstance>.Builder? insts = null;
            for (int i = 0; i < obj.Instances.Length; i++)
            {
                double dx, dy;
                if (plateOf[o][i] is int k)
                {
                    int n = newIndex(k);
                    (double ox, double oy, _) = oldLayout.Origin(k);
                    (double nx, double ny) = n < 0 ? newLayout.Parking : (newLayout.Origin(n).X, newLayout.Origin(n).Y);
                    dx = nx - ox;
                    dy = ny - oy;
                }
                else if (oldLayout.PlateCount != newLayout.PlateCount && oldLayout.InParking(obj, obj.Instances[i]))
                {
                    dx = newLayout.Parking.X - oldLayout.Parking.X;
                    dy = newLayout.Parking.Y - oldLayout.Parking.Y;
                }
                else
                {
                    continue;
                }

                if (dx == 0 && dy == 0)
                {
                    continue;
                }

                insts ??= obj.Instances.ToBuilder();
                Affine34 t = insts[i].Transform;
                insts[i] = insts[i] with { Transform = t with { A03 = t.A03 + dx, A13 = t.A13 + dy } };
            }

            if (insts is not null)
            {
                b ??= objects.ToBuilder();
                b[o] = obj with { Instances = insts.ToImmutable() };
            }
        }

        return b?.ToImmutable() ?? objects;
    }

    /// <summary>
    /// 写一份报告 JSON（紧凑、UTF-8 原样）。原版报告是 nlohmann::json 对象（std::map，按键名字节序输出），调用方须按键名字节序写各键。
    /// </summary>
    public static string Report(Action<Utf8JsonWriter> write)
    {
        ArgumentNullException.ThrowIfNull(write);
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var w = new Utf8JsonWriter(buffer, ReportOptions))
        {
            write(w);
        }

        return Encoding.UTF8.GetString(buffer.WrittenSpan);
    }
}
