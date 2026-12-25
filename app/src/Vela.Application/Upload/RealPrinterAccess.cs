using Vela.Contracts;

namespace Vela.Application.Upload;

/// <summary>
/// Whether this process reaches real printers. A test instance (a process started with VELA_TEST_NO_ACTIVATE=1, as
/// <c>slicer-cli instance start</c> does; docs/test-hooks.md) does not, unless it was started with the one explicit opt-in
/// VELA_TEST_REAL_PRINTER=1 (<c>instance start --real-printer</c>). The reason: on 2026-12-23 a test instance whose data folder
/// held the address of a real printer connected to it and sent it commands.
/// <para>Four things are withheld: LAN printer addresses that are not this computer (<see cref="PrinterAddressStore"/>), the
/// job-history check of such printers, connections of plugin printers
/// (<see cref="Device.Agents.PluginPrinterSession.ConnectAsync"/>), and the saved Snapmaker sign-in
/// (<see cref="Device.Cloud.SnapmakerAccountStore.Load"/>). The opt-in gives back all four.</para>
/// <para>A process without VELA_TEST_NO_ACTIVATE=1 (the user's own app) is not touched by any of this. D-AUT-001 20.7.</para>
/// </summary>
public static class RealPrinterAccess
{
    /// <summary>Shown where a test instance refuses a real printer (the address dialog, a plugin printer connection).</summary>
    public const string RefusedText = "A test instance started by slicer-cli does not connect to real printers. Start it with --real-printer to allow that.";

    // Read once, at the first question (Main has mapped the old variable names by then): the answer holds for the life of the process.
    private static readonly Lazy<(bool TestInstance, bool Withheld)> process = new(() =>
    {
        string? noActivate = Environment.GetEnvironmentVariable(CliProtocol.NoActivateVariable), realPrinter = Environment.GetEnvironmentVariable(CliProtocol.RealPrinterVariable);
        return (noActivate == "1", Decide(noActivate, realPrinter));
    });

    /// <summary>This process was started with VELA_TEST_NO_ACTIVATE=1.</summary>
    public static bool TestInstance => process.Value.TestInstance;

    /// <summary>This process does not reach real printers: a test instance without the opt-in. False in every other process.</summary>
    public static bool Withheld => process.Value.Withheld;

    /// <summary>The rule on the two variables' values: only "1" counts, for both.</summary>
    public static bool Decide(string? noActivate, string? realPrinter) => noActivate == "1" && realPrinter != "1";

    /// <summary>Whether the address is this computer. Judged on <see cref="PrinterAddress.BaseUri"/>, the URI the clients send
    /// their requests to, and never on the text ("127.0.0.1@192.168.1.20" is a request to 192.168.1.20, "localhost.example.com"
    /// is another computer). An address no URI can be made from is not this computer.</summary>
    public static bool IsLoopback(PrinterAddress address)
    {
        ArgumentNullException.ThrowIfNull(address);
        if (string.IsNullOrEmpty(address.Host)) return false;
        try { return address.BaseUri is { Host.Length: > 0, IsLoopback: true }; }
        catch (Exception ex) when (ex is UriFormatException or ArgumentException) { return false; }
    }

    private static int logged;

    /// <summary>One WARN line per process that says which of the two a test instance is (nothing in any other process).</summary>
    public static void LogOnce()
    {
        if (!TestInstance || Interlocked.Exchange(ref logged, 1) != 0) return;
        Diagnostics.AppLog.Warning("test-hook", Withheld
            ? "test instance: real printers are withheld (LAN printer addresses other than this computer, the job-history check, plugin printer connections, the saved sign-in); "
              + "start it with slicer-cli instance start --real-printer to allow them"
            : "test hook active: " + CliProtocol.RealPrinterVariable + "=1 allows real printers in this test instance: LAN printer addresses, the job-history check, "
              + "plugin printer connections, the saved sign-in");
    }
}
