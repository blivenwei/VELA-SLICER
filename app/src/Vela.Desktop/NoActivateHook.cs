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
//   in the app); everything else is refused. "Nobody has the foreground and there was input just now" is not the owner's,
//   unless the pointer is on the taskbar / a thumbnail or the Alt+Tab window had the foreground just now (ShellSwitch).
// - Every Win32 way to the foreground ends in HCBT_ACTIVATE. As a last line, a WM_ACTIVATE that the hook did not allow is undone.
// - Refusing HCBT_ACTIVATE is not enough: SetForegroundWindow has already taken the foreground from the owner's window when the
//   hook is asked, and nobody has it afterwards. So a refusal that finds nobody in front gives the foreground straight back to
//   the window that had it a moment before (sampled every 10 ms while engaged).
// - Top-level windows are created at the bottom of the z-order (HCBT_CREATEWND, HWND_BOTTOM), and a WH_CALLWNDPROC hook turns
//   every later move up the z-order into HWND_BOTTOM, unless the owner is working in the app or has just switched to it. They
//   stay shown, not minimized, so PrintWindow screenshots keep their content.
// - A process started with the variable is a test instance (TestInstance, D-AUT-001 20): its windows are tool windows (no taskbar
//   button, not in Alt+Tab), only a click on one of them is the owner's, and the tab window's title bar says what it is while
//   one of them is active (TestInstanceMark). An app that only carries slicer-cli's started marker keeps the rules above and
//   its taskbar button: its windows are already shown with one.
internal static class NoActivateHook
{
    private const int WhGetMessage = 3, WhCallWndProc = 4, WhCbt = 5, HcbtCreateWnd = 3, HcbtActivate = 5, VkMenu = 0x12;
    private const uint WmActivate = 0x6, WaClickActive = 2, PmRemove = 1;
    private const int WsChild = 0x40000000, GwlStyle = -16, GwlExStyle = -20, SwpNoZOrder = 0x4;
    private const uint WsExToolWindow = 0x80, WsExAppWindow = 0x40000;
    private const uint WmWindowPosChanged = 0x47, SwpNoSize = 0x1, SwpNoMove = 0x2, SwpNoActivate = 0x10, SwpNoZOrderOwner = 0x200;
    private static readonly IntPtr HwndBottom = 1, HwndMessage = -3;
    /// <summary>An activation that is not a click is the owner's when the shell has the foreground and the owner gave input this
    /// recently (taskbar button, Alt+Tab, a thumbnail).</summary>
    internal const uint UserInputWindowMilliseconds = 1500;
    /// <summary>Windows 10 hands the foreground to nobody before a taskbar button, a thumbnail or Alt+Tab activates us (owner
    /// 2026-12-20: taskbar clicks refused while slicer-cli drove the app). Then the switch is the owner's when input came this
    /// recently and the mouse pointer is on the taskbar or a thumbnail, or the Alt+Tab / task view window had the foreground
    /// this recently.</summary>
    internal const uint ShellSwitchMilliseconds = 300;
    private delegate IntPtr HookProc(int code, IntPtr wParam, IntPtr lParam);
    // Made once and never released: the native hooks hold function pointers to these delegates, and a hook procedure may still be
    // running on the UI thread when another thread has just removed its hook (Unblock).
    private static readonly HookProc ActivationProcedure = Proc, ZOrderProcedure = ZOrderProc, InputProcedure = InputProc;
    private static IntPtr activationHook, zOrderHook, inputHook;
    /// <summary>Installing and removing the hooks, starting and stopping the sampler.</summary>
    private static readonly Lock HookGate = new();
    private static bool exitRegistered;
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
    /// <summary>The process was started with VELA_TEST_NO_ACTIVATE=1 (<c>slicer-cli instance start</c>): a test instance. Set by
    /// <see cref="Install"/> only, never by <see cref="CliBegin"/>: an app that was started without the variable has shown its
    /// windows with a taskbar button, so the taskbar and Alt+Tab rules must stay for it.</summary>
    internal static bool TestInstance { get; private set; }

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
    /// <summary>Stops the running sampler thread; null while there is none.</summary>
    private static CancellationTokenSource? samplerStop;
    private static int liveSamplers;
    /// <summary>Sampler threads that have not ended yet (for the tests: one while the hooks are installed, none after).</summary>
    internal static int LiveSamplers => Volatile.Read(ref liveSamplers);
    /// <summary>When the shell's taskbar, task switcher or a thumbnail last had the foreground (sampled with the other program).</summary>
    private static long sampledSwitcherTicks = long.MinValue / 2;
    private static IntPtr sampledLast;
    private static bool sampledLastIsSwitcher;

    [DllImport("user32.dll", SetLastError = true)] private static extern IntPtr SetWindowsHookExW(int idHook, HookProc proc, IntPtr module, uint threadId);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnhookWindowsHookEx(IntPtr hook);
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
    [StructLayout(LayoutKind.Sequential)] private struct Point { public int X, Y; }
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out Point point);
    [DllImport("user32.dll")] private static extern IntPtr WindowFromPoint(Point point);
    [DllImport("user32.dll")] private static extern IntPtr GetAncestor(IntPtr window, uint flags);
    private const uint GaRoot = 2;

    // Window registers its own ShowActivated metadata, so OverrideDefaultValue<Window> throws; an application style with
    // an Is<Window> selector matches Window and every subclass whatever its StyleKey, and is applied before Show.
    internal static Style Style() => new(x => x.Is<Window>()) { Setters = { new Setter(Window.ShowActivatedProperty, false) } };

    /// <summary>A test instance's windows are tool windows: no taskbar button and not in Alt+Tab, so the owner cannot switch to one
    /// by mistake for their own app. Avalonia asks this callback every time it rebuilds a window's styles, so the window has the
    /// style from its first frame and keeps it. <c>ShowInTaskbar = false</c> is not used: Avalonia then gives the window a hidden
    /// owner, which removes the button but leaves the Alt+Tab entry.</summary>
    internal static (uint Style, uint ExtendedStyle) ToolWindow(uint style, uint extendedStyle) => (style, (extendedStyle | WsExToolWindow) & ~WsExAppWindow);
    private static readonly Win32Properties.CustomWindowStylesCallback ToolWindowStyles = ToolWindow;

    /// <summary><c>ui.window</c>'s <c>in_taskbar</c>: what Avalonia was told, unless the window itself is a tool window (read from
    /// the window on Windows): a test instance's windows have no taskbar button while <c>ShowInTaskbar</c> still says true.</summary>
    internal static bool InTaskbar(Window window) => window.ShowInTaskbar
        && !(OperatingSystem.IsWindows() && window.TryGetPlatformHandle()?.Handle is { } handle && handle != IntPtr.Zero
            && ((uint)GetWindowLongW(handle, GwlExStyle) & WsExToolWindow) != 0);

    /// <summary>Installs everything when <paramref name="variable"/> is "1"; call on the UI thread.</summary>
    internal static void Install(Avalonia.Application application, string? variable)
    {
        if (variable != "1" || installed) return;
        installed = true; always = true; TestInstance = true;
        application.Styles.Add(Style());
        // Raised before the native window is shown (the start-up splash included: this runs before it is created). The callback is
        // registered once per window, however often the window is shown again; on other platforms the call does nothing.
        Window.WindowOpenedEvent.AddClassHandler<Window>((window, _) =>
        {
            Win32Properties.RemoveWindowStylesCallback(window, ToolWindowStyles);
            Win32Properties.AddWindowStylesCallback(window, ToolWindowStyles);
        });
        Vela.Application.Diagnostics.AppLog.Info("test-hook", OperatingSystem.IsWindows()
            ? "test instance: its windows have no taskbar button and are not in Alt+Tab; only a click on one activates it" : "test instance: its windows are shown without being activated");
        BlockActivation();
        WindowBase.IsActiveProperty.Changed.AddClassHandler<Window>((window, e) =>
        {
            if (e.NewValue is not true || window is MainWindow) return;
            var text = (window.Name ?? window.GetType().Name) + " '" + window.Title + "'";
            if (RecentlyAllowed) Vela.Application.Diagnostics.AppLog.Info("test-hook", "window activated by the owner: " + text);
            else Vela.Application.Diagnostics.AppLog.Warning("test-hook", "window activated despite " + DesktopUiHost.NoActivateVariable + ": " + text);
        });
    }

    /// <summary>Installs the three hooks on the calling thread (the UI thread) and starts the sampler; does nothing while they are
    /// installed. The first call registers <see cref="Unblock"/> for the end of the process.</summary>
    internal static void BlockActivation()
    {
        if (!OperatingSystem.IsWindows()) return;
        lock (HookGate)
        {
            if (activationHook != IntPtr.Zero) return;
            activationHook = SetWindowsHookExW(WhCbt, ActivationProcedure, IntPtr.Zero, GetCurrentThreadId());
            if (activationHook == IntPtr.Zero)
                Vela.Application.Diagnostics.AppLog.Warning("test-hook", "activation hook not installed: Win32 error " + Marshal.GetLastWin32Error());
            else Vela.Application.Diagnostics.AppLog.Info("test-hook", "activation hook installed on thread " + GetCurrentThreadId());
            if (zOrderHook == IntPtr.Zero) zOrderHook = SetWindowsHookExW(WhCallWndProc, ZOrderProcedure, IntPtr.Zero, GetCurrentThreadId());
            if (zOrderHook == IntPtr.Zero)
                Vela.Application.Diagnostics.AppLog.Warning("test-hook", "z-order hook not installed: Win32 error " + Marshal.GetLastWin32Error());
            if (inputHook == IntPtr.Zero) inputHook = SetWindowsHookExW(WhGetMessage, InputProcedure, IntPtr.Zero, GetCurrentThreadId());
            if (inputHook == IntPtr.Zero)
                Vela.Application.Diagnostics.AppLog.Warning("test-hook", "input hook not installed: Win32 error " + Marshal.GetLastWin32Error());
            if (samplerStop is null)
            {
                samplerStop = new CancellationTokenSource();
                var stop = samplerStop.Token;
                new Thread(() => Sample(stop)) { IsBackground = true, Name = "foreground sampler" }.Start();
            }
            if (!exitRegistered)
            {
                // An exit that does not return from Program.Main (Environment.Exit) still removes the hooks first.
                exitRegistered = true;
                AppDomain.CurrentDomain.ProcessExit += (_, _) => Unblock();
            }
        }
    }

    private static void Sample(CancellationToken stop)
    {
        Interlocked.Increment(ref liveSamplers);
        try
        {
            while (!stop.IsCancellationRequested)
            {
                if (Engaged)
                {
                    var window = GetForegroundWindow();
                    if (window != IntPtr.Zero && GetWindowThreadProcessId(window, out var process) != 0 && process != (uint)Environment.ProcessId)
                    {
                        Volatile.Write(ref sampledOther, window);
                        Interlocked.Exchange(ref sampledOtherTicks, Environment.TickCount64);
                        if (window != sampledLast) { sampledLast = window; sampledLastIsSwitcher = IsShellSwitcher(window); }
                        if (sampledLastIsSwitcher) Interlocked.Exchange(ref sampledSwitcherTicks, Environment.TickCount64);
                    }
                }
                Thread.Sleep(SampleMilliseconds);
            }
        }
        finally { Interlocked.Decrement(ref liveSamplers); }
    }

    /// <summary>Whom the foreground goes back to after a refusal: the other program's window that had it a moment ago, when
    /// nobody or our process has it now; none when it was nobody's before (the owner's state is left as it was).</summary>
    internal static IntPtr GiveBackTarget(Foreground now, IntPtr sampled, long sampleAgeMilliseconds) =>
        now is Foreground.None or Foreground.Ours && sampled != IntPtr.Zero && sampleAgeMilliseconds <= GiveBackMilliseconds ? sampled : IntPtr.Zero;

    /// <summary>After a refused or undone activation: the foreground back to the window that had it, from a pool thread (not
    /// inside the activation the hook is deciding). Nobody has the foreground then, so any program may set it.</summary>
    private static void GiveBack(string why)
    {
        var now = Describe(GetForegroundWindow());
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

    /// <summary>Removes the three hooks and stops the sampler. May be called again and from any thread; returns how many hooks this
    /// call removed. <see cref="BlockActivation"/> installs them again.
    /// <para>Called before the process ends: last in <c>Program.Main</c>, and from the process-exit event for an exit that does
    /// not return from Main. While a process ends, Windows still destroys windows of the UI thread from the unload routines of
    /// its DLLs (combase destroys the thread's OLE clipboard window, which exists once the clipboard was used), and destroying a
    /// window calls the thread's hooks. The runtime has taken the thread's state away by then, so a managed hook procedure ends
    /// the process with a fail-fast (0xC0000602, an error event and a crash dump instead of exit code 0). D-AUT-001 21.</para></summary>
    internal static int Unblock()
    {
        lock (HookGate)
        {
            // Each handle is taken out of its field before it is removed: a later call finds none and removes nothing twice. The
            // hook procedures pass a zero handle on to CallNextHookEx, which Windows ignores.
            var removed = 0; string? failed = null;
            foreach (var (name, hook) in new[] { ("activation", Take(ref activationHook)), ("z-order", Take(ref zOrderHook)), ("input", Take(ref inputHook)) })
            {
                if (hook == IntPtr.Zero) continue;
                if (UnhookWindowsHookEx(hook)) removed++;
                else failed = (failed is null ? "" : failed + ", ") + name + " (Win32 error " + Marshal.GetLastWin32Error() + ")";
            }
            samplerStop?.Cancel(); samplerStop = null;
            if (failed is not null) Vela.Application.Diagnostics.AppLog.Warning("test-hook", "hooks not removed: " + failed);
            if (removed > 0) Vela.Application.Diagnostics.AppLog.Info("test-hook", "hooks removed: " + removed + ", on thread " + GetCurrentThreadId());
            return removed;
        }
        static IntPtr Take(ref IntPtr field) { var hook = field; field = IntPtr.Zero; return hook; }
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
    /// - while nobody or our process has it, a shell switch (<see cref="ShellSwitch"/>) is the owner's, also while a slicer-cli
    ///   command runs: Windows 10 leaves nobody in front when a taskbar button, a thumbnail or Alt+Tab (Alt already released)
    ///   activates us;
    /// - anything else (another program in the foreground) is the app activating itself, and is refused.
    /// A test instance (<paramref name="testInstance"/>, <see cref="TestInstance"/>) has no taskbar button and no Alt+Tab entry, so
    /// the taskbar, Alt and shell-switch cases cannot be the owner switching to it; they were how an instance came to the front
    /// under the owner's hands (2026-12-23: the pointer was on the taskbar for another program). Only two remain: the click, and
    /// "our process has the foreground, the owner pressed a button or key in the app just now and no command runs". The second
    /// gives the main window its activation back when the owner closes a modal dialog (Avalonia activates the dialog's owner,
    /// which is not a click); a command cannot use it.</summary>
    internal static bool AllowActivation(bool mouse, Foreground foreground, uint idleMilliseconds, bool altDown, bool ownerInputInApp, bool cliCommandRunning,
        bool pointerOnSwitcher = false, long switcherAgeMilliseconds = long.MaxValue, bool testInstance = false) =>
        mouse || (testInstance
            ? foreground == Foreground.Ours && ownerInputInApp && !cliCommandRunning
            : foreground switch
            {
                Foreground.Ours => ownerInputInApp && !cliCommandRunning || ShellSwitch(idleMilliseconds, pointerOnSwitcher, switcherAgeMilliseconds),
                Foreground.Shell => idleMilliseconds < UserInputWindowMilliseconds,
                Foreground.None => altDown && idleMilliseconds < UserInputWindowMilliseconds || ShellSwitch(idleMilliseconds, pointerOnSwitcher, switcherAgeMilliseconds),
                _ => false,
            });

    /// <summary>The owner switched with the shell just now: input within <see cref="ShellSwitchMilliseconds"/> and either the mouse
    /// pointer is on the taskbar / a thumbnail / the task view, or one of those had the foreground within that time (Alt+Tab's
    /// ForegroundStaging, the switcher). Our own SetForegroundWindow (slicer-cli, background work) has neither: the window it takes
    /// the foreground from is the owner's program, and the pointer is where the owner works.</summary>
    internal static bool ShellSwitch(uint idleMilliseconds, bool pointerOnSwitcher, long switcherAgeMilliseconds) =>
        idleMilliseconds < ShellSwitchMilliseconds && (pointerOnSwitcher || switcherAgeMilliseconds is >= 0 and < ShellSwitchMilliseconds);

    private static long SwitcherAge() => Environment.TickCount64 - Interlocked.Read(ref sampledSwitcherTicks);

    private static bool PointerOnSwitcher()
    {
        if (!GetCursorPos(out var point)) return false;
        var window = WindowFromPoint(point);
        return window != IntPtr.Zero && IsShellSwitcher(GetAncestor(window, GaRoot) is var root && root != IntPtr.Zero ? root : window);
    }

    private static bool AltDown() => (GetAsyncKeyState(VkMenu) & 0x8000) != 0;

    /// <summary>WM_ACTIVATE of one of our windows: when the hook did not allow it just before, the same rule decides with the window
    /// that lost the activation; refused, the foreground goes back to that window. We have the foreground then, so that is allowed.</summary>
    private static void CheckActivated(IntPtr window, IntPtr previous, bool click)
    {
        if (window == lastAllowedWindow && RecentlyAllowed) return;
        var foreground = Describe(previous);
        var idle = IdleMilliseconds();
        if (AllowActivation(click, foreground, idle, AltDown(), OwnerInputInApp, Volatile.Read(ref cliRunning) > 0, PointerOnSwitcher(), SwitcherAge(), TestInstance))
        {
            lastAllowedWindow = window; lastAllowedTicks = Environment.TickCount64;
            return;
        }
        Interlocked.Increment(ref UndoneActivations);
        Vela.Application.Diagnostics.AppLog.Warning("test-hook", "activated without the hook's consent, undone: " + UndoneDetail(window, foreground, idle));
        GiveBack("an activation without the hook's consent");
    }

    /// <summary>What the log says of an activation the hook decided: our window and its class, and what the rule was given. Of the
    /// window in the foreground only its kind (<see cref="Foreground"/>): the log never holds the name of another program or the
    /// class of its window (<see cref="Describe"/>).</summary>
    internal static string ActivationDetail(IntPtr window, string className, bool mouse, Foreground foreground, uint idleMilliseconds, bool altDown,
        bool ownerInputInApp, bool cliCommandRunning, bool pointerOnSwitcher, long switcherAgeMilliseconds) =>
        "hwnd 0x" + window.ToString("X") + " class " + className + " (mouse " + mouse + ", foreground " + foreground
        + ", input " + idleMilliseconds + " ms ago, alt " + altDown + ", input in the app " + ownerInputInApp + ", command running " + cliCommandRunning
        + ", pointer on the taskbar " + pointerOnSwitcher + ", switcher " + (switcherAgeMilliseconds < 600_000 ? switcherAgeMilliseconds + " ms ago" : "not seen") + ")";

    /// <summary>What the log says of an activation that was undone: our window, and of the window that had the activation before
    /// only its kind.</summary>
    internal static string UndoneDetail(IntPtr window, Foreground previous, uint idleMilliseconds) =>
        "hwnd 0x" + window.ToString("X") + " (previous " + previous + ", input " + idleMilliseconds + " ms ago)";

    internal static IntPtr Proc(int code, IntPtr wParam, IntPtr lParam)
    {
        if (!Engaged) return CallNextHookEx(activationHook, code, wParam, lParam);
        if (code == HcbtActivate)
        {
            var mouse = lParam != IntPtr.Zero && Marshal.ReadInt32(lParam) != 0;
            var foreground = Describe(GetForegroundWindow());
            var idle = IdleMilliseconds();
            var alt = AltDown();
            var inApp = OwnerInputInApp;
            var cli = Volatile.Read(ref cliRunning) > 0;
            var pointer = PointerOnSwitcher();
            var switcherAge = SwitcherAge();
            var name = new StringBuilder(256);
            GetClassNameW(wParam, name, name.Capacity);
            var detail = ActivationDetail(wParam, name.ToString(), mouse, foreground, idle, alt, inApp, cli, pointer, switcherAge);
            if (AllowActivation(mouse, foreground, idle, alt, inApp, cli, pointer, switcherAge, TestInstance))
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

    /// <summary>Whose window it is. The name of another program and the class of its window are read to tell the shell's switcher
    /// from the rest and go no further: nothing of them is returned, so no log line can hold what the owner has in front.</summary>
    private static Foreground Describe(IntPtr window)
    {
        if (window == IntPtr.Zero) return Foreground.None;
        GetWindowThreadProcessId(window, out var processId);
        if (processId == (uint)Environment.ProcessId) return Foreground.Ours;
        var (program, className) = ProgramAndClass(window, processId);
        return string.Equals(program, "explorer", StringComparison.OrdinalIgnoreCase) && IsSwitcherClass(className) ? Foreground.Shell : Foreground.Other;
    }

    private static (string Program, string ClassName) ProgramAndClass(IntPtr window, uint processId)
    {
        var name = new StringBuilder(256);
        GetClassNameW(window, name, name.Capacity);
        string program;
        try { using var process = Process.GetProcessById((int)processId); program = process.ProcessName; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException) { program = "?"; }
        return (program, name.ToString());
    }

    /// <summary>explorer's taskbar, task switcher, task view or a thumbnail (not its folder windows or the desktop).</summary>
    private static bool IsShellSwitcher(IntPtr window)
    {
        if (GetWindowThreadProcessId(window, out var processId) == 0 || processId == (uint)Environment.ProcessId) return false;
        var name = new StringBuilder(256);
        GetClassNameW(window, name, name.Capacity);
        if (!IsSwitcherClass(name.ToString())) return false;
        return string.Equals(ProgramAndClass(window, processId).Program, "explorer", StringComparison.OrdinalIgnoreCase);
    }

    private static uint IdleMilliseconds()
    {
        var info = new LastInputInfo { Size = (uint)Marshal.SizeOf<LastInputInfo>() };
        return GetLastInputInfo(ref info) ? GetTickCount() - info.Time : uint.MaxValue;
    }
}
