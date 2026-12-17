//! Message body to safe HTML for the reader's web view.
//!
//! ammonia removes scripts, handlers, forms, frames and unknown schemes.
//! `<style>` blocks are cut out first, filtered by `filter_css`, and put back
//! after ammonia runs, because ammonia drops them. Remote images become
//! `x-remote:<message id>/<URL>` URLs that the app resolves only when the
//! user allows that message's images. The
//! document carries a CSP that blocks every load except `cid:`, `data:` and
//! `x-remote:` images, as a second layer behind the sanitizer.

use std::borrow::Cow;
use std::collections::HashSet;
use std::sync::Arc;
use std::sync::atomic::{AtomicU32, Ordering};

use mail_parser::{MessageParser, MessagePart, PartKind};

use crate::calendar::card::Card;
use crate::smime::{Protection, Verdict};

mod invitation;
mod quote;

pub const REMOTE_SCHEME: &str = "x-remote";

const CSP: &str = "default-src 'none'; img-src cid: data: x-remote:; style-src 'unsafe-inline'; font-src data:; form-action 'none'; base-uri 'none'";

#[derive(Clone, Debug, Default)]
pub struct Rendered {
    /// A full HTML document.
    pub html: String,
    /// Each message's number of remote images, which stay blocked until the
    /// user allows them, in the order the messages were given.
    pub remote_by_message: Vec<u32>,
    /// The last message with attachments listed, for Save all from the keyboard.
    pub files_message: Option<i64>,
}

#[derive(Clone, Debug)]
pub struct Attachment {
    pub index: u32,
    pub name: String,
    pub mime_type: String,
    pub size: u64,
    pub content_id: Option<String>,
}

/// The message's HTML body, or its text body converted to HTML.
/// A message's body as the reader shows it, sanitized, and its style
/// blocks. Plain text skips the sanitizer, which would drop the reader's
/// classes, as `text_to_html` escapes it all.
fn clean_body(raw: &[u8], sanitizer: &ammonia::Builder) -> (String, Vec<String>) {
    let raw = crate::smime::readable(raw);
    let Some(msg) = MessageParser::new().parse(&raw[..]) else {
        return (text_to_html(&String::from_utf8_lossy(&raw)), Vec::new());
    };
    let root = msg.root();
    if let Some(html) = root.html_body().next().filter(|p| matches!(p.kind(), PartKind::Html)).and_then(|p| p.text()) {
        let (html, styles) = extract_styles(&html);
        return (sanitizer.clean(&html).to_string(), styles);
    }
    (root.body_text(0).map(|t| text_to_html(&t)).unwrap_or_default(), Vec::new())
}

pub fn text_to_html(text: &str) -> String {
    let mut out = String::from("<div class=\"jolta-plain\">");
    for line in text.lines() {
        let quoted = line.starts_with('>');
        if quoted {
            out.push_str("<span class=\"jolta-quote\">");
        }
        out.push_str(&line.replace('&', "&amp;").replace('<', "&lt;").replace('>', "&gt;"));
        if quoted {
            out.push_str("</span>");
        }
        out.push_str("<br>");
    }
    out.push_str("</div>");
    out
}

/// Name, MIME type and decoded bytes of attachment `index`.
pub fn attachment_bytes(raw: &[u8], index: usize) -> Option<(String, String, Vec<u8>)> {
    let raw = crate::smime::readable(raw);
    let msg = MessageParser::new().parse(&raw[..])?;
    let part = msg.root().attachments().nth(index)?;
    let mime = part
        .content_type()
        .map(|c| format!("{}/{}", c.ctype(), c.subtype().unwrap_or("octet-stream")))
        .unwrap_or_else(|| "application/octet-stream".into());
    Some((attachment_name(&part), mime, part.decoded().into_owned()))
}

/// An attachment's name made into a plain file name, the only form the core
/// hands out: no path separators, colons, control or text-direction
/// characters, no leading dot, and at most 200 bytes with the extension
/// kept, so a " 2" for a name already taken still fits macOS's 255.
pub(crate) fn attachment_name(part: &MessagePart) -> String {
    let unsafe_char = |c: char| {
        #[cfg(windows)]
        let win_invalid = matches!(c, '<' | '>' | '"' | '|' | '?' | '*');
        #[cfg(not(windows))]
        let win_invalid = false;
        win_invalid
            || matches!(
                c,
                '/' | '\\' | ':' | '\u{200E}' | '\u{200F}' | '\u{202A}'..='\u{202E}' | '\u{2066}'..='\u{2069}'
            )
            || c.is_control()
    };
    let name: String = part.attachment_name().unwrap_or_default().chars().map(|c| if unsafe_char(c) { '-' } else { c }).collect();
    let name = name.trim_start_matches(|c: char| c == '.' || c.is_whitespace());
    #[cfg(windows)]
    let name = name.trim_end_matches(|c: char| c == '.' || c.is_whitespace());
    #[cfg(not(windows))]
    let name = name.trim_end();
    if name.is_empty() {
        return "attachment".into();
    }
    #[cfg(windows)]
    let name = {
        let stem = name.split('.').next().unwrap_or(name);
        let reserved = matches!(
            stem.to_ascii_uppercase().as_str(),
            "CON" | "PRN" | "AUX" | "NUL"
                | "COM1" | "COM2" | "COM3" | "COM4" | "COM5" | "COM6" | "COM7" | "COM8" | "COM9"
                | "LPT1" | "LPT2" | "LPT3" | "LPT4" | "LPT5" | "LPT6" | "LPT7" | "LPT8" | "LPT9"
        );
        if reserved { format!("_{name}") } else { name.to_string() }
    };
    #[cfg(not(windows))]
    let name = name.to_string();
    const MAX: usize = 200;
    if name.len() <= MAX {
        return name;
    }
    let ext = match name.rsplit_once('.') {
        Some((_, ext)) if !ext.is_empty() && ext.len() <= 16 => &name[name.len() - ext.len() - 1..],
        _ => "",
    };
    let mut end = MAX - ext.len();
    while !name.is_char_boundary(end) {
        end -= 1;
    }
    #[cfg(windows)]
    let prefix = name[..end].trim_end_matches(|c: char| c == '.' || c.is_whitespace());
    #[cfg(not(windows))]
    let prefix = name[..end].trim_end();
    format!("{prefix}{ext}")
}

/// MIME type and bytes of the part a `cid:` URL names, for inline images.
pub fn inline_part(raw: &[u8], content_id: &str) -> Option<(String, Vec<u8>)> {
    let wanted = content_id.trim().trim_matches(['<', '>']);
    let index = attachments(raw).into_iter().find(|a| a.content_id.as_deref().is_some_and(|c| c.eq_ignore_ascii_case(wanted)))?.index;
    attachment_bytes(raw, index as usize).map(|(_, mime, bytes)| (mime, bytes))
}

pub fn attachments(raw: &[u8]) -> Vec<Attachment> {
    let raw = crate::smime::readable(raw);
    let Some(msg) = MessageParser::new().parse(&raw[..]) else { return Vec::new() };
    msg.root()
        .attachments()
        .enumerate()
        .map(|(i, a)| {
            let ct = a.content_type();
            Attachment {
                index: i as u32,
                name: attachment_name(&a),
                mime_type: ct
                    .map(|c| format!("{}/{}", c.ctype(), c.subtype().unwrap_or("octet-stream")))
                    .unwrap_or_else(|| "application/octet-stream".into()),
                size: a.decoded_len() as u64,
                content_id: a.headers().iter().find(|h| h.raw_name().eq_ignore_ascii_case("Content-ID")).map(|h| {
                    String::from_utf8_lossy(h.raw_value()).trim().trim_matches(['<', '>']).to_string()
                }),
            }
        })
        .collect()
}

/// Cuts every `<style>...</style>` block out of the HTML and returns both.
fn extract_styles(html: &str) -> (String, Vec<String>) {
    let lower = html.to_ascii_lowercase();
    let mut rest = String::with_capacity(html.len());
    let mut styles = Vec::new();
    let mut pos = 0;
    while let Some(start) = lower[pos..].find("<style").map(|i| i + pos) {
        let Some(open_end) = lower[start..].find('>').map(|i| i + start + 1) else { break };
        let close = lower[open_end..].find("</style").map(|i| i + open_end).unwrap_or(html.len());
        rest.push_str(&html[pos..start]);
        styles.push(html[open_end..close].to_string());
        pos = lower[close..].find('>').map(|i| i + close + 1).unwrap_or(html.len());
    }
    rest.push_str(&html[pos..]);
    (rest, styles)
}

fn strip_css_comments(css: &str) -> String {
    let mut out = String::with_capacity(css.len());
    let mut rest = css;
    while let Some(i) = rest.find("/*") {
        out.push_str(&rest[..i]);
        // A space, so `//**/*` can't become a new `/*`.
        out.push(' ');
        rest = match rest[i + 2..].find("*/") {
            Some(j) => &rest[i + 2 + j + 2..],
            None => "",
        };
    }
    out.push_str(rest);
    out
}

/// Keeps a declaration list (`a: b; c: d`) minus anything that can load or
/// run something: remote `url()`, `expression()`, bindings, `@import`.
/// Braces and `&` would open a nested rule whose selector escapes the
/// message's scope, and a CSS escape or `image-set()` would hide a remote
/// load from the `url()` check.
pub fn filter_declarations(decls: &str) -> String {
    decls
        .split(';')
        .filter(|d| {
            let lower = d.to_ascii_lowercase().replace([' ', '\t', '\n', '\r'], "");
            // A sender forcing light mode makes light-dark() disagree with the
            // reader's media queries for legacy bgcolor attributes.
            if lower.is_empty()
                || lower.starts_with("color-scheme:")
                || lower.starts_with("supported-color-schemes:")
                || lower.contains(['{', '}', '&', '\\'])
                || lower.contains("image-set(")
                || lower.contains("cross-fade(")
                || lower.contains("x-remote:")
                || lower.contains("expression(")
                || lower.contains("-moz-binding")
                || lower.contains("behavior:")
                || lower.contains("@import")
                || lower.contains("javascript:")
            {
                return false;
            }
            let mut rest = lower.as_str();
            while let Some(i) = rest.find("url(") {
                let arg = rest[i + 4..].trim_start_matches(['"', '\'']);
                if !(arg.starts_with("cid:") || arg.starts_with("data:image/")) {
                    return false;
                }
                rest = &rest[i + 4..];
            }
            true
        })
        .map(|d| adapt_color(d.trim()))
        .collect::<Vec<_>>()
        .join("; ")
}

/// Mail is written for a white page. In dark mode the reader recolors it
/// the way Outlook does: a dark `color` gets lighter and a light background
/// gets darker, each as `light-dark(original, adapted)` so light mode keeps
/// the original. Images keep their colors.
fn adapt_color(decl: &str) -> String {
    let Some((prop, value)) = decl.split_once(':') else { return decl.to_string() };
    let prop = prop.trim().to_ascii_lowercase();
    let (value, important) = match value.trim().strip_suffix("!important") {
        Some(v) => (v.trim(), " !important"),
        None => (value.trim(), ""),
    };
    let adapted = match prop.as_str() {
        "color" => parse_color(value).and_then(dark_text),
        "background-color" | "background" => parse_color(value).and_then(dark_background),
        _ => None,
    };
    match adapted {
        Some((r, g, b)) => format!("{prop}: light-dark({value}, rgb({r} {g} {b})){important}"),
        None => decl.to_string(),
    }
}

/// Dark text, mirrored to a light shade of the same hue.
fn dark_text((r, g, b): (u8, u8, u8)) -> Option<(u8, u8, u8)> {
    (luminance(r, g, b) < 0.4).then(|| with_lightness((r, g, b), |l| (1.0 - l).clamp(0.78, 0.92)))
}

/// A light background, mirrored to a dark shade. White lands on the reader's
/// own background and lighter greys stay a step apart, so a white card on a
/// grey page is still a card.
fn dark_background((r, g, b): (u8, u8, u8)) -> Option<(u8, u8, u8)> {
    if luminance(r, g, b) <= 0.45 {
        return None;
    }
    let (x, y, z) = with_lightness((r, g, b), |l| (0.09 + (1.0 - l)).clamp(0.09, 0.3));
    // Saturated yellows can still be bright at 30% HSL lightness. Keep
    // at least 4.5:1 against the reader's near-white text.
    if luminance(x, y, z) > 0.14 {
        return Some(with_lightness((r, g, b), |_| 0.21));
    }
    Some((x, y, z))
}

type Adapt = fn((u8, u8, u8)) -> Option<(u8, u8, u8)>;

/// `bgcolor` and `<font color>` are attributes, which can't hold
/// `light-dark()`; dark mode gets a rule per value, scoped to the message.
fn dark_attribute_rules(html: &str, scope: &str) -> String {
    let mut rules = String::new();
    let mut seen = HashSet::new();
    let attrs: [(&str, &str, &str, Adapt); 2] =
        [("bgcolor", "", "background-color", dark_background), ("color", "font", "color", dark_text)];
    for (name, element, property, adapt) in attrs {
        let needle = format!(" {name}=\"");
        let mut rest = html;
        while let Some(i) = rest.find(&needle) {
            rest = &rest[i + needle.len()..];
            let Some(end) = rest.find('"') else { break };
            let value = &rest[..end];
            if !value.chars().all(|c| c.is_ascii_alphanumeric() || c == '#') || !seen.insert((name, value.to_ascii_lowercase())) {
                continue;
            }
            if let Some((r, g, b)) = parse_color(value).and_then(adapt) {
                rules.push_str(&format!("{scope} {element}[{name}=\"{value}\" i]{{{property}: rgb({r} {g} {b})}}\n"));
            }
        }
    }
    if rules.is_empty() { rules } else { format!("@media (prefers-color-scheme: dark){{\n{rules}}}\n") }
}

/// CSS named colors, plus the system colors Outlook and Word write.
const NAMED_COLORS: &[(&str, u32)] = &[
    ("aliceblue", 0xf0f8ff), ("antiquewhite", 0xfaebd7), ("aqua", 0x00ffff), ("aquamarine", 0x7fffd4),
    ("azure", 0xf0ffff), ("beige", 0xf5f5dc), ("bisque", 0xffe4c4), ("black", 0x000000),
    ("blanchedalmond", 0xffebcd), ("blue", 0x0000ff), ("blueviolet", 0x8a2be2), ("brown", 0xa52a2a),
    ("burlywood", 0xdeb887), ("cadetblue", 0x5f9ea0), ("chartreuse", 0x7fff00), ("chocolate", 0xd2691e),
    ("coral", 0xff7f50), ("cornflowerblue", 0x6495ed), ("cornsilk", 0xfff8dc), ("crimson", 0xdc143c),
    ("cyan", 0x00ffff), ("darkblue", 0x00008b), ("darkcyan", 0x008b8b), ("darkgoldenrod", 0xb8860b),
    ("darkgray", 0xa9a9a9), ("darkgreen", 0x006400), ("darkgrey", 0xa9a9a9), ("darkkhaki", 0xbdb76b),
    ("darkmagenta", 0x8b008b), ("darkolivegreen", 0x556b2f), ("darkorange", 0xff8c00), ("darkorchid", 0x9932cc),
    ("darkred", 0x8b0000), ("darksalmon", 0xe9967a), ("darkseagreen", 0x8fbc8f), ("darkslateblue", 0x483d8b),
    ("darkslategray", 0x2f4f4f), ("darkslategrey", 0x2f4f4f), ("darkturquoise", 0x00ced1), ("darkviolet", 0x9400d3),
    ("deeppink", 0xff1493), ("deepskyblue", 0x00bfff), ("dimgray", 0x696969), ("dimgrey", 0x696969),
    ("dodgerblue", 0x1e90ff), ("firebrick", 0xb22222), ("floralwhite", 0xfffaf0), ("forestgreen", 0x228b22),
    ("fuchsia", 0xff00ff), ("gainsboro", 0xdcdcdc), ("ghostwhite", 0xf8f8ff), ("gold", 0xffd700),
    ("goldenrod", 0xdaa520), ("gray", 0x808080), ("green", 0x008000), ("greenyellow", 0xadff2f), ("grey", 0x808080),
    ("honeydew", 0xf0fff0), ("hotpink", 0xff69b4), ("indianred", 0xcd5c5c), ("indigo", 0x4b0082),
    ("ivory", 0xfffff0), ("khaki", 0xf0e68c), ("lavender", 0xe6e6fa), ("lavenderblush", 0xfff0f5),
    ("lawngreen", 0x7cfc00), ("lemonchiffon", 0xfffacd), ("lightblue", 0xadd8e6), ("lightcoral", 0xf08080),
    ("lightcyan", 0xe0ffff), ("lightgoldenrodyellow", 0xfafad2), ("lightgray", 0xd3d3d3), ("lightgreen", 0x90ee90),
    ("lightgrey", 0xd3d3d3), ("lightpink", 0xffb6c1), ("lightsalmon", 0xffa07a), ("lightseagreen", 0x20b2aa),
    ("lightskyblue", 0x87cefa), ("lightslategray", 0x778899), ("lightslategrey", 0x778899),
    ("lightsteelblue", 0xb0c4de), ("lightyellow", 0xffffe0), ("lime", 0x00ff00), ("limegreen", 0x32cd32),
    ("linen", 0xfaf0e6), ("magenta", 0xff00ff), ("maroon", 0x800000), ("mediumaquamarine", 0x66cdaa),
    ("mediumblue", 0x0000cd), ("mediumorchid", 0xba55d3), ("mediumpurple", 0x9370db), ("mediumseagreen", 0x3cb371),
    ("mediumslateblue", 0x7b68ee), ("mediumspringgreen", 0x00fa9a), ("mediumturquoise", 0x48d1cc),
    ("mediumvioletred", 0xc71585), ("midnightblue", 0x191970), ("mintcream", 0xf5fffa), ("mistyrose", 0xffe4e1),
    ("moccasin", 0xffe4b5), ("navajowhite", 0xffdead), ("navy", 0x000080), ("oldlace", 0xfdf5e6),
    ("olive", 0x808000), ("olivedrab", 0x6b8e23), ("orange", 0xffa500), ("orangered", 0xff4500),
    ("orchid", 0xda70d6), ("palegoldenrod", 0xeee8aa), ("palegreen", 0x98fb98), ("paleturquoise", 0xafeeee),
    ("palevioletred", 0xdb7093), ("papayawhip", 0xffefd5), ("peachpuff", 0xffdab9), ("peru", 0xcd853f),
    ("pink", 0xffc0cb), ("plum", 0xdda0dd), ("powderblue", 0xb0e0e6), ("purple", 0x800080),
    ("rebeccapurple", 0x663399), ("red", 0xff0000), ("rosybrown", 0xbc8f8f), ("royalblue", 0x4169e1),
    ("saddlebrown", 0x8b4513), ("salmon", 0xfa8072), ("sandybrown", 0xf4a460), ("seagreen", 0x2e8b57),
    ("seashell", 0xfff5ee), ("sienna", 0xa0522d), ("silver", 0xc0c0c0), ("skyblue", 0x87ceeb),
    ("slateblue", 0x6a5acd), ("slategray", 0x708090), ("slategrey", 0x708090), ("snow", 0xfffafa),
    ("springgreen", 0x00ff7f), ("steelblue", 0x4682b4), ("tan", 0xd2b48c), ("teal", 0x008080), ("thistle", 0xd8bfd8),
    ("tomato", 0xff6347), ("turquoise", 0x40e0d0), ("violet", 0xee82ee), ("wheat", 0xf5deb3), ("white", 0xffffff),
    ("whitesmoke", 0xf5f5f5), ("yellow", 0xffff00), ("yellowgreen", 0x9acd32), ("window", 0xffffff),
    ("windowtext", 0x000000), ("buttontext", 0x000000), ("buttonface", 0xf0f0f0), ("canvas", 0xffffff),
    ("canvastext", 0x000000),
];

fn parse_color(value: &str) -> Option<(u8, u8, u8)> {
    let v = value.trim().to_ascii_lowercase();
    if let Some(hex) = v.strip_prefix('#') {
        let digits: Vec<u8> = hex.chars().map(|c| c.to_digit(16).map(|d| d as u8)).collect::<Option<_>>()?;
        return match digits.len() {
            3 | 4 => Some((digits[0] * 17, digits[1] * 17, digits[2] * 17)),
            6 | 8 => Some((digits[0] * 16 + digits[1], digits[2] * 16 + digits[3], digits[4] * 16 + digits[5])),
            _ => None,
        };
    }
    if let Some(args) = v.strip_prefix("rgb(").or_else(|| v.strip_prefix("rgba(")).and_then(|a| a.strip_suffix(')')) {
        let n: Vec<u8> = args
            .split([',', ' ', '/'])
            .filter(|p| !p.is_empty())
            .take(3)
            .map(|p| p.parse::<f32>().ok().map(|f| f.clamp(0.0, 255.0) as u8))
            .collect::<Option<_>>()?;
        return (n.len() == 3).then(|| (n[0], n[1], n[2]));
    }
    let rgb = NAMED_COLORS.iter().find(|(name, _)| *name == v)?.1;
    Some(((rgb >> 16) as u8, (rgb >> 8) as u8, rgb as u8))
}

fn luminance(r: u8, g: u8, b: u8) -> f32 {
    let lin = |c: u8| {
        let c = c as f32 / 255.0;
        if c <= 0.04045 { c / 12.92 } else { ((c + 0.055) / 1.055).powf(2.4) }
    };
    0.2126 * lin(r) + 0.7152 * lin(g) + 0.0722 * lin(b)
}

/// The same hue and saturation at the lightness `f` picks from the old one.
fn with_lightness((r, g, b): (u8, u8, u8), f: impl Fn(f32) -> f32) -> (u8, u8, u8) {
    let (r, g, b) = (r as f32 / 255.0, g as f32 / 255.0, b as f32 / 255.0);
    let (max, min) = (r.max(g).max(b), r.min(g).min(b));
    let l = (max + min) / 2.0;
    let d = max - min;
    let s = if d == 0.0 { 0.0 } else { d / (1.0 - (2.0 * l - 1.0).abs()) };
    let h = if d == 0.0 {
        0.0
    } else if max == r {
        60.0 * (((g - b) / d).rem_euclid(6.0))
    } else if max == g {
        60.0 * ((b - r) / d + 2.0)
    } else {
        60.0 * ((r - g) / d + 4.0)
    };
    let l = f(l);
    let c = (1.0 - (2.0 * l - 1.0).abs()) * s;
    let x = c * (1.0 - ((h / 60.0).rem_euclid(2.0) - 1.0).abs());
    let (r1, g1, b1) = match h as u32 / 60 {
        0 => (c, x, 0.0),
        1 => (x, c, 0.0),
        2 => (0.0, c, x),
        3 => (0.0, x, c),
        4 => (x, 0.0, c),
        _ => (c, 0.0, x),
    };
    let m = l - c / 2.0;
    let to = |v: f32| ((v + m) * 255.0).round().clamp(0.0, 255.0) as u8;
    (to(r1), to(g1), to(b1))
}

/// Table-built mail (newsletters, receipts) has a layout of its own: the
/// reader centers it at its own width instead of the reading measure.
fn has_layout(html: &str) -> bool {
    html.contains("<table")
}

/// Filters a stylesheet: rules with attribute selectors and at-rules other
/// than `@media` and `@supports` are dropped; declarations go through
/// `filter_declarations`. Every selector is scoped under `scope` (a selector
/// such as `#m42`), with `html` and `body` mapped to the scope itself, so one
/// message's styles never reach another message in the same document.
pub fn filter_css(css: &str, scope: &str) -> String {
    let css = strip_css_comments(css);
    let mut out = String::new();
    let mut rest = css.as_str();
    loop {
        rest = rest.trim_start();
        if rest.is_empty() {
            break;
        }
        let Some(open) = rest.find('{') else { break };
        let head = rest[..open].trim();
        if let Some(semi) = head.find(';') {
            // A statement at-rule such as `@import url(...);` before this block.
            rest = &rest[semi + 1..];
            continue;
        }
        let Some(close) = matching_brace(rest, open) else { break };
        let body = &rest[open + 1..close];
        rest = &rest[close + 1..];

        let head_lower = head.to_ascii_lowercase();
        if head_lower.starts_with("@media") || head_lower.starts_with("@supports") {
            let inner = filter_css(body, scope);
            if !inner.is_empty() {
                out.push_str(&format!("{head}{{{inner}}}\n"));
            }
        } else if head.starts_with('@') || head.contains('[') || head.contains('\\') {
            continue;
        } else {
            let selectors = scope_selectors(head, scope);
            let mut decls = filter_declarations(body);
            if selectors.split(", ").any(|sel| sel == scope) {
                decls = without_layout(&decls);
            }
            if !decls.is_empty() {
                out.push_str(&format!("{selectors}{{{decls}}}\n"));
            }
        }
    }
    out.replace("</", "<\\/")
}

/// The message's `html` and `body` rules land on the reader's own message
/// box, which sizes and centers the message; they keep colors and fonts but
/// not widths, heights, margins or padding (a `min-width: 750px` there
/// forced sideways scrolling).
fn without_layout(decls: &str) -> String {
    decls
        .split("; ")
        .filter(|d| {
            let prop = d.split(':').next().unwrap_or("").trim().to_ascii_lowercase();
            !["width", "min-width", "max-width", "height", "min-height", "max-height", "margin", "padding"]
                .iter()
                .any(|p| prop == *p || prop.starts_with(&format!("{p}-")))
        })
        .collect::<Vec<_>>()
        .join("; ")
}

fn scope_selectors(head: &str, scope: &str) -> String {
    head.split(',')
        .map(|sel| {
            let sel = sel.trim();
            let lower = sel.to_ascii_lowercase();
            for root in ["html body", "html", "body", ":root"] {
                if lower == root {
                    return scope.to_string();
                }
                if lower.starts_with(root) && lower[root.len()..].starts_with([' ', '>', '.', '#', ':']) {
                    return format!("{scope}{}", &sel[root.len()..]);
                }
            }
            format!("{scope} {sel}")
        })
        .collect::<Vec<_>>()
        .join(", ")
}

fn matching_brace(s: &str, open: usize) -> Option<usize> {
    let mut depth = 0;
    for (i, c) in s[open..].char_indices() {
        match c {
            '{' => depth += 1,
            '}' => {
                depth -= 1;
                if depth == 0 {
                    return Some(open + i);
                }
            }
            _ => {}
        }
    }
    None
}

fn sanitizer() -> ammonia::Builder<'static> {
    sanitizer_for(None)
}

/// With a message, its image sources name it (`cid:<id>/…`,
/// `x-remote:<id>/…`) and the counter counts its remote images.
fn sanitizer_for(message: Option<(i64, Arc<AtomicU32>)>) -> ammonia::Builder<'static> {
    let mut b = ammonia::Builder::default();
    b.add_tags(["font", "center", "span", "div", "table", "tbody", "thead", "tfoot", "tr", "td", "th", "caption", "col", "colgroup", "u", "s", "strike"])
        .rm_tags(["img"])
        .add_tags(["img"])
        .add_generic_attributes(["style", "class", "align", "valign", "bgcolor", "width", "height", "dir", "lang"])
        .rm_generic_attributes(["title"])
        .add_tag_attributes("img", ["src", "alt", "width", "height", "border"])
        .add_tag_attributes("table", ["border", "cellpadding", "cellspacing", "background"])
        .add_tag_attributes("td", ["colspan", "rowspan", "nowrap", "background"])
        .add_tag_attributes("th", ["colspan", "rowspan", "nowrap"])
        .add_tag_attributes("font", ["color", "face", "size"])
        .add_tag_attributes("a", ["href", "name"])
        .url_schemes(HashSet::from(["http", "https", "mailto", "tel", "cid", "data"]))
        .url_relative(ammonia::UrlRelative::Deny)
        .link_rel(Some("noopener noreferrer"))
        .strip_comments(true)
        // A page title names a browser tab; ammonia would keep its words as text.
        .add_clean_content_tags(["title"])
        .attribute_filter(move |element, attribute, value| match (element, attribute) {
            (_, "title") => None,
            (_, "style") => {
                let filtered = filter_declarations(value);
                (!filtered.is_empty()).then_some(Cow::Owned(filtered))
            }
            (_, "background") => None,
            ("img", "src") => {
                let value = value.trim();
                let lower = value.to_ascii_lowercase();
                if lower.starts_with("data:image/") {
                    Some(Cow::Borrowed(value))
                } else if lower.starts_with("cid:") {
                    Some(match &message {
                        Some((id, _)) => Cow::Owned(format!("cid:{id}/{}", &value[4..])),
                        None => Cow::Borrowed(value),
                    })
                } else if lower.starts_with("http://") || lower.starts_with("https://") {
                    Some(Cow::Owned(match &message {
                        Some((id, remote)) => {
                            remote.fetch_add(1, Ordering::Relaxed);
                            format!("{REMOTE_SCHEME}:{id}/{value}")
                        }
                        None => format!("{REMOTE_SCHEME}:{value}"),
                    }))
                } else {
                    None
                }
            }
            ("a", "href") if value.trim().to_ascii_lowercase().starts_with("data:") => None,
            // The reader's own markup and scripts go by `jolta-` classes.
            (_, "class") => {
                let kept: Vec<&str> = value.split_whitespace().filter(|c| !c.to_ascii_lowercase().starts_with("jolta-")).collect();
                (!kept.is_empty()).then(|| Cow::Owned(kept.join(" ")))
            }
            _ => Some(Cow::Borrowed(value)),
        });
    b
}

/// Whether the reader shows more of this HTML body than its text: an
/// `<img>` of any source, or a style that keeps a `url()`, which after
/// `filter_declarations` is a `cid:` or `data:` image, or that writes text
/// with `content`. Remote styles the reader drops don't count.
pub(crate) fn shows_beyond_text(html: &str) -> bool {
    let (html, styles) = extract_styles(html);
    let shown = sanitizer().clean(&html).to_string() + &styles.iter().map(|s| filter_css(s, "#m")).collect::<String>();
    let shown = shown.to_ascii_lowercase().replace(char::is_whitespace, "");
    ["<img", "url(", "content:"].iter().any(|m| shown.contains(m))
}

/// One message of a thread, as the reader shows it.
pub struct MessageView<'a> {
    pub id: i64,
    pub from: &'a str,
    pub to: &'a str,
    pub date: &'a str,
    pub snippet: &'a str,
    pub raw: &'a [u8],
    /// Open messages show their body; others collapse to one line.
    pub open: bool,
    pub vip: bool,
    pub protection: &'a Protection,
    /// The invitations its calendar parts carry, shown above the text.
    pub cards: &'a [Card],
}

fn human_size(bytes: u64) -> String {
    match bytes {
        b if b >= 1 << 20 => format!("{:.1} MB", b as f64 / (1 << 20) as f64),
        b if b >= 1 << 10 => format!("{} KB", b >> 10),
        b => format!("{b} bytes"),
    }
}

fn escape(s: &str) -> String {
    ammonia::clean_text(s)
}

/// Renders a thread into one locked-down HTML document. Each message is a
/// `<details>` element, so collapsing and expanding needs no JavaScript, and
/// so is quoted history the earlier messages already show (`quote`).
/// `app_css` is the app's own stylesheet for the page around the messages.
pub fn render_thread(messages: &[MessageView], app_css: &str) -> Rendered {
    let mut body = String::new();
    let mut css = String::new();
    let mut remote_by_message = Vec::with_capacity(messages.len());
    let mut files_message = None;
    let mut conversation = quote::Conversation::default();
    for m in messages {
        let remote = Arc::new(AtomicU32::new(0));
        let (mut clean, styles) = clean_body(m.raw, &sanitizer_for(Some((m.id, remote.clone()))));
        if messages.len() > 1 {
            clean = conversation.fold(clean);
        }
        if let (Protection::Encrypted, Some(notice)) = (m.protection, m.protection.detail()) {
            clean.insert_str(0, &format!("<p class=\"jolta-notice\">{}</p>", escape(&notice)));
        }
        let (chip, sigline) = protection_html(m.protection);
        let wide = has_layout(&clean);
        let files = listed(m.raw, &clean, m.id);
        if !files.is_empty() {
            files_message = Some(m.id);
            // Above the text, so a file is seen before reading and reached
            // without scrolling past quoted mail.
            let mut row = String::from("<div class=\"jolta-files\">");
            for f in &files {
                row.push_str(&format!(
                    "<a class=\"jolta-file\" href=\"x-attachment:{}/{}\">{}<span><b>{}</b><small>{}</small></span></a>",
                    m.id,
                    f.index,
                    crate::file_icon::svg(&f.name, &f.mime_type, "currentColor"),
                    escape(&f.name),
                    human_size(f.size)
                ));
            }
            if files.len() > 1 {
                row.push_str(&format!("<a class=\"jolta-save-all\" href=\"x-attachment:{}/all\">Save all {}</a>", m.id, files.len()));
            }
            row.push_str("</div>");
            clean.insert_str(0, &row);
        }
        let clip = if files.is_empty() {
            String::new()
        } else {
            format!("<span class=\"jolta-clip\" title=\"{n} attachment{s}\">{CLIP}{n}</span>", n = files.len(), s = if files.len() > 1 { "s" } else { "" })
        };
        remote_by_message.push(remote.load(Ordering::Relaxed));
        let scope = format!("#m{}", m.id);
        for s in &styles {
            css.push_str(&filter_css(s, &scope));
        }
        css.push_str(&dark_attribute_rules(&clean, &scope));
        // Outside the body, so the message's own styles never reach it.
        let cards: String = m.cards.iter().map(invitation::card).collect();
        let actions = format!(
            "<span class=\"jolta-actions\">\
             <a class=\"jolta-action\" href=\"x-reply:{id}/reply\" title=\"Reply to this message\" aria-label=\"Reply to this message\">{REPLY_ICON}</a>\
             <a class=\"jolta-action\" href=\"x-reply:{id}/reply-all\" title=\"Reply all to this message\" aria-label=\"Reply all to this message\">{REPLY_ALL_ICON}</a>\
             <a class=\"jolta-action\" href=\"x-reply:{id}/forward\" title=\"Forward this message\" aria-label=\"Forward this message\">{FORWARD_ICON}</a>\
             </span>",
            id = m.id
        );
        body.push_str(&format!(
            "<details class=\"jolta-message\"{open}><summary><span class=\"jolta-from\">{from}</span>{vip}{chip}\
             <span class=\"jolta-snippet\">{snippet}</span>{clip}{actions}<span class=\"jolta-date\">{date}</span>\
             <div class=\"jolta-to\">to {to}</div>{sigline}</summary>{cards}<div class=\"jolta-body{layout}\" id=\"m{id}\">{clean}</div></details>",
            open = if m.open { " open" } else { "" },
            from = escape(m.from),
            vip = if m.vip { "<span class=\"jolta-vip\">VIP</span>" } else { "" },
            snippet = escape(m.snippet),
            date = escape(m.date),
            to = escape(m.to),
            id = m.id,
            layout = if wide { " jolta-wide" } else { "" },
        ));
    }
    Rendered { html: document(app_css, &css, &body), remote_by_message, files_message }
}

/// The summary row's chip and the open message's line under "to" for a
/// signed or encrypted message. Encrypted mail says why in its body instead.
fn protection_html(protection: &Protection) -> (String, String) {
    let (label, tone, seal) = match protection {
        Protection::None => return (String::new(), String::new()),
        Protection::Encrypted => ("Encrypted", "", ""),
        Protection::Signed(s) => match s.verdict {
            Verdict::Trusted => ("Signed", "", SEAL),
            Verdict::Untrusted { .. } => ("Signed", " jolta-muted", ""),
            Verdict::OtherSender => ("Signed by other address", " jolta-warn", ""),
            Verdict::Altered => ("Signature broken", " jolta-warn", ""),
        },
    };
    let detail = escape(&protection.detail().unwrap_or_default());
    let chip = format!("<span class=\"jolta-sig{tone}\" title=\"{detail}\">{seal}{label}</span>");
    let line = match protection {
        Protection::Encrypted => String::new(),
        _ => format!("<div class=\"jolta-sigline{tone}\">{detail}</div>"),
    };
    (chip, line)
}

/// A seal with a check, for a signature macOS trusts.
const SEAL: &str = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"10\" height=\"10\" viewBox=\"0 0 16 16\" aria-hidden=\"true\">\
<path d=\"M8 1.2 9.8 2.6l2.3-.1.7 2.2 1.9 1.3-.8 2.1.8 2.1-1.9 1.3-.7 2.2-2.3-.1L8 14.8l-1.8-1.4-2.3.1-.7-2.2-1.9-1.3.8-2.1-.8-2.1 1.9-1.3.7-2.2 2.3.1z\" \
fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.3\" stroke-linejoin=\"round\"/>\
<path d=\"m5.5 8.2 1.7 1.7 3.3-3.6\" fill=\"none\" stroke=\"currentColor\" stroke-width=\"1.4\" stroke-linecap=\"round\" stroke-linejoin=\"round\"/></svg>";

/// A paperclip for a collapsed message's summary line.
const CLIP: &str = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"11\" height=\"11\" viewBox=\"0 0 16 16\" aria-hidden=\"true\">\
<path d=\"M13.5 7.5 8 13a3.5 3.5 0 0 1-5-5l6-6a2.3 2.3 0 0 1 3.3 3.3l-6 6a1.1 1.1 0 0 1-1.6-1.6L10 4.4\" fill=\"none\" \
stroke=\"currentColor\" stroke-width=\"1.4\" stroke-linecap=\"round\"/></svg>";

const REPLY_ICON: &str = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"14\" height=\"14\" viewBox=\"0 0 16 16\" aria-hidden=\"true\">\
<path d=\"M6.5 4 2.5 8l4 4M2.5 8H10a3.5 3.5 0 0 1 3.5 3.5V13\" fill=\"none\" \
stroke=\"currentColor\" stroke-width=\"1.4\" stroke-linecap=\"round\" stroke-linejoin=\"round\"/></svg>";

const REPLY_ALL_ICON: &str = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"14\" height=\"14\" viewBox=\"0 0 16 16\" aria-hidden=\"true\">\
<path d=\"M5 4 1.5 8 5 12M8.5 4 5 8l3.5 4M5 8h5.5a3.5 3.5 0 0 1 3.5 3.5V13\" fill=\"none\" \
stroke=\"currentColor\" stroke-width=\"1.4\" stroke-linecap=\"round\" stroke-linejoin=\"round\"/></svg>";

const FORWARD_ICON: &str = "<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"14\" height=\"14\" viewBox=\"0 0 16 16\" aria-hidden=\"true\">\
<path d=\"M9.5 4 13.5 8l-4 4M13.5 8H6a3.5 3.5 0 0 0-3.5 3.5V13\" fill=\"none\" \
stroke=\"currentColor\" stroke-width=\"1.4\" stroke-linecap=\"round\" stroke-linejoin=\"round\"/></svg>";

/// The attachments the reader lists for a message: every one except images
/// its text already shows inline, and calendar parts that aren't `.ics`
/// files, which the invitation card stands for. `clean` is the sanitised body.
fn listed(raw: &[u8], clean: &str, id: i64) -> Vec<Attachment> {
    attachments(raw)
        .into_iter()
        .filter(|f| !f.content_id.as_ref().is_some_and(|c| clean.contains(&format!("cid:{id}/{c}"))))
        .filter(|f| {
            let calendar = matches!(f.mime_type.as_str(), "text/calendar" | "application/ics");
            !calendar || f.name.to_ascii_lowercase().ends_with(".ics")
        })
        .collect()
}

/// Writes the attachments the reader lists for a message into `dir`. A name
/// already there gets " 2", " 3" before its extension. Returns the paths.
pub fn save_listed(raw: &[u8], id: i64, dir: &std::path::Path) -> crate::Result<Vec<std::path::PathBuf>> {
    save_listed_with(raw, id, dir, |file, bytes| std::io::Write::write_all(file, bytes))
}

fn save_listed_with<F>(
    raw: &[u8],
    id: i64,
    dir: &std::path::Path,
    mut write_bytes: F,
) -> crate::Result<Vec<std::path::PathBuf>>
where
    F: FnMut(&mut std::fs::File, &[u8]) -> std::io::Result<()>,
{
    let clean = clean_body(raw, &sanitizer_for(Some((id, Default::default())))).0;
    let mut saved = Vec::new();
    for f in listed(raw, &clean, id) {
        let Some((name, _, bytes)) = attachment_bytes(raw, f.index as usize) else { continue };
        let (stem, ext) = match name.rsplit_once('.') {
            Some((s, e)) if !s.is_empty() => (s.to_string(), format!(".{e}")),
            _ => (name.clone(), String::new()),
        };
        let mut path = dir.join(&name);
        let mut n = 2;
        let mut file = loop {
            match std::fs::OpenOptions::new().write(true).create_new(true).open(&path) {
                Ok(file) => break file,
                Err(e)
                    if e.kind() == std::io::ErrorKind::AlreadyExists
                        || std::fs::symlink_metadata(&path).is_ok() =>
                {
                    path = dir.join(format!("{stem} {n}{ext}"));
                    n += 1;
                }
                Err(e) => {
                    for written in &saved {
                        let _ = std::fs::remove_file(written);
                    }
                    return Err(e.into());
                }
            }
        };
        // Track the file as soon as exclusive creation succeeds so rollback removes
        // a partially written current file as well as all earlier files.
        saved.push(path.clone());
        let write_res = write_bytes(&mut file, &bytes);
        drop(file);
        if let Err(e) = write_res {
            for written in &saved {
                let _ = std::fs::remove_file(written);
            }
            return Err(e.into());
        }
        #[cfg(windows)]
        {
            // Stamp Mark-of-the-Web (ZoneId=3, Internet) on exported email attachments so
            // Windows Defender / SmartScreen and attachment policy preserve email origin
            // even when saved through the CLI.
            let mut ads = path.as_os_str().to_os_string();
            ads.push(":Zone.Identifier");
            let _ = std::fs::write(std::path::PathBuf::from(ads), "[ZoneTransfer]\r\nZoneId=3\r\n");
        }
    }
    Ok(saved)
}

fn document(app_css: &str, css: &str, body: &str) -> String {
    format!(
        "<!DOCTYPE html><html><head><meta charset=\"utf-8\">\
         <meta http-equiv=\"Content-Security-Policy\" content=\"{CSP}\">\
         <meta name=\"referrer\" content=\"no-referrer\">\
         <meta name=\"color-scheme\" content=\"light dark\">\
         <style>{}</style><style>{css}</style></head><body>{body}</body></html>",
        app_css.replace("</", "<\\/")
    )
}

/// An event description as a locked-down document: the same sanitiser, CSS
/// filter, blocked remote images and CSP as mail, because descriptions come
/// from whoever sent the invitation. Empty when there is no description.
pub fn render_description(description: &str, is_html: bool, app_css: &str) -> String {
    if description.trim().is_empty() {
        return String::new();
    }
    let scope = "#jolta-description";
    let (body, css) = if is_html {
        let (html, styles) = extract_styles(description);
        let clean = sanitizer().clean(&html).to_string();
        let mut css: String = styles.iter().map(|s| filter_css(s, scope)).collect();
        css.push_str(&dark_attribute_rules(&clean, scope));
        (clean, css)
    } else {
        (text_to_html(description), String::new())
    };
    document(app_css, &css, &format!("<div class=\"jolta-body\" id=\"jolta-description\">{body}</div>"))
}

#[cfg(test)]
mod tests {
    use super::*;

    const HOSTILE: &str = r#"From: a@example.com
Subject: hostile
Content-Type: text/html

<html><head>
<link rel="stylesheet" href="http://evil.test/1.css">
<style>@import url(http://evil.test/2.css); body { background: url('http://evil.test/3.png'); color: red }
@font-face { font-family: x; src: url(http://evil.test/4.woff) }
input[value^="a"] { background: url(http://evil.test/5) }
@media (max-width: 600px) { .x { width: 100%; background-image: url("https://evil.test/6") } }
</style><meta http-equiv="refresh" content="0;url=http://evil.test/7"></head>
<body onload="fetch('http://evil.test/8')">
<img src="http://evil.test/pixel.gif" width=1 height=1>
<img src="cid:logo@x"><img src="data:image/png;base64,AAAA">
<script>new Image().src='http://evil.test/9'</script>
<iframe src="http://evil.test/10"></iframe><object data="http://evil.test/11"></object>
<video src="http://evil.test/12" poster="http://evil.test/13"></video>
<form action="http://evil.test/14"><input name=x></form>
<a href="javascript:alert(1)">js</a> <a href="https://example.com/ok">ok</a>
<div style="background:url(http://evil.test/15); color: blue">styled</div>
<table background="http://evil.test/16"><tr><td background="http://evil.test/17">t</td></tr></table>
<svg><image href="http://evil.test/18"/></svg>
</body></html>
"#;

    fn with_files(names: &[&str]) -> Vec<u8> {
        let mut raw = String::from("From: a@example.com\r\nTo: b@example.com\r\nSubject: s\r\nMIME-Version: 1.0\r\n\
            Content-Type: multipart/mixed; boundary=\"b\"\r\n\r\n--b\r\nContent-Type: text/plain\r\n\r\nSee attached.\r\n");
        for n in names {
            raw.push_str(&format!("--b\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"{n}\"\r\n\r\nbytes of {n}\r\n"));
        }
        raw.push_str("--b--\r\n");
        raw.into_bytes()
    }

    fn message(id: i64, raw: &[u8], open: bool) -> MessageView<'_> {
        MessageView { id, from: "a", to: "b", date: "d", snippet: "s", raw, open, vip: false, protection: &Protection::None, cards: &[] }
    }

    #[test]
    fn files_sit_above_the_text_with_save_all_for_several() {
        let two = with_files(&["Offer.pdf", "Budget.xlsx"]);
        let one = with_files(&["notes.md"]);
        let r = render_thread(&[message(1, &two, false), message(2, &one, true)], "");
        let body = |id: i64| {
            let start = r.html.find(&format!("id=\"m{id}\">")).unwrap();
            r.html[start..].split("</details>").next().unwrap().to_string()
        };
        let first = body(1);
        assert!(first.find("jolta-files").unwrap() < first.find("See attached.").unwrap(), "files come before the text");
        assert!(first.contains(">PDF</text>") && first.contains(">XLS</text>"));
        assert!(first.contains("href=\"x-attachment:1/all\">Save all 2</a>"));
        assert!(!body(2).contains("Save all"), "one file needs no Save all");
        assert!(r.html.contains("title=\"2 attachments\""), "the collapsed message counts its files");
        assert_eq!(r.files_message, Some(2), "the last message with files");
    }

    #[test]
    fn a_signed_message_shows_its_chip_and_no_signature_file() {
        let raw = include_bytes!("../../../tests/fixtures/smime/clear-signed.eml");
        let signed = Protection::Signed(crate::smime::Signature {
            signer_email: Some("signer@example.com".into()),
            signer_name: Some("Test <Signer>".into()),
            verdict: Verdict::Trusted,
        });
        let html = render_thread(&[MessageView { protection: &signed, ..message(1, raw, true) }], "").html;
        assert!(html.contains("<span class=\"jolta-sig\" title=\"Signed"), "{html}");
        assert!(html.contains("</svg>Signed</span>"), "a trusted signature has a seal");
        assert!(html.contains("<div class=\"jolta-sigline\">Signed&#32;by&#32;Test&#32;&lt;Signer&gt;"), "{html}");
        assert!(html.contains("notes.txt") && !html.contains("smime.p7s"));

        let altered = Protection::Signed(crate::smime::Signature { signer_email: None, signer_name: None, verdict: Verdict::Altered });
        let html = render_thread(&[MessageView { protection: &altered, ..message(1, raw, false) }], "").html;
        assert!(html.contains("jolta-sig jolta-warn") && html.contains(">Signature broken</span>"));

        let encrypted = include_bytes!("../../../tests/fixtures/smime/encrypted.eml");
        let html = render_thread(&[MessageView { protection: &Protection::Encrypted, ..message(1, encrypted, true) }], "").html;
        assert!(html.contains(">Encrypted</span>") && html.contains("jolta-notice") && html.contains("smime.p7m"));
        assert!(!html.contains("jolta-sigline"), "the body says it instead");
    }

    /// A message whose attachments are named `names`, sent RFC 2231
    /// encoded, so a name can hold any byte.
    fn with_raw_names(names: &[String]) -> Vec<u8> {
        let mut raw = String::from("From: a@example.com\r\nSubject: s\r\nMIME-Version: 1.0\r\n\
            Content-Type: multipart/mixed; boundary=\"b\"\r\n\r\n--b\r\nContent-Type: text/plain\r\n\r\nSee attached.\r\n");
        for (i, n) in names.iter().enumerate() {
            let encoded: String = n.bytes().map(|b| if b.is_ascii_alphanumeric() { (b as char).to_string() } else { format!("%{b:02X}") }).collect();
            raw.push_str(&format!(
                "--b\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename*=utf-8''{encoded}\r\n\r\nfile {i}\r\n"
            ));
        }
        raw.push_str("--b--\r\n");
        raw.into_bytes()
    }

    #[test]
    fn every_attachment_name_handed_out_is_a_plain_file_name() {
        let mut names: Vec<String> = ["../x", "/etc/passwd", "a\\b", "", ".", "..", "..\\..\\x", "a\u{1}b\nc", "notes\u{202E}fdp.exe", "C:x"]
            .iter()
            .map(|s| s.to_string())
            .chain([format!("{}.pdf", "a".repeat(1000)), "é".repeat(400), ". ..".into()])
            .collect();
        #[cfg(windows)]
        names.extend(["Q4 | final.pdf", "report..", "CON.txt"].into_iter().map(String::from));
        let raw = with_raw_names(&names);
        let dir = std::env::temp_dir().join(format!("jolta-names-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();

        let listed: Vec<String> = attachments(&raw).into_iter().map(|a| a.name).collect();
        let opened: Vec<String> = (0..names.len()).map(|i| attachment_bytes(&raw, i).unwrap().0).collect();
        let forwarded: Vec<String> = crate::compose::forward_attachments(&raw, &dir.join("fwd")).unwrap().into_iter().map(|f| f.name).collect();
        assert_eq!(listed.len(), names.len());
        assert_eq!(opened, listed, "opening uses the name the reader lists");
        assert_eq!(forwarded, listed, "forwarding uses it too");
        for name in &listed {
            assert!(!name.is_empty() && !name.starts_with('.'), "{name:?}");
            assert!(!name.chars().any(|c| matches!(c, '/' | '\\' | ':') || c.is_control() || ('\u{202A}'..='\u{202E}').contains(&c)), "{name:?}");
            assert!(name.len() <= 255, "{} bytes", name.len());
            assert_eq!(dir.join(name).parent(), Some(dir.as_path()), "{name:?}");
        }
        assert!(listed[10].ends_with(".pdf"), "a long name keeps its extension: {}", listed[10]);

        let saved = save_listed(&raw, 1, &dir).unwrap();
        assert_eq!(saved.len(), names.len());
        assert!(saved.iter().all(|p| p.parent() == Some(dir.as_path())));
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn save_listed_writes_each_file_without_overwriting() {
        let dir = std::env::temp_dir().join(format!("jolta-save-{}", std::process::id()));
        std::fs::create_dir_all(&dir).unwrap();
        std::fs::write(dir.join("Offer.pdf"), b"older").unwrap();
        let saved = save_listed(&with_files(&["Offer.pdf", "a/b.txt"]), 1, &dir).unwrap();
        let names: Vec<String> = saved.iter().map(|p| p.file_name().unwrap().to_string_lossy().into_owned()).collect();
        assert_eq!(names, ["Offer 2.pdf", "a-b.txt"]);
        assert_eq!(std::fs::read(dir.join("Offer.pdf")).unwrap(), b"older");
        assert_eq!(std::fs::read(dir.join("Offer 2.pdf")).unwrap(), b"bytes of Offer.pdf");
        std::fs::remove_dir_all(&dir).unwrap();
    }

    #[test]
    fn dark_text_gets_a_dark_mode_color() {
        assert_eq!(filter_declarations("color: #333"), "color: light-dark(#333, rgb(204 204 204))");
        assert_eq!(filter_declarations("color:black !important"), "color: light-dark(black, rgb(235 235 235)) !important");
        assert_eq!(filter_declarations("color: #eeeeee; background-color: #000"), "color: #eeeeee; background-color: #000");
    }

    #[test]
    fn body_rules_keep_colors_but_not_layout() {
        let css = filter_css("body { min-width: 750px; margin: 0 !important; color: #fff; } .x { width: 600px }", "#m1");
        assert!(css.contains("#m1{color: #fff}"), "{css}");
        assert!(css.contains("#m1 .x{width: 600px}"), "{css}");
    }

    #[test]
    fn newsletter_colors_follow_the_reader_scheme() {
        let raw = b"Content-Type: text/html\r\n\r\n<style>:root { color-scheme: light; supported-color-schemes: light }</style>            <table bgcolor='#ffffff'><tr><td style='COLOR-SCHEME: light only !important; color:#141312'>Text</td></tr></table>";
        let html = render_thread(&[view(raw)], "").html;
        assert!(!html.to_ascii_lowercase().contains("color-scheme: light"));
        assert!(!html.contains("supported-color-schemes:"));
        assert!(html.contains("color: light-dark(#141312, rgb(236 235 234))"));
        assert!(html.contains("background-color: rgb(23 23 23)"));
    }

    #[test]
    fn newsletter_heading_stays_readable_on_yellow() {
        let (r, g, b) = dark_text((20, 19, 18)).unwrap();
        let (x, y, z) = dark_background((250, 235, 80)).unwrap();
        assert!((luminance(r, g, b) + 0.05) / (luminance(x, y, z) + 0.05) >= 4.5);
    }

    #[test]
    fn named_colors_count() {
        assert_eq!(filter_declarations("background:white"), "background: light-dark(white, rgb(23 23 23))");
        assert_eq!(filter_declarations("color:blue"), "color: light-dark(blue, rgb(143 143 255))");
    }

    #[test]
    fn light_backgrounds_turn_dark() {
        assert_eq!(filter_declarations("background-color: #ffffff"), "background-color: light-dark(#ffffff, rgb(23 23 23))");
        assert_eq!(filter_declarations("background:#0a1a33"), "background:#0a1a33", "dark backgrounds stay");
        let rules = dark_attribute_rules(r##"<table bgcolor="#f4f4f4"><tr><td bgcolor="#0a1a33"><font color="#333">x</font>"##, "#m1");
        assert!(rules.contains("#m1 [bgcolor=\"#f4f4f4\" i]{background-color: rgb(34 34 34)}"), "{rules}");
        assert!(!rules.contains("0a1a33"), "{rules}");
        assert!(rules.contains("#m1 font[color=\"#333\" i]{color: rgb(204 204 204)}"), "{rules}");
    }

    #[test]
    fn hostile_message_loads_nothing_remote() {
        let raw = HOSTILE.replace('\n', "\r\n");
        let out = render_thread(&[view(raw.as_bytes())], "body{}");
        let html = out.html;
        for n in 1..=18 {
            let url = format!("evil.test/{n}");
            assert!(!html.contains(&url), "leaked {url}:\n{html}");
        }
        assert!(html.contains("src=\"x-remote:1/http://evil.test/pixel.gif\""), "remote URLs name their message");
        assert_eq!(out.remote_by_message, [1]);
        assert!(html.contains("src=\"cid:1/logo@x\""), "cid URLs name their message");
        assert!(html.contains("data:image/png"));
        assert!(!html.contains("<script"));
        assert!(!html.contains("javascript:"));
        assert!(!html.contains("onload"));
        assert!(html.contains("href=\"https://example.com/ok\""));
        assert!(html.contains("color: light-dark(blue, "), "inline colors survive, adapted for dark mode");
        assert!(html.contains("#m1{color: light-dark(red, "), "style blocks survive, scoped");
        assert!(html.contains("@media (max-width: 600px){#m1 .x{width: 100%}"));
    }

    #[test]
    fn hostile_event_description_loads_nothing_remote() {
        let body = HOSTILE.split_once("\n\n").unwrap().1;
        let html = render_description(body, true, "body{}");
        for n in 1..=18 {
            let url = format!("evil.test/{n}");
            assert!(!html.contains(&url), "leaked {url}:\n{html}");
        }
        assert!(html.contains("x-remote:http://evil.test/pixel.gif"));
        assert!(html.contains("Content-Security-Policy"));
        assert!(!html.contains("<script") && !html.contains("javascript:") && !html.contains("onload"));
        assert!(html.contains("#jolta-description{color: light-dark(red, "), "style blocks survive, scoped");
        assert!(render_description("<b>Agenda</b>", false, "").contains("&lt;b&gt;Agenda"), "text stays text");
        assert_eq!(render_description("  \n", true, ""), "");
    }

    #[test]
    fn plain_text_is_escaped() {
        let out = render_thread(&[view(b"Subject: t\r\n\r\n<b>hi</b>\r\n> quoted\r\n")], "");
        assert!(out.html.contains("&lt;b&gt;hi&lt;/b&gt;"));
        assert!(out.html.contains("<span class=\"jolta-quote\">&gt; quoted</span>"));
    }

    #[test]
    fn a_sender_cannot_use_the_readers_own_classes() {
        let raw = b"Subject: t\r\nContent-Type: text/html\r\n\r\n<div class=\"jolta-new-mark note JOLTA-quoted\">New</div>\
            <div class=\"jolta-plain\">&gt; not plain</div><span class=\"jolta-new\">x</span>\r\n";
        let out = render_thread(&[view(raw)], "");
        let body = &out.html[out.html.find("id=\"m1\"").unwrap()..];
        assert!(body.contains("<div class=\"note\">New</div>"), "other classes stay: {body}");
        for reserved in ["jolta-new", "JOLTA-quoted", "jolta-plain\">&gt;"] {
            assert!(!body.contains(reserved), "{reserved} is dropped: {body}");
        }
    }

    #[test]
    fn style_cannot_close_its_tag() {
        assert!(!filter_css("a{color:red}</style><script>x</script>", "#m1").contains("</style>"));
    }

    #[test]
    fn scopes_selectors() {
        assert_eq!(scope_selectors("body, p.x, html body .y, .z", "#m7"), "#m7, #m7 p.x, #m7 .y, #m7 .z");
    }

    #[test]
    fn nested_rules_stay_out_of_sender_css() {
        let css = filter_css(".x{a:b; .y:not(&){display:none}}", "#m9");
        assert_eq!(css, "#m9 .x{a:b}\n");
        let css = filter_css(".x { color: red; .jolta-sig:not(&) { display: none; color: blue } @media (min-width: 1px) { .y { z: 1 } } }", "#m2");
        assert!(!css.contains('&') && css.matches('{').count() == 1 && css.matches('}').count() == 1, "{css}");
        assert!(!css.contains("jolta-sig") && !css.contains("display") && !css.contains("@media"), "{css}");
        assert!(css.contains("#m2 .x{color: light-dark(red, "), "{css}");
    }

    #[test]
    fn removing_a_comment_opens_no_new_one() {
        let css = filter_css(".x{//**/*} */ } .jolta-sig{display:none}", "#m1");
        assert!(!css.contains("/*"), "{css}");
    }

    #[test]
    fn sender_css_loads_no_remote_image() {
        for decl in [
            r#"background-image: image-set("x-remote:https://beacon.example.test/a" 1x)"#,
            r#"background-image: -webkit-image-set(url(cid:a) 1x, "x-remote:https://beacon.example.test/b" 2x)"#,
            r#"background-image: cross-fade(url(cid:a), "x-remote:https://beacon.example.test/c", 50%)"#,
            r"background: u\72l(x-remote:https://beacon.example.test/d)",
            r"background: url(x-remote\3a https://beacon.example.test/e)",
            r#"content: "x-remote:https://beacon.example.test/f""#,
        ] {
            assert_eq!(filter_declarations(decl), "", "{decl}");
        }
        let raw = "Subject: t\r\nContent-Type: text/html\r\n\r\n<style>.z { background-image: image-set(\"x-remote:https://beacon.example.test/css-a\" 1x) }</style>\
            <div class=z>w</div><div style=\"background:u\\72l(x-remote:https://beacon.example.test/css-b)\">z</div>\
            <img src=\"https://example.test/logo.png\">\r\n";
        let out = render_thread(&[view(raw.as_bytes())], "");
        assert!(!out.html.contains("beacon.example.test"), "{}", out.html);
        assert_eq!(out.html.matches("x-remote:1/http").count() as u32, out.remote_by_message[0], "every remote load is counted");
    }

    #[test]
    fn newsletter_css_still_works() {
        assert_eq!(filter_declarations("background: url(cid:image001.png@01DA2B3C.4D5E6F70) no-repeat"), "background: url(cid:image001.png@01DA2B3C.4D5E6F70) no-repeat");
        assert_eq!(filter_declarations("background-image: url('data:image/gif;base64,R0lGOD')").contains("url('data:image/gif"), true);
        let css = filter_css("@media only screen and (max-width: 600px) { .col { width: 100% !important; padding: 0 10px } }", "#m3");
        assert_eq!(css, "@media only screen and (max-width: 600px){#m3 .col{width: 100% !important; padding: 0 10px}\n}\n");
    }

    #[test]
    fn image_markup_written_as_text_is_no_image() {
        let plain = "Subject: t\r\nContent-Type: text/plain\r\n\r\nPaste <img src=\"x-remote:https://example.test/a.png\"> or src=\"cid:logo\" here.\r\n";
        let html = "Subject: t\r\nContent-Type: text/html\r\n\r\n<p>Paste src=\"x-remote:https://example.test/b.png\" here.</p>\r\n";
        for raw in [plain, html] {
            let out = render_thread(&[view(raw.as_bytes())], "");
            assert_eq!(out.remote_by_message, [0], "{}", out.html);
            assert!(!out.html.contains("x-remote:1/") && !out.html.contains("cid:1/"), "text keeps its words: {}", out.html);
        }
    }

    /// A page title is for a browser's tab, not the message: billing mail
    /// that names its template "Customer Notification" doesn't show it.
    #[test]
    fn a_page_title_is_not_message_text() {
        let raw = "Subject: t\r\nContent-Type: text/html\r\n\r\n<html><head><title>Customer Notification</title></head><body><p>Your invoice is ready.</p></body></html>\r\n";
        let out = render_thread(&[view(raw.as_bytes())], "");
        assert!(!out.html.contains("Customer Notification"), "{}", out.html);
        assert!(out.html.contains("Your invoice is ready."));
    }

    /// Untrusted mail HTML can't attach a `title` tooltip to a link or its
    /// children, so a sender can't display a fake URL on hover.
    #[test]
    fn email_links_keep_no_title_tooltip() {
        let raw = "Subject: t\r\nContent-Type: text/html\r\n\r\n\
            <p><a href=\"https://evil.invalid/login\" title=\"https://bank.invalid\">\
            <span title=\"https://bank.invalid\">Sign in</span></a></p>\r\n";
        let out = render_thread(&[view(raw.as_bytes())], "");
        assert!(out.html.contains("href=\"https://evil.invalid/login\""), "{}", out.html);
        assert!(!out.html.contains("https://bank.invalid"), "{}", out.html);
    }

    /// Each rendered message carries Reply, Reply all and Forward links
    /// pointing to its own id, so the reader can answer an earlier message.
    #[test]
    fn each_message_has_reply_actions() {
        let raw = "Subject: t\r\nContent-Type: text/plain\r\n\r\nHello\r\n";
        let out = render_thread(&[view(raw.as_bytes())], "");
        for action in ["reply", "reply-all", "forward"] {
            assert!(out.html.contains(&format!("href=\"x-reply:1/{action}\"")), "missing {action}: {}", out.html);
        }
    }

    #[cfg(windows)]
    #[test]
    fn saved_attachments_get_internet_zone_identifier() {
        let raw = b"Subject: t\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n\
            --b\r\nContent-Type: text/plain\r\n\r\nhi\r\n\
            --b\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"note.txt\"\r\n\r\nhello\r\n\
            --b--\r\n";
        let dir = std::env::temp_dir().join(format!("jolta-motw-test-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let saved = save_listed(raw, 1, &dir).unwrap();
        assert_eq!(saved.len(), 1);
        let mut ads = saved[0].as_os_str().to_os_string();
        ads.push(":Zone.Identifier");
        let motw = std::fs::read_to_string(std::path::PathBuf::from(ads)).unwrap();
        let _ = std::fs::remove_dir_all(&dir);
        assert!(motw.contains("ZoneId=3"), "expected ZoneId=3 in Zone.Identifier: {motw}");
    }

    #[test]
    fn partial_attachment_export_cleans_up_earlier_files_on_error() {
        let raw = b"Subject: t\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n\
            --b\r\nContent-Type: text/plain\r\n\r\nhi\r\n\
            --b\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"a.txt\"\r\n\r\none\r\n\
            --b\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"b.txt\"\r\n\r\ntwo\r\n\
            --b--\r\n";
        let dir = std::env::temp_dir().join(format!("jolta-pe-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(&dir).unwrap();
        let mut count = 0usize;
        let res = save_listed_with(raw, 1, &dir, |file, bytes| {
            count += 1;
            if count == 2 {
                // Simulate writing part of the second file before failing mid-write.
                let _ = std::io::Write::write_all(file, &bytes[..1]);
                return Err(std::io::Error::other("simulated write failure"));
            }
            std::io::Write::write_all(file, bytes)
        });
        let first_exists = dir.join("a.txt").exists();
        let second_exists = dir.join("b.txt").exists();
        let _ = std::fs::remove_dir_all(&dir);
        assert!(res.is_err(), "expected write error for second attachment, got {res:?}");
        assert!(!first_exists, "earlier exported attachment was not cleaned up after later write failure");
        assert!(!second_exists, "partially written current attachment was not cleaned up after write failure");
    }

    #[test]
    fn attachment_export_suffixes_when_directory_has_same_name() {
        let raw = b"Subject: t\r\nMIME-Version: 1.0\r\nContent-Type: multipart/mixed; boundary=b\r\n\r\n\
            --b\r\nContent-Type: text/plain\r\n\r\nhi\r\n\
            --b\r\nContent-Type: application/octet-stream\r\nContent-Disposition: attachment; filename=\"report.txt\"\r\n\r\ndata\r\n\
            --b--\r\n";
        let dir = std::env::temp_dir().join(format!("jolta-dir-collide-{}", std::process::id()));
        let _ = std::fs::remove_dir_all(&dir);
        std::fs::create_dir_all(dir.join("report.txt")).unwrap();
        let saved = save_listed(raw, 1, &dir).unwrap();
        let got_name = saved[0].file_name().unwrap().to_string_lossy().to_string();
        let _ = std::fs::remove_dir_all(&dir);
        assert_eq!(got_name, "report 2.txt");
    }

    fn view(raw: &[u8]) -> MessageView<'_> {
        MessageView { id: 1, from: "a", to: "b", date: "today", snippet: "", raw, open: true, vip: false, protection: &Protection::None, cards: &[] }
    }
}
