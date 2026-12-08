using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Text.Json;

namespace SlicerNet.Core.Session;

/// <summary>layer-height-model（S-WRK-001）：可变层高工具，在一个对象上生成自适应层高曲线（可再平滑）或清除曲线。只建候选，不发布。对象须在场景中、所在盘未锁、恰有一个实例；曲线逐值核对后才换入。行为照原版〔RC2
/// model_layer_tools.inc〕。</summary>
public static class LayerHeightEdit
{
    private const double Epsilon = 1e-4;

    private static readonly string[] Fields = ["object", "quality", "smoothing", "reset", "ownedPath"];

    /// <summary>
    /// 检查载荷形状（原版 Worker 的检查：不合时回无消息的 InvalidArgument，此处 <paramref name="ownedPath"/> 为 null、返回 false）；
    /// 合格时给出请求各值与规范化后的 owned 路径。
    /// </summary>
    public static bool TryParse(JsonElement payload, out int objectIndex, out double quality, out int smoothing, out bool reset, out string? ownedPath)
    {
        objectIndex = 0;
        quality = 0;
        smoothing = 0;
        reset = false;
        ownedPath = null;
        if (!ExactFields(payload)
            || payload.GetProperty("object") is not { ValueKind: JsonValueKind.Number } o || !o.TryGetInt32(out objectIndex) || objectIndex < 0
            || payload.GetProperty("quality") is not { ValueKind: JsonValueKind.Number } q || !q.TryGetDouble(out quality) || !double.IsFinite(quality) || quality is < 0 or > 1
            || payload.GetProperty("smoothing") is not { ValueKind: JsonValueKind.Number } s || !s.TryGetInt32(out smoothing) || smoothing is < 0 or > 10
            || payload.GetProperty("reset") is not { ValueKind: JsonValueKind.True or JsonValueKind.False } r
            || payload.GetProperty("ownedPath") is not { ValueKind: JsonValueKind.String } p)
        {
            return false;
        }

        reset = r.ValueKind == JsonValueKind.True;
        string? text = p.GetString();
        if (string.IsNullOrWhiteSpace(text) || text.Length > 32768 || text.Contains('\0', StringComparison.Ordinal) || !Path.IsPathFullyQualified(text)
            || !string.Equals(Path.GetExtension(text), ".3mf", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        ownedPath = text;
        return true;
    }

    /// <summary>
    /// owned 路径须为新文件且父目录存在（原版 Worker：否则回 "Layer-height output requires a new owned file."）。返回规范化路径或 null。
    /// </summary>
    public static string? NewOwnedPath(string path)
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

        return File.Exists(full) || Directory.Exists(full) || !Directory.Exists(Path.GetDirectoryName(full)) ? null : full;
    }

    /// <summary>原版 Worker 对 owned 路径不合的回复文本。</summary>
    public const string OwnedMessage = "Layer-height output requires a new owned file.";

    /// <summary>在 <paramref name="current"/> 上应用请求，返回候选状态；失败为 InvalidArgument 与原版的固定文本〔model_layer_tools.inc〕。</summary>
    public static SessionOutcome Apply(DocumentState current, int objectIndex, double quality, int smoothing, bool reset)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (objectIndex >= current.Objects.Length)
        {
            return Invalid("Unknown object");
        }

        PlateLayout? layout = PlateLayout.TryCreate(current.Config, current.Plates.Length);
        foreach (int? plate in InstanceTransformEdit.Membership(current.Objects, layout)[objectIndex])
        {
            if (InstanceTransformEdit.IsLocked(current, layout, plate))
            {
                return Invalid(InstanceTransformEdit.LockedPlateMessage);
            }
        }

        if (Profile(current.Config, current.Objects[objectIndex], quality, smoothing, reset, out DocumentObject? edited) is { } error)
        {
            return Invalid(error);
        }

        return SessionOutcome.Ok(current with { Objects = current.Objects.SetItem(objectIndex, edited!) });
    }

    /// <summary>原版 <c>bridge_apply_layer_profile</c>（模型模式与工程模式共用）：单实例检查、复位或按 <paramref name="cfg"/> 生成并核对曲线。成功时 null，
    /// <paramref name="edited"/> 为改好的对象；否则返回原版的错误文本。</summary>
    internal static string? Profile(SessionConfig cfg, DocumentObject obj, double quality, int smoothing, bool reset, out DocumentObject? edited)
    {
        edited = null;
        if (obj.Instances.Length != 1)
        {
            return "Variable layer height requires one whole object with a single instance";
        }

        ImmutableArray<double> profile;
        if (reset)
        {
            profile = [];
        }
        else
        {
            if (Generate(cfg, obj, (float)quality, (uint)smoothing, out List<double>? generated) is { } error)
            {
                return error;
            }

            profile = [.. generated!];
        }

        edited = obj with { LayerHeightProfile = profile };
        return null;
    }

    /// <summary>生成并核对曲线〔model_layer_tools.inc〕；不合时返回原版的错误文本。</summary>
    private static string? Generate(SessionConfig cfg, DocumentObject obj, float quality, uint smoothing, out List<double>? profile)
    {
        profile = null;
        double? maxZ = AdaptiveLayerHeight.MaxZ(obj);
        if (maxZ is not double top || !double.IsFinite(top) || top <= 0 || top > float.MaxValue)
        {
            return "Invalid transformed object height";
        }

        AdaptiveSlicingParams sp = AdaptiveLayerHeight.Parameters(cfg, obj, top);
        double height = sp.ObjectHeight;
        if (!double.IsFinite(height) || height <= 0 || !double.IsFinite(sp.MinLayerHeight) || !double.IsFinite(sp.MaxLayerHeight)
            || sp.MinLayerHeight <= 0 || sp.MaxLayerHeight < sp.MinLayerHeight)
        {
            return "Invalid object height or nozzle layer-height limits";
        }

        List<double> p = AdaptiveLayerHeight.Adaptive(sp, obj, quality);
        if (p.Count > AdaptiveLayerHeight.MaxProfileValues)
        {
            return "Generated layer-height profile exceeds its budget";
        }

        if (smoothing > 0)
        {
            p = AdaptiveLayerHeight.Smooth(p, sp, smoothing, keepMin: false);
        }

        if (p.Count < 4 || p.Count % 2 != 0 || p.Count > AdaptiveLayerHeight.MaxProfileValues)
        {
            return "Generated layer-height profile exceeds its budget";
        }

        for (int i = 0; i < p.Count; i += 2)
        {
            if (!double.IsFinite(p[i]) || !double.IsFinite(p[i + 1]) || p[i] < 0 || p[i] > height + Epsilon || (i > 0 && p[i] < p[i - 2])
                || p[i + 1] < sp.MinLayerHeight - Epsilon || p[i + 1] > sp.MaxLayerHeight + Epsilon)
            {
                return "Generated layer height is outside object/nozzle limits";
            }
        }

        profile = p;
        return null;
    }

    private static SessionOutcome Invalid(string message) => SessionOutcome.Fail("InvalidArgument", message);

    /// <summary>原版 ModelCutProtocol.ExactFields：恰为这五键、各一次。</summary>
    private static bool ExactFields(JsonElement value)
    {
        if (value.ValueKind != JsonValueKind.Object)
        {
            return false;
        }

        var seen = new SortedSet<string>(StringComparer.Ordinal);
        foreach (JsonProperty p in value.EnumerateObject())
        {
            if (Array.IndexOf(Fields, p.Name) < 0 || !seen.Add(p.Name))
            {
                return false;
            }
        }

        return seen.Count == Fields.Length;
    }
}
