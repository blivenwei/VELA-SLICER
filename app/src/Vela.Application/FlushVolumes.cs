using System.Globalization;
using System.Text.Json;
using Vela.Contracts;

namespace Vela.Application;

/// <summary>Native defaults for the flushing volumes dialog: per head the matrix Lix's WipingDialog::CalcFlushingVolumes
/// computes (physical slots only) and the head's minimum flush volume.</summary>
public sealed record FlushDefaults(int Heads, int Filaments, IReadOnlyList<int> PhysicalSlots, IReadOnlyList<double[]> DefaultMatrices,
    IReadOnlyList<int> MinFlushVolumes, int MaxFlushVolume, double MinMultiplier, double MaxMultiplier)
{
    public static KernelResult<FlushDefaults> FromNativeJson(string json)
    {
        try
        {
            using var document = JsonDocument.Parse(json);
            var r = document.RootElement;
            if (r.GetProperty("schemaVersion").GetInt32() != 1) return new(ErrorCode.ProtocolMismatch, null, "Unsupported flush defaults reply.");
            int heads = r.GetProperty("heads").GetInt32(), filaments = r.GetProperty("filaments").GetInt32();
            var matrices = r.GetProperty("defaultMatrices").EnumerateArray().Select(m => m.EnumerateArray().Select(x => x.GetDouble()).ToArray()).ToArray();
            var minimum = r.GetProperty("minFlushVolumes").EnumerateArray().Select(x => x.GetInt32()).ToArray();
            if (heads < 1 || filaments < 1 || matrices.Length != heads || matrices.Any(m => m.Length != filaments * filaments) || minimum.Length != heads)
                return new(ErrorCode.ProtocolMismatch, null, "Flush defaults do not match their head and filament counts.");
            return new(ErrorCode.Success, new(heads, filaments, r.GetProperty("physicalSlots").EnumerateArray().Select(x => x.GetInt32()).ToArray(),
                matrices, minimum, r.GetProperty("maxFlushVolume").GetInt32(), r.GetProperty("minMultiplier").GetDouble(), r.GetProperty("maxMultiplier").GetDouble()));
        }
        catch (Exception ex) when (ex is JsonException or KeyNotFoundException or InvalidOperationException or FormatException)
        { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
    }
}

/// <summary>The flushing volumes of a configuration as Lix's WipingDialog edits them: flush_volumes_matrix holds, per head, an
/// N x N raw matrix (row = from, column = to); a cell shows raw x flush_multiplier[head] (rounded) and an edit stores display /
/// multiplier. On OK the raw values are limited to [0, max / multiplier].</summary>
public sealed class FlushVolumeTable
{
    public const int LixMaxFlushVolume = 20000;   // as libslic3r g_max_flush_volume
    public const double LixMinMultiplier = 0, LixMaxMultiplier = 3;
    public static readonly IReadOnlyList<string> EditedKeys = ["flush_volumes_matrix", "flush_multiplier"];
    public int Heads { get; }
    public int Filaments { get; }
    public IReadOnlyList<string> Colours { get; }
    private readonly double[][] raw;
    private readonly double[] multipliers;

    private FlushVolumeTable(int heads, int filaments, IReadOnlyList<string> colours, double[][] raw, double[] multipliers)
    { Heads = heads; Filaments = filaments; Colours = colours; this.raw = raw; this.multipliers = multipliers; }

    public static KernelResult<FlushVolumeTable> FromConfiguration(string configurationJson)
    {
        try
        {
            using var document = JsonDocument.Parse(configurationJson);
            var c = document.RootElement;
            string Text(string key) => c.TryGetProperty(key, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString()! : "";
            var colours = Text("filament_colour").Split(';', StringSplitOptions.TrimEntries).Where(x => x.Length > 0).Select(x => FilamentSlots.Rgb(x) ?? x).ToArray();
            var heads = Math.Max(1, Numbers(Text("nozzle_diameter")).Length);
            var n = colours.Length;
            if (n < 1) return new(ErrorCode.InvalidArgument, null, "The configuration has no filaments.");
            var flat = Numbers(Text("flush_volumes_matrix"));
            // Lix get_flush_volumes_matrix: heads consecutive N x N blocks; a single block serves every head.
            var raw = Enumerable.Range(0, heads).Select(h =>
            {
                var offset = flat.Length >= heads * n * n ? h * n * n : 0;
                return Enumerable.Range(0, n * n).Select(i => offset + i < flat.Length ? flat[offset + i] : 0).ToArray();
            }).ToArray();
            var given = Numbers(Text("flush_multiplier"));
            var multipliers = Enumerable.Range(0, heads).Select(h => h < given.Length ? Precise(given[h]) : 1).ToArray();
            return new(ErrorCode.Success, new(heads, n, colours, raw, multipliers));
        }
        catch (JsonException ex) { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
    }

    private static double[] Numbers(string text) => text.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
        .Select(x => double.TryParse(x, NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : 0).ToArray();

    public double Multiplier(int head) => multipliers[head];
    /// <summary>Clamped to the range; the raw values stay, the shown values follow.</summary>
    public void SetMultiplier(int head, double value, double min = LixMinMultiplier, double max = LixMaxMultiplier) =>
        multipliers[head] = double.IsNaN(value) ? 1 : Precise(Math.Clamp(value, min, max));

    // Multipliers keep 6 decimals everywhere (read, shown, used, saved): a finer value would be saved as something other than what
    // the table shows.
    private const int MultiplierDecimals = 6;
    private static double Precise(double value) => Math.Round(value, MultiplierDecimals, MidpointRounding.AwayFromZero);

    /// <summary>The shown volume of a cell (0 on the diagonal).</summary>
    public int Display(int head, int from, int to, int max = LixMaxFlushVolume) =>
        from == to ? 0 : Math.Clamp((int)Math.Round(raw[head][from * Filaments + to] * multipliers[head], MidpointRounding.AwayFromZero), 0, max);

    /// <summary>A shown value (limited to [0, max]) stored as raw = shown / multiplier.</summary>
    public void SetDisplay(int head, int from, int to, int shown, int max = LixMaxFlushVolume)
    {
        if (from == to) return;
        var value = Math.Clamp(shown, 0, max);
        raw[head][from * Filaments + to] = multipliers[head] == 0 ? 0 : Math.Round(value / multipliers[head], MidpointRounding.AwayFromZero);
    }

    /// <summary>After "Re-calculate": the head takes the native default matrix as its raw values, between the given slots only (the
    /// physical ones: mixed-slot cells keep their values).</summary>
    public void SetRaw(int head, IReadOnlyList<double> matrix, IReadOnlyList<int>? slots = null)
    {
        if (matrix.Count != Filaments * Filaments) throw new ArgumentException("Matrix size does not match the filaments.", nameof(matrix));
        slots ??= Enumerable.Range(0, Filaments).ToArray();
        foreach (var from in slots)
            foreach (var to in slots)
                if (from < Filaments && to < Filaments) raw[head][from * Filaments + to] = matrix[from * Filaments + to];
    }

    public bool Matches([System.Diagnostics.CodeAnalysis.NotNullWhen(true)] FlushDefaults? defaults) => defaults is not null && defaults.Heads == Heads && defaults.Filaments == Filaments;

    /// <summary>Out of [min, max] (red) or different from the default (orange).</summary>
    public (bool OutOfRange, bool Modified) Check(int head, int from, int to, FlushDefaults? defaults)
    {
        if (from == to || !Matches(defaults)) return (false, false);
        var shown = Display(head, from, to, defaults.MaxFlushVolume);
        var expected = (int)Math.Round(defaults.DefaultMatrices[head][from * Filaments + to] * multipliers[head], MidpointRounding.AwayFromZero);
        return (shown < defaults.MinFlushVolumes[head] || shown > defaults.MaxFlushVolume, shown != expected);
    }

    /// <summary>The configuration edits of OK: raw values limited to [0, max / multiplier], all heads' matrices and
    /// multipliers.</summary>
    public IReadOnlyDictionary<string, string> ConfigurationEdits(int max = LixMaxFlushVolume)
    {
        string F(double v) => v.ToString("0.######", CultureInfo.InvariantCulture);
        var matrix = Enumerable.Range(0, Heads).SelectMany(h => raw[h].Select(v => multipliers[h] == 0 ? Math.Max(0, v) : Math.Clamp(v, 0, max / multipliers[h])));
        return new Dictionary<string, string>
        {
            ["flush_volumes_matrix"] = string.Join(',', matrix.Select(F)),
            ["flush_multiplier"] = string.Join(',', multipliers.Select(F)),
        };
    }

    /// <summary>A multiplier other than 1 or a cell other than default x multiplier; the sidebar button then shows the modified
    /// border.</summary>
    public bool DiffersFrom(FlushDefaults defaults)
    {
        if (!Matches(defaults)) return false;
        for (var h = 0; h < Heads; h++)
        {
            if (multipliers[h] != 1) return true;
            foreach (var from in defaults.PhysicalSlots)                                   // mixed slots never flush
                foreach (var to in defaults.PhysicalSlots)
                {
                    var i = from * Filaments + to;
                    if (from != to && i < raw[h].Length && raw[h][i] != defaults.DefaultMatrices[h][i]) return true;
                }
        }
        return false;
    }
}
