using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;
using SlicerNet.Core.Mdl.Xml;
using SlicerNet.Core.Mdl.Zip;

namespace SlicerNet.Core.Mdl.ThreeMf;

/// <summary>特征标志的判定，结果只依赖包内容。照原版只看原版读入的内容：未登记条目、模型部件中的非核心元素与属性、风格 A 的未列结构与键原版不读或读入后忽略，不作为"不确定数据"使各项特征报"存在"。</summary>
internal static class FeatureScan
{
    /// <summary>
    /// 原版读入的逐面涂色属性（无前缀，按限定名逐字比较）；值为空串不算涂色〔Lix：bbs_3mf.cpp〕。
    /// <c>face_property</c> 原版读入后切片不用，不算涂色。
    /// </summary>
    private static readonly string[] PaintAttributes = ["paint_color", "paint_fuzzy", "paint_fuzzy_skin", "paint_seam", "paint_supports"];

    internal enum EntryClass
    {
        Known = 0,
        LayerConfigRanges = 1,
        CustomGcode = 2,
        Unknown = 3,
        LayerHeightsProfile = 4,
    }

    /// <param name="entries">全部条目（含目录条目，跳过）。</param>
    /// <param name="parsedModels">本次解析的模型部件名（ASCII 折叠）。</param>
    /// <param name="rootRels">根模型关系部件名（ASCII 折叠）。</param>
    /// <param name="models">解析的模型部件。</param>
    /// <param name="objects">展开后的物体。</param>
    /// <param name="styleB">风格 B：涂色按导入后零件网格上的涂色串判（原版 load_3mf 只读 <c>slic3rpe:</c> 前缀涂色，无前缀属性不读），不扫模型部件的属性。</param>
    public static ModelFeatures Scan(IEnumerable<ZipEntry> entries, HashSet<string> parsedModels, string rootRels, List<ModelPart> models, IReadOnlyList<ModelObject> objects, IReadOnlyList<string>? profileUnusable = null, bool styleB = false)
    {
        var ev = new List<(string Group, string Text)>();
        bool customGcode = false, profile = false;
        foreach (ZipEntry e in entries)
        {
            if (e.IsDirectory)
            {
                continue;
            }

            string f = PartNames.FoldAscii(e.Name);
            switch (parsedModels.Contains(f) || f == rootRels ? EntryClass.Known : Classify(f))
            {
                case EntryClass.LayerConfigRanges:
                    ev.Add(("ranges", "entry-layer-config-ranges: " + e.Name));
                    break;
                case EntryClass.LayerHeightsProfile:
                    profile = true;
                    ev.Add(("profile", "entry-layer-heights-profile: " + e.Name));
                    break;
                case EntryClass.CustomGcode:
                    customGcode = true;
                    ev.Add(("gcode", "entry-custom-gcode: " + e.Name));
                    break;
                case EntryClass.Unknown:
                    // 原版不读的条目（盘切片结果、缩略图、内嵌预设、贴图等）：不读、不影响特征。
                    break;
            }
        }

        PaintKinds paintKinds = PaintKinds.None;
        if (styleB)
        {
            paintKinds = StyleBPaint(objects, ev);
        }
        else
        {
            foreach (ModelPart m in models)
            {
                if (m.Root is not null)
                {
                    paintKinds |= Walk(m.Root, m.Path, ev);
                }
            }
        }

        bool painting = paintKinds != PaintKinds.None;

        bool modifiers = false, unknownKinds = false, blockers = false, enforcers = false;
        foreach (ModelObject o in objects)
        {
            foreach (Part p in o.Parts)
            {
                string where = p.Mesh.PartPath + " object " + o.Id + " part " + p.Id + " ";
                string text = p.KindText.Length == 0 ? "<missing>" : p.KindText;
                if (p.Kind == PartKind.Modifier)
                {
                    modifiers = true;
                    ev.Add(("kind", "part-modifier: " + where + text));
                }
                else if (p.Kind == PartKind.SupportBlocker)
                {
                    blockers = true;
                    ev.Add(("kind", "part-support-blocker: " + where + text));
                }
                else if (p.Kind == PartKind.SupportEnforcer)
                {
                    enforcers = true;
                    ev.Add(("kind", "part-support-enforcer: " + where + text));
                }
                else if (p.Kind == PartKind.NegativeVolume)
                {
                    ev.Add(("kind", "part-negative-volume: " + where + text));
                }
                else if (p.Kind.IsPreciseSeam())
                {
                    ev.Add(("kind", "part-precise-seam: " + where + text));
                }
                else if (p.Kind == PartKind.Unknown)
                {
                    unknownKinds = true;
                    ev.Add(("kind", "part-unknown-type: " + where + text));
                }
            }
        }

        bool ranges = false;
        foreach (ModelObject o in objects)
        {
            foreach (HeightRange r in o.HeightRanges)
            {
                ranges |= r.MinNm < r.MaxNm;
            }
        }

        bool profileUnusableAny = false;
        foreach (string u in profileUnusable ?? [])
        {
            profileUnusableAny = true;
            ev.Add(("profile", "layer-heights-profile: " + u));
        }

        string[] evidence = Evidence(ev);
        return new ModelFeatures(
            hasLayerHeightProfile: profile,
            hasLayerConfigRanges: ranges,
            hasPainting: painting,
            hasSeamData: (paintKinds & PaintKinds.Seam) != 0 || unknownKinds, // 只有多色 / 绒毛 / 支撑涂色不算接缝数据
            hasCustomGcodePerLayer: customGcode,
            hasModifiers: modifiers || unknownKinds,
            hasNegativeVolumes: unknownKinds,
            // 支撑阻断 / 增强体按真实类型置位；未知零件类型仍同时计入两项（fail-closed）。
            hasSupportBlockers: blockers || unknownKinds,
            hasSupportEnforcers: enforcers || unknownKinds,
            hasUnknownPartTypes: unknownKinds,
            evidence: evidence,
            hasUnusableLayerHeightProfile: profileUnusableAny,
            paintKinds: paintKinds);
    }

    internal static EntryClass Classify(string f)
    {
        switch (f)
        {
            case "[content_types].xml":
            case "_rels/.rels":
            case "metadata/model_settings.config":
            case "metadata/project_settings.config":
            case "metadata/slice_info.config":
            case "metadata/cut_information.xml":
            case "metadata/filament_sequence.json":
            case "metadata/slic3r_pe.config":
            case "metadata/prusa_slicer_wipe_tower_information.xml":
            // PrusaSlicer 格式的高度范围条目原版命令行不读（只走 load_bbs_3mf，按名只认 layer_config_ranges.xml），不影响特征〔Lix：Snapmaker_Orca.cpp → Model.cpp；bbs_3mf.cpp〕。
            case "metadata/prusa_slicer_layer_config_ranges.xml":
            // 手绘 brim 耳朵点只在 brim_type = painted 时用，不影响特征。
            case BrimEarPoints.EntryName:
                return EntryClass.Known;
            case "metadata/layer_config_ranges.xml":
                return EntryClass.LayerConfigRanges;
            case LayerHeightsProfile.EntryName:
                return EntryClass.LayerHeightsProfile;
            // PrusaSlicer 的逐层 G-code 条目原版不读，不影响特征。
            case "metadata/prusa_slicer_custom_gcode_per_print_z.xml":
                return EntryClass.Known;
            case CustomGcodePerLayer.EntryName:
                return EntryClass.CustomGcode;
        }

        return Numbered(f, "metadata/plate_", ".png")
            || Numbered(f, "metadata/plate_", "_small.png")
            || Numbered(f, "metadata/plate_no_light_", ".png")
            || Numbered(f, "metadata/top_", ".png")
            || Numbered(f, "metadata/pick_", ".png")
            || Numbered(f, "metadata/plate_", ".gcode")
            || Numbered(f, "metadata/process_settings_", ".config")
            ? EntryClass.Known
            : EntryClass.Unknown;
    }

    // prefix + 十进制数字串（非空）+ suffix。
    private static bool Numbered(string f, string prefix, string suffix)
    {
        if (f.Length <= prefix.Length + suffix.Length || !f.StartsWith(prefix, StringComparison.Ordinal) || !f.EndsWith(suffix, StringComparison.Ordinal))
        {
            return false;
        }

        for (int i = prefix.Length; i < f.Length - suffix.Length; i++)
        {
            if (f[i] is < '0' or > '9')
            {
                return false;
            }
        }

        return true;
    }

    // 模型部件的树（深度由守卫限制在 64 以内，递归有界）。返回是否发现原版读入的逐面涂色。
    private static PaintKinds Walk(XElem e, string path, List<(string, string)> ev)
    {
        PaintKinds painting = PaintKinds.None;
        foreach (object c in e.Children)
        {
            switch (c)
            {
                case XElem k:
                    painting |= Walk(k, path, ev);
                    break;
                case XTriangles t when t.Extras.Any:
                    foreach ((string p, string l, string ns) in t.Extras.Names)
                    {
                        if (p.Length == 0 && ns != XAttr.XmlnsNs && Array.IndexOf(PaintAttributes, l) >= 0 && AnyNonEmpty(t.Extras, l))
                        {
                            painting |= KindOf(l);
                            ev.Add(("paint", "triangle-attribute: " + path + " " + l));
                        }
                    }

                    break;
            }
        }

        return painting;
    }

    // 风格 B 的涂色：零件网格上导入的涂色串（多色 = mmu_segmentation，其余按 OtherPaint 的键），每个零件网格只记一条证据。
    private static PaintKinds StyleBPaint(IReadOnlyList<ModelObject> objects, List<(string Group, string Text)> ev)
    {
        PaintKinds painting = PaintKinds.None;
        foreach (ModelObject o in objects)
        {
            foreach (Part p in o.Parts)
            {
                string where = p.Mesh.PartPath + " object " + o.Id + " part " + p.Id;
                if (p.Mesh.PaintColor is not null)
                {
                    painting |= PaintKinds.Color;
                    ev.Add(("paint", "triangle-attribute: " + where + " mmu_segmentation"));
                }

                foreach (string k in p.Mesh.OtherPaint?.Keys ?? (IEnumerable<string>)[])
                {
                    if (k != "mmu_segmentation")
                    {
                        painting |= KindOf(k);
                        ev.Add(("paint", "triangle-attribute: " + where + " " + k));
                    }
                }
            }
        }

        return painting;
    }

    private static PaintKinds KindOf(string attribute) => attribute switch
    {
        "paint_color" => PaintKinds.Color,
        "paint_seam" => PaintKinds.Seam,
        "paint_supports" => PaintKinds.Supports,
        _ => PaintKinds.Fuzzy, // paint_fuzzy、paint_fuzzy_skin
    };

    // 某个无前缀附加属性在任一三角形上取非空值。
    private static bool AnyNonEmpty(SparseAttributes extras, string local)
    {
        for (int i = 0; i < extras.Count; i++)
        {
            foreach (XAttr a in extras.Of(i))
            {
                if (a.Prefix.Length == 0 && a.LocalName == local && a.Value.Length > 0)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static string[] Evidence(List<(string Group, string Text)> ev)
    {
        var texts = new string[ev.Count];
        for (int i = 0; i < ev.Count; i++)
        {
            texts[i] = ev[i].Text;
        }

        StableSort.Sort(texts, StringComparer.Ordinal);
        var result = new List<string>(texts.Length);
        foreach (string t in texts)
        {
            if (result.Count == 0 || result[^1] != t)
            {
                result.Add(t);
            }
        }

        return [.. result];
    }
}
