using Avalonia.Media.Imaging;
using Vela.Application;
using Vela.Application.PrintHistory;
using Vela.Application.Upload;

namespace Vela.Desktop;

/// <summary>The local print history (D-HOME-004 2.3.1): when the print dialog opens, what the record needs of the project is taken (the
/// dialog is modal, the project does not change meanwhile); once the printer accepted the start request the record is written with the
/// head mapping, the printer's name and the start time. A failure to write is logged and never touches the print.</summary>
public sealed partial class MainWindow
{
    /// <summary>The project side of a print record, taken when the print dialog opens.</summary>
    internal sealed record PrintHistoryDraft(string? ProjectPath, string ProjectName, string ModelName, int PlateNumber, string PlateName,
        string PrinterModel, string BedType, string RemoteFileName, PrintJobSummary Summary, byte[]? Picture);

    internal PrintHistoryDraft CapturePrintHistoryDraft(PrintJobSummary summary, string remoteFileName, Bitmap? picture)
    {
        var snapshot = editor.Document.Snapshot();
        var project = snapshot.ProjectPath is { Length: > 0 } p && !ProjectCopies.IsCopy(p) ? Path.GetFullPath(p) : null;
        var plates = editor.Plates;
        var plateIndex = plates.Count == 0 ? 0 : Math.Clamp(editor.ActivePlateIndex, 0, plates.Count - 1);
        var plate = plates.Count == 0 ? null : plates[plateIndex];
        var objects = Vela.Desktop.Notifications.NotificationSources.Objects(snapshot.Geometry?.Json);
        var names = (plate is null ? objects.Select(o => o.Index) : plate.Members.Select(m => m.ObjectIndex)).Distinct()
            .Select(i => objects.FirstOrDefault(o => o.Index == i)?.Name).Where(n => !string.IsNullOrWhiteSpace(n)).Select(n => n!.Trim()).ToArray();
        var model = names.Length switch
        {
            0 => "",
            1 => names[0],
            _ => string.Format(System.Globalization.CultureInfo.CurrentCulture, LocalText.Get("{0} and {1} more"), names[0], names.Length - 1),
        };
        var bedValue = Config(BedTypeKey);
        var bed = bedTypeDefinition?.Enum?.FirstOrDefault(e => e.Value == bedValue) is { } choice && choice.Label.Length > 0 ? choice.Label : bedValue;
        byte[]? png = null;
        if (picture is not null)
        {
            try { using var stream = new MemoryStream(); picture.Save(stream); png = stream.ToArray(); }
            catch (Exception ex) when (ex is IOException or InvalidOperationException or ArgumentException or NotSupportedException)
            { Vela.Application.Diagnostics.AppLog.Warning("history", "print picture not kept: " + ex.Message); }
        }
        return new PrintHistoryDraft(project, project is null ? LocalText.Get("Untitled") : Path.GetFileNameWithoutExtension(project), model, plateIndex + 1,
            plate?.Name ?? "", CurrentPrinterName(snapshot) ?? "", bed, remoteFileName, summary, png);
    }

    /// <summary>The printer accepted the start: the record goes first in the history.</summary>
    internal void RecordPrintHistory(PrintHistoryDraft draft, PrinterAddress address, IReadOnlyList<FilamentHead> map, DateTimeOffset start)
    {
        try
        {
            var heads = map.GroupBy(m => m.Filament).ToDictionary(g => g.Key, g => g.First().Head);
            var filaments = System.Collections.Immutable.ImmutableArray.CreateRange(draft.Summary.UsedFilaments
                .Select(f => new PrintHistoryFilament(f.Index, f.Type, f.Color, Math.Round(f.UsedGrams, 2), heads.TryGetValue(f.Index, out var h) ? h : (int?)null)));
            var host = deviceMonitor is { } monitor && monitor.Address.PrinterKey == address.PrinterKey && monitor.Current.Info.Hostname is { Length: > 0 } name
                ? name : address.Host;
            var entry = new PrintHistoryEntry(Guid.NewGuid().ToString("N"), draft.ProjectPath, draft.ProjectName, draft.ModelName, draft.PlateNumber,
                draft.PlateName, address.PrinterKey, host, draft.PrinterModel, draft.BedType, draft.RemoteFileName, draft.Summary.EstimatedSeconds,
                start, null, PrintHistoryStatus.Printing, filaments);
            var added = PrintHistory.Add(entry, draft.Picture);
            if (!added.IsSuccess) Vela.Application.Diagnostics.AppLog.Warning("history", "print not recorded: " + added.ErrorCode + " " + added.Message);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {
            Vela.Application.Diagnostics.AppLog.Warning("history", "print not recorded: " + ex.Message);
        }
    }
}
