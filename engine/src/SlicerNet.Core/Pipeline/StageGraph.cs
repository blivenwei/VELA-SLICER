using System;
using System.Collections.Generic;
using SlicerNet.Core.Collections;

namespace SlicerNet.Core.Pipeline;

public enum EdgeKind : byte
{
    /// <summary>读取上游输出；上游输出指纹进入本阶段输入指纹；传播失效。</summary>
    Data = 0,

    /// <summary>只要求上游成功完成，不读取其输出，不进入指纹，不传播失效。</summary>
    Gate = 1,
}

public enum Granularity : byte
{
    PerPart = 0,
    Global = 1,
    PerUnit = 2,
    PerOutputLayer = 3,
    Sequential = 4,
}

public enum KeyReadScope : byte
{
    /// <summary>只读取声明的键。</summary>
    Declared = 0,

    /// <summary>P2：读取全部键用于判定与校验；不计为声明。</summary>
    AllKeys = 1,

    /// <summary>P8 配置块：以文本读取全部键；不计为声明，但使 P8 起失效。</summary>
    AllKeysAsText = 2,
}

/// <summary>一条上游边。</summary>
public readonly record struct StageEdge(int StageId, EdgeKind Kind);

/// <summary>阶段描述。阶段体不在此处，由执行器按阶段 ID 绑定，使注册表本身是可导出、可核对的纯数据。</summary>
public sealed class StageDescriptor
{
    private readonly StageEdge[] _upstream;
    private readonly string[] _keys;

    public StageDescriptor(
        int id,
        string name,
        IReadOnlyList<StageEdge> upstream,
        Granularity granularity,
        KeyReadScope scope,
        IReadOnlyList<string> declaredKeys)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(upstream);
        ArgumentNullException.ThrowIfNull(declaredKeys);
        ArgumentOutOfRangeException.ThrowIfNegative(id);
        Id = id;
        Name = name;
        Granularity = granularity;
        Scope = scope;
        _upstream = new StageEdge[upstream.Count];
        for (int i = 0; i < _upstream.Length; i++)
        {
            _upstream[i] = upstream[i];
        }

        _keys = new string[declaredKeys.Count];
        for (int i = 0; i < _keys.Length; i++)
        {
            _keys[i] = declaredKeys[i];
        }

        StableSort.Sort(_keys, StringComparer.Ordinal);
    }

    public int Id { get; }

    public string Name { get; }

    public ReadOnlySpan<StageEdge> Upstream => _upstream;

    public Granularity Granularity { get; }

    public KeyReadScope Scope { get; }

    /// <summary>可提前起跑：前一阶段开跑时，若本阶段的全部上游都已完成，本阶段在后台与之并发，到原位按串行顺序提交。只是调度；阶段体只能用 <see cref="PipelineRun"/> 的只读接口，用到别的副作用接口时在原位串行重跑。</summary>
    public bool MayStartEarly { get; init; }

    /// <summary>声明读取的配置键，按序数排序。</summary>
    public ReadOnlySpan<string> DeclaredKeys => _keys;

    /// <summary>是否有到 <paramref name="stageId"/> 的数据边。</summary>
    public bool HasDataEdgeTo(int stageId)
    {
        foreach (StageEdge e in _upstream)
        {
            if (e.StageId == stageId && e.Kind == EdgeKind.Data)
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>
/// 阶段图：构造时检查 ID 唯一递增、边指向已登记阶段且 ID 更小、无自环、
/// <see cref="KeyReadScope.AllKeys"/> 与 <see cref="KeyReadScope.AllKeysAsText"/> 各至多一个（所有构建生效）。
/// </summary>
public sealed class StageGraph
{
    private readonly StageDescriptor[] _stages;

    public StageGraph(IReadOnlyList<StageDescriptor> stages)
    {
        ArgumentNullException.ThrowIfNull(stages);
        _stages = new StageDescriptor[stages.Count];
        int allKeys = 0;
        int allText = 0;
        for (int i = 0; i < _stages.Length; i++)
        {
            StageDescriptor s = stages[i] ?? throw new InvalidOperationException("null stage descriptor");
            if (i > 0 && _stages[i - 1].Id >= s.Id)
            {
                throw new InvalidOperationException("stage ids must be unique and strictly increasing: " + s.Name);
            }

            foreach (StageEdge e in s.Upstream)
            {
                if (e.StageId >= s.Id)
                {
                    throw new InvalidOperationException("upstream edge must point to a smaller stage id: " + s.Name);
                }

                if (Find(_stages.AsSpan(0, i), e.StageId) is null)
                {
                    throw new InvalidOperationException("upstream edge points to an unregistered stage: " + s.Name);
                }
            }

            allKeys += s.Scope == KeyReadScope.AllKeys ? 1 : 0;
            allText += s.Scope == KeyReadScope.AllKeysAsText ? 1 : 0;
            _stages[i] = s;
        }

        if (allKeys > 1 || allText > 1)
        {
            throw new InvalidOperationException("AllKeys and AllKeysAsText may each appear at most once");
        }
    }

    public ReadOnlySpan<StageDescriptor> Stages => _stages;

    public IReadOnlyList<(int Reader, int Producer)> NonReadingEdges { get; init; } = [];

    /// <summary>各输出的最后读者：对它有数据边、且不在 <paramref name="nonReading"/> 中的最大号阶段；没有时为产出阶段自己。运行在它走过之后释放该输出。</summary>
    internal Dictionary<int, int> LastReaders(IReadOnlyList<(int Reader, int Producer)> nonReading)
    {
        ArgumentNullException.ThrowIfNull(nonReading);
        var last = new Dictionary<int, int>();
        foreach (StageDescriptor s in _stages)
        {
            last[s.Id] = s.Id;
        }

        foreach (StageDescriptor s in _stages)
        {
            foreach (StageEdge e in s.Upstream)
            {
                if (e.Kind == EdgeKind.Data && !Contains(nonReading, s.Id, e.StageId) && s.Id > last[e.StageId])
                {
                    last[e.StageId] = s.Id;
                }
            }
        }

        return last;

        static bool Contains(IReadOnlyList<(int Reader, int Producer)> list, int reader, int producer)
        {
            foreach ((int r, int p) in list)
            {
                if (r == reader && p == producer)
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary><see cref="NonReadingEdges"/> 的每一条都是图中存在的数据边。</summary>
    internal bool NonReadingEdgesValid()
    {
        foreach ((int reader, int producer) in NonReadingEdges)
        {
            if (!Contains(reader) || !this[reader].HasDataEdgeTo(producer))
            {
                return false;
            }
        }

        return true;
    }

    public StageDescriptor this[int stageId] =>
        Find(_stages, stageId) ?? throw new KeyNotFoundException("unknown stage id");

    public bool Contains(int stageId) => Find(_stages, stageId) is not null;

    public int[] Invalidated(string key, int configStageId)
    {
        ArgumentNullException.ThrowIfNull(key);
        int first = -1;
        foreach (StageDescriptor s in _stages)
        {
            if (s.Scope == KeyReadScope.Declared && s.DeclaredKeys.BinarySearch(key, StringComparer.Ordinal) >= 0)
            {
                first = s.Id;
                break;
            }
        }

        if (first < 0)
        {
            first = configStageId;
        }

        var hit = new bool[_stages.Length];
        MarkWithDownstream(first, hit);
        for (int i = 0; i < _stages.Length; i++)
        {
            if (_stages[i].Scope == KeyReadScope.AllKeys)
            {
                hit[i] = true;
            }
            else if (_stages[i].Scope == KeyReadScope.AllKeysAsText)
            {
                MarkWithDownstream(_stages[i].Id, hit);
            }
        }

        var result = new List<int>();
        for (int i = 0; i < _stages.Length; i++)
        {
            if (hit[i])
            {
                result.Add(_stages[i].Id);
            }
        }

        return [.. result];
    }

    private void MarkWithDownstream(int stageId, bool[] hit)
    {
        // 阶段按 ID 升序，数据边只指向更小 ID：一次正向扫描即可求出传递闭包。
        for (int i = 0; i < _stages.Length; i++)
        {
            StageDescriptor s = _stages[i];
            if (s.Id == stageId)
            {
                hit[i] = true;
                continue;
            }

            foreach (StageEdge e in s.Upstream)
            {
                if (e.Kind == EdgeKind.Data && hit[IndexOf(e.StageId)])
                {
                    hit[i] = true;
                    break;
                }
            }
        }
    }

    private int IndexOf(int stageId)
    {
        for (int i = 0; i < _stages.Length; i++)
        {
            if (_stages[i].Id == stageId)
            {
                return i;
            }
        }

        throw new KeyNotFoundException("unknown stage id");
    }

    private static StageDescriptor? Find(ReadOnlySpan<StageDescriptor> stages, int id)
    {
        foreach (StageDescriptor s in stages)
        {
            if (s.Id == id)
            {
                return s;
            }
        }

        return null;
    }
}
