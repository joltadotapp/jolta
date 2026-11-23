using System.Globalization;
using JoltaFFI;

namespace Jolta.Compose;

/// <summary>
/// Pure helper routines for compose state, recipient token editing,
/// Jolta body-format text transformations, and schedule/reminder calculations.
/// All mail storage, quoting, snippet expansion, and sending live in Rust (JoltaFFI.Core).
/// </summary>
internal static class ComposeHelpers
{
    public static readonly ComposeData Blank = new(
        AccountId: null,
        From: null,
        To: "",
        Cc: "",
        Bcc: "",
        Subject: "",
        Body: "",
        InReplyTo: null,
        References: [],
        ReplyingTo: null,
        Attachments: [],
        DraftId: null,
        ImageSize: ImageSizeChoice.Actual);

    public static bool IsEmpty(ComposeData draft) =>
        string.IsNullOrWhiteSpace(draft.To) &&
        string.IsNullOrWhiteSpace(draft.Cc) &&
        string.IsNullOrWhiteSpace(draft.Bcc) &&
        string.IsNullOrWhiteSpace(draft.Subject) &&
        draft.Attachments.Length == 0 &&
        string.IsNullOrWhiteSpace(draft.Body);

    /// <summary>
    /// WinUI 3 TextBox normalizes newlines to '\r' internally; Rust's compose &amp; rich
    /// modules expect '\n' line endings.
    /// </summary>
    public static string NormalizeLineEndings(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        return text.Replace("\r\n", "\n").Replace('\r', '\n');
    }

    /// <summary>
    /// Returns the recipient fragment currently being typed after the last comma.
    /// </summary>
    public static string CurrentRecipientToken(string? text)
    {
        if (string.IsNullOrEmpty(text)) return "";
        int comma = text.LastIndexOf(',');
        string tail = comma >= 0 ? text[(comma + 1)..] : text;
        return tail.Trim();
    }

    /// <summary>
    /// Formats a PersonInfo as `Name &lt;address&gt;`, quoting names with RFC 5322 specials.
    /// </summary>
    public static string FormatPersonEntry(PersonInfo person)
    {
        if (string.IsNullOrWhiteSpace(person.Name)) return person.Address;
        const string specials = ",;<>\"@()[]:\\";
        bool needsQuote = person.Name.IndexOfAny(specials.ToCharArray()) >= 0;
        string name = needsQuote
            ? "\"" + person.Name.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\""
            : person.Name;
        return $"{name} <{person.Address}>";
    }

    /// <summary>
    /// Replaces the trailing token after the last comma with the chosen person and
    /// appends `, ` ready for the next recipient.
    /// </summary>
    public static string AcceptRecipient(string existingText, PersonInfo person)
    {
        var parts = existingText
            .Split(',')
            .Select(p => p.Trim())
            .ToList();

        if (parts.Count > 0)
        {
            parts.RemoveAt(parts.Count - 1);
        }
        parts.RemoveAll(string.IsNullOrEmpty);
        parts.Add(FormatPersonEntry(person));
        return string.Join(", ", parts) + ", ";
    }

    /// <summary>
    /// Combines To, Cc, and Bcc so Rust excludes people already on the message from suggestions.
    /// </summary>
    public static string JoinRecipients(string to, string cc, string bcc) =>
        string.Join(", ", new[] { to, cc, bcc }.Where(s => !string.IsNullOrWhiteSpace(s)));

    public static string FormatSenderDisplay(MailSender sender)
    {
        string label = string.IsNullOrWhiteSpace(sender.Name)
            ? sender.Address
            : $"{sender.Name} <{sender.Address}>";
        return sender.Alias is not null ? $"{label} (alias)" : label;
    }

    /// <summary>
    /// Toggles an inline symmetric delimiter (e.g. `**` for bold, `*` for italic)
    /// around the selection in a normalized-newline text buffer.
    /// Returns the updated text and new (SelectionStart, SelectionLength).
    /// </summary>
    public static (string Text, int SelStart, int SelLength) ToggleInlineMarker(
        string text,
        int selStart,
        int selLength,
        string marker)
    {
        text = NormalizeLineEndings(text);
        selStart = Math.Clamp(selStart, 0, text.Length);
        selLength = Math.Clamp(selLength, 0, text.Length - selStart);
        int mLen = marker.Length;

        if (selLength == 0)
        {
            string inserted = text.Insert(selStart, marker + marker);
            return (inserted, selStart + mLen, 0);
        }

        string selected = text.Substring(selStart, selLength);

        // Case 1: markers sit directly outside the selection.
        bool wrappedOutside =
            selStart >= mLen &&
            selStart + selLength + mLen <= text.Length &&
            text.Substring(selStart - mLen, mLen) == marker &&
            text.Substring(selStart + selLength, mLen) == marker &&
            !(marker == "*" &&
              selStart >= 2 &&
              selStart + selLength + 2 <= text.Length &&
              text.Substring(selStart - 2, 2) == "**" &&
              text.Substring(selStart + selLength, 2) == "**");

        if (wrappedOutside)
        {
            string unwrapped =
                text[..(selStart - mLen)] +
                selected +
                text[(selStart + selLength + mLen)..];
            return (unwrapped, selStart - mLen, selLength);
        }

        // Case 2: markers sit at the edges inside the selection.
        bool wrappedInside =
            selected.Length >= mLen * 2 &&
            selected.StartsWith(marker, StringComparison.Ordinal) &&
            selected.EndsWith(marker, StringComparison.Ordinal) &&
            !(marker == "*" &&
              selected.Length >= 4 &&
              selected.StartsWith("**", StringComparison.Ordinal) &&
              selected.EndsWith("**", StringComparison.Ordinal));

        if (wrappedInside)
        {
            string inner = selected[mLen..^mLen];
            string unwrapped = text[..selStart] + inner + text[(selStart + selLength)..];
            return (unwrapped, selStart, inner.Length);
        }

        string wrapped = text[..selStart] + marker + selected + marker + text[(selStart + selLength)..];
        return (wrapped, selStart + mLen, selLength);
    }

    /// <summary>
    /// Toggles a line-level prefix (e.g. `> ` for quote, `- ` for bullet list) across
    /// every paragraph touched by the selection.
    /// </summary>
    public static (string Text, int SelStart, int SelLength) ToggleLinePrefix(
        string text,
        int selStart,
        int selLength,
        string prefix,
        string[] removablePrefixes)
    {
        text = NormalizeLineEndings(text);
        selStart = Math.Clamp(selStart, 0, text.Length);
        selLength = Math.Clamp(selLength, 0, text.Length - selStart);
        int selEnd = selStart + selLength;

        int blockStart = selStart > 0 ? text.LastIndexOf('\n', selStart - 1) + 1 : 0;
        int searchEnd = selLength > 0 && selEnd > blockStart && text[selEnd - 1] == '\n'
            ? selEnd - 1
            : selEnd;
        int nextNl = searchEnd < text.Length ? text.IndexOf('\n', searchEnd) : -1;
        int blockEnd = nextNl >= 0 ? nextNl : text.Length;

        string block = text[blockStart..blockEnd];
        string[] lines = block.Split('\n');

        bool allPrefixed = lines.Length > 0 && lines.All(line =>
            removablePrefixes.Any(p => line.StartsWith(p, StringComparison.Ordinal)));

        int firstDelta = 0;
        int totalDelta = 0;
        for (int i = 0; i < lines.Length; i++)
        {
            string line = lines[i];
            int delta;
            if (allPrefixed)
            {
                string matched = removablePrefixes.First(p => line.StartsWith(p, StringComparison.Ordinal));
                lines[i] = line[matched.Length..];
                delta = -matched.Length;
            }
            else
            {
                lines[i] = prefix + line;
                delta = prefix.Length;
            }
            if (i == 0) firstDelta = delta;
            totalDelta += delta;
        }

        string replaced = string.Join('\n', lines);
        string updated = text[..blockStart] + replaced + text[blockEnd..];

        int newStart = Math.Max(blockStart, selStart + firstDelta);
        int newEnd = Math.Max(newStart, selEnd + totalDelta);
        return (updated, newStart, newEnd - newStart);
    }

    public static (long Unix, string Label) ComputeLaterToday(DateTimeOffset now)
    {
        var target = now.AddHours(3);
        int mins = (target.Minute / 5) * 5;
        var rounded = new DateTimeOffset(target.Year, target.Month, target.Day, target.Hour, mins, 0, target.Offset);
        if (rounded <= now.AddMinutes(5)) rounded = target;
        return (rounded.ToUnixTimeSeconds(), FormatWhen(rounded, now));
    }

    public static (long Unix, string Label) ComputeTomorrowMorning(DateTimeOffset now)
    {
        var tomorrow = now.Date.AddDays(1).AddHours(8);
        var dto = new DateTimeOffset(tomorrow, TimeZoneInfo.Local.GetUtcOffset(tomorrow));
        return (dto.ToUnixTimeSeconds(), FormatWhen(dto, now));
    }

    public static (long Unix, string Label) ComputeNextMondayMorning(DateTimeOffset now)
    {
        int daysUntilMonday = ((int)DayOfWeek.Monday - (int)now.DayOfWeek + 7) % 7;
        if (daysUntilMonday == 0) daysUntilMonday = 7;
        var nextMon = now.Date.AddDays(daysUntilMonday).AddHours(8);
        var dto = new DateTimeOffset(nextMon, TimeZoneInfo.Local.GetUtcOffset(nextMon));
        return (dto.ToUnixTimeSeconds(), FormatWhen(dto, now));
    }

    public static (long Unix, string Label) ComputeRemindInDays(DateTimeOffset now, int days)
    {
        var target = now.AddDays(days);
        var rounded = new DateTimeOffset(target.Year, target.Month, target.Day, target.Hour, target.Minute, 0, target.Offset);
        return (rounded.ToUnixTimeSeconds(), FormatWhen(rounded, now));
    }

    public static string FormatWhen(long unix) =>
        FormatWhen(DateTimeOffset.FromUnixTimeSeconds(unix).ToLocalTime(), DateTimeOffset.Now);

    public static string FormatWhen(DateTimeOffset target, DateTimeOffset now)
    {
        if (target.Date == now.Date)
            return $"Today {target.ToString("HH:mm", CultureInfo.CurrentCulture)}";
        if (target.Date == now.Date.AddDays(1))
            return $"Tomorrow {target.ToString("HH:mm", CultureInfo.CurrentCulture)}";
        if ((target.Date - now.Date).TotalDays is > 1 and < 7)
            return target.ToString("ddd HH:mm", CultureInfo.CurrentCulture);
        if (target.Year == now.Year)
            return target.ToString("d MMM HH:mm", CultureInfo.CurrentCulture);
        return target.ToString("d MMM yyyy HH:mm", CultureInfo.CurrentCulture);
    }

    public static string FormatByteSize(long bytes)
    {
        if (bytes < 0) return "";
        if (bytes < 1024) return $"{bytes} B";
        if (bytes < 1024 * 1024) return $"{bytes / 1024.0:F0} KB";
        if (bytes < 1024L * 1024 * 1024) return $"{bytes / (1024.0 * 1024.0):F1} MB";
        return $"{bytes / (1024.0 * 1024.0 * 1024.0):F2} GB";
    }

    public static string GuessMimeType(string fileName, string? systemContentType)
    {
        if (!string.IsNullOrWhiteSpace(systemContentType)) return systemContentType;
        string ext = Path.GetExtension(fileName).ToLowerInvariant();
        return ext switch
        {
            ".pdf" => "application/pdf",
            ".png" => "image/png",
            ".jpg" or ".jpeg" => "image/jpeg",
            ".gif" => "image/gif",
            ".webp" => "image/webp",
            ".svg" => "image/svg+xml",
            ".txt" or ".log" => "text/plain",
            ".md" => "text/markdown",
            ".csv" => "text/csv",
            ".html" or ".htm" => "text/html",
            ".json" => "application/json",
            ".zip" => "application/zip",
            ".doc" => "application/msword",
            ".docx" => "application/vnd.openxmlformats-officedocument.wordprocessingml.document",
            ".xls" => "application/vnd.ms-excel",
            ".xlsx" => "application/vnd.openxmlformats-officedocument.spreadsheetml.sheet",
            ".ppt" => "application/vnd.ms-powerpoint",
            ".pptx" => "application/vnd.openxmlformats-officedocument.presentationml.presentation",
            ".mp4" => "video/mp4",
            ".mp3" => "audio/mpeg",
            _ => "application/octet-stream",
        };
    }
}
