using System;
using System.Collections.Generic;
using System.Threading;

namespace SlicerNet.Core.Session;

/// <summary>
/// 一个工程权威上涂色预览留下的结果：每一下按编号留住画完的状态，下一下从它接着画，提交时直接取用，不再搬整份涂色文件。
/// 只在权威的状态没被别的编辑换掉时有效（按引用比较）。
/// </summary>
internal sealed class ProjectPaintSteps
{
    /// <summary>最多留的步数，超出丢最早的。</summary>
    internal const int Limit = 64;

    private readonly Lock gate = new();
    private readonly List<(string Id, DocumentState State)> steps = [];
    private DocumentState? live;

    /// <summary>从 <paramref name="basis"/> 接着画的底稿：空串为 <paramref name="current"/> 本身（先前的步全部作废）；编号不认识或状态已被换掉时为 null。</summary>
    internal DocumentState? Basis(DocumentState current, string basis)
    {
        lock (gate)
        {
            if (basis.Length > 0)
            {
                return Find(current, basis);
            }

            steps.Clear();
            live = current;
            return current;
        }
    }

    internal void Keep(DocumentState current, string id, DocumentState state)
    {
        lock (gate)
        {
            if (!ReferenceEquals(live, current))
            {
                return;
            }

            steps.RemoveAll(s => s.Id == id);
            if (steps.Count == Limit)
            {
                steps.RemoveAt(0);
            }

            steps.Add((id, state));
        }
    }

    /// <summary>编号 <paramref name="id"/> 那一步作为 <paramref name="current"/> 的候选；不认识时为 null。</summary>
    internal DocumentState? Candidate(DocumentState current, string id)
    {
        lock (gate)
        {
            return Find(current, id) is { } step ? current with { Objects = step.Objects } : null;
        }
    }

    /// <summary>那一步已提交为 <paramref name="committed"/>：比它早的不再需要，其余的接着有效。</summary>
    internal void Committed(string id, DocumentState committed)
    {
        lock (gate)
        {
            steps.RemoveRange(0, Math.Max(0, steps.FindIndex(s => s.Id == id)));
            live = committed;
        }
    }

    private DocumentState? Find(DocumentState current, string id) =>
        ReferenceEquals(live, current) && steps.FindIndex(s => s.Id == id) is >= 0 and var at ? steps[at].State : null;
}
