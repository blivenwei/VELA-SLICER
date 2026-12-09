using System.Runtime.Versioning;
using System.Text.Json;
using System.Text.Json.Nodes;
using Vela.Application;
using Vela.Application.Shell;
using Vela.Contracts;
using Vela.Localization;

namespace Vela.Desktop.Shell;

/// <summary>
/// The shell switches in preferences.json ("shell"): the protocol switch for <c>snapmaker-orca</c> and <c>Snapmaker_Orca</c>
/// (<see cref="SlicerLinks.OwnSchemes"/>, default off since 12-08; on for a user an earlier build registered it for), the .3mf / .stl
/// association (default off), bambustudio / orcaslicer links
/// (default off), plus the record of what this copy wrote (<see cref="ShellEntryRecord"/>). All registry work goes through
/// <see cref="ShellRegistration"/>.
/// </summary>
[SupportedOSPlatform("windows")]
internal sealed class ShellSettings
{
    internal const string Section = "shell";
    internal const string ProtocolDescription = "Vela Slicer.NET Protocol";
    internal const string FilesDescription = "Vela Slicer.NET project";
    /// <summary>A protocol an earlier build registered and the owner withdrew. Registry and record names ignore case, so this also
    /// names the lowercase key that build wrote. Only taken back at start-up.</summary>
    internal const string RetiredScheme = "U1-Orca";
    private readonly PreferencesTransactionStore store;
    private readonly ShellRegistration registry;

    internal ShellSettings(PreferencesTransactionStore store, ShellRegistration registry) { this.store = store; this.registry = registry; }

    internal static ShellSettings ForCurrentUser() =>
        new(new PreferencesTransactionStore(DataRoot.Preferences), ShellRegistration.ForCurrentUser(Environment.ProcessPath ?? Path.Combine(AppContext.BaseDirectory, "Vela.Desktop.exe")));

    internal ShellRegistration Registry => registry;

    internal sealed record State(bool Protocol, bool Files, IReadOnlyDictionary<string, bool> Schemes, Dictionary<string, ShellEntryRecord> Records);

    internal State Load()
    {
        var read = store.Read();
        var schemes = SlicerLinks.OtherSchemes.ToDictionary(s => s, _ => false, StringComparer.Ordinal);
        var records = new Dictionary<string, ShellEntryRecord>(StringComparer.OrdinalIgnoreCase);
        bool? protocolSet = null;
        bool files = false;
        if (read.Value?.Document is { } root && root.TryGetProperty(Section, out var shell) && shell.ValueKind == JsonValueKind.Object)
        {
            if (shell.TryGetProperty("protocol", out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False) protocolSet = p.GetBoolean();
            if (shell.TryGetProperty("files", out var f) && f.ValueKind is JsonValueKind.True or JsonValueKind.False) files = f.GetBoolean();
            if (shell.TryGetProperty("schemes", out var s) && s.ValueKind == JsonValueKind.Object)
                foreach (var scheme in SlicerLinks.OtherSchemes)
                    if (s.TryGetProperty(scheme, out var v) && v.ValueKind is JsonValueKind.True or JsonValueKind.False) schemes[scheme] = v.GetBoolean();
            if (shell.TryGetProperty("records", out var r) && r.ValueKind == JsonValueKind.Object)
                foreach (var entry in r.EnumerateObject())
                {
                    if (entry.Value.ValueKind != JsonValueKind.Object) continue;
                    var record = new ShellEntryRecord
                    {
                        Created = entry.Value.TryGetProperty("created", out var c) && c.ValueKind == JsonValueKind.True,
                        KeepOther = entry.Value.TryGetProperty("keep_other", out var k) && k.ValueKind == JsonValueKind.True,
                        Asked = entry.Value.TryGetProperty("asked", out var a) && a.ValueKind == JsonValueKind.True,
                    };
                    if (entry.Value.TryGetProperty("values", out var values) && values.ValueKind == JsonValueKind.Object)
                        foreach (var value in values.EnumerateObject())
                            if (value.Value.ValueKind == JsonValueKind.String && value.Name.Contains('|')) record.Values[value.Name] = value.Value.GetString()!;
                    // An answer "keep theirs" to the protocol question from an earlier build counts as the one question.
                    if (record.KeepOther && string.Equals(entry.Name, SlicerLinks.OwnScheme, StringComparison.OrdinalIgnoreCase)) record.Asked = true;
                    records[entry.Name] = record;
                }
        }
        return new(protocolSet ?? RegisteredByEarlierDefault(records), files, schemes, records);
    }

    /// <summary>An unset protocol switch is off (owner 12-08: nothing is registered without the user's choice). Exception for users of a
    /// build where the switch defaulted on: when this program's record shows it wrote one of the protocol's names, the switch was on
    /// and stays on.</summary>
    private static bool RegisteredByEarlierDefault(IReadOnlyDictionary<string, ShellEntryRecord> records) =>
        SlicerLinks.OwnSchemes.Any(s => records.TryGetValue(s, out var r) && (r.Created || r.Values.Count > 0));

    /// <summary>True when preferences.json holds an explicit protocol value (the user's or a migration's).</summary>
    private bool ProtocolStored() =>
        store.Read().Value?.Document is { } root && root.TryGetProperty(Section, out var shell) && shell.ValueKind == JsonValueKind.Object
        && shell.TryGetProperty("protocol", out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False;

    internal KernelResult Save(bool? protocol = null, bool? files = null, string? scheme = null, bool? schemeOn = null, IReadOnlyDictionary<string, ShellEntryRecord>? records = null, string? dropScheme = null)
    {
        var saved = store.Update(root =>
        {
            var shell = root[Section] as JsonObject ?? new JsonObject();
            root[Section] = shell;
            if (dropScheme is not null) (shell["schemes"] as JsonObject)?.Remove(dropScheme);
            if (protocol is { } p) shell["protocol"] = p;
            if (files is { } f) shell["files"] = f;
            if (scheme is not null && schemeOn is { } on)
            {
                var schemes = shell["schemes"] as JsonObject ?? new JsonObject();
                shell["schemes"] = schemes;
                schemes[scheme] = on;
            }
            if (records is not null)
            {
                var all = new JsonObject();
                foreach (var (name, record) in records)
                {
                    if (record.IsEmpty) continue;
                    var values = new JsonObject();
                    foreach (var (key, value) in record.Values) values[key] = value;
                    all[name] = new JsonObject { ["created"] = record.Created, ["keep_other"] = record.KeepOther, ["asked"] = record.Asked, ["values"] = values };
                }
                shell["records"] = all;
            }
            return new(ErrorCode.Success);
        });
        return saved.IsSuccess ? new(ErrorCode.Success) : new(saved.ErrorCode, saved.Message);
    }

    private static ShellEntryRecord Record(State state, string name)
    {
        if (!state.Records.TryGetValue(name, out var record)) state.Records[name] = record = new();
        return record;
    }

    internal string? OtherProtocolProgram(string scheme) =>
        // What the system uses (HKEY_CLASSES_ROOT): another program registered only for all users (HKLM) counts too.
        registry.ProtocolHandler(scheme) is { } exe && !registry.IsThisProgram(exe) && !registry.IsPreviousName(exe) && File.Exists(exe) ? exe : null;

    internal string? OtherFilesProgram()
    {
        foreach (var extension in ShellRegistration.FileExtensions)
            if (registry.FileHandler(extension) is { } exe && !registry.IsThisProgram(exe) && !registry.IsPreviousName(exe) && File.Exists(exe)) return exe;
        return null;
    }

    /// <summary>True when every name of the protocol switch points here in HKCU and is a complete protocol key (has "URL Protocol";
    /// an older build may have written only the command).</summary>
    internal bool ProtocolPointsHere() => SlicerLinks.OwnSchemes.All(Complete);

    private bool Complete(string scheme) => registry.ProtocolPointsHere(scheme) && registry.IsUrlProtocol(scheme);

    /// <summary>Every existing other program a name of the protocol switch points to (all named in the one question), or null.</summary>
    internal string? OtherProtocolProgram()
    {
        var others = SlicerLinks.OwnSchemes.Select(OtherProtocolProgram).OfType<string>().Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        return others.Length == 0 ? null : string.Join("; ", others);
    }

    /// <summary>
    /// Start-up: with the protocol switch on, its names are pointed here; a registration of another existing program is changed only
    /// after <paramref name="ask"/> agrees, and "keep it" is remembered (one answer for both names).
    /// Only for a data root from the platform rule (never --datadir, VELA_DATA_DIR or the source tree).
    /// </summary>
    internal KernelResult ApplyAtStartup(Func<string, bool> ask)
    {
        var state = Load();
        if (!state.Protocol || ProtocolPointsHere()) return new(ErrorCode.Success);
        var record = Record(state, SlicerLinks.OwnScheme);
        if (OtherProtocolProgram() is { } other)
        {
            // Asked at most once ever, whatever the answer; once asked, another program that holds or takes back the protocol keeps it
            // (no question, no silent re-take) until the user turns the switch on in the settings.
            if (record.Asked || record.KeepOther) return new(ErrorCode.Success);
            // Stored before the question is shown, so a failed save or an exit during the question never asks again.
            record.Asked = true;
            if (Save(records: state.Records) is { IsSuccess: false } unsaved) return unsaved;
            if (!ask(other)) { record.KeepOther = true; return Save(records: state.Records); }
        }
        record.KeepOther = false;
        var written = RegisterOwnSchemes(state);
        var saved = Save(records: state.Records);
        return written.IsSuccess ? saved : written;
    }

    /// <summary>The protocol switch changed in the settings. On is the user's explicit choice: both names are pointed here at once,
    /// without asking, also when another program holds them.</summary>
    internal KernelResult SetProtocol(bool on)
    {
        var state = Load();
        var record = Record(state, SlicerLinks.OwnScheme);
        KernelResult result = new(ErrorCode.Success);
        if (on)
        {
            record.KeepOther = false;
            result = RegisterOwnSchemes(state);
        }
        else
            foreach (var scheme in SlicerLinks.OwnSchemes)
                if (registry.UnregisterProtocol(scheme, Record(state, scheme)) is { IsSuccess: false } failed && result.IsSuccess) result = failed;
        // Off is always kept (start-up never re-registers what the user turned off). A name an off could not take back shows
        // the switch off (not every name is ours); turning it on and off again retries.
        var saved = Save(protocol: on, records: state.Records);
        return result.IsSuccess ? saved : result;
    }

    /// <summary>Points every name of the protocol switch here. An existing key only gets the command (its other values stay theirs);
    /// a missing key is created as the original writes it.</summary>
    private KernelResult RegisterOwnSchemes(State state)
    {
        KernelResult result = new(ErrorCode.Success);
        foreach (var scheme in SlicerLinks.OwnSchemes)
            if (!Complete(scheme)
                && registry.RegisterProtocol(scheme, ProtocolDescription, Record(state, scheme), commandOnly: true) is { IsSuccess: false } failed && result.IsSuccess)
                result = failed;
        return result;
    }

    /// <summary>
    /// Start-up migration: takes back the retired protocol (<see cref="RetiredScheme"/>) a previous build recorded, value by value and
    /// only while HKCU still points it at this program, and drops its record and the old checkbox value for
    /// <see cref="SlicerLinks.OwnScheme"/> (now the main switch). An old checkbox that was on turns the main switch on.
    /// Same data-root rule as <see cref="ApplyAtStartup"/>.
    /// </summary>
    internal KernelResult RemoveRetiredProtocol()
    {
        var removed = RemoveRetiredProtocolCore();
        if (!removed.IsSuccess) return removed;
        var kept = KeepProtocolOfEarlierDefault();
        return kept.IsSuccess ? MoveFilesFromPreviousName() : kept;
    }

    /// <summary>Start-up migration of the default change (owner 12-08): a switch never stored whose names an earlier build registered
    /// (<see cref="RegisteredByEarlierDefault"/>) is stored on, so it stays on whatever later happens to the record.</summary>
    internal KernelResult KeepProtocolOfEarlierDefault() =>
        !ProtocolStored() && Load().Protocol ? Save(protocol: true) : new(ErrorCode.Success);

    /// <summary>When the files switch is on and the association still opens this program under its name before the rename
    /// (Orca.Desktop.exe in this folder) or through an earlier ProgID (U1-Orca.1), it is pointed at the current executable and
    /// <see cref="ShellRegistration.ProgId"/>, and the earlier ProgID this program wrote is taken back.</summary>
    internal KernelResult MoveFilesFromPreviousName()
    {
        var state = Load();
        if (!state.Files) return new(ErrorCode.Success);
        var previousProgId = registry.FilesUsePreviousProgId();
        if (!previousProgId && !registry.FilesPointToPreviousName()) return new(ErrorCode.Success);
        var result = registry.AssociateFiles(state.Records, FilesDescription);
        if (result.IsSuccess && previousProgId) result = registry.RemovePreviousProgIds(state.Records);
        var saved = Save(records: state.Records);
        return result.IsSuccess ? saved : result;
    }

    private KernelResult RemoveRetiredProtocolCore()
    {
        var state = Load();
        var retired = state.Records.TryGetValue(RetiredScheme, out var record);
        if (retired)
        {
            var removed = registry.UnregisterProtocol(RetiredScheme, record!);
            if (!removed.IsSuccess) return removed;
            state.Records.Remove(RetiredScheme);
        }
        JsonElement old = default;
        var oldCheckbox = store.Read().Value?.Document is { } root && root.TryGetProperty(Section, out var shell) && shell.ValueKind == JsonValueKind.Object
            && shell.TryGetProperty("schemes", out var schemes) && schemes.ValueKind == JsonValueKind.Object && schemes.TryGetProperty(SlicerLinks.OwnScheme, out old);
        return retired || oldCheckbox
            ? Save(protocol: oldCheckbox && old.ValueKind == JsonValueKind.True ? true : null, records: retired ? state.Records : null, dropScheme: SlicerLinks.OwnScheme)
            : new(ErrorCode.Success);
    }

    internal async Task<KernelResult> SetFilesAsync(bool on, Func<string, Task<bool>> ask)
    {
        var state = Load();
        var record = Record(state, ShellRegistration.ProgId);
        KernelResult result;
        if (on)
        {
            if (OtherFilesProgram() is { } other && !await ask(other)) { record.KeepOther = true; return Save(files: false, records: state.Records); }
            record.KeepOther = false;
            result = registry.AssociateFiles(state.Records, FilesDescription);
        }
        else result = registry.DisassociateFiles(state.Records);
        var saved = Save(files: on && result.IsSuccess, records: state.Records);
        return result.IsSuccess ? saved : result;
    }

    /// <summary>An other-slicer checkbox: on writes this program's command in HKCU; off takes it back (blank when the key was theirs).</summary>
    internal KernelResult SetScheme(string scheme, bool on)
    {
        if (!SlicerLinks.OtherSchemes.Contains(scheme)) return new(ErrorCode.InvalidArgument);
        var state = Load();
        var record = Record(state, scheme);
        var result = on ? registry.RegisterProtocol(scheme, scheme, record, commandOnly: true) : registry.UnregisterProtocol(scheme, record, blankForeignKey: true);
        var saved = Save(scheme: scheme, schemeOn: on && result.IsSuccess, records: state.Records);
        return result.IsSuccess ? saved : result;
    }

    internal string HandlerText(string scheme)
    {
        var exe = registry.ProtocolHandler(scheme);
        if (exe is null) return LocalText.Get("none");
        if (registry.IsThisProgram(exe)) return LocalText.Get("this software");
        return File.Exists(exe) ? Path.GetFileName(exe) : LocalText.Get("(program no longer exists)");
    }
}
