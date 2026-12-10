using System.Globalization;
using System.Runtime.InteropServices;

namespace Jolta.Platform;

/// <summary>
/// Renders a crisp unread count badge onto the main window's Windows taskbar button
/// using Win32 <c>ITaskbarList3.SetOverlayIcon</c>. Used for unpackaged installs
/// (standard Setup EXE and portable ZIPs) where WinRT <c>BadgeUpdateManager</c> is
/// unavailable because there is no MSIX package identity.
/// </summary>
public sealed class TaskbarBadgeOverlay : IDisposable
{
    private const int BadgeSize = 32;
    private const int BiRgb = 0;
    private const uint DibRgbColors = 0;
    private const int FwBold = 700;
    private const uint AntialiasedQuality = 4;
    private const uint DtCenter = 0x00000001;
    private const uint DtVCenter = 0x00000004;
    private const uint DtSingleLine = 0x00000020;
    private const int TransparentBk = 1;

    // Jolta Graphite accent (#E05A2B) for badge pill background.
    private const byte AccentR = 0xE0;
    private const byte AccentG = 0x5A;
    private const byte AccentB = 0x2B;

    private readonly IntPtr _hwnd;
    private readonly uint _taskbarButtonCreatedMsg;
    private readonly SubclassProc _subclassProc;
    private bool _subclassed;
    private ITaskbarList3? _taskbar;
    private IntPtr _currentIcon;
    private uint _lastCount;
    private bool _disposed;

    public TaskbarBadgeOverlay(IntPtr mainWindowHandle)
    {
        _hwnd = mainWindowHandle;
        _taskbarButtonCreatedMsg = RegisterWindowMessageW("TaskbarButtonCreated");
        _subclassProc = WindowSubclassProc;
        if (_hwnd != IntPtr.Zero && _taskbarButtonCreatedMsg != 0)
        {
            _subclassed = SetWindowSubclass(_hwnd, _subclassProc, new UIntPtr(1), IntPtr.Zero);
        }
    }

    private IntPtr WindowSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData)
    {
        if (uMsg == _taskbarButtonCreatedMsg && !_disposed)
        {
            ReleaseTaskbar();
            if (_lastCount > 0)
            {
                ApplyCount(_lastCount);
            }
        }
        return DefSubclassProc(hWnd, uMsg, wParam, lParam);
    }

    public void SetCount(uint count)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        _lastCount = count;
        ApplyCount(count);
    }

    /// <summary>Re-applies the active badge after Windows Explorer restarts.</summary>
    public void Reapply()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        ReleaseTaskbar();
        if (_lastCount > 0)
        {
            ApplyCount(_lastCount);
        }
    }

    private void ApplyCount(uint count)
    {
        var taskbar = EnsureTaskbar();
        if (taskbar is null) return;

        IntPtr previous = _currentIcon;
        IntPtr next = IntPtr.Zero;

        try
        {
            if (count == 0)
            {
                _currentIcon = IntPtr.Zero;
                taskbar.SetOverlayIcon(_hwnd, IntPtr.Zero, null);
                return;
            }

            string label = count > 99 ? "99+" : count.ToString(CultureInfo.InvariantCulture);
            next = CreateBadgeIcon(label);
            if (next == IntPtr.Zero) return;

            _currentIcon = next;
            string description = count == 1 ? "1 unread conversation" : $"{count} unread conversations";
            taskbar.SetOverlayIcon(_hwnd, next, description);
            next = IntPtr.Zero; // Ownership transferred to _currentIcon.
        }
        catch
        {
            // Never allow taskbar shell errors to interrupt mail sync or UI.
        }
        finally
        {
            if (previous != IntPtr.Zero && previous != _currentIcon)
            {
                DestroyIcon(previous);
            }
            if (next != IntPtr.Zero)
            {
                DestroyIcon(next);
            }
        }
    }

    private ITaskbarList3? EnsureTaskbar()
    {
        if (_taskbar is not null) return _taskbar;
        try
        {
            var instance = (ITaskbarList3)new TaskbarListCoClass();
            instance.HrInit();
            _taskbar = instance;
            return _taskbar;
        }
        catch
        {
            return null;
        }
    }

    private void ReleaseTaskbar()
    {
        if (_taskbar is not null)
        {
            try { Marshal.ReleaseComObject(_taskbar); } catch { }
            _taskbar = null;
        }
    }

    private static IntPtr CreateBadgeIcon(string text)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero);
        if (screenDc == IntPtr.Zero) return IntPtr.Zero;

        IntPtr memDc = IntPtr.Zero;
        IntPtr textBmp = IntPtr.Zero;
        IntPtr colorBmp = IntPtr.Zero;
        IntPtr maskBmp = IntPtr.Zero;
        IntPtr font = IntPtr.Zero;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return IntPtr.Zero;

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = BadgeSize,
                    biHeight = -BadgeSize, // top-down DIB
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = BiRgb,
                },
            };

            // 1. Render anti-aliased white text onto a black 32-bit DIB to obtain a clean text alpha mask.
            textBmp = CreateDIBSection(memDc, ref bmi, DibRgbColors, out IntPtr textBits, IntPtr.Zero, 0);
            if (textBmp == IntPtr.Zero || textBits == IntPtr.Zero) return IntPtr.Zero;

            int pixelCount = BadgeSize * BadgeSize;
            int byteCount = pixelCount * 4;
            var textBuf = new byte[byteCount];
            Marshal.Copy(textBuf, 0, textBits, byteCount);

            IntPtr oldBmp = SelectObject(memDc, textBmp);
            int fontHeight = text.Length switch
            {
                1 => -22,
                2 => -19,
                _ => -14,
            };
            font = CreateFontW(fontHeight, 0, 0, 0, FwBold, 0, 0, 0, 0, 0, 0, AntialiasedQuality, 0, "Segoe UI");
            IntPtr oldFont = font != IntPtr.Zero ? SelectObject(memDc, font) : IntPtr.Zero;
            SetBkMode(memDc, TransparentBk);
            SetTextColor(memDc, 0x00FFFFFF); // pure white

            var rect = new RECT { Left = 0, Top = -1, Right = BadgeSize, Bottom = BadgeSize - 1 };
            DrawTextW(memDc, text, text.Length, ref rect, DtCenter | DtVCenter | DtSingleLine);
            GdiFlush();

            if (oldFont != IntPtr.Zero) SelectObject(memDc, oldFont);
            SelectObject(memDc, oldBmp);
            Marshal.Copy(textBits, textBuf, 0, byteCount);

            // 2. Composite anti-aliased #E05A2B circle + white text into a premultiplied BGRA DIB.
            colorBmp = CreateDIBSection(memDc, ref bmi, DibRgbColors, out IntPtr colorBits, IntPtr.Zero, 0);
            if (colorBmp == IntPtr.Zero || colorBits == IntPtr.Zero) return IntPtr.Zero;

            var colorBuf = new byte[byteCount];
            double center = (BadgeSize - 1) * 0.5;
            double radius = BadgeSize * 0.5 - 0.75;

            for (int y = 0; y < BadgeSize; y++)
            {
                double dy = y - center;
                for (int x = 0; x < BadgeSize; x++)
                {
                    double dx = x - center;
                    double dist = Math.Sqrt(dx * dx + dy * dy);
                    double circleAlpha = Math.Clamp(radius + 0.6 - dist, 0.0, 1.0);
                    if (circleAlpha <= 0.0) continue;

                    int idx = (y * BadgeSize + x) * 4;
                    double textAlpha = textBuf[idx + 2] / 255.0; // red channel luminance

                    double r = AccentR + (255.0 - AccentR) * textAlpha;
                    double g = AccentG + (255.0 - AccentG) * textAlpha;
                    double b = AccentB + (255.0 - AccentB) * textAlpha;

                    // Premultiply RGB by outer circle alpha for crisp 32-bit ARGB HICON rendering.
                    colorBuf[idx + 0] = (byte)Math.Clamp(Math.Round(b * circleAlpha), 0, 255);
                    colorBuf[idx + 1] = (byte)Math.Clamp(Math.Round(g * circleAlpha), 0, 255);
                    colorBuf[idx + 2] = (byte)Math.Clamp(Math.Round(r * circleAlpha), 0, 255);
                    colorBuf[idx + 3] = (byte)Math.Clamp(Math.Round(255.0 * circleAlpha), 0, 255);
                }
            }
            Marshal.Copy(colorBuf, 0, colorBits, byteCount);

            maskBmp = CreateBitmap(BadgeSize, BadgeSize, 1, 1, IntPtr.Zero);
            if (maskBmp == IntPtr.Zero) return IntPtr.Zero;

            var iconInfo = new ICONINFO
            {
                fIcon = true,
                xHotspot = 0,
                yHotspot = 0,
                hbmMask = maskBmp,
                hbmColor = colorBmp,
            };
            return CreateIconIndirect(ref iconInfo);
        }
        finally
        {
            if (font != IntPtr.Zero) DeleteObject(font);
            if (maskBmp != IntPtr.Zero) DeleteObject(maskBmp);
            if (colorBmp != IntPtr.Zero) DeleteObject(colorBmp);
            if (textBmp != IntPtr.Zero) DeleteObject(textBmp);
            if (memDc != IntPtr.Zero) DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        if (_subclassed && _hwnd != IntPtr.Zero)
        {
            try { RemoveWindowSubclass(_hwnd, _subclassProc, new UIntPtr(1)); } catch { }
            _subclassed = false;
        }

        try
        {
            if (_taskbar is not null && _hwnd != IntPtr.Zero)
            {
                _taskbar.SetOverlayIcon(_hwnd, IntPtr.Zero, null);
            }
        }
        catch { }

        if (_currentIcon != IntPtr.Zero)
        {
            DestroyIcon(_currentIcon);
            _currentIcon = IntPtr.Zero;
        }
        ReleaseTaskbar();
    }

    [ComImport]
    [Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
    [ClassInterface(ClassInterfaceType.None)]
    private class TaskbarListCoClass;

    [ComImport]
    [Guid("EA1AFB91-9E28-4B86-90E9-9E9F8A5EEFAF")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList3
    {
        // ITaskbarList
        [PreserveSig] int HrInit();
        [PreserveSig] int AddTab(IntPtr hwnd);
        [PreserveSig] int DeleteTab(IntPtr hwnd);
        [PreserveSig] int ActivateTab(IntPtr hwnd);
        [PreserveSig] int SetActiveAlt(IntPtr hwnd);

        // ITaskbarList2
        [PreserveSig] int MarkFullscreenWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool fFullscreen);

        // ITaskbarList3
        [PreserveSig] int SetProgressValue(IntPtr hwnd, ulong ullCompleted, ulong ullTotal);
        [PreserveSig] int SetProgressState(IntPtr hwnd, int tbpFlags);
        [PreserveSig] int RegisterTab(IntPtr hwndTab, IntPtr hwndMDI);
        [PreserveSig] int UnregisterTab(IntPtr hwndTab);
        [PreserveSig] int SetTabOrder(IntPtr hwndTab, IntPtr hwndInsertBefore);
        [PreserveSig] int SetTabActive(IntPtr hwndTab, IntPtr hwndMDI, uint dwReserved);
        [PreserveSig] int ThumbBarAddButtons(IntPtr hwnd, uint cButtons, IntPtr pButtons);
        [PreserveSig] int ThumbBarUpdateButtons(IntPtr hwnd, uint cButtons, IntPtr pButtons);
        [PreserveSig] int ThumbBarSetImageList(IntPtr hwnd, IntPtr himl);
        [PreserveSig] int SetOverlayIcon(IntPtr hwnd, IntPtr hIcon, [MarshalAs(UnmanagedType.LPWStr)] string? pszDescription);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        [MarshalAs(UnmanagedType.Bool)] public bool fIcon;
        public uint xHotspot;
        public uint yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BITMAPINFO pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, IntPtr lpBits);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern int SetBkMode(IntPtr hdc, int mode);

    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(IntPtr hdc, uint color);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFontW(
        int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight,
        uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet,
        uint iOutPrecision, uint iClipPrecision, uint iQuality, uint iPitchAndFamily,
        string pszFaceName);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int DrawTextW(IntPtr hdc, string lpchText, int cchText, ref RECT lprc, uint format);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GdiFlush();

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref ICONINFO piconinfo);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    private delegate IntPtr SubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam, UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessageW(string lpString);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass, IntPtr dwRefData);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RemoveWindowSubclass(IntPtr hWnd, SubclassProc pfnSubclass, UIntPtr uIdSubclass);

    [DllImport("comctl32.dll", ExactSpelling = true)]
    private static extern IntPtr DefSubclassProc(IntPtr hWnd, uint uMsg, IntPtr wParam, IntPtr lParam);
}
