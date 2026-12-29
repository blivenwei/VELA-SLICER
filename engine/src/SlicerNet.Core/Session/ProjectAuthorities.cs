using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;

namespace SlicerNet.Core.Session;

/// <summary>打开工程时应用给的流水线身份（四项原样回显）。<see cref="SourceSha256"/> 保留请求原文（大小写照请求）。</summary>
public sealed record ProjectIdentity(Guid SessionId, Guid RequestId, long SceneRevision, string SourceSha256);

/// <summary>
/// 一个工程权威：自己的 <see cref="DocumentSession"/>（<see cref="DocumentMode.Project"/>，其修订号即线上的 <c>nativeRevision</c>）、载入时的事实、应用自有副本路径（受保
/// 护输入）、当前盘与选择代次。选择只改登记项、不提交会话，所以选盘不加修订号。
/// </summary>
public sealed class ProjectAuthority
{
    internal ProjectAuthority(Guid id, ProjectIdentity identity, long publishedSceneRevision, DocumentSession session, ProjectFacts facts, string inputPath)
    {
        Id = id;
        Identity = identity;
        PublishedSceneRevision = publishedSceneRevision;
        Session = session;
        Facts = facts;
        InputPath = inputPath;
        DocumentState state = session.Current;
        // 新载入的工程：当前盘为第一块盘，没有盘时为 0；选择代次为 0。
        ActivePlate = state.Plates.IsEmpty ? 0 : state.Plates[0].EntityId;
    }

    public Guid Id { get; }

    public ProjectIdentity Identity { get; }

    /// <summary>应用的文档修订号（open 时取请求值，缺省 <c>identity.sceneRevision</c>；编辑命令成功后改记）。</summary>
    public long PublishedSceneRevision { get; internal set; }

    public DocumentSession Session { get; }

    /// <summary>工程事实（预设能否重建、成员表是否可验证、各盘原点与组合、全局编辑层）：载入时定下，配置编辑提交时与会话一起换新。</summary>
    public ProjectFacts Facts { get; internal set; }

    /// <summary>应用自有副本的完整路径；登记期间为受保护输入。</summary>
    public string InputPath { get; }

    /// <summary>线上的 <c>nativeRevision</c>：会话修订号（open 后为 1）。</summary>
    public ulong NativeRevision => Session.Current.Revision;

    public ulong ActivePlate { get; internal set; }

    /// <summary>换盘次数：只有换到另一块盘才 +1。</summary>
    public ulong SelectionGeneration { get; internal set; }

    /// <summary>涂色预览留下的各步结果（D-PNT-004）。</summary>
    internal ProjectPaintSteps PaintSteps { get; } = new();

    /// <summary>stage 出的候选的计费；普通权威为 0。在 <see cref="ProjectAuthorities"/> 的锁内读写。</summary>
    internal ulong CandidateCharge { get; set; }

    /// <summary>候选的源权威 ID（每源上限按它计）；普通权威为 <see cref="Guid.Empty"/>。</summary>
    internal Guid CandidateSource { get; set; }
}

/// <summary>
/// 进程级的工程权威登记表。上限计数 = 登记项数 + 已关闭但仍被快照钉住的权威数（快照见 ProjectAuthorities.Snapshots.cs）。盘实体 ID 由进程级单调计数器分配，从 1 起，跨权威不重复，0 无效。
/// </summary>
public static partial class ProjectAuthorities
{
    public const int MaxAuthorities = 8;

    private static readonly object Gate = new();
    private static readonly SortedDictionary<Guid, ProjectAuthority> Registry = [];
    private static long nextPlateEntity;
    private static int exitHooked;

    /// <summary>取下一个盘实体 ID（从 1 起）。</summary>
    public static ulong NextPlateEntity() => (ulong)Interlocked.Increment(ref nextPlateEntity);

    /// <summary>占用的名额：登记项数 + 被快照钉住的已关闭权威。</summary>
    public static int OwnedCount
    {
        get
        {
            lock (Gate)
            {
                return OwnedCountLocked();
            }
        }
    }

    /// <summary>名额已满。</summary>
    public static bool Full => OwnedCount >= MaxAuthorities;

    /// <summary>登记一个新权威（open 发布时）：名额满时不登记，返回 null、<paramref name="full"/> 为 true。</summary>
    public static ProjectAuthority? TryAdd(ProjectIdentity identity, long publishedSceneRevision, DocumentSession session, ProjectFacts facts, string inputPath,
        out bool full)
    {
        ArgumentNullException.ThrowIfNull(identity);
        ArgumentNullException.ThrowIfNull(session);
        ArgumentNullException.ThrowIfNull(facts);
        ArgumentNullException.ThrowIfNull(inputPath);
        lock (Gate)
        {
            full = OwnedCountLocked() >= MaxAuthorities;
            if (full)
            {
                return null;
            }

            var authority = new ProjectAuthority(Guid.NewGuid(), identity, publishedSceneRevision, session, facts, inputPath);
            if (facts.OwnedRoot is not null && Interlocked.Exchange(ref exitHooked, 1) == 0)
            {
                AppDomain.CurrentDomain.ProcessExit += ReleaseAllOwnedOnExit;
            }

            Registry.Add(authority.Id, authority);
            return authority;
        }
    }

    /// <summary>绑定：两个 ID 非空、权威在登记表中、会话 ID 相同、修订号等于当前 <c>nativeRevision</c>；否则 null。</summary>
    public static ProjectAuthority? Bind(Guid sessionId, Guid authorityId, ulong expectedNativeRevision)
    {
        if (sessionId == Guid.Empty || authorityId == Guid.Empty)
        {
            return null;
        }

        lock (Gate)
        {
            return Registry.TryGetValue(authorityId, out ProjectAuthority? a) && a.Identity.SessionId == sessionId && a.NativeRevision == expectedNativeRevision
                ? a
                : null;
        }
    }

    /// <summary>
    /// 从登记表删去（project-close、project-snapshot-discard）：删登记项、把它的 stage记为已释放；没有快照引用它时随即释放（候选退还计费），否则钉住到最后一个快照释放。删掉了返回 true。
    /// </summary>
    public static bool Remove(ProjectAuthority authority)
    {
        ArgumentNullException.ThrowIfNull(authority);
        lock (Gate)
        {
            if (!Registry.TryGetValue(authority.Id, out ProjectAuthority? a) || !ReferenceEquals(a, authority) || !Registry.Remove(authority.Id))
            {
                return false;
            }

            ForgetCandidateStageLocked(authority);
            if (!HasLeaseLocked(authority.Id))
            {
                DetachLocked(authority);
            }

            return true;
        }
    }

    /// <summary>
    /// 选盘：权威仍登记、修订号仍为 <paramref name="expectedNativeRevision"/>、盘属于该权威时成功；只有换到另一块盘才设当前盘并 +1 选择代次，修订号不变。<paramref name="generation"/>
    /// 为之后的选择代次。选择代次已到上限时返回 null（原版 InternalError），盘或修订号不符返回 false。
    /// </summary>
    public static bool? TrySelect(ProjectAuthority authority, ulong expectedNativeRevision, ulong plateEntityId, out ulong generation)
    {
        ArgumentNullException.ThrowIfNull(authority);
        generation = 0;
        lock (Gate)
        {
            if (!Registry.TryGetValue(authority.Id, out ProjectAuthority? a) || !ReferenceEquals(a, authority) || a.NativeRevision != expectedNativeRevision
                || ProjectLoad.FindPlate(a.Session.Current, plateEntityId) is null)
            {
                return false;
            }

            if (a.ActivePlate != plateEntityId)
            {
                if (a.SelectionGeneration == ulong.MaxValue)
                {
                    return null;
                }

                a.ActivePlate = plateEntityId;
                a.SelectionGeneration++;
            }

            generation = a.SelectionGeneration;
            return true;
        }
    }

    /// <summary>
    /// 提交一次工程编辑（project-orient 等）：权威仍登记、应用修订号仍为 <paramref name="expectedSceneRevision"/>、会话按
    /// <paramref name="expectedNativeRevision"/> 换入<paramref name="next"/>（修订号 +1）时成功，并把应用修订号改记为
    /// <paramref name="publishedSceneRevision"/>；否则什么都不改、返回 false。
    /// </summary>
    public static bool TryCommitEdit(ProjectAuthority authority, ulong expectedNativeRevision, long expectedSceneRevision, long publishedSceneRevision,
        DocumentState next, out DocumentState committed) =>
        TryCommitEdit(authority, expectedNativeRevision, expectedSceneRevision, publishedSceneRevision, next, null, out committed);

    /// <summary>
    /// 同上；<paramref name="facts"/> 非 null 时在同一锁内把权威的工程事实换成它（配置编辑：全局编辑层、各盘组合、文件配置随提交一起变）。<paramref name="cloned"/>：原版该命令在 <c>
    /// clone_project_state</c> 的副本上做（置 <see cref="ProjectFacts.BundleCloned"/>）；全局编辑层与对象配置为 false。
    /// </summary>
    public static bool TryCommitEdit(ProjectAuthority authority, ulong expectedNativeRevision, long expectedSceneRevision, long publishedSceneRevision,
        DocumentState next, ProjectFacts? facts, out DocumentState committed, bool cloned = true)
    {
        ArgumentNullException.ThrowIfNull(authority);
        ArgumentNullException.ThrowIfNull(next);
        lock (Gate)
        {
            DocumentState before = committed = authority.Session.Current;
            if (!Registry.TryGetValue(authority.Id, out ProjectAuthority? a) || !ReferenceEquals(a, authority) || a.PublishedSceneRevision != expectedSceneRevision
                || !a.Session.TryCommit(expectedNativeRevision, next, out committed))
            {
                return false;
            }

            a.PublishedSceneRevision = publishedSceneRevision;
            FollowDeletedPlate(a, before, committed);
            ProjectFacts f = facts ?? a.Facts;
            a.Facts = cloned && !f.BundleCloned ? f with { BundleCloned = true } : f;

            return true;
        }
    }

    /// <summary>当前盘被这次编辑删掉时换到前一块盘（第一块被删时为新的第一块）〔Bambu Studio 2.9.2.62 PartPlate.cpp <c>delete_plate</c>〕。</summary>
    private static void FollowDeletedPlate(ProjectAuthority a, DocumentState before, DocumentState after)
    {
        if (after.Plates.IsEmpty || after.Plates.Any(p => p.EntityId == a.ActivePlate))
        {
            return;
        }

        int old = 0;
        for (int k = 0; k < before.Plates.Length; k++)
        {
            if (before.Plates[k].EntityId == a.ActivePlate)
            {
                old = k;
            }
        }

        a.ActivePlate = after.Plates[Math.Clamp(old - 1, 0, after.Plates.Length - 1)].EntityId;
        a.SelectionGeneration = a.SelectionGeneration == ulong.MaxValue ? ulong.MaxValue : a.SelectionGeneration + 1;
    }

    /// <summary>当前盘与选择代次的一致快照（摘要用）。</summary>
    public static (ulong ActivePlate, ulong SelectionGeneration) Selection(ProjectAuthority authority)
    {
        ArgumentNullException.ThrowIfNull(authority);
        lock (Gate)
        {
            return (authority.ActivePlate, authority.SelectionGeneration);
        }
    }

    /// <summary>
    /// <paramref name="path"/> 是否为某个已登记权威（或快照钉住的源权威）的输入（受保护输入：mesh / paint / slice / save 的输出不得指向它）。原版只比对请求的输入路径；本库另保护自有副本 <c>
    /// &lt;profile&gt;/projects/&lt;uuid&gt;/source.3mf</c>（<see cref="ProjectFacts.ArchivePath"/>，活权威与快照两处）：原版不拒，写到副本会在会话背后换掉源、使 <c>
    /// sourceSha256</c> 与之后的保存失效（已知差别）。
    /// </summary>
    public static bool IsProtectedInput(string path)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return false;
        }

        StringComparison comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        lock (Gate)
        {
            foreach (ProjectAuthority a in Registry.Values)
            {
                if (string.Equals(full, a.InputPath, comparison) || string.Equals(full, a.Facts.ArchivePath, comparison))
                {
                    return true;
                }
            }

            // 快照钉住的源权威（含已关闭的）的副本也受保护。
            foreach (ProjectSnapshotLease lease in Snapshots.Values)
            {
                if (string.Equals(full, lease.Source.InputPath, comparison) || string.Equals(full, lease.Source.Facts.ArchivePath, comparison)
                    || string.Equals(full, lease.Facts.ArchivePath, comparison))
                {
                    return true;
                }
            }
        }

        return false;
    }
}
