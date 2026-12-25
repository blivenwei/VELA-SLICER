using System;
using System.Collections.Generic;
using System.IO;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using SlicerNet.Cli.Worker.Commands;
using SlicerNet.Core.Mdl.ThreeMf.Write;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker;

/// <summary>
/// 前置 Worker 中的模型模式文档会话（S-WRK-001 9.0.2.1、9.4，0.5e；D-SES-001）。由 <c>worker --document-session</c> 打开：
/// 打开时 SliceCore 是会话状态的唯一权威，会话命令自处理，需要会话状态而我方未实现的命令回 Unsupported（不转发）；
/// 关闭时各命令照旧转原版。开关只在进程启动时定，会话内不切换。
/// </summary>
internal static class DocumentSessionHost
{
    /// <summary>未实现的会话命令的应答文本（S-WRK-001 9.0.2.1 第 2b 条）。</summary>
    public const string NotSupportedMessage = "This command is not supported by the SliceCore document session yet.";

    public const string BusyMessage = "Another operation is in progress.";

    private static readonly object Gate = new();

    /// <summary>本会话写过的 owned 3MF：完整路径 → 写出内容的 SHA-256。</summary>
    private static readonly Dictionary<string, (string Sha, OwnedRegistration Registration)> OwnedFiles = new(StringComparer.Ordinal);

    /// <summary>最近写出的几份 owned 3MF 的状态（新的在前）：带涂色文件的切片按它重写模型（<see cref="OwnedState"/>）。</summary>
    private static readonly LinkedList<OwnedEntry> OwnedStates = new();

    private const int OwnedStateLimit = 8;

    /// <summary>本会话写出、读入过的 3MF 里各对象、零件、副本、贴花的编号：完整路径 → 内容的 SHA-256 与编号。切片、撤销再读同一份文件时取回（D-SES-001 第 10 节）。</summary>
    private static readonly Dictionary<string, (string Sha, DocumentNumbers Numbers)> FileNumbers = new(StringComparer.Ordinal);

    /// <summary>最近记下的一份编号：下一份文件的编号相同时共用它（多数编辑不改编号）。</summary>
    private static DocumentNumbers? lastNumbers;

    /// <summary>最近一次复制（<c>append-model snapshotOnly</c>）写出的剪贴板快照：内容 SHA-256 与写出时的状态。不随别的 owned 写出挤掉，克隆连续粘贴都能用（D-PERF-010 4.4）。</summary>
    private static (string Sha, DocumentState State)? clipboardSnapshot;
    private static readonly SortedDictionary<string, CancellationTokenSource> Operations = new(StringComparer.Ordinal);
    private static readonly List<Task> Running = [];
    private static volatile bool enabled;

    public static bool Enabled => enabled;

    /// <summary>模型会话；开始编辑即取消在途的切片前检查（<see cref="CancelPreSliceChecks"/>，D-PERF-010 第 5 期；工程权威的会话同样接上）。</summary>
    public static DocumentSession Session { get; } = new(DocumentMode.Model) { EditStarting = CancelPreSliceChecks };

    /// <summary>
    /// owned 3MF 的 OrcaSlicer 标签，也是 project_settings 与内嵌预设的 version：取官方 Snapmaker Orca 2.4.1 的版本号
    /// 〔Snapmaker Orca 2.4.1 version.inc Snapmaker_VERSION；bbs_3mf.cpp 7539 project_settings 同写此号〕。
    /// 上游 OrcaSlicer 2.5.2 凭此标签认本家工程，标签版本高于本软件才提示"3MF 版本更新"〔OrcaSlicer 2.5.2 bbs_3mf.cpp 4183–4188、1543–1546；
    /// Plater.cpp 9312–9338〕，2.4.1 低于 2.5.x，不提示。官方 2.4.1 不读此标签，只凭 Application 前缀 <c>Snapmaker_Orca-</c> /
    /// <c>BambuStudio-</c> 认本家工程〔Snapmaker Orca 2.4.1 bbs_3mf.cpp 3827–3837〕，也不比版本（Plater.cpp 11837–11916 比较已停用）。
    /// </summary>
    private const string OrcaFormatVersion = "2.4.1";

    private static GeneratorIdentity? generator;

    /// <summary>
    /// 暂存 3MF（切片输入，不交给应用）的软件标签：文档会话开时同 <see cref="Generator"/>，否则为库名与引擎版本，格式版本相同
    /// （工程权威不要求文档会话，<c>project-slice</c> 用它写派生盘，S-WRK-001 9.7.20）。
    /// </summary>
    public static GeneratorIdentity StagingGenerator => generator ?? new GeneratorIdentity(SlicerNet.Core.EngineInfo.Name, SlicerNet.Core.EngineInfo.Version, OrcaFormatVersion);

    /// <summary>写 3MF 的软件标签（<see cref="Enable"/> 之后可用）。</summary>
    public static GeneratorIdentity Generator => generator ?? throw new InvalidOperationException("document session is not enabled");

    /// <summary>
    /// 打开文档会话；<paramref name="resourcesRoot"/> 为应用随附资源的根目录（冲刷实测表等从其下读取），
    /// <paramref name="softwareName"/> / <paramref name="softwareVersion"/> 写进 owned 3MF 的 Application 标签。
    /// </summary>
    public static void Enable(string? resourcesRoot, string softwareName, string softwareVersion)
    {
        SessionResources.SetRoot(resourcesRoot);
        generator = new GeneratorIdentity(softwareName, softwareVersion, OrcaFormatVersion);
        enabled = true;
    }

    /// <summary>（测试用）关掉文档会话、会话状态换回空模型（进程内其余测试照开关关闭时的行为）。</summary>
    internal static void DisableForTests()
    {
        enabled = false;
        generator = null;
        lock (Gate)
        {
            clipboardSnapshot = null;
        }

        DocumentState cur = Session.Current;
        _ = Session.TryCommit(cur.Revision, DocumentState.Empty(DocumentMode.Model), out _);
    }

    /// <summary>把状态写成 owned 3MF（G4，bbs / Orca 布局）；成功返回 null，失败返回固定消息（调用方回 IoError、状态不变）。</summary>
    /// <summary>
    /// <paramref name="path"/> 与 <paramref name="bytes"/> 是否为本会话写过的 owned 3MF（路径相同且内容未变）：
    /// 这样的 slice 输入只含几何、没有工程配置，切片不比床（S-WRK-001 9.4.2-10 第 7 条）。
    /// </summary>
    public static bool IsOwnedFile(string path, byte[] bytes)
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

        string sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        lock (Gate)
        {
            return OwnedFiles.TryGetValue(full, out (string Sha, OwnedRegistration Registration) written) && string.Equals(written.Sha, sha, StringComparison.Ordinal);
        }
    }

    /// <summary><paramref name="path"/> 是否为本会话写过的 owned 3MF 的路径（涂色增量不得覆盖它，同原版 ProtectedInput）。</summary>
    public static bool IsOwnedPath(string path)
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

        // 已登记工程权威的自有副本同样受保护〔RC2 WorkerHost.cs:1147-1153 ProtectedInput〕。
        if (SlicerNet.Core.Session.ProjectAuthorities.IsProtectedInput(full))
        {
            return true;
        }

        lock (Gate)
        {
            return OwnedFiles.ContainsKey(full);
        }
    }

    public static string? WriteOwned(DocumentState state, string path) => WriteOwned(state, path, CancellationToken.None, out _, out _);

    /// <summary>
    /// 同上，可取消，并给出文件的 SHA-256 与本次登记（D-DCL-007 4.1.5）：owned 文件用快速压缩（<see cref="System.IO.Compression.CompressionLevel.Fastest"/>，
    /// 用户保存不变）；SHA 在文件写完关闭后读回计算（与文件最终字节一致），读回按 1 MiB 分块查取消。目标文件写好之后，只要没有走到成功返回（取消、
    /// 读回出错、登记时的任何异常），都撤销本次登记并删掉目标（Codex 第 1 期第 1、2 轮审查）：写出器、IO、权限错误回固定消息，其余异常（含取消）照原样抛出。
    /// 调用方未发布时用 <see cref="DiscardOwned"/> 撤销本次登记并删文件。
    /// </summary>
    public static string? WriteOwned(DocumentState state, string path, CancellationToken cancel, out string? ownedSha256, out OwnedRegistration? registration) =>
        WriteOwned(state, path, becomesSource: false, cancel, out ownedSha256, out registration, out _);

    /// <summary>
    /// 同上；<paramref name="becomesSource"/> 时写好的文件同时成为文档源（原有源时 <see cref="DocumentState.Source"/> 改指它；没有源的（STL 等）不变），<paramref name="written"/> 为登记的
    /// （已改源的）状态，调用方提交它。用于 import 写放置后的场景：应用把这份 owned 文件当文档输入并删掉交来的输入副本，之后的写出不得再读那份副本
    /// （负责人 2026-11-28：添加标准模型后缩放失败）。文件含源包全部未认领条目的原样拷贝，作源与原输入等价。
    /// </summary>
    public static string? WriteOwned(DocumentState state, string path, bool becomesSource, CancellationToken cancel, out string? ownedSha256,
        out OwnedRegistration? registration, out DocumentState? written)
    {
        ownedSha256 = null;
        registration = null;
        written = null;

        // 写出前刷新贴花派生（D-DCL-001 4.3）：记忆化保证与随后 TryCommit 刷新出同一结果；OwnedStates 记刷新后的状态。
        state = DecalDerivation.RefreshCancellable(state, cancel);
        cancel.ThrowIfCancellationRequested();

        // 这一步新加的零件此刻还没有 GUID（提交时才补）：先补上，文件与记下的状态带着的就是随后提交补出的同一个
        // （AssemblyModel.EnsurePartGuids 按零件记录记着）。不补的话，撤销 / 重做回到这一步时零件换成另一个 GUID，
        // 装配快照里它的位置就认不回来（D-UI-024 12.1 丙）。
        if (AssemblyModel.EnsurePartGuids(state.Objects) is var identified && identified != state.Objects)
        {
            state = state with { Objects = identified };
        }

        // 只有一个体积的对象上体积自带的耗材号：同提交一样挪到对象上（SoleVolumeFilament，D-SES-001 第 9 节），排在补 GUID 之后。
        // 不挪的话文件读回来没有这个号（读入会删），文件、记下的状态、随后提交的状态就不是同一个样子。
        if (SoleVolumeFilament.MoveToObject(state.Objects) is var moved && moved != state.Objects)
        {
            state = state with { Objects = moved };
        }

        string? target = null;
        OwnedRegistration? mine = null;
        bool ok = false;
        try
        {
            try
            {
                string full = Path.GetFullPath(path);
                ThreeMfPackageWriter.Write(state, generator!, full, PartPolicyTable.Geometry(), null, replaceExisting: false, stageAsThreeMf: false,
                    compression: System.IO.Compression.CompressionLevel.Fastest, cancel: cancel, use: PackageUse.EngineOnly);
                target = full; // 目标已写好：此后没有成功返回都删掉它
                string sha = Sha256Of(full, cancel);
                if (becomesSource && state.Source is not null)
                {
                    state = state with { Source = new DocumentSource(full, new FileInfo(full).Length, sha) };
                }

                mine = new OwnedRegistration(full, sha);
                var numbers = DocumentNumbers.Of(state.Objects);
                lock (Gate)
                {
                    OwnedFiles[full] = (sha, mine);
                    Remember(full, sha, numbers);
                    for (LinkedListNode<OwnedEntry>? n = OwnedStates.First; n is not null; n = n.Next)
                    {
                        if (string.Equals(n.Value.Path, full, StringComparison.Ordinal))
                        {
                            OwnedStates.Remove(n);
                            break;
                        }
                    }

                    var file = new FileInfo(full);
                    OwnedStates.AddFirst(new OwnedEntry(full, sha, state, mine, file.Length, file.LastWriteTimeUtc));
                    while (OwnedStates.Count > OwnedStateLimit)
                    {
                        OwnedStates.RemoveLast();
                    }
                }

                AfterRegisterHook?.Invoke(full);
                ownedSha256 = sha;
                registration = mine;
                written = state;
                ok = true;
                return null;
            }
            finally
            {
                if (!ok && target is not null)
                {
                    if (mine is not null)
                    {
                        DiscardOwned(mine);
                    }
                    else
                    {
                        TryDeleteFile(target);
                    }
                }
            }
        }
        catch (Exception e) when (e is ThreeMfWriteException or IOException or UnauthorizedAccessException)
        {
            return "The owned 3MF file could not be written.";
        }
    }

    /// <summary>一次 owned 写出的登记身份：撤销时只认这一条（同一路径之后被别的写出重新登记时不动）。</summary>
    public sealed class OwnedRegistration(string path, string sha256)
    {
        public string Path { get; } = path;

        /// <summary>写完关闭后读回算得的 SHA-256（小写十六进制），与文件最终字节一致；应答以 <c>ownedSha256</c> 交给应用，应用不再自己读整份文件算（D-PERF-010 4.5）。</summary>
        public string Sha256 { get; } = sha256;

        /// <summary>写进成功应答 data 对象的 <c>ownedSha256</c>（调用方已写了 <c>WriteStartObject</c>）。</summary>
        public void WriteSha(Utf8JsonWriter w)
        {
            ArgumentNullException.ThrowIfNull(w);
            w.WriteString("ownedSha256", Sha256);
        }
    }

    private sealed record OwnedEntry(string Path, string Sha, DocumentState State, OwnedRegistration Registration, long Length, DateTime WrittenUtc);

    /// <summary>
    /// 未发布的 owned 文件（取消、提交冲突、其后的失败）：在同一把锁里先撤销本次登记、再删文件（Codex 第 1 期第 2 轮审查）。登记已不是本次的
    /// （同一路径已被别的写出重新登记）时什么都不动——那个文件属于别人。
    /// </summary>
    internal static void DiscardOwned(OwnedRegistration registration)
    {
        ArgumentNullException.ThrowIfNull(registration);
        DiscardHook?.Invoke(registration.Path);
        lock (Gate)
        {
            if (OwnedFiles.TryGetValue(registration.Path, out (string Sha, OwnedRegistration Registration) cur))
            {
                if (!ReferenceEquals(cur.Registration, registration))
                {
                    return;
                }

                OwnedFiles.Remove(registration.Path);
                FileNumbers.Remove(registration.Path);
            }

            for (LinkedListNode<OwnedEntry>? n = OwnedStates.First; n is not null; n = n.Next)
            {
                if (ReferenceEquals(n.Value.Registration, registration))
                {
                    OwnedStates.Remove(n);
                    break;
                }
            }

            TryDeleteFile(registration.Path);
        }
    }

    /// <summary>本会话写出或读入过 <paramref name="path"/> 且内容仍是 <paramref name="sha256"/> 时，它里面各对象、零件、副本、贴花的编号；否则 null。</summary>
    internal static DocumentNumbers? NumbersOf(string path, string sha256)
    {
        string full = Path.GetFullPath(path);
        lock (Gate)
        {
            return FileNumbers.TryGetValue(full, out (string Sha, DocumentNumbers Numbers) known) && string.Equals(known.Sha, sha256, StringComparison.Ordinal) ? known.Numbers : null;
        }
    }

    /// <summary>记下读入的文件 <paramref name="source"/> 里各实体的编号；换入成功之后调用。不是 3MF 时（两者为 null）什么都不记。</summary>
    internal static void RememberNumbers(DocumentSource? source, DocumentNumbers? numbers)
    {
        if (source is null || numbers is null)
        {
            return;
        }

        lock (Gate)
        {
            Remember(source.Path, source.Sha256Hex, numbers);
        }
    }

    private static void Remember(string full, string sha, DocumentNumbers numbers)
    {
        if (lastNumbers is null || !lastNumbers.SameAs(numbers))
        {
            lastNumbers = numbers;
        }

        FileNumbers[full] = (sha, lastNumbers);
    }

    /// <summary>（测试用）登记之后、成功返回之前调它（参数为文件路径）。</summary>
    internal static Action<string>? AfterRegisterHook { get; set; }

    /// <summary>（测试用）<see cref="DiscardOwned"/> 开头调它（参数为文件路径）。</summary>
    internal static Action<string>? DiscardHook { get; set; }

    /// <summary>（测试用）读回 SHA 之前先调它（参数为文件路径），测试借此模拟读回失败。</summary>
    internal static Action<string>? ShaReadHook { get; set; }

    /// <summary>读回文件算 SHA-256（小写十六进制），每 1 MiB 查一次取消。</summary>
    internal static string Sha256Of(string path, CancellationToken cancel)
    {
        ShaReadHook?.Invoke(path);
        using var hash = System.Security.Cryptography.IncrementalHash.CreateHash(System.Security.Cryptography.HashAlgorithmName.SHA256);
        byte[] buffer = new byte[1 << 20];
        using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 1, FileOptions.SequentialScan))
        {
            int n;
            while ((n = fs.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancel.ThrowIfCancellationRequested();
                hash.AppendData(buffer, 0, n);
            }
        }

        cancel.ThrowIfCancellationRequested();
        return Convert.ToHexStringLower(hash.GetHashAndReset());
    }

    /// <summary>记下刚写出的剪贴板快照（复制成功后调用）。</summary>
    internal static void RememberClipboard(OwnedRegistration registration, DocumentState state)
    {
        ArgumentNullException.ThrowIfNull(registration);
        lock (Gate)
        {
            clipboardSnapshot = (registration.Sha256, state);
        }
    }

    /// <summary>
    /// 粘贴的输入文件是本会话写出的剪贴板快照（或仍登记着的 owned 文件）时，返回写出它时的状态；否则 null（调用方照常读文件）。
    /// 按文件内容的 SHA-256 认：应用粘贴前把剪贴板文件复制成新的输入，路径不同而内容相同；对整份文件算 SHA 比解析快得多（santa 快照 41 MB）。
    /// </summary>
    public static DocumentState? ClipboardState(string path, CancellationToken cancel)
    {
        lock (Gate)
        {
            if (clipboardSnapshot is null && OwnedStates.Count == 0)
            {
                return null;
            }
        }

        string sha;
        try
        {
            sha = Sha256Of(Path.GetFullPath(path), cancel);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        lock (Gate)
        {
            if (clipboardSnapshot is { } snap && string.Equals(snap.Sha, sha, StringComparison.Ordinal))
            {
                return snap.State;
            }

            foreach (OwnedEntry entry in OwnedStates)
            {
                if (string.Equals(entry.Sha, sha, StringComparison.Ordinal))
                {
                    return entry.State;
                }
            }
        }

        return null;
    }

    /// <summary>删文件；删不掉不掩盖原结局。</summary>
    internal static void TryDeleteFile(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
        }
    }

    /// <summary>
    /// 撤销 / 重做后应用重新载入的 owned 3MF：本会话最近写出的这份文件（路径、登记的 SHA-256 等于 <paramref name="sha256"/>、文件仍在）
    /// 且写出后没被改过（长度与修改时间不变）时，返回写出它时的会话状态，源包改指这份文件（同 <see cref="WriteOwned(DocumentState, string, bool, CancellationToken, out string?, out OwnedRegistration?, out DocumentState?)"/>
    /// 的 becomesSource：原有源时改指它，没有源的不变）；否则 null（调用方照常读文件）。不读文件内容：SHA 由应用按同一份文件算出，登记的 SHA 是写出时算的。
    /// 原版撤销从内存快照恢复、网格共享〔Snapmaker Orca 2.4.1 UndoRedo.cpp 221–231〕；这里同样不再解析整份文件。
    /// </summary>
    public static DocumentState? RestorableOwnedState(string path, string sha256)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        DocumentState? found = null;
        long length = -1;
        DateTime writtenUtc = default;
        lock (Gate)
        {
            foreach (OwnedEntry entry in OwnedStates)
            {
                if (string.Equals(entry.Path, full, StringComparison.Ordinal))
                {
                    if (string.Equals(entry.Sha, sha256, StringComparison.Ordinal))
                    {
                        found = entry.State;
                        length = entry.Length;
                        writtenUtc = entry.WrittenUtc;
                    }

                    break;
                }
            }
        }

        if (found is null)
        {
            return null;
        }

        try
        {
            var info = new FileInfo(full);
            if (!info.Exists || info.Length != length || info.LastWriteTimeUtc != writtenUtc)
            {
                return null;
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return null;
        }

        return found.Source is null ? found : found with { Source = new DocumentSource(full, length, sha256) };
    }

    /// <summary>
    /// 写出 <paramref name="path"/> 这份 owned 3MF（内容仍为 <paramref name="bytes"/>）时的会话状态；只记最近几份，找不到为 null。
    /// </summary>
    public static DocumentState? OwnedState(string path, byte[] bytes)
    {
        string full;
        try
        {
            full = Path.GetFullPath(path);
        }
        catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
        {
            return null;
        }

        string sha = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(bytes));
        lock (Gate)
        {
            foreach ((string p, string s, DocumentState state, _, _, _) in OwnedStates)
            {
                if (string.Equals(p, full, StringComparison.Ordinal))
                {
                    return string.Equals(s, sha, StringComparison.Ordinal) ? state : null;
                }
            }
        }

        return null;
    }

    /// <summary>把状态按 owned 3MF 的写法写到暂存路径（覆盖已有文件，不记为 owned）；成功返回 null，失败返回固定消息。</summary>
    public static string? WriteStaged(DocumentState state, string path)
    {
        state = DecalDerivation.Refresh(state); // 同 WriteOwned（D-DCL-001 4.3）

        // 也同 WriteOwned（SoleVolumeFilament，D-SES-001 第 9 节）：切片重新读入的状态不经提交，读入先删号、后刷新派生，刷新之后只剩一个体积时号还在体积上，管线读这份文件会删掉它。
        state = state with { Objects = SoleVolumeFilament.MoveToObject(state.Objects) };
        try
        {
            ThreeMfPackageWriter.Write(state, generator!, Path.GetFullPath(path), PartPolicyTable.Geometry(), null, replaceExisting: true, stageAsThreeMf: false,
                System.IO.Compression.CompressionLevel.Fastest, CancellationToken.None, PackageUse.EngineOnly);
            return null;
        }
        catch (Exception e) when (e is ThreeMfWriteException or IOException or UnauthorizedAccessException)
        {
            return "The painted model could not be written.";
        }
    }

    /// <summary>能力表行：开关打开时为 <paramref name="whenEnabled"/>，否则为转发；独立运行且开关关闭时处理器不接，回 <c>Unsupported</c>（S-WRK-001 9.3）。</summary>
    public static WorkerCommandCapability Capability(string command, CommandHandling whenEnabled, string note) =>
        enabled
            ? new(command, whenEnabled, note)
            : new(command, CommandHandling.Forwarded, "forwarded (document session off)", (CommandHandling.Unsupported, "unsupported (document session off)"));

    /// <summary>登记一个可取消的长操作（键为请求的 requestId 规范键）。</summary>
    public static CancellationTokenSource BeginOperation(string key)
    {
        var cts = new CancellationTokenSource();
        lock (Gate)
        {
            Operations[key] = cts;
        }

        return cts;
    }

    public static void EndOperation(string key)
    {
        lock (Gate)
        {
            if (Operations.Remove(key, out CancellationTokenSource? cts))
            {
                cts.Dispose();
            }
        }
    }

    /// <summary><c>cancel</c> 的 jobId 是我方在途的长操作时取消它并返回 true。</summary>
    public static bool TryCancel(string key)
    {
        lock (Gate)
        {
            if (Operations.TryGetValue(key, out CancellationTokenSource? cts))
            {
                cts.Cancel();
                return true;
            }
        }

        return false;
    }

    /// <summary>登记长操作的后台任务，供 <see cref="CancelAll"/> 等待。</summary>
    /// <summary>在途的切片前检查数（<see cref="BeginPreSliceCheck"/> / <see cref="EndPreSliceCheck"/>，同 <see cref="Gate"/> 锁）。</summary>
    private static int preSliceChecks;

    /// <summary>在途的切片前检查（同 <see cref="Gate"/> 锁）：编辑开始时全部取消（<see cref="CancelPreSliceChecks"/>，D-PERF-010 第 5 期）。</summary>
    private static readonly List<PreSliceCheck> RunningPreSliceChecks = [];

    /// <summary>一次在途的切片前检查：取消令牌，与是否已被编辑取消（同 <see cref="Gate"/> 锁内置位、读取，与登记和注销互斥）。</summary>
    public sealed class PreSliceCheck : IDisposable
    {
        private readonly CancellationTokenSource source = new();

        public CancellationToken Token => source.Token;

        /// <summary>已被编辑取消（<see cref="Gate"/> 锁内读写）。</summary>
        internal bool Preempted { get; set; }

        internal void Cancel()
        {
            try
            {
                source.Cancel();
            }
            catch (ObjectDisposedException)
            {
                // 其间检查已结束并归还：它的结局按注销时的 Preempted 定，取消与否无关。
            }
        }

        /// <summary>由 <see cref="EndPreSliceCheck"/> 调用。</summary>
        public void Dispose() => source.Dispose();
    }

    /// <summary>
    /// 切片前检查开始（读循环上、读会话状态之前调用，与 <see cref="EndPreSliceCheck"/> 成对）；返回的检查在编辑开始时被取消。
    /// 先登记、后读状态：读到的状态若在登记之后被换掉，换入后的通知（<see cref="DocumentSession.EditStarting"/>）必定取消它。
    /// </summary>
    public static PreSliceCheck BeginPreSliceCheck()
    {
        var check = new PreSliceCheck();
        lock (Gate)
        {
            preSliceChecks++;
            RunningPreSliceChecks.Add(check);
        }

        return check;
    }

    /// <summary>切片前检查结束；返回它是否在结束之前被编辑取消（与 <see cref="CancelPreSliceChecks"/> 的置位同锁，不会在读到"未取消"之后才被取消）。</summary>
    public static bool EndPreSliceCheck(PreSliceCheck check)
    {
        bool preempted;
        lock (Gate)
        {
            preSliceChecks--;
            RunningPreSliceChecks.Remove(check);
            preempted = check.Preempted;
            Monitor.PulseAll(Gate);
        }

        check.Dispose();
        return preempted;
    }

    /// <summary>取消全部在途的切片前检查（编辑开始时，经 <see cref="DocumentSession.EditStarting"/>）：被取消的检查回 Busy，应用隔一个静止期对当时的修订重新检查。</summary>
    public static void CancelPreSliceChecks()
    {
        PreSliceCheck[] running;
        lock (Gate)
        {
            if (RunningPreSliceChecks.Count == 0)
            {
                return;
            }

            foreach (PreSliceCheck check in RunningPreSliceChecks)
            {
                check.Preempted = true;
            }

            running = [.. RunningPreSliceChecks];
        }

        // 锁外取消：取消回调同步运行，不在持锁时跑别人的回调。
        foreach (PreSliceCheck check in running)
        {
            check.Cancel();
        }
    }

    /// <summary>
    /// 等在途的切片前检查做完再开始切片（D-PERF-009）：检查不占会话长操作槽，切片受理时可能还有一次检查在后台跑；两者各自导入整个工程、
    /// 同时在同一进程里会把重涂色工程的内存峰值叠加（59965 海龟：检查在 P0 规范化、切片在 P4 涂色分割时 OutOfMemory）。切片开始后到达的检查照旧回 Busy。
    /// 只等不取消，检查结果照常应答；切片取消时停止等待。
    /// </summary>
    public static void WaitPreSliceChecks(CancellationToken cancel)
    {
        lock (Gate)
        {
            while (preSliceChecks > 0)
            {
                cancel.ThrowIfCancellationRequested();
                Monitor.Wait(Gate, 200);
            }
        }
    }

    public static void Track(Task task)
    {
        lock (Gate)
        {
            Running.RemoveAll(t => t.IsCompleted);
            Running.Add(task);
        }
    }

    /// <summary>取消全部在途长操作；<paramref name="wait"/> 时等它们发完结局帧（shutdown、原版退出时用）。</summary>
    public static void CancelAll(bool wait)
    {
        Task[] tasks;
        lock (Gate)
        {
            foreach (CancellationTokenSource cts in Operations.Values)
            {
                cts.Cancel();
            }

            tasks = [.. Running];
        }

        if (wait && tasks.Length > 0)
        {
            try
            {
                Task.WaitAll(tasks, TimeSpan.FromSeconds(30));
            }
            catch (AggregateException)
            {
            }
        }
    }

    /// <summary>
    /// 释放原版留存的切片作业（由 <see cref="FrontWorker"/> 接上）：返回 null 为已释放或本无留存，否则为失败消息。
    /// 会话输入将变（import / configure / clear-model 换入前）时调用：原版在改输入前先释放留存作业
    /// 〔RC2 WorkerHost.TcoJob ReleaseRetainedBeforeInputChange〕，我方自处理这些命令时原版收不到，故代发 <c>tco-job-release</c>（Codex 审出）。
    /// </summary>
    public static Func<string?>? UpstreamRelease { get; set; }

    /// <summary>见 <see cref="UpstreamRelease"/>；失败时调用方回 Busy、不换入。</summary>
    public static string? ReleaseUpstreamJobs() => UpstreamRelease?.Invoke();

    /// <summary>状态命令的忙碌检查：长操作进行中时写 Busy 应答并返回 true。</summary>
    public static bool ReplyIfBusy(WorkerRequest request, WorkerCommandContext context)
    {
        if (!Session.OperationInProgress)
        {
            return false;
        }

        context.Reply(WorkerFrames.Response(request.RequestId, "result", "Busy", BusyMessage));
        return true;
    }

    public static void Reply(WorkerRequest request, WorkerCommandContext context, string errorCode, string? message, Action<Utf8JsonWriter>? data = null) =>
        context.Reply(Result(request, errorCode, message, data));

    /// <summary>
    /// 失败应答不带消息（<c>message: null</c>）：只用于原版此处确实回 null 的情形（取数类接口经 KernelSession.ReadString、orca_copy_mesh 等，
    /// W 第 2 期对比，com-1 11-07 裁定照原版），其余失败仍走 <see cref="Reply"/>（G8）。
    /// </summary>
    public static void ReplyWithoutMessage(WorkerRequest request, WorkerCommandContext context, string errorCode) =>
        context.Reply(WorkerFrames.Response(request.RequestId, "result", errorCode, null));

    /// <summary>result 帧（Success 不带消息；失败时消息不为空，G8）。</summary>
    public static string Result(WorkerRequest request, string errorCode, string? message, Action<Utf8JsonWriter>? data = null) =>
        WorkerFrames.Response(request.RequestId, "result", errorCode, errorCode == SessionOutcome.Success ? null : message ?? "Operation failed.", data);

    /// <summary>
    /// 在与 <see cref="TryCancel"/> 同一把锁内发布长操作的结果（Codex 审出：取消与发布不得两者都生效）。
    /// 操作已被取消时不发布，返回 null；否则返回 <paramref name="publish"/> 的结果。
    /// </summary>
    public static bool? TryPublish(string key, Func<bool> publish)
    {
        ArgumentNullException.ThrowIfNull(publish);
        lock (Gate)
        {
            if (!Operations.TryGetValue(key, out CancellationTokenSource? cts) || cts.IsCancellationRequested)
            {
                return null;
            }

            bool ok = publish();
            Operations.Remove(key);
            cts.Dispose();
            return ok;
        }
    }

    /// <summary>
    /// 应用对路径字段的要求（应用 WorkerHost 的路径检查）：非空白、不超过 32768 个字符、不含 NUL。
    /// </summary>
    public static bool IsValidPath(string? path) =>
        !string.IsNullOrWhiteSpace(path) && path.Length <= 32768 && !path.Contains('\0', StringComparison.Ordinal);

    /// <summary>载荷是否为空对象。</summary>
    public static bool IsEmptyObject(JsonElement payload)
    {
        if (payload.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        using JsonElement.ObjectEnumerator e = payload.EnumerateObject();
        return !e.MoveNext();
    }
}
