using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Config;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Slicing;

namespace SlicerNet.Core.Pipeline.Stages;

/// <summary>
/// 各头范围的零件预查〔Lix Snapmaker_Orca.cpp、BuildVolume.cpp〕：多头机且 <c>extruder_printable_area</c> 有组时，单耗材物体的每个可打印实例（各零件包围盒之并）
/// 不在某头的体积内（外扩 1e-6 mm，Z 0 至该头有效限高；与床相同且限高等于 <c>printable_height</c> 的头恒在内），即把该物体的耗材记入该头的不可打印集。
/// 自动映射时各头的集都非空且交集非空、手动映射时某耗材在所映射头的集里，即 <c>EXTRUDER_AREA_PART</c>（R2，<c>E-SAFETY-REJECT</c>，退出码 3；原版退出码 −66 映射为 3）。
/// </summary>
internal static class ExtruderAreaCheck
{
    public const string Code = "EXTRUDER_AREA_PART";

    /// <summary>本检查按文本读的键（并入 P2 声明）。</summary>
    public static IReadOnlyList<string> TextKeys { get; } = [ExtruderAreas.AreaKey, ExtruderAreas.HeightKey, "filament_map_mode"];

    /// <summary>原版 BuildVolume::SceneEpsilon = EPSILON（1e-4 mm）。</summary>
    private const long SceneEpsilonNm = 100;

    public static void Check(ConfigView view, SupportInputs inputs, ObjectTable objects, List<SupportReason> reasons)
    {
        ArgumentNullException.ThrowIfNull(view);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(objects);
        ArgumentNullException.ThrowIfNull(reasons);
        ExtruderAreas areas = ExtruderAreas.Read(view, (key, value, message) =>
            PipelineFailureException.Unsupported("E-SUP-CONFIG", SupportReason.Of("config", key, value, "E-SUP-CONFIG.key", ("problem", message))));
        if (!areas.MultiHead || areas.AreaCount == 0 || inputs.ObjectFilaments is not { } objectFilaments
            || BedPolygon.Read(view, out _) is not { IsOk: true, Value: Point2[] bed } || view.GetZNm("printable_height") is not { IsOk: true } ph)
        {
            return;
        }

        var unprintable = new SortedSet<int>[areas.AreaCount];
        for (int j = 0; j < unprintable.Length; j++)
        {
            unprintable[j] = [];
        }

        foreach (ObjectInfo obj in objects.Objects)
        {
            int o = obj.Index.Value;
            if (o >= objectFilaments.Count || objectFilaments[o].Count != 1)
            {
                continue; // 原版只判单耗材物体
            }

            foreach (ObjectInstanceInfo inst in obj.Instances)
            {
                if (!Printable(inputs.InstancePrintable, o, inst.Instance.Value))
                {
                    continue;
                }

                Point2 min = objects.Translation.ToBed(inst.Bounds.Min);
                Point2 max = objects.Translation.ToBed(inst.Bounds.Max);
                long top = inst.HeightNm ?? 0;
                for (int j = 0; j < areas.AreaCount; j++)
                {
                    if (!areas.TryHeadVolume(j, bed, ph.Value, out BoundingBox2 box, out long height, out bool same))
                    {
                        return; // 原版任一组为空即整组清空、不判
                    }

                    // 头区域盒 z 从 0 起〔Lix：BuildVolume.cpp〕：沉入床面的实例不在头区域内，与床相同的头除外。
                    bool inside = same || (box.Min.X - SceneEpsilonNm <= min.X && max.X <= box.Max.X + SceneEpsilonNm
                        && box.Min.Y - SceneEpsilonNm <= min.Y && max.Y <= box.Max.Y + SceneEpsilonNm && top <= height + SceneEpsilonNm
                        && inst.BelowBedNm <= SceneEpsilonNm);
                    if (!inside)
                    {
                        unprintable[j].Add(objectFilaments[o][0]);
                    }
                }
            }
        }

        // 混色槽是虚拟的：到喷嘴的是其分量，不可打印集合按分量判〔Lix：ToolOrdering.cpp expand_mixed_slots_in_unprintables〕。
        if (inputs.MixedSlots is { } slots)
        {
            Mixed.FilamentMixer.ExpandMixedSlotsInUnprintables(unprintable, slots.IsMixed, slots.Components);
        }

        string? conflict = null;
        if (Auto(view))
        {
            SortedSet<int>? common = null;
            foreach (SortedSet<int> s in unprintable)
            {
                if (s.Count == 0)
                {
                    common = null;
                    break;
                }

                if (common is null)
                {
                    common = new SortedSet<int>(s);
                }
                else
                {
                    common.IntersectWith(s);
                }
            }

            if (common is { Count: > 0 })
            {
                conflict = "under auto mode filament " + Join(common) + " fits no extruder's printable area";
            }
        }
        else
        {
            var bad = new SortedSet<int>();
            for (int f = 0; f < inputs.FilamentHeads.Count; f++)
            {
                int h = inputs.FilamentHeads[f];
                if (h >= 0 && h < unprintable.Length && unprintable[h].Contains(f))
                {
                    bad.Add(f);
                }
            }

            if (bad.Count > 0)
            {
                conflict = "under manual mode filament " + Join(bad) + " is mapped to an extruder whose printable area does not hold its objects";
            }
        }

        if (conflict is not null)
        {
            // 原版 CLI 文本：some filaments can not be mapped under auto / manual mode for multi extruder printer（退出码 −66）
            reasons.Add(SupportReason.Of("model", Code, "Some filaments can not be mapped for the multi-extruder printer (original exit code -66): " + conflict, Code) with
            {
                Hint = SafetyHints.Build(SafetyHints.ExtruderAreaPart, new Dictionary<string, string>()),
            });
        }
    }

    /// <summary>原版 <c>mode &lt; fmmManual</c>：Auto For Flush、Auto For Match（含旧值 Auto）。读不出按手动（逐耗材判）。</summary>
    private static bool Auto(ConfigView view) =>
        view.GetText("filament_map_mode") is { IsOk: true } m && m.Value.Trim().Trim('"') is "Auto For Flush" or "Auto For Match" or "Auto";

    private static bool Printable(IReadOnlyList<IReadOnlyList<bool>> printable, int o, int instance) =>
        o >= printable.Count || instance >= printable[o].Count || printable[o][instance];

    private static string Join(SortedSet<int> filaments)
    {
        var parts = new List<string>(filaments.Count);
        foreach (int f in filaments)
        {
            parts.Add((f + 1).ToString(CultureInfo.InvariantCulture));
        }

        return string.Join(", ", parts);
    }
}
