using System.Text.Json;

namespace SquadDash;

internal sealed record StructuredJsonBlockExtraction<T>(
    T Payload,
    string JsonText,
    string VisibleText,
    string TextBeforeBlock,
    string TrailingText,
    int MarkerIndex,
    int JsonStartIndex,
    int JsonEndIndex);

internal sealed record StructuredProtocolEnvelope(
    int MarkerIndex,
    int JsonSearchStart,
    bool RequiresClosingFence);

internal static class StructuredJsonBlockParser
{
    private static readonly JsonSerializerOptions ParseOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        AllowTrailingCommas = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
    };

    internal static bool TryExtractObject<T>(
        string? text,
        string marker,
        out StructuredJsonBlockExtraction<T>? extraction) =>
        TryExtractObject(text, marker, out extraction, out _);

    internal static bool TryExtractObject<T>(
        string? text,
        string marker,
        out StructuredJsonBlockExtraction<T>? extraction,
        out string? parseError)
    {
        extraction = null;
        parseError = null;

        text = ToolTranscriptFormatter.StripSystemNotifications(text);

        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(marker))
            return false;

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var envelopes = FindMarkedProtocolEnvelopes(normalized, marker);
        foreach (var envelope in envelopes.Reverse())
        {
            var braceStart = FindProtocolJsonStart(
                normalized,
                envelope.JsonSearchStart,
                out _);
            if (braceStart < 0 || !TryFindJsonObjectEnd(normalized, braceStart, out var braceEnd))
            {
                parseError ??= "The protocol marker was not followed by one complete JSON object.";
                continue;
            }

            var jsonText = normalized[braceStart..(braceEnd + 1)];
            try
            {
                var payload = JsonSerializer.Deserialize<T>(jsonText, ParseOptions);
                if (payload is null)
                    continue;

                var before = StripTrailingCodeFence(normalized[..envelope.MarkerIndex].TrimEnd());
                var after = StripLeadingCodeFence(normalized[(braceEnd + 1)..]).Trim();
                extraction = new StructuredJsonBlockExtraction<T>(
                    payload,
                    jsonText,
                    CombineVisibleText(before, after),
                    before,
                    after,
                    envelope.MarkerIndex,
                    braceStart,
                    braceEnd);
                return true;
            }
            catch (JsonException ex)
            {
                // A later malformed duplicate must not hide an earlier valid envelope from the
                // same response. Preserve the newest parse error only if no envelope succeeds.
                parseError ??= ex.Message;
            }
        }

        return false;
    }

    /// <summary>
    /// Extracts exactly one real protocol envelope. Marker text in prose, JSON strings,
    /// ordinary Markdown fences, and hidden footer content is not treated as an envelope.
    /// </summary>
    internal static bool TryExtractSingleMarkedProtocolObject<T>(
        string? text,
        string marker,
        out StructuredJsonBlockExtraction<T>? extraction,
        out int envelopeCount,
        out string? parseError)
    {
        extraction = null;
        envelopeCount = 0;
        parseError = null;

        text = ToolTranscriptFormatter.StripSystemNotifications(text);

        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(marker))
            return false;

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var envelopes = FindMarkedProtocolEnvelopes(normalized, marker);
        envelopeCount = envelopes.Count;
        if (envelopeCount != 1)
            return false;

        var envelope = envelopes[0];
        var braceStart = FindProtocolJsonStart(
            normalized,
            envelope.JsonSearchStart,
            out var openedJsonFence);
        if (braceStart < 0 || !TryFindJsonObjectEnd(normalized, braceStart, out var braceEnd))
        {
            parseError = "The protocol marker was not followed by one complete JSON object.";
            return false;
        }

        if (envelope.RequiresClosingFence || openedJsonFence)
        {
            var closingFenceStart = braceEnd + 1;
            while (closingFenceStart < normalized.Length && char.IsWhiteSpace(normalized[closingFenceStart]))
                closingFenceStart++;
            if (!normalized.AsSpan(closingFenceStart).StartsWith("```", StringComparison.Ordinal))
            {
                parseError = "The protocol JSON fence was not closed.";
                return false;
            }
        }

        var jsonText = normalized[braceStart..(braceEnd + 1)];
        try
        {
            var payload = JsonSerializer.Deserialize<T>(jsonText, ParseOptions);
            if (payload is null)
            {
                parseError = "The protocol JSON object was empty.";
                return false;
            }

            var before = StripTrailingCodeFence(normalized[..envelope.MarkerIndex].TrimEnd());
            var after = StripLeadingCodeFence(normalized[(braceEnd + 1)..]).Trim();
            extraction = new StructuredJsonBlockExtraction<T>(
                payload,
                jsonText,
                CombineVisibleText(before, after),
                before,
                after,
                envelope.MarkerIndex,
                braceStart,
                braceEnd);
            return true;
        }
        catch (JsonException ex)
        {
            parseError = ex.Message;
            return false;
        }
    }

    /// <summary>
    /// Parses a host protocol object with its requested marker, while also accepting the common
    /// model variation where the response is only the JSON object (optionally fenced) and omits
    /// the marker. Arbitrary prose containing JSON remains rejected by the narrow bare-object path.
    /// </summary>
    internal static bool TryExtractProtocolObject<T>(
        string? text,
        string marker,
        out StructuredJsonBlockExtraction<T>? extraction) =>
        TryExtractObject<T>(text, marker, out extraction) ||
        TryExtractLabeledFenceObject<T>(text, marker, out extraction) ||
        TryExtractSingleObject<T>(text, out extraction);

    /// <summary>
    /// Accepts the common Markdown variation where the protocol marker is used as the code-fence
    /// label instead of being written as a separate line. The label must match exactly (apart from
    /// the marker's trailing colon), so this does not search arbitrary prose or guess at JSON intent.
    /// </summary>
    internal static bool TryExtractLabeledFenceObject<T>(
        string? text,
        string marker,
        out StructuredJsonBlockExtraction<T>? extraction)
    {
        extraction = null;
        text = ToolTranscriptFormatter.StripSystemNotifications(text);
        if (string.IsNullOrWhiteSpace(text) || string.IsNullOrWhiteSpace(marker))
            return false;

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var label = marker.Trim().TrimEnd(':');
        var openingFence = "```" + label;
        var fenceIndex = normalized.LastIndexOf(openingFence, StringComparison.Ordinal);
        if (fenceIndex < 0)
            return false;

        var labelEnd = fenceIndex + openingFence.Length;
        if (labelEnd >= normalized.Length || normalized[labelEnd] != '\n')
            return false;
        var braceStart = normalized.IndexOf('{', labelEnd + 1);
        if (braceStart < 0 || !TryFindJsonObjectEnd(normalized, braceStart, out var braceEnd))
            return false;

        var closingFenceStart = braceEnd + 1;
        while (closingFenceStart < normalized.Length &&
               char.IsWhiteSpace(normalized[closingFenceStart]))
            closingFenceStart++;
        if (!normalized.AsSpan(closingFenceStart).StartsWith("```", StringComparison.Ordinal))
            return false;

        var jsonText = normalized[braceStart..(braceEnd + 1)];
        try
        {
            var payload = JsonSerializer.Deserialize<T>(jsonText, ParseOptions);
            if (payload is null)
                return false;

            var before = normalized[..fenceIndex].TrimEnd();
            var after = normalized[(closingFenceStart + 3)..].Trim();
            extraction = new StructuredJsonBlockExtraction<T>(
                payload,
                jsonText,
                CombineVisibleText(before, after),
                before,
                after,
                fenceIndex,
                braceStart,
                braceEnd);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Accepts a response whose entire meaningful content is one JSON object, optionally wrapped
    /// in a Markdown code fence. This is intentionally narrower than searching arbitrary prose so
    /// protocol parsers remain deterministic when a model omits only the requested marker.
    /// </summary>
    internal static bool TryExtractSingleObject<T>(
        string? text,
        out StructuredJsonBlockExtraction<T>? extraction)
    {
        extraction = null;
        text = ToolTranscriptFormatter.StripSystemNotifications(text);
        if (string.IsNullOrWhiteSpace(text)) return false;

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n').Trim();
        if (normalized.StartsWith("```", StringComparison.Ordinal))
        {
            var firstLineEnd = normalized.IndexOf('\n');
            if (firstLineEnd < 0) return false;
            normalized = normalized[(firstLineEnd + 1)..].Trim();
            if (normalized.EndsWith("```", StringComparison.Ordinal))
                normalized = normalized[..^3].TrimEnd();
        }

        if (!normalized.StartsWith('{') || !TryFindJsonObjectEnd(normalized, 0, out var braceEnd) ||
            !string.IsNullOrWhiteSpace(normalized[(braceEnd + 1)..]))
            return false;

        var jsonText = normalized[..(braceEnd + 1)];
        try
        {
            var payload = JsonSerializer.Deserialize<T>(jsonText, ParseOptions);
            if (payload is null) return false;
            extraction = new StructuredJsonBlockExtraction<T>(
                payload, jsonText, string.Empty, string.Empty, string.Empty, -1, 0, braceEnd);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    /// <summary>
    /// Accepts one ordinary <c>json</c> fence embedded in otherwise visible prose. This is kept
    /// separate from protocol parsing so callers must still verify that the object has their
    /// distinctive shape before treating it as host-owned data.
    /// </summary>
    internal static bool TryExtractUnlabeledJsonFenceObject<T>(
        string? text,
        out StructuredJsonBlockExtraction<T>? extraction)
    {
        extraction = null;
        text = ToolTranscriptFormatter.StripSystemNotifications(text);
        if (string.IsNullOrWhiteSpace(text)) return false;

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        const string openingFence = "```json";
        var fenceIndex = normalized.LastIndexOf(openingFence, StringComparison.OrdinalIgnoreCase);
        if (fenceIndex < 0) return false;

        var openingLineEnd = normalized.IndexOf('\n', fenceIndex + openingFence.Length);
        if (openingLineEnd < 0 ||
            !string.IsNullOrWhiteSpace(normalized[(fenceIndex + openingFence.Length)..openingLineEnd]))
            return false;

        var braceStart = normalized.IndexOf('{', openingLineEnd + 1);
        if (braceStart < 0 || !TryFindJsonObjectEnd(normalized, braceStart, out var braceEnd))
            return false;

        var closingFenceStart = braceEnd + 1;
        while (closingFenceStart < normalized.Length && char.IsWhiteSpace(normalized[closingFenceStart]))
            closingFenceStart++;
        if (!normalized.AsSpan(closingFenceStart).StartsWith("```", StringComparison.Ordinal))
            return false;

        try
        {
            var jsonText = normalized[braceStart..(braceEnd + 1)];
            var payload = JsonSerializer.Deserialize<T>(jsonText, ParseOptions);
            if (payload is null) return false;

            var before = normalized[..fenceIndex].TrimEnd();
            var after = normalized[(closingFenceStart + 3)..].Trim();
            extraction = new StructuredJsonBlockExtraction<T>(
                payload,
                jsonText,
                CombineVisibleText(before, after),
                before,
                after,
                fenceIndex,
                braceStart,
                braceEnd);
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool TryFindJsonObjectEnd(string text, int braceStart, out int braceEnd)
    {
        braceEnd = -1;
        var depth = 0;
        var inString = false;
        var escaped = false;

        for (var i = braceStart; i < text.Length; i++)
        {
            var c = text[i];
            if (escaped)
            {
                escaped = false;
                continue;
            }

            if (inString)
            {
                if (c == '\\')
                {
                    escaped = true;
                    continue;
                }

                if (c == '"')
                    inString = false;
                continue;
            }

            if (c == '"')
            {
                inString = true;
                continue;
            }

            if (c == '{')
            {
                depth++;
                continue;
            }

            if (c != '}')
                continue;

            depth--;
            if (depth == 0)
            {
                braceEnd = i;
                return true;
            }

            if (depth < 0)
                return false;
        }

        return false;
    }

    private static IReadOnlyList<StructuredProtocolEnvelope> FindMarkedProtocolEnvelopes(
        string text,
        string marker)
    {
        var envelopes = new List<StructuredProtocolEnvelope>();
        var label = marker.Trim().TrimEnd(':');
        var labeledFence = "```" + label;
        var inFence = false;
        var offset = 0;

        while (offset < text.Length)
        {
            var lineEnd = text.IndexOf('\n', offset);
            if (lineEnd < 0)
                lineEnd = text.Length;

            var line = text[offset..lineEnd];
            var leadingWhitespace = line.Length - line.TrimStart().Length;
            var trimmed = line[leadingWhitespace..];

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                if (!inFence &&
                    trimmed.StartsWith(labeledFence, StringComparison.Ordinal) &&
                    string.IsNullOrWhiteSpace(trimmed[labeledFence.Length..]))
                {
                    envelopes.Add(new StructuredProtocolEnvelope(
                        offset + leadingWhitespace + 3,
                        lineEnd < text.Length ? lineEnd + 1 : lineEnd,
                        RequiresClosingFence: true));
                }

                inFence = !inFence;
            }
            else if (!inFence)
            {
                var searchStart = 0;
                while (searchStart < trimmed.Length)
                {
                    var markerInLine = trimmed.IndexOf(marker, searchStart, StringComparison.Ordinal);
                    if (markerInLine < 0)
                        break;

                    var hasIdentifierPrefix = markerInLine > 0 &&
                        (char.IsLetterOrDigit(trimmed[markerInLine - 1]) || trimmed[markerInLine - 1] == '_');
                    if (!hasIdentifierPrefix &&
                        !IsInsideInlineCode(trimmed, markerInLine) &&
                        IsProtocolMarkerRemainder(trimmed[(markerInLine + marker.Length)..]))
                    {
                        var markerIndex = offset + leadingWhitespace + markerInLine;
                        envelopes.Add(new StructuredProtocolEnvelope(
                            markerIndex,
                            markerIndex + marker.Length,
                            RequiresClosingFence: false));
                    }

                    searchStart = markerInLine + marker.Length;
                }
            }

            offset = lineEnd == text.Length ? text.Length : lineEnd + 1;
        }

        return envelopes;
    }

    private static bool IsProtocolMarkerRemainder(string remainder)
    {
        if (string.IsNullOrWhiteSpace(remainder))
            return true;

        return remainder.TrimStart().StartsWith('{');
    }

    private static bool IsInsideInlineCode(string line, int index)
    {
        var inCode = false;
        for (var cursor = 0; cursor < index; cursor++)
        {
            if (line[cursor] != '`')
                continue;

            var runLength = 1;
            while (cursor + runLength < index && line[cursor + runLength] == '`')
                runLength++;
            if (runLength < 3)
                inCode = !inCode;
            cursor += runLength - 1;
        }

        return inCode;
    }

    private static int FindProtocolJsonStart(
        string text,
        int searchStart,
        out bool openedJsonFence)
    {
        openedJsonFence = false;
        var cursor = searchStart;
        while (cursor < text.Length && char.IsWhiteSpace(text[cursor]))
            cursor++;

        if (cursor < text.Length && text[cursor] == '{')
            return cursor;

        const string jsonFence = "```json";
        if (!text.AsSpan(cursor).StartsWith(jsonFence, StringComparison.OrdinalIgnoreCase))
            return -1;

        var fenceLineEnd = text.IndexOf('\n', cursor + jsonFence.Length);
        if (fenceLineEnd < 0 ||
            !string.IsNullOrWhiteSpace(text[(cursor + jsonFence.Length)..fenceLineEnd]))
            return -1;

        cursor = fenceLineEnd + 1;
        openedJsonFence = true;
        while (cursor < text.Length && char.IsWhiteSpace(text[cursor]))
            cursor++;
        return cursor < text.Length && text[cursor] == '{' ? cursor : -1;
    }

    private static string CombineVisibleText(string before, string after)
    {
        if (string.IsNullOrWhiteSpace(before))
            return after.Trim();
        if (string.IsNullOrWhiteSpace(after))
            return before.TrimEnd();
        return before.TrimEnd() + "\n\n" + after.Trim();
    }

    private static string StripTrailingCodeFence(string text)
    {
        if (text.Length == 0)
            return text;

        var lastNewline = text.LastIndexOf('\n');
        var lastLine = lastNewline < 0 ? text : text[(lastNewline + 1)..];
        if (lastLine.TrimStart().StartsWith("```", StringComparison.Ordinal))
        {
            var before = lastNewline < 0 ? string.Empty : text[..lastNewline];
            return before.TrimEnd();
        }

        return text;
    }

    private static string StripLeadingCodeFence(string text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var trimmed = text.TrimStart();
        if (!trimmed.StartsWith("```", StringComparison.Ordinal))
            return text;

        var lineEnd = trimmed.IndexOf('\n');
        return lineEnd < 0 ? string.Empty : trimmed[(lineEnd + 1)..];
    }
}
