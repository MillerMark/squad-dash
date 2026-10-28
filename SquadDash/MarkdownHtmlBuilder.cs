using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Media;

namespace SquadDash;

internal static class MarkdownHtmlBuilder {
    private const double DefaultBodyFontSizePx = 15.0;
    private const double RootToBodyRatio = 16.0 / 15.0;
    private const double PreToBodyRatio = 13.0 / 15.0;

    private static readonly Regex InlineCodeRegex = new("`([^`]+)`", RegexOptions.Compiled);
    private static readonly Regex ImageRegex = new(@"!\[([^\]]*)\]\(([^)]+)\)", RegexOptions.Compiled);
    private static readonly Regex LinkRegex = new(@"\[([^\]]+)\]\(([^)]+)\)", RegexOptions.Compiled);
    private static readonly Regex BoldRegex = new(@"\*\*(.+?)\*\*", RegexOptions.Compiled);
    private static readonly Regex ItalicRegex = new(@"(?<!\*)\*(?!\s)(.+?)(?<!\s)\*(?!\*)", RegexOptions.Compiled);
    private static readonly Regex BareUrlRegex = new(@"(?:https?|chrome|edge)://[^\s\[\]()'`""*_<>]+", RegexOptions.Compiled);

    public static string Build(string markdown, string title, string? filePath = null, bool isDark = false, double? bodyFontSizePx = null) {
        var body = BuildBody(markdown ?? string.Empty);
        var baseTag = string.Empty;
        if (!string.IsNullOrEmpty(filePath)) {
            var dir = Path.GetDirectoryName(filePath);
            if (!string.IsNullOrEmpty(dir)) {
                var directoryUri = new Uri(Path.GetFullPath(dir) + Path.DirectorySeparatorChar).AbsoluteUri;
                baseTag = $"\n<base href=\"{EscapeHtml(directoryUri)}\" />";
            }
        }

        // Read live tinted colors from the resource dictionary; fall back to
        // baseline dark/light values when running outside a WPF application.
        var bg           = BrushHex("TranscriptSurface")         ?? (isDark ? "#1e1c17"  : "#fffcf8");
        var fg           = BrushHex("LabelText")                 ?? (isDark ? "#d8c8b0"  : "#3c2b1e");
        var headingColor = BrushHex("ImportantText")             ?? (isDark ? "#e5d5c0"  : "#53371e");
        var code         = BrushHex("CodeSurface")               ?? (isDark ? "#252018"  : "#f6f1e9");
        var quote        = BrushHex("QuoteSurface")              ?? (isDark ? "#272218"  : "#f7f2e9");
        var link         = BrushHex("ActionLinkText")            ?? (isDark ? "#6890c8"  : "#365c9b");
        var line         = BrushHex("LineColor")                 ?? (isDark ? "#3e3730"  : "#e2d9ca");
        var lineStrong   = BrushHex("QuoteBorder")               ?? (isDark ? "#6a5038"  : "#c0a070");
        var thHeaderBg   = BrushHex("TableHeaderSurface")        ?? (isDark ? "#2a2520"  : "#ede8e0");
        var prioCritical = BrushHex("PriorityCritical")  ?? (isDark ? "#FF5252"  : "#DE3333");
        var prioHigh     = BrushHex("PriorityHigh")      ?? (isDark ? "#FFD740"  : "#D78C00");
        var prioMid      = BrushHex("PriorityMid")       ?? (isDark ? "#64B5F6"  : "#1976D2");
        var prioLow      = BrushHex("PriorityLow")       ?? (isDark ? "#2E7D32"  : "#50BA55");
        var sbTrack      = BrushHex("ScrollBarTrackBrush")       ?? (isDark ? "#2a2a2a"  : "#f0f0f0");
        var sbThumb      = BrushHex("ScrollBarThumbBrush")       ?? (isDark ? "#555555"  : "#aaaaaa");
        var sbThumbHov   = BrushHex("ScrollBarThumbHoverBrush")  ?? (isDark ? "#777777"  : "#888888");
        var sbThumbAct   = BrushHex("ScrollBarThumbPressedBrush")?? (isDark ? "#999999"  : "#666666");
        var bodyFontPx   = NormalizeBodyFontSizePx(bodyFontSizePx);
        var rootFontPx   = bodyFontPx * RootToBodyRatio;
        var preFontPx    = bodyFontPx * PreToBodyRatio;

        // Substitute priority icon tokens emitted by ProcessInlineMarkdown with inline SVGs
        // so the markdown preview matches the WPF panel shapes (diamond/triangle/circle/chevron).
        body = body
            .Replace("@@PDOT_CRITICAL@@", $"<svg style=\"display:inline-block;width:0.72em;height:0.72em;vertical-align:middle;margin:0 3px 1px 0\" viewBox=\"0 0 35 35\" xmlns=\"http://www.w3.org/2000/svg\"><path d=\"M 17.5,0 L 35,17.5 L 17.5,35 L 0,17.5 Z\" fill=\"{prioCritical}\"/></svg>")
            .Replace("@@PDOT_HIGH@@",     $"<svg style=\"display:inline-block;width:0.8em;height:0.8em;vertical-align:middle;margin:0 3px 2px 0\" viewBox=\"0 0 36 32\" xmlns=\"http://www.w3.org/2000/svg\"><path d=\"M13.667,1.667C0,25,0,25,0,25C-1.667,27.667,0.667,31.333,4,31.333C30.667,31.333,30.667,31.333,30.667,31.333C34,31.333,36,27.667,34.333,25C21,1.667,21,1.667,21,1.667C19.333,-1,15.333,-1,13.667,1.667z\" fill=\"{prioHigh}\"/></svg>")
            .Replace("@@PDOT_MID@@",      $"<svg style=\"display:inline-block;width:0.72em;height:0.72em;vertical-align:middle;margin:0 3px 1px 0\" viewBox=\"0 0 10 10\" xmlns=\"http://www.w3.org/2000/svg\"><circle cx=\"5\" cy=\"5\" r=\"5\" fill=\"{prioMid}\"/></svg>")
            .Replace("@@PDOT_LOW@@",      $"<svg style=\"display:inline-block;width:1em;height:0.6em;vertical-align:middle;margin:0 3px 1px 0\" viewBox=\"0 0 32 19\" xmlns=\"http://www.w3.org/2000/svg\"><path d=\"M18.333,17.667C30.667,5.667,30.667,5.667,30.667,5.667C32.667,3.667,31.333,0.333,28.667,0.333C3.667,0.333,3.667,0.333,3.667,0.333C0.667,0.333,-0.667,3.667,1.333,5.667C14,17.667,14,17.667,14,17.667C15,19,17,19,18.333,17.667z\" fill=\"{prioLow}\"/></svg>");

        return $$"""
<!DOCTYPE html>
<html>
<head>
<meta http-equiv="X-UA-Compatible" content="IE=edge" />{{baseTag}}
<meta charset="utf-8">
<title>{{EscapeHtml(title)}}</title>
<style>
  body {
    margin: 0;
    padding: 26px;
    background: {{bg}};
    color: {{fg}};
    font: {{FormatCssPx(bodyFontPx)}}/1.55 "Segoe UI", sans-serif;
  }
  h1,h2,h3,h4 { margin: 1.2em 0 0.45em; color: {{headingColor}}; }
  h1:first-child,h2:first-child,h3:first-child,h4:first-child { margin-top: 0; }
  h1 { font-size: 1.75rem; }
  h2 { font-size: 1.4rem; }
  h3 { font-size: 1.15rem; }
  p { margin: 0 0 0.9em; }
  blockquote {
    margin: 0 0 1em;
    padding: 0.8em 1em;
    background: {{quote}};
    border-left: 3px solid {{lineStrong}};
    border-radius: 10px;
  }
  pre {
    margin: 0 0 1em;
    padding: 0.9em 1em;
    background: {{code}};
    border: 1px solid {{line}};
    border-radius: 10px;
    overflow: auto;
    font: {{FormatCssPx(preFontPx)}}/1.45 Consolas, monospace;
  }
  code {
    background: {{code}};
    border-radius: 4px;
    padding: 0.08em 0.32em;
    font: 0.95em Consolas, monospace;
  }
  pre > code {
    background: transparent;
    border-radius: 0;
    padding: 0;
    font: inherit;
  }
  ul, ol {
    margin: 0 0 1em 1.2em;
    padding: 0;
  }
  li > ul, li > ol {
    margin-top: 0.18em;
    margin-bottom: 0.18em;
  }
  li { margin: 0.18em 0; }
  hr {
    border: none;
    border-top: 1px solid {{line}};
    margin: 1em 0 1.15em;
  }
  table {
    width: auto;
    border-collapse: collapse;
    margin: 0 0 1em;
  }
  th, td {
    border: 1px solid {{line}};
    padding: 0.45em 0.6em;
    vertical-align: top;
    text-align: left;
    white-space: nowrap;
  }
  th {
    background: {{thHeaderBg}};
    font-weight: 600;
  }
  a { color: {{link}}; text-decoration: none; }
  a:hover { text-decoration: underline; }
  a[href] { cursor: pointer; }
  /* Ensure transparent-corner images never show a black host-window background. */
  html { background: {{bg}}; font-size: {{FormatCssPx(rootFontPx)}}; }
  img { background-color: {{(isDark ? "#000000" : bg)}}; }
  /* Themed scrollbar — webkit, Firefox, IE */
  html, body {
    scrollbar-width: thin;
    scrollbar-color: {{sbThumb}} {{sbTrack}};
    scrollbar-base-color:{{sbThumb}};scrollbar-face-color:{{sbThumb}};scrollbar-track-color:{{sbTrack}};scrollbar-arrow-color:{{sbThumbHov}};scrollbar-highlight-color:{{sbTrack}};scrollbar-shadow-color:{{sbTrack}};
  }
  pre {
    scrollbar-width: thin;
    scrollbar-color: {{sbThumb}} {{sbTrack}};
  }
  ::-webkit-scrollbar {
    width: 11px;
    height: 11px;
  }
  ::-webkit-scrollbar-track {
    background: {{sbTrack}};
    border-radius: 6px;
  }
  ::-webkit-scrollbar-thumb {
    background: {{sbThumb}};
    border-radius: 6px;
  }
  ::-webkit-scrollbar-thumb:hover {
    background: {{sbThumbHov}};
  }
  ::-webkit-scrollbar-thumb:active {
    background: {{sbThumbAct}};
  }
  /* Priority icons are inline SVGs injected by the C# build step — no CSS needed */
</style>
</head>
<body>
{{body}}
<script>
// Suppress IE script error dialogs — errors in our injected scripts are handled gracefully.
window.onerror = function() { return true; };
window.SquadDashSetBodyFontPx = function(px) {
  var n = Number(px);
  if (!isFinite(n) || n <= 0) return false;
  var root = n * {{RootToBodyRatio.ToString("G17", CultureInfo.InvariantCulture)}};
  var pre = n * {{PreToBodyRatio.ToString("G17", CultureInfo.InvariantCulture)}};
  document.documentElement.style.fontSize = root + 'px';
  if (document.body)
    document.body.style.fontSize = n + 'px';
  var blocks = document.getElementsByTagName('pre');
  for (var i = 0; i < blocks.length; i++)
    blocks[i].style.fontSize = pre + 'px';
  return true;
};
document.addEventListener('click', function(e) {
  var a = e.target;
  while (a && a.tagName !== 'A') a = a.parentElement;
  if (a && a.href) {
    e.preventDefault();
    e.stopPropagation();
    try { window.external.Navigate(a.href); } catch(ex) {}
  }
});
</script>
<script>
(function() {
  // ── 📸 placeholder blockquotes: right-click to paste screenshot ──────────
  var bqList = document.querySelectorAll('blockquote');
  for (var i = 0; i < bqList.length; i++) { (function(bq) {
    var text = bq.textContent || '';
    if (text.indexOf('\uD83D\uDCF8') === -1 && text.indexOf('Screenshot needed') === -1) return;
    var imgSrc = '';
    var prev = bq.previousElementSibling;
    if (prev) {
      var img = prev.tagName === 'IMG' ? prev : prev.querySelector('img');
      if (img) imgSrc = img.getAttribute('src') || '';
    }
    bq.style.cursor = 'context-menu';
    bq.oncontextmenu = function(e) {
      if (e && e.preventDefault) e.preventDefault();
      if (e) e.cancelBubble = true;
      var src = imgSrc;
      window.setTimeout(function() {
        try { window.external.ShowScreenshotMenu(src); } catch(ex) {}
      }, 0);
      return false;
    };
  })(bqList[i]); }

  // ── Existing images: right-click to replace from clipboard ───────────────
  var imgBg = '{{(isDark ? "#000000" : bg)}}';
  var imgList = document.querySelectorAll('img');
  for (var j = 0; j < imgList.length; j++) { (function(img) {
    img.style.backgroundColor = imgBg;
    img.style.cursor = 'context-menu';
    img.oncontextmenu = function(e) {
      if (e && e.preventDefault) e.preventDefault();
      if (e) e.cancelBubble = true;
      var src = img.getAttribute('src') || '';
      window.setTimeout(function() {
        try { window.external.ShowImageMenu(src); } catch(ex) {}
      }, 0);
      return false;
    };
  })(imgList[j]); }
})();
</script>
</body>
</html>
""";
    }

    internal static double NormalizeBodyFontSizePx(double? bodyFontSizePx) {
        if (bodyFontSizePx is not double parsed)
            return DefaultBodyFontSizePx;
        if (!double.IsFinite(parsed) || parsed <= 0)
            throw new ArgumentOutOfRangeException(nameof(bodyFontSizePx));
        return parsed;
    }

    private static string FormatCssPx(double value) =>
        $"{value.ToString("0.###", CultureInfo.InvariantCulture)}px";

    private static string BuildBody(string markdown) {
        var lines = markdown.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var builder = new StringBuilder();
        string? currentPrioClass = null; // tracks active priority section

        for (var index = 0; index < lines.Length; index++) {
            var lineNum = index + 1; // 1-based line numbers
            var trimmed = lines[index].Trim();
            if (trimmed.Length == 0)
                continue;

            if (trimmed.StartsWith("```", StringComparison.Ordinal)) {
                var code = new StringBuilder();
                var startLine = lineNum;
                index++;
                while (index < lines.Length && !lines[index].TrimStart().StartsWith("```", StringComparison.Ordinal)) {
                    if (code.Length > 0)
                        code.Append('\n');
                    code.Append(lines[index]);
                    index++;
                }

                builder.Append($"<pre data-source-line=\"{startLine}\"><code>")
                    .Append(EscapeHtml(code.ToString()))
                    .AppendLine("</code></pre>");
                continue;
            }

            if (TryReadTable(lines, ref index, out var rows)) {
                builder.AppendLine(BuildTable(rows, lineNum));
                continue;
            }

            if (IsHorizontalRule(trimmed)) {
                builder.AppendLine($"<hr data-source-line=\"{lineNum}\" />");
                continue;
            }

            if (trimmed.StartsWith("#", StringComparison.Ordinal)) {
                var level = Math.Clamp(trimmed.TakeWhile(character => character == '#').Count(), 1, 4);
                var headingText = trimmed[level..].Trim();

                // Detect priority headings (## ⚫/🔴/🟡/🟢 ...)
                if (level == 2) {
                    if (headingText.Contains("⚫"))      currentPrioClass = "prio-critical";
                    else if (headingText.Contains("🔴")) currentPrioClass = "prio-high";
                    else if (headingText.Contains("🟡")) currentPrioClass = "prio-mid";
                    else if (headingText.Contains("🟢")) currentPrioClass = "prio-low";
                    else                                  currentPrioClass = null;
                } else if (level < 2) {
                    currentPrioClass = null;
                }

                var classAttr = currentPrioClass is not null && level == 2
                    ? $" class=\"{currentPrioClass}\""
                    : string.Empty;
                builder.Append('<').Append('h').Append(level).Append($"{classAttr} data-source-line=\"{lineNum}\">")
                    .Append(RenderInline(headingText))
                    .Append("</h").Append(level).AppendLine(">");
                continue;
            }

            if (trimmed.StartsWith("> ", StringComparison.Ordinal)) {
                builder.Append($"<blockquote data-source-line=\"{lineNum}\"><p>")
                    .Append(RenderInline(trimmed[2..].Trim()))
                    .AppendLine("</p></blockquote>");
                continue;
            }

            if (TryParseListItem(lines[index], out var listItem)) {
                RenderList(lines, ref index, builder, listItem.Indent, listItem.Kind, currentPrioClass);
                index--; // RenderList leaves index at the first line after the complete list tree.
                continue;
            }

            // Standalone image line: ![alt](src)
            var imgMatch = ImageRegex.Match(trimmed);
            if (imgMatch.Success && imgMatch.Index == 0 && imgMatch.Length == trimmed.Length) {
                var alt = EscapeHtml(imgMatch.Groups[1].Value);
                var src = EscapeHtml(imgMatch.Groups[2].Value);
                builder.AppendLine($"<p data-source-line=\"{lineNum}\"><img src=\"{src}\" alt=\"{alt}\" style=\"max-width:100%;\" /></p>");
                continue;
            }

            var paragraphLines = new List<string> { trimmed };
            while (index + 1 < lines.Length) {
                var nextRaw = lines[index + 1];
                var next = nextRaw.Trim();
                if (next.Length == 0 ||
                    next.StartsWith("#", StringComparison.Ordinal) ||
                    next.StartsWith("> ", StringComparison.Ordinal) ||
                    TryParseListItem(nextRaw, out _) ||
                    next.StartsWith("```", StringComparison.Ordinal) ||
                    IsHorizontalRule(next) ||
                    (IsTableRow(next) && index + 2 < lines.Length && IsTableSeparator(lines[index + 2]))) {
                    break;
                }

                paragraphLines.Add(next);
                index++;
            }

            builder.Append($"<p data-source-line=\"{lineNum}\">")
                .Append(RenderInline(string.Join(" ", paragraphLines)))
                .AppendLine("</p>");
        }

        return builder.ToString();
    }

    private static void RenderList(
        IReadOnlyList<string> lines,
        ref int index,
        StringBuilder builder,
        int listIndent,
        MarkdownListKind listKind,
        string? currentPrioClass) {
        if (!TryParseListItem(lines[index], out var firstItem))
            return;

        var tag = listKind == MarkdownListKind.Ordered ? "ol" : "ul";
        var classAttribute = listKind == MarkdownListKind.Unordered && currentPrioClass is not null
            ? $" class=\"{currentPrioClass}-list\""
            : string.Empty;
        var startAttribute = listKind == MarkdownListKind.Ordered && firstItem.Ordinal != 1
            ? $" start=\"{firstItem.Ordinal}\""
            : string.Empty;
        builder.Append('<').Append(tag).Append(classAttribute).Append(startAttribute)
            .Append(" data-source-line=\"").Append(index + 1).AppendLine("\">");

        var itemOpen = false;
        while (index < lines.Count) {
            if (string.IsNullOrWhiteSpace(lines[index])) {
                var nextIndex = index + 1;
                while (nextIndex < lines.Count && string.IsNullOrWhiteSpace(lines[nextIndex]))
                    nextIndex++;

                if (nextIndex < lines.Count &&
                    TryParseListItem(lines[nextIndex], out var itemAfterBlank) &&
                    (itemAfterBlank.Indent > listIndent ||
                     (itemAfterBlank.Indent == listIndent && itemAfterBlank.Kind == listKind))) {
                    index = nextIndex;
                    continue;
                }

                break;
            }

            if (!TryParseListItem(lines[index], out var item) || item.Indent < listIndent)
                break;

            if (item.Indent > listIndent) {
                if (!itemOpen)
                    break;

                builder.AppendLine();
                RenderList(lines, ref index, builder, item.Indent, item.Kind, currentPrioClass);
                continue;
            }

            if (item.Kind != listKind)
                break;

            if (itemOpen)
                builder.AppendLine("</li>");

            builder.Append("<li data-source-line=\"").Append(index + 1).Append("\">")
                .Append(RenderInline(item.Text));
            itemOpen = true;
            index++;
        }

        if (itemOpen)
            builder.AppendLine("</li>");
        builder.Append("</").Append(tag).AppendLine(">");
    }

    private static string RenderInline(string text) {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        // ── Phase 0: extract bare URLs before HTML escaping ──────────────────
        // URLs that are already inside [text](url) or ![alt](url) are left alone
        // so the LinkRegex/ImageRegex steps can handle them normally.
        var bareUrlPlaceholders = new Dictionary<string, string>();
        var bareUrlIndex = 0;
        var withUrlPlaceholders = BareUrlRegex.Replace(text, m => {
            // Skip if preceded by "](" — this URL is the target of a markdown link/image.
            if (m.Index >= 2 && text[m.Index - 1] == '(' && text[m.Index - 2] == ']')
                return m.Value;
            // Strip common trailing punctuation that follows URLs in prose.
            var url = m.Value.TrimEnd('.', ',', ';', ':', '!', '?', ')', '*', '_');
            var key = $"@@BAREURL{bareUrlIndex++}@@";
            bareUrlPlaceholders[key] = url;
            return key + m.Value[url.Length..]; // re-append any stripped chars
        });

        var escaped = EscapeHtml(withUrlPlaceholders);

        // Replace priority emoji with tokens that Build() will swap for inline SVGs.
        escaped = escaped
            .Replace("⚫", "@@PDOT_CRITICAL@@")
            .Replace("🔴", "@@PDOT_HIGH@@")
            .Replace("🟡", "@@PDOT_MID@@")
            .Replace("🟢", "@@PDOT_LOW@@")
            .Replace("🔵", "@@PDOT_LOW@@");

        var codePlaceholders = new Dictionary<string, string>();
        var placeholderIndex = 0;

        escaped = InlineCodeRegex.Replace(escaped, match => {
            var key = $"@@CODE{placeholderIndex++}@@";
            codePlaceholders[key] = $"<code>{match.Groups[1].Value}</code>";
            return key;
        });

        // Images before links so the ![alt](src) pattern isn't consumed by LinkRegex.
        escaped = ImageRegex.Replace(escaped, "<img src=\"$2\" alt=\"$1\" style=\"max-width:100%;\" />");
        escaped = LinkRegex.Replace(escaped, "<a href=\"$2\">$1</a>");
        escaped = BoldRegex.Replace(escaped, "<strong>$1</strong>");
        escaped = ItalicRegex.Replace(escaped, "<em>$1</em>");

        foreach (var pair in codePlaceholders)
            escaped = escaped.Replace(pair.Key, pair.Value, StringComparison.Ordinal);

        // ── Phase last: restore bare URL placeholders as anchor tags ─────────
        foreach (var pair in bareUrlPlaceholders) {
            var escapedUrl = EscapeHtml(pair.Value);
            escaped = escaped.Replace(pair.Key, $"<a href=\"{escapedUrl}\">{escapedUrl}</a>", StringComparison.Ordinal);
        }

        return escaped;
    }

    private static string BuildTable(IReadOnlyList<string[]> rows, int lineNum) {
        var builder = new StringBuilder();
        builder.AppendLine($"<table data-source-line=\"{lineNum}\">");

        if (rows.Count > 0) {
            // Header row is at lineNum; the separator row (lineNum+1) is not emitted.
            builder.AppendLine($"<thead><tr data-source-line=\"{lineNum}\">");
            foreach (var cell in rows[0])
                builder.Append("<th>").Append(RenderInline(cell)).AppendLine("</th>");
            builder.AppendLine("</tr></thead>");
        }

        if (rows.Count > 1) {
            builder.AppendLine("<tbody>");
            for (var rowIndex = 1; rowIndex < rows.Count; rowIndex++) {
                // rows[0]=header@lineNum, separator@lineNum+1, rows[1]@lineNum+2, rows[k]@lineNum+1+k
                var rowLineNum = lineNum + 1 + rowIndex;
                builder.AppendLine($"<tr data-source-line=\"{rowLineNum}\">");
                foreach (var cell in rows[rowIndex])
                    builder.Append("<td>").Append(RenderInline(cell)).AppendLine("</td>");
                builder.AppendLine("</tr>");
            }
            builder.AppendLine("</tbody>");
        }

        builder.AppendLine("</table>");
        return builder.ToString();
    }

    private static bool TryReadTable(string[] lines, ref int index, out List<string[]> rows) {
        rows = [];
        if (!IsTableRow(lines[index]) || index + 1 >= lines.Length || !IsTableSeparator(lines[index + 1]))
            return false;

        rows.Add(ParseTableRow(lines[index]));
        index++;

        while (index + 1 < lines.Length && IsTableRow(lines[index + 1])) {
            rows.Add(ParseTableRow(lines[index + 1]));
            index++;
        }

        return rows.Count > 0;
    }

    private static bool IsTableRow(string line) {
        var trimmed = line.Trim();
        return trimmed.StartsWith("|", StringComparison.Ordinal) &&
               trimmed.EndsWith("|", StringComparison.Ordinal) &&
               trimmed.Count(character => character == '|') >= 2;
    }

    private static bool IsTableSeparator(string line) {
        if (!IsTableRow(line))
            return false;

        return ParseTableRow(line)
            .All(cell => cell.Length > 0 && cell.All(character => character is '-' or ':' or ' '));
    }

    private static string[] ParseTableRow(string line) {
        const string placeholder = "\x00PIPE\x00";
        return line
            .Trim()
            .Replace(@"\|", placeholder)
            .Trim('|')
            .Split('|')
            .Select(cell => cell.Trim().Replace(placeholder, "|"))
            .ToArray();
    }

    private static bool IsHorizontalRule(string line) {
        return line.Length >= 3 && line.All(character => character is '-' or '_' or '*');
    }

    private static bool TryParseListItem(string line, out MarkdownListItem item) {
        var position = 0;
        var indent = 0;
        while (position < line.Length) {
            if (line[position] == ' ') {
                indent++;
                position++;
                continue;
            }

            if (line[position] == '\t') {
                indent += 4 - indent % 4;
                position++;
                continue;
            }

            break;
        }

        if (position >= line.Length) {
            item = default;
            return false;
        }

        var markerStart = position;
        if (line[position] is '-' or '*' or '+') {
            position++;
            if (position >= line.Length || !char.IsWhiteSpace(line[position])) {
                item = default;
                return false;
            }

            while (position < line.Length && char.IsWhiteSpace(line[position]))
                position++;
            item = new MarkdownListItem(indent, MarkdownListKind.Unordered, 1, line[position..].TrimEnd());
            return true;
        }

        while (position < line.Length && char.IsAsciiDigit(line[position]))
            position++;
        if (position == markerStart || position >= line.Length || line[position] != '.') {
            item = default;
            return false;
        }

        if (!int.TryParse(line[markerStart..position], out var ordinal)) {
            item = default;
            return false;
        }

        position++;
        if (position >= line.Length || !char.IsWhiteSpace(line[position])) {
            item = default;
            return false;
        }

        while (position < line.Length && char.IsWhiteSpace(line[position]))
            position++;
        item = new MarkdownListItem(indent, MarkdownListKind.Ordered, ordinal, line[position..].TrimEnd());
        return true;
    }

    private enum MarkdownListKind {
        Unordered,
        Ordered
    }

    private readonly record struct MarkdownListItem(
        int Indent,
        MarkdownListKind Kind,
        int Ordinal,
        string Text);

    private static string EscapeHtml(string text) {
        return text
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal);
    }

    /// <summary>
    /// Reads a <see cref="SolidColorBrush"/> from <see cref="Application.Current"/>'s resource
    /// dictionary and converts it to an HTML hex color string (e.g. <c>#1E1C17</c>).
    /// Returns <c>null</c> when the key is absent or the application is not running.
    /// </summary>
    private static string? BrushHex(string resourceKey) {
        try {
            if (Application.Current?.Resources[resourceKey] is SolidColorBrush brush) {
                var c = brush.Color;
                return $"#{c.R:X2}{c.G:X2}{c.B:X2}";
            }
        } catch { }
        return null;
    }
}
