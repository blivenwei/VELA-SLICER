using System;
using System.Collections.Generic;
using System.Globalization;
using System.Text.Json;

namespace SlicerNet.Core.Pipeline;

/// <summary>尺寸校准套用表：读与核对不产生用法错误或输入错误，任何一条不合整张表不用（<see cref="Problem"/>，回报 <c>table-invalid</c>），切片照不带表进行；越限的格只作废这一格。形状核对（<see
/// cref="ShapeProblem"/>）Worker 与 CLI 共用；耗材号、头号的上界要等 P1 读出配置后再查（<see cref="CountProblem"/>）。</summary>
public sealed class DimensionCalibrationTable
{
    /// <summary>表的格式名。</summary>
    public const string Schema = "u1.dimcal.apply/1";

    public const int WorkerMaxBytes = 4 * 1024 * 1024;

    /// <summary>CLI 读到的文件上限（容下工程模式改号后的重写；直接用命令行时即以它为限）。</summary>
    public const int CliMaxBytes = 8 * 1024 * 1024;

    /// <summary>物体级三项补偿键（写入次序）。</summary>
    public static readonly string[] CompensationKeys = ["xy_contour_compensation", "xy_hole_compensation", "elefant_foot_compensation"];

    internal const double ShrinkMin = 95, ShrinkMax = 105, CompensationLimit = 0.5264, Tolerance = 1e-9;

    private DimensionCalibrationTable(string? problem, IReadOnlyList<DimensionCalibrationObject> objects)
    {
        Problem = problem;
        Objects = objects;
    }

    public string? Problem { get; }

    /// <summary>表里的物体，按表中次序（<see cref="Problem"/> 非 null 时为空）。</summary>
    public IReadOnlyList<DimensionCalibrationObject> Objects { get; }

    /// <summary>整张不用的表。</summary>
    public static DimensionCalibrationTable Invalid(string problem) => new(problem ?? throw new ArgumentNullException(nameof(problem)), []);

    public static byte[] TooLargeMarker() => System.Text.Encoding.UTF8.GetBytes("{\"invalid\":\"too-large\",\"schema\":\"" + Schema + "\"}");

    /// <summary>CLI 读表（<c>--dimension-calibration</c> 的文件字节）：大小、JSON、形状与数值核对。</summary>
    public static DimensionCalibrationTable Read(byte[] bytes)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length > CliMaxBytes)
        {
            return Invalid("too-large");
        }

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(bytes);
        }
        catch (JsonException)
        {
            return Invalid("not-json");
        }

        using (doc)
        {
            if (ShapeProblem(doc.RootElement) is { } problem)
            {
                return Invalid(problem);
            }

            var objects = new List<DimensionCalibrationObject>();
            foreach (JsonElement o in doc.RootElement.GetProperty("objects").EnumerateArray())
            {
                var entries = new List<DimensionCalibrationEntry>();
                foreach (JsonElement e in o.GetProperty("entries").EnumerateArray())
                {
                    entries.Add(new DimensionCalibrationEntry(
                        e.GetProperty("filament").GetInt32(), e.GetProperty("head").GetInt32(), e.GetProperty("source").GetString()!,
                        Number(e, "filament_shrink")!.Value, Number(e, "xy_contour_compensation")!.Value, Number(e, "xy_hole_compensation")!.Value, Number(e, "elefant_foot_compensation")!.Value));
                }

                objects.Add(new DimensionCalibrationObject(o.GetProperty("object").GetInt32(), entries));
            }

            return new DimensionCalibrationTable(null, objects);
        }
    }

    /// <summary>形状核对（不含耗材号、头号的上界）：根为对象；带 <c>invalid</c> 成员即作废；<c>schema</c> 为 <see cref="Schema"/>；<c>objects</c>、<c>entries</c>
    /// 的成员与取值范围见实现；四项为能读成有限 double 的字符串。返回第一条不合的原因（短码），合格时 null。</summary>
    public static string? ShapeProblem(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
        {
            return "not-object";
        }

        if (root.TryGetProperty("invalid", out JsonElement invalid))
        {
            return invalid.ValueKind == JsonValueKind.String && invalid.GetString() is { Length: > 0 } why ? why : "invalid";
        }

        if (!root.TryGetProperty("schema", out JsonElement schema) || schema.ValueKind != JsonValueKind.String || schema.GetString() != Schema)
        {
            return "schema";
        }

        if (!root.TryGetProperty("objects", out JsonElement objects) || objects.ValueKind != JsonValueKind.Array)
        {
            return "objects";
        }

        var seen = new HashSet<int>();
        foreach (JsonElement o in objects.EnumerateArray())
        {
            if (o.ValueKind != JsonValueKind.Object)
            {
                return "objects";
            }

            if (!o.TryGetProperty("object", out JsonElement number) || number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out int index) || index < 0)
            {
                return "object";
            }

            if (!seen.Add(index))
            {
                return "duplicate-object";
            }

            if (!o.TryGetProperty("entries", out JsonElement entries) || entries.ValueKind != JsonValueKind.Array)
            {
                return "entries";
            }

            var cells = new HashSet<(int, int)>();
            foreach (JsonElement e in entries.EnumerateArray())
            {
                if (e.ValueKind != JsonValueKind.Object)
                {
                    return "entries";
                }

                if (!PositiveInt(e, "filament", out int filament))
                {
                    return "filament";
                }

                if (!PositiveInt(e, "head", out int head))
                {
                    return "head";
                }

                if (!cells.Add((filament, head)))
                {
                    return "duplicate-entry";
                }

                if (!e.TryGetProperty("source", out JsonElement source) || source.ValueKind != JsonValueKind.String || source.GetString() is not ("model" or "combo-head" or "combo"))
                {
                    return "source";
                }

                foreach (string key in (string[])["filament_shrink", .. CompensationKeys])
                {
                    if (Number(e, key) is null)
                    {
                        return "value";
                    }
                }
            }
        }

        return null;
    }

    internal string? CountProblem(int filaments, int heads)
    {
        foreach (DimensionCalibrationObject o in Objects)
        {
            foreach (DimensionCalibrationEntry e in o.Entries)
            {
                if (e.Filament > filaments)
                {
                    return "filament";
                }

                if (e.Head > heads)
                {
                    return "head";
                }
            }
        }

        return null;
    }

    private static bool PositiveInt(JsonElement e, string name, out int value)
    {
        value = 0;
        return e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.Number && v.TryGetInt32(out value) && value >= 1;
    }

    private static double? Number(JsonElement e, string name) =>
        e.TryGetProperty(name, out JsonElement v) && v.ValueKind == JsonValueKind.String
        && double.TryParse(v.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out double x) && double.IsFinite(x) ? x : null;
}

public sealed record DimensionCalibrationObject(int Index, IReadOnlyList<DimensionCalibrationEntry> Entries);

/// <summary>一格：1 起的耗材号与头号、来源、四项未取整值（<c>filament_shrink</c> 为 %）。</summary>
public sealed record DimensionCalibrationEntry(int Filament, int Head, string Source, double FilamentShrink, double XyContour, double XyHole, double ElefantFoot)
{
    public bool InRange =>
        FilamentShrink >= DimensionCalibrationTable.ShrinkMin - DimensionCalibrationTable.Tolerance && FilamentShrink <= DimensionCalibrationTable.ShrinkMax + DimensionCalibrationTable.Tolerance
        && Math.Abs(XyContour) <= DimensionCalibrationTable.CompensationLimit + DimensionCalibrationTable.Tolerance
        && Math.Abs(XyHole) <= DimensionCalibrationTable.CompensationLimit + DimensionCalibrationTable.Tolerance
        && ElefantFoot >= -DimensionCalibrationTable.Tolerance && ElefantFoot <= DimensionCalibrationTable.CompensationLimit + DimensionCalibrationTable.Tolerance;
}
