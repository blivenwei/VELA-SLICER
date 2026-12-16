using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
namespace Vela.Application;

/// <summary>Where a conversion put one plate of the source project: number, name and placement on its U1 plate.
/// <paramref name="HasObjects"/>: the source plate holds at least one printable part.</summary>
public sealed record U1PlatePlacement(int Plate, string Name, U1Placement Placement, bool HasObjects = true);

public sealed record U1PlatePlan(int Plate, U1Placement Placement, double Dx, double Dy);

// Cross-vendor conversion of a multi-plate project: every plate is moved from its cell of the source printer's plate grid to
// the same cell of the U1 grid (Lix grid: stride = int(bed size) * 1.2): newWorld = (world - srcOrigin(i)) + u1Origin(i) + shift(i).
// The shift is the single-plate placement rule: only a plate not on the U1 bed moves, clear of the tower; an oversize plate stays with a warning.
public static class U1PlateConversion
{
    /// <summary>Lix MAX_PLATE_COUNT: the U1 grid has at most 36 plates.</summary>
    public const int MaxPlates = 36;

    public static int Columns(int count) => Math.Max(1, (int)Math.Ceiling(Math.Sqrt(Math.Max(1, count))));

    public static (double X, double Y) Origin(int index, int count, BedRect bed)
    {
        var columns = Columns(count);
        double strideX = Math.Truncate(bed.Width) * 1.2, strideY = Math.Truncate(bed.Height) * 1.2;
        return (index % columns * strideX, -(index / columns) * strideY);
    }

    /// <summary>The 0-based source plate of an instance with XY bounds: the first plate whose box intersects them; -1 when none.</summary>
    public static int PlateOf(BedRect bounds, int count, BedRect bed)
    {
        const double eps = 1e-4;
        for (var k = 0; k < Math.Max(1, count); k++)
        {
            var (x, y) = Origin(k, count, bed);
            var box = new BedRect(bed.MinX + x - eps, bed.MinY + y - eps, bed.MaxX + x + eps, bed.MaxY + y + eps);
            if (bounds.MinX <= box.MaxX && bounds.MaxX >= box.MinX && bounds.MinY <= box.MaxY && bounds.MaxY >= box.MinY) return k;
        }
        return -1;
    }

    /// <summary>The translation of each source plate from the source grid to the U1 grid of min(count, 36) plates, plus its own
    /// placement on the U1 bed. A plate beyond the 36th keeps its grid cell index, outside the U1 grid (Lix drops it).</summary>
    public static IReadOnlyList<U1PlatePlan> PlanPlates(IReadOnlyList<BedRect?> worldBounds, BedRect sourceBed, U1Bed u1)
    {
        var count = Math.Max(1, worldBounds.Count);
        var u1Count = Math.Min(count, MaxPlates);
        var plans = new U1PlatePlan[count];
        for (var k = 0; k < count; k++)
        {
            var source = Origin(k, count, sourceBed);
            var target = Origin(k, u1Count, u1.Area);
            var placement = k < worldBounds.Count && worldBounds[k] is { } bounds
                ? EditorSession.PlanU1Placement(bounds.Offset(-source.X, -source.Y), u1) : new U1Placement(U1PlacementKind.Inside);
            double shiftX = placement.Kind == U1PlacementKind.Moved ? placement.Dx : 0, shiftY = placement.Kind == U1PlacementKind.Moved ? placement.Dy : 0;
            plans[k] = new(k + 1, placement, Math.Round(target.X - source.X + shiftX, 3), Math.Round(target.Y - source.Y + shiftY, 3));
        }
        return plans;
    }

    private static readonly Regex BuildElement = new(@"<(?:\w+:)?build\b[^>]*>.*?</(?:\w+:)?build\s*>", RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly Regex ItemElement = new(@"<(?:\w+:)?item\b[^>]*>", RegexOptions.CultureInvariant);
    private static readonly Regex ObjectIdAttribute = new(@"\bobjectid\s*=\s*""(\d+)""", RegexOptions.CultureInvariant);
    private static readonly Regex TransformAttribute = new(@"\btransform\s*=\s*""([^""]*)""", RegexOptions.CultureInvariant);
    private static readonly Regex PlateBlock = new(@"<plate>.*?</plate>", RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly Regex PlateIdMetadata = new(@"key=""plater_id""\s+value=""(\d+)""", RegexOptions.CultureInvariant);
    private static readonly Regex PlateNameMetadata = new(@"key=""plater_name""\s+value=""([^""]*)""", RegexOptions.CultureInvariant);
    private static readonly Regex InstanceBlock = new(@"<model_instance>.*?</model_instance>", RegexOptions.Singleline | RegexOptions.CultureInvariant);
    private static readonly Regex InstanceObject = new(@"key=""object_id""\s+value=""(\d+)""", RegexOptions.CultureInvariant);
    private static readonly Regex InstanceIndex = new(@"key=""instance_id""\s+value=""(\d+)""", RegexOptions.CultureInvariant);
    private const string ModelSettings = "Metadata/model_settings.config";

    public static IReadOnlyList<(int Id, string Name, IReadOnlyList<(string ObjectId, int Instance)> Instances)> ReadPlates(ZipArchive zip)
    {
        if (zip.GetEntry(ModelSettings) is not { Length: < 64 * 1024 * 1024 } entry) return [];
        string xml;
        using (var reader = new StreamReader(entry.Open(), Encoding.UTF8)) xml = reader.ReadToEnd();
        var plates = new List<(int, string, IReadOnlyList<(string, int)>)>();
        foreach (Match block in PlateBlock.Matches(xml))
        {
            var head = block.Value;
            var first = head.IndexOf("<model_instance>", StringComparison.Ordinal);
            if (first >= 0) head = head[..first];
            var id = PlateIdMetadata.Match(head);
            var name = PlateNameMetadata.Match(head);
            var instances = InstanceBlock.Matches(block.Value).Select(m => (InstanceObject.Match(m.Value), InstanceIndex.Match(m.Value)))
                .Where(m => m.Item1.Success)
                .Select(m => (m.Item1.Groups[1].Value, m.Item2.Success ? int.Parse(m.Item2.Groups[1].Value, CultureInfo.InvariantCulture) : 0)).ToArray();
            plates.Add((id.Success ? int.Parse(id.Groups[1].Value, CultureInfo.InvariantCulture) : plates.Count + 1,
                name.Success ? System.Net.WebUtility.HtmlDecode(name.Groups[1].Value) : "", instances));
        }
        return plates;
    }

    /// <summary>Writes a copy of the 3MF whose root build items are translated by the offset of their plate. An item's plate is
    /// the &lt;plate&gt; listing its object and instance (instance = position among the items of its object), else the plate of
    /// the source grid holding its translation; an item on no plate stays. Returns the number of items moved.</summary>
    public static int OffsetPlateBuildItems(string source, string target, IReadOnlyList<(double Dx, double Dy)> offsets, BedRect? sourceBed)
    {
        using var input = ZipFile.OpenRead(source);
        var plates = ReadPlates(input);
        var plateOf = new Dictionary<(string, int), int>();
        var objectPlates = new Dictionary<string, HashSet<int>>(StringComparer.Ordinal);
        foreach (var (id, _, instances) in plates)
            foreach (var instance in instances)
            {
                plateOf.TryAdd(instance, id - 1);
                if (!objectPlates.TryGetValue(instance.ObjectId, out var set)) objectPlates[instance.ObjectId] = set = [];
                set.Add(id - 1);
            }
        var count = Math.Max(1, plates.Count);
        int? Plate(string objectId, int instance, double x, double y)
        {
            if (plates.Count == 0) return 0;
            if (plateOf.TryGetValue((objectId, instance), out var k)) return k;
            if (objectPlates.TryGetValue(objectId, out var set) && set.Count == 1) return set.First();
            if (sourceBed is { } bed && PlateOf(new BedRect(x, y, x, y), count, bed) is >= 0 and var p) return p;
            return null;
        }
        return RewriteBuildItems(input, target, (objectId, instance, x, y) =>
            Plate(objectId, instance, x, y) is { } k && k >= 0 && k < offsets.Count && offsets[k] is var o && (o.Dx != 0 || o.Dy != 0) ? o : null);
    }

    internal static int RewriteBuildItems(ZipArchive input, string target, Func<string, int, double, double, (double Dx, double Dy)?> offset)
    {
        var model = input.GetEntry("3D/3dmodel.model") ?? throw new InvalidDataException("The 3MF has no 3D/3dmodel.model.");
        string xml;
        using (var reader = new StreamReader(model.Open(), Encoding.UTF8)) xml = reader.ReadToEnd();
        var build = BuildElement.Matches(xml).LastOrDefault() ?? throw new InvalidDataException("The 3MF model has no build.");
        var moved = 0;
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        string F(double value) => value.ToString(CultureInfo.InvariantCulture);
        var items = ItemElement.Replace(build.Value, item =>
        {
            var id = ObjectIdAttribute.Match(item.Value);
            if (!id.Success) return item.Value;
            var objectId = id.Groups[1].Value;
            seen[objectId] = seen.TryGetValue(objectId, out var n) ? n + 1 : 0;
            var transform = TransformAttribute.Match(item.Value);
            string[]? values = null;
            if (transform.Success)
            {
                values = transform.Groups[1].Value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                // "m00 m01 m02 m10 m11 m12 m20 m21 m22 tx ty tz" (3MF core spec).
                if (values.Length != 12) throw new InvalidDataException("A build item transform does not have 12 values.");
            }
            double Value(int i) => values is null ? 0 : double.Parse(values[i], NumberStyles.Float, CultureInfo.InvariantCulture);
            if (offset(objectId, seen[objectId], Value(9), Value(10)) is not { } d) return item.Value;
            moved++;
            if (values is null)
            {
                var at = item.Value.IndexOf("item", StringComparison.Ordinal) + 4;
                return item.Value[..at] + $" transform=\"1 0 0 0 1 0 0 0 1 {F(d.Dx)} {F(d.Dy)} 0\"" + item.Value[at..];
            }
            values[9] = F(Value(9) + d.Dx); values[10] = F(Value(10) + d.Dy);
            var group = transform.Groups[1];
            return item.Value[..group.Index] + string.Join(' ', values) + item.Value[(group.Index + group.Length)..];
        });
        xml = xml[..build.Index] + items + xml[(build.Index + build.Length)..];
        using var output = ZipFile.Open(target, ZipArchiveMode.Create);
        foreach (var entry in input.Entries)
        {
            var copy = output.CreateEntry(entry.FullName, CompressionLevel.Fastest);
            copy.LastWriteTime = entry.LastWriteTime;
            using var to = copy.Open();
            if (ReferenceEquals(entry, model)) { var bytes = new UTF8Encoding(false).GetBytes(xml); to.Write(bytes); }
            else { using var from = entry.Open(); from.CopyTo(to); }
        }
        return moved;
    }

    // ---- plate settings ----

    // The plates the U1 offers (every bundled U1 printer has support_multi_bed_types 0) and its default plate.
    private static readonly string[] U1BedTypes = ["Textured PEI Plate", "High Temp Plate", "Graphic Effect Plate"];
    private const string U1DefaultBedType = "Textured PEI Plate";
    private static readonly Regex PlateMetadata = new(@"(?<indent>[ \t]*)<metadata\s+key=""(?<key>[^""]*)""\s+value=""(?<value>[^""]*)""\s*/>(?<eol>\r?\n)?", RegexOptions.CultureInvariant);

    /// <summary>The U1 plate for a source plate's bed_type: kept when the U1 offers it, else the U1 default.</summary>
    public static string U1BedType(string value)
    {
        var name = value == "SuperTack Plate" ? "Supertack Plate" : value;
        return name == "Default Plate" || U1BedTypes.Contains(name, StringComparer.Ordinal) ? name : U1DefaultBedType;
    }

    /// <summary>A plate filament sequence ("1 3 2") through the merge: every filament its head, first occurrence of a head
    /// kept; null when a number is no source filament.</summary>
    public static int[]? RemapSequence(IReadOnlyList<int> sequence, IReadOnlyList<int>? heads)
    {
        var mapped = new List<int>();
        foreach (var filament in sequence)
        {
            if (filament < 1 || heads is not null && filament > heads.Count) return null;
            var head = heads is null ? filament : heads[filament - 1] + 1;
            if (!mapped.Contains(head)) mapped.Add(head);
        }
        return mapped.ToArray();
    }

    /// <summary>The settings of every &lt;plate&gt; of a model_settings.config for the U1: bed_type becomes a U1 plate, filament
    /// sequences go through the merge, the source printer's nozzle mapping is dropped (the U1 selection sets its own).</summary>
    public static string CarryPlateSettings(string xml, IReadOnlyList<int>? heads) => PlateBlock.Replace(xml, block =>
    {
        var first = block.Value.IndexOf("<model_instance>", StringComparison.Ordinal);
        var head = first < 0 ? block.Value : block.Value[..first];
        var tail = first < 0 ? "" : block.Value[first..];
        static int[] Numbers(string value) => value.Split([' ', ','], StringSplitOptions.RemoveEmptyEntries)
            .Select(v => int.TryParse(v, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) ? n : -1).ToArray();
        string? otherLayers = null; var dropOtherLayers = false;
        var nums = Regex.Match(head, @"key=""other_layers_print_sequence_nums""\s+value=""(\d+)""");
        var other = Regex.Match(head, @"key=""other_layers_print_sequence""\s+value=""([^""]*)""");
        if (other.Success)
        {
            var values = Numbers(other.Groups[1].Value);
            var groups = nums.Success ? int.Parse(nums.Groups[1].Value, CultureInfo.InvariantCulture) : 0;
            var mapped = new List<int[]>();
            if (groups > 0 && values.Length % groups == 0 && values.Length / groups > 2)
            {
                var size = values.Length / groups;
                for (var g = 0; g < groups; g++)
                {
                    var item = values.Skip(g * size).Take(size).ToArray();
                    if (RemapSequence(item[2..], heads) is not { } filaments) { mapped.Clear(); break; }
                    mapped.Add([item[0], item[1], .. filaments]);
                }
            }
            if (mapped.Count == 0 || mapped.Select(m => m.Length).Distinct().Count() != 1) dropOtherLayers = true;
            else otherLayers = string.Join(' ', mapped.SelectMany(m => m).Select(n => n.ToString(CultureInfo.InvariantCulture)));
        }
        head = PlateMetadata.Replace(head, m =>
        {
            var key = m.Groups["key"].Value; var value = m.Groups["value"].Value;
            string With(string v) => m.Value.Replace("value=\"" + value + "\"", "value=\"" + v + "\"", StringComparison.Ordinal);
            switch (key)
            {
                case "bed_type": return With(U1BedType(value));
                case "filament_map_mode" or "filament_maps" or "filament_volume_maps" or "limit_filament_maps": return "";
                case "first_layer_print_sequence":
                    return RemapSequence(Numbers(value), heads) is { Length: > 0 } sequence
                        ? With(string.Join(' ', sequence.Select(n => n.ToString(CultureInfo.InvariantCulture)))) : "";
                case "other_layers_print_sequence": return dropOtherLayers ? "" : With(otherLayers ?? value);
                case "other_layers_print_sequence_nums": return dropOtherLayers ? "" : m.Value;
                default: return m.Value;
            }
        });
        return head + tail;
    });
}
