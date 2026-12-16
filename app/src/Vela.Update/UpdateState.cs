using System.Globalization;
using System.Text.Json;
namespace Vela.Update;

/// <summary>What the updater reports to the next run of the app: "updated", "rolled-back" (the new version did not start, or its check
/// failed), "failed" (nothing changed), "cancelled" (the user declined the administrator prompt or closed the wait).</summary>
public sealed record UpdateOutcome(string Result, string? From, string? To, string? Reason, string AtUtc)
{
    public const string Updated = "updated", RolledBack = "rolled-back", Failed = "failed", Cancelled = "cancelled";
}

/// <summary>Small files of the state folder (<see cref="UpdateLayout"/>) the app and the updater exchange.</summary>
public static class UpdateState
{
    public static void WriteOutcome(string stateFolder, UpdateOutcome outcome)
    {
        Directory.CreateDirectory(stateFolder);
        Write(Path.Combine(stateFolder, UpdateLayout.OutcomeFile), w =>
        {
            w.WriteString("result", outcome.Result);
            if (outcome.From is not null) w.WriteString("from", outcome.From);
            if (outcome.To is not null) w.WriteString("to", outcome.To);
            if (outcome.Reason is not null) w.WriteString("reason", outcome.Reason);
            w.WriteString("at_utc", outcome.AtUtc);
        });
    }

    public static UpdateOutcome Outcome(string result, UpdateVersion? from, UpdateVersion? to, string? reason) =>
        new(result, from?.ToString(), to?.ToString(), reason, DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));

    /// <summary>Reads and deletes the outcome (it is shown once); null when there is none.</summary>
    public static UpdateOutcome? TakeOutcome(string stateFolder)
    {
        var path = Path.Combine(stateFolder, UpdateLayout.OutcomeFile);
        try
        {
            if (!File.Exists(path) || new FileInfo(path).Length > 64 * 1024) return null;
            UpdateOutcome? outcome = null;
            try
            {
                using var document = JsonDocument.Parse(File.ReadAllBytes(path));
                var r = document.RootElement;
                string? S(string n) => r.ValueKind == JsonValueKind.Object && r.TryGetProperty(n, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;
                outcome = S("result") is { } result ? new UpdateOutcome(result, S("from"), S("to"), S("reason"), S("at_utc") ?? "") : null;
            }
            catch (JsonException) { }
            File.Delete(path);
            return outcome;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>The app of <paramref name="version"/> has started and shown its window after an update.</summary>
    public static void WriteConfirmed(string stateFolder, UpdateVersion version)
    {
        Directory.CreateDirectory(stateFolder);
        Write(Path.Combine(stateFolder, UpdateLayout.ConfirmedFile), w =>
        {
            w.WriteString("version", version.ToString());
            w.WriteString("at_utc", DateTime.UtcNow.ToString("o", CultureInfo.InvariantCulture));
        });
    }

    public static bool IsConfirmed(string stateFolder, UpdateVersion version)
    {
        try
        {
            var path = Path.Combine(stateFolder, UpdateLayout.ConfirmedFile);
            if (!File.Exists(path) || new FileInfo(path).Length > 4096) return false;
            using var document = JsonDocument.Parse(File.ReadAllBytes(path));
            return document.RootElement.ValueKind == JsonValueKind.Object && document.RootElement.TryGetProperty("version", out var v) && v.ValueKind == JsonValueKind.String
                && UpdateVersion.TryParse(v.GetString(), out var c) && c == version;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { return false; }
    }

    private static void Write(string path, Action<Utf8JsonWriter> body)
    {
        var temp = path + ".tmp";
        using (var file = new FileStream(temp, FileMode.Create, FileAccess.Write, FileShare.None))
        using (var w = new Utf8JsonWriter(file, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartObject();
            body(w);
            w.WriteEndObject();
        }
        File.Move(temp, path, overwrite: true);
    }
}
