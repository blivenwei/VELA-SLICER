using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text;

namespace SlicerNet.Core.Estimate;

/// <summary>账本扫描的输入事实。</summary>
/// <param name="FilamentCount">配置耗材数（<c>filament_diameter</c> 的元素个数）。</param>
/// <param name="HeadCount">机器头数（<c>nozzle_diameter</c> 的元素个数）。</param>
/// <param name="FilamentMap">生效映射，元素为从 1 起的头号；null 表示缺失。</param>
/// <param name="PreToolFilament">第一个 <c>T</c> 之前的挤出归属的耗材：管线中为 <c>Facts.InitialFilament</c>；null 表示取文件中第一个 <c>T</c> 的号，没有 <c>T</c> 时为 0（独立运行）。</param>
/// <param name="MapUnparsable">配置块中**有** <c>filament_map</c> 行但 <c>ConfigBlockMap.Parse</c> 返回
/// null：一律按映射不可用处理，不得当作缺键（否则单耗材而映射文本损坏的文件会被当成恒等放过）。<paramref name="FilamentMap"/> 须为 null。</param>
internal sealed record LedgerInputs(int FilamentCount, int HeadCount, IReadOnlyList<int>? FilamentMap, int? PreToolFilament, bool MapUnparsable = false);

/// <summary>账本扫描的结果：账本本身，以及第一个 <c>T</c> 的号与"第一个 T 之前是否有挤出移动"（窄断言用）。</summary>
internal sealed record LedgerScan(FilamentLedger Ledger, int? FirstTool, bool HasPreToolExtrusion, int TowerLayers = 0);

/// <summary>
/// 从 G-code 物理行求耗材账本，统计口径与过渡实现 <c>InterimAssembly.Statistics</c> 逐条相同：计入 G0–G3 中 E 增量为正、且 X 或 Y 的文本值确实改变的移动；
/// "X 或 Y 改变"比较本行文本值与该轴上一次出现的文本值，宏与换刀不重置，<c>G91</c> 区间内非零即改变；换刀次数不计第一个 <c>T</c> 与同号 <c>T</c>。
/// 每条计入的挤出按判定表归入一个用量角色，另按 <c>; WIPE_TOWER_START</c> / <c>END</c> 记塔段、按 <c>;LAYER_CHANGE</c> 记换刀所在层。当前耗材不在配置耗材范围内的挤出不计。
/// </summary>
internal static class LedgerScanner
{
    private const string TowerStart = "; WIPE_TOWER_START";
    private const string TowerEnd = "; WIPE_TOWER_END";
    private const string LayerChange = ";LAYER_CHANGE";
    private const string CpStart = "; CP TOOLCHANGE START";
    private const string CpEnd = "; CP TOOLCHANGE END";
    private const string CpUnload = "; CP TOOLCHANGE UNLOAD";
    private const string CpWipe = "; CP TOOLCHANGE WIPE";
    private const string CpWall = "; CP TOOLCHANGE WALL";
    private const string ToolchangeTag = "; toolchange #";
    private const string BrimStart = "; WIPE_TOWER_BRIM_START";
    private const string BrimEnd = "; WIPE_TOWER_BRIM_END";
    private const string EmptyStart = "; CP EMPTY GRID START";
    private const string EmptyEnd = "; CP EMPTY GRID END";

    /// <summary>对定稿写出流的第一遍行序扫描（逐行按需解码，不先建全表）。</summary>
    internal static LedgerScan Scan(FinalLines lines, LedgerInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var core = new Incremental(inputs);
        for (int k = 0; k < lines.Count; k++)
        {
            core.Push(lines.Decode(k));
        }

        return core.Finish();
    }

    public static LedgerScan Scan(IReadOnlyList<byte[]> lines, LedgerInputs inputs)
    {
        ArgumentNullException.ThrowIfNull(lines);
        var core = new Incremental(inputs);
        foreach (byte[] raw in lines)
        {
            core.Push(raw);
        }

        return core.Finish();
    }

    /// <summary>逐行推进的账本扫描：<see cref="Scan"/> 即逐行推入后收尾，只有这一份状态机。唯一要往后看的是"换刀块内有无换刀"：块标志在块尾、下一个块首或文件结尾时确定，之前块首及其后的行先缓冲。</summary>
    internal sealed class Incremental
    {
        private readonly LedgerInputs _inputs;
        private readonly int?[] _headOf;
        private readonly FilamentLedger _ledger;

        // 第一级：换刀块标志（块内有无 ; toolchange # 行），已确定的块数。
        private readonly List<bool> _blocks = [];
        private int _finalBlocks;
        private bool _open;

        // 第二级：原逐行状态机。
        private readonly Queue<string> _pending = new();
        private int _block = -1;
        private bool _seenLayer, _inCp, _cpHasTc, _inBrim, _inEmpty;
        private Sub _sub = Sub.None;
        private int? _current, _firstTool, _lastT;
        private int _layer;
        private bool _absoluteE, _relativeXy, _inTower, _preToolExtrusion;
        private Int128 _eCoord;
        private Int128? _lastX, _lastY;
        private readonly List<(UsageRole Role, bool InTower, Int128 Nano)> _preTool = [];
        private readonly HashSet<int> _towerLayers = [];   // 含塔段的层（estimate.json wipe_tower.layers）

        public Incremental(LedgerInputs inputs)
        {
            ArgumentNullException.ThrowIfNull(inputs);
            _inputs = inputs;
            _headOf = HeadsOf(inputs);
            _ledger = new FilamentLedger(inputs.FilamentCount, inputs.HeadCount, _headOf);
        }

        public void Push(byte[] raw)
        {
            ArgumentNullException.ThrowIfNull(raw);
            Push(Encoding.UTF8.GetString(raw));
        }

        /// <summary>推入一行已解码的文本（UTF-8 解码同 <see cref="Push(byte[])"/>：首字节为 <c>;</c> 即首字符为 <c>;</c>）。</summary>
        public void Push(string line)
        {
            ArgumentNullException.ThrowIfNull(line);
            if (line.Length > 0 && line[0] == ';')
            {
                if (line == CpStart)
                {
                    _finalBlocks = _blocks.Count;   // 新块开始：此前各块的标志已定
                    _blocks.Add(false);
                    _open = true;
                }
                else if (line == CpEnd)
                {
                    _open = false;
                    _finalBlocks = _blocks.Count;
                }
                else if (_open && line.StartsWith(ToolchangeTag, StringComparison.Ordinal))
                {
                    _blocks[^1] = true;
                }
            }

            _pending.Enqueue(line);
            Drain(endOfFile: false);
        }

        public LedgerScan Finish()
        {
            _finalBlocks = _blocks.Count;
            Drain(endOfFile: true);
            if (_firstTool is null)
            {
                int owner = _inputs.PreToolFilament ?? 0;
                foreach ((UsageRole role, bool tower, Int128 nano) in _preTool)
                {
                    Book(_ledger, owner, role, tower, nano);
                }
            }

            return new LedgerScan(_ledger, _firstTool, _preToolExtrusion, _towerLayers.Count);
        }

        private void Drain(bool endOfFile)
        {
            while (_pending.Count > 0)
            {
                if (!endOfFile && _block + 1 >= _finalBlocks && _pending.Peek() == CpStart)
                {
                    return; // 该块标志未定
                }

                Process(_pending.Dequeue());
            }
        }

        private void Process(string line)
        {
            switch (line)
            {
                case TowerStart:
                    _inTower = true;
                    _towerLayers.Add(_layer);
                    return;
                case TowerEnd:
                    _inTower = false;
                    return;
                case LayerChange:
                    _layer++;
                    _seenLayer = true;
                    return;
                case CpStart:
                    _inCp = true;
                    _cpHasTc = _blocks[++_block];
                    _sub = Sub.None;
                    return;
                case CpEnd:
                    _inCp = false;
                    _sub = Sub.None;
                    return;
                case CpUnload:
                    _sub = Sub.Unload;
                    return;
                case CpWipe:
                    _sub = Sub.Wipe;
                    return;
                case CpWall:
                    _sub = Sub.Wall;
                    return;
                case BrimStart:
                    _inBrim = true;
                    return;
                case BrimEnd:
                    _inBrim = false;
                    return;
                case EmptyStart:
                    _inEmpty = true;
                    return;
                case EmptyEnd:
                    _inEmpty = false;
                    return;
            }

            int semi = line.IndexOf(';', StringComparison.Ordinal);
            if (semi >= 0)
            {
                line = line[..semi];
            }

            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length == 0)
            {
                return;
            }

            string cmd = parts[0].ToUpperInvariant();
            if (cmd.Length >= 2 && cmd[0] == 'T' && int.TryParse(cmd.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out int t))
            {
                if (_lastT is int prev && t != prev)
                {
                    _ledger.AddToolchange(new LedgerToolchange(_ledger.ToolchangeCount + 1, _layer, prev, t, Head(_headOf, prev), Head(_headOf, t)));
                }

                if (_firstTool is null)
                {
                    _firstTool = t;
                    int owner = _inputs.PreToolFilament ?? t;
                    foreach ((UsageRole role, bool tower, Int128 nano) in _preTool)
                    {
                        Book(_ledger, owner, role, tower, nano);
                    }

                    _preTool.Clear();
                }

                _lastT = t;
                _current = t;
                return;
            }

            switch (cmd)
            {
                case "M82":
                    _absoluteE = true;
                    return;
                case "M83":
                    _absoluteE = false;
                    return;
                case "G90":
                    if (_relativeXy)
                    {
                        _lastX = _lastY = null;
                    }

                    _relativeXy = false;
                    return;
                case "G91":
                    _relativeXy = true;
                    return;
                case "G92":
                    if (Word(parts, 'E') is Int128 reset)
                    {
                        _eCoord = reset;
                    }

                    return;
            }

            if (!IsMove(cmd))
            {
                return;
            }

            Int128? x = Word(parts, 'X'), y = Word(parts, 'Y'), e = Word(parts, 'E');
            bool xyChanged;
            if (_relativeXy)
            {
                xyChanged = (x is Int128 dx && dx != 0) || (y is Int128 dy && dy != 0);
            }
            else
            {
                xyChanged = (x is Int128 ax && ax != _lastX) || (y is Int128 ay && ay != _lastY);
                _lastX = x ?? _lastX;
                _lastY = y ?? _lastY;
            }

            if (e is not Int128 ev)
            {
                return;
            }

            Int128 delta = _absoluteE ? ev - _eCoord : ev;
            _eCoord = _absoluteE ? ev : _eCoord + ev;
            if (delta <= 0 || !xyChanged)
            {
                return;
            }

            UsageRole r = Classify(_seenLayer, _inTower, _inCp, _inBrim || _inEmpty, _cpHasTc, _sub);
            if (_current is int c)
            {
                Book(_ledger, c, r, _inTower, delta);
            }
            else
            {
                _preToolExtrusion = true;
                _preTool.Add((r, _inTower, delta));
            }
        }
    }

    /// <summary>逻辑耗材 → 物理头（从 0 起；逐个判定）：映射有键但不可解析 → 全部未知；缺键而只有 1 种耗材 → 恒等；缺键且 ≥ 2 种耗材 → 全部未知；有映射时第 i 个元素在 1…头数之内即该耗材的头，否则未知。</summary>
    internal static int?[] HeadsOf(LedgerInputs inputs)
    {
        var heads = new int?[inputs.FilamentCount];
        IReadOnlyList<int>? map = inputs.FilamentMap;
        if (inputs.MapUnparsable)
        {
            return map is null ? heads : throw new ArgumentException("an unparsable map carries no elements", nameof(inputs));
        }

        if (map is null)
        {
            if (inputs.FilamentCount == 1)
            {
                heads[0] = 0;
            }

            return heads;
        }

        for (int i = 0; i < heads.Length && i < map.Count; i++)
        {
            if (map[i] >= 1 && map[i] <= inputs.HeadCount)
            {
                heads[i] = map[i] - 1;
            }
        }

        return heads;
    }

    /// <summary>用量角色，自上而下第一条成立：第一个 <c>;LAYER_CHANGE</c> 之前 → start；塔段与换刀块之外 → model；塔 Brim 或空层块内 → tower_other；有换刀的换刀块内最近子标记为 UNLOAD /
    /// WIPE → tower_unload / tower_flush；其余 → tower_other。</summary>
    private static UsageRole Classify(bool seenLayer, bool inTower, bool inCp, bool inBrimOrEmpty, bool cpHasToolchange, Sub sub)
    {
        if (!seenLayer)
        {
            return UsageRole.Start;
        }

        if (!inTower && !inCp)
        {
            return UsageRole.Model;
        }

        if (inBrimOrEmpty)
        {
            return UsageRole.TowerOther;
        }

        if (inCp && cpHasToolchange && sub == Sub.Unload)
        {
            return UsageRole.TowerUnload;
        }

        return inCp && cpHasToolchange && sub == Sub.Wipe ? UsageRole.TowerFlush : UsageRole.TowerOther;
    }

    private static int? Head(int?[] headOf, int filament) =>
        filament >= 0 && filament < headOf.Length ? headOf[filament] : null;

    private static void Book(FilamentLedger ledger, int filament, UsageRole role, bool inTower, Int128 nano)
    {
        if (filament < 0 || filament >= ledger.FilamentCount)
        {
            return; // 与过渡实现相同：当前耗材不在配置耗材范围内不计
        }

        ledger.Add(filament, role, inTower, nano);
    }

    private enum Sub : byte
    {
        None,
        Unload,
        Wipe,
        Wall,
    }

    private static bool IsMove(string cmd) =>
        cmd is "G0" or "G1" or "G2" or "G3" or "G00" or "G01" or "G02" or "G03";

    private static Int128? Word(string[] parts, char letter)
    {
        for (int i = 1; i < parts.Length; i++)
        {
            string p = parts[i];
            if (p.Length >= 2 && char.ToUpperInvariant(p[0]) == letter && EstimateFormat.TryParseNano(p.AsSpan(1), out Int128 v))
            {
                return v;
            }
        }

        return null;
    }
}
