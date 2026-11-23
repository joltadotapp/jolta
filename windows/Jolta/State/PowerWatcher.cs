using System.Runtime.InteropServices;
using JoltaFFI;
using Microsoft.UI.Dispatching;

namespace Jolta.State;

/// <summary>
/// Mirrors <c>apple/Jolta/Power.swift</c> on Windows using a lightweight hidden top-level
/// Win32 window (<c>user32.dll</c>, zero NuGet packages) to observe system wake events
/// (<c>WM_POWERBROADCAST</c>: <c>PBT_APMRESUMEAUTOMATIC</c> / <c>PBT_APMRESUMESUSPEND</c>)
/// and power source changes (<c>PBT_APMPOWERSTATUSCHANGE</c>).
/// </summary>
public sealed class PowerWatcher : IDisposable
{
    private const uint WmPowerBroadcast = 0x0218;
    private const nuint PbtApmResumeSuspend = 0x0007;
    private const nuint PbtApmPowerStatusChange = 0x000A;
    private const nuint PbtApmResumeAutomatic = 0x0012;
    private const long WakeCoalesceMs = 2000;

    private static int _classSequence;

    private readonly DispatcherQueue _dispatcher;
    private readonly Action _onWake;
    private readonly Core? _core;
    private readonly WndProcDelegate _wndProc; // Keep delegate alive while native window exists.

    private string? _windowClassName;
    private IntPtr _hwnd;
    private long _lastWakeTick;
    private bool _disposed;

    /// <summary>
    /// Creates and starts the hidden power-broadcast watcher window.
    /// <paramref name="onWake"/> is dispatched onto <paramref name="dispatcher"/> when the
    /// machine resumes from sleep or hibernation. When <paramref name="core"/> is provided,
    /// AC/battery-saver status is also reported to <see cref="Core.SetAiBackgroundAllowed"/>.
    /// </summary>
    public PowerWatcher(DispatcherQueue dispatcher, Action onWake, Core? core = null)
    {
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _onWake = onWake ?? throw new ArgumentNullException(nameof(onWake));
        _core = core;
        _wndProc = WindowProc;

        try
        {
            CreateHiddenWindow();
            UpdateAiBackgroundPowerState();
        }
        catch
        {
            // Never block startup if Win32 window registration fails in restricted environments.
        }
    }

    /// <summary>
    /// True when the hidden Win32 broadcast listener window is active.
    /// </summary>
    public bool IsActive => _hwnd != IntPtr.Zero && !_disposed;

    /// <summary>
    /// Checks whether the machine is on AC power and not in Windows Battery Saver mode.
    /// </summary>
    public static bool IsAiBackgroundAllowed()
    {
        try
        {
            if (!GetSystemPowerStatus(out var status))
            {
                return true;
            }

            // ACLineStatus: 0 = Offline (battery), 1 = Online (AC), 255 = Unknown.
            bool onMains = status.ACLineStatus != 0;
            // SystemStatusFlag: 1 = Battery Saver is on, 0 = off.
            bool batterySaver = status.SystemStatusFlag == 1;
            return onMains && !batterySaver;
        }
        catch
        {
            return true;
        }
    }

    private void CreateHiddenWindow()
    {
        IntPtr hInstance = GetModuleHandleW(null);
        int seq = Interlocked.Increment(ref _classSequence);
        string className = $"JoltaPowerWatcherWnd_{Environment.ProcessId}_{seq}";

        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = className,
        };

        ushort atom = RegisterClassExW(ref wc);
        if (atom == 0)
        {
            return;
        }

        _windowClassName = className;

        // Top-level hidden window (hWndParent = 0, not HWND_MESSAGE) so Windows delivers
        // WM_POWERBROADCAST system notifications.
        _hwnd = CreateWindowExW(
            0,
            className,
            "Jolta Power Watcher",
            0,
            0,
            0,
            0,
            0,
            IntPtr.Zero,
            IntPtr.Zero,
            hInstance,
            IntPtr.Zero);

        if (_hwnd == IntPtr.Zero)
        {
            UnregisterClassW(className, hInstance);
            _windowClassName = null;
        }
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmPowerBroadcast && !_disposed)
        {
            nuint eventType = unchecked((nuint)wParam.ToInt64());
            if (eventType == PbtApmResumeAutomatic || eventType == PbtApmResumeSuspend)
            {
                HandleWakeBroadcast();
                UpdateAiBackgroundPowerState();
                return new IntPtr(1);
            }

            if (eventType == PbtApmPowerStatusChange)
            {
                UpdateAiBackgroundPowerState();
                return new IntPtr(1);
            }
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void HandleWakeBroadcast()
    {
        // Windows commonly emits PBT_APMRESUMEAUTOMATIC followed immediately by
        // PBT_APMRESUMESUSPEND when a user wakes the PC; coalesce rapid duplicates.
        long now = Environment.TickCount64;
        long previous = Interlocked.Read(ref _lastWakeTick);
        if (previous != 0 && now - previous < WakeCoalesceMs)
        {
            return;
        }
        Interlocked.Exchange(ref _lastWakeTick, now);

        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed) return;
            try
            {
                _onWake();
            }
            catch
            {
                // Keep watcher resilient across wake callbacks.
            }
        });
    }

    private void UpdateAiBackgroundPowerState()
    {
        if (_core is null || _disposed) return;

        bool allowed = IsAiBackgroundAllowed();
        _dispatcher.TryEnqueue(() =>
        {
            if (_disposed) return;
            try
            {
                _core.SetAiBackgroundAllowed(allowed);
            }
            catch
            {
                // Best-effort power hint to core.
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_hwnd != IntPtr.Zero)
            {
                DestroyWindow(_hwnd);
                _hwnd = IntPtr.Zero;
            }
        }
        catch { }

        try
        {
            if (_windowClassName is not null)
            {
                UnregisterClassW(_windowClassName, GetModuleHandleW(null));
                _windowClassName = null;
            }
        }
        catch { }
    }

    // MARK: - Win32 P/Invoke

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public IntPtr lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public IntPtr hInstance;
        public IntPtr hIcon;
        public IntPtr hCursor;
        public IntPtr hbrBackground;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string? lpszMenuName;
        [MarshalAs(UnmanagedType.LPWStr)]
        public string lpszClassName;
        public IntPtr hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterClassW(string lpClassName, IntPtr hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        IntPtr hWndParent,
        IntPtr hMenu,
        IntPtr hInstance,
        IntPtr lpParam);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);
}
