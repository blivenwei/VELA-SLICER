using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml;
namespace Vela.Application;

/// <summary>One filament of a project being converted: slot, colour, type, preset, and how many parts and faces of the project print
/// with it; PaintedFaces counts the faces among them that print with it through colour painting (0 when not counted).</summary>
public sealed record U1MergeSource(int Slot, string Colour, string Type, string Preset, int Parts, long Faces, long PaintedFaces = 0);
/// <summary>Asked when a converted project uses more filaments than the U1 has heads: which head (0-based) prints each source filament.</summary>
public sealed record U1FilamentMergeRequest(string SourcePath, string FromPrinter, int Heads, IReadOnlyList<U1MergeSource> Sources, IReadOnlyList<int> DefaultHeads)
{
    /// <summary>Appending: the project's filaments the sources go onto, whose colours stay; null for a conversion.</summary>
    public IReadOnlyList<U1MergeTarget>? Targets { get; init; }
}
public sealed record U1MergeTarget(int Slot, string Colour, string Type);
public sealed record U1FilamentMergeGroup(int Head, IReadOnlyList<U1MergeSource> Sources);

// Merging filaments onto the U1's heads follows Lix "Sync Filament Information" (compute_color_match: CIEDE2000, same type first)
// and its remap_model_filament_slots (object/volume "extruder" and painted states through one map; states beyond it become NONE).
public static class U1FilamentMerge
{
    /// <summary>The default head of each source filament: merge the closest group pair (an unused filament first, then same type,
    /// then smallest CIEDE2000) until the groups fit the heads; the more used group keeps the head's preset and colour.</summary>
    public static int[] DefaultHeads(IReadOnlyList<U1MergeSource> sources, int heads)
    {
        ArgumentOutOfRangeException.ThrowIfLessThan(heads, 1);
        var groups = Enumerable.Range(0, sources.Count).Select(i => new List<int> { i }).ToList();
        var labs = sources.Select(s => Lab(s.Colour)).ToArray();
        while (groups.Count > heads)
        {
            (int A, int B) best = (0, 1);
            (int, int, double) bestKey = (int.MaxValue, int.MaxValue, double.MaxValue);
            for (var a = 0; a < groups.Count; a++)
                for (var b = a + 1; b < groups.Count; b++)
                {
                    int ra = Representative(sources, groups[a]), rb = Representative(sources, groups[b]);
                    var key = (Unused(sources, groups[a]) || Unused(sources, groups[b]) ? 0 : 1,
                        string.Equals(sources[ra].Type, sources[rb].Type, StringComparison.OrdinalIgnoreCase) ? 0 : 1,
                        Distance(labs[ra], labs[rb]));
                    if (key.CompareTo(bestKey) < 0) { bestKey = key; best = (a, b); }
                }
            var (keep, join) = Usage(sources, groups[best.B]).CompareTo(Usage(sources, groups[best.A])) > 0 ? (best.B, best.A) : (best.A, best.B);
            groups[keep].AddRange(groups[join]);
            groups.RemoveAt(join);
        }
        var map = new int[sources.Count];
        var ordered = groups.OrderBy(g => g.Min()).ToArray();
        for (var head = 0; head < ordered.Length; head++) foreach (var i in ordered[head]) map[i] = head;
        return map;
    }

    /// <summary>The default target of each source filament when appending: the closest CIEDE2000 colour among targets of exactly the
    /// same type, else among all.</summary>
    public static int[] NearestTargets(IReadOnlyList<U1MergeSource> sources, IReadOnlyList<U1MergeTarget> targets)
    {
        ArgumentOutOfRangeException.ThrowIfZero(targets.Count);
        var labs = targets.Select(t => Lab(t.Colour)).ToArray();
        var result = new int[sources.Count];
        for (var i = 0; i < sources.Count; i++)
        {
            var lab = Lab(sources[i].Colour);
            int Best(Func<int, bool> allowed)
            {
                var best = -1;
                var distance = double.MaxValue;
                for (var j = 0; j < targets.Count; j++)
                {
                    if (!allowed(j)) continue;
                    var d = Distance(lab, labs[j]);
                    if (d < distance) { distance = d; best = j; }
                }
                return best;
            }
            var type = sources[i].Type;
            var same = Best(j => string.Equals(targets[j].Type, type, StringComparison.Ordinal));
            result[i] = same >= 0 ? same : Best(_ => true);
        }
        return result;
    }

    public static string? Validate(IReadOnlyList<int>? map, int sources, int heads)
    {
        if (map is null || map.Count != sources) return $"The mapping must name a tool head for each of the {sources} filaments.";
        for (var i = 0; i < map.Count; i++) if (map[i] < 0 || map[i] >= heads) return $"Filament {i + 1} has no tool head 1-{heads}.";
        return null;
    }

    public static IReadOnlyList<U1FilamentMergeGroup> Groups(IReadOnlyList<U1MergeSource> sources, IReadOnlyList<int> map) =>
        map.Select((head, i) => (head, i)).GroupBy(x => x.head).OrderBy(g => g.Key).Select(g =>
        {
            var members = g.Select(x => x.i).ToList();
            var first = Representative(sources, members);
            return new U1FilamentMergeGroup(g.Key + 1, members.OrderBy(i => i == first ? 0 : 1).ThenBy(i => i).Select(i => sources[i]).ToArray());
        }).ToArray();

    public static int Representative(IReadOnlyList<U1MergeSource> sources, IReadOnlyList<int> members) =>
        members.OrderByDescending(i => sources[i].Faces).ThenByDescending(i => sources[i].Parts).ThenBy(i => i).First();

    private static bool Unused(IReadOnlyList<U1MergeSource> sources, List<int> group) => group.All(i => sources[i].Faces == 0 && sources[i].Parts == 0);
    private static (long, int, int) Usage(IReadOnlyList<U1MergeSource> sources, List<int> group) =>
        (group.Sum(i => sources[i].Faces), group.Sum(i => sources[i].Parts), -group.Min());

    // ---- colour ----

    /// <summary>CIE Lab (D65) of "#RRGGBB" / "#RRGGBBAA"; null when it is no such colour.</summary>
    public static (double L, double A, double B)? Lab(string? colour)
    {
        var hex = (colour ?? "").Trim().TrimStart('#');
        if (hex.Length is not (6 or 8) || !uint.TryParse(hex.AsSpan(0, 6), NumberStyles.HexNumber, CultureInfo.InvariantCulture, out var rgb)) return null;
        static double Linear(double c) => c > 0.04045 ? Math.Pow((c + 0.055) / 1.055, 2.4) : c / 12.92;
        double r = Linear(((rgb >> 16) & 0xFF) / 255.0), g = Linear(((rgb >> 8) & 0xFF) / 255.0), b = Linear((rgb & 0xFF) / 255.0);
        double x = (r * 0.4124 + g * 0.3576 + b * 0.1805) / 0.95047, y = r * 0.2126 + g * 0.7152 + b * 0.0722, z = (r * 0.0193 + g * 0.1192 + b * 0.9505) / 1.08883;
        static double F(double t) => t > 0.008856 ? Math.Cbrt(t) : 7.787 * t + 16.0 / 116.0;
        return (116 * F(y) - 16, 500 * (F(x) - F(y)), 200 * (F(y) - F(z)));
    }

    public static double Distance(string a, string b) => Distance(Lab(a), Lab(b));
    private static double Distance((double, double, double)? a, (double, double, double)? b) => a is { } p && b is { } q ? DeltaE00(p, q) : 1000;

    /// <summary>CIEDE2000 colour difference (Sharma, Wu, Dalal 2005).</summary>
    public static double DeltaE00((double L, double A, double B) c1, (double L, double A, double B) c2)
    {
        static double Rad(double d) => d * Math.PI / 180;
        static double Deg(double r) => r * 180 / Math.PI;
        double C1 = Math.Sqrt(c1.A * c1.A + c1.B * c1.B), C2 = Math.Sqrt(c2.A * c2.A + c2.B * c2.B), Cb = (C1 + C2) / 2;
        var G = 0.5 * (1 - Math.Sqrt(Math.Pow(Cb, 7) / (Math.Pow(Cb, 7) + Math.Pow(25, 7))));
        double a1 = (1 + G) * c1.A, a2 = (1 + G) * c2.A;
        double C1p = Math.Sqrt(a1 * a1 + c1.B * c1.B), C2p = Math.Sqrt(a2 * a2 + c2.B * c2.B);
        double h1 = C1p == 0 ? 0 : (Deg(Math.Atan2(c1.B, a1)) + 360) % 360, h2 = C2p == 0 ? 0 : (Deg(Math.Atan2(c2.B, a2)) + 360) % 360;
        double dL = c2.L - c1.L, dC = C2p - C1p, dh = 0;
        if (C1p * C2p != 0) { dh = h2 - h1; if (dh > 180) dh -= 360; else if (dh < -180) dh += 360; }
        var dH = 2 * Math.Sqrt(C1p * C2p) * Math.Sin(Rad(dh / 2));
        double Lb = (c1.L + c2.L) / 2, Cbp = (C1p + C2p) / 2;
        var hb = C1p * C2p == 0 ? h1 + h2 : Math.Abs(h1 - h2) <= 180 ? (h1 + h2) / 2 : h1 + h2 < 360 ? (h1 + h2 + 360) / 2 : (h1 + h2 - 360) / 2;
        var T = 1 - 0.17 * Math.Cos(Rad(hb - 30)) + 0.24 * Math.Cos(Rad(2 * hb)) + 0.32 * Math.Cos(Rad(3 * hb + 6)) - 0.20 * Math.Cos(Rad(4 * hb - 63));
        var dTheta = 30 * Math.Exp(-Math.Pow((hb - 275) / 25, 2));
        var Rc = 2 * Math.Sqrt(Math.Pow(Cbp, 7) / (Math.Pow(Cbp, 7) + Math.Pow(25, 7)));
        double Sl = 1 + 0.015 * (Lb - 50) * (Lb - 50) / Math.Sqrt(20 + (Lb - 50) * (Lb - 50)), Sc = 1 + 0.045 * Cbp, Sh = 1 + 0.015 * Cbp * T;
        var Rt = -Math.Sin(Rad(2 * dTheta)) * Rc;
        return Math.Sqrt(Math.Pow(dL / Sl, 2) + Math.Pow(dC / Sc, 2) + Math.Pow(dH / Sh, 2) + Rt * (dC / Sc) * (dH / Sh));
    }

    private static readonly (string Name, string Hex)[] NamedColours =
    [
        ("Black", "#000000"), ("Grey", "#808080"), ("White", "#FFFFFF"), ("Red", "#D02020"), ("Pink", "#F4A6B8"),
        ("Orange", "#F28C28"), ("Yellow", "#F5D020"), ("Brown", "#7B4A26"), ("Green", "#2E9E40"), ("Cyan", "#20B8C8"),
        ("Blue", "#2050C8"), ("Purple", "#8040B0"),
    ];
    /// <summary>The English name of the nearest of twelve basic colours, for the conversion report; "" when the colour does not parse.</summary>
    public static string ColourName(string colour) => Lab(colour) is not { } lab ? ""
        : NamedColours.OrderBy(n => DeltaE00(lab, Lab(n.Hex)!.Value)).First().Name;
    public static IReadOnlyList<string> ColourNames => NamedColours.Select(n => n.Name).ToArray();

    // ---- 3MF ----

    private static readonly Regex FilamentKey = new(@"(\bkey=""(?:extruder|support_filament|support_interface_filament|wall_filament|sparse_infill_filament|solid_infill_filament)""\s+value="")(\d+)("")", RegexOptions.CultureInvariant);
    private static readonly Regex PaintAttribute = new(@"(\b(?:paint_color|slic3rpe:mmu_segmentation)="")([0-9A-Fa-f]+)("")", RegexOptions.CultureInvariant);
    private static readonly Regex ExtruderAttribute = new(@"(\bextruder="")(\d+)("")", RegexOptions.CultureInvariant);
    private static readonly Regex ObjectSettings = new(@"<object\s+id=""\d+""\s*>", RegexOptions.CultureInvariant);
    private const string ModelSettings = "Metadata/model_settings.config", PrusaSettings = "Metadata/Slic3r_PE_model.config", CustomGcode = "Metadata/custom_gcode_per_layer.xml";

    /// <summary>Writes a copy of the 3MF with filament numbers (object, part, feature, painted facets, layer changes) remapped
    /// through <paramref name="heads"/> (source slot i+1 -> head heads[i]+1) and every plate's settings carried to the U1
    /// (<see cref="U1PlateConversion.CarryPlateSettings"/>). Null <paramref name="heads"/>: only the plate settings change.</summary>
    public static void WriteRemapped(string source, string target, IReadOnlyList<int>? heads)
    {
        string Slot(string value) => heads is not null && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n) && n >= 1 && n <= heads.Count
            ? (heads[n - 1] + 1).ToString(CultureInfo.InvariantCulture) : value;
        var paints = new System.Collections.Concurrent.ConcurrentDictionary<string, string>(StringComparer.Ordinal);
        string Paint(string hex) => paints.GetOrAdd(hex, h => RemapPaint(h, s => s <= heads!.Count ? heads[s - 1] + 1 : 0));
        bool IsText(string name) => name == ModelSettings || heads is not null && (name is PrusaSettings or CustomGcode || name.EndsWith(".model", StringComparison.OrdinalIgnoreCase));
        byte[] Rewrite(string name, string xml)
        {
            if (name is ModelSettings or PrusaSettings)
            {
                if (heads is not null)
                {
                    xml = FilamentKey.Replace(xml, m => m.Groups[1].Value + (m.Groups[2].Value == "0" ? "0" : Slot(m.Groups[2].Value)) + m.Groups[3].Value);
                    if (name == ModelSettings && heads[0] != 0) xml = AddObjectFilament(xml, heads[0] + 1);
                }
                if (name == ModelSettings) xml = U1PlateConversion.CarryPlateSettings(xml, heads);
            }
            else if (name == CustomGcode) xml = ExtruderAttribute.Replace(xml, m => m.Groups[1].Value + Slot(m.Groups[2].Value) + m.Groups[3].Value);
            else xml = PaintAttribute.Replace(xml, m => m.Groups[1].Value + Paint(m.Groups[2].Value) + m.Groups[3].Value);
            return new UTF8Encoding(false).GetBytes(xml);
        }
        using var input = ZipFile.OpenRead(source);
        var entries = input.Entries;
        // Text entries are rewritten ahead on worker threads; output is still written in archive order, so the file is byte-identical
        // to a one-by-one rewrite.
        var texts = new List<int>();
        for (var i = 0; i < entries.Count; i++) if (IsText(entries[i].FullName)) texts.Add(i);
        var pending = new Task<byte[]>?[entries.Count];
        var started = 0;
        void StartNext()
        {
            if (started >= texts.Count) return;
            var index = texts[started++];
            var name = entries[index].FullName;
            pending[index] = Task.Run(() =>
            {
                using var own = ZipFile.OpenRead(source);
                var entry = own.Entries[index];
                if (entry.FullName != name) throw new InvalidDataException("The 3MF changed while it was rewritten.");
                string xml;
                using (var reader = new StreamReader(entry.Open(), Encoding.UTF8)) xml = reader.ReadToEnd();
                return Rewrite(name, xml);
            });
        }
        try
        {
            for (var k = 0; k < RewriteAhead; k++) StartNext();
            using var output = ZipFile.Open(target, ZipArchiveMode.Create);
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                var copy = output.CreateEntry(entry.FullName, CompressionLevel.Fastest);
                copy.LastWriteTime = entry.LastWriteTime;
                using var to = copy.Open();
                if (pending[i] is not { } rewritten) { using var from = entry.Open(); from.CopyTo(to); continue; }
                var bytes = rewritten.GetAwaiter().GetResult();
                pending[i] = null;
                StartNext();
                to.Write(bytes);
            }
        }
        finally
        {
            foreach (var left in pending)
                if (left is not null) try { left.Wait(); } catch (AggregateException) { }
        }
    }

    private const int RewriteAhead = 8;

    // An object without its own "extruder" prints with filament 1; after the remap filament 1 is on another head, so the object says so.
    private static string AddObjectFilament(string xml, int head) => ObjectSettings.Replace(xml, m =>
    {
        var end = xml.IndexOf("</object>", m.Index, StringComparison.Ordinal);
        var part = xml.IndexOf("<part", m.Index, StringComparison.Ordinal);
        var own = xml[(m.Index + m.Length)..(part >= 0 && (end < 0 || part < end) ? part : end < 0 ? xml.Length : end)];
        return own.Contains("key=\"extruder\"", StringComparison.Ordinal) ? m.Value
            : m.Value + "\n    <metadata key=\"extruder\" value=\"" + head.ToString(CultureInfo.InvariantCulture) + "\"/>";
    });

    /// <summary>A paint_color string with every leaf state s &gt;= 1 replaced by <paramref name="map"/>(s). The string is the
    /// TriangleSelector bitstream in nibbles, last character first; a node nibble holds 2 bits of split sides and, for a leaf, its state.</summary>
    public static string RemapPaint(string hex, Func<int, int> map)
    {
        var nibbles = new int[hex.Length];
        for (var i = 0; i < hex.Length; i++) nibbles[i] = Hex(hex[hex.Length - 1 - i]);
        var output = new List<int>(nibbles.Length + 2);
        var at = 0;
        while (at < nibbles.Length) Node();
        var text = new char[output.Count];
        for (var i = 0; i < output.Count; i++) text[output.Count - 1 - i] = "0123456789ABCDEF"[output[i]];
        return new string(text);

        void Node()
        {
            var code = Next();
            var sides = code & 0b11;
            if (sides != 0) { output.Add(code); for (var c = 0; c <= sides; c++) Node(); return; }
            var state = code >> 2;
            if (state == 3) { var n = Next(); while (n == 0b1111) { state += 15; n = Next(); } state += n; }
            var mapped = state == 0 ? 0 : Math.Max(0, map(state));
            if (mapped < 3) { output.Add(mapped << 2); return; }
            output.Add(0b1100);
            for (var rest = mapped - 3; ; rest -= 15) { if (rest >= 15) output.Add(0b1111); else { output.Add(rest); break; } }
        }
        int Next() => at < nibbles.Length ? nibbles[at++] : throw new InvalidDataException("A painted facet is truncated.");
    }

    private static int Hex(char c) => c is >= '0' and <= '9' ? c - '0' : c is >= 'A' and <= 'F' ? c - 'A' + 10 : c is >= 'a' and <= 'f' ? c - 'a' + 10
        : throw new InvalidDataException("A painted facet is not hexadecimal.");

    public static void PaintStates(string hex, ISet<int> states)
    {
        var at = hex.Length - 1;
        int Next() => at >= 0 ? Hex(hex[at--]) : throw new InvalidDataException("A painted facet is truncated.");
        void Node()
        {
            var code = Next();
            var sides = code & 0b11;
            if (sides != 0) { for (var c = 0; c <= sides; c++) Node(); return; }
            var state = code >> 2;
            if (state == 3) { var n = Next(); while (n == 0b1111) { state += 15; n = Next(); } state += n; }
            states.Add(state);
        }
        while (at >= 0) Node();
    }

    /// <summary>The source filaments of a 3MF with their use on its plates (objects on no plate do not count).</summary>
    public static U1MergeSource[] ReadSources(string path, EditorSession.ForeignProjectSettings settings, int count)
    {
        var parts = new long[count + 1];
        var faces = new long[count + 1];
        var painted = new long[count + 1];
        using var zip = ZipFile.OpenRead(path);
        var objectFilament = new Dictionary<string, int>(StringComparer.Ordinal);
        var partFilament = new Dictionary<(string, string), int>();
        HashSet<string>? plate = null;
        if (zip.GetEntry(ModelSettings) is { Length: < 64 * 1024 * 1024 } settingsEntry)
        {
            using var reader = XmlReader.Create(settingsEntry.Open(), new() { DtdProcessing = DtdProcessing.Prohibit });
            string? obj = null, part = null; var inPlate = false; var objectIds = new List<string>();
            while (reader.Read())
            {
                if (reader.NodeType == XmlNodeType.EndElement)
                {
                    if (reader.Name == "part") part = null;
                    else if (reader.Name == "object") obj = null;
                    else if (reader.Name == "plate") { plate ??= []; plate.UnionWith(objectIds); inPlate = false; }
                    continue;
                }
                if (reader.NodeType != XmlNodeType.Element) continue;
                switch (reader.Name)
                {
                    case "object": obj = reader.GetAttribute("id"); part = null; break;
                    case "part": part = reader.IsEmptyElement ? null : reader.GetAttribute("id"); break;
                    case "plate": inPlate = true; objectIds.Clear(); break;
                    case "metadata":
                        var key = reader.GetAttribute("key"); var value = reader.GetAttribute("value") ?? "";
                        if (inPlate) { if (key == "object_id") objectIds.Add(value); }
                        else if (key == "extruder" && obj is not null && int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
                        { if (part is null) objectFilament[obj] = n; else partFilament[(obj, part)] = n; }
                        break;
                }
            }
        }
        var roots = new List<(string Id, List<(string Path, string Id)> Meshes)>();
        var model = zip.GetEntry("3D/3dmodel.model");
        if (model is not null)
        {
            using var reader = XmlReader.Create(model.Open(), new() { DtdProcessing = DtdProcessing.Prohibit });
            List<(string, string)>? current = null; string? currentId = null; var build = new HashSet<string>(StringComparer.Ordinal);
            var all = new Dictionary<string, List<(string, string)>>(StringComparer.Ordinal);
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element) continue;
                switch (reader.LocalName)
                {
                    case "object": currentId = reader.GetAttribute("id") ?? ""; all[currentId] = current = []; break;
                    case "mesh": current?.Add(("3D/3dmodel.model", currentId!)); break;
                    case "component":
                        var sub = reader.GetAttribute("path", "http://schemas.microsoft.com/3dmanufacturing/production/2015/06") ?? reader.GetAttribute("p:path");
                        current?.Add(((sub ?? "/3D/3dmodel.model").TrimStart('/'), reader.GetAttribute("objectid") ?? "")); break;
                    case "item": if (reader.GetAttribute("objectid") is { } item) build.Add(item); break;
                }
            }
            foreach (var (id, meshes) in all) if (build.Contains(id) && (plate is null || plate.Contains(id))) roots.Add((id, meshes));
        }
        var wanted = roots.SelectMany(r => r.Meshes.Select(m => (Root: r.Id, m.Path, Mesh: m.Id))).ToArray();
        // Each model file is counted on its own worker thread; sums do not depend on order, and a failing file fails as in a one-by-one count.
        var files = wanted.Select(w => w.Path).Distinct(StringComparer.OrdinalIgnoreCase).Where(file => zip.GetEntry(file) is not null).ToArray();
        var counted = new (long[] Parts, long[] Faces, long[] Painted)?[files.Length];
        var failures = new System.Runtime.ExceptionServices.ExceptionDispatchInfo?[files.Length];
        var next = -1;
        var workers = Enumerable.Range(0, Math.Min(files.Length, Math.Clamp(Environment.ProcessorCount, 1, 8))).Select(_ => Task.Run(() =>
        {
            using var own = ZipFile.OpenRead(path);
            for (var k = Interlocked.Increment(ref next); k < files.Length; k = Interlocked.Increment(ref next))
            {
                try { counted[k] = CountFile(own.GetEntry(files[k])!, wanted, files[k], objectFilament, partFilament, count); }
                catch (Exception ex) { failures[k] = System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(ex); }
            }
        })).ToArray();
        Task.WaitAll(workers);
        for (var k = 0; k < files.Length; k++)
        {
            failures[k]?.Throw();
            for (var i = 0; i <= count; i++) { parts[i] += counted[k]!.Value.Parts[i]; faces[i] += counted[k]!.Value.Faces[i]; painted[i] += counted[k]!.Value.Painted[i]; }
        }
        return Enumerable.Range(0, count).Select(i => new U1MergeSource(i + 1,
            i < settings.Colours.Length ? settings.Colours[i] : "", i < settings.Types.Length ? settings.Types[i] : "",
            i < settings.Filaments.Length ? settings.Filaments[i] : "", (int)parts[i + 1], faces[i + 1], painted[i + 1])).ToArray();
    }

    private static (long[] Parts, long[] Faces, long[] Painted) CountFile(ZipArchiveEntry entry, (string Root, string Path, string Mesh)[] wanted, string file,
        Dictionary<string, int> objectFilament, Dictionary<(string, string), int> partFilament, int count)
    {
        var parts = new long[count + 1];
        var faces = new long[count + 1];
        var painted = new long[count + 1];
        {
            var inFile = wanted.Where(w => string.Equals(w.Path, file, StringComparison.OrdinalIgnoreCase)).ToArray();
            using var reader = XmlReader.Create(entry.Open(), new() { DtdProcessing = DtdProcessing.Prohibit });
            int filament = 1; var counting = false; var states = new HashSet<int>();
            while (reader.Read())
            {
                if (reader.NodeType != XmlNodeType.Element) continue;
                if (reader.LocalName == "object")
                {
                    var id = reader.GetAttribute("id") ?? "";
                    var owner = inFile.FirstOrDefault(w => w.Mesh == id);
                    counting = owner.Mesh is not null;
                    if (!counting) continue;
                    var root = owner.Root;
                    // Bambu numbers a part by its mesh object id (bbs_3mf.cpp: part id = the component's object id).
                    var own = objectFilament.TryGetValue(root, out var o) && o > 0 ? o : 1;
                    filament = partFilament.TryGetValue((root, id), out var p) && p > 0 ? p : own;
                    if (filament >= 1 && filament <= count) parts[filament]++;
                }
                else if (counting && reader.LocalName == "triangle")
                {
                    var paint = reader.GetAttribute("paint_color") ?? reader.GetAttribute("slic3rpe:mmu_segmentation");
                    if (string.IsNullOrEmpty(paint)) { if (filament >= 1 && filament <= count) faces[filament]++; continue; }
                    states.Clear();
                    try { PaintStates(paint, states); } catch (InvalidDataException) { states.Add(0); }
                    foreach (var s in states)
                    {
                        var f = s == 0 ? filament : s;
                        if (f < 1 || f > count) continue;
                        faces[f]++;
                        if (s != 0) painted[f]++;
                    }
                }
            }
        }
        return (parts, faces, painted);
    }
}
