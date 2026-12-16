using System.Globalization;
using System.Text.Json;
using Vela.Application.DimensionCalibration;
using Vela.Contracts;

namespace Vela.Application.Calibration;

public enum CalibrationTest { Temperature, MaxVolumetricSpeed, PressureAdvance, FlowRatio, Retraction, Cornering, InputShapingFrequency, InputShapingDamping, Vfa }

public enum PressureAdvanceMethod { Tower, Line, Pattern }

public enum FlowRatioTest { Pass1, Pass2, Yolo, YoloPerfectionist }

/// <summary>What one dialog asks for. <see cref="Slot"/> (1-based filament slot) is ours: the original always prints with the first
/// filament; the U1 has four heads.</summary>
public sealed record CalibrationRequest(CalibrationTest Kind, int Slot)
{
    public double Start { get; init; }
    public double End { get; init; } = 1.0;
    public double Step { get; init; } = 0.1;
    public bool PrintNumbers { get; init; }
    public PressureAdvanceMethod PaMethod { get; init; } = PressureAdvanceMethod.Tower;
    public IReadOnlyList<double> Accelerations { get; init; } = [];
    public IReadOnlyList<double> Speeds { get; init; } = [];
    public bool NozzleBasedResize { get; init; } = true;
    public FlowRatioTest FlowTest { get; init; } = FlowRatioTest.Yolo;
    public string TopSurfacePattern { get; init; } = "archimedeanchords";
    public int TestModel { get; init; }
    public double FreqStartX { get; init; }
    public double FreqEndX { get; init; } = 1.0;
    public double FreqStartY { get; init; }
    public double FreqEndY { get; init; } = 1.0;
    public string ShaperType { get; init; } = "";
    public double VfaLayerHeight { get; init; }
    public string? ProjectTitle { get; init; }
}

public sealed record CalibrationOutcome(KernelResult Result, bool TabKept, string? CalibText = null);

/// <summary>Builds a calibration project in a new tab the way OrcaSlicer's Plater::calib_* do: the starting presets, the
/// calibration model, the original's setting changes and the parameters the engine reads at every slice
/// (<see cref="EditorSession.CalibrationParameters"/>, host key <c>u1tco_calib</c>; not saved, as in the original).</summary>
public static class CalibrationSuite
{
    public static string ModelDirectory { get; set; } = Vela.Contracts.PlatformFileNames.DataFolder(AppContext.BaseDirectory, "calibration");

    /// <summary>Heights of the bundled models (mm, decoded from the .drc), for the original's "cut only if lower than the model".</summary>
    private const double TemperatureTowerHeight = 700, PaTowerHeight = 60, SpeedTestHeight = 280, RetractionTowerHeight = 80.4, VfaHeight = 300;
    private const double CutEpsilon = 1e-4; // libslic3r EPSILON

    public static async Task<CalibrationOutcome> GenerateAsync(EditorSession origin, EditorSession piece, CalibrationRequest request, CancellationToken ct)
    {
        if (origin.DimensionCalibrationSelection() is not { } selection) return new(new(ErrorCode.ConfigurationInvalid, "The presets of this project cannot be read."), false);
        var selected = await piece.SelectPresetsAsync(selection, ct).ConfigureAwait(false);
        if (!selected.IsSuccess) return new(selected, false);
        ct.ThrowIfCancellationRequested();
        var config = DimCalConfig.Configuration(piece.ActivePlateConfigurationJson());
        var (slots, _) = DimCalConfig.Counts(config);
        if (request.Slot < 1 || request.Slot > slots) return new(new(ErrorCode.InvalidArgument, "The chosen filament is not in the project."), false);
        // Named like the original's new project before the model comes in, so the tab shows it from the first refresh.
        piece.UnsavedProjectTitle = request.ProjectTitle;
        // From here on the tab stays (a failure names the step that was not done).
        var builder = new Builder(piece, config, request);
        try
        {
            var calib = request.Kind switch
            {
                CalibrationTest.Temperature => await builder.TemperatureAsync().ConfigureAwait(false),
                CalibrationTest.MaxVolumetricSpeed => await builder.MaxVolumetricSpeedAsync().ConfigureAwait(false),
                CalibrationTest.PressureAdvance => await builder.PressureAdvanceAsync().ConfigureAwait(false),
                CalibrationTest.FlowRatio => await builder.FlowRatioAsync().ConfigureAwait(false),
                CalibrationTest.Retraction => await builder.RetractionAsync().ConfigureAwait(false),
                CalibrationTest.Vfa => await builder.VfaAsync().ConfigureAwait(false),
                CalibrationTest.InputShapingFrequency => await builder.InputShapingAsync(damping: false).ConfigureAwait(false),
                CalibrationTest.InputShapingDamping => await builder.InputShapingAsync(damping: true).ConfigureAwait(false),
                CalibrationTest.Cornering => await builder.CorneringAsync().ConfigureAwait(false),
                _ => throw new CalibrationStepException(new(ErrorCode.Unsupported, "This calibration is not available yet.")),
            };
            piece.CalibrationParameters = calib;
            return new(new(ErrorCode.Success), true, calib);
        }
        catch (CalibrationStepException ex) { return new(ex.Result, true); }
    }

    private sealed class CalibrationStepException(KernelResult result) : Exception(result.Message) { public KernelResult Result { get; } = result; }

    internal static string Num(double v) => (v == 0 ? 0d : v).ToString("R", CultureInfo.InvariantCulture);

    public static string CalibText(string mode, double start, double end, double step, bool printNumbers = false, IReadOnlyList<double>? accelerations = null, IReadOnlyList<double>? speeds = null) =>
        $"mode={mode};start={Num(start)};end={Num(end)};step={Num(step)};print_numbers={(printNumbers ? 1 : 0)}"
        + (accelerations is { Count: > 0 } ? ";accelerations=" + string.Join(",", accelerations.Select(Num)) : "")
        + (speeds is { Count: > 0 } ? ";speeds=" + string.Join(",", speeds.Select(Num)) : "");

    public static string CalibTextShaping(string mode, CalibrationRequest r) =>
        CalibText(mode, r.Start, r.End, r.Step)
        + $";freq_start_x={Num(r.FreqStartX)};freq_end_x={Num(r.FreqEndX)};freq_start_y={Num(r.FreqStartY)};freq_end_y={Num(r.FreqEndY)};test_model={r.TestModel}"
        + (r.ShaperType.Length != 0 ? ";shaper_type=" + r.ShaperType : "");

    /// <summary>Flow::mm3_per_mm of a rounded rectangle (libslic3r Flow.cpp: h (w − h (1 − π/4)), float).</summary>
    internal static double Mm3PerMm(double width, double height) => (float)(height * (width - height * (1.0 - 0.25 * Math.PI)));

    private sealed class Builder(EditorSession piece, Dictionary<string, string> config, CalibrationRequest r)
    {
        private readonly int slot = r.Slot;
        private readonly int head = DimCalConfig.EffectiveHead(config, r.Slot) ?? r.Slot;
        private double Nozzle => Number(DimCalConfig.NozzleDiameter(config, head)) ?? 0.4;
        private double FilamentNumber(string key, double fallback) => Number(DimCalConfig.FilamentValue(config, key, slot)) ?? fallback;
        private double HeadNumber(string key, double fallback) => Number(DimCalConfig.HeadValue(config, key, head)) ?? fallback;

        private static double? Number(string? text) =>
            text is not null && double.TryParse(text.Trim().TrimEnd('%'), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v : null;

        // ---- steps ----

        private async Task Check(Task<KernelResult> step, string what)
        {
            var result = await step.ConfigureAwait(false);
            if (!result.IsSuccess) throw new CalibrationStepException(new(result.ErrorCode, what + ": " + result.Message));
        }

        private Task Import(string file) => Check(piece.ImportAsync(Path.Combine(ModelDirectory, file), CancellationToken.None), "import " + file);

        private JsonElement Objects()
        {
            var geometry = piece.Document.Snapshot().Geometry ?? throw new CalibrationStepException(new(ErrorCode.InvalidArgument, "The calibration model was not imported."));
            return geometry.Json.GetProperty("objects");
        }

        private int ObjectCount => Objects().GetArrayLength();

        private async Task AssignSlot()
        {
            for (var k = 0; k < ObjectCount; k++)
                await Check(piece.SetObjectFilamentAsync(k, -1, slot, CancellationToken.None), "assign the filament");
        }

        private Task Project(IReadOnlyDictionary<string, string> edits)
        {
            var known = edits.Where(e => config.ContainsKey(e.Key)).ToDictionary(e => e.Key, e => e.Value, StringComparer.Ordinal);
            return known.Count == 0 ? Task.CompletedTask : Check(piece.SetParametersAsync(known, CancellationToken.None), "project settings");
        }

        /// <summary>A per-filament key set for the chosen slot only (the original edits the first filament's preset).</summary>
        private string SlotValue(string key, string value)
        {
            var text = config[key];
            var items = ParameterValues.Items(text);
            return ParameterValues.WithItems(text, ParameterValues.FilamentItemIndices(config.GetValueOrDefault("filament_self_index"), slot - 1, items.Length), value);
        }

        /// <summary>A per-head process key set for the chosen head (the original sets every extruder's item; the others do not print).</summary>
        private string HeadVector(string key, string value)
        {
            var text = config[key];
            var items = ParameterValues.Items(text);
            return items.Length == 1 ? value : string.Join(",", Enumerable.Repeat(value, items.Length));
        }

        private async Task ObjectValues(int objectIndex, IReadOnlyDictionary<string, string> edits)
        {
            var target = EditorSession.ParameterTarget(piece.Document.Snapshot(), objectIndex, -1)
                ?? throw new CalibrationStepException(new(ErrorCode.InvalidArgument, "The calibration object is missing."));
            var known = edits.Where(e => config.ContainsKey(e.Key)).ToDictionary(e => e.Key, e => (string?)e.Value, StringComparer.Ordinal);
            if (known.Count != 0) await Check(piece.SetObjectParametersAsync(target, known, CancellationToken.None), "object settings");
        }

        private async Task Cut(double z, bool keepUpper)
        {
            piece.SelectInstanceRow(0, 0, false);
            await Check(piece.CutSelectedObjectAsync(z, keepUpper, !keepUpper, CancellationToken.None), "cut the model");
        }

        /// <summary>ModelObject::scale: the instance scaled about its origin, then put on the bed.</summary>
        private async Task Scale(int objectIndex, double sx, double sy, double sz, double cx = double.NaN, double cy = double.NaN)
        {
            var scene = piece.Document.Snapshot().Geometry!.Json;
            var m = ModelTransforms.InstanceMatrix(scene, objectIndex, 0);
            var scaled = ModelTransforms.Multiply(m, ModelTransforms.Scaling(sx, sy, sz));
            if (!double.IsNaN(cx)) { scaled[3] = cx + (m[3] - cx) * sx; scaled[7] = cy + (m[7] - cy) * sy; } // selection scale: positions spread from the centre
            await Check(piece.SetTransformsAsync([new TransformEdit(objectIndex, 0, -1, scaled)], TransformDrop.Move, CancellationToken.None), "scale the model");
        }

        // ---- calibrations ----

        /// <summary>calib_temp: tower blocks of 10 mm per 5 °C from 500 °C at the bottom, cut to start / end.</summary>
        public async Task<string> TemperatureAsync()
        {
            const double baseNozzle = 0.4, blockHeight = 10.0, tempStep = 5;
            await Import("temperature_tower.3mf");
            double nozzle = Nozzle > 0 ? Nozzle : baseNozzle;
            double scale = nozzle / baseNozzle;
            var blocks = Math.Round((500 - r.End) / tempStep + 1, MidpointRounding.AwayFromZero);
            double height = TemperatureTowerHeight;
            if (blocks > 0 && blocks * blockHeight - CutEpsilon < height) { await Cut(blocks * blockHeight - CutEpsilon, keepUpper: false); height = blocks * blockHeight - CutEpsilon; }
            blocks = Math.Round((500 - r.Start) / tempStep, MidpointRounding.AwayFromZero);
            if (blocks > 0 && blocks * blockHeight + CutEpsilon < height) await Cut(blocks * blockHeight + CutEpsilon, keepUpper: true);
            if (r.NozzleBasedResize && Math.Abs(scale - 1.0) > CutEpsilon) await Scale(0, scale, scale, scale);
            await AssignSlot();
            var start = ((int)Math.Round(r.Start, MidpointRounding.AwayFromZero)).ToString(CultureInfo.InvariantCulture);
            var project = new Dictionary<string, string>
            {
                ["resonance_avoidance"] = "0",
                ["nozzle_temperature_initial_layer"] = SlotValue("nozzle_temperature_initial_layer", start),
                ["nozzle_temperature"] = SlotValue("nozzle_temperature", start),
                ["enable_wrapping_detection"] = "0",
            };
            if (r.NozzleBasedResize) project["initial_layer_print_height"] = Num(nozzle / 2);
            await Project(project);
            var obj = new Dictionary<string, string>
            {
                ["brim_type"] = "outer_only", ["brim_width"] = "5", ["brim_object_gap"] = "0", ["alternate_extra_wall"] = "0",
                ["seam_slope_type"] = "none", ["overhang_reverse"] = "0", ["precise_z_height"] = "0",
            };
            if (r.NozzleBasedResize) obj["layer_height"] = Num(nozzle / 2);
            await ObjectValues(0, obj);
            return CalibText("temp_tower", r.Start, r.End, r.Step);
        }

        /// <summary>calib_max_vol_speed: vase mode, line width 1.75 × nozzle, layer 0.8 × nozzle; the engine raises the outer wall speed
        /// with Z; parameters in mm/s (mm³/s ÷ mm3_per_mm × flow ratio).</summary>
        public async Task<string> MaxVolumetricSpeedAsync()
        {
            await Import("SpeedTestStructure.3mf");
            double nozzle = Nozzle, lineWidth = nozzle * 1.75, layerHeight = nozzle * 0.8;
            await AssignSlot();
            var maxLayer = config.TryGetValue("max_layer_height", out var ml)
                ? string.Join(",", ParameterValues.Items(ml).Select(v => Number(v) is double d && d < layerHeight ? Num(layerHeight) : v.Trim())) : null;
            var project = new Dictionary<string, string>
            {
                ["filament_max_volumetric_speed"] = SlotValue("filament_max_volumetric_speed", Num(Math.Max(FilamentNumber("filament_max_volumetric_speed", 0), 200.0))),
                ["slow_down_layer_time"] = SlotValue("slow_down_layer_time", "0"),
                ["resonance_avoidance"] = "0", ["timelapse_type"] = "0", ["spiral_mode"] = "1", ["spiral_starting_flow_ratio"] = "1",
                ["max_volumetric_extrusion_rate_slope"] = HeadVector("max_volumetric_extrusion_rate_slope", "0"), ["enable_wrapping_detection"] = "0",
            };
            if (maxLayer is not null) project["max_layer_height"] = maxLayer;
            // Spiral vase needs these at project level too (the engine checks the project like the original CLI); the original GUI's
            // spiral prompt sets the same values.
            project["wall_loops"] = "1"; project["sparse_infill_density"] = "0%"; project["top_shell_layers"] = "0";
            project["enable_support"] = "0"; project["enforce_support_layers"] = "0";
            await Project(project);
            await ObjectValues(0, new Dictionary<string, string>
            {
                ["enable_overhang_speed"] = "0", ["wall_loops"] = "1", ["alternate_extra_wall"] = "0", ["top_shell_layers"] = "0", ["bottom_shell_layers"] = "0",
                ["sparse_infill_density"] = "0%", ["outer_wall_line_width"] = Num(lineWidth), ["layer_height"] = Num(layerHeight),
                ["brim_type"] = "outer_and_inner", ["brim_width"] = "5", ["brim_object_gap"] = "0", ["precise_z_height"] = "0",
            });
            var height = (r.End - r.Start + 1) / r.Step;
            if (height < SpeedTestHeight) await Cut(height, keepUpper: false);
            double mm3 = Mm3PerMm(lineWidth, layerHeight) * FilamentNumber("filament_flow_ratio", 1.0);
            return CalibText("vol_speed_tower", r.Start / mm3, r.End / mm3, r.Step / mm3);
        }

        public async Task<string> PressureAdvanceAsync()
        {
            if (r.PaMethod != PressureAdvanceMethod.Tower)
                throw new CalibrationStepException(new(ErrorCode.Unsupported, "Only the PA tower is available in this version."));
            await Project(new Dictionary<string, string> { ["overhang_reverse"] = "0", ["precise_z_height"] = "0", ["wipe_inward"] = "0", ["resonance_avoidance"] = "0" });
            await Import("tower_with_seam.3mf");
            await AssignSlot();
            double nozzle = Nozzle, layer = Number(config.GetValueOrDefault("layer_height")) ?? 0.2;
            var lw = config.GetValueOrDefault("line_width") ?? "0";
            double width = lw.TrimEnd().EndsWith('%') ? (Number(lw) ?? 0) / 100 * nozzle : Number(lw) ?? 0;
            if (width <= 0) width = 1.125 * nozzle;
            double wallSpeed = FilamentNumber("filament_max_volumetric_speed", 0) / Mm3PerMm(width, layer);
            await Project(new Dictionary<string, string>
            {
                ["enable_wrapping_detection"] = "0", ["slow_down_layer_time"] = SlotValue("slow_down_layer_time", "1"),
                ["outer_wall_speed"] = HeadVector("outer_wall_speed", Num(wallSpeed)), ["inner_wall_speed"] = HeadVector("inner_wall_speed", Num(wallSpeed)),
                ["max_volumetric_extrusion_rate_slope"] = HeadVector("max_volumetric_extrusion_rate_slope", "0"),
            });
            await ObjectValues(0, new Dictionary<string, string>
            {
                ["alternate_extra_wall"] = "0", ["seam_position"] = "back", ["wall_loops"] = "2", ["top_shell_layers"] = "0", ["bottom_shell_layers"] = "0",
                ["sparse_infill_density"] = "0%", ["brim_type"] = "brim_ears", ["brim_object_gap"] = "0", ["brim_ears_max_angle"] = "135", ["brim_width"] = "6",
                ["seam_slope_type"] = "none",
            });
            var height = Math.Ceiling((r.End - r.Start) / r.Step) + 1;
            if (height < PaTowerHeight) await Cut(height, keepUpper: false);
            return CalibText("pa_tower", r.Start, r.End, r.Step);
        }

        public async Task<string> FlowRatioAsync()
        {
            bool linear = r.FlowTest is FlowRatioTest.Yolo or FlowRatioTest.YoloPerfectionist;
            int pass = r.FlowTest is FlowRatioTest.Pass2 or FlowRatioTest.YoloPerfectionist ? 2 : 1;
            await Import(linear ? (pass == 1 ? "Orca-LinearFlow.3mf" : "Orca-LinearFlow_fine.3mf") : (pass == 1 ? "flowrate-test-pass1.3mf" : "flowrate-test-pass2.3mf"));
            double nozzle = Nozzle;
            double xyScale = nozzle / 0.6;
            double firstLayer = Number(config.GetValueOrDefault("initial_layer_print_height")) ?? 0.2;
            double layerHeight = nozzle / 2.0;
            firstLayer = Math.Max(firstLayer, layerHeight);
            double zScale = (float)((firstLayer + 9 * layerHeight) / 2);
            var objects = Objects();
            int count = objects.GetArrayLength();
            var names = new string[count];
            for (var k = 0; k < count; k++) names[k] = objects[k].TryGetProperty("name", out var n) ? n.GetString() ?? "" : "";
            double cx = 0, cy = 0;
            var scene = piece.Document.Snapshot().Geometry!.Json;
            for (var k = 0; k < count; k++) { var m = ModelTransforms.InstanceMatrix(scene, k, 0); cx += m[3] / count; cy += m[7] / count; }
            for (var k = 0; k < count; k++)
                await Scale(k, xyScale > 1.2 ? xyScale : 1, xyScale > 1.2 ? xyScale : 1, zScale, cx, cy);
            await AssignSlot();
            double flowRatio = FilamentNumber("filament_flow_ratio", 1.0);
            double infillWidth = (float)(nozzle * 1.2f);
            double mm3 = Mm3PerMm(infillWidth, layerHeight);
            double maxVolumetric = FilamentNumber("filament_max_volumetric_speed", 0);
            double maxSpeed = linear ? maxVolumetric / (mm3 * (flowRatio + (pass == 2 ? 0.035 : 0.05)) / flowRatio) : maxVolumetric / (mm3 * (pass == 1 ? 1.2 : 1));
            string Capped(string key) => HeadVector(key, Num(Math.Floor(Math.Min(HeadNumber(key, maxSpeed), maxSpeed))));
            var solid = Capped("internal_solid_infill_speed");
            var top = Capped("top_surface_speed");
            for (var k = 0; k < count; k++)
            {
                var name = names[k].Length > 9 ? names[k][9..] : "";
                if (name.StartsWith('m')) name = "-" + name[1..];
                double modifier = double.TryParse(name, NumberStyles.Float, CultureInfo.InvariantCulture, out var mod) ? mod : 1.0;
                double ratio = linear ? (flowRatio + modifier) / flowRatio : 1.0 + modifier / 100.0;
                await ObjectValues(k, new Dictionary<string, string>
                {
                    ["wall_loops"] = "1", ["only_one_wall_top"] = "1", ["thick_internal_bridges"] = "0", ["enable_extra_bridge_layer"] = "disabled",
                    ["internal_bridge_density"] = "100%", ["sparse_infill_density"] = "35%", ["min_width_top_surface"] = "100%", ["bottom_shell_layers"] = "2",
                    ["top_shell_layers"] = "5", ["top_shell_thickness"] = "0", ["bottom_shell_thickness"] = "0", ["detect_thin_wall"] = "1",
                    ["filter_out_gap_fill"] = "0", ["sparse_infill_pattern"] = "rectilinear", ["top_surface_line_width"] = Num(infillWidth),
                    ["internal_solid_infill_line_width"] = Num(infillWidth), ["top_surface_pattern"] = r.TopSurfacePattern,
                    ["top_solid_infill_flow_ratio"] = HeadVector("top_solid_infill_flow_ratio", "1"), ["infill_direction"] = "45", ["solid_infill_direction"] = "135",
                    ["center_of_surface_pattern"] = "each_surface", ["separated_infills"] = "0", ["align_infill_direction_to_model"] = "1", ["ironing_type"] = "no ironing",
                    ["internal_solid_infill_speed"] = solid, ["top_surface_speed"] = top, ["seam_slope_type"] = "none", ["gap_fill_target"] = "nowhere",
                    ["calib_flowrate_topinfill_special_order"] = "1", ["top_surface_fill_order"] = "default", ["print_flow_ratio"] = Num((float)ratio),
                });
            }
            await Project(new Dictionary<string, string>
            {
                ["max_volumetric_extrusion_rate_slope"] = HeadVector("max_volumetric_extrusion_rate_slope", "0"), ["layer_height"] = Num(layerHeight),
                ["alternate_extra_wall"] = "0", ["initial_layer_print_height"] = Num(firstLayer), ["reduce_crossing_wall"] = "1",
                ["enable_wrapping_detection"] = "0", ["resonance_avoidance"] = "0",
            });
            return "";
        }

        public async Task<string> VfaAsync()
        {
            const double baseNozzle = 0.4, baseBlock = 5.0;
            const int layersPerBlock = 25;
            await Import("vfa.3mf");
            double nozzle = Nozzle > 0 ? Nozzle : baseNozzle;
            double layer = r.VfaLayerHeight > 0 ? r.VfaLayerHeight : nozzle / 2.0;
            var height = baseBlock * ((r.End - r.Start) / r.Step + 1) - CutEpsilon;
            if (height < VfaHeight) await Cut(height, keepUpper: false);
            if (r.NozzleBasedResize)
            {
                double xy = nozzle / baseNozzle, z = layersPerBlock * layer / baseBlock;
                if (Math.Abs(xy - 1.0) > CutEpsilon || Math.Abs(z - 1.0) > CutEpsilon) await Scale(0, xy, xy, z);
            }
            await AssignSlot();
            var project = new Dictionary<string, string>
            {
                ["resonance_avoidance"] = "0", ["slow_down_layer_time"] = SlotValue("slow_down_layer_time", "0"),
                ["enable_overhang_speed"] = HeadVector("enable_overhang_speed", "0"), ["timelapse_type"] = "0", ["wall_loops"] = "1",
                ["alternate_extra_wall"] = "0", ["top_shell_layers"] = "0", ["bottom_shell_layers"] = "1", ["sparse_infill_density"] = "0%",
                ["detect_thin_wall"] = "0", ["spiral_mode"] = "1", ["enable_wrapping_detection"] = "0", ["precise_z_height"] = "0",
                ["enable_support"] = "0", ["enforce_support_layers"] = "0",
            };
            if (r.NozzleBasedResize) project["initial_layer_print_height"] = Num(layer);
            await Project(project);
            var obj = new Dictionary<string, string> { ["brim_type"] = "outer_only", ["brim_width"] = "3", ["brim_object_gap"] = "0" };
            if (r.NozzleBasedResize) obj["layer_height"] = Num(layer);
            await ObjectValues(0, obj);
            return CalibText("vfa_tower", r.Start, r.End, r.Step);
        }

        /// <summary>Settings shared by the input shaping and cornering tests: spiral vase, one wall, machine top speed and
        /// acceleration, PA zeroed where it is off.</summary>
        private Dictionary<string, string> MotionTestSettings(bool accelToDecel)
        {
            double maxSpeed = Math.Min(MachineNumber("machine_max_speed_x", 500), MachineNumber("machine_max_speed_y", 500));
            double maxAccel = MachineNumber("machine_max_acceleration_extruding", 20000);
            var project = new Dictionary<string, string>
            {
                ["resonance_avoidance"] = "0",
                ["slow_down_layer_time"] = SlotValue("slow_down_layer_time", "0"),
                ["slow_down_min_speed"] = SlotValue("slow_down_min_speed", "0"),
                ["slow_down_for_layer_cooling"] = SlotValue("slow_down_for_layer_cooling", "0"),
                ["enable_overhang_speed"] = HeadVector("enable_overhang_speed", "0"),
                ["timelapse_type"] = "0", ["wall_loops"] = "1", ["top_shell_layers"] = "0", ["bottom_shell_layers"] = "1",
                ["sparse_infill_density"] = "0%", ["detect_thin_wall"] = "0", ["spiral_mode"] = "1", ["spiral_mode_smooth"] = "0",
                ["bottom_surface_pattern"] = "rectilinear", ["precise_z_height"] = "0",
                ["outer_wall_speed"] = HeadVector("outer_wall_speed", Num(maxSpeed)),
                ["default_acceleration"] = HeadVector("default_acceleration", Num(maxAccel)),
                ["outer_wall_acceleration"] = HeadVector("outer_wall_acceleration", Num(maxAccel)),
                ["enable_support"] = "0", ["enforce_support_layers"] = "0",
            };
            if (accelToDecel) { project["accel_to_decel_enable"] = "1"; project["accel_to_decel_factor"] = "100%"; }
            if (FilamentText("enable_pressure_advance") is "0" && config.ContainsKey("pressure_advance") && config.ContainsKey("adaptive_pressure_advance"))
            {
                project["enable_pressure_advance"] = SlotValue("enable_pressure_advance", "1");
                project["pressure_advance"] = SlotValue("pressure_advance", "0");
                project["adaptive_pressure_advance"] = SlotValue("adaptive_pressure_advance", "0");
            }
            return project;
        }

        private double MachineNumber(string key, double fallback) => config.TryGetValue(key, out var t) && Number(ParameterValues.Items(t)[0]) is double v ? v : fallback;
        private string? FilamentText(string key) => DimCalConfig.FilamentValue(config, key, slot)?.Trim();

        private string MachineVector(string key, double value, bool atLeast) =>
            string.Join(",", ParameterValues.Items(config[key]).Select(v => Num(atLeast ? Math.Max(Number(v) ?? 0, value) : value)));

        public async Task<string> InputShapingAsync(bool damping)
        {
            await Import(r.TestModel < 1 ? "ringing_tower.3mf" : "fast_tower_test.3mf");
            await AssignSlot();
            var project = MotionTestSettings(accelToDecel: true);
            if (!damping) project["layer_height"] = "0.2";
            // Klipper takes the jerk path (has_junction_deviation is Marlin only): machine jerk at least 5 mm/s.
            if (config.ContainsKey("machine_max_jerk_x")) project["machine_max_jerk_x"] = MachineVector("machine_max_jerk_x", 5.0, atLeast: true);
            if (config.ContainsKey("machine_max_jerk_y")) project["machine_max_jerk_y"] = MachineVector("machine_max_jerk_y", 5.0, atLeast: true);
            if (config.ContainsKey("default_jerk")) project["default_jerk"] = HeadVector("default_jerk", "0");
            project["input_shaping_emit"] = "0";
            await Project(project);
            await ObjectValues(0, new Dictionary<string, string> { ["brim_type"] = "outer_only", ["brim_width"] = "3", ["brim_object_gap"] = "0" });
            return CalibTextShaping(damping ? "input_shaping_damp" : "input_shaping_freq", r);
        }

        public async Task<string> CorneringAsync()
        {
            await Import(r.TestModel == 0 ? "ringing_tower.3mf" : r.TestModel == 1 ? "fast_tower_test.3mf" : "SCV-V2.3mf");
            await AssignSlot();
            var project = MotionTestSettings(accelToDecel: false);
            if (config.ContainsKey("machine_max_jerk_x")) project["machine_max_jerk_x"] = MachineVector("machine_max_jerk_x", r.End, atLeast: false);
            if (config.ContainsKey("machine_max_jerk_y")) project["machine_max_jerk_y"] = MachineVector("machine_max_jerk_y", r.End, atLeast: false);
            if (config.ContainsKey("default_jerk")) project["default_jerk"] = HeadVector("default_jerk", "0");
            // The original also sets input_shaping_emit / input_shaping_type; they are written only in the machine envelope, which is
            // skipped for Klipper, so they are not set here. Like the original: filament max volumetric speed at least 200 mm3/s so
            // the machine's top speed is not capped.
            project["filament_max_volumetric_speed"] = SlotValue("filament_max_volumetric_speed", Num(Math.Max(FilamentNumber("filament_max_volumetric_speed", 0), 200.0)));
            await Project(project);
            await ObjectValues(0, new Dictionary<string, string> { ["brim_type"] = "outer_only", ["brim_width"] = "3", ["brim_object_gap"] = "0" });
            return CalibTextShaping("cornering", r);
        }

        public async Task<string> RetractionAsync()
        {
            await Import("retraction_tower.3mf");
            await AssignSlot();
            double nozzle = Nozzle;
            double layer = nozzle <= 0.1 ? 0.05 : nozzle <= 0.2 ? 0.1 : 0.2;
            var project = new Dictionary<string, string>
            {
                ["enable_wrapping_detection"] = "0", ["wipe_inward"] = "0", ["resonance_avoidance"] = "0", ["use_firmware_retraction"] = "0",
                ["initial_layer_print_height"] = Num(layer),
            };
            if (config.TryGetValue("max_layer_height", out var ml))
                project["max_layer_height"] = string.Join(",", ParameterValues.Items(ml).Select(v => Number(v) is double d && d < layer ? Num(layer) : v.Trim()));
            await Project(project);
            await ObjectValues(0, new Dictionary<string, string>
            {
                ["wall_loops"] = "2", ["top_shell_layers"] = "0", ["bottom_shell_layers"] = "3", ["sparse_infill_density"] = "0%", ["layer_height"] = Num(layer),
                ["alternate_extra_wall"] = "0", ["seam_position"] = "aligned", ["wall_sequence"] = "inner wall/outer wall", ["overhang_reverse"] = "0",
                ["precise_z_height"] = "0", ["seam_slope_type"] = "none",
            });
            var height = 1.0 + 0.4 + (r.End - r.Start) / r.Step - CutEpsilon;
            if (height < RetractionTowerHeight) await Cut(height, keepUpper: false);
            return CalibText("retraction_tower", r.Start, r.End, r.Step);
        }
    }
}
