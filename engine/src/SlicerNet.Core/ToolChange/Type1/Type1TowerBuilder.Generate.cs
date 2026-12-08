using System;
using System.Collections.Generic;
using System.Numerics;
using SlicerNet.Core.Geo.Region.Clipper;
using C1 = SlicerNet.Core.Geo.Region.Clipper.Clipper1;

namespace SlicerNet.Core.ToolChange.Type1;

/// <summary>
/// 塔体生成：<c>generate_new</c> 及其调用链。原版 <c>m_current_shape</c> 恒为 <c>SHAPE_NORMAL</c>（set_layer 置定），
/// 与之相关的 y 偏移项恒为 0，照此省去。
/// </summary>
internal sealed partial class Type1TowerBuilder
{
    // —— IType1TowerState 的两个方法 ——

    public bool NeedThickBridgeFlow(float posY)
    {
        if (_layerHeight >= 0.2)
        {
            return false;
        }

        return GetFloatingArea(out float yMin, out float yMax) && posY > yMin && posY < yMax;
    }

    public float ExtrusionFlowAt(float layerHeight) => ExtrusionFlowFor(layerHeight);

    private bool GetFloatingArea(out float startPosY, out float endPosY)
    {
        startPosY = 0f;
        endPosY = 0f;
        if (_layerInfo == 0 || _layerInfo - 1 == 0 || _curBlock < 0)
        {
            return false;
        }

        WipeTowerBlock block = _wipeTowerBlocks[_curBlock];
        endPosY = block.StartDepth + block.Depth - _perimeterWidth;
        startPosY = block.FinishDepth[_curLayerId - 1];
        return true;
    }

    private static string StdToString(float v) => GCode.SpiralVasePass.Fixed(v, 6);

    private static string TagLine(string tag) => ";" + tag + "\n";

    internal List<List<Type1ToolChangeResult>> GenerateNew()
    {
        var result = new List<List<Type1ToolChangeResult>>();
        if (_plan.Count == 0)
        {
            return result;
        }

        if (_sparseLayersCombined)
        {
            CombineSparseWipeTowerPlan();
        }

        _wipeTowerHeight = _plan[^1].Z;
        PlanTowerNew();
        _layerInfo = 0;

        {
            bool startToolKnown = false;
            foreach (WipeTowerInfo layer in _plan)
            {
                if (layer.StartTool >= 0)
                {
                    _currentTool = layer.StartTool;
                    startToolKnown = true;
                    break;
                }
            }

            if (!startToolKnown)
            {
                foreach (WipeTowerInfo layer in _plan)
                {
                    if (layer.ToolChanges.Count > 0)
                    {
                        _currentTool = layer.ToolChanges[0].OldTool;
                        break;
                    }
                }
            }
        }

        for (int i = 0; i < _usedFilamentLength.Count; i++)
        {
            _usedFilamentLength[i] = 0f;
        }

        int wallFilament = GetWallFilamentForAllLayer();
        int index = 0;
        foreach (WipeTowerInfo planLayer in _plan.ConvertAll(l => l.Clone()))
        {
            WipeTowerInfo layer = planLayer;
            var layerResult = new List<Type1ToolChangeResult>();
            ResetBlockStatus();
            _curLayerId = index++;
            SetLayer(layer.Z, layer.Height, false);
            if (layer.StartTool >= 0 && layer.StartTool != _currentTool)
            {
                _currentTool = layer.StartTool;
            }

            if (LayerInfo.Depth < _perimeterWidth)
            {
                continue;
            }

            if (_wipeTowerBlocks.Count == 1 && LayerInfo.Depth < _wipeTowerDepth - _perimeterWidth)
            {
                float dy = _extraSpacing * _perimeterWidth;
                _yShift = (_wipeTowerDepth - LayerInfo.Depth) / 2f;
                _yShift = AlignRound(_yShift, dy);
            }

            Type1ToolChangeResult finishLayerTcr = new();
            Type1ToolChangeResult timelapseWall = new();

            int wallIdx = WallFilamentForThisLayer(layer, wallFilament);
            bool onlyGenerateWall = _enableTimelapsePrint || (_enableWrappingDetection && _sliceUsedFilaments <= 1);
            if (wallIdx == -1)
            {
                bool needInsertSolidInfill = false;
                foreach (WipeTowerBlock block in _wipeTowerBlocks)
                {
                    if (block.LayersType[_curLayerId] != LayerType.Normal)
                    {
                        needInsertSolidInfill = true;
                        break;
                    }
                }

                if (needInsertSolidInfill)
                {
                    wallIdx = _currentTool;
                }
                else
                {
                    if (onlyGenerateWall)
                    {
                        timelapseWall = OnlyGenerateOutWall(true);
                    }

                    finishLayerTcr = FinishLayerNew(!onlyGenerateWall, layer.ExtruderFill);
                    foreach (WipeTowerBlock block in _wipeTowerBlocks)
                    {
                        block.FinishDepth[_curLayerId] = block.StartDepth;
                    }
                }
            }

            int insertFinishLayerIdx = -1;
            if (wallIdx != -1 && onlyGenerateWall)
            {
                timelapseWall = OnlyGenerateOutWall(true);
            }

            for (int i = 0; i < layer.ToolChanges.Count; ++i)
            {
                ToolChangeInfo tc = layer.ToolChanges[i];
                if (i == 0 && tc.OldTool == wallIdx)
                {
                    finishLayerTcr = FinishLayerNew(!onlyGenerateWall, false, false);
                }

                bool solidNozzlechange = false, solidToolchange = false;
                int b1 = GetBlockByCategory(_filpar[tc.NewTool].Category, false);
                if (b1 >= 0)
                {
                    solidToolchange = _wipeTowerBlocks[b1].LayersType[_curLayerId] == LayerType.Contact;
                }

                int b2 = GetBlockByCategory(_filpar[tc.OldTool].Category, false);
                if (b2 >= 0)
                {
                    solidNozzlechange = _wipeTowerBlocks[b2].LayersType[_curLayerId] == LayerType.Contact;
                }

                layerResult.Add(ToolChangeNew(tc.NewTool, solidToolchange, solidNozzlechange));
                if (!(i == 0 && tc.OldTool == wallIdx) && tc.NewTool == wallIdx)
                {
                    finishLayerTcr = FinishLayerNew(!onlyGenerateWall, false, false);
                    insertFinishLayerIdx = i;
                }
            }

            if (wallIdx != -1)
            {
                if (layer.ToolChanges.Count == 0)
                {
                    finishLayerTcr = FinishLayerNew(!onlyGenerateWall, false, false);
                }

                for (int bi = 0; bi < _wipeTowerBlocks.Count; bi++)
                {
                    WipeTowerBlock block = _wipeTowerBlocks[bi];
                    block.FinishDepth[_curLayerId] = block.StartDepth + block.Depth;
                    if (block.CurDepth + Epsilon >= block.StartDepth + block.LayerDepths[_curLayerId] - _perimeterWidth)
                    {
                        continue;
                    }

                    LayerType lt = block.LayersType[_curLayerId];
                    bool blockSolid = lt is LayerType.Contact or LayerType.ContactUp or LayerType.Solid;
                    int finishLayerFilament = -1;
                    if (block.LastFilamentChangeId != -1)
                    {
                        finishLayerFilament = block.LastFilamentChangeId;
                    }
                    else if (block.LastNozzleChangeId != -1)
                    {
                        finishLayerFilament = block.LastNozzleChangeId;
                    }

                    if (layer.ToolChanges.Count > 0)
                    {
                        int last = GetBlockByCategory(GetFilamentCategory(layer.ToolChanges[0].OldTool), false);
                        if (last >= 0 && _wipeTowerBlocks[last].BlockId == block.BlockId && finishLayerFilament == -1)
                        {
                            finishLayerFilament = layer.ToolChanges[0].OldTool;
                        }
                    }

                    if (finishLayerFilament == -1)
                    {
                        finishLayerFilament = wallIdx;
                    }

                    if (!IsValidLastLayer(finishLayerFilament, _curLayerId, layer.Z))
                    {
                        continue;
                    }

                    Type1ToolChangeResult finishBlockTcr;
                    if (blockSolid)
                    {
                        finishBlockTcr = FinishBlockSolid(block, finishLayerFilament, lt);
                        block.FinishDepth[_curLayerId] = block.StartDepth + block.Depth;
                    }
                    else
                    {
                        finishBlockTcr = FinishBlock(block, finishLayerFilament, layer.ExtruderFill);
                        block.FinishDepth[_curLayerId] = block.CurDepth;
                    }

                    bool hasInserted = false;
                    int fc = layerResult.FindIndex(item => item.NewTool == finishLayerFilament);
                    if (fc >= 0)
                    {
                        layerResult[fc] = MergeTcr(layerResult[fc], finishBlockTcr);
                        hasInserted = true;
                    }

                    if (block.LastFilamentChangeId == -1 && !hasInserted)
                    {
                        int nc = layerResult.FindIndex(item => item.InitialTool == finishLayerFilament);
                        if (nc >= 0)
                        {
                            layerResult[nc] = MergeTcr(finishBlockTcr, layerResult[nc]);
                            hasInserted = true;
                        }
                    }

                    if (!hasInserted && finishBlockTcr.Gcode.Length > 0)
                    {
                        finishLayerTcr = MergeTcr(finishLayerTcr, finishBlockTcr);
                    }
                }
            }

            if (layerResult.Count == 0)
            {
                layerResult.Add(finishLayerTcr);
            }
            else if (IsValidGcode(finishLayerTcr.Gcode))
            {
                if (insertFinishLayerIdx == -1)
                {
                    layerResult[0] = MergeTcr(finishLayerTcr, layerResult[0]);
                }
                else
                {
                    layerResult[insertFinishLayerIdx] = MergeTcr(layerResult[insertFinishLayerIdx], finishLayerTcr);
                }
            }

            if (onlyGenerateWall && timelapseWall.Gcode.Length > 0)
            {
                layerResult.Insert(0, timelapseWall);
            }

            if (layer.CombinedAway)
            {
                for (int k = 0; k < layerResult.Count; k++)
                {
                    layerResult[k] = layerResult[k] with { CombinedAway = true };
                }
            }

            result.Add(layerResult);
        }

        return result;
    }

    private int WallFilamentForThisLayer(WipeTowerInfo layer, int wallFilament)
    {
        if (layer.ToolChanges.Count == 0)
        {
            return -1;
        }

        int candidateId = -1;
        for (int idx = 0; idx < layer.ToolChanges.Count; ++idx)
        {
            ToolChangeInfo tc = layer.ToolChanges[idx];
            if (idx == 0)
            {
                if (tc.OldTool == wallFilament && IsValidLastLayer(tc.OldTool, _curLayerId, layer.Z))
                {
                    return wallFilament;
                }
                else if (_filpar[tc.OldTool].Category == _filpar[wallFilament].Category && IsValidLastLayer(tc.OldTool, _curLayerId, layer.Z))
                {
                    candidateId = tc.OldTool;
                }
            }

            if (tc.NewTool == wallFilament)
            {
                return wallFilament;
            }

            if (candidateId == -1 && _filpar[tc.NewTool].Category == _filpar[wallFilament].Category)
            {
                candidateId = tc.NewTool;
            }
        }

        return candidateId == -1 ? layer.ToolChanges[0].NewTool : candidateId;
    }

    private static bool IsValidGcode(string gcode)
    {
        int start = 0;
        for (int end = 0; end < gcode.Length; end++)
        {
            if (gcode[end] != '\n')
            {
                continue;
            }

            if (end > start)
            {
                string line = gcode[start..end].Trim(' ');
                if (line.Length > 0 && line[0] != ';')
                {
                    return true;
                }
            }

            start = end + 1;
        }

        return false;
    }

    private Vector2 GetNextPos(Type1Box cleaningBox, float wipeLength, bool solidToolchange)
    {
        float xl = cleaningBox.Ld.X;
        float xr = cleaningBox.Rd.X;
        int lineCount = (int)(wipeLength / (xr - xl));
        float dy = LayerInfo.ExtraSpacing * GetBlockGapWidth(_currentTool, false);
        float yOffset = lineCount * dy;
        var posOffset = new Vector2(0f, _depthTraversed);
        Vector2 res = (_curLayerId % 4) switch
        {
            0 => cleaningBox.Ld + posOffset,
            1 => cleaningBox.Rd + posOffset + new Vector2(0, yOffset),
            2 => cleaningBox.Rd + posOffset,
            _ => cleaningBox.Ld + posOffset + new Vector2(0, yOffset),
        };
        bool isContactPreExtrusion = solidToolchange && _enableTowerInterfaceFeatures;
        bool isPetgPreExtrusion = !isContactPreExtrusion && IsPetgFilament(_currentTool) && _hasFilamentSwitcher;
        if (isContactPreExtrusion || isPetgPreExtrusion)
        {
            float dist = isPetgPreExtrusion
                ? _filpar[_currentTool].FilamentPetgPreExtrusionOffsetDist
                : _filpar[_currentTool].FilamentTowerInterfacePreExtrusionDist;
            res = ClampPreExtrusionStop(res, dist);
        }

        return res;
    }

    /// <summary>预挤停点向外推 <paramref name="dist"/>，夹在共同可打印区包围盒内（塔局部坐标）。</summary>
    private Vector2 ClampPreExtrusionStop(Vector2 stopPos, float dist)
    {
        (double minX, double maxX) = SharedBedXRange();
        double shift = -(double)(_wipeTowerPos.X + _ribOffset.X);
        minX += shift;
        maxX += shift;
        stopPos = stopPos.X < _wipeTowerWidth / 2f ? new Vector2(stopPos.X - dist, stopPos.Y) : new Vector2(stopPos.X + dist, stopPos.Y);
        if (stopPos.X < minX)
        {
            stopPos.X = (float)minX;
        }

        if (stopPos.X > maxX)
        {
            stopPos.X = (float)maxX;
        }

        return stopPos;
    }

    /// <summary>原版 <c>unscaled(get_extents(m_shared_print_bed))</c> 的 x 范围；空表为 (0, 0)（BoundingBox 缺省）。</summary>
    private (double MinX, double MaxX) SharedBedXRange()
    {
        bool any = false;
        double minX = 0, maxX = 0;
        foreach (IReadOnlyList<Vector2> ring in _in.SharedBed)
        {
            foreach (Vector2 p in ring)
            {
                double x = (long)(p.X / Type1Geometry.ScalingFactor) * Type1Geometry.ScalingFactor;
                if (!any)
                {
                    minX = maxX = x;
                    any = true;
                }
                else
                {
                    minX = Math.Min(minX, x);
                    maxX = Math.Max(maxX, x);
                }
            }
        }

        return (minX, maxX);
    }

    private Type1ToolChangeResult ToolChangeNew(int newTool, bool solidToolchange, bool solidNozzlechange)
    {
        _nozzleChangeResult = _nozzleChangeResult with { Gcode = string.Empty };
        if (IsNeedRamming(_currentTool, newTool, _curLayerId))
        {
            bool hotendChange = IsSameExtruder(_currentTool, newTool, _curLayerId);
            if (IsValidLastLayer(_currentTool, _curLayerId, _zPos))
            {
                _nozzleChangeResult = Ramming(_currentTool, newTool, solidNozzlechange, !hotendChange);
            }
        }

        int oldTool = _currentTool;
        float wipeDepth = 0f;
        float wipeLength = 0f;
        float purgeVolume = 0f;
        float nozzleChangeDepth = 0f;
        foreach (ToolChangeInfo b in LayerInfo.ToolChanges)
        {
            if (b.NewTool == newTool)
            {
                wipeLength = b.WipeLength;
                wipeDepth = b.RequiredDepth;
                purgeVolume = b.PurgeVolume;
                nozzleChangeDepth = b.NozzleChangeDepth;
                break;
            }
        }

        _currentTool = newTool;
        int blockIdx = GetBlockByCategory(_filpar[newTool].Category, false);
        if (blockIdx < 0)
        {
            return new Type1ToolChangeResult();
        }

        _curBlock = blockIdx;
        WipeTowerBlock block = _wipeTowerBlocks[blockIdx];
        Type1Box cleaningBox = Type1Box.FromCorner(new Vector2(_perimeterWidth, block.CurDepth), _wipeTowerWidth - (2 * _perimeterWidth), wipeDepth - nozzleChangeDepth);

        Type1Writer writer = NewWriter(_layerHeight, _perimeterWidth);
        writer.SetExtrusionFlow(_extrusionFlow)
            .SetZ(_zPos)
            .SetInitialTool(_currentTool)
            .SetYShift(_yShift)
            .Append(";--------------------\n; CP TOOLCHANGE START\n")
            .CommentWithValue(" toolchange #", _numToolChanges + 1);
        SetForWipeTowerWriter(writer);
        writer.Append("; material : " + (_currentTool < _filpar.Count ? _filpar[_currentTool].Material : "(NONE)") + " -> " + _filpar[newTool].Material + "\n")
            .Append(";--------------------\n");
        writer.SpeedOverrideBackup();
        writer.SpeedOverride(100);

        Vector2 initialPosition = GetNextPos(cleaningBox, wipeLength, solidToolchange);
        writer.SetInitialPosition(initialPosition, _wipeTowerWidth, _wipeTowerDepth, _internalRotation);
        writer.Append(TagLine(TagWipeTowerStart));
        ToolchangeChange(writer, newTool);
        ToolchangeWipeNew(writer, cleaningBox, wipeLength, solidToolchange);
        writer.Append(TagLine(TagWipeTowerEnd));
        ++_numToolChanges;

        block.CurDepth += wipeDepth - nozzleChangeDepth;
        block.LastFilamentChangeId = newTool;

        writer.SpeedOverrideRestore();
        writer.Feedrate(_travelSpeed * 60f)
            .FlushPlannerQueue()
            .ResetExtruder()
            .Append("; CP TOOLCHANGE END\n;------------------\n\n\n");

        if (_currentTool < _usedFilamentLength.Count)
        {
            _usedFilamentLength[_currentTool] += writer.GetAndResetUsedFilamentLength();
        }

        return ConstructTcr(writer, false, oldTool, false, true, purgeVolume, solidToolchange);
    }

    /// <summary><c>toolchange_Unload</c> / <c>toolchange_Load</c> 在原版为空。</summary>
    private void ToolchangeChange(Type1Writer writer, int newTool)
    {
        if (_currentTool < _usedFilamentLength.Count)
        {
            _usedFilamentLength[_currentTool] += writer.GetAndResetUsedFilamentLength();
        }

        writer.Append("[filament_end_gcode]\n");
        writer.Append("[change_filament_gcode]\n");
        writer.SetTool(newTool);
        writer.Append("[filament_start_gcode]\n");
        writer.FlushPlannerQueue();
        _currentTool = newTool;
    }

    private static string FormatLineM632(int filamentId, int nozzleId) =>
        "M632 S" + filamentId.ToString(System.Globalization.CultureInfo.InvariantCulture)
        + (nozzleId >= 0 ? " H" + nozzleId.ToString(System.Globalization.CultureInfo.InvariantCulture) : string.Empty) + " M N\n";

    private Type1NozzleChangeResult Ramming(int oldFilamentId, int newFilamentId, bool solidInfill, bool extruderChange)
    {
        int nozzleChangeLineCount = 0;
        float xOffset = _perimeterWidth + ((_nozzleChangePerimeterWidth - _perimeterWidth) / 2);
        float nozzleChangeBoxWidth = _wipeTowerWidth - (2 * xOffset);
        float nozzleChangeDepth = 0f;
        foreach (ToolChangeInfo b in LayerInfo.ToolChanges)
        {
            if (b.NewTool == newFilamentId)
            {
                nozzleChangeLineCount = (int)MathF.Ceiling(b.NozzleChangeLength / nozzleChangeBoxWidth);
                nozzleChangeDepth = b.NozzleChangeDepth;
                break;
            }
        }

        string FormatNozzleChangeLine(bool start)
        {
            string tag = start ? TagNozzleChangeStart : TagNozzleChangeEnd;
            int oldNozzle = GetNozzleId(oldFilamentId, _curLayerId);
            int newNozzle = GetNozzleId(newFilamentId, _curLayerId);
            string s = string.Create(System.Globalization.CultureInfo.InvariantCulture, $";{tag} OF{oldFilamentId} NF{newFilamentId} ON{oldNozzle} NN{newNozzle}\n");
            return s.Length > 63 ? s[..63] : s; // snprintf 缓冲 64
        }

        float nzExtrusionFlow = NozzleChangeExtrusionFlow(_layerHeight);
        Type1Writer writer = NewWriter(_layerHeight, _nozzleChangePerimeterWidth);
        writer.SetExtrusionFlow(nzExtrusionFlow)
            .SetZ(_zPos)
            .SetInitialTool(_currentTool)
            .SetYShift(_yShift);
        SetForWipeTowerWriter(writer);

        int blockIdx = GetBlockByCategory(_filpar[oldFilamentId].Category, false);
        if (blockIdx < 0)
        {
            return new Type1NozzleChangeResult();
        }

        _curBlock = blockIdx;
        WipeTowerBlock block = _wipeTowerBlocks[blockIdx];
        float dy = IsFirstLayerImpl() ? _nozzleChangePerimeterWidth : LayerInfo.ExtraSpacing * GetBlockGapWidth(_currentTool, true);
        Type1Box cleaningBox = Type1Box.FromCorner(
            new Vector2(xOffset, block.CurDepth + ((_nozzleChangePerimeterWidth - _perimeterWidth) / 2)), nozzleChangeBoxWidth, nozzleChangeDepth);
        Vector2 initialPosition = cleaningBox.Ld;
        writer.SetInitialPosition(initialPosition, _wipeTowerWidth, _wipeTowerDepth, _internalRotation);

        writer.Append(FormatNozzleChangeLine(true));
        if (!extruderChange)
        {
            int newNozzleId = _in.SupportDynamicNozzleMap ? GetNozzleId(newFilamentId, _curLayerId) : -1;
            writer.Append(FormatLineM632(newFilamentId, newNozzleId));
            if (_filpar[_currentTool].PrecoolTargetTemp.NozzleChange != 0)
            {
                writer.FormatLineM104(_filpar[_currentTool].PrecoolTargetTemp.NozzleChange, GetExtruderId(_currentTool, _curLayerId))
                    .Append("M106 S255\n");
            }

            writer.Append("M633\n");
        }

        var wipePath = new List<Vector2>();
        if (nozzleChangeLineCount > 0)
        {
            float maxERammingSpeed = extruderChange ? _filpar[_currentTool].MaxERammingSpeed.ExtruderChange : _filpar[_currentTool].MaxERammingSpeed.NozzleChange;
            float nozzleChangeSpeed = 60.0f * maxERammingSpeed / nzExtrusionFlow;
            if (solidInfill)
            {
                nozzleChangeSpeed = MathF.Min(40f * 60f, nozzleChangeSpeed);
            }

            float bridgeSpeed = MathF.Min(60.0f * maxERammingSpeed / NozzleChangeExtrusionFlow(0.2f), nozzleChangeSpeed);
            float xl = cleaningBox.Ld.X;
            float xr = cleaningBox.Rd.X;
            dy = solidInfill ? _nozzleChangePerimeterWidth : dy;
            if (solidInfill)
            {
                nozzleChangeLineCount = (int)Math.Floor(Epsilon + ((cleaningBox.Ru.Y - cleaningBox.Rd.Y + ((_nozzleChangePerimeterWidth - _perimeterWidth) / 2f)) / _nozzleChangePerimeterWidth));
            }

            _leftToRight = true;
            bool needChangeFlow = false;
            float rammingLength = nozzleChangeLineCount * (xr - xl);
            int extruderId = GetExtruderId(_currentTool, _curLayerId);
            Type1FilamentParameters cur = _filpar[_currentTool];
            float precoolT = extruderChange ? cur.PrecoolT.ExtruderChange[extruderId] : cur.PrecoolT.NozzleChange[extruderId];
            float precoolTFirstLayer = extruderChange ? cur.PrecoolTFirstLayer.ExtruderChange[extruderId] : cur.PrecoolTFirstLayer.NozzleChange[extruderId];
            float perCoolingMaxSpeed = nozzleChangeSpeed;
            if (extruderChange)
            {
                if (IsFirstLayerImpl() && precoolTFirstLayer > Epsilon)
                {
                    perCoolingMaxSpeed = rammingLength / precoolTFirstLayer * 60f;
                }
                else if (precoolT > Epsilon)
                {
                    perCoolingMaxSpeed = rammingLength / precoolT * 60f;
                }
            }

            if (nozzleChangeSpeed > perCoolingMaxSpeed)
            {
                nozzleChangeSpeed = perCoolingMaxSpeed;
            }

            if (bridgeSpeed > perCoolingMaxSpeed)
            {
                bridgeSpeed = perCoolingMaxSpeed;
            }

            Type1LimitFlow limitRamming = extruderChange ? Type1LimitFlow.LimitRammingFlow : Type1LimitFlow.LimitRammingFlowNC;
            for (int i = 0; ; ++i)
            {
                if (NeedThickBridgeFlow(writer.Pos.Y))
                {
                    writer.SetExtrusionFlow(NozzleChangeExtrusionFlow(0.2f));
                    writer.Append(";" + TagHeight + StdToString(0.2f) + "\n");
                    needChangeFlow = true;
                }

                float overlap = (float)(WipeTowerWallInfillOverlap * _perimeterWidth);
                writer.Extrude(_leftToRight ? xr + overlap : xl - overlap, writer.Y, needChangeFlow ? bridgeSpeed : nozzleChangeSpeed, limitRamming);
                if (i == nozzleChangeLineCount - 1)
                {
                    break;
                }

                if (writer.Y + dy - cleaningBox.Ru.Y + ((_nozzleChangePerimeterWidth + _perimeterWidth) / 2) > (float)Epsilon)
                {
                    break;
                }

                if (needChangeFlow)
                {
                    writer.SetExtrusionFlow(NozzleChangeExtrusionFlow(_layerHeight));
                    writer.Append(";" + TagHeight + StdToString(_layerHeight) + "\n");
                    needChangeFlow = false;
                }

                writer.Extrude(writer.X, writer.Y + dy, nozzleChangeSpeed, limitRamming);
                _leftToRight = !_leftToRight;
            }

            if (needChangeFlow)
            {
                writer.Append(";" + TagHeight + StdToString(_layerHeight) + "\n");
            }

            writer.SetExtrusionFlow(nzExtrusionFlow);
            block.CurDepth += nozzleChangeDepth;
            block.LastNozzleChangeId = oldFilamentId;
            if (!extruderChange)
            {
                int newNozzleId = _in.SupportDynamicNozzleMap ? GetNozzleId(newFilamentId, _curLayerId) : -1;
                writer.Append(FormatLineM632(newFilamentId, newNozzleId));
            }

            if (IsNeedReverseTravel(_currentTool, extruderChange))
            {
                bool leftToRight = !_leftToRight;
                int tpuLineCount = nozzleChangeLineCount;
                nozzleChangeSpeed *= 2;
                float rammingTravelTime = extruderChange ? cur.RammingTravelTime.ExtruderChange : cur.RammingTravelTime.NozzleChange;
                float needReverseTravelDis = rammingTravelTime * nozzleChangeSpeed / 60f;
                float realTravelDis = tpuLineCount * (xr - xl - (2 * _perimeterWidth));
                if (realTravelDis < needReverseTravelDis)
                {
                    nozzleChangeSpeed *= realTravelDis / needReverseTravelDis;
                }

                writer.Travel(writer.X, writer.Y + (dy / 2));
                for (int i = 0; ; ++i)
                {
                    needReverseTravelDis -= xr - xl - (2 * _perimeterWidth);
                    float offsetDis = 0f;
                    if (needReverseTravelDis < 0)
                    {
                        offsetDis = -needReverseTravelDis;
                    }

                    if (leftToRight)
                    {
                        writer.Travel(xr - _perimeterWidth - offsetDis, writer.Y, nozzleChangeSpeed);
                    }
                    else
                    {
                        writer.Travel(xl + _perimeterWidth + offsetDis, writer.Y, nozzleChangeSpeed);
                    }

                    if (needReverseTravelDis < Epsilon || i == tpuLineCount - 1)
                    {
                        break;
                    }

                    writer.Travel(writer.X, writer.Y - dy);
                    leftToRight = !leftToRight;
                }
            }
            else
            {
                wipePath.Add(writer.PosRotated);
                wipePath.Add(_leftToRight ? new Vector2(0, writer.PosRotated.Y) : new Vector2(_wipeTowerWidth, writer.PosRotated.Y));
            }

            if (!extruderChange)
            {
                writer.Append("M633\n");
            }
        }

        writer.Append(FormatNozzleChangeLine(false));
        return new Type1NozzleChangeResult
        {
            StartPos = writer.StartPosRotated,
            OriginStartPos = initialPosition,
            EndPos = writer.PosRotated,
            Gcode = writer.Gcode,
            WipePath = wipePath,
            IsExtruderChange = extruderChange,
        };
    }

    private float PerimeterFeedrate(int filament, bool firstLayer) =>
        firstLayer ? MathF.Min(_firstLayerSpeed * 60f, _maxSpeed) : MathF.Min(60.0f * _filpar[filament].MaxESpeed / _extrusionFlow, _maxSpeed);

    private bool NextLayerNeedsSolidInfill()
    {
        if (_layerInfo + 1 == _plan.Count)
        {
            return false;
        }

        foreach (ToolChangeInfo tch in _plan[_layerInfo + 1].ToolChanges)
        {
            if (_filpar[tch.NewTool].IsSoluble || _filpar[tch.OldTool].IsSoluble)
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>空格栅填充（实心或倒 U 加稀疏）。</summary>
    private void ExtrudeEmptyGrid(Type1Writer writer, Type1Box fillBox, float dy, bool firstLayer, float feedrate, List<Vector2> finishRectWipePath)
    {
        float left = fillBox.Lu.X + (2 * _perimeterWidth);
        float right = fillBox.Ru.X - (2 * _perimeterWidth);
        writer.Travel(fillBox.Ld + new Vector2(_perimeterWidth * 2, 0f))
            .Append(";--------------------\n; CP EMPTY GRID START\n")
            .CommentWithValue(" layer #", _numLayerChanges + 1);
        bool solidInfill = NextLayerNeedsSolidInfill();
        solidInfill |= firstLayer && _adhesion;
        if (solidInfill)
        {
            float sparseFactor = 1.5f;
            if (firstLayer)
            {
                left -= _perimeterWidth;
                right += _perimeterWidth;
                sparseFactor = 1f;
            }

            float y = fillBox.Ld.Y + _perimeterWidth;
            int n = (int)(dy / (_perimeterWidth * sparseFactor));
            float spacing = (dy - _perimeterWidth) / (n - 1);
            for (int i = 0; i < n; ++i)
            {
                writer.Extrude(writer.X, y, feedrate).Extrude(i % 2 != 0 ? left : right, y);
                y += spacing;
            }

            writer.Extrude(writer.X, fillBox.Lu.Y);
        }
        else
        {
            writer.Extrude(fillBox.Lu + new Vector2(_perimeterWidth * 2, 0f), feedrate);
            int n = 1 + (int)((right - left) / _bridging);
            float dx = (right - left) / n;
            for (int i = 1; i <= n; ++i)
            {
                float x = left + (dx * i);
                writer.Travel(x, writer.Y);
                writer.Extrude(x, i % 2 != 0 ? fillBox.Rd.Y : fillBox.Ru.Y);
            }

            finishRectWipePath.Clear();
            finishRectWipePath.Add(writer.Pos);
            finishRectWipePath.Add(new Vector2(left + (dx * n), n % 2 != 0 ? fillBox.Ru.Y : fillBox.Rd.Y));
        }

        writer.Append("; CP EMPTY GRID END\n;------------------\n\n\n\n\n\n\n");
    }

    private static void AddCornerWipe(Type1Writer writer, Type1Box wtBox, List<Vector2> finishRectWipePath)
    {
        Vector2 pos = writer.Pos;
        Vector2 target = pos == wtBox.Ld ? wtBox.Rd : pos == wtBox.Rd ? wtBox.Ru : pos == wtBox.Ru ? wtBox.Lu : wtBox.Ld;
        if (finishRectWipePath.Count == 2 && finishRectWipePath[0] == writer.Pos)
        {
            target = finishRectWipePath[1];
        }

        writer.AddWipePoint(writer.Pos).AddWipePoint(target);
    }

    private Type1ToolChangeResult FinishLayerNew(bool extrudePerimeter = true, bool extrudeFill = true, bool extrudeFillWall = true)
    {
        _currentLayerFinished = true;
        Type1Writer writer = NewWriter(_layerHeight, _perimeterWidth);
        writer.SetExtrusionFlow(_extrusionFlow).SetZ(_zPos).SetInitialTool(_currentTool).SetYShift(_yShift);
        SetForWipeTowerWriter(writer);
        writer.Append(TagLine(TagWipeTowerStart));

        bool firstLayer = IsFirstLayerImpl();
        float feedrate = PerimeterFeedrate(_currentTool, firstLayer);
        bool toolchangesOnLayer = LayerInfo.ToolchangesDepth() > WtEpsilon;
        var finishRectWipePath = new List<Vector2>();
        bool multiBlockFill = _wipeTowerBlocks.Count > 1 && (extrudeFillWall || extrudeFill);

        var fillBoxes = new List<Type1Box>();
        if (multiBlockFill)
        {
            foreach (WipeTowerBlock block in _wipeTowerBlocks)
            {
                float blockFillHeight = block.Depth - (2 * _perimeterWidth);
                if (_curLayerId >= 0 && _curLayerId < block.LayerDepths.Count)
                {
                    blockFillHeight = block.LayerDepths[_curLayerId] - (2 * _perimeterWidth);
                }

                if (blockFillHeight <= WtEpsilon)
                {
                    continue;
                }

                fillBoxes.Add(Type1Box.FromCorner(new Vector2(_perimeterWidth, block.StartDepth + _perimeterWidth), _wipeTowerWidth - (2 * _perimeterWidth), blockFillHeight));
            }
        }

        if (fillBoxes.Count == 0)
        {
            float fillBoxDepth = _wipeTowerDepth - (2 * _perimeterWidth);
            if (_wipeTowerBlocks.Count == 1)
            {
                fillBoxDepth = LayerInfo.Depth - (2 * _perimeterWidth);
            }

            fillBoxes.Add(Type1Box.FromCorner(new Vector2(_perimeterWidth, _perimeterWidth), _wipeTowerWidth - (2 * _perimeterWidth), fillBoxDepth));
        }

        writer.SetInitialPosition(_leftToRight ? fillBoxes[0].Ru : fillBoxes[0].Lu, _wipeTowerWidth, _wipeTowerDepth, _internalRotation);
        for (int i = 0; i < fillBoxes.Count; ++i)
        {
            Type1Box fillBox = fillBoxes[i];
            if (i > 0)
            {
                writer.Travel(_leftToRight ? fillBox.Ru : fillBox.Lu);
            }

            if (extrudeFillWall && fillBox.Ru.Y - fillBox.Rd.Y > WtEpsilon)
            {
                writer.RectangleFillBox(this, fillBox, finishRectWipePath, feedrate);
            }

            float dy = fillBox.Lu.Y - fillBox.Ld.Y - _perimeterWidth;
            if (extrudeFill && dy > _perimeterWidth)
            {
                ExtrudeEmptyGrid(writer, fillBox, dy, firstLayer, feedrate, finishRectWipePath);
            }
        }

        float wipeTowerDepth = _wipeTowerDepth;
        if (_wipeTowerBlocks.Count == 1)
        {
            wipeTowerDepth = LayerInfo.Depth + _perimeterWidth;
        }

        Type1Box wtBox = AlignPerimeter(Type1Box.FromCorner(Vector2.Zero, _wipeTowerWidth, wipeTowerDepth));
        List<C1.IntPoint> outerWall = GenerateSupportWallNew(writer, wtBox, feedrate, _useRibWall, extrudePerimeter, _useGapWall);
        if (extrudePerimeter)
        {
            List<C1.IntPoint> shift = Type1Geometry.ToPolyline(outerWall);
            long dyShift = ScaledF(_yShift);
            for (int k = 0; k < shift.Count; k++)
            {
                shift[k] = new C1.IntPoint(shift[k].X, shift[k].Y + dyShift);
            }

            OuterWallAt(_zPos).Add(shift);
        }

        float spacing = _perimeterWidth - (_layerHeight * (float)(1.0 - (Math.PI / 4)));
        int loopsNum = (int)((_wipeTowerBrimWidth + (spacing / 2f)) / spacing);
        const float MaxChamferWidth = 3f;
        if (!firstLayer)
        {
            if (LayerInfo.Depth != _plan[0].Depth)
            {
                loopsNum = 0;
            }
            else
            {
                int chamferLoopsNum = (int)(MaxChamferWidth / spacing);
                int distTo1st = _layerInfo - _firstLayerIdx;
                loopsNum = Math.Min(loopsNum, chamferLoopsNum) - distTo1st;
            }
        }

        if (loopsNum > 0)
        {
            float delta = ScaledF(spacing);
            for (int i = 0; i < loopsNum; ++i)
            {
                outerWall = Clipper1Ops.Offset([outerWall], delta, C1.JoinType.jtMiter, Clipper1Ops.DefaultMiterLimit)[0];
                writer.Polygon(outerWall, feedrate);
                OuterWallAt(_zPos).Add(Type1Geometry.ToPolyline(outerWall));
            }

            if (firstLayer)
            {
                _wipeTowerBrimWidthReal = (loopsNum * spacing) + (spacing / 2f);
            }
        }

        if (extrudePerimeter || loopsNum > 0)
        {
            writer.AddWipePath(outerWall, _filpar[_currentTool].WipeDist);
        }
        else
        {
            AddCornerWipe(writer, wtBox, finishRectWipePath);
        }

        writer.Append(TagLine(TagWipeTowerEnd));
        if (LayerIsPrinted(toolchangesOnLayer) && _currentTool < _usedFilamentLength.Count)
        {
            _usedFilamentLength[_currentTool] += writer.GetAndResetUsedFilamentLength();
        }

        _nozzleChangeResult = _nozzleChangeResult with { Gcode = string.Empty };
        return ConstructTcr(writer, false, _currentTool, true, false, 0f, false);
    }

    private List<List<C1.IntPoint>> OuterWallAt(float z)
    {
        if (!_outerWall.TryGetValue(z, out List<List<C1.IntPoint>>? list))
        {
            list = [];
            _outerWall[z] = list;
        }

        return list;
    }

    private Type1ToolChangeResult FinishBlock(WipeTowerBlock block, int filamentId, bool extrudeFill)
    {
        Type1Writer writer = NewWriter(_layerHeight, _perimeterWidth);
        writer.SetExtrusionFlow(_extrusionFlow).SetZ(_zPos).SetInitialTool(filamentId).SetYShift(_yShift);
        SetForWipeTowerWriter(writer);
        writer.Append(TagLine(TagWipeTowerStart));

        bool firstLayer = IsFirstLayerImpl();
        float feedrate = PerimeterFeedrate(filamentId, firstLayer);
        Type1Box fillBox = Type1Box.FromCorner(
            new Vector2(_perimeterWidth, block.CurDepth), _wipeTowerWidth - (2 * _perimeterWidth),
            block.StartDepth + block.LayerDepths[_curLayerId] - block.CurDepth - _perimeterWidth);
        writer.SetInitialPosition(_leftToRight ? fillBox.Ru : fillBox.Lu, _wipeTowerWidth, _wipeTowerDepth, _internalRotation);
        bool toolchangesOnLayer = LayerInfo.ToolchangesDepth() > WtEpsilon;
        var finishRectWipePath = new List<Vector2>();
        if (fillBox.Ru.Y - fillBox.Rd.Y > WtEpsilon)
        {
            writer.RectangleFillBox(this, fillBox, finishRectWipePath, feedrate);
        }

        float dy = fillBox.Lu.Y - fillBox.Ld.Y - _perimeterWidth;
        if (extrudeFill && dy > _perimeterWidth)
        {
            ExtrudeEmptyGrid(writer, fillBox, dy, firstLayer, feedrate, finishRectWipePath);
        }

        Type1Box wtBox = AlignPerimeter(Type1Box.FromCorner(Vector2.Zero, _wipeTowerWidth, LayerInfo.Depth + _perimeterWidth));
        AddCornerWipe(writer, wtBox, finishRectWipePath);
        writer.Append(TagLine(TagWipeTowerEnd));
        if (LayerIsPrinted(toolchangesOnLayer) && filamentId < _usedFilamentLength.Count)
        {
            _usedFilamentLength[filamentId] += writer.GetAndResetUsedFilamentLength();
        }

        return ConstructBlockTcr(writer, false, filamentId, true, 0f);
    }

    private Type1ToolChangeResult FinishBlockSolid(WipeTowerBlock block, int filamentId, LayerType layerType)
    {
        float layerHeight = _layerHeight;
        float eFlow = _extrusionFlow;
        if (_curLayerId > 1 && block.LayersType[_curLayerId - 1] == LayerType.Normal && _extrusionFlow < ExtrusionFlowFor(0.2f))
        {
            layerHeight = 0.2f;
            eFlow = ExtrusionFlowFor(0.2f);
        }

        Type1Writer writer = NewWriter(layerHeight, _perimeterWidth);
        writer.SetExtrusionFlow(eFlow).SetZ(_zPos).SetInitialTool(filamentId).SetYShift(_yShift);
        SetForWipeTowerWriter(writer);
        writer.Append(TagLine(TagWipeTowerStart));

        bool firstLayer = IsFirstLayerImpl();
        float feedrate = PerimeterFeedrate(filamentId, firstLayer);
        feedrate = layerType is LayerType.Contact or LayerType.ContactUp ? 20f * 60f : feedrate;
        Type1Box fillBox = Type1Box.FromCorner(
            new Vector2(_perimeterWidth, block.CurDepth), _wipeTowerWidth - (2 * _perimeterWidth),
            block.StartDepth + block.LayerDepths[_curLayerId] - block.CurDepth - _perimeterWidth);
        bool toolchangesOnLayer = LayerInfo.ToolchangesDepth() > WtEpsilon;
        float dy = fillBox.Lu.Y - fillBox.Ld.Y;
        int n = (int)(((dy + (0.25 * _perimeterWidth)) / _perimeterWidth) + 1);
        float spacing = _perimeterWidth;
        Vector2 initialPos;
        bool upToDown;
        float girdDepth = spacing * (n - 1);
        switch (_curLayerId % 4)
        {
            case 0:
                initialPos = fillBox.Ld;
                _leftToRight = true;
                upToDown = false;
                break;
            case 1:
                initialPos = new Vector2(fillBox.Rd.X, fillBox.Rd.Y + girdDepth);
                _leftToRight = false;
                upToDown = true;
                break;
            case 2:
                initialPos = fillBox.Rd;
                _leftToRight = false;
                upToDown = false;
                break;
            default:
                initialPos = new Vector2(fillBox.Ld.X, girdDepth + fillBox.Ld.Y);
                _leftToRight = true;
                upToDown = true;
                break;
        }

        float left = fillBox.Lu.X;
        float right = fillBox.Ru.X;
        writer.Append(";--------------------\n; CP EMPTY GRID START\n").CommentWithValue(" layer #", _numLayerChanges + 1);
        bool isFullBlock = MathF.Abs(block.CurDepth - block.StartDepth) < Epsilon;
        Type1FilamentParameters cur = _filpar[_currentTool];
        if (isFullBlock && layerType == LayerType.Contact && _enableTowerInterfaceFeatures)
        {
            initialPos = ClampPreExtrusionStop(initialPos, cur.FilamentTowerInterfacePreExtrusionDist);
            if (cur.FilamentTowerInterfacePrintTemp != cur.NozzleTemperature)
            {
                writer.FormatLineM109((int)cur.FilamentTowerInterfacePrintTemp, GetExtruderId(_currentTool, _curLayerId));
            }

            // 原版此行缩进像在 if 内，实为无条件执行。
            writer.Retract(-cur.FilamentTowerInterfacePreExtrusionLength - 2f, 100f);
        }

        writer.SetInitialPosition(initialPos, _wipeTowerWidth, _wipeTowerDepth, _internalRotation);
        for (int i = 0; i < n; ++i)
        {
            writer.Extrude(_leftToRight ? right : left, writer.Y, feedrate);
            if (i == n - 1)
            {
                writer.AddWipePoint(writer.Pos).AddWipePoint(new Vector2(_leftToRight ? left : right, writer.Y));
                break;
            }

            _leftToRight = !_leftToRight;
            writer.Extrude(writer.X, writer.Y + (spacing * (upToDown ? -1 : 1)), feedrate);
        }

        if (layerType == LayerType.Contact && _enableTowerInterfaceFeatures && cur.FilamentTowerInterfacePrintTemp != cur.NozzleTemperature)
        {
            writer.FormatLineM104(cur.NozzleTemperature, GetExtruderId(_currentTool, _curLayerId));
        }

        writer.Append("; CP EMPTY GRID END\n;------------------\n\n\n\n\n\n\n");
        writer.Append(TagLine(TagWipeTowerEnd));
        if (LayerIsPrinted(toolchangesOnLayer) && filamentId < _usedFilamentLength.Count)
        {
            _usedFilamentLength[filamentId] += writer.GetAndResetUsedFilamentLength();
        }

        return ConstructBlockTcr(writer, false, filamentId, true, 0f);
    }

    /// <summary>原版预热 / 对象前降温分支为死分支（条件恒假），不照译。</summary>
    private void ToolchangeWipeNew(Type1Writer writer, Type1Box cleaningBox, float wipeLength, bool solidToolToolchange)
    {
        bool firstLayer = IsFirstLayerImpl();
        writer.SetExtrusionFlow(_extrusionFlow * (firstLayer ? _firstLayerFlowRatio : 1f))
            .Append(";" + TagToolchangeWipe + " CT" + (solidToolToolchange ? "1" : "0") + " FL" + (firstLayer ? "1" : "0") + "\n");
        if (_nozzleChangeResult.Gcode.Length > 0)
        {
            writer.ChangeAnalyzerLineWidth(_perimeterWidth);
        }

        if (firstLayer)
        {
            writer.Append(";" + TagWidth + StdToString(_firstLayerFlowRatio * _perimeterWidth) + "\n");
        }

        Type1FilamentParameters cur = _filpar[_currentTool];
        float retractLength = cur.RetractLength;
        float retractSpeed = cur.RetractSpeed * 60;
        float xl = cleaningBox.Ld.X;
        float xr = cleaningBox.Rd.X;
        bool shouldFlatIroning = _flatIroning;
        bool shouldLineIroning = true;
        if (!ContactIroning && solidToolToolchange)
        {
            shouldFlatIroning = false;
            shouldLineIroning = false;
        }

        float xToWipe = wipeLength;
        float dy = firstLayer ? _perimeterWidth : LayerInfo.ExtraSpacing * GetBlockGapWidth(_currentTool, false);
        if (solidToolToolchange)
        {
            dy = _perimeterWidth;
        }

        xToWipe = solidToolToolchange ? float.MaxValue : xToWipe;
        float targetSpeed = firstLayer ? MathF.Min(_firstLayerSpeed * 60f, _maxSpeed) : _maxSpeed;
        targetSpeed = solidToolToolchange ? _contactSpeed : targetSpeed;
        float[] wipeSpeedMap = [0.33f * targetSpeed, 0.375f * targetSpeed, 0.458f * targetSpeed, 0.875f * targetSpeed, MathF.Min(targetSpeed, (0.875f * targetSpeed) + 50f)];
        float wipeSpeed = wipeSpeedMap[0];
        _leftToRight = (_curLayerId + 3) % 4 >= 2;
        bool isFromUp = _curLayerId % 2 == 1;
        bool shouldHeating = cur.FilamentCoolingBeforeTower > Epsilon && !solidToolToolchange && !firstLayer;

        void AddM104ByRequirement()
        {
            if (cur.FilamentCoolingBeforeTower < Epsilon || !shouldHeating)
            {
                return;
            }

            int targetTemp = IsFirstLayerImpl() ? cur.NozzleTemperatureInitialLayer : cur.NozzleTemperature;
            writer.FormatLineM104(targetTemp, GetExtruderId(_currentTool, _curLayerId));
        }

        const float SpeedFactor = 1f;
        float overlap = (float)(WipeTowerWallInfillOverlap * _perimeterWidth);
        for (int i = 0; ; ++i)
        {
            if (i < wipeSpeedMap.Length)
            {
                wipeSpeed = wipeSpeedMap[i] * SpeedFactor;
            }

            bool needChangeFlow = NeedThickBridgeFlow(writer.Y);
            if (needChangeFlow)
            {
                writer.SetExtrusionFlow(ExtrusionFlowFor(0.2f));
                writer.Append(";" + TagHeight + StdToString(0.2f) + "\n");
            }

            float flatIronArea = cur.FlatIronArea;
            float ironingLength = 3f;
            if (i == 0 && _useGapWall)
            {
                if (_leftToRight)
                {
                    if (shouldLineIroning)
                    {
                        float dx = xr + overlap - writer.Pos.X;
                        if (MathF.Abs(dx) < ironingLength)
                        {
                            ironingLength = MathF.Abs(dx);
                        }

                        writer.Extrude(writer.X + ironingLength, writer.Y, wipeSpeed);
                        writer.Retract(retractLength, retractSpeed);
                        writer.Travel((float)(writer.X - (1.5 * ironingLength)), writer.Y, 600f);
                        if (shouldFlatIroning)
                        {
                            writer.Travel(writer.X + (0.5f * ironingLength), writer.Y, 240f);
                            var pos = new Vector2(writer.X + (1f * ironingLength), writer.Y);
                            writer.SpiralFlatIroning(writer.Pos, flatIronArea, _perimeterWidth, FlatIronSpeed);
                            writer.Travel(pos, wipeSpeed);
                        }
                        else
                        {
                            writer.Travel((float)(writer.X + (1.5 * ironingLength)), writer.Y, 240f);
                        }

                        writer.Retract(-retractLength, retractSpeed);
                    }

                    AddM104ByRequirement();
                    writer.Extrude(xr + overlap, writer.Y, wipeSpeed);
                }
                else
                {
                    if (shouldLineIroning)
                    {
                        float dx = xl - overlap - writer.Pos.X;
                        if (MathF.Abs(dx) < ironingLength)
                        {
                            ironingLength = MathF.Abs(dx);
                        }

                        writer.Extrude(writer.X - ironingLength, writer.Y, wipeSpeed);
                        writer.Retract(retractLength, retractSpeed);
                        writer.Travel((float)(writer.X + (1.5 * ironingLength)), writer.Y, 600f);
                        if (shouldFlatIroning)
                        {
                            writer.Travel(writer.X - (0.5f * ironingLength), writer.Y, 240f);
                            var pos = new Vector2(writer.X - (1.0f * ironingLength), writer.Y);
                            writer.SpiralFlatIroning(writer.Pos, flatIronArea, _perimeterWidth, FlatIronSpeed);
                            writer.Travel(pos, wipeSpeed);
                        }
                        else
                        {
                            writer.Travel((float)(writer.X - (1.5 * ironingLength)), writer.Y, 240f);
                        }

                        writer.Retract(-retractLength, retractSpeed);
                    }

                    AddM104ByRequirement();
                    writer.Extrude(xl - overlap, writer.Y, wipeSpeed);
                }
            }
            else
            {
                if (i == 0)
                {
                    AddM104ByRequirement();
                }

                writer.Extrude(_leftToRight ? xr + overlap : xl - overlap, writer.Y, wipeSpeed);
            }

            if (needChangeFlow)
            {
                writer.SetExtrusionFlow(_extrusionFlow);
                writer.Append(";" + TagHeight + StdToString(_layerHeight) + "\n");
            }

            if (!isFromUp && writer.Y + dy - (float)Epsilon > cleaningBox.Lu.Y - _perimeterWidth)
            {
                break;
            }

            if (isFromUp && writer.Y - dy + (float)Epsilon < cleaningBox.Ld.Y)
            {
                break;
            }

            xToWipe -= xr - xl;
            if (xToWipe < WtEpsilon)
            {
                break;
            }

            writer.Extrude(writer.X, isFromUp ? writer.Y - dy : writer.Y + dy);
            _leftToRight = !_leftToRight;
        }

        writer.AddWipePoint(writer.X, writer.Y).AddWipePoint(!_leftToRight ? _wipeTowerWidth : 0f, writer.Y);
        if (_layerInfo != _plan.Count && LayerInfo.ToolChanges.Count > 0 && _currentTool != LayerInfo.ToolChanges[^1].NewTool)
        {
            _leftToRight = !_leftToRight;
        }

        writer.SetExtrusionFlow(_extrusionFlow);
        if (firstLayer)
        {
            writer.Append(";" + TagWidth + StdToString(_perimeterWidth) + "\n");
        }
    }

    private Type1ToolChangeResult OnlyGenerateOutWall(bool isNewMode)
    {
        int oldTool = _currentTool;
        Type1Writer writer = NewWriter(_layerHeight, _perimeterWidth);
        writer.SetExtrusionFlow(_extrusionFlow).SetZ(_zPos).SetInitialTool(_currentTool).SetYShift(_yShift);
        SetForWipeTowerWriter(writer);
        bool firstLayer = IsFirstLayerImpl();
        float feedrate = PerimeterFeedrate(_currentTool, firstLayer);
        float fillBoxY = LayerInfo.ToolchangesDepth() + _perimeterWidth;
        Type1Box fillBox = Type1Box.FromCorner(new Vector2(_perimeterWidth, fillBoxY), _wipeTowerWidth - (2 * _perimeterWidth), LayerInfo.Depth - fillBoxY);
        writer.SetInitialPosition(_leftToRight ? fillBox.Ru : fillBox.Lu, _wipeTowerWidth, _wipeTowerDepth, _internalRotation);
        bool toolchangesOnLayer = LayerInfo.ToolchangesDepth() > WtEpsilon;
        writer.Append(TagLine(TagWipeTowerStart));

        float wipeTowerDepth = LayerInfo.Depth + _perimeterWidth;
        if (isNewMode && (_enableTimelapsePrint || _enableWrappingDetection))
        {
            wipeTowerDepth = _wipeTowerDepth;
        }

        Type1Box wtBox = AlignPerimeter(Type1Box.FromCorner(Vector2.Zero, _wipeTowerWidth, wipeTowerDepth));
        List<C1.IntPoint> outerWall = GenerateSupportWallNew(writer, wtBox, feedrate, _useRibWall, true, _useGapWall);
        OuterWallAt(_zPos).Add(Type1Geometry.ToPolyline(outerWall));
        writer.AddWipePath(outerWall, _filpar[_currentTool].WipeDist);
        writer.Append(TagLine(TagWipeTowerEnd));
        if (LayerIsPrinted(toolchangesOnLayer) && _currentTool < _usedFilamentLength.Count)
        {
            _usedFilamentLength[_currentTool] += writer.GetAndResetUsedFilamentLength();
        }

        return ConstructTcr(writer, false, oldTool, true, false, 0f, false);
    }

    private static C1.IntPoint NewScale(Vector2 v) => Type1Geometry.ScaledD(v.X, v.Y);

    /// <summary>在 float 里除以 SCALING_FACTOR 再截断。</summary>
    private static long ScaledF(float v) => (long)(v / (float)Type1Geometry.ScalingFactor);

    /// <summary>沿方向两端各伸 <paramref name="offset"/>，伸量逐分量截断为整数。</summary>
    private static (C1.IntPoint A, C1.IntPoint B) Extend((C1.IntPoint A, C1.IntPoint B) line, double offset)
    {
        double vx = line.B.X - line.A.X;
        double vy = line.B.Y - line.A.Y;
        double len = Math.Sqrt((vx * vx) + (vy * vy));
        long ox = 0, oy = 0;
        if (len > 0)
        {
            ox = (long)(offset * (vx / len));
            oy = (long)(offset * (vy / len));
        }

        return (new C1.IntPoint(line.A.X - ox, line.A.Y - oy), new C1.IntPoint(line.B.X + ox, line.B.Y + oy));
    }

    private List<C1.IntPoint> GenerateRibPolygon(Type1Box wtBox)
    {
        long diagonalWidth = ScaledF(_ribWidth) / 2;
        float a = _wipeTowerWidth, b = _wipeTowerDepth;
        (C1.IntPoint A, C1.IntPoint B) line1 = (NewScale(Vector2.Zero), NewScale(new Vector2(a, b)));
        (C1.IntPoint A, C1.IntPoint B) line2 = (NewScale(new Vector2(a, 0)), NewScale(new Vector2(0, b)));
        double l1x = line1.B.X - line1.A.X, l1y = line1.B.Y - line1.A.Y;
        double line1Length = Math.Sqrt((l1x * l1x) + (l1y * l1y));
        float diagonalExtraLength = MathF.Max(0f, _ribLength - (float)(line1Length * Type1Geometry.ScalingFactor)) / 2f;
        float curLen = MathF.Abs(_wipeTowerHeight - _zPos) / _wipeTowerHeight * diagonalExtraLength;
        diagonalExtraLength = ScaledF(curLen);
        long yShift = ScaledF(_yShift);
        line1 = Extend(line1, diagonalExtraLength);
        line2 = Extend(line2, diagonalExtraLength);
        line1 = (new C1.IntPoint(line1.A.X, line1.A.Y - yShift), new C1.IntPoint(line1.B.X, line1.B.Y - yShift));
        line2 = (new C1.IntPoint(line2.A.X, line2.A.Y - yShift), new C1.IntPoint(line2.B.X, line2.B.Y - yShift));
        List<C1.IntPoint> poly1 = Type1Geometry.GenerateRectange(line1, diagonalWidth);
        List<C1.IntPoint> poly2 = Type1Geometry.GenerateRectange(line2, diagonalWidth);
        List<C1.IntPoint> poly = [NewScale(wtBox.Ld), NewScale(wtBox.Rd), NewScale(wtBox.Ru), NewScale(wtBox.Lu)];
        return Clipper1Ops.Union([poly1, poly2, poly])[0];
    }

    private List<C1.IntPoint> GenerateSupportWallNew(Type1Writer writer, Type1Box wtBox, float feedrate, bool ribWall, bool extrudePerimeter, bool skipPoints)
    {
        float retractLength = _filpar[_currentTool].RetractLength;
        float retractSpeed = _filpar[_currentTool].RetractSpeed * 60;
        List<C1.IntPoint> wallPolygon = ribWall ? GenerateRibPolygon(wtBox) : Type1Geometry.GenerateRectanglePolygon(wtBox.Ld, wtBox.Ru);
        if (_usedFillet && !(!ribWall && _yShift > Epsilon))
        {
            wallPolygon = ribWall ? Type1Geometry.RoundingPolygon(wallPolygon) : wallPolygon;
            List<C1.IntPoint> wtBoxPolygon = Type1Geometry.GenerateRectanglePolygon(wtBox.Ld, wtBox.Ru);
            wallPolygon = Clipper1Ops.Union([wallPolygon, wtBoxPolygon])[0];
        }

        if (!extrudePerimeter)
        {
            return wallPolygon;
        }

        List<List<C1.IntPoint>> resultWall;
        List<C1.IntPoint> insertSkipPolygon;
        if (skipPoints)
        {
            resultWall = Type1Geometry.ConstructGapForSkipPoints(wallPolygon, _wallSkipPoints[_curLayerId], _wipeTowerWidth, 2.5f * _perimeterWidth, out insertSkipPolygon);
        }
        else
        {
            resultWall = [Type1Geometry.ToPolyline(wallPolygon)];
            insertSkipPolygon = wallPolygon;
        }

        writer.GeneratePath(resultWall, feedrate, retractLength, retractSpeed, _usedFillet);
        if (_curLayerId == 0)
        {
            long minX = long.MaxValue, minY = long.MaxValue;
            foreach (List<C1.IntPoint> pl in resultWall)
            {
                foreach (C1.IntPoint p in pl)
                {
                    minX = Math.Min(minX, p.X);
                    minY = Math.Min(minY, p.Y);
                }
            }

            if (minX == long.MaxValue)
            {
                minX = minY = 0;
            }

            _ribOffset = new Vector2(-(float)(minX * Type1Geometry.ScalingFactor), -(float)(minY * Type1Geometry.ScalingFactor));
        }

        return insertSkipPolygon;
    }
}
