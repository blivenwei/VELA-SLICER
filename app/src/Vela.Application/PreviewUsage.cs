using System.Collections.Concurrent;
using Vela.Contracts;
namespace Vela.Application;

/// <summary>The print statistics the original preview legend reads, derived from the slice's preview records: filament per
/// category (extrusion moves only; support / support interface / support transition = support, wipe tower = tower, anything
/// else = model); a filament change counts when a filament was already loaded, an extruder change when the physical head differs
/// from the previous one; prepare time = moves under the ;TYPE:Custom tag before the first G1. SliceCore keeps the start
/// template's time in the preview total only, so the difference between the total and the record times is added to the prepare
/// time. A filament (head) in use before the first tool-change record counts as loaded. Amounts are filament millimetres per
/// logical filament; the caller converts with the filament's diameter and density.</summary>
public sealed record PreviewUsage(
    IReadOnlyDictionary<int, double> ModelMm, IReadOnlyDictionary<int, double> SupportMm, IReadOnlyDictionary<int, double> TowerMm,
    IReadOnlyDictionary<(int Role, int Filament), double> RoleMm, long FilamentChanges, long ToolChanges, double PrepareSeconds)
{
    private static readonly ConcurrentDictionary<(string Path, long Length, DateTime Written), PreviewUsage?> Cache = new();

    public static PreviewUsage? Read(string path)
    {
        try
        {
            var file = new FileInfo(path);
            if (!file.Exists) return null;
            var key = (file.FullName, file.Length, file.LastWriteTimeUtc);
            if (Cache.TryGetValue(key, out var known)) return known;
            var usage = Compute(path);
            if (Cache.Count > 32) Cache.Clear();
            Cache[key] = usage;
            return usage;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or ArgumentException) { return null; }
    }

    private static PreviewUsage Compute(string path)
    {
        var model = new Dictionary<int, double>(); var support = new Dictionary<int, double>(); var tower = new Dictionary<int, double>();
        var roles = new Dictionary<(int, int), double>();
        long filamentChanges = 0, toolChanges = 0;
        int filament = -1, head = -1;
        double prepare = 0, recordSeconds = 0;
        bool? preparing = null;   // null: no role seen yet
        using var reader = PreviewExchange.Open(path);
        var page = new PreviewMove[PreviewExchange.MaximumPageRecords];
        for (ulong first = 0; first < reader.Info.MoveCount;)
        {
            var count = reader.ReadPage(first, page);
            if (count == 0) break;
            first += (ulong)count;
            foreach (ref readonly var move in page.AsSpan(0, count))
            {
                recordSeconds += move.TimeNormal;
                if (move.MoveType != PreviewMoveType.ToolChange && move.MoveType != PreviewMoveType.Noop)
                {
                    if (filament == -1 && move.MoveType == PreviewMoveType.Extrude) filament = move.LogicalExtruderId;
                    if (head == -1 && (move.Flags & PreviewFlags.PhysicalToolUnknown) == 0) head = move.PhysicalToolId;
                }
                if (move.ExtrusionRole != PreviewRole.None)
                    preparing = preparing switch
                    {
                        null => move.ExtrusionRole == PreviewRole.Custom,
                        true => move.ExtrusionRole == PreviewRole.Custom,
                        false => false,
                    };
                if (preparing == true) prepare += move.TimeNormal;
                if (move.MoveType == PreviewMoveType.ToolChange)
                {
                    if (move.LogicalExtruderId != filament)
                    {
                        if (filament != -1) filamentChanges++;
                        filament = move.LogicalExtruderId;
                    }
                    bool known = (move.Flags & PreviewFlags.PhysicalToolUnknown) == 0;
                    if (known && move.PhysicalToolId != head)
                    {
                        if (head != -1) toolChanges++;
                        head = move.PhysicalToolId;
                    }
                    continue;
                }
                if (move.MoveType != PreviewMoveType.Extrude || move.DeltaExtruder <= 0) continue;
                int id = move.LogicalExtruderId;
                var target = move.ExtrusionRole switch
                {
                    PreviewRole.SupportMaterial or PreviewRole.SupportMaterialInterface or PreviewRole.SupportTransition => support,
                    PreviewRole.WipeTower => tower,
                    _ => model,
                };
                target[id] = target.GetValueOrDefault(id) + move.DeltaExtruder;
                var roleKey = ((int)move.ExtrusionRole, id);
                roles[roleKey] = roles.GetValueOrDefault(roleKey) + move.DeltaExtruder;
            }
        }
        var unassigned = reader.Info.NormalTimeSeconds - recordSeconds;
        return new(model, support, tower, roles, filamentChanges, toolChanges, prepare + (unassigned > 0.001 ? unassigned : 0));
    }
}
