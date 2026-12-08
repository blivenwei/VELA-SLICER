using System;
using System.Collections.Generic;
using System.Text.Json;

namespace SlicerNet.Core.Machine;

/// <summary>一份机型档案中选档与本键用到的部分：层级、适用机型、<c>wipe_tower.supported_types</c>。<c>tco.calibration/1</c> 只能作为 U1 档案的覆盖层。</summary>
public sealed record MachineProfileLayer(bool IsBase, IReadOnlyList<string> PrinterModels, WipeTowerTypes WipeTower)
{
    /// <summary>
    /// <c>toolchange.dock_zone_y_min_mm</c>（热床坐标 nm）：停靠区界线，挤出路径的 Y 不得超过它。未声明为 null（依赖它的功能按
    /// <c>MACHINE_PROFILE_MISSING</c> 判不支持）。下发的标定表没有此值，只有内置档案给出。
    /// </summary>
    public long? DockZoneYMinNm { get; init; }

    /// <summary>固件加速度上限 <c>kinematics.max_accel</c>（mm/s²，【安全】取小）。null = 档案未给出：写出侧只按预设封顶并发 W-MCH-001。</summary>
    public int? MaxAccel { get; init; }

    /// <summary>适用性：<c>applies_to.printer_model</c> 与配置块机型精确匹配。机型未知（null）时不适用。</summary>
    public bool AppliesTo(string? printerModel)
    {
        if (printerModel is null)
        {
            return false;
        }

        foreach (string m in PrinterModels)
        {
            if (string.Equals(m, printerModel, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    /// <summary>
    /// 读一份显式下发的档案（JSON）。读不出、<c>schema</c> 不认识、<c>layer</c> 不是 base / override 时，按"无效的覆盖层"返回
    /// （fail-closed：不能成为基准层，<c>wipe_tower</c> 按无效处理，见 <see cref="MachineWipeTower.Effective"/>）。
    /// </summary>
    public static MachineProfileLayer Parse(ReadOnlySpan<byte> json)
    {
        var invalid = new MachineProfileLayer(false, [], WipeTowerTypes.Invalid);
        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json.ToArray());
        }
        catch (JsonException)
        {
            return invalid;
        }

        using (doc)
        {
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return invalid;
            }

            string? schema = root.TryGetProperty("schema", out JsonElement s) && s.ValueKind == JsonValueKind.String ? s.GetString() : null;
            if (string.Equals(schema, "tco.calibration/1", StringComparison.Ordinal))
            {
                // /1 只能作 U1 的覆盖层；原件没有 wipe_tower 块：按未声明。
                return new MachineProfileLayer(false, [], WipeTowerTypes.NotDeclared);
            }

            if (!string.Equals(schema, "tco.calibration/2", StringComparison.Ordinal))
            {
                return invalid;
            }

            string? layer = root.TryGetProperty("layer", out JsonElement l) && l.ValueKind == JsonValueKind.String ? l.GetString() : null;
            bool isBase = string.Equals(layer, "base", StringComparison.Ordinal);
            if (!isBase && !string.Equals(layer, "override", StringComparison.Ordinal))
            {
                return invalid;
            }

            var models = new List<string>();
            if (root.TryGetProperty("applies_to", out JsonElement a) && a.ValueKind == JsonValueKind.Object
                && a.TryGetProperty("printer_model", out JsonElement pm) && pm.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement e in pm.EnumerateArray())
                {
                    if (e.ValueKind == JsonValueKind.String && e.GetString() is { } m)
                    {
                        models.Add(m);
                    }
                }
            }

            return new MachineProfileLayer(isBase, models, MachineWipeTower.Read(root));
        }
    }
}

/// <summary>选档中与 <c>wipe_tower.supported_types</c> 有关的部分，以及 P1 的特征 <c>machine_declares_wipe_tower_type1</c>。</summary>
public static class MachineProfileSelection
{
    /// <summary>U1 的配置块机型标识（内置 U1 档案的 <c>applies_to.printer_model</c>）。</summary>
    public const string U1PrinterModel = "Snapmaker U1";

    /// <summary>内置 U1 档案：不声明 <c>wipe_tower.supported_types</c>。</summary>
    public static MachineProfileLayer BuiltinU1 { get; } = new(true, [U1PrinterModel], WipeTowerTypes.NotDeclared) { DockZoneYMinNm = U1DockZoneYMinNm, MaxAccel = U1MaxAccel };

    /// <summary>U1 的停靠区界线 271 mm（与 <c>build.printable_area</c> 的 Y 上界重合，厂家预设；停靠座在 Y 332.2）。</summary>
    public const long U1DockZoneYMinNm = 271_000_000;

    /// <summary>U1 的固件加速度上限 20 000 mm/s²。</summary>
    public const int U1MaxAccel = 20_000;

    public static IReadOnlyList<MachineProfileLayer> Builtin { get; } = [BuiltinU1];

    /// <summary>
    /// 生效的类型集合：显式下发的基准层优先，否则按机型匹配内置档案；基准层不适用或没有基准层（只有覆盖层也算）即没有档案，返回 null。
    /// 显式下发的覆盖层叠加在匹配到的内置档案上。
    /// </summary>
    public static IReadOnlyList<string>? EffectiveWipeTowerTypes(string? printerModel, MachineProfileLayer? explicitLayer)
    {
        MachineProfileLayer? baseLayer = explicitLayer is { IsBase: true } ? explicitLayer : Match(printerModel);
        MachineProfileLayer? overrideLayer = explicitLayer is { IsBase: false } ? explicitLayer : null;
        if (baseLayer is null || !baseLayer.AppliesTo(printerModel))
        {
            return null;
        }

        return MachineWipeTower.Effective(baseLayer.WipeTower, overrideLayer?.WipeTower);
    }

    /// <summary>
    /// P1 生产路径的特征 <c>machine_declares_wipe_tower_type1</c>。给出了 <c>--machine-calibration</c> 时该文件不读（<c>CALIBRATION_FILE_UNSUPPORTED</c>），
    /// 特征为假（fail-closed：不读入的文件不能声明支持）；否则按机型匹配内置档案（U1 不声明）。
    /// </summary>
    public static bool DeclaresWipeTowerType1ForJob(string? printerModel, byte[]? machineCalibration) =>
        machineCalibration is null && MachineWipeTower.DeclaresType1(EffectiveWipeTowerTypes(printerModel, null));

    /// <summary>
    /// 作业生效档案的 <c>toolchange.dock_zone_y_min_mm</c>（nm）：给出了 <c>--machine-calibration</c> 时该文件不读，按缺失（null）；
    /// 否则按机型匹配内置档案，匹配不到按缺失。缺失时依赖它的功能判 <c>MACHINE_PROFILE_MISSING</c>。
    /// </summary>
    public static long? DockZoneYMinNmForJob(string? printerModel, byte[]? machineCalibration) =>
        machineCalibration is null && Match(printerModel) is { } p && p.AppliesTo(printerModel) ? p.DockZoneYMinNm : null;

    /// <summary>本作业的固件加速度上限 K_a：取法同 <see cref="DockZoneYMinNmForJob"/>。为 null 时写出侧只按预设封顶（W-MCH-001）。</summary>
    public static int? MaxAccelForJob(string? printerModel, byte[]? machineCalibration) =>
        machineCalibration is null && Match(printerModel) is { } p && p.AppliesTo(printerModel) ? p.MaxAccel : null;

    private static MachineProfileLayer? Match(string? printerModel)
    {
        foreach (MachineProfileLayer p in Builtin)
        {
            if (p.AppliesTo(printerModel))
            {
                return p;
            }
        }

        return null;
    }
}
