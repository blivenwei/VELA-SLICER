using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SlicerNet.Core.GCode;

/// <summary>
/// 风扇提前与起转脉冲，照原版行为自写（Lix FanMover.cpp）：写出器写完全部层之后、温度解析之前，逐输出层（同一 <see cref="GcStreamLine.OutputLayer"/> 为一段，段末缓冲全部写出，所以不跨层）处理部件风扇行：
/// 升风扇按运动时间往回挪 |<c>fan_speedup_time</c>| 秒，落点在某条 <c>G1</c> 的 10%～90% 时按比例拆开该行（两段总位移与总 E 不变）；
/// <c>fan_kickstart</c> &gt; 0 时先写 100% 再在 k·Δ% ÷ 100 秒后写目标值。模板行里的风扇行是屏障。
/// 写回指令流时不改行下标：被挪走的行标 <see cref="GcStreamLine.Dropped"/>，新行挂到前一宿主行的附属行；拆分的行宿主文本改为前段，后段挂在附属行
/// （<see cref="GcStreamLine.SplitAfter"/> 记其位置）。压力均衡已拆出的各段与速度行作为不可拆分的附属行参与（计时取 <see cref="GcStreamLine.PieceUs"/>），
/// 写回时重排该宿主的附属行，<see cref="GcStreamLine.SplitAfter"/> 仍记压力均衡的末段。
/// </summary>
internal sealed class FanMover
{
    private const double Epsilon = 1e-4;

    private readonly double _delayS;
    private readonly bool _onlyOverhangs;
    private readonly double _kickstartS;
    private readonly Func<int, byte[]> _renderFan;

    private readonly LinkedList<Item> _buffer = new();
    private readonly List<Item> _out = [];
    private double _bufferTime;
    private int _front;
    private int _back;
    private (int Fan, double Time, byte[] Raw) _kick = (0, -1, []);
    private string _role = string.Empty;

    /// <param name="renderFan">部件风扇百分比 → 行文本（同写出器 <c>fan.part</c>，含最低占空比）。</param>
    public FanMover(double speedupTimeS, bool onlyOverhangs, double kickstartS, Func<int, byte[]> renderFan)
    {
        _delayS = Math.Abs(speedupTimeS) > 0 ? Math.Max(0.01, Math.Abs(speedupTimeS)) : 0;
        _onlyOverhangs = onlyOverhangs;
        _kickstartS = kickstartS;
        _renderFan = renderFan;
    }

    private sealed class Item
    {
        public required byte[] Text;
        public long HostTextId = -1;   // 原宿主行未改的文本在文本区的位置；改过或新行为 −1
        public double Time;
        public int Fan = -1;
        public bool IsKick;
        public int Host = -1;
        public bool IsG1;
        public decimal? X, Y, Z, E;      // 起点（绝对 XY / Z；E 为相对增量时不用）
        public decimal Dx, Dy, Dz, De;   // 本行的增量
        public bool SplitTail;           // 拆分产生的后段（宿主即其 Host）
        public int Owner = -1;           // 来源宿主行（原宿主行与其附属行；新行为 −1）
        public bool LastPiece;           // 压力均衡拆分的末段（原 SplitAfter 所指的附属行）
    }

    /// <summary>对整条指令流处理（写出器调用）。</summary>
    public void Apply(GcStream stream)
    {
        GcStream.LineList lines = stream.Lines;
        var st = new GcodeTextParser.State();
        int i = 0;
        while (i < lines.Count)
        {
            if (lines[i].Section != StreamSection.Layers)
            {
                _z = Parse(lines[i].Text, ref st).Z ?? _z;
                i++;
                continue;
            }

            int layer = lines[i].OutputLayer;
            int start = i;
            var items = new List<Item>();
            while (i < lines.Count && lines[i].Section == StreamSection.Layers && lines[i].OutputLayer == layer)
            {
                GcStreamLine l = lines[i];
                items.Add(Describe(l, i, ref st));
                for (int k = 0; k < l.After.Count; k++)
                {
                    items.Add(DescribeAttached(l, i, k, ref st));
                }

                i++;
            }

            List<Item> result = ProcessChunk(items, lines);
            WriteBack(lines, start, i, result);
        }
    }

    private static GcodeTextParser.Line Parse(ReadOnlySpan<byte> text, ref GcodeTextParser.State st) =>
        GcodeTextParser.Parse(Encoding.ASCII.GetString(text).AsSpan(), ref st);

    private decimal? _z;

    private Item Describe(GcStreamLine l, int index, ref GcodeTextParser.State st)
    {
        decimal? x0 = st.X, y0 = st.Y, e0 = st.EPos;
        decimal? z0 = _z;
        GcodeTextParser.Line p = Parse(l.Text, ref st);
        decimal? z1v = p.Z ?? _z;
        string s = Encoding.ASCII.GetString(l.Text);
        // 圆弧行（G2 / G3）计 0 秒：原版只按 G0 / G1 的直线距离计时（Lix FanMover.cpp）。
        bool arc = s.StartsWith("G2 ", StringComparison.Ordinal) || s.StartsWith("G3 ", StringComparison.Ordinal);
        var it = new Item { Text = l.Text.ToArray(), HostTextId = l.TextId, Host = index, Owner = index, Time = l.IsMotion && !arc ? (l.PieceUs is { } pu ? pu[0] : l.DurationUs) / 1e6 : 0 };
        it.IsG1 = s.StartsWith("G1 ", StringComparison.Ordinal);
        if (p.Kind == GcodeTextParser.LineKind.Motion)
        {
            it.X = x0;
            it.Y = y0;
            it.Z = z0;
            it.Dx = st.X is decimal x1 && x0 is decimal xa ? x1 - xa : 0;
            it.Dy = st.Y is decimal y1 && y0 is decimal ya ? y1 - ya : 0;
            it.Dz = z1v is decimal z1 && z0 is decimal za ? z1 - za : 0;
            it.De = p.E ?? 0;
            it.E = e0;
        }

        _z = z1v;
        return it;
    }

    /// <summary>附属行（压力均衡拆出的段与速度行、螺旋补的速度行）：不可拆分的新行，计时取 <see cref="GcStreamLine.PieceUs"/>（无则 0）。</summary>
    private Item DescribeAttached(GcStreamLine l, int index, int k, ref GcodeTextParser.State st)
    {
        byte[] text = l.After[k];
        GcodeTextParser.Line p = Parse(text, ref st);
        _z = p.Z ?? _z;
        return new Item
        {
            Text = text,
            Owner = index,
            Time = l.PieceUs is { } pu && k + 1 < pu.Length ? pu[k + 1] / 1e6 : 0,
            LastPiece = k == l.SplitAfter,
        };
    }

    /// <summary>部件风扇百分比（原版 <c>get_fan_speed</c>：<c>M106</c> 不带 P 或 P1 取 S；<c>M107</c> 为 0；其余 −1），整数 100·S ÷ 255。</summary>
    private static int FanPercent(byte[] text)
    {
        string s = Encoding.ASCII.GetString(text);
        int semi = s.IndexOf(';', StringComparison.Ordinal);
        string code = (semi >= 0 ? s[..semi] : s).Trim();
        if (code.StartsWith("M107", StringComparison.Ordinal))
        {
            return 0;
        }

        if (!code.StartsWith("M106", StringComparison.Ordinal))
        {
            return -1;
        }

        double? sv = null;
        foreach (string w in code.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            if (w.StartsWith('P') && double.TryParse(w[1..], NumberStyles.Float, CultureInfo.InvariantCulture, out double pv) && pv != 1.0)
            {
                return -1;
            }

            if (w.StartsWith('S') && double.TryParse(w[1..], NumberStyles.Float, CultureInfo.InvariantCulture, out double v))
            {
                sv = v;
            }
        }

        return sv is double svv ? (int)(100 * (short)svv / 255.0) : -1;
    }

    private List<Item> ProcessChunk(List<Item> items, GcStream.LineList lines)
    {
        _out.Clear();
        _buffer.Clear();
        _bufferTime = 0;
        foreach (Item it in items)
        {
            Line(it, lines[it.Owner].Origin == LineOrigin.Template);
        }

        // 段末：缓冲全部写出（原版 process_gcode(…, flush = true)）。
        while (_buffer.First is { } f)
        {
            _out.Add(f.Value);
            if (f.Value.Fan >= 0)
            {
                _front = f.Value.Fan;
            }

            RemoveFront();
        }

        return [.. _out];
    }

    private void Line(Item it, bool custom)
    {
        string s = Encoding.ASCII.GetString(it.Text);
        if (s.StartsWith(";TYPE:", StringComparison.Ordinal))
        {
            _role = s[6..].Trim();
        }

        bool needFlush = false;
        double time = it.Time;
        int fan = FanPercent(it.Text);
        if (fan >= 0)
        {
            time = 0;
            _kick.Time = -1;
            if (!custom)
            {
                if (_back < fan)
                {
                    if (_delayS > 0 && (!_onlyOverhangs || _role == "Overhang wall"))
                    {
                        time = -1;
                        if (_kickstartS > 0 && fan > _front)
                        {
                            RemoveSlowFan(fan, _bufferTime + 1);
                            RemoveSlowFan(255, _kickstartS);
                            Advance(_renderFan(100));
                            double duration = _kickstartS * (fan - _front) / 100.0;
                            double count = duration;
                            for (LinkedListNode<Item>? n = _buffer.First; n is not null && count > 0; n = n.Next)
                            {
                                count -= n.Value.Time;
                                if (count < 0)
                                {
                                    PutInMiddle(n, n.Value.Time + count, new Item { Text = it.Text, Fan = fan, IsKick = true });
                                    break;
                                }
                            }

                            if (count > 0)
                            {
                                _kick = (fan, count, it.Text);
                            }

                            _front = fan;
                        }
                        else
                        {
                            RemoveSlowFan(fan, _bufferTime + 1);
                            Advance(it.Text);
                            _front = fan;
                        }
                    }
                    else if (_kickstartS > 0 && _back < fan - 10)
                    {
                        time = -1;
                        double duration = _kickstartS * (fan - _back) / 100.0;
                        PutInBuffer(new Item { Text = _renderFan(100), Fan = fan, IsKick = true });
                        _kick = (fan, duration, it.Text);
                    }
                }

                _back = fan;
            }
            else
            {
                needFlush = true;
            }
        }

        if (time >= 0)
        {
            it.Time = time;
            it.Fan = fan;
            PutInBuffer(it);
            if (_kick.Time > 0 && time > 0)
            {
                _kick.Time -= time;
                if (_kick.Time < 0)
                {
                    PutInMiddle(_buffer.Last!, time + _kick.Time, new Item { Text = _kick.Raw, Fan = _kick.Fan, IsKick = true });
                }
            }
        }
        else if (fan >= 0)
        {
            Drop(it); // 风扇行已挪到别处（或以起转脉冲取代）
        }

        if (time >= 0)
        {
            while (_buffer.First is { } f && (needFlush || _bufferTime - f.Value.Time > _delayS - Epsilon))
            {
                Item fd = f.Value;
                if (fd.Fan < 0 || fd.Fan != _front || fd.IsKick)
                {
                    if (fd.IsKick && fd.Fan < _front)
                    {
                        _out.Add(new Item { Text = _renderFan(fd.Fan) });
                        Drop(fd);
                        _front = fd.Fan;
                    }
                    else
                    {
                        _out.Add(fd);
                        if (fd.Fan >= 0)
                        {
                            _front = fd.Fan;
                        }
                    }
                }
                else
                {
                    Drop(fd); // 与当前值相同的风扇行不写（原版行为）
                }

                RemoveFront();
            }
        }
    }

    /// <summary>被丢弃的原宿主行：写回时标删除（新行直接不写）。</summary>
    private readonly HashSet<int> _dropped = [];

    private void Drop(Item it)
    {
        if (it.Host >= 0 && !it.SplitTail)
        {
            _dropped.Add(it.Host);
        }
    }

    private void Advance(byte[] fanText)
    {
        if (_buffer.First is { } f && (_bufferTime - (f.Value.Time * 0.1)) > _delayS)
        {
            PrintInMiddle(f.Value, _bufferTime - _delayS, new Item { Text = fanText });
            RemoveFront();
        }
        else
        {
            _out.Add(new Item { Text = fanText });
        }
    }

    private void RemoveSlowFan(int minSpeed, double pastS)
    {
        LinkedListNode<Item>? n = _buffer.First;
        while (n is not null && pastS > 0)
        {
            pastS -= n.Value.Time;
            LinkedListNode<Item>? next = n.Next;
            if (n.Value.Fan >= 0 && n.Value.Fan < minSpeed)
            {
                Drop(n.Value);
                _bufferTime -= n.Value.Time;
                _buffer.Remove(n);
            }

            n = next;
        }
    }

    private void PutInBuffer(Item it)
    {
        _buffer.AddLast(it);
        _bufferTime += it.Time;
    }

    private void RemoveFront()
    {
        _bufferTime -= _buffer.First!.Value.Time;
        _buffer.RemoveFirst();
    }

    private void PrintInMiddle(Item line, double nbSec, Item toWrite)
    {
        if (nbSec < line.Time * 0.1)
        {
            _out.Add(toWrite);
            _out.Add(line);
        }
        else if (nbSec > line.Time * 0.9)
        {
            _out.Add(line);
            _out.Add(toWrite);
        }
        else if (line.IsG1 && Split(line, nbSec / line.Time) is (Item before, Item after))
        {
            _out.Add(before);
            _out.Add(toWrite);
            _out.Add(after);
        }
        else
        {
            _out.Add(toWrite);
            _out.Add(line);
        }
    }

    private void PutInMiddle(LinkedListNode<Item> node, double nbSec, Item toWrite)
    {
        Item line = node.Value;
        if (nbSec > line.Time * 0.9)
        {
            _buffer.AddAfter(node, toWrite);
        }
        else if (nbSec < line.Time * 0.1)
        {
            _buffer.AddBefore(node, toWrite);
        }
        else if (line.IsG1 && Split(line, nbSec / line.Time) is (Item before, Item after))
        {
            _buffer.AddBefore(node, before);
            _buffer.AddBefore(node, toWrite);
            node.Value = after;
        }
        else
        {
            _buffer.AddBefore(node, toWrite);
        }
    }

    /// <summary>
    /// 把一条 G1 在比例 <paramref name="p"/> 处拆成两段：前段终点 = 起点 + p·增量（X / Y / Z 写 3 位小数，同写出格栅），E 前段 = p·E 按原行 E 的小数位数取整、
    /// 后段 = E − 前段（总 E 精确不变）；后段文本即原行。起点不明或拆后某段 E 为 0 时不拆（返回 null，调用方插在行前）。
    /// </summary>
    private static (Item Before, Item After)? Split(Item line, double p)
    {
        if (line.Host < 0 || line.SplitTail || (line.Dx != 0 && line.X is null) || (line.Dy != 0 && line.Y is null) || (line.Dz != 0 && line.Z is null))
        {
            return null;
        }

        string text = Encoding.ASCII.GetString(line.Text);
        int semi = text.IndexOf(';', StringComparison.Ordinal);
        string code = semi >= 0 ? text[..semi] : text;
        string comment = semi >= 0 ? text[semi..] : string.Empty;
        string[] words = code.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        decimal pd = (decimal)p;
        var before = new List<string>(words.Length);
        var after = new List<string>(words.Length);
        bool hasE = false;
        foreach (string w in words)
        {
            char a = w[0];
            switch (a)
            {
                case 'X' when line.Dx != 0:
                    before.Add("X" + Fmt(line.X!.Value + (line.Dx * pd), 3));
                    after.Add(w);
                    break;
                case 'Y' when line.Dy != 0:
                    before.Add("Y" + Fmt(line.Y!.Value + (line.Dy * pd), 3));
                    after.Add(w);
                    break;
                case 'Z' when line.Dz != 0:
                    before.Add("Z" + Fmt(line.Z!.Value + (line.Dz * pd), 3));
                    after.Add(w);
                    break;
                case 'E':
                {
                    hasE = true;
                    int dec = w.Contains('.', StringComparison.Ordinal) ? w.Length - w.IndexOf('.', StringComparison.Ordinal) - 1 : 0;
                    decimal e = decimal.Parse(w[1..], NumberStyles.Float, CultureInfo.InvariantCulture);
                    decimal e1 = HalfAwayFromZero(e * pd, dec);
                    decimal e2 = e - e1;
                    if (e1 == 0 || e2 == 0)
                    {
                        return null;
                    }

                    before.Add("E" + Fmt(e1, dec));
                    after.Add("E" + Fmt(e2, dec));
                    break;
                }

                default:
                    before.Add(w);
                    after.Add(w);
                    break;
            }
        }

        _ = hasE;
        var b = new Item
        {
            Text = Encoding.ASCII.GetBytes(string.Join(' ', before) + comment),
            Time = line.Time * p,
            Host = line.Host,
            IsG1 = true,
            X = line.X,
            Y = line.Y,
            Z = line.Z,
            Dx = line.Dx * pd,
            Dy = line.Dy * pd,
            Dz = line.Dz * pd,
        };
        var t = new Item
        {
            Text = Encoding.ASCII.GetBytes(string.Join(' ', after) + comment),
            Time = line.Time * (1 - p),
            Fan = line.Fan,
            Host = line.Host,
            IsG1 = true,
            SplitTail = true,
        };
        return (b, t);
    }

    private static decimal HalfAwayFromZero(decimal v, int dec)
    {
        decimal scale = 1;
        for (int k = 0; k < dec; k++)
        {
            scale *= 10;
        }

        decimal a = decimal.Floor((Math.Abs(v) * scale) + 0.5m) / scale;
        return v < 0 ? -a : a;
    }

    private static string Fmt(decimal v, int dec) => v.ToString("F" + dec.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture);

    /// <summary>
    /// 写回：<paramref name="result"/> 中原宿主行按原次序出现（只会删去、不会颠倒，原版只把风扇行往前挪）；新行与拆分后段挂到它之前最近的宿主行的附属行；
    /// 段首之前的新行挂到上一段末行（<paramref name="start"/> − 1）。
    /// </summary>
    private void WriteBack(GcStream.LineList lines, int start, int end, List<Item> result)
    {
        for (int h = start; h < end; h++)
        {
            // 原有附属行（压力均衡）已作为行参与重排，按结果重挂。
            GcStreamLine hl = lines[h];
            if (hl.After.Count != 0)
            {
                hl.ReplaceAfter([], -1);
            }

            hl.PieceUs = null;
        }

        var hostsSeen = new HashSet<int>();
        int anchor = start - 1;
        var attach = new Dictionary<int, List<(byte[] Text, bool Tail, bool Last)>>();
        foreach (Item it in result)
        {
            if (it.Host >= 0 && !it.SplitTail && !hostsSeen.Contains(it.Host) && !_dropped.Contains(it.Host))
            {
                if (it.Host < anchor)
                {
                    throw new InvalidOperationException("fan mover reordered host lines (D-MC-001 MC-6)");
                }

                hostsSeen.Add(it.Host);
                anchor = it.Host;
                GcStreamLine hostLine = lines[it.Host];
                if (it.HostTextId != hostLine.TextId)
                {
                    hostLine.Text = it.Text; // 拆分前段
                }

                continue;
            }

            if (anchor < 0)
            {
                throw new InvalidOperationException("fan mover has no host line to attach to");
            }

            if (!attach.TryGetValue(anchor, out List<(byte[] Text, bool Tail, bool Last)>? list))
            {
                list = [];
                attach[anchor] = list;
            }

            list.Add((it.Text, it.SplitTail && it.Host == anchor, it.LastPiece && it.Owner == anchor));
        }

        foreach (int d in _dropped)
        {
            if (d >= start && !hostsSeen.Contains(d))
            {
                GcStreamLine dl = lines[d];
                dl.Text = [];
                dl.Dropped = true;
            }
        }

        foreach ((int host, List<(byte[] Text, bool Tail, bool Last)> list) in attach)
        {
            for (int k = 0; k < list.Count; k++)
            {
                GcStreamLine al = lines[host];
                al.Attach(list[k].Text);
                if (list[k].Tail || list[k].Last)
                {
                    al.SplitAfter = al.After.Count - 1; // 压力均衡的末段在本处拆出的后段之后，后写者为准
                }
            }
        }

        _dropped.Clear();
    }
}
