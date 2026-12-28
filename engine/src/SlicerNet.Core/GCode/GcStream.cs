using System;
using System.Collections.Generic;
using System.Text;
using SlicerNet.Core.Model;

namespace SlicerNet.Core.GCode;

internal enum LineOrigin : byte
{
    Engine,
    Template,
}

/// <summary>一行所在的区段（P9 / P10 归类用）。</summary>
internal enum StreamSection : byte
{
    Header,
    StartTemplate,
    Prologue,
    Layers,
    EndTemplate,
    Trailer,
}

/// <summary>
/// 指令流中的一行（不含 LF）：写出流 <see cref="GcStream"/> 中一行的句柄（流 + 行下标），各属性读写转到流的行表与文本区。
/// <see cref="Text"/> 只在温度解析时对占位行改写一次；改写即写入文本区的新位置，<see cref="TextId"/> 随之改变（"位置相同"即"未改写"）。
/// <see cref="After"/> 为挂在本行之后的附属行（预热）；<see cref="DurationUs"/> 为温度解析用的简化估时（模板行为 0）。
/// </summary>
internal readonly struct GcStreamLine
{
    private readonly GcStream _stream;
    private readonly int _index;

    internal GcStreamLine(GcStream stream, int index)
    {
        _stream = stream;
        _index = index;
    }

    /// <summary>本行在流中的下标（指令序号）。</summary>
    public int Index => _index;

    /// <summary>本行文本（文本区中的只读视图）；赋值即写入文本区的新位置。</summary>
    public ReadOnlySpan<byte> Text
    {
        get => _stream.TextOf(_index);
        internal set => _stream.SetText(_index, value);
    }

    /// <summary>本行文本在文本区中的位置：行的身份。改写后不同。</summary>
    public long TextId => _stream.Rec(_index).Text;

    public LineOrigin Origin => _stream.Rec(_index).Origin;

    public StreamSection Section => _stream.Rec(_index).Section;

    public int OutputLayer => _stream.Rec(_index).OutputLayer;

    public FilamentId Tool => _stream.Rec(_index).Tool;

    public bool IsMotion => (_stream.Rec(_index).Flags & GcStream.FlagMotion) != 0;

    public long DurationUs
    {
        get => _stream.Rec(_index).DurationUs;
        internal set => _stream.Rec(_index).DurationUs = value;
    }

    /// <summary>
    /// 压力均衡拆分的行：宿主文本与各附属行的简化估时（µs；第 0 项为宿主文本，第 1 + k 项为 <see cref="After"/>[k]，非运动行为 0），
    /// 供其后的风扇重排逐段计时；<see cref="DurationUs"/> 为全部各段之和。风扇重排用后清空；未拆分为 null。
    /// </summary>
    internal long[]? PieceUs
    {
        get => _stream.ExtraOf(_index)?.PieceUs;
        set
        {
            if (value is not null || _stream.ExtraOf(_index) is not null)
            {
                _stream.ExtraFor(_index).PieceUs = value;
            }
        }
    }

    public IReadOnlyList<byte[]> After => (IReadOnlyList<byte[]>?)_stream.ExtraOf(_index)?.After ?? [];

    internal void Attach(byte[] line) => (_stream.ExtraFor(_index).After ??= []).Add(line);

    internal void ReplaceAfter(List<byte[]> after, int splitAfter)
    {
        if (after.Count == 0 && splitAfter < 0 && _stream.ExtraOf(_index) is null)
        {
            return;
        }

        GcStream.LineExtra x = _stream.ExtraFor(_index);
        x.After = after.Count == 0 ? null : after;
        x.SplitAfter = splitAfter;
    }

    /// <summary>被风扇重排挪走的行：文本已清空，输出时不写这一行（附属行照写）；解析类检查看到的是空行。</summary>
    public bool Dropped
    {
        get => (_stream.Rec(_index).Flags & GcStream.FlagDropped) != 0;
        internal set => _stream.SetFlag(_index, GcStream.FlagDropped, value);
    }

    /// <summary>本行被拆成多段时：宿主文本为第一段，末段在 <see cref="After"/> 中的下标；其间的附属运动行（<see cref="IsPieceText"/>）为中间段，其余附属行（速度行、风扇行）不属原行；未拆分为
    /// −1。守恒检查与回抽检查把各段当作一条原行判。</summary>
    public int SplitAfter
    {
        get => _stream.ExtraOf(_index)?.SplitAfter ?? -1;
        internal set
        {
            if (value >= 0 || _stream.ExtraOf(_index) is not null)
            {
                _stream.ExtraFor(_index).SplitAfter = value;
            }
        }
    }

    /// <summary>附属行是否为拆分的一段（<c>G1</c> 后紧接 X / Y / Z / E 坐标字；速度行 <c>G1 F</c>、风扇行等不是）。</summary>
    internal static bool IsPieceText(ReadOnlySpan<byte> text) =>
        text.Length > 3 && text.StartsWith("G1 "u8) && text[3] is (byte)'X' or (byte)'Y' or (byte)'Z' or (byte)'E';

    /// <summary>
    /// 本行（拆分时为整条原行）的终点是悬垂降速 / 悬垂风扇估计插入的变速点：照原版按自身坐标取三位小数写出，不一定精确落在量化输入段上；
    /// 守恒检查对该端点放宽到写出取整误差。
    /// </summary>
    public bool EndsAtOverhangSplit
    {
        get => (_stream.Rec(_index).Flags & GcStream.FlagOverhangSplit) != 0;
        internal set => _stream.SetFlag(_index, GcStream.FlagOverhangSplit, value);
    }

    /// <summary>宿主行是不计时的标记行（TCO 头与开关行）；附属行的标记见 <see cref="GcStream.MarkerLines"/>。</summary>
    internal bool IsMarker => (_stream.Rec(_index).Flags & GcStream.FlagMarker) != 0;

    /// <summary>本行宿主文本的身份。</summary>
    internal GcLineRef Ref => new(TextId, null);
}

internal readonly struct GcLineRef : IEquatable<GcLineRef>
{
    public GcLineRef(long hostText, byte[]? after)
    {
        HostText = after is null ? hostText : -1;
        AfterLine = after;
    }

    /// <summary>宿主行的文本位置；附属行为 −1。</summary>
    public long HostText { get; }

    /// <summary>附属行的数组引用；宿主行为 null。</summary>
    public byte[]? AfterLine { get; }

    public static GcLineRef OfAfter(byte[] line) => new(-1, line);

    public bool Equals(GcLineRef other) => HostText == other.HostText && ReferenceEquals(AfterLine, other.AfterLine);

    public override bool Equals(object? obj) => obj is GcLineRef r && Equals(r);

    public override int GetHashCode() => AfterLine is null ? HostText.GetHashCode() : System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(AfterLine);

    public static bool operator ==(GcLineRef left, GcLineRef right) => left.Equals(right);

    public static bool operator !=(GcLineRef left, GcLineRef right) => !left.Equals(right);
}

/// <summary>只追加的分块文本区：块 1 MiB（大对象堆，建好后不搬、不扩容拷贝）；一行不跨块，超过一块的行单独成块。位置 = 块号 &lt;&lt; 20 | 块内偏移；每次写入至少占 1
/// 字节，位置互不相同。块目录按"复制后发布"增长：已交出的位置可在任意线程读。</summary>
internal sealed class GcTextArena
{
    internal const int ChunkBits = 20;
    private const int ChunkSize = 1 << ChunkBits;
    private const long OffsetMask = ChunkSize - 1;

    private byte[][] _chunks = new byte[16][];
    private int _count;
    private byte[]? _current;
    private int _used;

    /// <summary>写入一行文本，返回其位置。</summary>
    public long Append(ReadOnlySpan<byte> text)
    {
        int need = Math.Max(1, text.Length);
        if (_current is null || _used + need > _current.Length)
        {
            NewChunk(need);
        }

        long id = ((long)(_count - 1) << ChunkBits) | (uint)_used;
        text.CopyTo(_current.AsSpan(_used));
        _used += need;
        return id;
    }

    public ReadOnlySpan<byte> Get(long id, int length) =>
        System.Threading.Volatile.Read(ref _chunks)[(int)(id >> ChunkBits)].AsSpan((int)(id & OffsetMask), length);

    [System.Diagnostics.CodeAnalysis.MemberNotNull(nameof(_current))]
    private void NewChunk(int need)
    {
        var chunk = new byte[Math.Max(ChunkSize, need)];
        byte[][] dir = _chunks;
        if (_count == dir.Length)
        {
            var grown = new byte[dir.Length * 2][];
            Array.Copy(dir, grown, dir.Length);
            dir = grown;
        }

        dir[_count] = chunk;
        System.Threading.Volatile.Write(ref _chunks, dir);
        _count++;
        _current = chunk;
        _used = 0;
    }
}

internal readonly record struct ExtrusionBlock(int Start, int End, byte Role, bool Joins = true);

/// <summary>P8 的输出：只追加、确定的行序列。行号 = 下标（<c>StreamPosition</c>）；P9 在其上插入 <c>M73</c>、时间行与尾部统计段并定稿物理行号。</summary>
internal sealed class GcStream
{
    private const int PageBits = 13;
    private const int PageSize = 1 << PageBits;

    internal const byte FlagMotion = 1;
    internal const byte FlagDropped = 2;
    internal const byte FlagOverhangSplit = 4;
    internal const byte FlagMarker = 8;

    private readonly GcTextArena _text = new();
    private LineRec[][] _pages = new LineRec[16][];
    private int _count;
    private readonly List<LineExtra> _extras = [];
    private readonly List<int> _towerBlockStarts = [];

    internal struct LineRec
    {
        public long Text;
        public long DurationUs;
        public int Length;
        public int OutputLayer;
        public FilamentId Tool;
        public int Extra;
        public LineOrigin Origin;
        public StreamSection Section;
        public byte Flags;
    }

    /// <summary>少数行才有的附加项：附属行、压力均衡的分段估时、拆分末段下标。</summary>
    internal sealed class LineExtra
    {
        public List<byte[]>? After;
        public long[]? PieceUs;
        public int SplitAfter = -1;
    }

    /// <summary>各行（句柄）；按下标取、可枚举，行数即 <see cref="NextPosition"/>。</summary>
    public LineList Lines => new(this);

    /// <summary>流各行的只读表视图（句柄按下标即时给出）。</summary>
    internal readonly struct LineList(GcStream stream) : IReadOnlyList<GcStreamLine>
    {
        public int Count => stream._count;

        public GcStreamLine this[int index]
        {
            get
            {
                if ((uint)index >= (uint)stream._count)
                {
                    throw new ArgumentOutOfRangeException(nameof(index));
                }

                return new GcStreamLine(stream, index);
            }
        }

        public Enumerator GetEnumerator() => new(stream);

        IEnumerator<GcStreamLine> IEnumerable<GcStreamLine>.GetEnumerator() => GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();

        internal struct Enumerator(GcStream stream) : IEnumerator<GcStreamLine>
        {
            private int _i = -1;

            public readonly GcStreamLine Current => new(stream, _i);

            readonly object System.Collections.IEnumerator.Current => Current;

            public bool MoveNext() => ++_i < stream._count;

            public void Reset() => _i = -1;

            public readonly void Dispose()
            {
            }
        }
    }

    internal ref LineRec Rec(int index) => ref System.Threading.Volatile.Read(ref _pages)[index >> PageBits][index & (PageSize - 1)];

    internal ReadOnlySpan<byte> TextOf(int index)
    {
        ref LineRec r = ref Rec(index);
        return _text.Get(r.Text, r.Length);
    }

    internal ReadOnlySpan<byte> TextAt(long id, int length) => _text.Get(id, length);

    internal void SetText(int index, ReadOnlySpan<byte> text)
    {
        ref LineRec r = ref Rec(index);
        r.Text = _text.Append(text);
        r.Length = text.Length;
    }

    internal void SetFlag(int index, byte flag, bool on)
    {
        ref LineRec r = ref Rec(index);
        r.Flags = on ? (byte)(r.Flags | flag) : (byte)(r.Flags & ~flag);
    }

    internal LineExtra? ExtraOf(int index) => Rec(index).Extra is int e and >= 0 ? _extras[e] : null;

    internal LineExtra ExtraFor(int index)
    {
        ref LineRec r = ref Rec(index);
        if (r.Extra < 0)
        {
            r.Extra = _extras.Count;
            _extras.Add(new LineExtra());
        }

        return _extras[r.Extra];
    }

    /// <summary>把宿主行 <paramref name="index"/> 登记为不计时的标记行（TCO 头与开关行）。</summary>
    internal void MarkHostMarker(int index) => SetFlag(index, FlagMarker, true);


    /// <summary>
    /// 塔段 / 换刀块的起点（其第一行的下标，按写出顺序）：对象片段出口断言 (ii) 的尾段扫描到此为止，换刀模板与塔内的行不属出口次序。
    /// </summary>
    public IReadOnlyList<int> TowerBlockStarts => _towerBlockStarts;

    /// <summary>登记一个塔段 / 换刀块从下一行开始（写出器在强制出口之后、进塔之前调用）。</summary>
    public void MarkTowerBlockStart() => _towerBlockStarts.Add(_count);

    /// <summary>无塔换刀块的起点：此前任何对象片段出口的区间到此为止（其后是原地回抽、纯 Z 与换刀，不是 XY 空驶）。同时登记为塔段 / 换刀块起点。</summary>
    public IReadOnlyList<int> TowerlessToolchangeStarts => _towerlessStarts;

    private readonly List<int> _towerlessStarts = [];

    /// <summary>登记一个无塔换刀块从下一行开始。</summary>
    public void MarkTowerlessToolchangeStart()
    {
        _towerlessStarts.Add(_count);
        _towerBlockStarts.Add(_count);
    }

    /// <summary>延时摄影模板从下一行开始：此前的对象片段出口到此为止，同无塔换刀块（出口之后是模板，模板内的运动不属出口次序）。</summary>
    public void MarkTemplateBlockStart() => MarkTowerlessToolchangeStart();

    private readonly List<int> _heldStarts = [];
    private readonly List<int> _heldEnds = [];

    /// <summary>无塔换刀照原版留在对象片段内的一段：从起点行（换刀回抽之前）起，到推迟写出的 <c>EXCLUDE_OBJECT_END</c> 行为止。写出后断言把起点当作片段在此结束，其后到推迟的 END 之间按片段外处理。两表按写出顺序一一对应。</summary>
    public IReadOnlyList<int> HeldSegmentStarts => _heldStarts;

    public IReadOnlyList<int> HeldSegmentEnds => _heldEnds;

    /// <summary>登记留在片段内的一段从下一行开始。</summary>
    public void MarkHeldSegmentStart() => _heldStarts.Add(_count);

    /// <summary>登记推迟写出的 END 为下一行。</summary>
    public void MarkHeldSegmentEnd() => _heldEnds.Add(_count);

    /// <summary>S8 插入的标记行（<c>M400</c>、<c>M118 TCO …</c>）等附属行，按引用识别：P9 计时时把它们当不计时的空注释，账本、写出与行号照常。没有插入时为 null。开关行、TCO
    /// 头两行是宿主行，以行标记位登记（<see cref="MarkHostMarker"/>）。</summary>
    internal HashSet<byte[]>? MarkerLines { get; set; }

    /// <summary>有开关行时 TCO 头 final 文档的 <c>tower</c> 值（JSON 文本）；没有开关时为 null。经 P9 交给 CLI 原位改写。</summary>
    internal string? TcoTowerJson { get; set; }

    /// <summary>
    /// 分道塔开关打开时分道塔作业数据的配置侧输入；P9 对最终文件扫描后写成 <c>tco.lane_input/1</c>、<c>tco.lane_plan/1</c>。
    /// 开关关着时为 null（不求分道计划）；文件条件见 <see cref="JobReportFiles"/>。
    /// </summary>
    internal ToolChange.Lane.LaneReportContext? LaneReport { get; set; }

    /// <summary>有开关行或调用方要作业数据时 U1-TCO 作业报告的配置侧输入；P9 对最终文件扫描后写成三份 JSON。都没有时为 null。</summary>
    internal ToolChange.Report.JobReportContext? JobReport { get; set; }

    /// <summary>作业报告与分道塔作业数据写成 <c>tco_*.json</c> 文件交 CLI（有开关行）；只因调用方要而产出时为 false。</summary>
    internal bool JobReportFiles { get; set; }

    /// <summary>S7（<c>u1tco_time_model = 1</c>）：P9 照现行口径定 <c>M73</c> 位置，数值、预计时间与尾部总时长改用固件口径。</summary>
    internal bool TimeModel { get; set; }

    /// <summary>挤出块：写出器每写一条挤出路径（悬垂分段时每段）登记一块——从速度行的位置起到最后一条挤出行之后，按写出顺序，互不重叠；对应原版 <c>;_EXTRUDE_SET_SPEED</c> 到 <c>;_EXTRUDE_END</c>
    /// 之间。只在开压力均衡时登记，否则为 null。</summary>
    internal List<ExtrusionBlock>? ExtrusionBlocks { get; set; }

    public long NextPosition => _count;

    public void Add(ReadOnlySpan<byte> text, LineOrigin origin, StreamSection section, int outputLayer, FilamentId tool, bool isMotion, long durationUs = 0)
    {
        CheckLine(text);
        LineRec[][] pages = _pages;
        int page = _count >> PageBits;
        if ((_count & (PageSize - 1)) == 0)
        {
            if (page == pages.Length)
            {
                var grown = new LineRec[pages.Length * 2][];
                Array.Copy(pages, grown, pages.Length);
                pages = grown;
            }

            pages[page] = new LineRec[PageSize];
            System.Threading.Volatile.Write(ref _pages, pages);
        }

        pages[page][_count & (PageSize - 1)] = new LineRec
        {
            Text = _text.Append(text), Length = text.Length, Origin = origin, Section = section, OutputLayer = outputLayer, Tool = tool,
            Flags = isMotion ? FlagMotion : (byte)0, DurationUs = durationUs, Extra = -1,
        };
        _count++;
    }

    private static void CheckLine(ReadOnlySpan<byte> text)
    {
        if (text.IndexOfAny((byte)'\n', (byte)'\r') >= 0)
        {
            throw new InvalidOperationException("a stream line must not contain a line break");
        }
    }

    public void AddBlank(StreamSection section, int outputLayer, FilamentId tool) =>
        Add(ReadOnlySpan<byte>.Empty, LineOrigin.Engine, section, outputLayer, tool, false);

    /// <summary>调试用：整份文本（LF 连接，末尾 LF）。</summary>
    public string ToText()
    {
        var sb = new StringBuilder();
        foreach (GcStreamLine l in Lines)
        {
            if (!l.Dropped)
            {
                sb.Append(Encoding.UTF8.GetString(l.Text)).Append('\n');
            }

            foreach (byte[] a in l.After)
            {
                sb.Append(Encoding.UTF8.GetString(a)).Append('\n');
            }
        }

        return sb.ToString();
    }
}
