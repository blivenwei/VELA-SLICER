using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using Microsoft.Win32;
using Vela.Contracts;
namespace Vela.Application.Shell;

/// <summary>What this program wrote below one HKCU class key: whether it created the key, and each value it wrote
/// ("<c>subkey|name</c>") with its text.</summary>
public sealed class ShellEntryRecord
{
    public bool Created { get; set; }
    public Dictionary<string, string> Values { get; set; } = new(StringComparer.OrdinalIgnoreCase);
    /// <summary>The user said "keep the other program" when asked once; never asked again.</summary>
    public bool KeepOther { get; set; }
    /// <summary>The start-up question about another program was shown (at most once ever, whatever the answer).</summary>
    public bool Asked { get; set; }
    public bool IsEmpty => !Created && Values.Count == 0 && !KeepOther && !Asked;
}

/// <summary>
/// The only code that writes the registry: URL protocols and file associations, only below HKCU\Software\Classes (the classes root is a
/// parameter so tests use a private subkey). Writes follow Snapmaker Orca GUI_App. Removal takes back only what this program wrote and
/// what still equals it; a key that points to another program is left alone.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class ShellRegistration
{
    /// <summary>ProgID shared by every copy of this software (ASCII internal id).</summary>
    public const string ProgId = "Vela.Slicer.1";
    /// <summary>ProgIDs earlier builds wrote for .3mf / .stl (owner 12-08: renamed from U1-Orca.1). A user whose files switch is on is
    /// moved to <see cref="ProgId"/> at start-up and the old ProgID this program wrote is taken back.</summary>
    public static readonly IReadOnlyList<string> PreviousProgIds = Array.AsReadOnly(new[] { "U1-Orca.1" });
    public static readonly IReadOnlyList<string> FileExtensions = Array.AsReadOnly(new[] { ".3mf", ".stl" });
    private const string CommandKey = @"shell\open\command";
    private readonly RegistryKey classes;
    private readonly RegistryKey view;
    public string ExecutablePath { get; }

    /// <param name="classes">Writable classes root (HKCU\Software\Classes; tests: a private subkey).</param>
    /// <param name="view">What the system reads when it opens a link or file (HKEY_CLASSES_ROOT; tests: the same subkey).</param>
    public ShellRegistration(RegistryKey classes, RegistryKey view, string executablePath)
    {
        this.classes = classes ?? throw new ArgumentNullException(nameof(classes));
        this.view = view ?? throw new ArgumentNullException(nameof(view));
        ExecutablePath = Path.GetFullPath(executablePath);
    }

    public static ShellRegistration ForCurrentUser(string executablePath) =>
        new(Registry.CurrentUser.CreateSubKey(@"Software\Classes", writable: true), Registry.ClassesRoot, executablePath);

    public string Command => "\"" + ExecutablePath + "\" \"%1\"";

    public static string? ExecutableOf(string? command)
    {
        if (string.IsNullOrWhiteSpace(command)) return null;
        var text = Environment.ExpandEnvironmentVariables(command.Trim());
        string exe;
        if (text.StartsWith('"'))
        {
            var end = text.IndexOf('"', 1);
            exe = end > 1 ? text[1..end] : text[1..];
        }
        else
        {
            var space = text.IndexOf(' ');
            exe = space > 0 ? text[..space] : text;
        }
        return exe.Length == 0 ? null : exe;
    }

    public bool IsThisProgram(string? exe)
    {
        if (exe is null) return false;
        try { return string.Equals(Path.GetFullPath(exe), ExecutablePath, StringComparison.OrdinalIgnoreCase); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    /// <summary>Executable names before the rename to Vela: a registration pointing to one in this program's own folder is moved to the
    /// new name, never treated as another program.</summary>
    public static readonly IReadOnlyList<string> PreviousExecutableNames = Array.AsReadOnly(new[] { "Orca.Desktop.exe" });

    public bool IsPreviousName(string? exe)
    {
        if (exe is null) return false;
        try
        {
            var full = Path.GetFullPath(exe);
            return string.Equals(Path.GetDirectoryName(full), Path.GetDirectoryName(ExecutablePath), StringComparison.OrdinalIgnoreCase)
                && PreviousExecutableNames.Contains(Path.GetFileName(full), StringComparer.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return false; }
    }

    public bool FilesPointToPreviousName() => IsPreviousName(ExecutableOf(ReadCommand(classes, ProgId)));

    /// <summary>True when an extension in HKCU still names an earlier ProgID (<see cref="PreviousProgIds"/>) whose command opens this
    /// program (or its name before the rename).</summary>
    public bool FilesUsePreviousProgId()
    {
        foreach (var extension in FileExtensions)
        {
            using var key = classes.OpenSubKey(extension);
            if (key?.GetValue(null) is string progId && PreviousProgIds.Contains(progId, StringComparer.OrdinalIgnoreCase) && OpensHere(progId)) return true;
        }
        return false;
    }

    private bool OpensHere(string progId) => ExecutableOf(ReadCommand(classes, progId)) is { } exe && (IsThisProgram(exe) || IsPreviousName(exe));

    /// <summary>Takes back each earlier ProgID while it still opens this program: the values this program wrote (its record) go, and the key
    /// when this program created it and it is empty. One that opens another copy is left to that copy. Its record is dropped either way.</summary>
    public KernelResult RemovePreviousProgIds(IDictionary<string, ShellEntryRecord> records)
    {
        try
        {
            foreach (var progId in PreviousProgIds)
            {
                if (OpensHere(progId) && records.TryGetValue(progId, out var record)) RemoveWritten(progId, record);
                records.Remove(progId);
            }
            NotifyAssociationsChanged();
            return new(ErrorCode.Success);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { return new(ErrorCode.IoError, ex.Message); }
    }

    public string? ProtocolHandler(string scheme) => ExecutableOf(ReadCommand(view, scheme));

    public string? OwnProtocolHandler(string scheme) => ExecutableOf(ReadCommand(classes, scheme));

    public string? FileHandler(string extension)
    {
        using var ext = view.OpenSubKey(extension);
        return ext?.GetValue(null) is string progId && progId.Length > 0 ? ExecutableOf(ReadCommand(view, progId)) : null;
    }

    public bool IsUrlProtocol(string scheme) { using var key = classes.OpenSubKey(scheme); return key?.GetValue("URL Protocol") is not null; }

    public bool ProtocolPointsHere(string scheme) => IsThisProgram(OwnProtocolHandler(scheme));

    public bool FilesPointHere()
    {
        if (!IsThisProgram(ExecutableOf(ReadCommand(classes, ProgId)))) return false;
        foreach (var extension in FileExtensions)
        {
            using var key = classes.OpenSubKey(extension);
            if (key?.GetValue(null) as string != ProgId) return false;
        }
        return true;
    }

    /// <summary>Points <paramref name="scheme"/> at this program in HKCU. A missing key gets the reference's values; an existing one only the
    /// command (<paramref name="commandOnly"/>) and "URL Protocol" when it lacks it (without it Windows does not treat the key as a
    /// protocol).</summary>
    public KernelResult RegisterProtocol(string scheme, string description, ShellEntryRecord record, bool commandOnly = false)
    {
        try
        {
            var existed = Exists(classes, scheme);
            using var key = classes.CreateSubKey(scheme, writable: true);
            if (!existed) { record.Created = true; }
            if (!existed || !commandOnly)
            {
                Write(key, "", "", "URL:" + description, record);
                Write(key, "", "URL Protocol", "", record);
            }
            else if (key.GetValue("URL Protocol") is null) Write(key, "", "URL Protocol", "", record);
            Write(key, CommandKey, "", Command, record);
            return new(ErrorCode.Success);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { return new(ErrorCode.IoError, ex.Message); }
    }

    /// <summary>Takes the protocol back when HKCU still points it here. <paramref name="blankForeignKey"/>: a key this program did not create
    /// keeps existing with an empty command, as OrcaSlicer <c>disassociate_url</c>; else written values go and empty keys are deleted.</summary>
    public KernelResult UnregisterProtocol(string scheme, ShellEntryRecord record, bool blankForeignKey = false)
    {
        try
        {
            if (!ProtocolPointsHere(scheme)) { record.Values.Clear(); record.Created = false; return new(ErrorCode.Success); }
            if (blankForeignKey && !record.Created)
            {
                // A "URL Protocol" this program added goes again, before the command is blanked, so a failure leaves the command pointing here and
                // the removal can be retried.
                if (record.Values.TryGetValue("|URL Protocol", out var added))
                    using (var key = classes.OpenSubKey(scheme, writable: true))
                        if (key?.GetValue("URL Protocol") is string current && current == added) key.DeleteValue("URL Protocol", throwOnMissingValue: false);
                using var command = classes.OpenSubKey(scheme + "\\" + CommandKey, writable: true);
                command?.SetValue("", "");
                record.Values.Clear();
                return new(ErrorCode.Success);
            }
            RemoveWritten(scheme, record);
            return new(ErrorCode.Success);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { return new(ErrorCode.IoError, ex.Message); }
    }

    public KernelResult AssociateFiles(IDictionary<string, ShellEntryRecord> records, string description)
    {
        try
        {
            var progRecord = RecordOf(records, ProgId);
            if (!Exists(classes, ProgId)) progRecord.Created = true;
            using (var prog = classes.CreateSubKey(ProgId, writable: true))
            {
                Write(prog, "", "", description, progRecord);
                Write(prog, CommandKey, "", Command, progRecord);
            }
            foreach (var extension in FileExtensions)
            {
                var record = RecordOf(records, extension);
                if (!Exists(classes, extension)) record.Created = true;
                using var key = classes.CreateSubKey(extension, writable: true);
                Write(key, "", "", ProgId, record);
            }
            NotifyAssociationsChanged();
            return new(ErrorCode.Success);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { return new(ErrorCode.IoError, ex.Message); }
    }

    /// <summary>Takes the association back only when the shared ProgID points to this copy (another copy may have re-pointed it).</summary>
    public KernelResult DisassociateFiles(IDictionary<string, ShellEntryRecord> records)
    {
        try
        {
            if (!IsThisProgram(ExecutableOf(ReadCommand(classes, ProgId))))
            {
                foreach (var name in FileExtensions.Append(ProgId)) if (records.TryGetValue(name, out var stale)) { stale.Values.Clear(); stale.Created = false; }
                return new(ErrorCode.Success);
            }
            foreach (var extension in FileExtensions)
            {
                var record = RecordOf(records, extension);
                using (var key = classes.OpenSubKey(extension, writable: true))
                    if (key?.GetValue(null) as string == ProgId) key.DeleteValue("", throwOnMissingValue: false);
                record.Values.Clear();
                if (record.Created) DeleteIfEmpty(extension);
                record.Created = false;
            }
            RemoveWritten(ProgId, RecordOf(records, ProgId));
            NotifyAssociationsChanged();
            return new(ErrorCode.Success);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or System.Security.SecurityException) { return new(ErrorCode.IoError, ex.Message); }
    }

    private static ShellEntryRecord RecordOf(IDictionary<string, ShellEntryRecord> records, string name)
    {
        if (!records.TryGetValue(name, out var record)) records[name] = record = new();
        return record;
    }

    private static bool Exists(RegistryKey root, string name) { using var key = root.OpenSubKey(name); return key is not null; }

    private static string? ReadCommand(RegistryKey root, string name)
    {
        using var key = root.OpenSubKey(name + "\\" + CommandKey);
        return key?.GetValue(null) as string;
    }

    private static void Write(RegistryKey key, string subkey, string name, string value, ShellEntryRecord record)
    {
        if (subkey.Length == 0) key.SetValue(name, value);
        else { using var sub = key.CreateSubKey(subkey, writable: true); sub.SetValue(name, value); }
        record.Values[subkey + "|" + name] = value;
    }

    private void RemoveWritten(string name, ShellEntryRecord record)
    {
        using (var root = classes.OpenSubKey(name, writable: true))
        {
            if (root is not null)
                foreach (var (path, written) in record.Values)
                {
                    var bar = path.IndexOf('|');
                    var subkey = path[..bar];
                    var valueName = path[(bar + 1)..];
                    using var key = subkey.Length == 0 ? null : root.OpenSubKey(subkey, writable: true);
                    var target = subkey.Length == 0 ? root : key;
                    if (target?.GetValue(valueName.Length == 0 ? null : valueName) is string current && current == written)
                        target.DeleteValue(valueName, throwOnMissingValue: false);
                }
        }
        record.Values.Clear();
        foreach (var subkey in new[] { name + @"\shell\open\command", name + @"\shell\open", name + @"\shell" }) DeleteIfEmpty(subkey);
        if (record.Created) DeleteIfEmpty(name);
        record.Created = false;
    }

    private void DeleteIfEmpty(string path)
    {
        using (var key = classes.OpenSubKey(path))
        {
            if (key is null || key.ValueCount > 0 || key.SubKeyCount > 0) return;
        }
        classes.DeleteSubKey(path, throwOnMissingSubKey: false);
    }

    private static void NotifyAssociationsChanged()
    {
        try { SHChangeNotify(0x08000000, 0, IntPtr.Zero, IntPtr.Zero); } // SHCNE_ASSOCCHANGED, SHCNF_IDLIST
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException) { System.Diagnostics.Trace.WriteLine(ex.Message); }
    }

    [DllImport("shell32.dll")]
    private static extern void SHChangeNotify(int eventId, uint flags, IntPtr item1, IntPtr item2);
}
