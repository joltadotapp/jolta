using System.Globalization;
using System.Security.Cryptography;
using JoltaFFI;
using Microsoft.UI.Text;
using Microsoft.UI.Xaml.Controls;
using Windows.Graphics.Imaging;
using Windows.Storage;
using Windows.Storage.Streams;
using Windows.System;
using Windows.UI;

namespace Jolta.Compose;

/// <summary>
/// Snapshot of the formatting active at the current RichEditBox selection/caret,
/// used to highlight toolbar buttons cleanly.
/// </summary>
internal readonly record struct RichFormatSnapshot(
    bool Bold,
    bool Italic,
    bool Underline,
    bool Strike,
    bool Heading,
    bool HasLink,
    string? LinkUrl,
    LineKind LineKind,
    TextAlign Align,
    TextFont? Font,
    TextSize? Size,
    TextColor? Color,
    TextHighlight? Highlight);

/// <summary>
/// Bidirectional WYSIWYG bridge between Rust's structured body format
/// (<see cref="Core.BodyLines"/> / <see cref="Core.BodyFromLines"/> / <see cref="Core.ClearFormatting"/> /
/// <see cref="Core.BodyLineMarker"/> / <see cref="Core.FormatChoices"/>)
/// and WinUI 3's <see cref="RichEditBox"/> (<see cref="RichEditTextDocument"/>).
/// Also manages inline image caching in <c>%TEMP%\jolta-compose-images</c> so pasted/dropped
/// images render inline and serialize via Rust's <see cref="TextSpan.Image"/> representation.
/// </summary>
internal sealed class RichBodyBridge
{
    private const float BaseFontSizePx = 14f;
    private const float PxToPoints = 0.75f;
    private const float IndentStepPoints = 18f; // 24 DIPs per indent level, matching RichText.swift
    private const int MaxInlineImageDisplayWidth = 480;
    private const int MaxInlineImageDisplayHeight = 360;
    private const string ImageTagPrefix = "\u200B[jimg:";
    private const string ImageTagSuffix = "]";

    private readonly Dictionary<string, InlineImageEntry> _imagesByKey = new(StringComparer.Ordinal);
    private readonly List<InlineImageEntry> _imageOrder = [];
    private int _nextImageId;
    private FormatChoices? _choices;

    private readonly record struct InlineImageEntry(string Key, string Path, string Name);

    public bool HasInlineImages => _imageOrder.Count > 0;

    public FormatChoices GetChoices(Core core)
    {
        if (_choices is not null) return _choices;
        try
        {
            _choices = core.FormatChoices();
        }
        catch
        {
            _choices = new FormatChoices([], [], [], [], "#1f1f1f", 14, 4);
        }
        return _choices;
    }

    public static string ComposeImagesDirectory
    {
        get
        {
            string dir = Path.Combine(Path.GetTempPath(), "jolta-compose-images");
            Directory.CreateDirectory(dir);
            return dir;
        }
    }

    /// <summary>
    /// Loads a Rust body string into the <see cref="RichEditBox"/> as formatted WYSIWYG paragraphs.
    /// </summary>
    public void LoadBody(RichEditBox editor, Core core, string body, GraphiteTheme theme)
    {
        var choices = GetChoices(core);
        TextLine[] lines;
        try
        {
            lines = core.BodyLines(ComposeHelpers.NormalizeLineEndings(body));
        }
        catch
        {
            lines =
            [
                new TextLine(0, TextAlign.Left, [PlainSpan(ComposeHelpers.NormalizeLineEndings(body))])
            ];
        }

        LoadLines(editor, lines, theme, choices);
    }

    /// <summary>
    /// Loads parsed <see cref="TextLine"/> records into the <see cref="RichEditBox"/>.
    /// </summary>
    public void LoadLines(RichEditBox editor, TextLine[] lines, GraphiteTheme theme, FormatChoices choices)
    {
        var doc = editor.Document;
        _imagesByKey.Clear();
        _imageOrder.Clear();

        uint savedUndoLimit = doc.UndoLimit;
        doc.BatchDisplayUpdates();
        try
        {
            doc.UndoLimit = 0;
            doc.SetText(TextSetOptions.None, "");
            ApplyDefaultFormat(doc, theme);

            for (int lineIdx = 0; lineIdx < lines.Length; lineIdx++)
            {
                var line = lines[lineIdx];
                int paraStart = GetContentEnd(doc);

                foreach (var span in line.Spans)
                {
                    if (!string.IsNullOrWhiteSpace(span.Image))
                    {
                        InsertImageSpanAtEnd(doc, span.Image!, string.IsNullOrWhiteSpace(span.Text) ? Path.GetFileName(span.Image!) : span.Text);
                        continue;
                    }

                    if (string.IsNullOrEmpty(span.Text)) continue;

                    int spanStart = GetContentEnd(doc);
                    var r = doc.GetRange(spanStart, spanStart);
                    r.SetText(TextSetOptions.None, span.Text);
                    ApplySpanFormat(r, span, theme, choices);
                    if (!string.IsNullOrWhiteSpace(span.Link))
                    {
                        ApplyLinkToRange(r, span.Link!);
                    }
                }

                int paraEnd = GetContentEnd(doc);
                var paraRange = doc.GetRange(paraStart, Math.Max(paraStart, paraEnd));
                ApplyParagraphFormat(paraRange, line.Indent, line.Align);

                if (lineIdx < lines.Length - 1)
                {
                    int brPos = GetContentEnd(doc);
                    var brRange = doc.GetRange(brPos, brPos);
                    brRange.SetText(TextSetOptions.None, "\r");
                    ResetCharacterFormat(brRange.CharacterFormat, theme);
                }
            }

            // Ensure typing at the end starts with clean base attributes.
            int end = GetContentEnd(doc);
            var endRange = doc.GetRange(end, end);
            ResetCharacterFormat(endRange.CharacterFormat, theme);
        }
        finally
        {
            doc.UndoLimit = savedUndoLimit == 0 ? 100u : savedUndoLimit;
            doc.ApplyDisplayUpdates();
        }
    }

    /// <summary>
    /// Serializes the <see cref="RichEditBox"/> document back to Rust's canonical body string
    /// via <see cref="Core.BodyFromLines"/>.
    /// </summary>
    public string SerializeBody(RichEditBox editor, Core core, GraphiteTheme theme)
    {
        var choices = GetChoices(core);
        var lines = ReadLines(editor, theme, choices);
        try
        {
            return ComposeHelpers.NormalizeLineEndings(core.BodyFromLines(lines));
        }
        catch
        {
            editor.Document.GetText(TextGetOptions.NoHidden, out string fallback);
            return TrimTrailingEop(ComposeHelpers.NormalizeLineEndings(fallback));
        }
    }

    /// <summary>
    /// Reads all paragraphs and styled runs from <see cref="RichEditBox"/> as <see cref="TextLine"/>[].
    /// </summary>
    public TextLine[] ReadLines(RichEditBox editor, GraphiteTheme theme, FormatChoices choices)
    {
        var doc = editor.Document;
        int docEnd = GetDocumentEnd(doc);
        if (docEnd <= 0)
        {
            return [new TextLine(0, TextAlign.Left, [])];
        }

        var lines = new List<TextLine>();
        int pos = 0;
        int fallbackImageCursor = 0;

        while (pos < docEnd)
        {
            var para = doc.GetRange(pos, pos);
            para.Expand(TextRangeUnit.Paragraph);

            int paraStart = para.StartPosition;
            int paraEnd = Math.Min(para.EndPosition, docEnd);
            if (paraEnd <= pos)
            {
                paraEnd = Math.Min(pos + 1, docEnd);
            }

            // Exclude trailing paragraph break ('\r' / '\n').
            int contentEnd = paraEnd;
            while (contentEnd > paraStart)
            {
                var tail = doc.GetRange(contentEnd - 1, contentEnd);
                tail.GetText(TextGetOptions.None, out string ch);
                if (ch is "\r" or "\n")
                {
                    contentEnd--;
                }
                else
                {
                    break;
                }
            }

            var pf = para.ParagraphFormat;
            byte indent = ReadIndent(pf, choices.MaxIndent);
            TextAlign align = ReadAlign(pf);

            var spans = ReadSpansInRange(doc, paraStart, contentEnd, theme, choices, ref fallbackImageCursor);
            lines.Add(new TextLine(indent, align, spans.ToArray()));

            pos = paraEnd;
        }

        // If the document ended with an explicit blank line before the implicit RichEdit EOP,
        // Expand(Paragraph) already visited that final empty paragraph.
        if (lines.Count == 0)
        {
            lines.Add(new TextLine(0, TextAlign.Left, []));
        }

        return lines.ToArray();
    }

    /// <summary>
    /// Inserts a Rust-formatted body (e.g. an expanded snippet) at the current selection.
    /// </summary>
    public void InsertBodyAtSelection(RichEditBox editor, Core core, string snippetBody, GraphiteTheme theme)
    {
        var choices = GetChoices(core);
        var doc = editor.Document;
        TextLine[] lines;
        try
        {
            lines = core.BodyLines(ComposeHelpers.NormalizeLineEndings(snippetBody));
        }
        catch
        {
            lines = [new TextLine(0, TextAlign.Left, [PlainSpan(ComposeHelpers.NormalizeLineEndings(snippetBody))])];
        }

        doc.BatchDisplayUpdates();
        doc.BeginUndoGroup();
        try
        {
            var sel = doc.Selection;
            if (sel.Length != 0)
            {
                sel.SetText(TextSetOptions.None, "");
            }

            int cursor = sel.StartPosition;
            for (int i = 0; i < lines.Length; i++)
            {
                if (i > 0)
                {
                    var br = doc.GetRange(cursor, cursor);
                    br.SetText(TextSetOptions.None, "\r");
                    cursor = br.EndPosition;
                }

                int paraStart = cursor;
                var line = lines[i];
                foreach (var span in line.Spans)
                {
                    if (!string.IsNullOrWhiteSpace(span.Image))
                    {
                        cursor = InsertImageSpanAt(doc, cursor, span.Image!, string.IsNullOrWhiteSpace(span.Text) ? Path.GetFileName(span.Image!) : span.Text);
                        continue;
                    }
                    if (string.IsNullOrEmpty(span.Text)) continue;

                    var r = doc.GetRange(cursor, cursor);
                    r.SetText(TextSetOptions.None, span.Text);
                    ApplySpanFormat(r, span, theme, choices);
                    if (!string.IsNullOrWhiteSpace(span.Link))
                    {
                        ApplyLinkToRange(r, span.Link!);
                        cursor = r.EndPosition;
                    }
                    else
                    {
                        cursor = r.EndPosition;
                    }
                }

                if (line.Indent > 0 || line.Align != TextAlign.Left)
                {
                    var paraRange = doc.GetRange(paraStart, Math.Max(paraStart, cursor));
                    ApplyParagraphFormat(paraRange, line.Indent, line.Align);
                }
            }

            sel.SetRange(cursor, cursor);
            ResetCharacterFormat(sel.CharacterFormat, theme);
        }
        finally
        {
            doc.EndUndoGroup();
            doc.ApplyDisplayUpdates();
        }
    }

    /// <summary>
    /// Places the caret right after the user-written portion of the body (above signature / quote).
    /// </summary>
    public void FocusAfterWritten(RichEditBox editor, Core core, string body, long? accountId)
    {
        try
        {
            string written = ComposeHelpers.NormalizeLineEndings(core.Written(body, accountId));
            if (string.IsNullOrEmpty(written))
            {
                editor.Document.Selection.SetRange(0, 0);
                return;
            }

            var writtenLines = core.BodyLines(written);
            string plainWritten = string.Join("\r", writtenLines.Select(l =>
                string.Concat(l.Spans.Select(s => s.Image is not null ? "\uFFFC" : s.Text))));

            if (string.IsNullOrEmpty(plainWritten))
            {
                editor.Document.Selection.SetRange(0, 0);
                return;
            }

            editor.Document.GetText(TextGetOptions.None, out string raw);
            int idx = raw.IndexOf(plainWritten, StringComparison.Ordinal);
            int target = idx >= 0 ? idx + plainWritten.Length : 0;
            int maxPos = GetContentEnd(editor.Document);
            target = Math.Clamp(target, 0, maxPos);
            editor.Document.Selection.SetRange(target, target);
            editor.Document.Selection.ScrollIntoView(PointOptions.None);
        }
        catch
        {
            editor.Document.Selection.SetRange(0, 0);
        }
    }

    // MARK: - Formatting Commands

    public void ToggleBold(RichEditBox editor, Core core) => ToggleInlineEffect(editor, core, InlineToggle.Bold);
    public void ToggleItalic(RichEditBox editor, Core core) => ToggleInlineEffect(editor, core, InlineToggle.Italic);
    public void ToggleUnderline(RichEditBox editor, Core core) => ToggleInlineEffect(editor, core, InlineToggle.Underline);
    public void ToggleStrike(RichEditBox editor, Core core) => ToggleInlineEffect(editor, core, InlineToggle.Strike);

    private enum InlineToggle { Bold, Italic, Underline, Strike }

    private void ToggleInlineEffect(RichEditBox editor, Core core, InlineToggle toggle)
    {
        var doc = editor.Document;
        var sel = doc.Selection;

        if (sel.Length == 0)
        {
            var cf = sel.CharacterFormat;
            switch (toggle)
            {
                case InlineToggle.Bold:
                    cf.Bold = cf.Bold == FormatEffect.On ? FormatEffect.Off : FormatEffect.On;
                    break;
                case InlineToggle.Italic:
                    cf.Italic = cf.Italic == FormatEffect.On ? FormatEffect.Off : FormatEffect.On;
                    break;
                case InlineToggle.Underline:
                    cf.Underline = cf.Underline == UnderlineType.Single ? UnderlineType.None : UnderlineType.Single;
                    break;
                case InlineToggle.Strike:
                    cf.Strikethrough = cf.Strikethrough == FormatEffect.On ? FormatEffect.Off : FormatEffect.On;
                    break;
            }
            return;
        }

        var pieces = GetStyleableSelectionPieces(doc, core);
        if (pieces.Count == 0) return;

        bool allOn = pieces.All(p => toggle switch
        {
            InlineToggle.Bold => p.CharacterFormat.Bold == FormatEffect.On,
            InlineToggle.Italic => p.CharacterFormat.Italic == FormatEffect.On,
            InlineToggle.Underline => p.CharacterFormat.Underline == UnderlineType.Single,
            InlineToggle.Strike => p.CharacterFormat.Strikethrough == FormatEffect.On,
            _ => false,
        });

        doc.BeginUndoGroup();
        try
        {
            foreach (var p in pieces)
            {
                var cf = p.CharacterFormat;
                switch (toggle)
                {
                    case InlineToggle.Bold:
                        cf.Bold = allOn ? FormatEffect.Off : FormatEffect.On;
                        break;
                    case InlineToggle.Italic:
                        cf.Italic = allOn ? FormatEffect.Off : FormatEffect.On;
                        break;
                    case InlineToggle.Underline:
                        cf.Underline = allOn ? UnderlineType.None : UnderlineType.Single;
                        break;
                    case InlineToggle.Strike:
                        cf.Strikethrough = allOn ? FormatEffect.Off : FormatEffect.On;
                        break;
                }
            }
        }
        finally
        {
            doc.EndUndoGroup();
        }
    }

    /// <summary>
    /// Toggles Heading style (<see cref="TextSize.Large"/> + Bold, which round-trips cleanly
    /// through Rust's body format) on the selected text or current paragraph.
    /// </summary>
    public void ToggleHeading(RichEditBox editor, Core core)
    {
        var choices = GetChoices(core);
        float normalPt = BaseFontSizePx * PxToPoints;
        float headingPt = GetSizePx(choices, TextSize.Large) * PxToPoints;

        var doc = editor.Document;
        var sel = doc.Selection;
        var targets = sel.Length > 0
            ? GetStyleableSelectionPieces(doc, core)
            : GetStyleableParagraphPieces(doc, core);

        if (targets.Count == 0)
        {
            var cf = sel.CharacterFormat;
            bool isHeading = cf.Size >= headingPt - 1f && cf.Bold == FormatEffect.On;
            cf.Size = isHeading ? normalPt : headingPt;
            cf.Bold = isHeading ? FormatEffect.Off : FormatEffect.On;
            return;
        }

        bool alreadyHeading = targets.All(r => r.CharacterFormat.Size >= headingPt - 1f && r.CharacterFormat.Bold == FormatEffect.On);

        doc.BeginUndoGroup();
        try
        {
            foreach (var r in targets)
            {
                var cf = r.CharacterFormat;
                cf.Size = alreadyHeading ? normalPt : headingPt;
                cf.Bold = alreadyHeading ? FormatEffect.Off : FormatEffect.On;
            }
        }
        finally
        {
            doc.EndUndoGroup();
        }
    }

    public void SetFont(RichEditBox editor, Core core, TextFont? font)
    {
        var choices = GetChoices(core);
        string family = font is { } f ? GetFontFamily(choices, f) : "Segoe UI";
        var doc = editor.Document;
        var sel = doc.Selection;

        if (sel.Length == 0)
        {
            sel.CharacterFormat.Name = family;
            return;
        }

        doc.BeginUndoGroup();
        try
        {
            foreach (var piece in GetStyleableSelectionPieces(doc, core))
            {
                piece.CharacterFormat.Name = family;
            }
        }
        finally
        {
            doc.EndUndoGroup();
        }
    }

    public void SetSize(RichEditBox editor, Core core, TextSize? size)
    {
        var choices = GetChoices(core);
        float normalPx = choices.NormalPx > 0 ? choices.NormalPx : BaseFontSizePx;
        float px = size is { } s ? GetSizePx(choices, s) : normalPx;
        float pt = px * PxToPoints;
        var doc = editor.Document;
        var sel = doc.Selection;

        if (sel.Length == 0)
        {
            sel.CharacterFormat.Size = pt;
            return;
        }

        doc.BeginUndoGroup();
        try
        {
            foreach (var piece in GetStyleableSelectionPieces(doc, core))
            {
                piece.CharacterFormat.Size = pt;
            }
        }
        finally
        {
            doc.EndUndoGroup();
        }
    }

    public void StepSize(RichEditBox editor, Core core, int delta)
    {
        TextSize?[] ordered = [TextSize.Small, null, TextSize.Large, TextSize.Huge];
        var choices = GetChoices(core);
        var current = ReadSize(editor.Document.Selection.CharacterFormat.Size, choices);
        int idx = Array.IndexOf(ordered, current);
        if (idx < 0) idx = 1;
        int next = Math.Clamp(idx + delta, 0, ordered.Length - 1);
        SetSize(editor, core, ordered[next]);
    }

    public void SetAlign(RichEditBox editor, Core core, TextAlign align)
    {
        var choices = GetChoices(core);
        var doc = editor.Document;
        var paras = GetSelectedParagraphBounds(doc);
        if (paras.Count == 0) return;

        doc.BeginUndoGroup();
        try
        {
            foreach (var (start, contentEnd) in paras)
            {
                var r = doc.GetRange(start, Math.Max(start, contentEnd));
                byte indent = ReadIndent(r.ParagraphFormat, choices.MaxIndent);
                ApplyParagraphFormat(r, indent, align);
            }
        }
        finally
        {
            doc.EndUndoGroup();
        }
    }

    /// <summary>
    /// Walks all existing runs in <see cref="RichEditBox"/> when switching themes or palettes,
    /// updating plain runs to <see cref="GraphiteTheme.Text"/> on <see cref="GraphiteTheme.Reader"/>
    /// while preserving explicit <see cref="TextColor"/> and <see cref="TextHighlight"/> runs.
    /// Never assigns transparent (<c>A = 0</c>) to <c>BackgroundColor</c> because WinUI RichEdit
    /// ignores alpha and paints opaque black (<c>COLORREF 0x000000</c>).
    /// </summary>
    public void ApplyTheme(RichEditBox editor, Core core, GraphiteTheme newTheme, GraphiteTheme? previousTheme = null)
    {
        var choices = GetChoices(core);
        var doc = editor.Document;
        var prev = previousTheme ?? newTheme;
        Color ink = ParseHexColor(choices.Ink, Color.FromArgb(0xFF, 0x1F, 0x1F, 0x1F));

        int selStart = doc.Selection.StartPosition;
        int selEnd = doc.Selection.EndPosition;
        uint savedUndoLimit = doc.UndoLimit;

        doc.BatchDisplayUpdates();
        try
        {
            doc.UndoLimit = 0;
            ApplyDefaultFormat(doc, newTheme);

            int docEnd = GetContentEnd(doc);
            int pos = 0;
            while (pos < docEnd)
            {
                var run = doc.GetRange(pos, pos);
                run.MoveEnd(TextRangeUnit.CharacterFormat, 1);
                int runEnd = Math.Min(run.EndPosition, docEnd);
                if (runEnd <= pos) runEnd = Math.Min(pos + 1, docEnd);
                run.EndPosition = runEnd;

                var cf = run.CharacterFormat;
                if (cf.Hidden != FormatEffect.On)
                {
                    var hl = ReadHighlight(cf.BackgroundColor, choices, prev)
                             ?? ReadHighlight(cf.BackgroundColor, choices, newTheme);
                    if (hl is null)
                    {
                        cf.BackgroundColor = newTheme.Reader;
                    }

                    bool isLink = !string.IsNullOrEmpty(UnquoteLink(run.Link));
                    var explicitColor = ReadTextColor(cf.ForegroundColor, choices, prev);
                    if (explicitColor is null)
                    {
                        if (hl is not null)
                        {
                            cf.ForegroundColor = ink;
                        }
                        else if (!isLink)
                        {
                            cf.ForegroundColor = newTheme.Text;
                        }
                    }
                }

                pos = runEnd;
            }

            doc.Selection.SetRange(Math.Clamp(selStart, 0, docEnd), Math.Clamp(selEnd, 0, docEnd));
            if (selStart == selEnd)
            {
                var scf = doc.Selection.CharacterFormat;
                var selHl = ReadHighlight(scf.BackgroundColor, choices, prev)
                            ?? ReadHighlight(scf.BackgroundColor, choices, newTheme);
                if (selHl is null)
                {
                    scf.BackgroundColor = newTheme.Reader;
                }
                if (ReadTextColor(scf.ForegroundColor, choices, prev) is null)
                {
                    scf.ForegroundColor = selHl is not null ? ink : newTheme.Text;
                }
            }
        }
        finally
        {
            doc.UndoLimit = savedUndoLimit == 0 ? 100u : savedUndoLimit;
            doc.ApplyDisplayUpdates();
        }
    }

    public void SetTextColor(RichEditBox editor, Core core, TextColor? color, GraphiteTheme theme)
    {
        var choices = GetChoices(core);
        var doc = editor.Document;
        var sel = doc.Selection;
        Color target = color is { } c ? ParseColorChoice(choices, c, theme.Text) : theme.Text;

        if (sel.Length == 0)
        {
            if (color is null && ReadHighlight(sel.CharacterFormat.BackgroundColor, choices, theme) is not null)
                target = ParseHexColor(choices.Ink, theme.Text);
            sel.CharacterFormat.ForegroundColor = target;
            return;
        }

        doc.BeginUndoGroup();
        try
        {
            foreach (var piece in GetStyleableSelectionPieces(doc, core))
            {
                if (color is null && ReadHighlight(piece.CharacterFormat.BackgroundColor, choices, theme) is not null)
                    piece.CharacterFormat.ForegroundColor = ParseHexColor(choices.Ink, theme.Text);
                else
                    piece.CharacterFormat.ForegroundColor = target;
            }
        }
        finally
        {
            doc.EndUndoGroup();
        }
    }

    public void SetHighlight(RichEditBox editor, Core core, TextHighlight? highlight, GraphiteTheme theme)
    {
        var choices = GetChoices(core);
        var doc = editor.Document;
        var sel = doc.Selection;
        // WinUI RichEdit ignores alpha on BackgroundColor (A=0 paints opaque black COLORREF 0x000000);
        // use opaque theme.Reader to clear highlight cleanly.
        Color bg = highlight is { } h ? ParseHighlightChoice(choices, h) : theme.Reader;
        Color ink = ParseHexColor(choices.Ink, Color.FromArgb(0xFF, 0x1F, 0x1F, 0x1F));

        void ApplyTo(ITextCharacterFormat cf)
        {
            cf.BackgroundColor = bg;
            if (highlight is not null)
            {
                // Keep dark ink on light highlights if no explicit text color is set.
                if (ReadTextColor(cf.ForegroundColor, choices, theme) is null)
                {
                    cf.ForegroundColor = ink;
                }
            }
            else if (ColorsClose(cf.ForegroundColor, ink))
            {
                cf.ForegroundColor = theme.Text;
            }
        }

        if (sel.Length == 0)
        {
            ApplyTo(sel.CharacterFormat);
            return;
        }

        doc.BeginUndoGroup();
        try
        {
            foreach (var piece in GetStyleableSelectionPieces(doc, core))
            {
                ApplyTo(piece.CharacterFormat);
            }
        }
        finally
        {
            doc.EndUndoGroup();
        }
    }

    /// <summary>
    /// Clears all inline formatting in the selection using Rust's <see cref="Core.ClearFormatting"/>,
    /// preserving links and inline images.
    /// </summary>
    public void ClearFormatting(RichEditBox editor, Core core, GraphiteTheme theme)
    {
        var choices = GetChoices(core);
        var doc = editor.Document;
        var sel = doc.Selection;

        if (sel.Length == 0)
        {
            ResetCharacterFormat(sel.CharacterFormat, theme);
            return;
        }

        int selStart = Math.Min(sel.StartPosition, sel.EndPosition);
        int selEnd = Math.Max(sel.StartPosition, sel.EndPosition);

        doc.BeginUndoGroup();
        try
        {
            int pos = selStart;
            int dummyImgIdx = 0;
            while (pos < selEnd)
            {
                var run = doc.GetRange(pos, pos);
                run.MoveEnd(TextRangeUnit.CharacterFormat, 1);
                int runEnd = Math.Min(run.EndPosition, selEnd);
                if (runEnd <= pos) runEnd = Math.Min(pos + 1, selEnd);
                run.EndPosition = runEnd;

                if (run.CharacterFormat.Hidden != FormatEffect.On)
                {
                    run.GetText(TextGetOptions.None, out string txt);
                    if (!txt.Contains('\uFFFC'))
                    {
                        var spans = ReadSpansInRange(doc, pos, runEnd, theme, choices, ref dummyImgIdx);
                        if (spans.Count > 0)
                        {
                            TextSpan[] cleared;
                            try
                            {
                                cleared = core.ClearFormatting(spans.ToArray());
                            }
                            catch
                            {
                                cleared = [PlainSpan(txt, spans[0].Link)];
                            }

                            var clearedSpan = cleared.Length > 0 ? cleared[0] : PlainSpan(txt);
                            ApplySpanFormat(run, clearedSpan, theme, choices);
                        }
                    }
                }

                pos = runEnd;
            }
        }
        finally
        {
            doc.EndUndoGroup();
        }
    }

    /// <summary>
    /// Applies or inserts a hyperlink at the current selection.
    /// </summary>
    public void ApplyLink(RichEditBox editor, string url, string? displayText, GraphiteTheme theme)
    {
        var doc = editor.Document;
        var sel = doc.Selection;
        string normalized = NormalizeUrl(url);

        doc.BeginUndoGroup();
        try
        {
            if (sel.Length == 0)
            {
                string label = string.IsNullOrWhiteSpace(displayText) ? url.Trim() : displayText.Trim();
                int start = sel.StartPosition;
                sel.SetText(TextSetOptions.None, label);
                var linkRange = doc.GetRange(start, sel.EndPosition);
                ApplyLinkToRange(linkRange, normalized);
                int after = linkRange.EndPosition;
                sel.SetRange(after, after);
                ResetCharacterFormat(sel.CharacterFormat, theme);
            }
            else
            {
                int start = Math.Min(sel.StartPosition, sel.EndPosition);
                int end = Math.Max(sel.StartPosition, sel.EndPosition);
                var linkRange = doc.GetRange(start, end);
                if (!string.IsNullOrWhiteSpace(displayText))
                {
                    linkRange.GetText(TextGetOptions.NoHidden, out string currentVisible);
                    if (!string.Equals(currentVisible, displayText.Trim(), StringComparison.Ordinal))
                    {
                        linkRange.SetText(TextSetOptions.None, displayText.Trim());
                    }
                }
                ApplyLinkToRange(linkRange, normalized);
                int after = linkRange.EndPosition;
                sel.SetRange(after, after);
                ResetCharacterFormat(sel.CharacterFormat, theme);
            }
        }
        finally
        {
            doc.EndUndoGroup();
        }
    }

    public void RemoveLinkAtSelection(RichEditBox editor, GraphiteTheme theme)
    {
        var doc = editor.Document;
        var sel = doc.Selection;
        var range = doc.GetRange(sel.StartPosition, sel.EndPosition);
        if (range.Length == 0)
        {
            range.Expand(TextRangeUnit.Link);
        }
        if (string.IsNullOrEmpty(UnquoteLink(range.Link))) return;

        doc.BeginUndoGroup();
        try
        {
            range.Link = "";
            range.CharacterFormat.Underline = UnderlineType.None;
            range.CharacterFormat.ForegroundColor = theme.Text;
        }
        finally
        {
            doc.EndUndoGroup();
        }
    }

    // MARK: - Block / List / Quote Commands (matching RichText.swift)

    public void ToggleBlock(RichEditBox editor, Core core, LineKind kind, GraphiteTheme theme)
    {
        var doc = editor.Document;
        var paras = GetSelectedParagraphBounds(doc);
        if (paras.Count == 0) return;

        bool allAlready = paras.All(p => GetLineMarker(doc, core, p.Start, p.ContentEnd).Kind == kind);

        doc.BeginUndoGroup();
        try
        {
            // Rewrite from bottom to top so earlier paragraph positions remain valid.
            for (int i = paras.Count - 1; i >= 0; i--)
            {
                var (start, contentEnd) = paras[i];
                var old = GetLineMarker(doc, core, start, contentEnd);
                string nextMarker = (allAlready, kind) switch
                {
                    (true, _) or (_, LineKind.Paragraph) => "",
                    (_, LineKind.Bullet) => "• ",
                    (_, LineKind.Number) => "1. ",
                    (_, LineKind.Quote) => "> ",
                    _ => "",
                };

                ReplaceMarker(doc, start, (int)old.Length, nextMarker, theme);
            }
        }
        finally
        {
            doc.EndUndoGroup();
        }

        if (kind == LineKind.Number || !allAlready)
        {
            RenumberAdjacentLists(editor, core, theme);
        }
    }

    public void IndentSelection(RichEditBox editor, Core core, int delta, GraphiteTheme theme)
    {
        var choices = GetChoices(core);
        var doc = editor.Document;
        var paras = GetSelectedParagraphBounds(doc);
        if (paras.Count == 0) return;

        doc.BeginUndoGroup();
        try
        {
            foreach (var (start, contentEnd) in paras)
            {
                var r = doc.GetRange(start, Math.Max(start, contentEnd));
                byte cur = ReadIndent(r.ParagraphFormat, choices.MaxIndent);
                byte next = (byte)Math.Clamp(cur + delta, 0, choices.MaxIndent);
                ApplyParagraphFormat(r, next, ReadAlign(r.ParagraphFormat));
            }
        }
        finally
        {
            doc.EndUndoGroup();
        }

        RenumberAdjacentLists(editor, core, theme);
    }

    /// <summary>
    /// Handles Enter (continue/exit list), Tab / Shift+Tab (nest/outdent list item),
    /// and Backspace right after a marker (remove marker), matching <c>RichTextView.handleListKey</c>.
    /// </summary>
    public bool HandleListKey(RichEditBox editor, Core core, VirtualKey key, bool shift, GraphiteTheme theme)
    {
        var doc = editor.Document;
        var sel = doc.Selection;
        if (sel.Length != 0) return false;

        var paras = GetSelectedParagraphBounds(doc);
        if (paras.Count == 0) return false;

        var (lineStart, contentEnd) = paras[0];
        var marker = GetLineMarker(doc, core, lineStart, contentEnd);
        int markerLen = (int)marker.Length;
        bool isList = marker.Kind is LineKind.Bullet or LineKind.Number;
        bool afterMarker = markerLen > 0 && sel.StartPosition >= lineStart + markerLen;

        if (key == VirtualKey.Enter && !shift && isList && afterMarker)
        {
            int lineLen = contentEnd - lineStart;
            if (lineLen <= markerLen)
            {
                var choices = GetChoices(core);
                var r = doc.GetRange(lineStart, Math.Max(lineStart, contentEnd));
                byte indent = ReadIndent(r.ParagraphFormat, choices.MaxIndent);
                if (indent > 0)
                {
                    IndentSelection(editor, core, -1, theme);
                }
                else
                {
                    doc.BeginUndoGroup();
                    try { ReplaceMarker(doc, lineStart, markerLen, "", theme); }
                    finally { doc.EndUndoGroup(); }
                    RenumberAdjacentLists(editor, core, theme);
                }
                return true;
            }

            var markerRange = doc.GetRange(lineStart, lineStart + markerLen);
            markerRange.GetText(TextGetOptions.None, out string currentMarker);
            string nextMarker = currentMarker;
            if (marker.Kind == LineKind.Number)
            {
                string digits = currentMarker.TrimEnd().TrimEnd('.');
                int num = int.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) ? parsed + 1 : 1;
                nextMarker = $"{num}. ";
            }

            doc.BeginUndoGroup();
            try
            {
                int pos = sel.StartPosition;
                var insert = doc.GetRange(pos, pos);
                insert.SetText(TextSetOptions.None, "\r" + nextMarker);
                var markerSpan = doc.GetRange(pos + 1, pos + 1 + nextMarker.Length);
                ResetCharacterFormat(markerSpan.CharacterFormat, theme);
                int caret = pos + 1 + nextMarker.Length;
                sel.SetRange(caret, caret);
            }
            finally
            {
                doc.EndUndoGroup();
            }

            if (marker.Kind == LineKind.Number)
            {
                RenumberAdjacentLists(editor, core, theme);
            }
            return true;
        }

        if (key == VirtualKey.Tab && isList)
        {
            IndentSelection(editor, core, shift ? -1 : 1, theme);
            return true;
        }

        if (key == VirtualKey.Back && !shift && markerLen > 0 && sel.StartPosition == lineStart + markerLen)
        {
            doc.BeginUndoGroup();
            try { ReplaceMarker(doc, lineStart, markerLen, "", theme); }
            finally { doc.EndUndoGroup(); }
            RenumberAdjacentLists(editor, core, theme);
            return true;
        }

        return false;
    }

    private void RenumberAdjacentLists(RichEditBox editor, Core core, GraphiteTheme theme)
    {
        var choices = GetChoices(core);
        var doc = editor.Document;
        var all = GetAllParagraphBounds(doc);
        var selected = GetSelectedParagraphBounds(doc);
        if (all.Count == 0 || selected.Count == 0) return;

        int firstIdx = all.FindIndex(p => p.Start == selected[0].Start);
        int lastIdx = all.FindIndex(p => p.Start == selected[^1].Start);
        if (firstIdx < 0 || lastIdx < 0) return;

        bool IsListItem((int Start, int ContentEnd) p)
        {
            var k = GetLineMarker(doc, core, p.Start, p.ContentEnd).Kind;
            return k is LineKind.Bullet or LineKind.Number;
        }

        int lo = firstIdx;
        int hi = lastIdx;
        while (lo > 0 && IsListItem(all[lo - 1])) lo--;
        while (hi < all.Count - 1 && IsListItem(all[hi + 1])) hi++;

        var counts = new List<int>();
        var updates = new List<(int Start, int OldLen, string NewMarker)>();

        for (int i = lo; i <= hi; i++)
        {
            var p = all[i];
            var m = GetLineMarker(doc, core, p.Start, p.ContentEnd);
            if (m.Kind is not (LineKind.Bullet or LineKind.Number))
            {
                counts.Clear();
                continue;
            }

            var pr = doc.GetRange(p.Start, Math.Max(p.Start, p.ContentEnd));
            int level = ReadIndent(pr.ParagraphFormat, choices.MaxIndent);
            while (counts.Count <= level) counts.Add(0);
            if (counts.Count > level + 1) counts.RemoveRange(level + 1, counts.Count - (level + 1));

            if (m.Kind == LineKind.Number)
            {
                counts[level]++;
                string desired = $"{counts[level]}. ";
                var existingRange = doc.GetRange(p.Start, p.Start + (int)m.Length);
                existingRange.GetText(TextGetOptions.None, out string existing);
                if (existing != desired)
                {
                    updates.Add((p.Start, (int)m.Length, desired));
                }
            }
            else
            {
                counts[level] = 0;
            }
        }

        if (updates.Count == 0) return;

        doc.BeginUndoGroup();
        try
        {
            for (int i = updates.Count - 1; i >= 0; i--)
            {
                var (start, oldLen, newMarker) = updates[i];
                ReplaceMarker(doc, start, oldLen, newMarker, theme);
            }
        }
        finally
        {
            doc.EndUndoGroup();
        }
    }

    // MARK: - Inline Images (Cache to %TEMP%\jolta-compose-images + Insert into RichEditBox)

    /// <summary>
    /// Encodes a clipboard bitmap stream to PNG, caches it in <c>%TEMP%\jolta-compose-images</c>,
    /// and inserts it inline at the current selection.
    /// </summary>
    public async Task<string?> InsertClipboardBitmapAsync(
        RichEditBox editor,
        IRandomAccessStreamReference bitmapRef,
        string? suggestedName = null)
    {
        using var srcStream = await bitmapRef.OpenReadAsync();
        var decoder = await BitmapDecoder.CreateAsync(srcStream);
        using var softwareBitmap = await decoder.GetSoftwareBitmapAsync();

        using var pngStream = new InMemoryRandomAccessStream();
        var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, pngStream);
        encoder.SetSoftwareBitmap(softwareBitmap);
        await encoder.FlushAsync();

        pngStream.Seek(0);
        byte[] pngBytes = await ReadStreamBytesAsync(pngStream);
        string cachedPath = WriteCachedImageBytes(pngBytes, ".png");
        string name = string.IsNullOrWhiteSpace(suggestedName) ? "Pasted image.png" : suggestedName;

        InsertCachedImageAtSelection(editor, cachedPath, name, pngBytes);
        return cachedPath;
    }

    /// <summary>
    /// Copies or PNG-converts a dropped or picked image file into <c>%TEMP%\jolta-compose-images</c>
    /// and inserts it inline at the current selection.
    /// </summary>
    public async Task<string?> InsertImageFileAsync(RichEditBox editor, StorageFile file)
    {
        string ext = Path.GetExtension(file.Name).ToLowerInvariant();
        byte[] bytes;
        string finalExt;
        string displayName = file.Name;

        if (ComposeHelpers.IsMailNativeImageExtension(file.Name))
        {
            using var stream = await file.OpenReadAsync();
            bytes = await ReadStreamBytesAsync(stream);
            finalExt = ext == ".jpeg" ? ".jpg" : ext;
        }
        else
        {
            // Convert BMP/WebP/TIFF into PNG so Rust's compose MIME builder can send it as inline cid: image.
            using var stream = await file.OpenReadAsync();
            var decoder = await BitmapDecoder.CreateAsync(stream);
            using var softwareBitmap = await decoder.GetSoftwareBitmapAsync();

            using var pngStream = new InMemoryRandomAccessStream();
            var encoder = await BitmapEncoder.CreateAsync(BitmapEncoder.PngEncoderId, pngStream);
            encoder.SetSoftwareBitmap(softwareBitmap);
            await encoder.FlushAsync();

            pngStream.Seek(0);
            bytes = await ReadStreamBytesAsync(pngStream);
            finalExt = ".png";
            displayName = Path.ChangeExtension(file.Name, ".png");
        }

        string cachedPath = WriteCachedImageBytes(bytes, finalExt);
        InsertCachedImageAtSelection(editor, cachedPath, displayName, bytes);
        return cachedPath;
    }

    private static string WriteCachedImageBytes(byte[] bytes, string ext)
    {
        string hash = Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant()[..24];
        string path = Path.Combine(ComposeImagesDirectory, $"img-{hash}{ext}");
        if (!File.Exists(path))
        {
            string tmp = path + ".tmp";
            File.WriteAllBytes(tmp, bytes);
            File.Move(tmp, path, overwrite: true);
        }
        return path;
    }

    private void InsertCachedImageAtSelection(RichEditBox editor, string path, string name, byte[] bytes)
    {
        var doc = editor.Document;
        doc.BeginUndoGroup();
        try
        {
            var sel = doc.Selection;
            if (sel.Length != 0)
            {
                sel.SetText(TextSetOptions.None, "");
            }

            int pos = sel.StartPosition;
            int after = InsertImageBytesAt(doc, pos, path, name, bytes);
            sel.SetRange(after, after);
        }
        finally
        {
            doc.EndUndoGroup();
        }
    }

    private void InsertImageSpanAtEnd(RichEditTextDocument doc, string path, string name)
    {
        int pos = GetContentEnd(doc);
        InsertImageSpanAt(doc, pos, path, name);
    }

    private int InsertImageSpanAt(RichEditTextDocument doc, int pos, string path, string name)
    {
        try
        {
            if (File.Exists(path))
            {
                byte[] bytes = File.ReadAllBytes(path);
                return InsertImageBytesAt(doc, pos, path, name, bytes);
            }
        }
        catch { }

        // Fallback if cached file is missing on disk: keep visible placeholder.
        var range = doc.GetRange(pos, pos);
        string fallback = $"[{name}]";
        range.SetText(TextSetOptions.None, fallback);
        return range.EndPosition;
    }

    private int InsertImageBytesAt(RichEditTextDocument doc, int pos, string path, string name, byte[] bytes)
    {
        string key = (++_nextImageId).ToString(CultureInfo.InvariantCulture);
        var entry = new InlineImageEntry(key, path, name);
        _imagesByKey[key] = entry;
        _imageOrder.Add(entry);

        var (pixelW, pixelH) = ComposeHelpers.ReadImageDimensions(bytes);
        var (displayW, displayH) = FitDisplaySize(pixelW, pixelH);

        // Use an in-memory stream so the file on disk is never locked when Rust reads it to send.
        using var ms = new MemoryStream(bytes, writable: false);
        using var ras = ms.AsRandomAccessStream();

        string altText = $"{name}{ImageTagPrefix}{key}{ImageTagSuffix}";
        var range = doc.GetRange(pos, pos);
        range.InsertImage(displayW, displayH, 0, VerticalCharacterAlignment.Baseline, altText, ras);
        return pos + 1;
    }

    private static (int Width, int Height) FitDisplaySize(int w, int h)
    {
        if (w <= 0 || h <= 0) return (240, 160);
        double scaleW = w > MaxInlineImageDisplayWidth ? (double)MaxInlineImageDisplayWidth / w : 1.0;
        double scaleH = h > MaxInlineImageDisplayHeight ? (double)MaxInlineImageDisplayHeight / h : 1.0;
        double scale = Math.Min(scaleW, scaleH);
        return (Math.Max(24, (int)Math.Round(w * scale)), Math.Max(24, (int)Math.Round(h * scale)));
    }

    private InlineImageEntry? ResolveImageObject(ITextRange objRange, ref int fallbackCursor)
    {
        try
        {
            objRange.GetText(TextGetOptions.UseObjectText, out string alt);
            if (!string.IsNullOrEmpty(alt))
            {
                int tagIdx = alt.LastIndexOf(ImageTagPrefix, StringComparison.Ordinal);
                if (tagIdx >= 0)
                {
                    int start = tagIdx + ImageTagPrefix.Length;
                    int end = alt.IndexOf(ImageTagSuffix, start, StringComparison.Ordinal);
                    if (end > start)
                    {
                        string key = alt[start..end];
                        if (_imagesByKey.TryGetValue(key, out var found))
                        {
                            return found;
                        }
                    }
                }
            }
        }
        catch { }

        if (fallbackCursor >= 0 && fallbackCursor < _imageOrder.Count)
        {
            return _imageOrder[fallbackCursor++];
        }
        return null;
    }

    // MARK: - Current Formatting State Snapshot

    public RichFormatSnapshot ReadFormatSnapshot(RichEditBox editor, Core core, GraphiteTheme theme)
    {
        var choices = GetChoices(core);
        var doc = editor.Document;
        var sel = doc.Selection;
        var cf = sel.CharacterFormat;

        float headingPt = GetSizePx(choices, TextSize.Large) * PxToPoints;
        bool bold = cf.Bold == FormatEffect.On;
        bool italic = cf.Italic == FormatEffect.On;
        bool strike = cf.Strikethrough == FormatEffect.On;
        bool heading = cf.Size >= headingPt - 1f && bold;

        string? linkUrl = UnquoteLink(sel.Link);
        if (linkUrl is null && sel.Length == 0)
        {
            var probe = doc.GetRange(sel.StartPosition, Math.Min(sel.StartPosition + 1, GetContentEnd(doc)));
            linkUrl = UnquoteLink(probe.Link);
        }

        bool underline = string.IsNullOrEmpty(linkUrl) && cf.Underline == UnderlineType.Single;

        LineKind lineKind = LineKind.Paragraph;
        TextAlign align = TextAlign.Left;
        var paras = GetSelectedParagraphBounds(doc);
        if (paras.Count > 0)
        {
            var (start, contentEnd) = paras[0];
            lineKind = GetLineMarker(doc, core, start, contentEnd).Kind;
            var pr = doc.GetRange(start, Math.Max(start, contentEnd));
            align = ReadAlign(pr.ParagraphFormat);
        }

        var font = ReadFont(cf.Name, choices);
        var size = ReadSize(cf.Size, choices);
        var color = ReadTextColor(cf.ForegroundColor, choices, theme);
        var highlight = ReadHighlight(cf.BackgroundColor, choices, theme);

        return new RichFormatSnapshot(
            Bold: bold,
            Italic: italic,
            Underline: underline,
            Strike: strike,
            Heading: heading,
            HasLink: !string.IsNullOrEmpty(linkUrl),
            LinkUrl: linkUrl,
            LineKind: lineKind,
            Align: align,
            Font: font,
            Size: size,
            Color: color,
            Highlight: highlight);
    }

    public string GetSelectedVisibleText(RichEditBox editor)
    {
        editor.Document.Selection.GetText(TextGetOptions.NoHidden, out string text);
        return TrimTrailingEop(ComposeHelpers.NormalizeLineEndings(text));
    }

    // MARK: - Internal Conversion Helpers

    private List<TextSpan> ReadSpansInRange(
        RichEditTextDocument doc,
        int start,
        int end,
        GraphiteTheme theme,
        FormatChoices choices,
        ref int fallbackImageCursor)
    {
        var spans = new List<TextSpan>();
        int pos = start;

        while (pos < end)
        {
            var run = doc.GetRange(pos, pos);
            run.MoveEnd(TextRangeUnit.CharacterFormat, 1);
            int runEnd = Math.Min(run.EndPosition, end);
            if (runEnd <= pos) runEnd = Math.Min(pos + 1, end);
            run.EndPosition = runEnd;

            var cf = run.CharacterFormat;
            if (cf.Hidden == FormatEffect.On)
            {
                pos = runEnd;
                continue;
            }

            run.GetText(TextGetOptions.None, out string text);
            if (string.IsNullOrEmpty(text))
            {
                pos = runEnd;
                continue;
            }

            string? link = UnquoteLink(run.Link);

            // Split around embedded inline images ('\uFFFC').
            int local = 0;
            while (local < text.Length)
            {
                int objIdx = text.IndexOf('\uFFFC', local);
                if (objIdx < 0)
                {
                    AddStyledSpan(spans, text[local..], cf, link, theme, choices);
                    break;
                }

                if (objIdx > local)
                {
                    AddStyledSpan(spans, text[local..objIdx], cf, link, theme, choices);
                }

                var objRange = doc.GetRange(pos + objIdx, pos + objIdx + 1);
                var entry = ResolveImageObject(objRange, ref fallbackImageCursor);
                if (entry is { } img)
                {
                    spans.Add(new TextSpan(
                        Text: img.Name,
                        Bold: false,
                        Italic: false,
                        Strike: false,
                        Underline: false,
                        Font: null,
                        Size: null,
                        Color: null,
                        Highlight: null,
                        Link: null,
                        Image: img.Path));
                }

                local = objIdx + 1;
            }

            pos = runEnd;
        }

        return spans;
    }

    private static void AddStyledSpan(
        List<TextSpan> spans,
        string text,
        ITextCharacterFormat cf,
        string? link,
        GraphiteTheme theme,
        FormatChoices choices)
    {
        if (string.IsNullOrEmpty(text)) return;

        bool bold = cf.Bold == FormatEffect.On;
        bool italic = cf.Italic == FormatEffect.On;
        bool strike = cf.Strikethrough == FormatEffect.On;
        bool underline = string.IsNullOrEmpty(link) &&
                         cf.Underline != UnderlineType.None &&
                         cf.Underline != UnderlineType.Undefined;

        TextFont? font = ReadFont(cf.Name, choices);
        TextSize? size = ReadSize(cf.Size, choices);
        TextHighlight? highlight = ReadHighlight(cf.BackgroundColor, choices, theme);
        TextColor? color = ReadTextColor(cf.ForegroundColor, choices, theme);

        spans.Add(new TextSpan(
            Text: text,
            Bold: bold,
            Italic: italic,
            Strike: strike,
            Underline: underline,
            Font: font,
            Size: size,
            Color: color,
            Highlight: highlight,
            Link: link,
            Image: null));
    }

    private static void ApplyDefaultFormat(RichEditTextDocument doc, GraphiteTheme theme)
    {
        var def = doc.GetDefaultCharacterFormat();
        ResetCharacterFormat(def, theme);
        doc.SetDefaultCharacterFormat(def);
    }

    private static void ResetCharacterFormat(ITextCharacterFormat cf, GraphiteTheme theme)
    {
        cf.Name = "Segoe UI";
        cf.Size = BaseFontSizePx * PxToPoints;
        cf.Bold = FormatEffect.Off;
        cf.Italic = FormatEffect.Off;
        cf.Underline = UnderlineType.None;
        cf.Strikethrough = FormatEffect.Off;
        cf.ForegroundColor = theme.Text;
        // WinUI RichEdit ignores alpha on BackgroundColor (A=0 renders solid black COLORREF 0x000000).
        cf.BackgroundColor = theme.Reader;
    }

    private static void ApplySpanFormat(ITextRange range, TextSpan span, GraphiteTheme theme, FormatChoices choices)
    {
        var cf = range.CharacterFormat;
        cf.Name = span.Font is { } f ? GetFontFamily(choices, f) : "Segoe UI";
        float normalPx = choices.NormalPx > 0 ? choices.NormalPx : BaseFontSizePx;
        float px = span.Size is { } s ? GetSizePx(choices, s) : normalPx;
        cf.Size = px * PxToPoints;
        cf.Bold = span.Bold ? FormatEffect.On : FormatEffect.Off;
        cf.Italic = span.Italic ? FormatEffect.On : FormatEffect.Off;
        cf.Strikethrough = span.Strike ? FormatEffect.On : FormatEffect.Off;
        cf.Underline = span.Underline ? UnderlineType.Single : UnderlineType.None;

        if (span.Highlight is { } h)
        {
            cf.BackgroundColor = ParseHighlightChoice(choices, h);
        }
        else
        {
            cf.BackgroundColor = theme.Reader;
        }

        if (span.Color is { } c)
        {
            cf.ForegroundColor = ParseColorChoice(choices, c, theme.Text);
        }
        else if (span.Highlight is not null)
        {
            cf.ForegroundColor = ParseHexColor(choices.Ink, Color.FromArgb(0xFF, 0x1F, 0x1F, 0x1F));
        }
        else
        {
            cf.ForegroundColor = theme.Text;
        }
    }

    private static void ApplyLinkToRange(ITextRange range, string url)
    {
        try
        {
            string escaped = url.Trim().Replace("\"", "%22");
            range.Link = $"\"{escaped}\"";
        }
        catch { }
    }

    private static void ApplyParagraphFormat(ITextRange range, byte indent, TextAlign align)
    {
        var pf = range.ParagraphFormat;
        pf.Alignment = align switch
        {
            TextAlign.Center => ParagraphAlignment.Center,
            TextAlign.Right => ParagraphAlignment.Right,
            _ => ParagraphAlignment.Left,
        };
        float leftPt = indent * IndentStepPoints;
        pf.SetIndents(0f, leftPt, 0f);
    }

    private static void ReplaceMarker(RichEditTextDocument doc, int lineStart, int oldLength, string newMarker, GraphiteTheme theme)
    {
        var range = doc.GetRange(lineStart, lineStart + oldLength);
        range.SetText(TextSetOptions.None, newMarker);
        if (!string.IsNullOrEmpty(newMarker))
        {
            var markerRange = doc.GetRange(lineStart, lineStart + newMarker.Length);
            ResetCharacterFormat(markerRange.CharacterFormat, theme);
        }
    }

    private List<ITextRange> GetStyleableSelectionPieces(RichEditTextDocument doc, Core core)
    {
        var sel = doc.Selection;
        int selStart = Math.Min(sel.StartPosition, sel.EndPosition);
        int selEnd = Math.Max(sel.StartPosition, sel.EndPosition);
        var result = new List<ITextRange>();

        foreach (var (lineStart, contentEnd) in GetSelectedParagraphBounds(doc))
        {
            int markerLen = (int)GetLineMarker(doc, core, lineStart, contentEnd).Length;
            int pieceStart = Math.Max(selStart, lineStart + markerLen);
            int pieceEnd = Math.Min(selEnd, contentEnd);
            if (pieceEnd > pieceStart)
            {
                result.Add(doc.GetRange(pieceStart, pieceEnd));
            }
        }
        return result;
    }

    private List<ITextRange> GetStyleableParagraphPieces(RichEditTextDocument doc, Core core)
    {
        var result = new List<ITextRange>();
        foreach (var (lineStart, contentEnd) in GetSelectedParagraphBounds(doc))
        {
            int markerLen = (int)GetLineMarker(doc, core, lineStart, contentEnd).Length;
            int pieceStart = lineStart + markerLen;
            if (contentEnd > pieceStart)
            {
                result.Add(doc.GetRange(pieceStart, contentEnd));
            }
        }
        return result;
    }

    private static LineMarker GetLineMarker(RichEditTextDocument doc, Core core, int lineStart, int contentEnd)
    {
        if (contentEnd <= lineStart) return new LineMarker(LineKind.Paragraph, 0);
        var range = doc.GetRange(lineStart, contentEnd);
        range.GetText(TextGetOptions.NoHidden, out string text);
        try
        {
            return core.BodyLineMarker(text);
        }
        catch
        {
            return new LineMarker(LineKind.Paragraph, 0);
        }
    }

    private static List<(int Start, int ContentEnd)> GetAllParagraphBounds(RichEditTextDocument doc)
    {
        int docEnd = GetDocumentEnd(doc);
        var result = new List<(int Start, int ContentEnd)>();
        int pos = 0;

        while (pos < docEnd)
        {
            var para = doc.GetRange(pos, pos);
            para.Expand(TextRangeUnit.Paragraph);
            int start = para.StartPosition;
            int paraEnd = Math.Min(para.EndPosition, docEnd);
            if (paraEnd <= pos) paraEnd = Math.Min(pos + 1, docEnd);

            int contentEnd = paraEnd;
            while (contentEnd > start)
            {
                var tail = doc.GetRange(contentEnd - 1, contentEnd);
                tail.GetText(TextGetOptions.None, out string ch);
                if (ch is "\r" or "\n") contentEnd--;
                else break;
            }

            result.Add((start, contentEnd));
            pos = paraEnd;
        }

        return result;
    }

    private static List<(int Start, int ContentEnd)> GetSelectedParagraphBounds(RichEditTextDocument doc)
    {
        var sel = doc.Selection;
        int selStart = Math.Min(sel.StartPosition, sel.EndPosition);
        int selEnd = Math.Max(sel.StartPosition, sel.EndPosition);
        int selLen = selEnd - selStart;

        var all = GetAllParagraphBounds(doc);
        var touched = new List<(int Start, int ContentEnd)>();

        foreach (var line in all)
        {
            if (selStart <= line.ContentEnd && selEnd >= line.Start &&
                !(selLen > 0 && selEnd == line.Start && line.Start > selStart))
            {
                touched.Add(line);
            }
        }

        if (touched.Count == 0 && all.Count > 0)
        {
            touched.Add(all[^1]);
        }

        return touched;
    }

    private static int GetDocumentEnd(RichEditTextDocument doc)
    {
        var full = doc.GetRange(0, TextConstants.MaxUnitCount);
        return full.EndPosition;
    }

    private static int GetContentEnd(RichEditTextDocument doc)
    {
        int end = GetDocumentEnd(doc);
        return end > 0 ? end - 1 : 0;
    }

    private static TextSpan PlainSpan(string text, string? link = null) =>
        new(text, false, false, false, false, null, null, null, null, link, null);

    private static string NormalizeUrl(string url)
    {
        string trimmed = url.Trim();
        if (!trimmed.Contains(':'))
        {
            trimmed = (trimmed.Contains('@') ? "mailto:" : "https://") + trimmed;
        }
        return trimmed;
    }

    private static string? UnquoteLink(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string s = raw.Trim();
        if (s.Length >= 2 && s[0] == '"' && s[^1] == '"') s = s[1..^1];
        return string.IsNullOrWhiteSpace(s) ? null : s;
    }

    private static string TrimTrailingEop(string text)
    {
        if (text.EndsWith('\n')) return text[..^1];
        return text;
    }

    private static byte ReadIndent(ITextParagraphFormat pf, byte maxIndent)
    {
        if (float.IsNaN(pf.LeftIndent) || pf.LeftIndent <= 1f) return 0;
        int level = (int)Math.Round(pf.LeftIndent / IndentStepPoints);
        return (byte)Math.Clamp(level, 0, maxIndent);
    }

    private static TextAlign ReadAlign(ITextParagraphFormat pf) => pf.Alignment switch
    {
        ParagraphAlignment.Center => TextAlign.Center,
        ParagraphAlignment.Right => TextAlign.Right,
        _ => TextAlign.Left,
    };

    private static string GetFontFamily(FormatChoices choices, TextFont font)
    {
        foreach (var f in choices.Fonts)
        {
            if (f.Font == font) return f.Family;
        }
        return "Segoe UI";
    }

    private static TextFont? ReadFont(string? familyName, FormatChoices choices)
    {
        if (string.IsNullOrWhiteSpace(familyName)) return null;
        foreach (var f in choices.Fonts)
        {
            if (string.Equals(f.Family, familyName, StringComparison.OrdinalIgnoreCase))
                return f.Font;
        }
        return null;
    }

    private static float GetSizePx(FormatChoices choices, TextSize size)
    {
        foreach (var s in choices.Sizes)
        {
            if (s.Size == size) return s.Px;
        }
        return size switch
        {
            TextSize.Small => 11f,
            TextSize.Large => 18f,
            TextSize.Huge => 28f,
            _ => BaseFontSizePx,
        };
    }

    private static TextSize? ReadSize(float points, FormatChoices choices)
    {
        if (points <= 0 || float.IsNaN(points)) return null;
        float px = points / PxToPoints;
        float normalPx = choices.NormalPx > 0 ? choices.NormalPx : BaseFontSizePx;
        if (Math.Abs(px - normalPx) <= 1.5f) return null;

        TextSize? best = null;
        float bestDiff = float.MaxValue;
        foreach (var s in choices.Sizes)
        {
            float diff = Math.Abs(px - s.Px);
            if (diff < bestDiff)
            {
                bestDiff = diff;
                best = s.Size;
            }
        }
        return bestDiff <= 4f ? best : null;
    }

    public static Color ParseHexColor(string hex, Color fallback) =>
        TryParseHexColor(hex, out var parsed) ? parsed : fallback;

    public static bool TryParseHexColor(string? hex, out Color color)
    {
        color = default;
        if (string.IsNullOrWhiteSpace(hex)) return false;
        string s = hex.Trim().TrimStart('#');
        if (s.Length == 6 && uint.TryParse(s, NumberStyles.HexNumber, CultureInfo.InvariantCulture, out uint rgb))
        {
            color = Color.FromArgb(0xFF, (byte)((rgb >> 16) & 0xFF), (byte)((rgb >> 8) & 0xFF), (byte)(rgb & 0xFF));
            return true;
        }
        return false;
    }

    private static Color ParseColorChoice(FormatChoices choices, TextColor color, Color fallback)
    {
        foreach (var c in choices.Colors)
        {
            if (c.Color == color) return ParseHexColor(c.Hex, fallback);
        }
        return fallback;
    }

    private static Color ParseHighlightChoice(FormatChoices choices, TextHighlight highlight)
    {
        foreach (var h in choices.Highlights)
        {
            if (h.Highlight == highlight) return ParseHexColor(h.Hex, Color.FromArgb(0xFF, 0xFF, 0xF1, 0xA8));
        }
        return Color.FromArgb(0xFF, 0xFF, 0xF1, 0xA8);
    }

    private static TextColor? ReadTextColor(Color color, FormatChoices choices, GraphiteTheme theme)
    {
        if (color.A == 0) return null;
        if (ColorsClose(color, theme.Text)) return null;
        Color ink = ParseHexColor(choices.Ink, Color.FromArgb(0xFF, 0x1F, 0x1F, 0x1F));
        if (ColorsClose(color, ink)) return null;

        foreach (var c in choices.Colors)
        {
            if (TryParseHexColor(c.Hex, out var choiceColor) && ColorsClose(color, choiceColor))
                return c.Color;
        }
        return null;
    }

    private static TextHighlight? ReadHighlight(Color bg, FormatChoices choices, GraphiteTheme theme)
    {
        if (bg.A == 0) return null;
        if (ColorsClose(bg, theme.Reader) || ColorsClose(bg, theme.Bg)) return null;
        foreach (var h in choices.Highlights)
        {
            if (TryParseHexColor(h.Hex, out var choiceColor) && ColorsClose(bg, choiceColor))
                return h.Highlight;
        }
        return null;
    }

    private static bool ColorsClose(Color a, Color b) =>
        Math.Abs(a.R - b.R) <= 4 && Math.Abs(a.G - b.G) <= 4 && Math.Abs(a.B - b.B) <= 4;

    private static async Task<byte[]> ReadStreamBytesAsync(IRandomAccessStream stream)
    {
        ulong size = stream.Size;
        if (size == 0) return [];
        byte[] buffer = new byte[size];
        using var reader = new DataReader(stream.GetInputStreamAt(0));
        await reader.LoadAsync((uint)size);
        reader.ReadBytes(buffer);
        return buffer;
    }
}
