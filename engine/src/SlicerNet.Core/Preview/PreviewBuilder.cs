using System;
using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Generic;
using System.Text;
using SlicerNet.Core.Estimate;

namespace SlicerNet.Core.Preview;

/// <summary>预览生成的固定输入。</summary>
/// <param name="FilamentCount">配置耗材数（摘要偏移 28）。</param>
/// <param name="HeadCount">机器头数。</param>
/// <param name="HeadOfFilament">生效映射：逻辑耗材 → 物理头（从 0 起）；null 表示不可用（偏移 106 写 255 并置位 2（值 4））。</param>
/// <param name="FilamentDiameters">每个配置耗材的 <c>filament_diameter</c>（mm）。</param>
/// <param name="ZOffset">配置块 <c>z_offset</c>（mm）；记录的点 = 写出位置 − 它。</param>
/// <param name="HeadOffsets">配置块每头的 <c>extruder_offset</c>（mm，按物理头号）；记录的点 = 写出位置 + 当前头偏移；null 或头未知时按 0。</param>
internal sealed record PreviewInputs(int FilamentCount, int HeadCount, IReadOnlyList<int>? HeadOfFilament, IReadOnlyList<double> FilamentDiameters,
    double ZOffset = 0, IReadOnlyList<(double X, double Y)>? HeadOffsets = null);

/// <summary>预览字节、记录条数与本次遇到的未知 <c>;TYPE:</c> 原文（每种一次，按出现顺序；阶段体据此发 W-PRV-001）。</summary>
internal sealed record PreviewResult(byte[] Bytes, long RecordCount, IReadOnlyList<string> UnknownRoles);

/// <summary>
/// 从定稿 G-code 与 P9 的 <see cref="ScanTrace"/> 生成 <c>.orcapreview</c> 字节。行的解读用共享的 <see cref="GcodeScanner"/>；本类型不计时，
/// 时间全部取自 <see cref="ScanTrace"/>，按定稿行号与命令种类顺序对齐，对不上即内部错误，不默认填 0。
/// </summary>
internal static class PreviewBuilder
{
    /// <param name="progress">逐行推进的进度区间（只用于显示）；null 不报。</param>
    public static PreviewResult Build(IReadOnlyList<byte[]> finalLines, PreviewInputs inputs, ScanTrace trace, IPreviewHeaderWriter? header = null, Pipeline.SliceProgress.Band? progress = null)
    {
        ArgumentNullException.ThrowIfNull(finalLines);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(trace);
        if (inputs.FilamentDiameters.Count != inputs.FilamentCount)
        {
            throw new ArgumentException("one filament_diameter per configured filament", nameof(inputs));
        }

        (int firstTool, double firstHeight, double firstZ) = Prescan(finalLines);
        var scanner = new GcodeScanner(new ScannerOptions(inputs.FilamentCount, inputs.HeadCount, inputs.HeadOfFilament, firstTool, firstHeight, firstZ));
        var w = new RecordWriter(inputs, trace);
        w.Dummy();
        const int progressStep = 4096; // 每 4096 行计一次（单线程，按整数百分比才报）
        for (int i = 0; i < finalLines.Count; i++)
        {
            if (progress is not null && (i + 1) % progressStep == 0)
            {
                progress.Advance(progressStep);
            }

            ScanKind kind = scanner.Step(Encoding.UTF8.GetString(finalLines[i]));
            if (kind != ScanKind.Other)
            {
                w.Command(scanner, kind, i + 1L);
            }
            else
            {
                w.Other(scanner);
            }
        }

        return w.Finish(header ?? V1PreviewHeader.Instance);
    }

    /// <summary>
    /// 第一个 <c>T</c> 的号（开打区记录的逻辑号，取初始工具；没有 <c>T</c> 时为 0），
    /// 以及第一个 <c>;LAYER_CHANGE</c> 之后首个 <c>;HEIGHT:</c> / <c>;Z:</c>（开打区取首层值）。
    /// </summary>
    private static (int FirstTool, double FirstHeight, double FirstZ) Prescan(IReadOnlyList<byte[]> lines)
    {
        int? tool = null;
        double? height = null, z = null;
        bool afterFirstLayer = false;
        var probe = new GcodeScanner(new ScannerOptions(1, 1, null, 0, 0, 0));
        foreach (byte[] raw in lines)
        {
            string line = Encoding.UTF8.GetString(raw);
            if (tool is null && line.Length >= 2 && (line[0] == 'T' || line[0] == 't') && char.IsAsciiDigit(line[1]))
            {
                int end = 1;
                while (end < line.Length && char.IsAsciiDigit(line[end]))
                {
                    end++;
                }

                if (end == line.Length || line[end] == ' ' || line[end] == ';' || line[end] == '\t')
                {
                    tool = int.Parse(line.AsSpan(1, end - 1), System.Globalization.CultureInfo.InvariantCulture);
                }
            }

            if (line == ";LAYER_CHANGE")
            {
                afterFirstLayer = true;
            }
            else if (afterFirstLayer && (line.StartsWith(";HEIGHT:", StringComparison.Ordinal) || line.StartsWith(";Z:", StringComparison.Ordinal)))
            {
                probe.Step(line);
                if (line[1] == 'H')
                {
                    height ??= probe.Height;
                }
                else
                {
                    z ??= probe.LayerZ;
                }
            }

            if (tool is not null && height is not null && z is not null)
            {
                break;
            }
        }

        return (tool ?? 0, height ?? 0, z ?? 0);
    }

    private sealed class RecordWriter(PreviewInputs inputs, ScanTrace trace)
    {
        private readonly ArrayBufferWriter<byte> _records = new();
        private readonly List<string> _unknownRoles = [];
        private readonly HashSet<string> _unknownSeen = new(StringComparer.Ordinal);
        private int _next;
        private long _count;
        private (double X, double Y, double Z) _prevEnd;
        private bool _untrusted = true;   // 文件开头位置未知
        private uint _maxLayer;
        private double _minX = double.PositiveInfinity, _minY = double.PositiveInfinity, _minZ = double.PositiveInfinity;
        private double _maxX = double.NegativeInfinity, _maxY = double.NegativeInfinity, _maxZ = double.NegativeInfinity;

        /// <summary>
        /// 第 0 条：哑元 Noop（原生渲染器要求第 0 条为 Noop 且层号 0）。全部数值为 0，
        /// 对象标签 −1，物理头 255 并置位 2（值 4），G-code 行号 0。之后第 1 条的起点 = 哑元终点 (0, 0, 0)。
        /// </summary>
        public void Dummy()
        {
            Span<byte> r = _records.GetSpan(PreviewFormat.RecordSize)[..PreviewFormat.RecordSize];
            r.Clear();
            BinaryPrimitives.WriteInt32LittleEndian(r[96..], -1);
            r[105] = PreviewFormat.FlagHeadUnknown;
            r[106] = PreviewFormat.UnknownHead;
            _records.Advance(PreviewFormat.RecordSize);
            _prevEnd = (0, 0, 0);
            _count++;
        }

        /// <summary>不生成记录的行：只记录位置是否变为未知。</summary>
        public void Other(GcodeScanner s)
        {
            if (s.LostPosition)
            {
                _untrusted = true;
            }
        }

        public void Command(GcodeScanner s, ScanKind kind, long line)
        {
            ScanTraceEntry e = NextEntry(line, kind == ScanKind.Toolchange ? TraceKind.Toolchange : TraceKind.Move);
            if (kind == ScanKind.Toolchange)
            {
                Expect(e, 1, line);
                // 起点 = 终点 = 换刀前的位置；逻辑号与物理号取换入工具（〔原版行为〕）。
                // 换刀不改变记录序列中的位置：下一条记录的起点 = 换刀前的位置。
                Emit(s, PreviewMove.Toolchange, _count == 0 ? PrintPoint(s, s.Start) : _prevEnd, 0, e.SegmentSeconds.Span[0], 0, e.LayerSeconds, internalSegment: false, trusted: false, line);
                return;
            }

            bool trusted = !_untrusted;   // 位置未知之后的第一条有位移的移动不置可绘位；只含 E 的回抽 / 回填不消耗这一标记
            if (kind == ScanKind.Arc || s.XyzChanged)
            {
                _untrusted = false;
            }
            double totalE = EstimateFormat.ToDouble(s.DeltaENano);   // 精确十进制 → binary64
            if (kind == ScanKind.Arc)
            {
                IReadOnlyList<(double X, double Y, double Z)> seg = s.ArcSegments;
                Expect(e, seg.Count, line);
                double perSegment = totalE / seg.Count, written = 0;
                for (int k = 0; k < seg.Count; k++)
                {
                    double de = k == seg.Count - 1 ? totalE - written : perSegment;
                    written += de;
                    PreviewMove type = de > 0 ? PreviewMove.Extrude : de < 0 ? PreviewMove.Wipe : PreviewMove.Travel;
                    Emit(s, type, PrintPoint(s, seg[k]), de, e.SegmentSeconds.Span[k], e.SegmentPeakSpeed.Span[k], e.LayerSeconds, internalSegment: k < seg.Count - 1, trusted, line);
                }

                return;
            }

            Expect(e, 1, line);
            PreviewMove move = s.XyzChanged
                ? totalE > 0 ? PreviewMove.Extrude : totalE < 0 ? PreviewMove.Wipe : PreviewMove.Travel
                : totalE < 0 ? PreviewMove.Retract : PreviewMove.Unretract;
            Emit(s, move, PrintPoint(s, s.End), totalE, e.SegmentSeconds.Span[0], e.SegmentPeakSpeed.Span[0], e.LayerSeconds, internalSegment: false, trusted, line);
        }

        /// <summary>
        /// 写出位置（G-code 坐标）换成打印坐标：x + 当前头 <c>extruder_offset</c>.x、y + .y、z − <c>z_offset</c>〔Lix GCodeProcessor.cpp〕。
        /// 偏移全为 0 时原样返回。
        /// </summary>
        private (double X, double Y, double Z) PrintPoint(GcodeScanner s, (double X, double Y, double Z) g)
        {
            (double X, double Y) off = s.HeadOf(s.CurrentTool) is int h && inputs.HeadOffsets is { } ho && h >= 0 && h < ho.Count ? ho[h] : (0, 0);
            return off == (0, 0) && inputs.ZOffset == 0 ? g : (g.X + off.X, g.Y + off.Y, g.Z - inputs.ZOffset);
        }

        public PreviewResult Finish(IPreviewHeaderWriter header)
        {
            if (_next != trace.Entries.Count)
            {
                throw new InvalidOperationException("scan trace has entries without preview records (first unmatched line " + trace.Entries[_next].Line + ")");
            }

            byte[] bytes = new byte[PreviewFormat.RecordsOffset + _records.WrittenCount];
            Span<byte> summary = bytes.AsSpan(PreviewFormat.SummaryOffset, PreviewFormat.SummarySize);
            bool hasBox = _minX <= _maxX;
            BinaryPrimitives.WriteUInt32LittleEndian(summary[0..], PreviewFormat.StructVersion);
            BinaryPrimitives.WriteUInt32LittleEndian(summary[4..], PreviewFormat.RecordSize);
            BinaryPrimitives.WriteUInt64LittleEndian(summary[8..], PreviewFormat.Generation);
            BinaryPrimitives.WriteUInt64LittleEndian(summary[16..], (ulong)_count);
            BinaryPrimitives.WriteUInt32LittleEndian(summary[24..], _maxLayer + 1);   // 至少有哑元一条
            BinaryPrimitives.WriteUInt32LittleEndian(summary[28..], (uint)inputs.FilamentCount);
            F32(summary, 32, trace.TotalSeconds);
            F32(summary, 36, 0);   // U1 没有静音模式，写 0（C# 端 v1；取代 PRV-P03 暂行"同普通模式"）
            F32(summary, 40, hasBox ? _minX : 0);
            F32(summary, 44, hasBox ? _minY : 0);
            F32(summary, 48, hasBox ? _minZ : 0);
            F32(summary, 52, hasBox ? _maxX : 0);
            F32(summary, 56, hasBox ? _maxY : 0);
            F32(summary, 60, hasBox ? _maxZ : 0);
            _records.WrittenSpan.CopyTo(bytes.AsSpan(PreviewFormat.RecordsOffset));

            Span<byte> head = bytes.AsSpan(0, PreviewFormat.HeaderSize);
            header.Write(head, (ulong)_count);
            return new PreviewResult(bytes, _count, _unknownRoles);
        }

        private ScanTraceEntry NextEntry(long line, TraceKind kind)
        {
            if (_next >= trace.Entries.Count)
            {
                throw new InvalidOperationException("scan trace has no entry for line " + line);
            }

            ScanTraceEntry e = trace.Entries[_next++];
            if (e.Line != line || e.Kind != kind)
            {
                throw new InvalidOperationException("scan trace entry (line " + e.Line + ", " + e.Kind + ") does not match line " + line + " (" + kind + ")");
            }

            return e;
        }

        private static void Expect(ScanTraceEntry e, int segments, long line)
        {
            if (e.Segments != segments)
            {
                throw new InvalidOperationException("scan trace entry for line " + line + " has " + e.Segments + " segments, expected " + segments);
            }
        }

        private void Emit(GcodeScanner s, PreviewMove type, (double X, double Y, double Z) end, double de, double seconds, double peak, double layerSeconds, bool internalSegment, bool trusted, long line)
        {
            (double X, double Y, double Z) start = _count == 0 ? end : _prevEnd;
            double dx = end.X - start.X, dy = end.Y - start.Y, dz = end.Z - start.Z;
            double length = type == PreviewMove.Toolchange ? 0 : Math.Sqrt((dx * dx) + (dy * dy) + (dz * dz));
            int logical = s.CurrentTool;
            if (logical < 0 || logical > byte.MaxValue)
            {
                throw new InvalidOperationException("logical filament number out of the u8 range");
            }

            int? head = s.HeadOf(logical);
            byte flags = 0;
            if (internalSegment)
            {
                flags |= PreviewFormat.FlagInternalSegment;
            }

            bool drawable = type is PreviewMove.Travel or PreviewMove.Wipe or PreviewMove.Extrude;
            if (_count > 0 && drawable && trusted && (PreviewFormat.ToF32(start.X) != PreviewFormat.ToF32(end.X)
                || PreviewFormat.ToF32(start.Y) != PreviewFormat.ToF32(end.Y) || PreviewFormat.ToF32(start.Z) != PreviewFormat.ToF32(end.Z)))
            {
                flags |= PreviewFormat.FlagDrawable;
            }

            if (head is null)
            {
                flags |= PreviewFormat.FlagHeadUnknown;
            }

            bool extrude = type == PreviewMove.Extrude;
            double area = 0, width = 0, height = 0;
            if (extrude && length > 0)
            {
                double d = inputs.FilamentDiameters[logical];
                area = de * Math.PI * (d / 2) * (d / 2) / length;
                height = s.Height;
                width = height > 0 ? Math.Max((area + ((1 - (Math.PI / 4)) * height * height)) / height, height) : 0;
            }

            ushort role = type is PreviewMove.Extrude or PreviewMove.Wipe ? Role(s.Role) : (ushort)0;
            uint layer = (uint)Math.Max(0, s.LayerChanges - 1);

            Span<byte> r = _records.GetSpan(PreviewFormat.RecordSize)[..PreviewFormat.RecordSize];
            r.Clear();
            F32(r, 0, start.X);
            F32(r, 4, start.Y);
            F32(r, 8, start.Z);
            F32(r, 12, end.X);
            F32(r, 16, end.Y);
            F32(r, 20, end.Z);
            F32(r, 24, de);
            F32(r, 28, s.CommandedSpeed);
            F32(r, 32, peak);
            F32(r, 36, width);
            F32(r, 40, height);
            F32(r, 44, area);
            F32(r, 48, length);
            F32(r, 52, s.FanPercent);
            F32(r, 56, s.CurrentToolTargetTemp);
            F32(r, 60, s.CurrentToolPressureAdvance);
            F32(r, 64, s.Accel);
            F32(r, 68, s.SquareCornerVelocity);
            F32(r, 72, seconds);
            F32(r, 76, 0);   // 静音模式：U1 无，写 0
            F32(r, 80, 0);   // LayerDuration：读取方不用，写 0（C# 端 v1 建议）
            F32(r, 84, 0);   // PrintZ：U1 上原版恒为 0，写 0
            BinaryPrimitives.WriteUInt32LittleEndian(r[88..], checked((uint)line));
            BinaryPrimitives.WriteUInt32LittleEndian(r[92..], layer);
            BinaryPrimitives.WriteInt32LittleEndian(r[96..], -1);   // ObjectLabelId：U1 上原版恒为 −1
            BinaryPrimitives.WriteUInt16LittleEndian(r[100..], role);
            r[102] = (byte)type;
            r[103] = (byte)logical;
            r[104] = (byte)logical;   // 颜色序号 = 逻辑耗材号（PRV-P06，slicerpro-3 口径）
            r[105] = flags;
            r[106] = head is int h ? (byte)h : PreviewFormat.UnknownHead;
            _records.Advance(PreviewFormat.RecordSize);

            if (drawable)
            {
                Box(end);   // 包围盒只统计 Travel / Wipe / Extrude 记录的终点（C# 端 v1，与原生侧同口径）
            }

            _maxLayer = Math.Max(_maxLayer, layer);
            _prevEnd = end;
            _count++;
        }

        private ushort Role(string? text)
        {
            if (text is null)
            {
                return PreviewFormat.RoleCustom;
            }

            if (PreviewFormat.Roles.TryGetValue(text, out ushort role))
            {
                return role;
            }

            if (_unknownSeen.Add(text))
            {
                _unknownRoles.Add(text);
            }

            return 0;
        }

        private void Box((double X, double Y, double Z) p)
        {
            _minX = Math.Min(_minX, p.X);
            _minY = Math.Min(_minY, p.Y);
            _minZ = Math.Min(_minZ, p.Z);
            _maxX = Math.Max(_maxX, p.X);
            _maxY = Math.Max(_maxY, p.Y);
            _maxZ = Math.Max(_maxZ, p.Z);
        }

        private static void F32(Span<byte> span, int offset, double value) =>
            BinaryPrimitives.WriteSingleLittleEndian(span[offset..], PreviewFormat.ToF32(value));
    }
}
