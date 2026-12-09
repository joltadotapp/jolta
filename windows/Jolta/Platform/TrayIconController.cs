using System.Runtime.InteropServices;
using Microsoft.UI.Windowing;
using Microsoft.UI.Xaml;
using WinRT.Interop;

namespace Jolta.Platform;

/// <summary>
/// Self-contained Win32 system tray icon controller built directly on
/// <c>Shell_NotifyIconW</c> and native Win32 menus (<c>user32.dll</c> / <c>shell32.dll</c>)
/// with zero third-party packages.
/// </summary>
/// <remarks>
/// Owns a hidden top-level helper window so it never subclasses or interferes with WinUI 3's
/// <see cref="Window"/> message loop while still receiving <c>TaskbarCreated</c> broadcasts
/// when Explorer restarts.
/// </remarks>
public sealed class TrayIconController : IDisposable
{
    private const uint TrayIconId = 1;
    private const uint WmApp = 0x8000;
    private const uint WmTrayIcon = WmApp + 1;
    private const uint WmNull = 0x0000;
    private const uint WmClose = 0x0010;
    private const uint WmContextMenu = 0x007B;
    private const uint WmSetIcon = 0x0080;
    private const uint WmLButtonUp = 0x0202;
    private const uint WmLButtonDblClk = 0x0203;
    private const uint WmRButtonUp = 0x0205;
    private const uint NinSelect = 0x0400;
    private const uint NinKeySelect = 0x0401;

    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const uint MfString = 0x00000000;
    private const uint MfSeparator = 0x00000800;

    private const uint TpmRightButton = 0x0002;
    private const uint TpmNonotify = 0x0080;
    private const uint TpmReturnCmd = 0x0100;

    private const int SwHide = 0;
    private const int SwShow = 5;
    private const int SwRestore = 9;

    private const uint ImageIcon = 1;
    private const uint LrLoadFromFile = 0x00000010;
    private const int SmCxIcon = 11;
    private const int SmCyIcon = 12;
    private const int SmCxSmIcon = 49;
    private const int SmCySmIcon = 50;

    private static readonly IntPtr IconSmall = IntPtr.Zero;
    private static readonly IntPtr IconBig = new(1);

    private const uint CmdOpen = 1001;
    private const uint CmdSyncNow = 1002;
    private const uint CmdNewMessage = 1003;
    private const uint CmdQuit = 1004;

    private const int MaxTooltipChars = 127;

    private static readonly IntPtr IdiApplication = new(32512);
    private static int _classSequence;

    private readonly Window? _window;
    private readonly AppWindow? _appWindow;
    private readonly IntPtr _mainHwnd;
    private readonly WndProcDelegate _wndProc; // Prevent GC collection while the native window exists.

    private string? _windowClassName;
    private IntPtr _messageHwnd;
    private IntPtr _hIcon;
    private bool _ownsIcon;
    private IntPtr _windowSmallIcon;
    private IntPtr _windowBigIcon;
    private bool _windowIconApplied;
    private uint _taskbarCreatedMsg;
    private string _tooltip = "Jolta";
    private bool _iconAdded;
    private bool _started;
    private bool _quitting;
    private bool _disposed;

    /// <summary>
    /// When <see langword="true"/>, <see cref="HandleClosing"/> hides the main window to the
    /// tray instead of closing the application unless <see cref="RequestQuit"/> was invoked.
    /// </summary>
    public bool MinimizeToTrayOnClose { get; set; }

    /// <summary>True while the tray icon is registered in the notification area.</summary>
    public bool IsActive => _iconAdded && !_disposed;

    /// <summary>True when the main window has been hidden to the system tray.</summary>
    public bool IsWindowHidden { get; private set; }

    /// <summary>Current unread count reflected in the tray icon tooltip.</summary>
    public uint UnreadCount { get; private set; }

    /// <summary>Raised when the user left-clicks the tray icon or picks "Open Jolta".</summary>
    public event Action? OpenRequested;

    /// <summary>Raised when the user picks "Sync Now" from the tray context menu.</summary>
    public event Action? SyncNowRequested;

    /// <summary>Raised when the user picks "New Message" from the tray context menu.</summary>
    public event Action? NewMessageRequested;

    /// <summary>Raised when the user picks "Quit" from the tray context menu.</summary>
    public event Action? QuitRequested;

    public TrayIconController(Window window)
    {
        _window = window ?? throw new ArgumentNullException(nameof(window));
        _mainHwnd = WindowNative.GetWindowHandle(window);
        _appWindow = window.AppWindow;
        _wndProc = WindowProc;
    }

    public TrayIconController(IntPtr mainWindowHandle)
    {
        _mainHwnd = mainWindowHandle;
        _wndProc = WindowProc;
    }

    /// <summary>
    /// Creates the hidden Win32 callback window, applies the Jolta icon to the main window,
    /// and adds the Jolta icon to the system tray. Safe to call repeatedly; fails silently
    /// if the notification area is unavailable.
    /// </summary>
    public void Start()
    {
        if (_started || _disposed) return;
        _started = true;

        try
        {
            ApplyWindowIcon();

            _taskbarCreatedMsg = RegisterWindowMessageW("TaskbarCreated");
            CreateMessageWindow();
            if (_messageHwnd == IntPtr.Zero) return;

            (_hIcon, _ownsIcon) = LoadTrayIcon();
            AddTrayIcon();
        }
        catch
        {
            // Never crash startup if the shell tray is unavailable (e.g., headless CI).
        }
    }

    /// <summary>
    /// Applies <c>Assets\jolta.ico</c> to the main window's title bar, taskbar, and Alt-Tab
    /// switcher via <see cref="AppWindow.SetIcon(string)"/> (falling back to Win32
    /// <c>WM_SETICON</c> small/big icons). Leaves the current default icon untouched if the
    /// asset file is missing.
    /// </summary>
    public void ApplyWindowIcon()
    {
        if (_disposed || _windowIconApplied) return;

        string? iconPath = ResolveIconPath();
        if (iconPath is null) return;

        bool applied = false;
        if (_appWindow is not null)
        {
            try
            {
                _appWindow.SetIcon(iconPath);
                applied = true;
            }
            catch
            {
                // Fall back to Win32 WM_SETICON below.
            }
        }

        if (!applied && _mainHwnd != IntPtr.Zero)
        {
            try
            {
                int smCx = GetSystemMetrics(SmCxSmIcon);
                int smCy = GetSystemMetrics(SmCySmIcon);
                if (smCx <= 0) smCx = 16;
                if (smCy <= 0) smCy = 16;

                int bigCx = GetSystemMetrics(SmCxIcon);
                int bigCy = GetSystemMetrics(SmCyIcon);
                if (bigCx <= 0) bigCx = 32;
                if (bigCy <= 0) bigCy = 32;

                IntPtr smallIcon = LoadImageW(IntPtr.Zero, iconPath, ImageIcon, smCx, smCy, LrLoadFromFile);
                if (smallIcon != IntPtr.Zero)
                {
                    _windowSmallIcon = smallIcon;
                    SendMessageW(_mainHwnd, WmSetIcon, IconSmall, smallIcon);
                    applied = true;
                }

                IntPtr bigIcon = LoadImageW(IntPtr.Zero, iconPath, ImageIcon, bigCx, bigCy, LrLoadFromFile);
                if (bigIcon != IntPtr.Zero)
                {
                    _windowBigIcon = bigIcon;
                    SendMessageW(_mainHwnd, WmSetIcon, IconBig, bigIcon);
                    applied = true;
                }
            }
            catch
            {
                // Keep the default window icon if Win32 icon assignment fails.
            }
        }

        if (applied)
        {
            _windowIconApplied = true;
        }
    }

    /// <summary>
    /// Updates the unread count shown in the tray tooltip: <c>"Jolta"</c> when 0, or
    /// <c>"Jolta — N unread"</c> when greater than 0.
    /// </summary>
    public void SetUnreadCount(uint count)
    {
        UnreadCount = count;
        string tip = count == 0 ? "Jolta" : $"Jolta \u2014 {count} unread";
        SetTooltip(tip);
    }

    /// <summary>
    /// Updates the tray icon hover tooltip text directly.
    /// </summary>
    public void SetTooltip(string tooltip)
    {
        string normalized = string.IsNullOrWhiteSpace(tooltip) ? "Jolta" : tooltip.Trim();
        if (normalized.Length > MaxTooltipChars)
        {
            normalized = normalized[..MaxTooltipChars];
        }

        _tooltip = normalized;

        if (!_iconAdded || _disposed || _messageHwnd == IntPtr.Zero) return;

        try
        {
            var nid = CreateNotifyIconData(NifTip);
            Shell_NotifyIconW(NimModify, ref nid);
        }
        catch
        {
            // Ignore transient shell update errors.
        }
    }

    /// <summary>
    /// Hides the main window while leaving the app running in the system tray.
    /// </summary>
    public void HideWindow()
    {
        if (_disposed) return;

        try
        {
            if (_appWindow is not null)
            {
                _appWindow.Hide();
            }
            else if (_mainHwnd != IntPtr.Zero)
            {
                ShowWindowNative(_mainHwnd, SwHide);
            }
            IsWindowHidden = true;
        }
        catch
        {
            // Ignore window state errors during shutdown.
        }
    }

    /// <summary>
    /// Restores, shows, and brings the main window to the foreground.
    /// </summary>
    public void ShowWindow()
    {
        if (_disposed) return;

        try
        {
            if (_appWindow is not null)
            {
                _appWindow.Show();
            }

            if (_mainHwnd != IntPtr.Zero)
            {
                ShowWindowNative(_mainHwnd, IsIconic(_mainHwnd) ? SwRestore : SwShow);
                SetForegroundWindow(_mainHwnd);
            }

            _window?.Activate();
            IsWindowHidden = false;
        }
        catch
        {
            // Ignore focus/activation failures if the window is already closing.
        }
    }

    /// <summary>
    /// Wire this to <c>AppWindow.Closing</c> to honor <see cref="MinimizeToTrayOnClose"/>.
    /// Returns <see langword="true"/> if the close was intercepted and hidden to the tray.
    /// </summary>
    public bool HandleClosing(AppWindowClosingEventArgs args)
    {
        if (args is null) return false;
        if (!MinimizeToTrayOnClose || _quitting || _disposed) return false;

        args.Cancel = true;
        HideWindow();
        return true;
    }

    /// <summary>
    /// Marks the app as explicitly quitting (bypassing <see cref="MinimizeToTrayOnClose"/>)
    /// and notifies <see cref="QuitRequested"/> or closes the main window directly.
    /// </summary>
    public void RequestQuit()
    {
        _quitting = true;

        if (QuitRequested is { } handler)
        {
            handler.Invoke();
            return;
        }

        if (_window is not null)
        {
            _window.Close();
        }
        else if (_mainHwnd != IntPtr.Zero)
        {
            PostMessageW(_mainHwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
        }
    }

    private void CreateMessageWindow()
    {
        IntPtr hInstance = GetModuleHandleW(null);
        int seq = Interlocked.Increment(ref _classSequence);
        string className = $"JoltaTrayMsgWnd_{Environment.ProcessId}_{seq}";

        var wc = new WNDCLASSEXW
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = hInstance,
            lpszClassName = className,
        };

        ushort atom = RegisterClassExW(ref wc);
        if (atom == 0) return;

        _windowClassName = className;

        // Use a hidden top-level window (hWndParent = 0) instead of HWND_MESSAGE so Windows
        // delivers TaskbarCreated broadcast messages if Explorer restarts.
        _messageHwnd = CreateWindowExW(
            0,
            className,
            "Jolta Tray",
            0,
            0,
            0,
            0,
            0,
            IntPtr.Zero,
            IntPtr.Zero,
            hInstance,
            IntPtr.Zero);

        if (_messageHwnd == IntPtr.Zero)
        {
            UnregisterClassW(className, hInstance);
            _windowClassName = null;
        }
    }

    private void AddTrayIcon()
    {
        if (_messageHwnd == IntPtr.Zero || _disposed) return;

        var nid = CreateNotifyIconData(NifMessage | NifIcon | NifTip);
        _iconAdded = Shell_NotifyIconW(NimAdd, ref nid);
    }

    private NOTIFYICONDATAW CreateNotifyIconData(uint flags) => new()
    {
        cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATAW>(),
        hWnd = _messageHwnd,
        uID = TrayIconId,
        uFlags = flags,
        uCallbackMessage = WmTrayIcon,
        hIcon = _hIcon,
        szTip = _tooltip,
        szInfo = string.Empty,
        szInfoTitle = string.Empty,
    };

    private static string? ResolveIconPath()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] iconCandidates =
        [
            Path.Combine(baseDir, "Assets", "jolta.ico"),
            Path.Combine(baseDir, "jolta.ico"),
        ];

        foreach (var path in iconCandidates)
        {
            if (File.Exists(path))
            {
                return path;
            }
        }

        return null;
    }

    private static (IntPtr Icon, bool OwnsIcon) LoadTrayIcon()
    {
        int cx = GetSystemMetrics(SmCxSmIcon);
        int cy = GetSystemMetrics(SmCySmIcon);
        if (cx <= 0) cx = 16;
        if (cy <= 0) cy = 16;

        string? iconPath = ResolveIconPath();
        if (iconPath is not null)
        {
            IntPtr loaded = LoadImageW(IntPtr.Zero, iconPath, ImageIcon, cx, cy, LrLoadFromFile);
            if (loaded != IntPtr.Zero)
            {
                return (loaded, true);
            }
        }

        string? exePath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(exePath))
        {
            IntPtr[] smallIcons = new IntPtr[1];
            uint extracted = ExtractIconExW(exePath, 0, null, smallIcons, 1);
            if (extracted > 0 && smallIcons[0] != IntPtr.Zero)
            {
                return (smallIcons[0], true);
            }
        }

        // Shared system icon — must not be passed to DestroyIcon.
        IntPtr fallback = LoadIconW(IntPtr.Zero, IdiApplication);
        return (fallback, false);
    }

    private IntPtr WindowProc(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmTrayIcon)
        {
            HandleTrayMessage(lParam);
            return IntPtr.Zero;
        }

        if (_taskbarCreatedMsg != 0 && msg == _taskbarCreatedMsg)
        {
            // Explorer restarted; re-register the tray icon.
            _iconAdded = false;
            AddTrayIcon();
            return IntPtr.Zero;
        }

        return DefWindowProcW(hWnd, msg, wParam, lParam);
    }

    private void HandleTrayMessage(IntPtr lParam)
    {
        uint mouseMsg = unchecked((uint)(lParam.ToInt64() & 0xFFFF));
        switch (mouseMsg)
        {
            case WmLButtonUp:
            case WmLButtonDblClk:
            case NinSelect:
            case NinKeySelect:
                ShowWindow();
                OpenRequested?.Invoke();
                break;

            case WmRButtonUp:
            case WmContextMenu:
                ShowContextMenu();
                break;
        }
    }

    private void ShowContextMenu()
    {
        if (_messageHwnd == IntPtr.Zero || _disposed) return;

        IntPtr hMenu = CreatePopupMenu();
        if (hMenu == IntPtr.Zero) return;

        uint selectedCmd;
        try
        {
            AppendMenuW(hMenu, MfString, new UIntPtr(CmdOpen), "Open Jolta");
            AppendMenuW(hMenu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MfString, new UIntPtr(CmdSyncNow), "Sync Now");
            AppendMenuW(hMenu, MfString, new UIntPtr(CmdNewMessage), "New Message");
            AppendMenuW(hMenu, MfSeparator, UIntPtr.Zero, null);
            AppendMenuW(hMenu, MfString, new UIntPtr(CmdQuit), "Quit");
            SetMenuDefaultItem(hMenu, CmdOpen, 0);

            if (!GetCursorPos(out POINT pt))
            {
                return;
            }

            // Per Win32 TrackPopupMenu documentation: foreground the owner window before
            // tracking and post WM_NULL afterwards so clicking outside dismisses the menu.
            SetForegroundWindow(_messageHwnd);
            selectedCmd = TrackPopupMenuEx(
                hMenu,
                TpmRightButton | TpmReturnCmd | TpmNonotify,
                pt.X,
                pt.Y,
                _messageHwnd,
                IntPtr.Zero);
            PostMessageW(_messageHwnd, WmNull, IntPtr.Zero, IntPtr.Zero);
        }
        finally
        {
            DestroyMenu(hMenu);
        }

        switch (selectedCmd)
        {
            case CmdOpen:
                ShowWindow();
                OpenRequested?.Invoke();
                break;
            case CmdSyncNow:
                SyncNowRequested?.Invoke();
                break;
            case CmdNewMessage:
                ShowWindow();
                NewMessageRequested?.Invoke();
                break;
            case CmdQuit:
                RequestQuit();
                break;
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_iconAdded && _messageHwnd != IntPtr.Zero)
            {
                var nid = CreateNotifyIconData(0);
                Shell_NotifyIconW(NimDelete, ref nid);
                _iconAdded = false;
            }
        }
        catch { }

        try
        {
            if (_messageHwnd != IntPtr.Zero)
            {
                DestroyWindow(_messageHwnd);
                _messageHwnd = IntPtr.Zero;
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

        try
        {
            if (_ownsIcon && _hIcon != IntPtr.Zero)
            {
                DestroyIcon(_hIcon);
                _hIcon = IntPtr.Zero;
                _ownsIcon = false;
            }
        }
        catch { }

        try
        {
            if (_windowSmallIcon != IntPtr.Zero)
            {
                DestroyIcon(_windowSmallIcon);
                _windowSmallIcon = IntPtr.Zero;
            }
            if (_windowBigIcon != IntPtr.Zero)
            {
                DestroyIcon(_windowBigIcon);
                _windowBigIcon = IntPtr.Zero;
            }
        }
        catch { }
    }

    // MARK: - Win32 P/Invoke

    private delegate IntPtr WndProcDelegate(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT
    {
        public int X;
        public int Y;
    }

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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATAW
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr GetModuleHandleW(string? lpModuleName);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NOTIFYICONDATAW lpData);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint ExtractIconExW(
        string lpszFile,
        int nIconIndex,
        IntPtr[]? phiconLarge,
        IntPtr[]? phiconSmall,
        uint nIcons);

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

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr CreatePopupMenu();

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AppendMenuW(IntPtr hMenu, uint uFlags, UIntPtr uIDNewItem, string? lpNewItem);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetMenuDefaultItem(IntPtr hMenu, uint uItem, uint fByPos);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyMenu(IntPtr hMenu);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint TrackPopupMenuEx(
        IntPtr hMenu,
        uint uFlags,
        int x,
        int y,
        IntPtr hWnd,
        IntPtr lptpm);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out POINT lpPoint);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "ShowWindow", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindowNative(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr LoadImageW(
        IntPtr hInst,
        string name,
        uint type,
        int cx,
        int cy,
        uint fuLoad);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern IntPtr LoadIconW(IntPtr hInstance, IntPtr lpIconName);

    [DllImport("user32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int GetSystemMetrics(int nIndex);
}
