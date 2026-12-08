using System;
using System.Collections.Generic;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 逐物体的写出设置：值不同于全局的物体（写了 <see cref="WriterSettingsBuilder.ObjectKeys"/> 的写出类键）另有一份，其余取全局。写出器照原版的切换时点取用：每层开头取本层第一个物体，进入对象片段时取该物体；
/// 裙边、brim、换刀与塔在切换之前写出，沿用上一份〔照 Lix GCode.cpp〕。各头工艺值不同时每个已用头另有一份（<see cref="ByHead"/>），按当前耗材所在头取用（<see cref="ForFilament"/>）。
/// </summary>
internal sealed class ObjectWriterSettings
{
    private readonly WriterSettings _global;
    private readonly IReadOnlyDictionary<int, WriterSettings> _byObject;
    private readonly IReadOnlyDictionary<int, WriterSettings> _byRegion;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<(int Obj, int Region), WriterSettings> _variants = new();
    private readonly ObjectWriterSettings?[]? _heads;
    private readonly IReadOnlyList<int> _filamentHeads = [];

    /// <param name="global">全局写出设置。</param>
    /// <param name="byObject">物体序号 → 该物体的写出设置（只含与全局不同的物体）。</param>
    /// <param name="byRegion">区域配置表项 → 按该表项视图求得的写出设置（只含表项 ≥ 1）；取其区域类速度。</param>
    public ObjectWriterSettings(WriterSettings global, IReadOnlyDictionary<int, WriterSettings> byObject, IReadOnlyDictionary<int, WriterSettings>? byRegion = null)
    {
        _global = global ?? throw new ArgumentNullException(nameof(global));
        _byObject = byObject ?? throw new ArgumentNullException(nameof(byObject));
        _byRegion = byRegion ?? new Dictionary<int, WriterSettings>();
    }

    private ObjectWriterSettings(ObjectWriterSettings first, ObjectWriterSettings?[] heads, IReadOnlyList<int> filamentHeads)
        : this(first._global, first._byObject, first._byRegion)
    {
        _heads = heads;
        _filamentHeads = filamentHeads;
    }

    /// <summary>
    /// 按头的一组：<paramref name="heads"/>[h] 为头 h 的设置（未用的头为 null），<paramref name="filamentHeads"/> 为各耗材所在头。
    /// 不经 <see cref="ForFilament"/> 直接取用时为 <paramref name="first"/> 那一头的。
    /// </summary>
    public static ObjectWriterSettings ByHead(ObjectWriterSettings first, ObjectWriterSettings?[] heads, IReadOnlyList<int> filamentHeads)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(heads);
        ArgumentNullException.ThrowIfNull(filamentHeads);
        return new ObjectWriterSettings(first, heads, filamentHeads);
    }

    /// <summary>各头另有设置（<see cref="ByHead"/>）。</summary>
    public bool PerHead => _heads is not null;

    /// <summary>全局写出设置（物体与区域都未另设时所取）。</summary>
    public WriterSettings Global => _global;

    /// <summary>
    /// 耗材 <paramref name="filament"/> 所在头的一份（同原版换刀时 <c>set_process_slot(process_slot_of(耗材))</c>〔照 Lix GCode.cpp〕）；
    /// 不按头分组时为本身。
    /// </summary>
    public ObjectWriterSettings ForFilament(FilamentId filament)
    {
        if (_heads is null)
        {
            return this;
        }

        int h = filament.Value < _filamentHeads.Count ? _filamentHeads[filament.Value] : -1;
        return h >= 0 && h < _heads.Length && _heads[h] is { } s
            ? s
            : throw new InvalidOperationException("no process settings for the head of filament " + (filament.Value + 1).ToString(System.Globalization.CultureInfo.InvariantCulture) + " (D-MHP-001 1.3)");
    }

    /// <summary>
    /// 路径 <paramref name="path"/> 的写出设置：路径来源登记了区域配置表项且该表项另有设置时，在物体 <paramref name="obj"/> 的设置上换上该表项的区域类速度
    /// （按（物体，表项）缓存，写出器、层时间模型与悬垂先行取同一实例）；否则为物体的设置。
    /// </summary>
    public WriterSettings ForPath(ObjectIndex obj, ExtrusionPath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        WriterSettings os = For(obj);
        if (path.Source?.Config is not Slicing.RegionConfigRef c || !_byRegion.TryGetValue(c.Index, out WriterSettings? own))
        {
            return os;
        }

        return _variants.GetOrAdd((obj.Value, c.Index), _ => WriterSettingsBuilder.RegionVariant(os, own));
    }

    /// <summary>
    /// 路径所在区域配置表项（≥ 1）按该表项视图求得的写出设置；路径未登记表项或在表项 0 时为 null。螺旋花瓶的启用判定按它取区域的 <c>bottom_shell_layers</c>
    /// 〔照 OrcaSlicer GCode.cpp：layer_region->region().config().bottom_shell_layers〕。
    /// </summary>
    public WriterSettings? RegionOwn(ExtrusionPath path)
    {
        ArgumentNullException.ThrowIfNull(path);
        return path.Source?.Config is Slicing.RegionConfigRef c && _byRegion.TryGetValue(c.Index, out WriterSettings? own) ? own : null;
    }

    /// <summary>物体 <paramref name="obj"/> 的写出设置。</summary>
    /// <summary>全局设置或任一物体的设置满足 <paramref name="predicate"/>。</summary>
    public bool Any(Func<WriterSettings, bool> predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        if (_heads is not null)
        {
            return Array.Exists(_heads, h => h is not null && h.Any(predicate));
        }

        if (predicate(_global))
        {
            return true;
        }

        foreach (WriterSettings s in _byObject.Values)
        {
            if (predicate(s))
            {
                return true;
            }
        }

        return false;
    }

    public WriterSettings For(ObjectIndex obj) => _byObject.TryGetValue(obj.Value, out WriterSettings? s) ? s : _global;

    /// <summary>输出层开头的写出设置：本层第一个物体（<see cref="OutputLayer.FirstObject"/>）的〔照 Lix GCode.cpp 按物体次序合并各物体的层〕。</summary>
    public WriterSettings AtLayerStart(OutputLayer layer)
    {
        ArgumentNullException.ThrowIfNull(layer);
        return layer.FirstObject >= 0 ? For(new ObjectIndex(layer.FirstObject)) : _global;
    }
}
