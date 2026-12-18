using System;
using System.Collections.Generic;

namespace SlicerNet.Core.Session;

/// <summary>一个工程快照：保留的不可变 <see cref="DocumentState"/> 引用（不克隆）、捕获时的当前盘、源权威与其捕获时的修订号（原版 lease 存的是捕获时的 <c>Authority</c> 记录）。</summary>
public sealed class ProjectSnapshotLease
{
    internal ProjectSnapshotLease(Guid snapshotId, ProjectAuthority source, DocumentState state, ProjectFacts facts, ulong activePlate, long publishedSceneRevision,
        Guid captureRequestId, ulong charge)
    {
        SnapshotId = snapshotId;
        Source = source;
        State = state;
        Facts = facts;
        ActivePlate = activePlate;
        PublishedSceneRevision = publishedSceneRevision;
        CaptureRequestId = captureRequestId;
        Charge = charge;
    }

    public Guid SnapshotId { get; }

    /// <summary>源权威（关闭后仍被本快照钉住）。</summary>
    public ProjectAuthority Source { get; }

    public Guid AuthorityId => Source.Id;

    public ProjectIdentity Identity => Source.Identity;

    /// <summary>捕获时的状态（其修订号即 <c>capturedNativeRevision</c>）。</summary>
    public DocumentState State { get; }

    public ulong CapturedNativeRevision => State.Revision;

    /// <summary>
    /// 捕获时的工程事实（全局编辑层、文件配置、各盘组合等，与 <see cref="State"/> 同一次提交）：原版快照克隆整个 <c>ProjectState</c>（含 <c>global_overrides</c>、<c>global_config
    /// </c>、预设包），还原与候选随之带回。
    /// </summary>
    public ProjectFacts Facts { get; }

    /// <summary>捕获时的当前盘（<c>activePlateId</c>）。</summary>
    public ulong ActivePlate { get; }

    /// <summary>捕获时源权威的 <c>publishedSceneRevision</c>。</summary>
    public long PublishedSceneRevision { get; }

    public Guid CaptureRequestId { get; }

    internal ulong Charge { get; }
}

/// <summary>stage 请求的 8 个绑定字段（discard 按 record 相等核对）。</summary>
public sealed record ProjectStageBinding(Guid WorkerGeneration, Guid SessionId, Guid TargetAuthorityId, ulong ExpectedTargetNativeRevision,
    long ExpectedSceneRevision, Guid SnapshotAuthorityId, Guid SnapshotId, Guid CaptureRequestId);

/// <summary>工程快照登记：与权威登记表同一把锁，名额计数（登记项 + 被快照钉住的已关闭权威）因此一致。数与文字照原版。</summary>
public static partial class ProjectAuthorities
{
    public const int MaxSnapshotsPerOwner = 16;

    public const int MaxSnapshots = 64;

    /// <summary>一步撤销要的快照数（改动前、改动后各一）：本 owner 少于这个数时，计费超了单个或总上限也照拍（照 Bambu UndoRedo：超内存上限时至少留下当前与上一步）。</summary>
    public const int OneStepLeases = 2;

    public const int ReleasedWindow = 64;

    public const int MaxCandidatesPerSource = 16, MaxCandidates = 64;

    private const string Success = "Success";

    private static readonly SortedDictionary<Guid, ProjectSnapshotLease> Snapshots = [];
    private static readonly SortedDictionary<Guid, (Guid Session, Guid Authority, Guid Capture)> ReleasedSnapshots = [];
    private static readonly Queue<Guid> ReleasedSnapshotOrder = new();
    private static readonly SortedDictionary<Guid, (Guid AuthorityId, ProjectStageBinding Binding)> StagedCandidates = [];
    private static readonly SortedDictionary<Guid, ProjectStageBinding> ReleasedStages = [];
    private static readonly Queue<Guid> ReleasedStageOrder = new();
    private static ulong snapshotChargedBytes;
    private static ulong candidateChargedBytes;

    /// <summary>名额：登记项 + 快照引用、但已不在登记表中的权威（去重）。调用方持锁。</summary>
    private static int OwnedCountLocked()
    {
        var pinned = new HashSet<Guid>();
        foreach (ProjectSnapshotLease lease in Snapshots.Values)
        {
            if (!Registry.ContainsKey(lease.AuthorityId))
            {
                pinned.Add(lease.AuthorityId);
            }
        }

        return Registry.Count + pinned.Count;
    }

    private static bool HasLeaseLocked(Guid authorityId)
    {
        foreach (ProjectSnapshotLease lease in Snapshots.Values)
        {
            if (lease.AuthorityId == authorityId)
            {
                return true;
            }
        }

        return false;
    }

    private static int LeaseCountLocked(Guid authorityId)
    {
        int n = 0;
        foreach (ProjectSnapshotLease lease in Snapshots.Values)
        {
            n += lease.AuthorityId == authorityId ? 1 : 0;
        }

        return n;
    }

    /// <summary>原生 owner 销毁：退还候选计费。调用方持锁。</summary>
    private static void DetachLocked(ProjectAuthority authority)
    {
        candidateChargedBytes -= authority.CandidateCharge;
        authority.CandidateCharge = 0;
        ReleaseOwnedLocked(authority.Facts.OwnedRoot);
    }

    /// <summary>
    /// 自有副本目录没有登记的权威、也没有快照（含其源权威）再引用时删除（原版 <c>shared_ptr&lt;ProjectAssets&gt;</c> 最后一个持有者销毁时<c>~ProjectAssets</c> <c>remove_all(root)
    /// </c>；clone_project_state 的副本、快照与候选共用同一份）。调用方持锁。
    /// </summary>
    private static void ReleaseOwnedLocked(string? root)
    {
        if (root is null)
        {
            return;
        }

        foreach (ProjectAuthority a in Registry.Values)
        {
            if (a.Facts.OwnedRoot == root)
            {
                return;
            }
        }

        foreach (ProjectSnapshotLease lease in Snapshots.Values)
        {
            if (lease.Facts.OwnedRoot == root || lease.Source.Facts.OwnedRoot == root)
            {
                return;
            }
        }

        ProjectLoad.DeleteOwned(root);
    }

    private static void ReleaseAllOwnedOnExit(object? sender, EventArgs e)
    {
        lock (Gate)
        {
            var roots = new SortedSet<string>(StringComparer.Ordinal);
            foreach (ProjectAuthority a in Registry.Values)
            {
                if (a.Facts.OwnedRoot is { } r)
                {
                    roots.Add(r);
                }
            }

            foreach (ProjectSnapshotLease lease in Snapshots.Values)
            {
                foreach (string? r in (string?[])[lease.Facts.OwnedRoot, lease.Source.Facts.OwnedRoot])
                {
                    if (r is not null)
                    {
                        roots.Add(r);
                    }
                }
            }

            foreach (string r in roots)
            {
                ProjectLoad.DeleteOwned(r);
            }
        }
    }

    private static void ForgetCandidateStageLocked(ProjectAuthority authority)
    {
        Guid requestId = authority.Identity.RequestId;
        if (!StagedCandidates.TryGetValue(requestId, out (Guid AuthorityId, ProjectStageBinding Binding) staged) || staged.AuthorityId != authority.Id)
        {
            return;
        }

        StagedCandidates.Remove(requestId);
        while (ReleasedStageOrder.Count >= ReleasedWindow)
        {
            ReleasedStages.Remove(ReleasedStageOrder.Dequeue());
        }

        ReleasedStages.Add(requestId, staged.Binding);
        ReleasedStageOrder.Enqueue(requestId);
    }

    /// <summary>capture 受理前（载荷与代次之后）：绑定 → 捕获请求 ID 未用过 → 计数。不合格时返回 false。</summary>
    public static bool CapturePrecheck(Guid sessionId, Guid authorityId, ulong expectedNativeRevision, long expectedSceneRevision, Guid requestId,
        out ProjectAuthority? owner, out string code, out string? message)
    {
        lock (Gate)
        {
            if (!Registry.TryGetValue(authorityId, out owner) || owner.Identity.SessionId != sessionId || owner.NativeRevision != expectedNativeRevision
                || owner.PublishedSceneRevision != expectedSceneRevision)
            {
                owner = null;
                return Fail("InvalidArgument", "Snapshot capture authority/revision binding is stale.", out code, out message);
            }

            foreach (ProjectSnapshotLease lease in Snapshots.Values)
            {
                if (lease.CaptureRequestId == requestId)
                {
                    return Fail("InvalidArgument", "Capture request identity has already been issued in the bounded registry window.", out code, out message);
                }
            }

            foreach ((Guid _, Guid _, Guid capture) in ReleasedSnapshots.Values)
            {
                if (capture == requestId)
                {
                    return Fail("InvalidArgument", "Capture request identity has already been issued in the bounded registry window.", out code, out message);
                }
            }

            if (Snapshots.Count >= MaxSnapshots || LeaseCountLocked(authorityId) >= MaxSnapshotsPerOwner)
            {
                return Fail("Unsupported", "Snapshot registry is full.", out code, out message);
            }

            code = Success;
            message = null;
            return true;
        }
    }

    /// <summary>capture 受理后、发布前：读当前盘、核对修订号、算计费；返回待登记的快照（新 SnapshotId），不合格时返回 null。</summary>
    public static ProjectSnapshotLease? PrepareSnapshot(ProjectAuthority owner, ulong expectedNativeRevision, Guid requestId, out string code, out string? message)
    {
        ArgumentNullException.ThrowIfNull(owner);
        DocumentState state;
        ProjectFacts facts;
        ulong active;
        long published;
        lock (Gate)
        {
            state = owner.Session.Current;
            facts = owner.Facts;
            active = owner.ActivePlate;
            published = owner.PublishedSceneRevision;
        }

        if (state.Revision != expectedNativeRevision)
        {
            Fail("InvalidArgument", "Snapshot capture requires an opened project and current revision", out code, out message);
            return null;
        }

        // 撤销一步总能拍（照 Bambu UndoRedo：take_snapshot 不拒绝，超了内存上限只丢最旧的，且至少留两个快照）：单个快照计费越过 256 MiB 时，本 owner 不足两个快照就按上限计、照拍；已有两个以上则仍回
        // Unsupported，由软件先释放最旧的再重拍（与 RC2 的已知差异：RC2 一律拒绝）。
        if (ProjectSnapshotCharge.Compute(state, facts, out message) is not { } charge)
        {
            bool roomForOneStep;
            lock (Gate)
            {
                roomForOneStep = LeaseCountLocked(owner.Id) < OneStepLeases;
            }

            if (!roomForOneStep)
            {
                code = "Unsupported";
                return null;
            }

            charge = ProjectSnapshotCharge.ItemBudget;
            message = null;
        }

        code = Success;
        return new ProjectSnapshotLease(Guid.NewGuid(), owner, state, facts, active, published, requestId, charge);
    }

    /// <summary>登记 <see cref="PrepareSnapshot"/> 的结果：源状态未变、原生计数与总计费、Worker 计数。成功返回 true。</summary>
    public static bool TryRegisterSnapshot(ProjectSnapshotLease pending, out string code, out string? message)
    {
        ArgumentNullException.ThrowIfNull(pending);
        lock (Gate)
        {
            if (!ReferenceEquals(pending.Source.Session.Current, pending.State))
            {
                return Fail("InvalidArgument", "Snapshot capture requires an opened project and current revision", out code, out message);
            }

            int leases = LeaseCountLocked(pending.AuthorityId);
            bool overBudget = snapshotChargedBytes > ProjectSnapshotCharge.GlobalBudget || pending.Charge > ProjectSnapshotCharge.GlobalBudget - snapshotChargedBytes;
            if (leases >= MaxSnapshotsPerOwner || Snapshots.Count >= MaxSnapshots || (overBudget && leases >= OneStepLeases))
            {
                return Fail("Unsupported", "Snapshot count or aggregate charged-memory budget exceeded", out code, out message);
            }

            Snapshots.Add(pending.SnapshotId, pending);
            snapshotChargedBytes += pending.Charge;
            code = Success;
            message = null;
            return true;
        }
    }

    /// <summary>project-snapshot-release（载荷与代次之后）。</summary>
    public static (string Code, string? Message) ReleaseSnapshot(Guid sessionId, Guid authorityId, Guid snapshotId, Guid captureRequestId)
    {
        lock (Gate)
        {
            if (snapshotId == Guid.Empty)
            {
                foreach (ProjectSnapshotLease lease in Snapshots.Values)
                {
                    if (lease.CaptureRequestId == captureRequestId && lease.AuthorityId == authorityId && lease.Identity.SessionId == sessionId)
                    {
                        snapshotId = lease.SnapshotId;
                        break;
                    }
                }

                if (snapshotId == Guid.Empty)
                {
                    bool repeated = ReleasedSnapshots.ContainsValue((sessionId, authorityId, captureRequestId));
                    return (repeated ? Success : "InvalidArgument", null);
                }
            }

            if (Snapshots.TryGetValue(snapshotId, out ProjectSnapshotLease? found))
            {
                if (found.AuthorityId != authorityId || found.Identity.SessionId != sessionId
                    || (captureRequestId != Guid.Empty && captureRequestId != found.CaptureRequestId))
                {
                    return ("InvalidArgument", "Snapshot token does not belong to this authority/session.");
                }

                Snapshots.Remove(snapshotId);
                snapshotChargedBytes -= found.Charge;
                if (!Registry.ContainsKey(found.AuthorityId) && !HasLeaseLocked(found.AuthorityId))
                {
                    DetachLocked(found.Source);
                }

                while (ReleasedSnapshotOrder.Count >= ReleasedWindow)
                {
                    ReleasedSnapshots.Remove(ReleasedSnapshotOrder.Dequeue());
                }

                ReleasedSnapshots.Add(snapshotId, (sessionId, authorityId, found.CaptureRequestId));
                ReleasedSnapshotOrder.Enqueue(snapshotId);
                return (Success, null);
            }

            bool repeat = ReleasedSnapshots.TryGetValue(snapshotId, out (Guid Session, Guid Authority, Guid Capture) original) && original.Session == sessionId
                && original.Authority == authorityId && (captureRequestId == Guid.Empty || original.Capture == captureRequestId);
            return repeat ? (Success, null) : ("InvalidArgument", "Snapshot token is unknown or outside the bounded release replay window.");
        }
    }

    /// <summary>stage 受理前（载荷与代次之后）：请求 ID 未用过 → 目标绑定与快照来源 → 名额。</summary>
    public static bool StagePrecheck(Guid requestId, ProjectStageBinding b, out ProjectAuthority? target, out ProjectSnapshotLease? lease,
        out string code, out string? message)
    {
        ArgumentNullException.ThrowIfNull(b);
        target = null;
        lease = null;
        lock (Gate)
        {
            if (StagedCandidates.ContainsKey(requestId) || ReleasedStages.ContainsKey(requestId))
            {
                return Fail("InvalidArgument", "Stage request was already issued in the bounded registry window.", out code, out message);
            }

            if (!Registry.TryGetValue(b.TargetAuthorityId, out ProjectAuthority? t) || t.Identity.SessionId != b.SessionId
                || t.NativeRevision != b.ExpectedTargetNativeRevision || t.PublishedSceneRevision != b.ExpectedSceneRevision
                || !Snapshots.TryGetValue(b.SnapshotId, out ProjectSnapshotLease? s) || s.AuthorityId != b.SnapshotAuthorityId
                || s.Identity.SessionId != b.SessionId || s.CaptureRequestId != b.CaptureRequestId)
            {
                return Fail("InvalidArgument", "Snapshot origin or current target binding is stale.", out code, out message);
            }

            if (OwnedCountLocked() >= MaxAuthorities)
            {
                return Fail("Unsupported", "Authority registry is full.", out code, out message);
            }

            target = t;
            lease = s;
            code = Success;
            message = null;
            return true;
        }
    }

    /// <summary>
    /// stage 受理后：原生建候选。以快照的源权威与其捕获时的修订号为前提（源当前修订号不同即拒绝），候选状态 = 快照状态、修订号 = 源修订号 + 1、当前盘 = 快照的、选择代次 = 源的（+1 若盘不同）。返回尚未登记的候选权威（
    /// <paramref name="charge"/> 为其计费），不合格时返回 null。
    /// </summary>
    public static ProjectAuthority? PrepareCandidate(Guid requestId, ProjectStageBinding b, ProjectSnapshotLease lease, out ulong charge,
        out string code, out string? message)
    {
        ArgumentNullException.ThrowIfNull(b);
        ArgumentNullException.ThrowIfNull(lease);
        charge = 0;
        ProjectAuthority source = lease.Source;
        DocumentState sourceState;
        ulong sourceActive, sourceGeneration;
        lock (Gate)
        {
            sourceState = source.Session.Current;
            sourceActive = source.ActivePlate;
            sourceGeneration = source.SelectionGeneration;
            if (sourceState.Revision != lease.CapturedNativeRevision)
            {
                Fail("InvalidArgument", "Candidate requires distinct outputs and live source at current revision", out code, out message);
                return null;
            }

            if (!Snapshots.TryGetValue(lease.SnapshotId, out ProjectSnapshotLease? found) || !ReferenceEquals(found, lease))
            {
                Fail("InvalidArgument", "Candidate snapshot unavailable or wrong type", out code, out message);
                return null;
            }
        }

        bool changed = sourceActive != lease.ActivePlate;
        if (sourceState.Revision == ulong.MaxValue || (changed && sourceGeneration == ulong.MaxValue))
        {
            Fail("InternalError", "Candidate source revision or selection generation exhausted", out code, out message);
            return null;
        }

        if (ProjectSnapshotCharge.Compute(lease.State, lease.Facts, out message) is not { } c)
        {
            code = "Unsupported";
            return null;
        }

        charge = c;
        var session = new DocumentSession(lease.State with { Revision = sourceState.Revision + 1 }) { EditStarting = source.Session.EditStarting };
        ProjectIdentity identity = source.Identity with { RequestId = requestId, SceneRevision = b.ExpectedSceneRevision };
        var candidate = new ProjectAuthority(Guid.NewGuid(), identity, checked(b.ExpectedSceneRevision + 1), session, lease.Facts with { BundleCloned = true }, source.InputPath)
        {
            ActivePlate = lease.ActivePlate,
            SelectionGeneration = sourceGeneration + (changed ? 1UL : 0UL),
            CandidateSource = source.Id,
        };
        code = Success;
        message = null;
        return candidate;
    }

    /// <summary>登记 <see cref="PrepareCandidate"/> 的结果：候选计数与计费 → 目标与快照未换 → 名额 → 登记权威与 stage。成功返回 true。</summary>
    public static bool TryRegisterCandidate(Guid requestId, ProjectStageBinding b, ProjectAuthority target, ProjectSnapshotLease lease,
        ProjectAuthority candidate, ulong charge, out string code, out string? message)
    {
        ArgumentNullException.ThrowIfNull(b);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(lease);
        ArgumentNullException.ThrowIfNull(candidate);
        lock (Gate)
        {
            int total = 0, origin = 0;
            var counted = new HashSet<Guid>();
            void Count(ProjectAuthority a)
            {
                if (a.CandidateCharge != 0 && counted.Add(a.Id))
                {
                    total++;
                    origin += a.CandidateSource == lease.AuthorityId ? 1 : 0;
                }
            }

            foreach (ProjectAuthority a in Registry.Values)
            {
                Count(a);
            }

            foreach (ProjectSnapshotLease s in Snapshots.Values)
            {
                Count(s.Source);
            }

            if (lease.Source.Session.Current.Revision != lease.CapturedNativeRevision)
            {
                return Fail("InvalidArgument", "Candidate requires distinct outputs and live source at current revision", out code, out message);
            }

            if (origin >= MaxCandidatesPerSource || total >= MaxCandidates || charge > ProjectSnapshotCharge.ItemBudget
                || candidateChargedBytes > ProjectSnapshotCharge.GlobalBudget || charge > ProjectSnapshotCharge.GlobalBudget - candidateChargedBytes)
            {
                return Fail("Unsupported", "Candidate count or charged-memory budget exceeded", out code, out message);
            }

            if (!Registry.TryGetValue(b.TargetAuthorityId, out ProjectAuthority? current) || !ReferenceEquals(current, target)
                || target.NativeRevision != b.ExpectedTargetNativeRevision || target.PublishedSceneRevision != b.ExpectedSceneRevision
                || !Snapshots.TryGetValue(b.SnapshotId, out ProjectSnapshotLease? saved) || !ReferenceEquals(saved, lease))
            {
                return Fail("Cancelled", "Target or snapshot changed before staging.", out code, out message);
            }

            if (OwnedCountLocked() >= MaxAuthorities)
            {
                return Fail("Unsupported", "Authority registry is full.", out code, out message);
            }

            candidate.CandidateCharge = charge;
            candidateChargedBytes += charge;
            Registry.Add(candidate.Id, candidate);
            StagedCandidates.Add(requestId, (candidate.Id, b));
            code = Success;
            message = null;
            return true;
        }
    }

    /// <summary>project-snapshot-discard（载荷与代次之后）：staged 中有且 binding 全等时关闭候选；已释放窗中有且全等回 Success。</summary>
    public static (string Code, string? Message) DiscardStage(Guid stageRequestId, ProjectStageBinding binding)
    {
        ArgumentNullException.ThrowIfNull(binding);
        ProjectAuthority? owner;
        lock (Gate)
        {
            if (!StagedCandidates.TryGetValue(stageRequestId, out (Guid AuthorityId, ProjectStageBinding Binding) staged))
            {
                return ReleasedStages.TryGetValue(stageRequestId, out ProjectStageBinding? released) && released == binding
                    ? (Success, null)
                    : ("InvalidArgument", null);
            }

            if (staged.Binding != binding || !Registry.TryGetValue(staged.AuthorityId, out owner))
            {
                return ("InvalidArgument", "Stage cleanup binding does not match its original request.");
            }
        }

        Remove(owner);
        return (Success, null);
    }

    /// <summary>restore-live 的快照核对（绑定之后）：快照存在且由该权威、该会话捕获时返回它，否则 null。</summary>
    public static ProjectSnapshotLease? LiveSnapshot(ProjectAuthority authority, Guid snapshotId)
    {
        ArgumentNullException.ThrowIfNull(authority);
        lock (Gate)
        {
            return Snapshots.TryGetValue(snapshotId, out ProjectSnapshotLease? lease) && lease.AuthorityId == authority.Id
                && lease.Identity.SessionId == authority.Identity.SessionId
                ? lease
                : null;
        }
    }

    /// <summary>
    /// restore-live 换入：修订号 → 句柄 → 用尽 → 候选计费（目标本身是候选时）→ 会话按 <paramref name="expectedNativeRevision"/> 换入快照状态（修订号 +1），当前盘回到快照的（不同则选择代次
    /// +1），<c>publishedSceneRevision</c> 改记为 <paramref name="publishedSceneRevision"/>。成功返回 true、<paramref name="committed"/> 为换入后的状态
    /// 。
    /// </summary>
    public static bool TryRestoreLive(ProjectAuthority authority, ProjectSnapshotLease lease, ulong expectedNativeRevision, long expectedSceneRevision,
        long publishedSceneRevision, out DocumentState committed, out string code, out string? message)
    {
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(lease);
        lock (Gate)
        {
            committed = authority.Session.Current;
            if (!Registry.TryGetValue(authority.Id, out ProjectAuthority? a) || !ReferenceEquals(a, authority)
                || a.PublishedSceneRevision != expectedSceneRevision || committed.Revision != expectedNativeRevision)
            {
                return Fail("InvalidArgument", "Snapshot restore requires current owner revision and output", out code, out message);
            }

            if (!Snapshots.TryGetValue(lease.SnapshotId, out ProjectSnapshotLease? found) || !ReferenceEquals(found, lease))
            {
                return Fail("InvalidArgument", "Snapshot handle unavailable or wrong type", out code, out message);
            }

            if (lease.AuthorityId != authority.Id)
            {
                return Fail("InvalidArgument", "Snapshot belongs to another project owner", out code, out message);
            }

            bool changed = authority.ActivePlate != lease.ActivePlate;
            if (committed.Revision == ulong.MaxValue || (changed && authority.SelectionGeneration == ulong.MaxValue))
            {
                return Fail("InternalError", "Project revision or selection generation exhausted", out code, out message);
            }

            ulong charge = authority.CandidateCharge;
            if (charge != 0)
            {
                if (ProjectSnapshotCharge.Compute(lease.State, lease.Facts, out message) is not { } c)
                {
                    code = "Unsupported";
                    return false;
                }

                charge = c;
                ulong retained = candidateChargedBytes - authority.CandidateCharge;
                if (charge > ProjectSnapshotCharge.ItemBudget || retained > ProjectSnapshotCharge.GlobalBudget || charge > ProjectSnapshotCharge.GlobalBudget - retained)
                {
                    return Fail("Unsupported", "Restored candidate charged-memory budget exceeded", out code, out message);
                }
            }

            if (!authority.Session.TryCommit(expectedNativeRevision, lease.State, out committed))
            {
                return Fail("InvalidArgument", "Snapshot restore requires current owner revision and output", out code, out message);
            }

            if (authority.CandidateCharge != 0)
            {
                candidateChargedBytes = candidateChargedBytes - authority.CandidateCharge + charge;
                authority.CandidateCharge = charge;
            }

            if (changed)
            {
                authority.SelectionGeneration++;
            }

            authority.Facts = lease.Facts with { BundleCloned = true };   // 原版恢复为快照的副本
            authority.ActivePlate = lease.ActivePlate;
            authority.PublishedSceneRevision = publishedSceneRevision;
            code = Success;
            message = null;
            return true;
        }
    }

    private static bool Fail(string c, string m, out string code, out string? message)
    {
        code = c;
        message = m;
        return false;
    }
}
