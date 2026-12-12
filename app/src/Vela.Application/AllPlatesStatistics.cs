using System.Collections.Immutable;
using System.Globalization;
using System.Text;
using Vela.Contracts;
namespace Vela.Application;

public sealed record FilamentQuantity(double Meters, double Grams);
public sealed record AllPlatesFilament(int Index, string Color, double UsedMeters, double UsedGrams, double Cost)
{
    public FilamentQuantity? Model { get; init; }
    public FilamentQuantity? Support { get; init; }
    public FilamentQuantity? Tower { get; init; }
}
public sealed record AllPlatesPlate(int Index, string Name, double Seconds, double Grams);

/// <summary>Statistics of all plates: per filament the used length and weight summed over the plates, the total time and cost. Total
/// usage comes from the independent filament used [mm]/[g] footer (flushed material included), not from summing the displayed
/// categories; older files keep unknown categories.</summary>
public sealed record AllPlatesStatistics(ImmutableArray<AllPlatesFilament> Filaments, ImmutableArray<AllPlatesPlate> Plates,
    double TotalSeconds, double TotalCost, int SlicedPlates, int NonEmptyPlates)
{
    public const int TailBytes = 2 * 1024 * 1024;
    public ImmutableDictionary<int, FilamentQuantity?> RoleUsage { get; init; } = ImmutableDictionary<int, FilamentQuantity?>.Empty;
    public double? PreparationSeconds { get; init; }
    public long? FilamentChanges { get; init; }
    public long? ToolChanges { get; init; }

    public static AllPlatesStatistics From(IReadOnlyList<PlateResultView> plates)
    {
        ArgumentNullException.ThrowIfNull(plates);
        var meters = new SortedDictionary<int, double>(); var grams = new SortedDictionary<int, double>(); var costs = new SortedDictionary<int, double>();
        var colors = new Dictionary<int, string>();
        var model = new Dictionary<int, FilamentQuantity?>();
        var support = new Dictionary<int, FilamentQuantity?>();
        var tower = new Dictionary<int, FilamentQuantity?>();
        var roles = new Dictionary<int, FilamentQuantity?>();
        double? preparation = 0;
        long? changes = 0;
        long? toolChanges = 0;
        var rows = ImmutableArray.CreateBuilder<AllPlatesPlate>();
        double seconds = 0, cost = 0;
        foreach (var view in plates)
        {
            if (view.Slice is not { } slice) continue;
            var footer = ReadFooter(slice.GcodePath);
            // No engine writes the preview footer keys, so usage comes from the slice's preview records (footer keys, when present, still win).
            var usage = PreviewUsage.Read(slice.Preview.Path);
            var diameters = List(footer, "filament_diameter"); var densities = List(footer, "filament_density");
            FilamentQuantity Convert(int filament, double mm)
            {
                var d = filament < diameters.Length && diameters[filament] > 0 ? diameters[filament] : 1.75;
                var rho = filament < densities.Length ? densities[filament] : 0;
                return new(mm / 1000, mm * Math.PI * d * d / 4 * rho / 1000);
            }
            void Category(Dictionary<int, FilamentQuantity?> sums, int index, string category, IReadOnlyDictionary<int, double>? derived)
            {
                if (List(footer, "filament " + category + " used [mm]").Length > 0 || derived is null) { AddCategory(sums, index, footer, category); return; }
                // A filament without amounts in a category shows 0 there.
                Merge(sums, index, Convert(index, derived.GetValueOrDefault(index)));
            }
            double? prepareValue = footer.TryGetValue("preview prepare time [s]", out var prepare)
                && double.TryParse(prepare, NumberStyles.Float, CultureInfo.InvariantCulture, out var preparationValue)
                && double.IsFinite(preparationValue) && preparationValue >= 0 ? preparationValue : usage?.PrepareSeconds;
            preparation = preparation is not null && prepareValue is { } p ? preparation + p : null;
            long? changeValue = footer.TryGetValue("preview filament changes", out var change)
                && long.TryParse(change, NumberStyles.Integer, CultureInfo.InvariantCulture, out var count) && count >= 0 ? count : usage?.FilamentChanges;
            changes = changes is not null && changeValue is { } cv ? changes + cv : null;
            toolChanges = toolChanges is not null && usage is not null ? toolChanges + usage.ToolChanges : null;
            for(var role = 0; role < 20; role++)
            {
                if (List(footer, "filament role " + role + " used [mm]").Length > 0 || usage is null) { AddCategory(roles, role, footer, "role"); continue; }
                var sum = usage.RoleMm.Where(kv => kv.Key.Role == role).Select(kv => Convert(kv.Key.Filament, kv.Value))
                    .Aggregate<FilamentQuantity, FilamentQuantity?>(null, (a, b) => a is null ? b : new(a.Meters + b.Meters, a.Grams + b.Grams));
                Merge(roles, role, sum);
            }
            var time = double.IsFinite(slice.Preview.Info.NormalTimeSeconds) && slice.Preview.Info.NormalTimeSeconds > 0 ? slice.Preview.Info.NormalTimeSeconds : 0;
            seconds += time;
            var mm = List(footer, "filament used [mm]"); var g = List(footer, "filament used [g]"); var c = List(footer, "filament cost");
            var palette = footer.TryGetValue("filament_colour", out var colour) ? colour.Split(';').Select(x => FilamentSlots.Rgb(x) ?? x.Trim()).ToArray() : [];
            for (var i = 0; i < Math.Max(mm.Length, g.Length); i++)
            {
                var m = i < mm.Length ? mm[i] / 1000 : 0; var w = i < g.Length ? g[i] : 0;
                if (m <= 0 && w <= 0) continue;
                meters[i] = meters.GetValueOrDefault(i) + m; grams[i] = grams.GetValueOrDefault(i) + w;
                costs[i] = costs.GetValueOrDefault(i) + (i < c.Length ? c[i] : 0);
                Category(model, i, "model", usage?.ModelMm);
                Category(support, i, "support", usage?.SupportMm);
                Category(tower, i, "tower", usage?.TowerMm);
                if (i < palette.Length && !colors.ContainsKey(i)) colors[i] = palette[i];
            }
            cost += footer.TryGetValue("total filament cost", out var total) ? Number(total) : c.Sum();
            rows.Add(new(view.Plate.Index, view.Plate.Name, time, g.Sum()));
        }
        var filaments = meters.Keys.Select(i => new AllPlatesFilament(i, colors.GetValueOrDefault(i, ""), meters[i], grams[i], costs[i])
            { Model = model.GetValueOrDefault(i), Support = support.GetValueOrDefault(i), Tower = tower.GetValueOrDefault(i) }).ToImmutableArray();
        return new(filaments, rows.ToImmutable(), seconds, cost, plates.Count(p => p.State == PlateSliceState.Sliced),
            plates.Count(p => p.State != PlateSliceState.Empty))
        { RoleUsage = roles.ToImmutableDictionary(), PreparationSeconds = preparation, FilamentChanges = changes, ToolChanges = toolChanges };
    }

    private static void Merge(Dictionary<int, FilamentQuantity?> sums, int index, FilamentQuantity? value)
    {
        if (sums.TryGetValue(index, out var previous))
            sums[index] = previous is not null && value is not null ? new(previous.Meters + value.Meters, previous.Grams + value.Grams) : null;
        else sums[index] = value;
    }

    // Native processor categories are optional for older G-code. Missing data stays unknown, never inferred from totals.
    private static void AddCategory(Dictionary<int, FilamentQuantity?> sums, int index, IReadOnlyDictionary<string, string> footer, string category)
    {
        var mm = List(footer, "filament " + category + " used [mm]");
        var g = List(footer, "filament " + category + " used [g]");
        FilamentQuantity? value = index < mm.Length && index < g.Length ? new(mm[index] / 1000, g[index]) : null;
        if (sums.TryGetValue(index, out var previous))
            sums[index] = previous is not null && value is not null ? new(previous.Meters + value.Meters, previous.Grams + value.Grams) : null;
        else sums[index] = value;
    }

    private static double[] List(IReadOnlyDictionary<string, string> values, string key) =>
        values.TryGetValue(key, out var text) ? text.Split(',').Select(x => Number(x.Trim())).ToArray() : [];
    private static double Number(string text) => double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && double.IsFinite(d) && d > 0 ? d : 0;

    internal static IReadOnlyDictionary<string, string> ReadFooter(string path)
    {
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            var start = Math.Max(0, stream.Length - TailBytes);
            stream.Position = start;
            var buffer = new byte[stream.Length - start];
            var read = 0;
            while (read < buffer.Length) { var n = stream.Read(buffer, read, buffer.Length - read); if (n == 0) break; read += n; }
            foreach (var raw in Encoding.UTF8.GetString(buffer, 0, read).Split('\n'))
            {
                var line = raw.TrimEnd('\r');
                if (!line.StartsWith("; ", StringComparison.Ordinal)) continue;
                var eq = line.IndexOf(" = ", StringComparison.Ordinal);
                if (eq > 2) values[line[2..eq]] = line[(eq + 3)..];
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        return values;
    }
}
