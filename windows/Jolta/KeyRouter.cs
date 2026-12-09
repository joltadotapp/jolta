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
            switch (e.Key)
            {
                case VirtualKey.K:
                    return Dispatch(e, MailCommand.CommandPalette);
                case VirtualKey.N when !shift:
                    return Dispatch(e, MailCommand.NewMessage);
                case VirtualKey.F:
                    return Dispatch(e, MailCommand.Find);
                case VirtualKey.U:
                    return Dispatch(e, MailCommand.Unsubscribe);
                case VirtualKey.J:
                    return Dispatch(e, MailCommand.Summarize);
                case VirtualKey.S when shift:
                    return Dispatch(e, MailCommand.ToggleSidebar);
                case VirtualKey.T when shift:
                    return Dispatch(e, MailCommand.ToggleTheme);
                case VirtualKey.Number1:
                    return Dispatch(e, MailCommand.ModeMail);
                case VirtualKey.Number2:
                    return Dispatch(e, MailCommand.ModeCalendar);
                case (VirtualKey)188: // OEM_COMMA (Ctrl+,)
                    return Dispatch(e, MailCommand.OpenSettings);
                case VirtualKey.Add:
                case (VirtualKey)187: // OEM_PLUS ('=' / '+')
                    return Dispatch(e, MailCommand.ZoomIn);
                case VirtualKey.Subtract:
                case (VirtualKey)189: // OEM_MINUS ('-')
                    return Dispatch(e, MailCommand.ZoomOut);
                case VirtualKey.Number0:
                case VirtualKey.NumberPad0:
                    return Dispatch(e, MailCommand.ZoomReset);
            }
            return false;
        }

        if (alt) return false;

        // Escape always leaves text inputs / clears selection.
        if (e.Key == VirtualKey.Escape)
        {
            _prefix = null;
            return Dispatch(e, MailCommand.Escape);
        }

        // Never steal single-key commands while a TextBox / PasswordBox / RichEditBox has focus.
        if (IsTextInputFocused?.Invoke() == true)
        {
            return false;
        }

        // Expire pending `g` chord after 1.5s.
        if (_prefix is not null && (DateTimeOffset.UtcNow - _prefixStarted).TotalSeconds > 1.5)
        {
            _prefix = null;
        }

        // Complete a `g <key>` chord.
        if (_prefix == "g")
        {
            _prefix = null;
            MailCommand? chord = e.Key switch
            {
                VirtualKey.I => MailCommand.GoInbox,
                VirtualKey.S => MailCommand.GoStarred,
                VirtualKey.H => MailCommand.GoSnoozed,
                VirtualKey.T => MailCommand.GoSent,
                VirtualKey.D => MailCommand.GoDrafts,
                VirtualKey.E => MailCommand.GoArchive,
                _ => null,
            };
            if (chord is { } cmd) return Dispatch(e, cmd);
            e.Handled = true;
            return true;
        }

        // Start a `g` chord.
        if (e.Key == VirtualKey.G && !shift)
        {
            _prefix = "g";
            _prefixStarted = DateTimeOffset.UtcNow;
            e.Handled = true;
            return true;
        }

        // Single-key commands (matching apple/Jolta/Keymap.swift).
        MailCommand? single = e.Key switch
        {
            VirtualKey.J when shift => MailCommand.ExtendNext,
            VirtualKey.K when shift => MailCommand.ExtendPrevious,
            VirtualKey.J or VirtualKey.Down => MailCommand.Next,
            VirtualKey.K or VirtualKey.Up => MailCommand.Previous,
            VirtualKey.Enter => MailCommand.Open,
            VirtualKey.Space when shift => MailCommand.ScrollUp,
            VirtualKey.Space => MailCommand.ScrollDown,
            VirtualKey.Tab when shift => MailCommand.PrevSection,
            VirtualKey.Tab => MailCommand.NextSection,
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

        if (single is { } matched)
        {
            return Dispatch(e, matched);
        }

        return false;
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
}
