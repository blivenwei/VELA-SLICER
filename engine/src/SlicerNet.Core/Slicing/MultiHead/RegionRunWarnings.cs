using System;
using System.Collections.Generic;
using System.Globalization;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.Slicing.MultiHead;

/// <summary>按区域合层的 validate 告警一条：<see cref="Kind"/> 为原版告警标志（同类全作业只报一次），<see cref="Code"/> 为消息码，
/// <see cref="ObjectIndex"/> 为首次报出该类的物体（场景物体序号；切片应答据此写 <c>objectIndex</c>，场景校验据此写 objectName），未定时为 −1。</summary>
internal readonly record struct RegionRunWarning(int Kind, string Code, Messages.MessageText Text, int ObjectIndex = -1);

internal static partial class RegionRunPass
{
    /// <summary>告警类（原版 <c>warned_*</c> 标志〔Lix Print.cpp〕）。</summary>
    internal const int WarnIgnoredFeature = 0, WarnPitchFallback = 1, WarnWallAdjust = 2, WarnWallConflict = 3, WarnAboveMax = 4, WarnBelowMin = 5, WarnUnhonored = 6, WarnKinds = 7;

    /// <summary>一个打印区域的 validate 告警〔Lix Print.cpp〕：照原版用切片同一组倍数规则推算各类实际层高，
    /// 依次判 A 忽略的特征首选层高、B 喷嘴过小退回、C 墙层高调整、D 墙首选层高不一致、E 超最大层高、F 低于最小层高、G 首选层高未能全部满足。<paramref name="warned"/> 为全作业已报的类；
    /// 墙耗材首选层高不合规时原版 validate 以错误中止（P2 MTV-1 / MTV-2），这里不再判后续告警。</summary>
    private static void ValidateWarnings(GridPlan grid, SliceSettings settings, RegionRunViews views, int entry, RoleFilaments roles, long go, bool[] warned, List<RegionRunWarning> into, int obj)
    {
        RegionConfig c = ConfigOf(views, entry);
        int count = settings.Filaments.Count;
        HeadLayerInput? HeadOf(FilamentId f) =>
            f.Value >= 0 && f.Value < count && grid.HeadInputs.TryGetValue(settings.Filaments.ToolOf(f).Value, out HeadLayerInput h) ? h : null;
        long Nozzle(FilamentId f) => HeadOf(f)?.NozzleNm ?? long.MaxValue;

        int Conforming(FilamentId f, long e)
        {
            long n = (long)Numerics.Rounding.HalfUp((Int128)e, go);
            return e >= go - EpsilonNm && Math.Abs(e - (n * go)) <= EpsilonNm && e <= Nozzle(f) + EpsilonNm ? (int)Math.Max(1, n) : 0;
        }

        void Warn(int kind, string code, params Messages.MessageArg[] args)
        {
            warned[kind] = true;
            into.Add(new RegionRunWarning(kind, code, Messages.MessageTable.Text(code, args), obj));
        }

        var lattice = new List<FilamentId>();
        bool noMixed = PitchFilaments(grid, settings.Filaments, c, roles, lattice, out bool fromFeatures);
        bool wallPrefsDisagree = false;
        int regionMultiplier = 0;
        foreach (FilamentId f in lattice)
        {
            long e = Preferred(grid, settings.Filaments, f);
            if (e <= 0)
            {
                continue;
            }

            int m = Conforming(f, e);
            if (m == 0)
            {
                if (!fromFeatures)
                {
                    return; // 墙耗材首选层高不合规：原版以错误中止
                }

                if (!warned[WarnIgnoredFeature])
                {
                    Warn(WarnIgnoredFeature, "W-RLH-001", ("extruder", Int(settings.Filaments.ToolOf(f).Value + 1)), ("height", Mm(e)), ("layer", Mm(go)));
                }

                continue;
            }

            if (fromFeatures && m <= 1)
            {
                continue;
            }

            if (regionMultiplier == 0)
            {
                regionMultiplier = m;
            }
            else if (regionMultiplier != m)
            {
                wallPrefsDisagree |= !fromFeatures;
                regionMultiplier = 1;
                break;
            }
        }

        if (regionMultiplier == 0 || !noMixed)
        {
            regionMultiplier = 1;
        }

        bool solidCombined = Math.Abs(c.SparseDensity - 100.0) < 1e-4;
        bool PrintsOuter(FilamentId f) => c.WallLoops > 0 && f == roles.OuterWall;
        bool PrintsInner(FilamentId f) => c.WallLoops > 0 && PrintsInnerWalls(c) && f == roles.InnerWall;
        bool PrintsWalls(FilamentId f) => PrintsOuter(f) || PrintsInner(f);
        bool PrintsTop(FilamentId f) => c.TopShells > 0 && f == roles.Top;
        bool PrintsBottom(FilamentId f) => c.BottomShells > 0 && f == roles.Bottom;
        bool PrintsSolid(FilamentId f) => !solidCombined && f == roles.Solid;
        bool PrintsPitchFeatures(FilamentId f) => PrintsWalls(f) || PrintsTop(f) || PrintsBottom(f) || PrintsSolid(f);
        bool PrintsNothing(FilamentId f) => solidCombined && f == roles.Sparse && f != roles.Solid && f != roles.Top && f != roles.Bottom && f != roles.OuterWall && f != roles.InnerWall;

        int topCandidate = 1;
        if (c.TopShells > 0 && TopSurfaceDensity(views, entry) >= 100.0 - 1e-4 && roles.Top.Value < count)
        {
            int m = Conforming(roles.Top, Math.Max(0, Preferred(grid, settings.Filaments, roles.Top)));
            topCandidate = m > 1 ? m : 1;
        }

        int solidCandidate = 1;
        if (!solidCombined && roles.Solid.Value < count)
        {
            int m = Conforming(roles.Solid, Math.Max(0, Preferred(grid, settings.Filaments, roles.Solid)));
            solidCandidate = m > 1 ? m : 1;
        }

        if (!WallEffective(grid, settings.Filaments, c, roles, go, out int effOuter, out int effInner))
        {
            effOuter = effInner = 0;
        }

        int RawWall(FilamentId f) => Preferred(grid, settings.Filaments, f) > 0 ? FilamentMultiple(grid, settings.Filaments, f, go) : 0;
        bool adjustedOuter = effOuter != 0 && effOuter != RawWall(roles.OuterWall);
        bool adjustedInner = effInner != 0 && effInner != RawWall(roles.InnerWall);
        int wallCandidate = effOuter == 0 || effInner == 0 ? Math.Max(effOuter, effInner) : Math.Min(effOuter, effInner);
        if (wallCandidate > 1)
        {
            long p = wallCandidate * go;
            if (p > Nozzle(roles.OuterWall) + EpsilonNm || (PrintsInnerWalls(c) && p > Nozzle(roles.InnerWall) + EpsilonNm))
            {
                wallCandidate = 1;
            }
        }

        wallCandidate = Math.Max(1, wallCandidate);

        bool coarseOuter = false;
        int splitCoarse = regionMultiplier == 1 ? WallSplitCoarse(grid, settings.Filaments, c, roles, go, out coarseOuter) : 1;
        bool wallSplit = splitCoarse > 1;
        int splitFine = wallSplit ? Math.Min(effOuter, effInner) : 0;

        // 区域用到的耗材（PrintRegion::collect_object_printing_extruders，虚拟混色记 0）另加内墙。
        var used = new List<FilamentId>();
        void Use(FilamentId f) => used.Add(f.Value >= count ? new FilamentId(0) : f);
        if (c.WallLoops > 0)
        {
            Use(roles.OuterWall);
            if (c.WallLoops > 1)
            {
                Use(roles.InnerWall);
            }
        }

        if (c.SparseDensity > 0)
        {
            Use(roles.Sparse);
        }

        if (c.SparseDensity > 0 || c.TopShells > 0 || c.BottomShells > 0)
        {
            Use(roles.Solid);
        }

        if (c.TopShells > 0)
        {
            Use(roles.Top);
        }

        if (c.BottomShells > 0)
        {
            Use(roles.Bottom);
        }

        if (PrintsInnerWalls(c) && !used.Contains(roles.InnerWall))
        {
            used.Add(roles.InnerWall);
        }

        // B 喷嘴过小退回。
        if (regionMultiplier > 1)
        {
            foreach (FilamentId f in used)
            {
                if (PrintsNothing(f))
                {
                    continue;
                }

                long pitch = regionMultiplier * go;
                if (pitch > Nozzle(f) + EpsilonNm)
                {
                    if (!warned[WarnPitchFallback] && (fromFeatures ? topCandidate != regionMultiplier : wallCandidate != regionMultiplier))
                    {
                        Warn(WarnPitchFallback, PrintsWalls(f) ? "W-RLH-002" : "W-RLH-003", ("pitch", Mm(pitch)), ("filament", Int(f.Value + 1)));
                    }

                    regionMultiplier = 1;
                    break;
                }
            }
        }

        int wallMultiplier = regionMultiplier == 1 ? wallCandidate : 1;

        // C 墙层高调整结果。
        if ((adjustedOuter || adjustedInner) && !warned[WarnWallAdjust])
        {
            FilamentId adjusted = adjustedOuter ? roles.OuterWall : roles.InnerWall;
            Warn(WarnWallAdjust, "W-RLH-004", ("filament", Int(adjusted.Value + 1)), ("preferred", Mm(Preferred(grid, settings.Filaments, adjusted))),
                ("adjusted", Mm((adjustedOuter ? effOuter : effInner) * go)));
        }

        // D 墙首选层高不一致。
        if (wallPrefsDisagree && !wallSplit && !adjustedOuter && !adjustedInner && !warned[WarnWallConflict])
        {
            if (wallMultiplier > 1)
            {
                Warn(WarnWallConflict, "W-RLH-005", ("height", Mm(wallMultiplier * go)));
            }
            else
            {
                Warn(WarnWallConflict, "W-RLH-006");
            }
        }

        // E 超最大层高：max_layer_height 为 0 不限。
        void AboveMax(long pitch, FilamentId f)
        {
            long max = HeadOf(f)?.MaxLayerNm ?? 0;
            if (warned[WarnAboveMax] || max <= EpsilonNm || pitch <= max + EpsilonNm)
            {
                return;
            }

            Warn(WarnAboveMax, "W-RLH-007", ("pitch", Mm(pitch)), ("filament", Int(f.Value + 1)), ("max", Mm(max)));
        }

        long regionPitch = regionMultiplier * go;
        long mergedWall = wallMultiplier > 1 ? wallMultiplier * go : regionPitch;
        long outerWallHeight = wallSplit ? (coarseOuter ? splitCoarse : splitFine) * go : mergedWall;
        long innerWallHeight = wallSplit ? (coarseOuter ? splitFine : splitCoarse) * go : mergedWall;
        if (regionMultiplier > 1 || wallMultiplier > 1 || wallSplit)
        {
            foreach (FilamentId f in used)
            {
                if (PrintsNothing(f))
                {
                    continue;
                }

                long pitch = regionPitch;
                if (regionMultiplier == 1)
                {
                    if (!PrintsWalls(f))
                    {
                        continue;
                    }

                    pitch = PrintsOuter(f) ? outerWallHeight : innerWallHeight;
                }

                AboveMax(pitch, f);
            }
        }

        long combinedInfillHeight = 0;
        FilamentId combinedInfillFilament = default;
        if (regionMultiplier == 1 && c.SparseDensity > 0)
        {
            FilamentId f = solidCombined ? roles.Solid : roles.Sparse;
            long preferred = Preferred(grid, settings.Filaments, f);
            if (preferred > go + EpsilonNm)
            {
                FilamentId f0 = f.Value >= count ? new FilamentId(0) : f;
                long cap = Math.Min(preferred, Nozzle(f0));
                combinedInfillHeight = (long)Math.Floor(((double)cap / go) + 1e-4) * go;
                combinedInfillFilament = f0;
                AboveMax(combinedInfillHeight, f0);
            }
        }

        int topMultiplier = regionMultiplier == 1 ? topCandidate : 1;
        if (topMultiplier > 1)
        {
            AboveMax(topMultiplier * go, roles.Top);
        }

        int solidMultiplier = regionMultiplier == 1 ? solidCandidate : 1;
        if (solidMultiplier > 1)
        {
            AboveMax(solidMultiplier * go, roles.Solid);
        }

        long topPrintHeight = topMultiplier > 1 ? topMultiplier * go : regionPitch;
        long solidPrintHeight = solidMultiplier > 1 ? solidMultiplier * go : regionPitch;
        long LowestFeatureHeight(FilamentId f)
        {
            long h = long.MaxValue;
            if (PrintsOuter(f))
            {
                h = Math.Min(h, outerWallHeight);
            }

            if (PrintsInner(f))
            {
                h = Math.Min(h, innerWallHeight);
            }

            if (PrintsTop(f))
            {
                h = Math.Min(h, topPrintHeight);
            }

            if (PrintsBottom(f))
            {
                h = Math.Min(h, regionPitch);
            }

            if (PrintsSolid(f))
            {
                h = Math.Min(h, solidPrintHeight);
            }

            return h == long.MaxValue ? regionPitch : h;
        }

        bool combined = combinedInfillHeight > 0;

        // F 低于最小层高：只在有头设了首选层高时。
        if (!warned[WarnBelowMin] && HeightsFeatureActive(grid))
        {
            foreach (FilamentId f in used)
            {
                long min = HeadOf(f)?.MinLayerNm ?? 0;
                if (min <= EpsilonNm || PrintsNothing(f))
                {
                    continue;
                }

                long lowest = LowestFeatureHeight(f);
                bool pitchBelowMin = lowest < min - EpsilonNm;
                bool fallbackBelowMin = (regionMultiplier > 1 || ((wallMultiplier > 1 || wallSplit) && PrintsWalls(f)) || (topMultiplier > 1 && PrintsTop(f)) || (solidMultiplier > 1 && PrintsSolid(f)))
                    && go < min - EpsilonNm;
                if (!pitchBelowMin && !fallbackBelowMin)
                {
                    continue;
                }

                if (combined && f == combinedInfillFilament && combinedInfillHeight >= min - EpsilonNm && !fallbackBelowMin && !PrintsPitchFeatures(f))
                {
                    continue;
                }

                Warn(WarnBelowMin, "W-RLH-008", ("height", Mm(pitchBelowMin ? lowest : go)), ("filament", Int(f.Value + 1)), ("min", Mm(min)));
                break;
            }
        }

        // G 首选层高未能全部满足。
        if (!warned[WarnUnhonored])
        {
            foreach (FilamentId f in used)
            {
                long preferred = Preferred(grid, settings.Filaments, f);
                if (preferred <= 0 || PrintsNothing(f))
                {
                    continue;
                }

                bool reached = combined && f == combinedInfillFilament && combinedInfillHeight >= preferred - EpsilonNm;
                bool combinedCovered = !(combined && f == combinedInfillFilament) || reached;
                if (PrintsPitchFeatures(f))
                {
                    bool honored = combinedCovered;
                    if (PrintsOuter(f))
                    {
                        honored &= adjustedOuter || Math.Abs(outerWallHeight - preferred) < EpsilonNm;
                    }

                    if (PrintsInner(f))
                    {
                        honored &= adjustedInner || Math.Abs(innerWallHeight - preferred) < EpsilonNm;
                    }

                    if (PrintsTop(f))
                    {
                        honored &= Math.Abs(topPrintHeight - preferred) < EpsilonNm;
                    }

                    if (PrintsBottom(f))
                    {
                        honored &= Math.Abs(regionPitch - preferred) < EpsilonNm;
                    }

                    if (PrintsSolid(f))
                    {
                        honored &= Math.Abs(solidPrintHeight - preferred) < EpsilonNm;
                    }

                    if (honored)
                    {
                        continue;
                    }
                }
                else if (Math.Abs(preferred - regionPitch) < EpsilonNm || reached)
                {
                    continue;
                }

                Warn(WarnUnhonored, "W-RLH-009");
                break;
            }
        }
    }

    /// <summary>has_extruder_layer_heights：有头的首选层高非 0。</summary>
    private static bool HeightsFeatureActive(GridPlan grid)
    {
        foreach (long e in grid.AllEffective.Values)
        {
            if (e != 0)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary><c>top_surface_density</c>（%，文本键，同 P6 <c>InfillConfig</c> 的读法）；缺键或读不出按 100（读不出由 P6 判不支持）。</summary>
    private static double TopSurfaceDensity(RegionRunViews views, int entry)
    {
        Config.ConfigRead<string> t = views.InfillView(entry).GetText("top_surface_density");
        return t.IsOk && Pipeline.Stages.SupportRuleEval.TryNumber(t.Value.Trim(), out double x, out bool _) && double.IsFinite(x) ? x : 100.0;
    }

    private static string Mm(long nm) => (nm / 1_000_000m).ToString("0.######", CultureInfo.InvariantCulture);

    private static string Int(int v) => v.ToString(CultureInfo.InvariantCulture);
}
