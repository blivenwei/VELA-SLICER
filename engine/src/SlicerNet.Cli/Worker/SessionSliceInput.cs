using System;
using System.IO;
using System.Text.Json;
using System.Threading;
using SlicerNet.Core.Session;

namespace SlicerNet.Cli.Worker;

/// <summary>
/// 文档会话开时，受理的 slice 以请求自带的输入取代会话状态（原版同样以切片 context 取代会话）：
/// 按会话的构造路径（import → configure → object-config 重放）建出状态，CAS 换入。
/// 总是重新导入：源文件相同不足以说明会话未改（变换、对象设置），只看哈希复用会留下请求里没有的编辑。
/// 对象、零件、副本、贴花的编号不因此换新：同一份文件取回本会话给过的编号，照原版切片不换 ID（D-SES-001 第 10 节）。
/// 已知差异：本步不把所建状态经 <c>Derive</c> 交管线，管线仍由 CLI 按请求重新读入（结果相同的同一份输入）；
/// <c>restrictPlate</c> 时会话保留全部盘（原版只留该盘，应用在下次编辑时本就整件重导）；<c>tco</c> 覆盖不写入会话配置；
/// 导入或对象设置被拒时会话不变，切片照常由作业判定。
/// 请求的配置叠到重新导入的状态上被拒时（项数不合等），照原版回该拒绝（原版新建 context、<c>ImportModel</c> 后
/// <c>SetConfiguration(slice.ConfigurationJson)</c>，与 <c>configure</c> 同一套判定；例：工程 3MF 导入后的 configuration 直接切片，
/// 原版回 ConfigurationInvalid "filament_volume_map: 1 values given; expected 4 (one per filament slot)"），由调用方经 <c>refused</c> 取得。
/// </summary>
internal static class SessionSliceInput
{
    /// <summary>
    /// 读入模型字节一次，建出并换入。须在持有会话长操作槽时调用（其间状态命令回 Busy，CAS 不会被抢）。
    /// 返回读入的字节（作业用同一份出件；读不了时 null，作业照常自己读并判定）。是否换入不影响返回。
    /// </summary>
    public static byte[]? Adopt(WorkerRequest request, string stage, CancellationToken cancel, out ConfigPatchResult? refused) => Adopt(request, stage, cancel, out refused, out _);

    /// <summary>同上；<paramref name="refused"/> 为请求的配置被拒时的拒绝结果（会话不变），<paramref name="adopted"/> 为换入成功的状态（未换入为 null）。</summary>
    public static byte[]? Adopt(WorkerRequest request, string stage, CancellationToken cancel, out ConfigPatchResult? refused, out DocumentState? adopted)
    {
        refused = null;
        adopted = null;
        string? inputPath = request.PayloadString("inputPath");
        if (inputPath is null)
        {
            return null;
        }

        byte[] bytes;
        try
        {
            bytes = File.ReadAllBytes(inputPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }

        (refused, adopted) = Build(request, inputPath, bytes, stage, cancel);
        return bytes;
    }

    /// <summary>两份配置所选的打印机、工艺与各槽耗材预设相同（值逐字相同，缺都缺）。</summary>
    internal static bool SameSelection(SessionConfig a, SessionConfig b)
    {
        foreach (string key in (string[])["printer_settings_id", "print_settings_id", "filament_settings_id"])
        {
            bool hasA = a.TryGet(key, out string va), hasB = b.TryGet(key, out string vb);
            if (hasA != hasB || !string.Equals(va, vb, StringComparison.Ordinal))
            {
                return false;
            }
        }

        return true;
    }

    /// <summary>建出并换入：请求的配置被拒时返回拒绝结果（会话不变）；换入成功时返回换入的状态；其余情形两者皆为 null。</summary>
    private static (ConfigPatchResult? Refused, DocumentState? Adopted) Build(WorkerRequest request, string inputPath, byte[] bytes, string stage, CancellationToken cancel)
    {
        byte[]? configBytes = WorkerSliceJob.ConfigBytes(request);
        if (configBytes is null)
        {
            return (null, null);
        }

        // 导入读这份字节的暂存副本；源文件记回请求的路径（写出器据此拷贝未认领条目、核对源未变）。
        // 副本放在单独子目录、保留原文件名：STL 等以文件名作对象与部件名。
        string dir = Path.Combine(stage, "session");
        Directory.CreateDirectory(dir);
        string copy = Path.Combine(dir, Path.GetFileName(inputPath));
        File.WriteAllBytes(copy, bytes);

        DocumentSession session = DocumentSessionHost.Session;
        DocumentState cur = session.Current;
        DocumentState next;
        DocumentNumbers? numbers;
        try
        {
            using var config = JsonDocument.Parse(configBytes);
            if (config.RootElement.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            // 只含几何的文件按导入前的配置摆放（床形）：先套请求的配置，摆放才不受会话旧配置影响；
            // 带设置的文件由导入换成文件配置，之后再套一次请求的配置。
            ConfigPatchResult pre = SessionConfig.ApplyPatch(cur.Config, config.RootElement);
            DocumentState basis = pre.Config is null ? cur : cur with { Config = pre.Config };
            SessionOutcome imported = DocumentImport.Run(basis, new ImportRequest(copy, -1) { NumbersOf = sha => DocumentSessionHost.NumbersOf(inputPath, sha) }, cancel);
            if (!imported.Succeeded)
            {
                return (null, null);
            }

            next = imported.State!;
            numbers = imported.Numbers;
            if (next.Source is { } source)
            {
                next = next with { Source = source with { Path = Path.GetFullPath(inputPath) } };
            }

            ConfigPatchResult patched = SessionConfig.ApplyPatch(next.Config, config.RootElement);
            if (patched.Config is null)
            {
                return (patched, null);
            }

            next = next with { Config = patched.Config };

            // 预设选择照留：应用随切片给的配置是会话组合后的配置，选择没变；导入把它清空（DocumentImport 非仅几何），
            // 之后模型模式保存（model-project-save 只认会话的选择）就回 "Select printer, process and filament presets before saving a project"。
            // 原版保存在新上下文上重放文档，切片不影响保存。只在请求的配置仍是所选的
            // 打印机、工艺与各槽耗材（同名同槽数）时留；否则选择与配置不符，照旧清空。
            if (next.Presets is null && cur.Presets is not null && SameSelection(cur.Config, next.Config))
            {
                next = next with { Presets = cur.Presets };
            }
        }
        catch (JsonException)
        {
            return (null, null);
        }

        // 形状不合的 objectConfigs 由作业交原版判定；会话不换入。
        if (request.HasPayload("objectConfigs", out JsonElement edits) && edits.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            if (edits.ValueKind != JsonValueKind.Array)
            {
                return (null, null);
            }

            foreach (JsonElement e in edits.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object
                    || !e.TryGetProperty("objectIndex", out JsonElement o) || o.ValueKind != JsonValueKind.Number || !o.TryGetInt32(out int objectIndex)
                    || !e.TryGetProperty("config", out JsonElement c) || c.ValueKind != JsonValueKind.Object)
                {
                    return (null, null);
                }

                int volumeIndex = -1;
                if (e.TryGetProperty("volumeIndex", out JsonElement v) && (v.ValueKind != JsonValueKind.Number || !v.TryGetInt32(out volumeIndex)))
                {
                    return (null, null);
                }

                SessionOutcome applied = ObjectConfigEdit.Apply(next, objectIndex, volumeIndex, c);
                if (!applied.Succeeded)
                {
                    return (null, null);
                }

                next = applied.State!;
            }
        }

        // 涂色：原版切片新建 context、导入、写配置之后整模型替换涂色（RC2 WorkerHost slice → ImportPaint），会话随之带着这份涂色。
        // 此处同样换入，否则切片后会话没有涂色而应用以为已同步：擦料塔占位、切片前检查、之后的笔刷都看不到涂过的耗材（D-TWC-010 §7）。
        // 涂色文件被拒时会话不换入，切片由作业照常判定。
        if (request.HasPayload("paintPath", out JsonElement paint) && paint.ValueKind is not (JsonValueKind.Null or JsonValueKind.Undefined))
        {
            string? paintPath = paint.ValueKind == JsonValueKind.String ? paint.GetString() : null;
            if (!DocumentSessionHost.IsValidPath(paintPath) || !Path.IsPathFullyQualified(paintPath!))
            {
                return (null, null);
            }

            // 涂色的物体下标与作业同一空间才换入（WorkerSliceJob：会话写的输入或带 restrictPlate 时按整模型下标，
            // 否则只导入所选盘、按盘内下标）。只有一块盘时两者相同；其余情形会话不换入，切片由作业照常判定。
            if (!request.HasPayload("restrictPlate", out JsonElement restrict) || restrict.ValueKind == JsonValueKind.Null)
            {
                if (next.Plates.Length > 1 && !DocumentSessionHost.IsOwnedFile(inputPath, bytes))
                {
                    return (null, null);
                }
            }

            try
            {
                using JsonDocument json = PaintEdit.Read(Path.GetFullPath(paintPath!));
                next = PaintEdit.Import(next, json.RootElement, MixedFilamentEdit.MaterialCount(next.MixConfig));
            }
            catch (Exception e) when (e is PaintException or MixedFilamentException or IOException or UnauthorizedAccessException or JsonException)
            {
                return (null, null);
            }
        }

        cancel.ThrowIfCancellationRequested();
        if (!session.TryCommit(cur.Revision, next, out DocumentState committed))
        {
            return (null, null);
        }

        DocumentSessionHost.RememberNumbers(committed.Source, numbers);
        return (null, committed);
    }
}
