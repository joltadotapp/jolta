using System.Globalization;
using JoltaFFI;
using Windows.UI;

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

    public static bool HasAnyRecipient(string? to, string? cc, string? bcc) =>
        !string.IsNullOrWhiteSpace(to) ||
        !string.IsNullOrWhiteSpace(cc) ||
        !string.IsNullOrWhiteSpace(bcc);

    public static string ToCssHex(Color color) => $"#{color.R:x2}{color.G:x2}{color.B:x2}";

    public static string FormatFontName(TextFont? font) => font switch
    {
        null => "Default",
        TextFont.Arial => "Arial",
        TextFont.Verdana => "Verdana",
        TextFont.Tahoma => "Tahoma",
        TextFont.Trebuchet => "Trebuchet MS",
        TextFont.Georgia => "Georgia",
        TextFont.Times => "Times New Roman",
        TextFont.Courier => "Courier New",
        _ => "Default",
    };

    public static string FormatSizeName(TextSize? size) => size switch
    {
        TextSize.Small => "Small",
        null => "Normal",
        TextSize.Large => "Large",
        TextSize.Huge => "Huge",
        _ => "Normal",
    };

    public static string FormatColorName(TextColor color) => color switch
    {
        TextColor.Red => "Red",
        TextColor.Orange => "Orange",
        TextColor.Green => "Green",
        TextColor.Teal => "Teal",
        TextColor.Blue => "Blue",
        TextColor.Purple => "Purple",
        TextColor.Pink => "Pink",
        TextColor.Gray => "Gray",
        _ => color.ToString(),
    };

    public static string FormatHighlightName(TextHighlight highlight) => highlight switch
    {
        TextHighlight.Yellow => "Yellow",
        TextHighlight.Green => "Green",
        TextHighlight.Blue => "Blue",
        TextHighlight.Pink => "Pink",
        TextHighlight.Orange => "Orange",
        TextHighlight.Purple => "Purple",
        _ => highlight.ToString(),
    };

    public static string FormatImageSizeName(ImageSizeChoice size) => size switch
    {
        ImageSizeChoice.Small => "Small",
        ImageSizeChoice.Medium => "Medium",
        ImageSizeChoice.Large => "Large",
        ImageSizeChoice.Actual => "Actual Size",
        _ => "Actual Size",
    };

    public static string FormatByteSize(ulong bytes) =>
        FormatByteSize(bytes > long.MaxValue ? long.MaxValue : (long)bytes);

    public static string FormatImageSizeOptionLabel(MessageSize option)
    {
        string side = option.LongestSide is { } px ? $" ({px} px)" : "";
        string suffix = option.Fits ? "" : " · too large";
        return $"{FormatImageSizeName(option.Size)}{side} · {FormatByteSize(option.Bytes)}{suffix}";
    }

    /// <summary>
    /// Extracts the optional format band hex color and short label from <see cref="Core.FileIconSvg"/>
    /// so WinUI 3 can render the exact same 20×24 page icon crisply without relying on Direct2D SVG text.
    /// </summary>
    public static (string? BandHex, string Label) ParseFileIconSvgMetadata(string? svg)
    {
        if (string.IsNullOrEmpty(svg)) return (null, "");

        string? bandHex = null;
        int rectIdx = svg.IndexOf("<rect ", StringComparison.Ordinal);
        if (rectIdx >= 0)
        {
            int rectEnd = svg.IndexOf("/>", rectIdx, StringComparison.Ordinal);
            if (rectEnd > rectIdx)
            {
                const string fillMarker = "fill=\"";
                int fillIdx = svg.IndexOf(fillMarker, rectIdx, rectEnd - rectIdx, StringComparison.Ordinal);
                if (fillIdx >= 0)
                {
                    int valStart = fillIdx + fillMarker.Length;
                    int valEnd = svg.IndexOf('"', valStart);
                    if (valEnd > valStart && valEnd < rectEnd)
                    {
                        bandHex = svg[valStart..valEnd];
                    }
                }
            }
        }

        string label = "";
        int textIdx = svg.IndexOf("<text ", StringComparison.Ordinal);
        if (textIdx >= 0)
        {
            int gt = svg.IndexOf('>', textIdx);
            int close = gt >= 0 ? svg.IndexOf("</text>", gt, StringComparison.Ordinal) : -1;
            if (gt >= 0 && close > gt)
            {
                label = svg[(gt + 1)..close].Trim();
            }
        }

        return (bandHex, label);
    }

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

    public static bool IsImageExtension(string? pathOrName)
    {
        if (string.IsNullOrWhiteSpace(pathOrName)) return false;
        string ext = Path.GetExtension(pathOrName).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".gif" or ".bmp" or ".webp" or ".tif" or ".tiff";
    }

    public static bool IsMailNativeImageExtension(string? pathOrName)
    {
        if (string.IsNullOrWhiteSpace(pathOrName)) return false;
        string ext = Path.GetExtension(pathOrName).ToLowerInvariant();
        return ext is ".png" or ".jpg" or ".jpeg" or ".gif";
    }

    /// <summary>
    /// Splits a comma/semicolon/newline-separated recipient list while respecting
    /// quoted display names (e.g. `"Doe, Jane" &lt;jane@example.com&gt;`) and angle brackets.
    /// </summary>
    public static List<string> SplitAddressList(string? input)
    {
        var result = new List<string>();
        if (string.IsNullOrWhiteSpace(input)) return result;

        var current = new System.Text.StringBuilder();
        bool inQuotes = false;
        int angleDepth = 0;

        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '\\' && inQuotes && i + 1 < input.Length)
            {
                current.Append(c);
                current.Append(input[++i]);
                continue;
            }
            if (c == '"')
            {
                inQuotes = !inQuotes;
                current.Append(c);
                continue;
            }
            if (!inQuotes)
            {
                if (c == '<') angleDepth++;
                else if (c == '>' && angleDepth > 0) angleDepth--;
                else if (angleDepth == 0 && (c == ',' || c == ';' || c == '\r' || c == '\n'))
                {
                    string item = current.ToString().Trim();
                    if (!string.IsNullOrEmpty(item)) result.Add(item);
                    current.Clear();
                    continue;
                }
            }
            current.Append(c);
        }

        string tail = current.ToString().Trim();
        if (!string.IsNullOrEmpty(tail)) result.Add(tail);
        return result;
    }

    /// <summary>
    /// Checks whether <paramref name="input"/> contains an unquoted separator (comma, semicolon, or newline).
    /// </summary>
    public static bool ContainsUnquotedAddressSeparator(string? input)
    {
        if (string.IsNullOrEmpty(input)) return false;
        bool inQuotes = false;
        int angleDepth = 0;
        for (int i = 0; i < input.Length; i++)
        {
            char c = input[i];
            if (c == '\\' && inQuotes && i + 1 < input.Length)
            {
                i++;
                continue;
            }
            if (c == '"') inQuotes = !inQuotes;
            else if (!inQuotes)
            {
                if (c == '<') angleDepth++;
                else if (c == '>' && angleDepth > 0) angleDepth--;
                else if (angleDepth == 0 && (c == ',' || c == ';' || c == '\r' || c == '\n'))
                    return true;
            }
        }
        return false;
    }

    /// <summary>
    /// Extracts a concise display label (name if present, else email address) and normalized tooltip
    /// for a recipient chip entry like `"Jane Doe" &lt;jane@example.com&gt;` or `jane@example.com`.
    /// </summary>
    public static (string DisplayLabel, string Tooltip) ParseRecipientChipDisplay(string rawEntry)
    {
        string trimmed = rawEntry.Trim();
        int lt = trimmed.LastIndexOf('<');
        int gt = trimmed.LastIndexOf('>');
        if (lt > 0 && gt > lt)
        {
            string name = trimmed[..lt].Trim();
            string addr = trimmed[(lt + 1)..gt].Trim();
            if (name.Length >= 2 && name[0] == '"' && name[^1] == '"')
            {
                name = name[1..^1].Replace("\\\"", "\"").Replace("\\\\", "\\");
            }
            string display = !string.IsNullOrWhiteSpace(name) ? name : addr;
            string tooltip = !string.IsNullOrWhiteSpace(name) ? $"{name} <{addr}>" : addr;
            return (display, tooltip);
        }
        return (trimmed, trimmed);
    }

    /// <summary>
    /// Extracts the bare lowercase email address from an entry for duplicate comparison.
    /// </summary>
    public static string ExtractAddressKey(string rawEntry)
    {
        string trimmed = rawEntry.Trim();
        int lt = trimmed.LastIndexOf('<');
        int gt = trimmed.LastIndexOf('>');
        if (lt >= 0 && gt > lt)
        {
            return trimmed[(lt + 1)..gt].Trim().ToLowerInvariant();
        }
        return trimmed.ToLowerInvariant();
    }

    /// <summary>
    /// Synchronously reads pixel dimensions from PNG, GIF, or JPEG byte headers so inline
    /// images can be inserted into RichEditBox without async layout jitter.
    /// </summary>
    public static (int Width, int Height) ReadImageDimensions(byte[] data)
    {
        if (data.Length >= 24 &&
            data[0] == 0x89 && data[1] == 0x50 && data[2] == 0x4E && data[3] == 0x47)
        {
            int w = (data[16] << 24) | (data[17] << 16) | (data[18] << 8) | data[19];
            int h = (data[20] << 24) | (data[21] << 16) | (data[22] << 8) | data[23];
            if (w > 0 && h > 0) return (w, h);
        }

        if (data.Length >= 10 &&
            data[0] == (byte)'G' && data[1] == (byte)'I' && data[2] == (byte)'F')
        {
            int w = data[6] | (data[7] << 8);
            int h = data[8] | (data[9] << 8);
            if (w > 0 && h > 0) return (w, h);
        }

        if (data.Length >= 4 && data[0] == 0xFF && data[1] == 0xD8)
        {
            int i = 2;
            while (i + 3 < data.Length)
            {
                if (data[i] != 0xFF)
                {
                    i++;
                    continue;
                }
                while (i < data.Length && data[i] == 0xFF) i++;
                if (i >= data.Length) break;

                byte marker = data[i++];
                if (marker is 0xD8 or 0xD9 or 0x01 || (marker >= 0xD0 && marker <= 0xD7))
                    continue;
                if (i + 1 >= data.Length) break;

                int segLen = (data[i] << 8) | data[i + 1];
                if (segLen < 2 || i + segLen > data.Length) break;

                bool isSof = marker is 0xC0 or 0xC1 or 0xC2 or 0xC3 or 0xC5 or 0xC6 or 0xC7 or 0xC9 or 0xCA or 0xCB or 0xCD or 0xCE or 0xCF;
                if (isSof && segLen >= 7 && i + 6 < data.Length)
                {
                    int h = (data[i + 3] << 8) | data[i + 4];
                    int w = (data[i + 5] << 8) | data[i + 6];
                    if (w > 0 && h > 0) return (w, h);
                    break;
                }

                i += segLen;
            }
        }

        return (320, 200);
    }
}
