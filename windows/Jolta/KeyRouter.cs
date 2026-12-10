using System.Runtime.InteropServices;
using System.Text;
using Microsoft.UI.Input;
using Microsoft.UI.Xaml;
using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Input;
using Windows.System;
using Windows.UI.Core;

namespace Jolta;

public enum MailCommand
{
    Next,
    Previous,
    ExtendNext,
    ExtendPrevious,
    Open,
    Search,
    ScrollDown,
    ScrollUp,
    Find,
    Select,
    Archive,
    Trash,
    ToggleRead,
    Star,
    Snooze,
    Move,
    Label,
    Undo,
    Compose,
    NewMessage,
    Reply,
    AlternateReply,
    ReplyAll,
    Forward,
    ToggleVip,
    Unsubscribe,
    Summarize,
    SaveAttachments,
    NextSection,
    PrevSection,
    Help,
    CommandPalette,
    ToggleSidebar,
    ToggleTheme,
    ModeMail,
    ModeCalendar,
    ToggleDayPanel,
    OpenSettings,
    BookHold,
    FindTime,
    QuickCreate,
    GoToDate,
    OutOfOffice,
    FocusTime,
    ZoomIn,
    ZoomOut,
    ZoomReset,
    Escape,
    GoInbox,
    GoStarred,
    GoSnoozed,
    GoSent,
    GoDrafts,
    GoArchive,
}

/// <summary>
/// Centralized keyboard router mirroring apple/Jolta/Keymap.swift:
/// handles single-key triage commands, Ctrl/Shift shortcuts, and two-key `g` chords
/// (with a 1.5s timeout), while yielding to focused text controls and active overlays.
/// </summary>
public sealed class KeyRouter
{
    private string? _prefix;
    private DateTimeOffset _prefixStarted;

    /// <summary>Optional hook for active modal overlays (palette, compose, help) to intercept keys first.</summary>
    public Func<KeyRoutedEventArgs, bool>? OverlayKeyHandler { get; set; }

    /// <summary>True when a text-entry surface (search, find, compose, dialog) currently owns typing.</summary>
    public Func<bool>? IsTextInputFocused { get; set; }

    public event Action<MailCommand>? CommandInvoked;

    public void ResetPrefix() => _prefix = null;

    public bool HandlePreviewKeyDown(KeyRoutedEventArgs e)
    {
        if (OverlayKeyHandler is not null && OverlayKeyHandler(e))
        {
            return true;
        }

        bool ctrl = IsKeyDown(VirtualKey.Control);
        bool shift = IsKeyDown(VirtualKey.Shift);
        bool alt = IsKeyDown(VirtualKey.Menu);

        // Ctrl shortcuts work even while text inputs or WebView2 have focus.
        if (ctrl && !alt)
        {
            if (TryTranslateCtrlShortcut(e.Key, shift) is { } ctrlCmd)
            {
                return Dispatch(e, ctrlCmd);
            }
            return false;
        }

        // Escape always leaves text inputs / clears selection.
        if (!ctrl && !alt && e.Key == VirtualKey.Escape)
        {
            _prefix = null;
            return Dispatch(e, MailCommand.Escape);
        }

        // Never steal single-key commands while a TextBox / PasswordBox / RichEditBox has focus.
        if (IsTextInputFocused?.Invoke() == true)
        {
            return false;
        }

        char? typedChar = TryResolveTypedChar((uint)e.Key, ctrl, shift, alt);
        if (TryTranslateUnmodifiedOrChord(e.Key, ctrl, shift, alt, typedChar, allowArrowNav: true, allowTabSection: true, out var cmd))
        {
            if (cmd is { } matched)
            {
                return Dispatch(e, matched);
            }
            e.Handled = true;
            return true;
        }

        return false;
    }

    /// <summary>
    /// Resolves a Win32 keydown intercepted while the locked-down reader WebView2 owns focus.
    /// Lets text-selection and clipboard shortcuts (Ctrl+C, Ctrl+A, arrow keys, Shift+arrows)
    /// pass straight through to WebView2, while routing all Jolta shortcuts and `g` chords.
    /// </summary>
    public bool TryHandleWebViewKey(
        VirtualKey key,
        bool ctrl,
        bool shift,
        bool alt,
        bool allowTabSection,
        out MailCommand? command)
    {
        command = null;

        if (ctrl && !alt)
        {
            if (TryTranslateCtrlShortcut(key, shift) is { } ctrlCmd)
            {
                _prefix = null;
                command = ctrlCmd;
                return true;
            }
            // Leave Ctrl+C, Ctrl+A, etc. for WebView2 selection & clipboard copy.
            return false;
        }

        if (!ctrl && !alt && key == VirtualKey.Escape)
        {
            _prefix = null;
            command = MailCommand.Escape;
            return true;
        }

        char? typedChar = TryResolveTypedChar((uint)key, ctrl, shift, alt);
        return TryTranslateUnmodifiedOrChord(
            key,
            ctrl,
            shift,
            alt,
            typedChar,
            allowArrowNav: false,
            allowTabSection: allowTabSection,
            out command);
    }

    private static MailCommand? TryTranslateCtrlShortcut(VirtualKey key, bool shift) => key switch
    {
        VirtualKey.K => MailCommand.CommandPalette,
        VirtualKey.N when !shift => MailCommand.NewMessage,
        VirtualKey.F => MailCommand.Find,
        VirtualKey.U => MailCommand.Unsubscribe,
        VirtualKey.J => MailCommand.Summarize,
        VirtualKey.S when shift => MailCommand.ToggleSidebar,
        VirtualKey.T when shift => MailCommand.ToggleTheme,
        VirtualKey.Number1 => MailCommand.ModeMail,
        VirtualKey.Number2 => MailCommand.ModeCalendar,
        (VirtualKey)188 => MailCommand.OpenSettings, // OEM_COMMA (Ctrl+,)
        VirtualKey.Add or (VirtualKey)187 => MailCommand.ZoomIn, // OEM_PLUS
        VirtualKey.Subtract or (VirtualKey)189 => MailCommand.ZoomOut, // OEM_MINUS
        VirtualKey.Number0 or VirtualKey.NumberPad0 => MailCommand.ZoomReset,
        _ => null,
    };

    private bool TryTranslateUnmodifiedOrChord(
        VirtualKey key,
        bool ctrl,
        bool shift,
        bool alt,
        char? typedChar,
        bool allowArrowNav,
        bool allowTabSection,
        out MailCommand? command)
    {
        command = null;

        // AltGr (Ctrl+Alt) can type `#` or `?` on international layouts (e.g. Belgian AZERTY);
        // plain Alt shortcuts belong to Windows.
        if (alt && !ctrl) return false;

        if (typedChar is '#' or '!' or '?' or '/')
        {
            _prefix = null;
            command = typedChar switch
            {
                '#' => MailCommand.Trash,
                '!' => MailCommand.ToggleVip,
                '?' => MailCommand.Help,
                '/' => MailCommand.Search,
                _ => null,
            };
            return command is not null;
        }

        if (ctrl || alt) return false;

        // Expire pending `g` chord after 1.5s.
        if (_prefix is not null && (DateTimeOffset.UtcNow - _prefixStarted).TotalSeconds > 1.5)
        {
            _prefix = null;
        }

        // Complete a `g <key>` chord.
        if (_prefix == "g")
        {
            _prefix = null;
            command = key switch
            {
                VirtualKey.I => MailCommand.GoInbox,
                VirtualKey.S => MailCommand.GoStarred,
                VirtualKey.H => MailCommand.GoSnoozed,
                VirtualKey.T => MailCommand.GoSent,
                VirtualKey.D => MailCommand.GoDrafts,
                VirtualKey.E => MailCommand.GoArchive,
                _ => null,
            };
            return true;
        }

        // Start a `g` chord.
        if (key == VirtualKey.G && !shift)
        {
            _prefix = "g";
            _prefixStarted = DateTimeOffset.UtcNow;
            return true;
        }

        // Single-key commands (matching apple/Jolta/Keymap.swift).
        command = key switch
        {
            VirtualKey.J when shift => MailCommand.ExtendNext,
            VirtualKey.K when shift => MailCommand.ExtendPrevious,
            VirtualKey.J => MailCommand.Next,
            VirtualKey.K => MailCommand.Previous,
            VirtualKey.Down when allowArrowNav && !shift => MailCommand.Next,
            VirtualKey.Up when allowArrowNav && !shift => MailCommand.Previous,
            VirtualKey.Enter when allowArrowNav => MailCommand.Open,
            VirtualKey.Space when shift => MailCommand.ScrollUp,
            VirtualKey.Space => MailCommand.ScrollDown,
            VirtualKey.Tab when allowTabSection && shift => MailCommand.PrevSection,
            VirtualKey.Tab when allowTabSection => MailCommand.NextSection,
            (VirtualKey)191 when shift => MailCommand.Help, // '?'
            (VirtualKey)191 => MailCommand.Search,          // '/'
            VirtualKey.Number3 when shift => MailCommand.Trash, // '#'
            VirtualKey.Delete => MailCommand.Trash,
            VirtualKey.Number1 when shift => MailCommand.ToggleVip, // '!'
            VirtualKey.X when !shift => MailCommand.Select,
            VirtualKey.E when !shift => MailCommand.Archive,
            VirtualKey.U when !shift => MailCommand.ToggleRead,
            VirtualKey.S when !shift => MailCommand.Star,
            VirtualKey.H when !shift => MailCommand.Snooze,
            VirtualKey.V when !shift => MailCommand.Move,
            VirtualKey.L when !shift => MailCommand.Label,
            VirtualKey.Z when !shift => MailCommand.Undo,
            VirtualKey.C when shift => MailCommand.ToggleDayPanel,
            VirtualKey.C when !shift => MailCommand.Compose,
            VirtualKey.R when shift => MailCommand.AlternateReply,
            VirtualKey.R when !shift => MailCommand.Reply,
            VirtualKey.A when !shift => MailCommand.ReplyAll,
            VirtualKey.F when !shift => MailCommand.Forward,
            VirtualKey.D when !shift => MailCommand.SaveAttachments,
            VirtualKey.B when !shift => MailCommand.BookHold,
            _ => null,
        };

        return command is not null;
    }

    private bool Dispatch(KeyRoutedEventArgs e, MailCommand command)
    {
        e.Handled = true;
        CommandInvoked?.Invoke(command);
        return true;
    }

    public static bool IsKeyDown(VirtualKey key) =>
        InputKeyboardSource.GetKeyStateForCurrentThread(key).HasFlag(CoreVirtualKeyStates.Down);

    public static bool IsElementTextInput(object? focused) =>
        focused is TextBox or PasswordBox or RichEditBox or AutoSuggestBox;

    /// <summary>
    /// Non-destructively translates a virtual key + modifiers under the active keyboard layout
    /// (flag 0x4 prevents mutating dead-key state on Windows 10 1607+).
    /// </summary>
    private static char? TryResolveTypedChar(uint vkCode, bool ctrl, bool shift, bool alt)
    {
        try
        {
            byte[] keyState = new byte[256];
            if (shift) keyState[0x10] = 0x80; // VK_SHIFT
            if (ctrl) keyState[0x11] = 0x80;  // VK_CONTROL
            if (alt) keyState[0x12] = 0x80;   // VK_MENU

            IntPtr layout = GetKeyboardLayout(0);
            uint scanCode = MapVirtualKeyEx(vkCode, 0, layout);
            var sb = new StringBuilder(4);
            int written = ToUnicodeEx(vkCode, scanCode, keyState, sb, sb.Capacity, 0x0004, layout);
            if (written == 1)
            {
                return sb[0];
            }
        }
        catch { }
        return null;
    }

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetKeyboardLayout(uint idThread);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern uint MapVirtualKeyEx(uint uCode, uint uMapType, IntPtr dwhkl);

    [DllImport("user32.dll", ExactSpelling = true, CharSet = CharSet.Unicode)]
    private static extern int ToUnicodeEx(
        uint wVirtKey,
        uint wScanCode,
        byte[] lpKeyState,
        [Out] StringBuilder pwszBuff,
        int cchBuff,
        uint wFlags,
        IntPtr dwhkl);
}
