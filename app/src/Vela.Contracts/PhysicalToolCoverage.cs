using System.Collections.ObjectModel;
using System.Runtime.InteropServices;
using System.Text;

namespace Vela.Contracts;

public enum PhysicalToolMappingMode { Static, Dynamic }

/// <summary>Coverage of supplied data under an explicit static map; not runtime replenishment, print or kernel acceptance.</summary>
public sealed record PhysicalToolCoverageReport(
    ulong RecordCount,
    IReadOnlyDictionary<byte, ulong> PositiveExtrusionCounts,
    IReadOnlyDictionary<byte, ulong> ToolChangeCounts,
    IReadOnlyDictionary<byte, ulong> GcodeToolCommandCounts)
{
    public IReadOnlyDictionary<byte, ulong> GcodeLogicalToolCommandCounts { get; init; } = new ReadOnlyDictionary<byte, ulong>(new Dictionary<byte, ulong>());
    /// <summary>Compatibility GcodeToolCommandCounts represents these mapped physical counts, never raw T IDs.</summary>
    public IReadOnlyDictionary<byte, ulong> GcodeMappedPhysicalToolCommandCounts => GcodeToolCommandCounts;
    public bool DynamicReplenishmentCovered => false;
}

/// <summary>Independent schema-1 Move112 and UTF8 G-code gate. Inputs remain caller-owned.</summary>
public static class PhysicalToolCoverage
{
    public const int MaximumGcodeLineCharacters = 65536;
    public const long MaximumGcodeCharacters = 1024L * 1024 * 1024;
    public const int MaximumLogicalTools = 32;

    /// <summary>Static mapping is supplied explicitly. Dynamic per-layer mappings require another contract.</summary>
    public static KernelResult<PhysicalToolCoverageReport> Evaluate(
        PreviewInfo info, IEnumerable<ReadOnlyMemory<byte>> move112Pages, Stream gcodeUtf8,
        IReadOnlyCollection<byte> expectedPhysicalTools, IReadOnlyDictionary<byte, byte> expectedLogicalToPhysical,
        CancellationToken cancellationToken = default)
        => Evaluate(info, move112Pages, gcodeUtf8, expectedPhysicalTools, expectedLogicalToPhysical, PhysicalToolMappingMode.Static, cancellationToken);

    /// <summary>Dynamic replenishment needs real mapping events and is not covered by this static artifact checker.</summary>
    public static KernelResult<PhysicalToolCoverageReport> Evaluate(
        PreviewInfo info, IEnumerable<ReadOnlyMemory<byte>> move112Pages, Stream gcodeUtf8,
        IReadOnlyCollection<byte> expectedPhysicalTools, IReadOnlyDictionary<byte, byte> expectedLogicalToPhysical,
        PhysicalToolMappingMode mappingMode, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested) return new(ErrorCode.Cancelled, null);
        if (!Enum.IsDefined(mappingMode)) return new(ErrorCode.InvalidArgument, null, "Unknown logical-to-physical mapping mode.");
        if (mappingMode == PhysicalToolMappingMode.Dynamic)
            return new(ErrorCode.Unsupported, null, "Dynamic replenishment mapping requires actual event evidence; static coverage cannot establish it.");
        if (move112Pages is null || gcodeUtf8 is null || !gcodeUtf8.CanRead || expectedPhysicalTools is null ||
            expectedLogicalToPhysical is null || expectedPhysicalTools.Count is < 1 or > 255 ||
            expectedLogicalToPhysical.Count is < 1 or > MaximumLogicalTools)
            return new(ErrorCode.InvalidArgument, null, "Readable inputs and explicit physical set/static mapping are required.");
        var expected = new HashSet<byte>();
        foreach (byte tool in expectedPhysicalTools)
            if (tool == 255 || !expected.Add(tool))
                return new(ErrorCode.InvalidArgument, null, "Expected physical tools must be unique known values 0..254.");
        var mapping = new Dictionary<byte, byte>();
        foreach (var pair in expectedLogicalToPhysical)
            if (pair.Key >= MaximumLogicalTools || !expected.Contains(pair.Value) || !mapping.TryAdd(pair.Key, pair.Value))
                return new(ErrorCode.InvalidArgument, null, "Explicit mapping must select an expected physical tool.");
        var extrusions = expected.ToDictionary(t => t, _ => 0UL);
        var changes = expected.ToDictionary(t => t, _ => 0UL);
        var commands = expected.ToDictionary(t => t, _ => 0UL);
        var logicalCommands = mapping.Keys.ToDictionary(t => t, _ => 0UL);
        try
        {
            cancellationToken.ThrowIfCancellationRequested();
            PreviewExchange.ValidateInfo(info);
            if (info.MoveCount == 0 || info.LayerCount == 0) throw new InvalidDataException("Nonempty layered preview required.");
            ulong count = 0;
            foreach (ReadOnlyMemory<byte> page in move112Pages)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (page.Length == 0 || page.Length % 112 != 0 || page.Length / 112 > PreviewExchange.MaximumPageRecords)
                    throw new InvalidDataException("Each page must contain 1..65536 complete Move112 records.");
                if ((ulong)(page.Length / 112) > info.MoveCount - count)
                    throw new InvalidDataException("Preview has more records than declared.");
                for (int offset = 0; offset < page.Length; offset += 112)
                {
                    if ((count & 1023) == 0) cancellationToken.ThrowIfCancellationRequested();
                    ReadOnlySpan<byte> bytes = page.Span.Slice(offset, 112);
                    foreach (float value in MemoryMarshal.Cast<byte, float>(bytes[..88]))
                        if (!float.IsFinite(value)) throw new InvalidDataException("Nonfinite Move112 value.");
                    var move = MemoryMarshal.Read<PreviewMove>(bytes);
                    if (move.MoveType > PreviewMoveType.Extrude || move.ExtrusionRole > PreviewRole.Mixed ||
                        move.LayerId >= info.LayerCount || move.ReservedByte != 0 || move.Reserved != 0 ||
                        ((byte)move.Flags & ~7) != 0)
                        throw new InvalidDataException("Invalid Move112 enum, flags, layer or reserved value.");
                    bool unknown = (move.Flags & PreviewFlags.PhysicalToolUnknown) != 0;
                    if (unknown != (move.PhysicalToolId == 255) ||
                        (move.MoveType == PreviewMoveType.Noop && !unknown) ||
                        ((move.Flags & PreviewFlags.HasSegment) != 0 && move.MoveType is not
                            (PreviewMoveType.Travel or PreviewMoveType.Wipe or PreviewMoveType.Extrude)))
                        throw new InvalidDataException("Invalid physical validity or segment flags.");
                    if (!unknown && !expected.Contains(move.PhysicalToolId))
                        throw new InvalidDataException("Known physical record selects an unexpected tool.");
                    bool positive = move.MoveType == PreviewMoveType.Extrude && move.DeltaExtruder > 0 && move.Width > 0 && move.Height > 0;
                    bool change = move.MoveType == PreviewMoveType.ToolChange;
                    if (positive || change)
                    {
                        if (unknown || !expected.Contains(move.PhysicalToolId) ||
                            !mapping.TryGetValue(move.LogicalExtruderId, out byte mapped) || mapped != move.PhysicalToolId)
                            throw new InvalidDataException("Actual physical event does not match explicit tool set/static mapping.");
                        if (positive) extrusions[move.PhysicalToolId]++;
                        if (change) changes[move.PhysicalToolId]++;
                    }
                    count++;
                }
            }
            if (count != info.MoveCount) throw new InvalidDataException("Preview record count does not match metadata.");
            ReadGcode(gcodeUtf8, mapping, commands, logicalCommands, cancellationToken);
            foreach (byte tool in expected)
                if (extrusions[tool] == 0 || changes[tool] == 0 || commands[tool] == 0)
                    throw new InvalidDataException("Each expected physical tool needs positive extrusion, tool change and actual T command.");
            cancellationToken.ThrowIfCancellationRequested();
            return new(ErrorCode.Success, new(count, new ReadOnlyDictionary<byte, ulong>(extrusions),
                new ReadOnlyDictionary<byte, ulong>(changes), new ReadOnlyDictionary<byte, ulong>(commands))
                { GcodeLogicalToolCommandCounts = new ReadOnlyDictionary<byte, ulong>(logicalCommands) });
        }
        catch (OperationCanceledException) { return new(ErrorCode.Cancelled, null, "Coverage evaluation cancelled."); }
        catch (DecoderFallbackException) { return new(ErrorCode.ProtocolMismatch, null, "G-code is not strict UTF8."); }
        catch (InvalidDataException ex) { return new(ErrorCode.ProtocolMismatch, null, ex.Message); }
        catch (PlatformNotSupportedException ex) { return new(ErrorCode.Unsupported, null, ex.Message); }
        catch (IOException ex) { return new(ErrorCode.IoError, null, ex.Message); }
        catch (UnauthorizedAccessException ex) { return new(ErrorCode.IoError, null, ex.Message); }
    }

    private static void ReadGcode(Stream source, Dictionary<byte, byte> mapping, Dictionary<byte, ulong> commands,
        Dictionary<byte, ulong> logicalCommands, CancellationToken ct)
    {
        using var reader = new StreamReader(source, new UTF8Encoding(false, true), detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
        var buffer = new char[4096]; var line = new StringBuilder(); long characters = 0; bool first = true, afterCr = false;
        while (true)
        {
            ct.ThrowIfCancellationRequested(); int read = reader.Read(buffer, 0, buffer.Length);
            if (read == 0) break;
            for (int i = 0; i < read; i++)
            {
                char c = buffer[i];
                if (++characters > MaximumGcodeCharacters) throw new InvalidDataException("G-code exceeds bounded character budget.");
                if (first) { first = false; if (c == '\ufeff') continue; }
                if (c == '\ufeff' || c == '\0') throw new InvalidDataException("Unexpected BOM/NUL inside G-code stream.");
                if (afterCr) { afterCr = false; if (c == '\n') continue; }
                if (c is '\r' or '\n') { ParseLine(line.ToString().AsSpan(), mapping, commands, logicalCommands); line.Clear(); afterCr = c == '\r'; }
                else { if (line.Length == MaximumGcodeLineCharacters) throw new InvalidDataException("G-code line exceeds bounded limit."); line.Append(c); }
            }
        }
        if (line.Length != 0) ParseLine(line.ToString().AsSpan(), mapping, commands, logicalCommands);
    }

    private static void ParseLine(ReadOnlySpan<char> line, Dictionary<byte, byte> mapping, Dictionary<byte, ulong> commands,
        Dictionary<byte, ulong> logicalCommands)
    {
        // Strip balanced parenthesized comments first; a semicolon inside parentheses is comment text, not a line terminator.
        var code = new StringBuilder(line.Length); bool parenthesized = false;
        foreach (char c in line)
        {
            if (c == '(') { if (parenthesized) throw new InvalidDataException("Nested G-code comment is unsupported."); parenthesized = true; code.Append(' '); }
            else if (c == ')') { if (!parenthesized) throw new InvalidDataException("Unmatched G-code comment terminator."); parenthesized = false; }
            else if (!parenthesized) { if (c == ';') break; code.Append(c); }
        }
        if (parenthesized) throw new InvalidDataException("Unclosed G-code comment.");
        line = code.ToString().AsSpan().Trim();
        if (line.IsEmpty) return;
        if (line[0] is 'N' or 'n')
        {
            int index = 1; while (index < line.Length && char.IsAsciiDigit(line[index])) index++;
            if (index == 1 || index == line.Length || !char.IsWhiteSpace(line[index]))
                throw new InvalidDataException("Malformed numbered G-code command.");
            line = line[index..].TrimStart(); if (line.IsEmpty) throw new InvalidDataException("Missing numbered G-code command.");
        }
        if (line[0] is not ('T' or 't')) return;
        // Firmware macro opcodes such as TEMPERATURE_WAIT are not T tool selections.
        if (line.Length > 1 && (char.IsAsciiLetter(line[1]) || line[1] == '_')) return;
        int end = 1; int tool = 0;
        while (end < line.Length && char.IsAsciiDigit(line[end]))
        {
            tool = checked(tool * 10 + line[end] - '0');
            if (tool >= MaximumLogicalTools) throw new InvalidDataException("G-code selects a logical tool outside U1 IDs 0..31.");
            end++;
        }
        if (end == 1) throw new InvalidDataException("T command requires an unsigned integer logical tool.");
        ReadOnlySpan<char> suffix = line[end..].Trim();
        if (!suffix.IsEmpty)
        {
            if (suffix[0] != '*' || suffix.Length == 1) throw new InvalidDataException("Malformed complete T command.");
            foreach (char c in suffix[1..]) if (!char.IsAsciiDigit(c)) throw new InvalidDataException("Malformed T checksum suffix.");
        }
        byte selectedLogical = (byte)tool;
        if (!mapping.TryGetValue(selectedLogical, out byte physical))
            throw new InvalidDataException("G-code selects an unmapped logical tool.");
        logicalCommands[selectedLogical]++;
        commands[physical]++;
    }
}
