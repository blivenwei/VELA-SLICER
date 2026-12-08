using Vela.Contracts;

namespace Vela.Rendering.WebGpu.PreviewModel;

// C# port of the preview semantics of libvgcode; source of truth is native/rendering (conversion.cpp, vendor/libvgcode). Any
// change there must be mirrored here; the consistency tests compare this port with the native GLES viewer.

/// <summary>libvgcode EGCodeExtrusionRole ordinals (they diverge from the native PreviewRole after TopSolidInfill).</summary>
public enum LibRole : byte
{
    None, Perimeter, ExternalPerimeter, OverhangPerimeter, InternalInfill, SolidInfill, TopSolidInfill, Ironing,
    BridgeInfill, GapFill, Skirt, SupportMaterial, SupportMaterialInterface, WipeTower, Custom,
    BottomSurface, InternalBridgeInfill, Brim, SupportTransition, Mixed, Count
}

public enum OptionType : byte { Travels, Wipes, Retractions, Unretractions, Seams, ToolChanges, ColorChanges, PausePrints, CustomGCodes, Count }

/// <summary>The libvgcode vertex sequence (PathVertex) of one preview, structure of arrays. Vertex i is the end of a move; a line
/// runs from vertex i to i+1 when <see cref="IsValidLine"/> says so.</summary>
public sealed class PathVertices
{
    public int Count { get; private set; }
    public float[] Position = [];              // xyz per vertex (move end; not yet pushed down by half height)
    public float[] Height = [], Width = [], Feedrate = [], ActualFeedrate = [], Mm3PerMm = [], FanSpeed = [], Temperature = [];
    public float[] PressureAdvance = [], Acceleration = [], Jerk = [], TimeNormal = [], TimeStealth = [];
    public PreviewMoveType[] Type = [];
    public LibRole[] Role = [];
    /// <summary>LayerId: the layer the vertex belongs to (never lower than the one before). RawLayerId: the id the snapshot carries
    /// (lower after a pause); libvgcode uses it for a layer's first vertex, range ends and layer time / colour print colouring.</summary>
    public uint[] GcodeId = [], LayerId = [], RawLayerId = [];
    public byte[] ExtruderId = [], ColorId = [];
    public PreviewInfo Info { get; private set; }

    private void Grow(int capacity)
    {
        void Resize<T>(ref T[] array, int scale = 1) => Array.Resize(ref array, capacity * scale);
        Resize(ref Position, 3); Resize(ref Height); Resize(ref Width); Resize(ref Feedrate); Resize(ref ActualFeedrate);
        Resize(ref Mm3PerMm); Resize(ref FanSpeed); Resize(ref Temperature); Resize(ref PressureAdvance); Resize(ref Acceleration);
        Resize(ref Jerk); Resize(ref TimeNormal); Resize(ref TimeStealth); Resize(ref Type); Resize(ref Role); Resize(ref GcodeId);
        Resize(ref LayerId); Resize(ref RawLayerId); Resize(ref ExtruderId); Resize(ref ColorId);
    }

    public static PathVertices Allocate(int count)
    {
        var v = new PathVertices();
        v.Grow(count);
        v.RawLayerId = v.LayerId;
        v.Count = count;
        return v;
    }

    public static LibRole MapRole(PreviewRole role) => role switch
    {
        PreviewRole.None => LibRole.None, PreviewRole.Perimeter => LibRole.Perimeter, PreviewRole.ExternalPerimeter => LibRole.ExternalPerimeter,
        PreviewRole.OverhangPerimeter => LibRole.OverhangPerimeter, PreviewRole.InternalInfill => LibRole.InternalInfill,
        PreviewRole.SolidInfill => LibRole.SolidInfill, PreviewRole.TopSolidInfill => LibRole.TopSolidInfill,
        PreviewRole.BottomSurface => LibRole.BottomSurface, PreviewRole.Ironing => LibRole.Ironing, PreviewRole.BridgeInfill => LibRole.BridgeInfill,
        PreviewRole.InternalBridgeInfill => LibRole.InternalBridgeInfill, PreviewRole.GapFill => LibRole.GapFill, PreviewRole.Skirt => LibRole.Skirt,
        PreviewRole.Brim => LibRole.Brim, PreviewRole.SupportMaterial => LibRole.SupportMaterial,
        PreviewRole.SupportMaterialInterface => LibRole.SupportMaterialInterface, PreviewRole.SupportTransition => LibRole.SupportTransition,
        PreviewRole.WipeTower => LibRole.WipeTower, PreviewRole.Custom => LibRole.Custom, PreviewRole.Mixed => LibRole.Mixed,
        _ => throw new InvalidDataException("Unsupported native extrusion role " + role)
    };

    public static OptionType ToOption(PreviewMoveType type) => type switch
    {
        PreviewMoveType.Travel => OptionType.Travels, PreviewMoveType.Wipe => OptionType.Wipes, PreviewMoveType.Retract => OptionType.Retractions,
        PreviewMoveType.Unretract => OptionType.Unretractions, PreviewMoveType.Seam => OptionType.Seams, PreviewMoveType.ToolChange => OptionType.ToolChanges,
        PreviewMoveType.ColorChange => OptionType.ColorChanges, PreviewMoveType.PausePrint => OptionType.PausePrints,
        PreviewMoveType.CustomGcode => OptionType.CustomGCodes, _ => OptionType.Count
    };

    /// <summary>A line i→i+1 exists when the next vertex has the same move type, a different position, and the type is not a seam.</summary>
    public bool IsValidLine(int i)
    {
        if (i + 1 >= Count || Type[i + 1] != Type[i] || Type[i] == PreviewMoveType.Seam) return false;
        return Position[3 * i] != Position[3 * i + 3] || Position[3 * i + 1] != Position[3 * i + 4] || Position[3 * i + 2] != Position[3 * i + 5];
    }

    /// <summary>convert_file over a PreviewExchange snapshot: skips the native dummy first move, inserts the phantom start vertex of
    /// travels, wipes and extrusions exactly as LibVGCodeWrapper::convert, keeps internal-only speed samples.
    /// <paramref name="toolCount"/> / <paramref name="colorPrintCount"/> are the palette sizes the native ids must stay within.
    /// Throws InvalidDataException on the same inputs the native converter refuses.</summary>
    public static PathVertices Load(string path, int toolCount, int colorPrintCount, int maxVertices = int.MaxValue)
    {
        using var reader = PreviewExchange.Open(path);
        var info = reader.Info;
        var result = new PathVertices { Info = info };
        result.Grow((int)Math.Min((ulong)Math.Min(maxVertices, 64 * 1024 * 1024), Math.Max(16UL, info.MoveCount * 8 / 5)));
        PreviewMove previous = default;
        var havePrevious = false;
        uint lastLayer = 0;
        // Two page buffers in turn: the next page is read (and validated) on the thread pool while this one is converted (no 7 MB page
        // allocation per 65536 records: a 1.7 GB preview would otherwise leave gigabytes of large-object garbage).
        var buffers = new[] { new PreviewMove[PreviewExchange.MaximumPageRecords], new PreviewMove[PreviewExchange.MaximumPageRecords] };
        var turn = 0;
        var pending = info.MoveCount > 0 ? Task.Run(() => reader.ReadPage(0, buffers[0])) : null;
        for (ulong first = 0; first < info.MoveCount;)
        {
            var page = buffers[turn].AsSpan(0, pending!.GetAwaiter().GetResult());
            var next = first + (ulong)page.Length;
            var nextBuffer = buffers[turn ^ 1];
            pending = next < info.MoveCount ? Task.Run(() => reader.ReadPage(next, nextBuffer)) : null;
            turn ^= 1;
            foreach (var read in page)
            {
                // As libvgcode Layers::update: a move of the next layer opens it, any other one goes to the current last layer and the layers
                // never go back (a pause re-sends a lower layer's move); only a skipped layer is invalid.
                var move = read;
                var raw = read.LayerId;
                if (move.LayerId > lastLayer + 1) throw new InvalidDataException("Invalid preview record/layer order");
                if (move.LayerId < lastLayer) move.LayerId = lastLayer;
                lastLayer = move.LayerId;
                if (!havePrevious)
                {
                    if (move.MoveType != PreviewMoveType.Noop || move.LayerId != 0) throw new InvalidDataException("Preview first move is not native dummy");
                    previous = move; havePrevious = true; continue;
                }
                if (move.LogicalExtruderId >= toolCount || move.ColorId >= colorPrintCount)
                    throw new InvalidDataException("Explicit palette does not cover native color/tool id");
                var option = ToOption(move.MoveType);
                if (option is OptionType.Count or OptionType.Travels or OptionType.Wipes)
                {
                    if (result.Count == 0 || previous.MoveType != move.MoveType || previous.ExtrusionRole != move.ExtrusionRole
                        || previous.Mm3PerMm != move.Mm3PerMm || previous.Acceleration != move.Acceleration || previous.Jerk != move.Jerk)
                    {
                        result.Add(move, raw, maxVertices);
                        var p = result.Count - 1;
                        result.Position[3 * p] = previous.EndX; result.Position[3 * p + 1] = previous.EndY; result.Position[3 * p + 2] = previous.EndZ;
                        result.ActualFeedrate[p] = previous.ActualFeedrate; result.TimeNormal[p] = 0; result.TimeStealth[p] = 0;
                    }
                }
                result.Add(move, raw, maxVertices);
                previous = move;
            }
            first += (ulong)page.Length;
        }
        if (result.Count < result.Height.Length * 9L / 10) result.Grow(result.Count);
        return result;
    }

    private void Add(in PreviewMove m, uint rawLayer, int maxVertices)
    {
        if (Count >= maxVertices) throw new InvalidDataException("Converted vertex limit exceeded");
        if (Count == Height.Length) Grow(Math.Max(16, Count + Count / 4));
        var i = Count++;
        Position[3 * i] = m.EndX; Position[3 * i + 1] = m.EndY; Position[3 * i + 2] = m.EndZ;
        Height[i] = m.Height; Width[i] = m.Width; Feedrate[i] = m.Feedrate; ActualFeedrate[i] = m.ActualFeedrate; Mm3PerMm[i] = m.Mm3PerMm;
        FanSpeed[i] = m.FanSpeed; Temperature[i] = m.Temperature; PressureAdvance[i] = m.PressureAdvance; Acceleration[i] = m.Acceleration;
        Jerk[i] = m.Jerk; TimeNormal[i] = m.TimeNormal; TimeStealth[i] = m.TimeStealth; Type[i] = m.MoveType; Role[i] = MapRole(m.ExtrusionRole);
        GcodeId[i] = m.GcodeId; LayerId[i] = m.LayerId; RawLayerId[i] = rawLayer; ExtruderId[i] = m.LogicalExtruderId; ColorId[i] = m.ColorId;
    }
}
