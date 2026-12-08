using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Styling;
namespace Vela.Desktop;

// VELA_TEST_NO_ACTIVATE (docs/test-hooks.md): an app driven by tests or slicer-cli stays in the background of the owner's desktop,
// and still behaves normally once the owner clicks it. Thread-local hooks, so nothing is injected into other processes.
// - The main window and the splash set ShowActivated themselves; an application style (Is<Window>) gives every other non-modal
//   window ShowActivated false.
// - Dialogs ignore ShowActivated on Win32 (ShowDialog activates, and closing one calls SetActiveWindow(owner)), and popups
//   activate too. A WH_CBT hook on the UI thread decides every activation (HCBT_ACTIVATE returns nonzero to prevent it, see
//   AllowActivation): only the owner's gestures go through (a click on our window, the taskbar or Alt+Tab, input the owner gave
//   in the app); everything else is refused. "Nobody has the foreground and there was input just now" is not the owner's.
// - Every Win32 way to the foreground ends in HCBT_ACTIVATE. As a last line, a WM_ACTIVATE that the hook did not allow is undone.
// - Refusing HCBT_ACTIVATE is not enough: SetForegroundWindow has already taken the foreground from the owner's window when the
//   hook is asked, and nobody has it afterwards. So a refusal that finds nobody in front gives the foreground straight back to
//   the window that had it a moment before (sampled every 10 ms while engaged).
// - Top-level windows are created at the bottom of the z-order (HCBT_CREATEWND, HWND_BOTTOM), and a WH_CALLWNDPROC hook turns
//   every later move up the z-order into HWND_BOTTOM, unless the owner is working in the app or has just switched to it. They
//   stay shown, not minimized, so PrintWindow screenshots keep their content.
internal static class NoActivateHook
{
    private const int WhGetMessage = 3, WhCallWndProc = 4, WhCbt = 5, HcbtCreateWnd = 3, HcbtActivate = 5, VkMenu = 0x12;
    private const uint WmActivate = 0x6, WaClickActive = 2, PmRemove = 1;
    private const int WsChild = 0x40000000, GwlStyle = -16, SwpNoZOrder = 0x4;
    private const uint WmWindowPosChanged = 0x47, SwpNoSize = 0x1, SwpNoMove = 0x2, SwpNoActivate = 0x10, SwpNoZOrderOwner = 0x200;
    private static readonly IntPtr HwndBottom = 1, HwndMessage = -3;
    /// <summary>An activation that is not a click is the owner's when the shell has the foreground and the owner gave input this
    /// recently (taskbar button, Alt+Tab, a thumbnail).</summary>
    internal const uint UserInputWindowMilliseconds = 1500;
    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    // Kept in a static field: the native hook holds a function pointer to this delegate for the process lifetime.
    private static HookProc? activationProc, zOrderProc, inputProc;
    private static IntPtr activationHook, zOrderHook, inputHook;
    private static readonly HashSet<IntPtr> loggedBehind = [];
    private static bool installed;
    private static bool pushing;
    internal static bool ActivationBlocked => activationHook != IntPtr.Zero;
    /// <summary>VELA_TEST_NO_ACTIVATE: the hooks decide all the time. Otherwise (the owner's own instance) they decide only while
    /// slicer-cli drives the app and for <see cref="CliGraceMilliseconds"/> after (work a command started may finish later), and in
    /// the first seconds after a launch with <see cref="StartBehindVariable"/>; the rest of the time they let everything through.</summary>
    private static bool always;
    private static int cliRunning;
    private static long engagedUntil = long.MinValue / 2;
    internal const long CliGraceMilliseconds = 60_000, StartBehindMilliseconds = 30_000;
    internal const string StartBehindVariable = "VELA_START_BEHIND";
    internal static bool Engaged => always || Volatile.Read(ref cliRunning) > 0 || Environment.TickCount64 < Interlocked.Read(ref engagedUntil);

    /// <summary>A slicer-cli command starts / ends (CliHost, UI thread). <paramref name="isolated"/>: the app runs on a data root
    /// slicer-cli started it on; then the hooks stay engaged for good, also between commands.</summary>
    internal static void CliBegin(bool isolated = false)
    {
        if (isolated && !always) { always = true; Vela.Application.Diagnostics.AppLog.Info("test-hook", "isolated slicer-cli instance: activation hook engaged for good"); }
        Interlocked.Increment(ref cliRunning);
    }
    internal static void CliEnd()
    {
        Interlocked.Exchange(ref engagedUntil, Environment.TickCount64 + CliGraceMilliseconds);
        Interlocked.Decrement(ref cliRunning);
    }

    /// <summary>The owner's instance: the hooks are installed but engaged only as <see cref="Engaged"/> says; with
    /// <paramref name="startBehind"/> "1" (a relaunch after a deploy) the first seconds too. Windows only, idempotent.</summary>
    internal static void InstallGated(string? startBehind)
    {
        if (installed || !OperatingSystem.IsWindows()) return;
        installed = true;
        if (startBehind == "1") Interlocked.Exchange(ref engagedUntil, Environment.TickCount64 + StartBehindMilliseconds);
        BlockActivation();
    }
    internal static int RefusedActivations, AllowedActivations, KeptBehind, UndoneActivations;
    private static long lastAllowedTicks = long.MinValue / 2;
    private static IntPtr lastAllowedWindow;
    internal static bool RecentlyAllowed => Environment.TickCount64 - lastAllowedTicks < 2000;
    private static long lastOwnerInputTicks = long.MinValue / 2;
    internal static bool OwnerInputInApp => Environment.TickCount64 - Interlocked.Read(ref lastOwnerInputTicks) < UserInputWindowMilliseconds
        && IdleMilliseconds() < UserInputWindowMilliseconds;
    /// <summary>The foreground window of another program, sampled while the hooks are engaged, and when: where the foreground goes
    /// back to after our process took it away.</summary>
    private static IntPtr sampledOther;
    private static long sampledOtherTicks = long.MinValue / 2;
    private const int SampleMilliseconds = 10;
    internal const long GiveBackMilliseconds = 60;
    internal static int GivenBack;
    private static Thread? sampler;

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookExW(int idHook, HookProc proc, IntPtr module, uint threadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(IntPtr hook);
    [DllImport("user32.dll")] private static extern IntPtr CallNextHookEx(IntPtr hook, int code, IntPtr wParam, IntPtr lParam);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassNameW(IntPtr window, StringBuilder name, int capacity);
    [DllImport("user32.dll")] private static extern IntPtr GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(IntPtr window, out uint processId);
    [DllImport("user32.dll")] private static extern int GetWindowLongW(IntPtr window, int index);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(IntPtr window, IntPtr after, int x, int y, int width, int height, uint flags);
    [StructLayout(LayoutKind.Sequential)] private struct LastInputInfo { public uint Size, Time; }
    [DllImport("user32.dll")] private static extern bool GetLastInputInfo(ref LastInputInfo info);
    [DllImport("kernel32.dll")] private static extern uint GetTickCount();
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int key);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(IntPtr window);
    [DllImport("user32.dll")] private static extern bool IsWindow(IntPtr window);

    // Window registers its own ShowActivated metadata, so OverrideDefaultValue<Window> throws; an application style with
    // an Is<Window> selector matches Window and every subclass whatever its StyleKey, and is applied before Show.
    internal static Style Style() => new(x => x.Is<Window>()) { Setters = { new Setter(Window.ShowActivatedProperty, false) } };

    /// <summary>Installs everything when <paramref name="variable"/> is "1"; call on the UI thread.</summary>
    internal static void Install(Avalonia.Application application, string? variable)
    {
        if (variable != "1" || installed) return;
        installed = true; always = true;
        application.Styles.Add(Style());
        BlockActivation();
        WindowBase.IsActiveProperty.Changed.AddClassHandler<Window>((window, e) =>
        {
            if (e.NewValue is not true || window is MainWindow) return;
            var text = (window.Name ?? window.GetType().Name) + " '" + window.Title + "'";
            if (RecentlyAllowed) Vela.Application.Diagnostics.AppLog.Info("test-hook", "window activated by the owner: " + text);
            else Vela.Application.Diagnostics.AppLog.Warning("test-hook", "window activated despite " + DesktopUiHost.NoActivateVariable + ": " + text);
        });
    }

    internal static void BlockActivation()
    {
        if (!OperatingSystem.IsWindows() || activationHook != IntPtr.Zero) return;
        activationProc = Proc;
        activationHook = SetWindowsHookExW(WhCbt, activationProc, IntPtr.Zero, GetCurrentThreadId());
        if (activationHook == IntPtr.Zero)
            Vela.Application.Diagnostics.AppLog.Warning("test-hook", "activation hook not installed: Win32 error " + Marshal.GetLastWin32Error());
        else Vela.Application.Diagnostics.AppLog.Info("test-hook", "activation hook installed on thread " + GetCurrentThreadId());
        zOrderProc = ZOrderProc;
        zOrderHook = SetWindowsHookExW(WhCallWndProc, zOrderProc, IntPtr.Zero, GetCurrentThreadId());
        if (zOrderHook == IntPtr.Zero)
            Vela.Application.Diagnostics.AppLog.Warning("test-hook", "z-order hook not installed: Win32 error " + Marshal.GetLastWin32Error());
        inputProc = InputProc;
        inputHook = SetWindowsHookExW(WhGetMessage, inputProc, IntPtr.Zero, GetCurrentThreadId());
        if (inputHook == IntPtr.Zero)
            Vela.Application.Diagnostics.AppLog.Warning("test-hook", "input hook not installed: Win32 error " + Marshal.GetLastWin32Error());
        if (sampler is null)
        {
            sampler = new Thread(Sample) { IsBackground = true, Name = "foreground sampler" };
            sampler.Start();
        }
    }

    private static void Sample()
    {
        while (true)
        {
            if (Engaged)
            {
                var window = GetForegroundWindow();
                if (window != IntPtr.Zero && GetWindowThreadProcessId(window, out var process) != 0 && process != (uint)Environment.ProcessId)
                {
                    Volatile.Write(ref sampledOther, window);
                    Interlocked.Exchange(ref sampledOtherTicks, Environment.TickCount64);
                }
            }
            Thread.Sleep(SampleMilliseconds);
        }
    }

    /// <summary>Whom the foreground goes back to after a refusal: the other program's window that had it a moment ago, when
    /// nobody or our process has it now; none when it was nobody's before (the owner's state is left as it was).</summary>
    internal static IntPtr GiveBackTarget(Foreground now, IntPtr sampled, long sampleAgeMilliseconds) =>
        now is Foreground.None or Foreground.Ours && sampled != IntPtr.Zero && sampleAgeMilliseconds <= GiveBackMilliseconds ? sampled : IntPtr.Zero;

    /// <summary>After a refused or undone activation: the foreground back to the window that had it, from a pool thread (not
    /// inside the activation the hook is deciding). Nobody has the foreground then, so any program may set it.</summary>
    private static void GiveBack(string why)
    {
        var (now, _) = Describe(GetForegroundWindow());
        var sampled = Volatile.Read(ref sampledOther);
        var back = GiveBackTarget(now, sampled, Environment.TickCount64 - Interlocked.Read(ref sampledOtherTicks));
        if (back == IntPtr.Zero || !IsWindow(back)) return;
        Interlocked.Increment(ref GivenBack);
        ThreadPool.UnsafeQueueUserWorkItem(_ =>
        {
            var ok = SetForegroundWindow(back);
            Vela.Application.Diagnostics.AppLog.Info("test-hook", "foreground given back after " + why + ": hwnd 0x" + back.ToString("X") + (ok ? "" : " (refused by Windows)"));
        }, null);
    }

    internal static bool IsOwnerGesture(uint message) => message is 0x100 or 0x104 or 0x201 or 0x204 or 0x207 or 0x20B or 0xA1 or 0xA4 or 0xA7 or 0xAB or 0x246;

    internal static IntPtr InputProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && wParam == PmRemove && lParam != IntPtr.Zero && IsOwnerGesture((uint)Marshal.ReadInt32(lParam, IntPtr.Size)))
            Interlocked.Exchange(ref lastOwnerInputTicks, Environment.TickCount64);
        return CallNextHookEx(inputHook, code, wParam, lParam);
    }

    internal static void Unblock()
    {
        if (activationHook != IntPtr.Zero) UnhookWindowsHookEx(activationHook);
        if (zOrderHook != IntPtr.Zero) UnhookWindowsHookEx(zOrderHook);
        if (inputHook != IntPtr.Zero) UnhookWindowsHookEx(inputHook);
        activationHook = IntPtr.Zero; activationProc = null; zOrderHook = IntPtr.Zero; zOrderProc = null; inputHook = IntPtr.Zero; inputProc = null;
    }

    internal static bool KeepBehind(bool foregroundIsOurs, bool recentlyAllowed) => !foregroundIsOurs && !recentlyAllowed;

    /// <summary>WH_CALLWNDPROC, WM_WINDOWPOSCHANGED: when one of our top-level windows has just moved up the z-order, it goes straight
    /// back to the bottom, in the same message, before anything is drawn. Changing the WINDOWPOS of WM_WINDOWPOSCHANGING from this
    /// hook has no effect, so the move is undone instead.</summary>
    internal static IntPtr ZOrderProc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (code >= 0 && lParam != IntPtr.Zero && Engaged && (uint)Marshal.ReadInt32(lParam, 2 * IntPtr.Size) == WmActivate
            && ((long)Marshal.ReadIntPtr(lParam, IntPtr.Size) & 0xFFFF) is var state && state != 0)
            CheckActivated(Marshal.ReadIntPtr(lParam, 3 * IntPtr.Size), Marshal.ReadIntPtr(lParam), state == WaClickActive);
        if (code >= 0 && lParam != IntPtr.Zero && !pushing && Engaged && (uint)Marshal.ReadInt32(lParam, 2 * IntPtr.Size) == WmWindowPosChanged)
        {
            var hwnd = Marshal.ReadIntPtr(lParam, 3 * IntPtr.Size);
            var position = Marshal.ReadIntPtr(lParam);
            if (position != IntPtr.Zero && (Marshal.ReadInt32(position, 2 * IntPtr.Size + 16) & SwpNoZOrder) == 0
                && Marshal.ReadIntPtr(position, IntPtr.Size) != HwndBottom && (GetWindowLongW(hwnd, GwlStyle) & WsChild) == 0
                && KeepBehind(ForegroundIsOurs(), RecentlyAllowed))
            {
                pushing = true;
                try { SetWindowPos(hwnd, HwndBottom, 0, 0, 0, 0, SwpNoSize | SwpNoMove | SwpNoActivate | SwpNoZOrderOwner); }
                finally { pushing = false; }
                Interlocked.Increment(ref KeptBehind);
                if (loggedBehind.Add(hwnd))
                {
                    var name = new StringBuilder(256);
                    GetClassNameW(hwnd, name, name.Capacity);
                    Vela.Application.Diagnostics.AppLog.Info("test-hook", "kept behind the owner's windows: hwnd 0x" + hwnd.ToString("X") + " class " + name);
                }
            }
        }
        return CallNextHookEx(zOrderHook, code, wParam, lParam);
    }

    internal enum Foreground { None, Ours, Shell, Other }

    /// <summary>The rule: only a click on the window, the taskbar or Alt+Tab is the owner's, and when that cannot be told, refuse.
    /// - a click on one of our windows (CBTACTIVATESTRUCT.fMouse, WA_CLICKACTIVE) is the owner's;
    /// - while our process has the foreground, another of our windows activates only when the owner pressed a button or key in
    ///   the app just now (<paramref name="ownerInputInApp"/>) and no slicer-cli command runs;
    /// - while the shell's taskbar, task switcher or a thumbnail has it, only after input within
    ///   <see cref="UserInputWindowMilliseconds"/>;
    /// - while nobody has it, only during Alt+Tab (Alt held, input just now): typing alone is not the owner switching to us;
    /// - anything else (another program in the foreground) is the app activating itself, and is refused.</summary>
    internal static bool AllowActivation(bool mouse, Foreground foreground, uint idleMilliseconds, bool altDown, bool ownerInputInApp, bool cliCommandRunning) =>
        mouse || foreground switch
        {
            Foreground.Ours => ownerInputInApp && !cliCommandRunning,
            Foreground.Shell => idleMilliseconds < UserInputWindowMilliseconds,
            Foreground.None => altDown && idleMilliseconds < UserInputWindowMilliseconds,
            _ => false,
        };

    private static bool AltDown() => (GetAsyncKeyState(VkMenu) & 0x8000) != 0;

    /// <summary>WM_ACTIVATE of one of our windows: when the hook did not allow it just before, the same rule decides with the window
    /// that lost the activation; refused, the foreground goes back to that window. We have the foreground then, so that is allowed.</summary>
    private static void CheckActivated(IntPtr window, IntPtr previous, bool click)
    {
        if (window == lastAllowedWindow && RecentlyAllowed) return;
        var (foreground, text) = Describe(previous);
        var idle = IdleMilliseconds();
        if (AllowActivation(click, foreground, idle, AltDown(), OwnerInputInApp, Volatile.Read(ref cliRunning) > 0))
        {
            lastAllowedWindow = window; lastAllowedTicks = Environment.TickCount64;
            return;
        }
        Interlocked.Increment(ref UndoneActivations);
        Vela.Application.Diagnostics.AppLog.Warning("test-hook", "activated without the hook's consent, undone: hwnd 0x" + window.ToString("X")
            + " (previous " + foreground + " " + text + ", input " + idle + " ms ago)");
        GiveBack("an activation without the hook's consent");
    }

    internal static IntPtr Proc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (!Engaged) return CallNextHookEx(activationHook, code, wParam, lParam);
        if (code == HcbtActivate)
        {
            var mouse = lParam != IntPtr.Zero && Marshal.ReadInt32(lParam) != 0;
            var (foreground, foregroundText) = Describe(GetForegroundWindow());
            var idle = IdleMilliseconds();
            var alt = AltDown();
            var inApp = OwnerInputInApp;
            var cli = Volatile.Read(ref cliRunning) > 0;
            var name = new StringBuilder(256);
            GetClassNameW(wParam, name, name.Capacity);
            var detail = "hwnd 0x" + wParam.ToString("X") + " class " + name + " (mouse " + mouse + ", foreground " + foreground + " " + foregroundText
                + ", input " + idle + " ms ago, alt " + alt + ", input in the app " + inApp + ", command running " + cli + ")";
            if (AllowActivation(mouse, foreground, idle, alt, inApp, cli))
            {
                Interlocked.Increment(ref AllowedActivations);
                lastAllowedTicks = Environment.TickCount64; lastAllowedWindow = wParam;
                if (foreground != Foreground.Ours) Vela.Application.Diagnostics.AppLog.Info("test-hook", "activation allowed (owner): " + detail);
            }
            else
            {
                Interlocked.Increment(ref RefusedActivations);
                Vela.Application.Diagnostics.AppLog.Info("test-hook", "activation refused: " + detail);
                if (foreground is Foreground.None or Foreground.Ours) GiveBack("a refused activation");
                return 1;
            }
        }
        else if (code == HcbtCreateWnd && lParam != IntPtr.Zero && !ForegroundIsOurs())
        {
            var create = Marshal.ReadIntPtr(lParam);
            if (create != IntPtr.Zero)
            {
                var parent = Marshal.ReadIntPtr(create, 3 * IntPtr.Size);
                var style = Marshal.ReadInt32(create, 4 * IntPtr.Size + 16);
                if ((style & WsChild) == 0 && parent != HwndMessage) Marshal.WriteIntPtr(lParam, IntPtr.Size, HwndBottom);
            }
        }
        return CallNextHookEx(activationHook, code, wParam, lParam);
    }

    private static bool ForegroundIsOurs()
    {
        var window = GetForegroundWindow();
        if (window == IntPtr.Zero) return false;
        GetWindowThreadProcessId(window, out var process);
        return process == (uint)Environment.ProcessId;
    }

    internal static bool IsSwitcherClass(string className) => className is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "MultitaskingViewFrame"
        or "TaskSwitcherWnd" or "XamlExplorerHostIslandWindow" or "ForegroundStaging" or "TaskListThumbnailWnd" or "TaskListOverlayWnd";

    private static (Foreground Kind, string Text) Describe(IntPtr window)
    {
        if (window == IntPtr.Zero) return (Foreground.None, "");
        GetWindowThreadProcessId(window, out var processId);
        if (processId == (uint)Environment.ProcessId) return (Foreground.Ours, "");
        var name = new StringBuilder(256);
        GetClassNameW(window, name, name.Capacity);
        var className = name.ToString();
        string program;
        try { using var process = Process.GetProcessById((int)processId); program = process.ProcessName; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { program = "?"; }
        var text = program + "/" + className;
        var shell = string.Equals(program, "explorer", StringComparison.OrdinalIgnoreCase) && IsSwitcherClass(className);
        return (shell ? Foreground.Shell : Foreground.Other, text);
    }

    private static uint IdleMilliseconds()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? GetTickCount() - info.Time : uint.MaxValue;
    }
}
