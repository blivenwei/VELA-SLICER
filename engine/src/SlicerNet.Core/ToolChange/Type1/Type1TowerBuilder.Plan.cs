using System;
using System.Collections.Generic;
using System.Numerics;

namespace SlicerNet.Core.ToolChange.Type1;

/// <summary>塔体规划：<c>plan_toolchange</c>、<c>set_toolchange</c>、分块、块间隙、<c>plan_tower_new</c> 及墙让位点。</summary>
internal sealed partial class Type1TowerBuilder
{
    internal void PlanToolchange(float zPar, float layerHeightPar, int oldTool, int newTool, float wipeVolumeEc, float wipeVolumeNc, float purgeVolume)
    {
        if (_plan.Count == 0 || _plan[^1].Z + WtEpsilon < zPar)
        {
            _plan.Add(new WipeTowerInfo(zPar, layerHeightPar) { StartTool = oldTool });
        }

        if (_firstLayerIdx == -1 && (!_sparseLayersSkipped || oldTool != newTool))
        {
            _firstLayerIdx = _plan.Count - 1;
        }

        if (oldTool == newTool)
        {
            return;
        }

        float depth = 0f;
        float width = _wipeTowerWidth - (2 * _perimeterWidth);
        if (width <= Epsilon)
        {
            return;
        }

        int layerId = _plan.Count - 1;
        float wipeVolume = IsSameExtruder(oldTool, newTool, layerId) && !IsSameNozzle(oldTool, newTool, layerId) ? wipeVolumeNc : wipeVolumeEc;
        float lengthToExtrude = VolumeToLength(wipeVolume, _perimeterWidth, layerHeightPar);
        depth += MathF.Ceiling(lengthToExtrude / width) * _perimeterWidth;
        float filamentChangeLength = !IsSameExtruder(oldTool, newTool, layerId)
            ? (float)_filamentsChangeLength.ExtruderChange[oldTool]
            : (float)_filamentsChangeLength.NozzleChange[oldTool];
        float nozzleChangeDepth = 0;
        float nozzleChangeLength = 0;
        if (IsNeedRamming(oldTool, newTool, layerId))
        {
            double eFlow = NozzleChangeExtrusionFlow(layerHeightPar);
            double length = filamentChangeLength / eFlow;
            int nozzleChangeLineCount = (int)Math.Ceiling(length / (_wipeTowerWidth - (2 * _nozzleChangePerimeterWidth)));
            nozzleChangeDepth = nozzleChangeLineCount * _nozzleChangePerimeterWidth;
            depth += nozzleChangeDepth;
            nozzleChangeLength = (float)length;
        }

        var toolChange = new ToolChangeInfo(oldTool, newTool, depth, 0f, 0f, wipeVolume, lengthToExtrude, purgeVolume)
        {
            NozzleChangeDepth = nozzleChangeDepth,
            NozzleChangeLength = nozzleChangeLength,
        };
        _plan[^1].ToolChanges.Add(toolChange);
    }

    private ToolChangeInfo SetToolchange(int oldTool, int newTool, float layerHeight, float wipeVolume, float purgeVolume, int layerId)
    {
        float depth = 0f;
        float width = _wipeTowerWidth - (2 * _perimeterWidth);
        float nozzleChangeWidth = _wipeTowerWidth - (_nozzleChangePerimeterWidth + _perimeterWidth);
        float lengthToExtrude = VolumeToLength(wipeVolume, _perimeterWidth, layerHeight);
        float toolchangeGapWidth = GetBlockGapWidth(newTool, false);
        float nozzlechangeGapWidth = GetBlockGapWidth(oldTool, true);
        float filamentChangeLength = !IsSameExtruder(oldTool, newTool, layerId)
            ? (float)_filamentsChangeLength.ExtruderChange[oldTool]
            : (float)_filamentsChangeLength.NozzleChange[oldTool];
        depth += MathF.Ceiling(lengthToExtrude / width) * toolchangeGapWidth;

        float nozzleChangeDepth = 0;
        float nozzleChangeLength = 0;
        if (IsNeedRamming(oldTool, newTool, layerId))
        {
            double eFlow = NozzleChangeExtrusionFlow(layerHeight);
            double length = filamentChangeLength / eFlow;
            int nozzleChangeLineCount = (int)Math.Ceiling(length / nozzleChangeWidth);
            nozzleChangeDepth = nozzleChangeLineCount * nozzlechangeGapWidth;
            depth += nozzleChangeDepth;
            nozzleChangeLength = (float)length;
        }

        return new ToolChangeInfo(oldTool, newTool, depth, 0f, 0f, wipeVolume, lengthToExtrude, purgeVolume)
        {
            NozzleChangeDepth = nozzleChangeDepth,
            NozzleChangeLength = nozzleChangeLength,
        };
    }

    /// <summary>返回块下标，无且不建时 −1。</summary>
    private int GetBlockByCategory(int category, bool create)
    {
        for (int i = 0; i < _wipeTowerBlocks.Count; i++)
        {
            if (_wipeTowerBlocks[i].FilamentAdhesivenessCategory == category)
            {
                return i;
            }
        }

        if (create)
        {
            _wipeTowerBlocks.Add(new WipeTowerBlock { BlockId = _wipeTowerBlocks.Count, FilamentAdhesivenessCategory = category });
            return _wipeTowerBlocks.Count - 1;
        }

        return -1;
    }

    private void AddDepthToBlock(int category, float depth, bool isNozzleChange = false)
    {
        List<BlockDepthInfo> layerDepth = _allLayersDepth[_curLayerId];
        BlockDepthInfo? found = layerDepth.Find(item => item.Category == category);
        if (found is not null)
        {
            found.Depth += depth;
            if (isNozzleChange)
            {
                found.NozzleChangeDepth += depth;
            }
        }
        else
        {
            var b = new BlockDepthInfo { Category = category, Depth = depth };
            if (isNozzleChange)
            {
                b.NozzleChangeDepth += depth;
            }

            layerDepth.Add(b);
        }
    }

    private void ResetBlockStatus()
    {
        foreach (WipeTowerBlock block in _wipeTowerBlocks)
        {
            block.CurDepth = block.StartDepth;
            block.LastFilamentChangeId = -1;
            block.LastNozzleChangeId = -1;
        }
    }

    private void SetNozzleLastLayerId()
    {
        for (int idx = 0; idx < _plan.Count; idx++)
        {
            foreach (ToolChangeInfo tc in _plan[idx].ToolChanges)
            {
                if (tc.OldTool >= 0)
                {
                    _lastLayerId[GetExtruderId(tc.OldTool, idx)] = idx;
                }

                _lastLayerId[GetExtruderId(tc.NewTool, idx)] = idx;
            }
        }
    }

    private void UpdateAllLayerDepth(float wipeTowerDepth)
    {
        _wipeTowerDepth = 0f;
        float startOffset = _perimeterWidth;
        float startDepth = startOffset;
        foreach (WipeTowerBlock block in _wipeTowerBlocks)
        {
            block.Depth *= _extraSpacing;
            block.StartDepth = startDepth;
            startDepth += block.Depth;
            _wipeTowerDepth += block.Depth;
            for (int i = 0; i < block.LayerDepths.Count; i++)
            {
                block.LayerDepths[i] *= _extraSpacing;
            }

            // 原版此循环在块循环内：每块都把各层 depth 再乘一次（照原版）。
            foreach (WipeTowerInfo planInfo in _plan)
            {
                planInfo.Depth *= _extraSpacing;
            }
        }

        if (_wipeTowerDepth > 0)
        {
            _wipeTowerDepth += startOffset;
        }

        if (_enableWrappingDetection || _enableTimelapsePrint)
        {
            if (IsApprox(_wipeTowerDepth, 0f))
            {
                _wipeTowerDepth = wipeTowerDepth;
            }

            foreach (WipeTowerInfo planInfo in _plan)
            {
                planInfo.Depth = _wipeTowerDepth;
            }
        }
    }

    /// <summary>第 2、3 步照 libc++ <c>unordered_map</c> 次序建块。</summary>
    private void GenerateWipeTowerBlocks(bool addSolidFlag)
    {
        // 1.
        _allLayersDepth = new List<List<BlockDepthInfo>>(_plan.Count);
        for (int i = 0; i < _plan.Count; i++)
        {
            _allLayersDepth.Add([]);
        }

        _curLayerId = 0;
        foreach (WipeTowerInfo info in _plan)
        {
            foreach (ToolChangeInfo tc in info.ToolChanges)
            {
                if (!IsNeedRamming(tc.OldTool, tc.NewTool, _curLayerId))
                {
                    AddDepthToBlock(GetFilamentCategory(tc.NewTool), tc.RequiredDepth);
                }
                else
                {
                    AddDepthToBlock(GetFilamentCategory(tc.OldTool), tc.NozzleChangeDepth, true);
                    AddDepthToBlock(GetFilamentCategory(tc.NewTool), tc.RequiredDepth - tc.NozzleChangeDepth);
                }
            }

            ++_curLayerId;
        }

        // 2.
        var allLayerCategoryToDepth = new List<LibcxxIntMap<float>>(_plan.Count);
        for (int layerId = 0; layerId < _allLayersDepth.Count; ++layerId)
        {
            var categoryToDepth = new LibcxxIntMap<float>();
            foreach (BlockDepthInfo block in _allLayersDepth[layerId])
            {
                categoryToDepth.Set(block.Category, block.Depth);
            }

            allLayerCategoryToDepth.Add(categoryToDepth);
        }

        // 3.
        _wipeTowerBlocks.Clear();
        for (int layerId = 0; layerId < allLayerCategoryToDepth.Count; ++layerId)
        {
            foreach (KeyValuePair<int, float> kv in allLayerCategoryToDepth[layerId].Items())
            {
                WipeTowerBlock block = _wipeTowerBlocks[GetBlockByCategory(kv.Key, true)];
                if (block.LayerDepths.Count == 0)
                {
                    int n = allLayerCategoryToDepth.Count;
                    block.LayerDepths = [.. new float[n]];
                    Resize(block.FinishDepth, n, 0f);
                    block.LayersType = [.. new LayerType[n]];
                }

                block.Depth = MathF.Max(block.Depth, kv.Value);
                block.LayerDepths[layerId] = kv.Value;
            }
        }

        // 4.
        for (int layerId = _plan.Count - 1; layerId >= 0; --layerId)
        {
            _plan[layerId].Depth = 0;
            foreach (WipeTowerBlock block in _wipeTowerBlocks)
            {
                if (layerId < _plan.Count - 1)
                {
                    block.LayerDepths[layerId] = MathF.Max(block.LayerDepths[layerId], block.LayerDepths[layerId + 1]);
                }

                _plan[layerId].Depth += block.LayerDepths[layerId];
            }
        }

        if (_towerFramework)
        {
            for (int layerId = 1; layerId < _plan.Count; ++layerId)
            {
                _plan[layerId].Depth = 0;
                foreach (WipeTowerBlock block in _wipeTowerBlocks)
                {
                    block.LayerDepths[layerId] = block.LayerDepths[0];
                    _plan[layerId].Depth += block.LayerDepths[layerId];
                }
            }
        }

        if (!addSolidFlag)
        {
            return;
        }

        const int SolidInfillLayerLow = 4;
        var layersUsedTools = new List<HashSet<int>>();
        int firstTool = -1;
        foreach (WipeTowerInfo layer in _plan)
        {
            if (layer.ToolChanges.Count > 0)
            {
                firstTool = layer.ToolChanges[0].OldTool;
                break;
            }
        }

        foreach (WipeTowerInfo info in _plan)
        {
            var usedTools = new HashSet<int>();
            if (info.StartTool >= 0)
            {
                firstTool = info.StartTool;
            }

            if (info.ToolChanges.Count == 0)
            {
                usedTools.Add(GetFilamentCategory(firstTool));
            }
            else
            {
                foreach (ToolChangeInfo tc in info.ToolChanges)
                {
                    usedTools.Add(GetFilamentCategory(tc.OldTool));
                    usedTools.Add(GetFilamentCategory(tc.NewTool));
                }

                firstTool = info.ToolChanges[^1].NewTool;
            }

            layersUsedTools.Add(usedTools);
        }

        foreach (WipeTowerBlock block in _wipeTowerBlocks)
        {
            int cat = block.FilamentAdhesivenessCategory;
            for (int layerId = 0; layerId < allLayerCategoryToDepth.Count; ++layerId)
            {
                float catDepth = allLayerCategoryToDepth[layerId].GetOrAdd(cat, static () => 0f);
                if (catDepth < block.LayerDepths[layerId] - _perimeterWidth)
                {
                    bool curHas = layersUsedTools[layerId].Contains(cat);
                    int layerCount = SolidInfillLayerLow;
                    while (layerCount > 0)
                    {
                        if (layerId + layerCount < allLayerCategoryToDepth.Count)
                        {
                            bool upHas = layersUsedTools[layerId + layerCount].Contains(cat);
                            if (curHas != upHas)
                            {
                                block.LayersType[layerId] = LayerType.Solid;
                                break;
                            }
                        }

                        --layerCount;
                    }
                }

                if (layerId > 0)
                {
                    bool curHas = layersUsedTools[layerId].Contains(cat);
                    bool preHas = layersUsedTools[layerId - 1].Contains(cat);
                    if (curHas != preHas)
                    {
                        block.LayersType[layerId] = LayerType.Contact;
                    }

                    if (block.LayersType[layerId - 1] == LayerType.Contact && block.LayersType[layerId] != LayerType.Contact)
                    {
                        block.LayersType[layerId] = LayerType.ContactUp;
                    }
                }
            }
        }
    }

    private static void Resize<T>(List<T> list, int n, T fill)
    {
        if (list.Count > n)
        {
            list.RemoveRange(n, list.Count - n);
        }

        while (list.Count < n)
        {
            list.Add(fill);
        }
    }

    private struct BlockInfo
    {
        public bool HasRamming;
        public bool HasReverseTravel;
        public float Depth;
    }

    /// <summary><c>block_info</c> 照 libc++ 次序求和、赋值。</summary>
    private void CalcBlockInfillGap()
    {
        var blockInfo = new LibcxxIntMap<BlockInfo>();
        var highBlockInfo = new LibcxxIntMap<BlockInfo>();
        for (int i = _plan.Count - 1; i >= 0; i--)
        {
            foreach (ToolChangeInfo tc in _plan[i].ToolChanges)
            {
                int newTool = tc.NewTool;
                int oldTool = tc.OldTool;
                if (IsNeedRamming(oldTool, newTool, i))
                {
                    bool extruderChange = !IsSameExtruder(newTool, oldTool, i);
                    int oc = _filpar[oldTool].Category;
                    BlockInfo b = blockInfo.GetOrAdd(oc, static () => default);
                    b.HasRamming = true;
                    if (IsNeedReverseTravel(oldTool, extruderChange))
                    {
                        b.HasReverseTravel = true;
                    }

                    b.Depth += tc.NozzleChangeDepth;
                    blockInfo.Set(oc, b);
                }

                int nc = _filpar[newTool].Category;
                BlockInfo nb = blockInfo.GetOrAdd(nc, static () => default);
                nb.Depth += tc.RequiredDepth - tc.NozzleChangeDepth;
                blockInfo.Set(nc, nb);
            }

            foreach (KeyValuePair<int, BlockInfo> kv in ListOf(blockInfo))
            {
                if (highBlockInfo.TryGetValue(kv.Key, out BlockInfo high) && high.Depth > kv.Value.Depth)
                {
                    BlockInfo b = kv.Value;
                    b.Depth = high.Depth;
                    blockInfo.Set(kv.Key, b);
                }
            }

            highBlockInfo.AssignFrom(blockInfo);
            foreach (KeyValuePair<int, BlockInfo> kv in ListOf(blockInfo))
            {
                BlockInfo b = kv.Value;
                b.Depth = 0f;
                blockInfo.Set(kv.Key, b);
            }

            if (i == 0)
            {
                blockInfo.AssignFrom(highBlockInfo);
            }
        }

        float maxDepth = 0f;
        foreach (KeyValuePair<int, BlockInfo> kv in blockInfo.Items())
        {
            maxDepth += kv.Value.Depth;
        }

        float heightToDepth = TowerEstimate.LimitDepthByHeight(_wipeTowerHeight);
        float heightToSpacing = maxDepth > heightToDepth ? 1f : heightToDepth / maxDepth;
        float spacingRatio = _extraSpacing - 1f;
        float extraWidth = spacingRatio * _perimeterWidth;
        float lineGapTol = 2f * _nozzleChangePerimeterWidth;
        foreach (KeyValuePair<int, BlockInfo> kv in blockInfo.Items())
        {
            BlockInfo info = kv.Value;
            if (!info.HasRamming)
            {
                float w = extraWidth + _perimeterWidth;
                _blockInfillGapWidth[kv.Key] = (w, w);
            }
            else if (!info.HasReverseTravel)
            {
                float lineGap = _nozzleChangePerimeterWidth + extraWidth;
                if (!_useRibWall)
                {
                    lineGap *= heightToSpacing;
                }

                if (lineGap < lineGapTol)
                {
                    _blockInfillGapWidth[kv.Key] = (_perimeterWidth + extraWidth, _nozzleChangePerimeterWidth + extraWidth);
                }
                else
                {
                    float w = _nozzleChangePerimeterWidth + extraWidth;
                    _blockInfillGapWidth[kv.Key] = (w, w);
                }
            }
            else
            {
                float extraTpuFixSpacing = _tpuFixedSpacing - 1f;
                float lineGap = _nozzleChangePerimeterWidth + MathF.Max(extraTpuFixSpacing * _perimeterWidth, extraWidth);
                if (!_useRibWall)
                {
                    lineGap = heightToSpacing * lineGap;
                }

                float nc = _nozzleChangePerimeterWidth + MathF.Max(extraTpuFixSpacing * _perimeterWidth, extraWidth);
                _blockInfillGapWidth[kv.Key] = lineGap < lineGapTol ? (_perimeterWidth + extraWidth, nc) : (nc, nc);
            }
        }

        RecalculateToolchanges();
        _extraSpacing = 1f;
    }

    private static List<KeyValuePair<int, T>> ListOf<T>(LibcxxIntMap<T> map) => [.. map.Items()];

    /// <summary>按当前块间隙重算各次换料深度。</summary>
    private void RecalculateToolchanges()
    {
        for (int idx = 0; idx < _plan.Count; idx++)
        {
            List<ToolChangeInfo> tcs = _plan[idx].ToolChanges;
            for (int k = 0; k < tcs.Count; k++)
            {
                ToolChangeInfo tc = tcs[k];
                tcs[k] = SetToolchange(tc.OldTool, tc.NewTool, _plan[idx].Height, tc.WipeVolume, tc.PurgeVolume, idx);
            }
        }
    }

    private bool LayerIsPrinted(bool toolchangesOnLayer)
    {
        if (_layerInfo != _plan.Count && _plan[_layerInfo].CombinedAway)
        {
            return false;
        }

        return !_sparseLayersSkipped || toolchangesOnLayer;
    }

    private void PlanTowerNew()
    {
        if (_wipeTowerBrimWidth < 0)
        {
            _wipeTowerBrimWidth = TowerEstimate.AutoBrimByHeight(_wipeTowerHeight);
        }

        CalcBlockInfillGap();
        if (_useRibWall)
        {
            GenerateWipeTowerBlocks(false);
            float sum = 0f;
            foreach (WipeTowerBlock t in _wipeTowerBlocks)
            {
                sum += t.Depth;
            }

            float maxDepth0 = sum + _perimeterWidth;
            float squareWidth = AlignCeil(MathF.Sqrt(maxDepth0 * _wipeTowerWidth * _extraSpacing), _perimeterWidth);
            _wipeTowerWidth = squareWidth;
            RecalculateToolchanges();
        }

        GenerateWipeTowerBlocks(true);
        float maxDepth = 0f;
        foreach (WipeTowerBlock block in _wipeTowerBlocks)
        {
            maxDepth += block.Depth;
        }

        float minWipeTowerDepth = TowerEstimate.LimitDepthByHeight(_wipeTowerHeight);
        if (_enableWrappingDetection && maxDepth < Epsilon)
        {
            maxDepth = (float)WrappingWipeTowerDepth;
            if (_useRibWall)
            {
                _wipeTowerWidth = maxDepth;
            }
        }

        if (_enableTimelapsePrint && maxDepth < Epsilon)
        {
            maxDepth = minWipeTowerDepth;
            if (_useRibWall)
            {
                _wipeTowerWidth = maxDepth;
            }
        }

        if (maxDepth + Epsilon < minWipeTowerDepth)
        {
            if (_useRibWall)
            {
                _ribLength = MathF.Max(_ribLength, minWipeTowerDepth * (float)Math.Sqrt(2));
            }
            else
            {
                _extraSpacing = MathF.Max(minWipeTowerDepth / maxDepth, _extraSpacing);
            }
        }

        for (int idx = 0; idx < _plan.Count; idx++)
        {
            WipeTowerInfo info = _plan[idx];
            if (idx == 0)
            {
                info.ExtraSpacing = 1f;
                foreach (ToolChangeInfo tc in info.ToolChanges)
                {
                    float lineLen = _wipeTowerWidth - (2 * _perimeterWidth);
                    float wipeDepth = (tc.RequiredDepth - tc.NozzleChangeDepth) * _extraSpacing;
                    float wipeLineCount = wipeDepth / _perimeterWidth;
                    float nozzleChangeDepth = tc.NozzleChangeDepth * _extraSpacing;
                    int nozzleChangeLineCount = (int)(((tc.NozzleChangeDepth * _extraSpacing) + WtEpsilon) / _nozzleChangePerimeterWidth);
                    tc.RequiredDepth = wipeDepth + nozzleChangeDepth;
                    tc.WipeLength = wipeLineCount * lineLen;
                    tc.WipeVolume = LengthToVolume(tc.WipeLength, _perimeterWidth, info.Height);
                    tc.NozzleChangeLength = nozzleChangeLineCount * (_wipeTowerWidth - (_nozzleChangePerimeterWidth + _perimeterWidth));
                    tc.NozzleChangeDepth = nozzleChangeDepth;
                }
            }
            else
            {
                info.ExtraSpacing = _extraSpacing;
                foreach (ToolChangeInfo tc in info.ToolChanges)
                {
                    tc.RequiredDepth *= _extraSpacing;
                    tc.NozzleChangeDepth *= _extraSpacing;
                    tc.WipeLength = VolumeToLength(tc.WipeVolume, _perimeterWidth, info.Height);
                }
            }
        }

        UpdateAllLayerDepth(maxDepth);
        SetNozzleLastLayerId();
        if (_useGapWall)
        {
            GetAllWallSkipPoints();
        }

        float diagonal = MathF.Sqrt((_wipeTowerDepth * _wipeTowerDepth) + (_wipeTowerWidth * _wipeTowerWidth));
        _ribLength = MathF.Max(_ribLength, diagonal);
        _ribLength += _extraRibLength;
        _ribLength = MathF.Max(diagonal, _ribLength);
        _ribWidth = MathF.Min(_ribWidth, MathF.Min(_wipeTowerDepth, _wipeTowerWidth) / 2f);
    }

    private int GetWallFilamentForAllLayer()
    {
        var categoryCounts = new SortedDictionary<int, int>();
        var filamentCounts = new SortedDictionary<int, int>();
        static void Inc(SortedDictionary<int, int> d, int k) => d[k] = d.TryGetValue(k, out int v) ? v + 1 : 1;
        int currentTool = _currentTool;
        foreach (WipeTowerInfo layer in _plan)
        {
            if (layer.StartTool >= 0)
            {
                currentTool = layer.StartTool;
            }

            if (layer.ToolChanges.Count == 0)
            {
                Inc(filamentCounts, currentTool);
                Inc(categoryCounts, GetFilamentCategory(currentTool));
                continue;
            }

            var usedTools = new HashSet<int>();
            var usedCategory = new HashSet<int>();
            for (int i = 0; i < layer.ToolChanges.Count; ++i)
            {
                ToolChangeInfo tc = layer.ToolChanges[i];
                if (i == 0)
                {
                    Inc(filamentCounts, tc.OldTool);
                    Inc(categoryCounts, GetFilamentCategory(tc.OldTool));
                    usedTools.Add(tc.OldTool);
                    usedCategory.Add(GetFilamentCategory(tc.OldTool));
                }

                if (!usedCategory.Contains(GetFilamentCategory(tc.NewTool)))
                {
                    Inc(categoryCounts, GetFilamentCategory(tc.NewTool));
                }

                if (!usedTools.Contains(tc.NewTool))
                {
                    Inc(filamentCounts, tc.NewTool);
                }

                usedTools.Add(tc.NewTool);
                usedCategory.Add(GetFilamentCategory(tc.NewTool));
            }

            currentTool = layer.ToolChanges[^1].NewTool;
        }

        int selectedCategory = -1;
        int selectedCount = 0;
        foreach (KeyValuePair<int, int> kv in categoryCounts)
        {
            if (kv.Value > selectedCount)
            {
                selectedCategory = kv.Key;
                selectedCount = kv.Value;
            }
        }

        int filamentId = -1;
        int filamentCount = 0;
        foreach (KeyValuePair<int, int> kv in filamentCounts)
        {
            if (GetFilamentCategory(kv.Key) == selectedCategory && kv.Value > filamentCount)
            {
                filamentId = kv.Key;
                filamentCount = kv.Value;
            }
        }

        return filamentId;
    }

    private void GetAllWallSkipPoints()
    {
        _wallSkipPoints = new List<List<Vector2>>(_plan.Count);
        for (int i = 0; i < _plan.Count; i++)
        {
            _wallSkipPoints.Add([]);
        }

        for (int i = 0; i < _plan.Count; i++)
        {
            GetWallSkipPoints(_plan[i], i);
        }
    }

    private void GetWallSkipPoints(WipeTowerInfo layer, int layerId)
    {
        const int PreAccessLayer = 4;
        var curBlockDepth = new Dictionary<int, float>();
        for (int i = 0; i < layer.ToolChanges.Count; ++i)
        {
            ToolChangeInfo tc = layer.ToolChanges[i];
            int oldFilament = tc.OldTool;
            int newFilament = tc.NewTool;
            float nozzleChangeDepth = tc.NozzleChangeDepth;
            float wipeDepth = tc.RequiredDepth - nozzleChangeDepth;
            if (!IsValidLastLayer(oldFilament, layerId, _plan[layerId].Z))
            {
                nozzleChangeDepth = 0f;
            }

            int blockIdx = GetBlockByCategory(_filpar[newFilament].Category, false);
            if (blockIdx < 0)
            {
                continue;
            }

            WipeTowerBlock block = _wipeTowerBlocks[blockIdx];
            int newCat = _filpar[newFilament].Category;
            if (!curBlockDepth.TryGetValue(newCat, out float processDepth))
            {
                processDepth = block.StartDepth;
                curBlockDepth[newCat] = processDepth;
            }

            if (IsNeedRamming(newFilament, oldFilament, layerId))
            {
                if (GetFilamentCategory(newFilament) == GetFilamentCategory(oldFilament))
                {
                    processDepth += nozzleChangeDepth;
                }
                else
                {
                    int oldCat = _filpar[oldFilament].Category;
                    if (!curBlockDepth.ContainsKey(oldCat))
                    {
                        int oldBlock = GetBlockByCategory(oldCat, false);
                        if (oldBlock < 0)
                        {
                            continue;
                        }

                        curBlockDepth[oldCat] = _wipeTowerBlocks[oldBlock].StartDepth;
                    }

                    curBlockDepth[oldCat] += nozzleChangeDepth;
                }
            }

            float infillGapWidth = GetBlockGapWidth(newFilament, false);
            float tail = processDepth + wipeDepth - (_plan[layerId].ExtraSpacing * infillGapWidth);
            Vector2 res = (layerId % 4) switch
            {
                0 => new Vector2(0, processDepth),
                1 => new Vector2(_wipeTowerWidth, tail),
                2 => new Vector2(_wipeTowerWidth, processDepth),
                _ => new Vector2(0, tail),
            };
            _wallSkipPoints[layerId].Add(res);
            curBlockDepth[newCat] = processDepth + wipeDepth;

            bool solidToolchange = block.LayersType[layerId] == LayerType.Contact;
            if (solidToolchange && _enableTowerInterfaceFeatures)
            {
                for (int j = 0; j < PreAccessLayer; j++)
                {
                    int pre = layerId - j;
                    if (pre < 0)
                    {
                        break;
                    }

                    _wallSkipPoints[pre].Add(res);
                }
            }
        }

        if (!_enableTowerInterfaceFeatures)
        {
            return;
        }

        foreach (WipeTowerBlock block in _wipeTowerBlocks)
        {
            float blockDepth = curBlockDepth.TryGetValue(block.FilamentAdhesivenessCategory, out float d) ? d : block.StartDepth;
            if (blockDepth + Epsilon >= block.StartDepth + block.LayerDepths[layerId] - _perimeterWidth)
            {
                continue;
            }

            bool blockSolid = block.LayersType[layerId] == LayerType.Contact;
            if (!(blockSolid && MathF.Abs(blockDepth - block.StartDepth) < Epsilon))
            {
                continue;
            }

            float dySkip = block.LayerDepths[layerId] - _perimeterWidth;
            int nSkip = (int)(((dySkip + (0.25f * _perimeterWidth)) / _perimeterWidth) + 1);
            float girdDepth = _perimeterWidth * (nSkip - 1);
            Vector2 res = (layerId % 4) switch
            {
                0 => new Vector2(0, blockDepth),
                1 => new Vector2(_wipeTowerWidth, blockDepth + girdDepth),
                2 => new Vector2(_wipeTowerWidth, blockDepth),
                _ => new Vector2(0, blockDepth + girdDepth),
            };
            _wallSkipPoints[layerId].Add(res);
            for (int j = 0; j < PreAccessLayer; j++)
            {
                int pre = layerId - j;
                if (pre < 0)
                {
                    break;
                }

                _wallSkipPoints[pre].Add(res);
            }
        }
    }

    private void CombineSparseWipeTowerPlan()
    {
        int n = _plan.Count;
        var heights = new float[n];
        var sparse = new bool[n];
        var caps = new float[n];
        int tool = _currentTool;
        foreach (WipeTowerInfo layer in _plan)
        {
            if (layer.ToolChanges.Count > 0)
            {
                tool = layer.ToolChanges[0].OldTool;
                break;
            }
        }

        for (int i = 0; i < n; ++i)
        {
            heights[i] = _plan[i].Height;
            sparse[i] = _plan[i].ToolChanges.Count == 0;
            caps[i] = tool >= 0 && tool < _filpar.Count ? _filpar[tool].MaxLayerHeight : 0f;
            if (_plan[i].ToolChanges.Count > 0)
            {
                tool = _plan[i].ToolChanges[^1].NewTool;
            }
        }

        var combinedAway = new bool[n];
        float pendingHeight = 0f;
        uint firstLayerIdx = unchecked((uint)_firstLayerIdx); // size_t(-1) 比较时为最大值
        for (int i = 0; i < n; ++i)
        {
            if (!sparse[i] || (uint)i <= firstLayerIdx)
            {
                pendingHeight = 0f;
                continue;
            }

            float merged = pendingHeight + heights[i];
            bool nextTakesIt = i + 1 < n && sparse[i + 1] && merged + heights[i + 1] <= caps[i + 1] + (float)Epsilon;
            if (nextTakesIt)
            {
                combinedAway[i] = true;
                pendingHeight = merged;
            }
            else
            {
                heights[i] = merged;
                pendingHeight = 0f;
            }
        }

        for (int i = 0; i < n; ++i)
        {
            _plan[i].Height = heights[i];
            _plan[i].CombinedAway = combinedAway[i];
        }
    }
}
