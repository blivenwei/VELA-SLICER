using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Core.Geo;
using SlicerNet.Core.Model;
using SlicerNet.Core.Paths;
using SlicerNet.Core.Slicing;
using SlicerNet.Core.ToolChange;

namespace SlicerNet.Core.GCode;

/// <summary>悬垂分段先行计算：写出开始时，后台按层预先算出 <see cref="ComputeOverhangPieces"/>。写出线程只在斜坡为 null、写出设置与耗材是同一引用、该层已算完时采用，否则当场计算；同一纯函数在同一输入上的结果，产物不变。</summary>
internal sealed partial class GcodeWriter
{
    private static long s_prefetchTaken;
    private static long s_prefetchInline;

    private OverhangPrefetch? _prefetch;

    /// <summary>先行计算可用的并行度（写出阶段按运行选项给出）；小于 2 时不先行，与现行完全相同。</summary>
    internal int OverhangPrefetchParallelism { get; init; }

    /// <summary>诊断：采用先行结果的次数与先行存在而当场计算的次数（不进任何产物）。</summary>
    internal static (long Taken, long Inline) OverhangPrefetchCounts => (Interlocked.Read(ref s_prefetchTaken), Interlocked.Read(ref s_prefetchInline));

    private void StartOverhangPrefetch(IReadOnlyList<OutputLayer> layers, IReadOnlyList<LayerToolpaths> paths, ToolchangePlan? plan)
    {
        bool overhangs = _s.OverhangSpeeds is not null;
        bool lift = AutoLiftPossible;
        if (OverhangPrefetchParallelism < 2 || !(overhangs || lift) || CalibChangesPathSettings)
        {
            return;
        }

        _prefetch = new OverhangPrefetch(layers, i => plan is null ? paths[i] : plan.Layers[i].Layer, _job.Settings, _job.ObjectSettings, OverhangPrefetchParallelism - 1, overhangs, lift);
    }

    /// <summary>有耗材的抬升类型为自动（<see cref="ZHopType.Auto"/>）：空驶要查本层自动抬升悬垂区（<see cref="TravelPlanner.AutoLift"/>），先行线程顺带把它求出。</summary>
    private bool AutoLiftPossible
    {
        get
        {
            static bool Auto(WriterSettings w)
            {
                foreach (FilamentSettings f in w.Filaments)
                {
                    if (f.ZHopType == ZHopType.Auto)
                    {
                        return true;
                    }
                }

                return false;
            }

            return Auto(_job.Settings) || (_job.ObjectSettings is { } os && os.Any(Auto));
        }
    }

    /// <summary>停止先行并等后台结束（写出成功、失败、取消一律在 <see cref="Write"/> 返回前调用），不留后台线程。</summary>
    private void StopOverhangPrefetch()
    {
        if (_prefetch is { } pf)
        {
            _prefetch = null;
            pf.Stop();
        }
    }

    private sealed class OverhangPrefetch
    {
        private readonly IReadOnlyList<OutputLayer> _layers;
        private readonly Func<int, LayerToolpaths> _paths;
        private readonly WriterSettings _global;
        private readonly ObjectWriterSettings? _objects;
        private readonly Dictionary<ExtrusionPath, Entry>?[] _tables;
        private readonly Task[] _workers;
        private readonly object _gate = new();
        private readonly bool _overhangs;
        private readonly bool _lift;
        private int _next = -1;
        private int _writerLayer;
        private int _retired;
        private volatile bool _stopped;

        /// <summary>先行最多领先写出线程的层数：结果只留在这一窗口内，写过的层即释放。</summary>
        private const int Lookahead = 64;

        internal OverhangPrefetch(IReadOnlyList<OutputLayer> layers, Func<int, LayerToolpaths> paths, WriterSettings global, ObjectWriterSettings? objects, int workers, bool overhangs, bool lift)
        {
            _overhangs = overhangs;
            _lift = lift;
            _layers = layers;
            _paths = paths;
            _global = global;
            _objects = objects;
            _tables = new Dictionary<ExtrusionPath, Entry>?[layers.Count];
            _workers = new Task[workers];
            for (int w = 0; w < workers; w++)
            {
                _workers[w] = Task.Run(Work);
            }
        }

        /// <summary>三项条件：斜坡为 null、该层已算完且表中有该路径、写出设置与耗材是先行所用的同一引用。</summary>
        internal bool TryTake(ExtrusionPath p, int layer, WriterSettings s, FilamentSettings fil, ScarfSlope? slope, out List<OverhangPiece>? pieces)
        {
            pieces = null;
            if (slope is null && layer >= 0 && layer < _tables.Length && Volatile.Read(ref _tables[layer]) is { } table
                && table.TryGetValue(p, out Entry? e) && ReferenceEquals(e.Settings, s) && ReferenceEquals(e.Filament, fil))
            {
                pieces = e.Pieces;
                Interlocked.Increment(ref s_prefetchTaken);
                return true;
            }

            Interlocked.Increment(ref s_prefetchInline);
            return false;
        }

        /// <summary>写出线程开始写第 <paramref name="layer"/> 层：释放此前各层的结果，放行窗口内的先行。</summary>
        internal void Advance(int layer)
        {
            lock (_gate)
            {
                _writerLayer = layer;
                for (; _retired < layer && _retired < _tables.Length; _retired++)
                {
                    Volatile.Write(ref _tables[_retired], null);
                }

                Monitor.PulseAll(_gate);
            }
        }

        internal void Stop()
        {
            lock (_gate)
            {
                _stopped = true;
                Monitor.PulseAll(_gate);
            }

            try
            {
                Task.WaitAll(_workers);
            }
            catch (AggregateException)
            {
                // 后台任务自身不抛出（逐层捕获）；万一抛出也只是没有先行结果。
            }
        }

        private void Work()
        {
            var grids = new Dictionary<PolygonSet, Walls.EdgeTree>(ReferenceEqualityComparer.Instance);
            int i;
            while (!_stopped && (i = Interlocked.Increment(ref _next)) < _tables.Length)
            {
                lock (_gate)
                {
                    while (!_stopped && i > _writerLayer + Lookahead)
                    {
                        Monitor.Wait(_gate);
                    }
                }

                try
                {
                    // 写出线程已走过的层不再发布（它已当场计算，结果也不会再用）；停止时不发布不完整的表。
                    if (i >= Volatile.Read(ref _writerLayer) && Layer(i, grids) is { } table)
                    {
                        lock (_gate)
                        {
                            // 与 Advance 的释放同一把锁：写出线程已走过的层不再发布（不会留下过期结果）。
                            if (!_stopped && i >= _writerLayer)
                            {
                                Volatile.Write(ref _tables[i], table);
                            }
                        }
                    }
                }
#pragma warning disable CA1031 // 先行只是调度：该层没有先行结果，写出线程当场计算，异常照原样在原处抛出（D-P8O-001 2.4）。
                catch (Exception)
#pragma warning restore CA1031
                {
                }
            }
        }

        private Dictionary<ExtrusionPath, Entry>? Layer(int i, Dictionary<PolygonSet, Walls.EdgeTree> grids)
        {
            if (_lift)
            {
                _paths(i).RetractZones.PrefetchLiftOverhangs();
            }

            if (!_overhangs)
            {
                return null;
            }

            OutputLayer layer = _layers[i];
            grids.Clear(); // 下层轮廓按层，缓存只在本层内复用
            var table = new Dictionary<ExtrusionPath, Entry>(ReferenceEqualityComparer.Instance);
            foreach (ToolBlock block in _paths(i).Blocks)
            {
                ObjectWriterSettings? objects = _objects?.ForFilament(block.Filament);
                foreach (PathSegment seg in block.Segments)
                {
                    // 写出设置与写出器相同：有逐物体设置时取该片段物体的（GcodeWriter.WriteBlock）；无主片段沿用前一份，不先行。
                    WriterSettings s;
                    if (objects is null)
                    {
                        s = _global;
                    }
                    else if (seg.Owner is ObjectRef owner)
                    {
                        s = objects.For(owner.ObjectIndex);
                    }
                    else
                    {
                        continue;
                    }

                    foreach (ExtrusionPath p in seg.Paths)
                    {
                        if (_stopped)
                        {
                            return null;
                        }

                        WriterSettings ps = objects is not null && seg.Owner is ObjectRef po ? objects.ForPath(po.ObjectIndex, p) : s;
                        if (ps.OverhangSpeeds is null)
                        {
                            continue;
                        }

                        FilamentSettings fil = ps.Filament(block.Filament);
                        if (p.Slope is null && !table.ContainsKey(p))
                        {
                            table[p] = new Entry(ps, fil, ComputeOverhangPieces(p, layer, fil, ps, null, grids));
                        }
                    }
                }
            }

            return table;
        }

        private sealed record Entry(WriterSettings Settings, FilamentSettings Filament, List<OverhangPiece>? Pieces);
    }
}
