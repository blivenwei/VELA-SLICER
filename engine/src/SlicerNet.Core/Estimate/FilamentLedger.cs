using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Estimate;

/// <summary>用量角色。名称是对外接口的固定字面量（<see cref="FilamentLedger.RoleName"/>），本表之外不得新增。</summary>
internal enum UsageRole : byte
{
    Start,
    Model,
    TowerUnload,
    TowerFlush,
    TowerOther,
}

/// <summary>账本键：账本按 (逻辑耗材, 用量角色) 存放，物理头是耗材的属性。</summary>
internal readonly record struct LedgerKey(int Filament, UsageRole Role);

/// <summary>一次换刀（与前一个 <c>T</c> 号不同的 <c>T</c>；第一个 <c>T</c> 不计）。物理头未知时为 null。</summary>
internal readonly record struct LedgerToolchange(int Index, int Layer, int From, int To, int? FromHead, int? ToHead);

/// <summary>耗材账本：每条计入的挤出移动只累加一次，记入 (逻辑耗材, 用量角色) 一格（10⁻⁹ mm 精确整数）。L_i、塔用量、每头、<c>usage</c> 与尾部统计段都由这张表求和得到；派生按键排序后求和，与字典遍历顺序无关。</summary>
internal sealed class FilamentLedger
{
    private readonly Dictionary<LedgerKey, Int128> _entries = [];
    private readonly List<LedgerToolchange> _toolchanges = [];
    private readonly int?[] _headOf;
    private readonly Int128[] _towerSection;

    public FilamentLedger(int filamentCount, int headCount, IReadOnlyList<int?> headOfFilament)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(filamentCount, 1);
        ArgumentOutOfRangeException.ThrowIfLessThan(headCount, 1);
        ArgumentNullException.ThrowIfNull(headOfFilament);
        if (headOfFilament.Count != filamentCount)
        {
            throw new ArgumentException("one head entry per filament", nameof(headOfFilament));
        }

        FilamentCount = filamentCount;
        HeadCount = headCount;
        _headOf = new int?[filamentCount];
        for (int i = 0; i < filamentCount; i++)
        {
            int? h = headOfFilament[i];
            _headOf[i] = h is int v && (v < 0 || v >= headCount) ? throw new ArgumentOutOfRangeException(nameof(headOfFilament)) : h;
        }

        _towerSection = new Int128[filamentCount];
    }

    public int FilamentCount { get; }

    public int HeadCount { get; }

    public IReadOnlyList<LedgerToolchange> Toolchanges => _toolchanges;

    public int ToolchangeCount => _toolchanges.Count;

    /// <summary>耗材 i 的物理头；未知为 null。</summary>
    public int? HeadOf(int filament) => _headOf[filament];

    /// <summary>每个实际使用的耗材的物理头都已知（否则省略整个 <c>heads</c>，发 W-EST-001）。</summary>
    public bool HeadsKnown
    {
        get
        {
            Int128[] f = FilamentNano();
            for (int i = 0; i < f.Length; i++)
            {
                if (f[i] > 0 && _headOf[i] is null)
                {
                    return false;
                }
            }

            return true;
        }
    }

    /// <summary>用量角色的对外字面量。</summary>
    public static string RoleName(UsageRole role) => role switch
    {
        UsageRole.Start => "start",
        UsageRole.Model => "model",
        UsageRole.TowerUnload => "tower_unload",
        UsageRole.TowerFlush => "tower_flush",
        UsageRole.TowerOther => "tower_other",
        _ => throw new ArgumentOutOfRangeException(nameof(role)),
    };

    public static bool IsTower(UsageRole role) => role is UsageRole.TowerUnload or UsageRole.TowerFlush or UsageRole.TowerOther;

    /// <param name="filament">逻辑耗材。</param>
    /// <param name="role">用量角色。</param>
    /// <param name="inTowerSection">该挤出是否位于塔段标记之内（只用于核对）。</param>
    /// <param name="nano">E 增量（10⁻⁹ mm，&gt; 0）。</param>
    internal void Add(int filament, UsageRole role, bool inTowerSection, Int128 nano)
    {
        if (nano <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(nano), "only positive extrusion is booked");
        }

        if (filament < 0 || filament >= FilamentCount)
        {
            throw new ArgumentOutOfRangeException(nameof(filament), "filament outside the configured filaments");
        }

        var key = new LedgerKey(filament, role);
        _entries[key] = _entries.TryGetValue(key, out Int128 v) ? v + nano : nano;
        if (inTowerSection)
        {
            _towerSection[filament] += nano;
        }
    }

    internal void AddToolchange(LedgerToolchange change) => _toolchanges.Add(change);

    /// <summary>全部非零格（<c>usage</c> 的行），按 (耗材, 角色) 排序。</summary>
    public IReadOnlyList<KeyValuePair<LedgerKey, Int128>> Entries()
    {
        var list = new KeyValuePair<LedgerKey, Int128>[_entries.Count];
        int i = 0;
        foreach (KeyValuePair<LedgerKey, Int128> e in _entries)
        {
            list[i++] = e;
        }

        StableSort.Sort<KeyValuePair<LedgerKey, Int128>>(list, Comparer<KeyValuePair<LedgerKey, Int128>>.Create(
            static (a, b) => a.Key.Filament != b.Key.Filament ? a.Key.Filament.CompareTo(b.Key.Filament) : ((byte)a.Key.Role).CompareTo((byte)b.Key.Role)));
        return list;
    }

    /// <summary>L_i。</summary>
    public Int128[] FilamentNano() => Sum(static k => true);

    /// <summary>L_i^tower = 三个 <c>tower_*</c> 角色之和。</summary>
    public Int128[] TowerNano() => Sum(static k => IsTower(k.Role));

    /// <summary>按塔段标记求得的塔用量，核对它与 <see cref="TowerNano"/> 相等。</summary>
    public Int128[] TowerSectionNano() => (Int128[])_towerSection.Clone();

    /// <summary>每耗材某一角色的长度。</summary>
    public Int128[] RoleNano(UsageRole role) => Sum(k => k.Role == role);

    /// <summary>头 h 的长度 L_h = Σ_{i: h(i) = h} L_i；<see cref="HeadsKnown"/> 为假时为 null。</summary>
    public Int128[]? HeadNano()
    {
        if (!HeadsKnown)
        {
            return null;
        }

        Int128[] f = FilamentNano();
        var heads = new Int128[HeadCount];
        for (int i = 0; i < f.Length; i++)
        {
            if (_headOf[i] is int h)
            {
                heads[h] += f[i];
            }
        }

        return heads;
    }

    public Int128 TotalNano()
    {
        Int128 t = 0;
        foreach (KeyValuePair<LedgerKey, Int128> e in Entries())
        {
            t += e.Value;
        }

        return t;
    }

    /// <summary>实际使用的耗材（L_i &gt; 0），升序。</summary>
    public IReadOnlyList<int> UsedFilaments()
    {
        Int128[] f = FilamentNano();
        var used = new List<int>();
        for (int i = 0; i < f.Length; i++)
        {
            if (f[i] > 0)
            {
                used.Add(i);
            }
        }

        return used;
    }

    private Int128[] Sum(Func<LedgerKey, bool> include)
    {
        var r = new Int128[FilamentCount];
        foreach (KeyValuePair<LedgerKey, Int128> e in Entries())
        {
            if (include(e.Key))
            {
                r[e.Key.Filament] += e.Value;
            }
        }

        return r;
    }
}
