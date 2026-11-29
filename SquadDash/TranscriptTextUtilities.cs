using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SquadDash;

internal static class TranscriptTextUtilities
{
    private static readonly string[] InspectableProtocolMarkers =
    [
        "TASKS_JSON:",
        StagedPlanRevisionProposalParser.Marker,
        PlanRevisionProposalParser.Marker,
        DecomposeStepResultParser.Marker,
        DecomposeRecoveryDecisionParser.Marker,
        DecomposeDecisionParser.Marker,
        PlanRecoveryAssessmentParser.Marker,
        PlanRecoveryOptionsParser.Marker,
        PlanGateResponseParser.Marker,
        PlanGateApprovalParser.Marker,
        PlanReviewActivityResponseParser.Marker,
    ];

    // These host-consumed execution envelopes are deliberately hidden rather than rendered
    // as copyable protocol cards. Their user-facing outcome is emitted by the plan runtime.
    private static readonly string[] HiddenProtocolMarkers =
    [
        PlanReviewResponseParser.Marker,
        PlanValidationResultParser.Marker,
        PlanTaskVerificationResultParser.Marker,
        PlanTaskVerificationResultParser.LegacyMarker,
        PlanHumanReviewClarificationResponseParser.Marker,
        PlanHumanProofCoverageReview.Marker,
        PlanDecisionRequestParser.Marker,
        PlanDecisionResponseParser.Marker,
    ];

    private static readonly Regex HorizontalWhitespaceNormRegex = new(
        @"[^\S\r\n]+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex WordApostropheRegex = new(
        @"(?<=\w)\s+'(?=\w)", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SuffixSplitRegex = new(
        @"(?<=[A-Za-z]{4,})\s+(?=(?:ize|ized|ization|ise|ised|ises|ing|ed|er|ers|ly|ment|ments|ation|ations|tion|tions|able|ible|ality|ities|ity)\b)",
        RegexOptions.Compiled | RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);
    private static readonly Regex SpaceBeforePunctRegex = new(
        @"\s+([,.;:!?%\)\]\}])", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    private static readonly Regex SpaceAfterOpenRegex = new(
        @"([\(\[\{])\s+", RegexOptions.Compiled | RegexOptions.CultureInvariant);
    internal static string SanitizeResponseText(string? text) =>
        RepairFusedProseBoundaries(StripLikelyUnmarkedStepResult(StripHostOwnedJsonBlocks(StripTaskPlanResponse(StripInboxMessageBlock(StripInboxMessageFileBlock(StripHostCommandBlock(StripApprovalGroupBlock(StripAwaitInputSentinel(StripVerificationUnavailableSentinel(ToolTranscriptFormatter.StripSystemNotifications(text))))))))))).TrimEnd();

    internal static string? SanitizeResponseTextOrNull(string? text)
    {
        var sanitized = SanitizeResponseText(text);
        return string.IsNullOrWhiteSpace(sanitized) ? null : sanitized;
    }

    internal static IReadOnlyList<TranscriptProtocolJsonBlock> ExtractInspectableProtocolJsonBlocks(
        string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return [];

        var blocks = new List<TranscriptProtocolJsonBlock>();
        foreach (var marker in InspectableProtocolMarkers.Distinct(StringComparer.Ordinal))
        {
            var markerIndex = FindInspectableSentinelIndex(text, marker);
            if (markerIndex < 0)
                continue;
            if (string.Equals(marker, PlanRevisionProposalParser.Marker, StringComparison.Ordinal) &&
                markerIndex >= "STAGED_".Length &&
                string.Equals(
                    text.Substring(markerIndex - "STAGED_".Length, "STAGED_".Length),
                    "STAGED_",
                    StringComparison.Ordinal))
                continue;

            var braceStart = text.IndexOf('{', markerIndex + marker.Length);
            if (braceStart < 0 || !TryFindBalancedJsonObjectEnd(text, braceStart, out var braceEnd))
                continue;

            blocks.Add(new TranscriptProtocolJsonBlock(
                marker.TrimEnd(':'),
                text[braceStart..(braceEnd + 1)]));
        }

        return blocks;
    }

    internal static string BuildProtocolJsonClipboardText(string marker, string json)
    {
        var normalizedMarker = marker.Trim();
        if (!normalizedMarker.EndsWith(':'))
            normalizedMarker += ':';

        return $"{normalizedMarker}{Environment.NewLine}{json}";
    }

    internal static bool ShouldRenderProtocolJsonIndicator(string? marker)
    {
        if (string.IsNullOrWhiteSpace(marker)) return false;
        var normalized = marker.Trim().TrimEnd(':');
        return !HiddenProtocolMarkers.Any(hidden =>
            string.Equals(hidden.TrimEnd(':'), normalized, StringComparison.Ordinal));
    }

    internal static string GetSanitizedTurnResponseText(TranscriptTurnView? turn)
    {
        if (turn is null)
            return string.Empty;

        var responseSegments = turn.ResponseEntries
            .Select(entry => SanitizeResponseText(entry.RawTextBuilder.ToString()).TrimEnd())
            .Where(text => !string.IsNullOrWhiteSpace(text))
            .ToArray();

        if (responseSegments.Length > 0)
            return string.Join("\n\n", responseSegments);

        return SanitizeResponseText(turn.ResponseTextBuilder.ToString());
    }

    internal static void EnsureResponseParagraphBreak(StringBuilder builder)
    {
        ArgumentNullException.ThrowIfNull(builder);

        if (builder.Length == 0)
            return;

        var lineFeedCount = CountTrailingLineFeeds(builder);
        if (lineFeedCount >= 2)
            return;

        builder.Append(lineFeedCount == 1 ? "\n" : "\n\n");
    }

    internal static string RepairFusedProseBoundaries(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        StringBuilder? builder = null;
        var inFence = false;
        var inlineCodeTicks = 0;

        for (var index = 0; index < text.Length; index++)
        {
            if (text[index] == '`')
            {
                var tickCount = CountBacktickRun(text, index);
                if (tickCount >= 3 && IsFenceDelimiterAt(text, index))
                {
                    AppendRange(ref builder, text, index, tickCount);
                    inFence = !inFence;
                    index += tickCount - 1;
                    continue;
                }

                if (!inFence)
                    inlineCodeTicks = inlineCodeTicks == tickCount ? 0 : inlineCodeTicks == 0 ? tickCount : inlineCodeTicks;

                AppendRange(ref builder, text, index, tickCount);
                index += tickCount - 1;
                continue;
            }

            builder?.Append(text[index]);

            if (inFence || inlineCodeTicks > 0 || !IsFusionPunctuation(text[index]))
                continue;

            if (!ShouldRepairFusedBoundary(text, index))
                continue;

            builder ??= new StringBuilder(text.Length + 8).Append(text, 0, index + 1);
            builder.Append(' ');
        }

        return builder?.ToString() ?? text;
    }

    internal static string FormatThinkingText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        var lines = normalized.Split('\n');

        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (string.IsNullOrWhiteSpace(line))
            {
                lines[index] = string.Empty;
                continue;
            }

            // Preserve authored indentation while retaining the streaming-text repairs that
            // remove accidental whitespace within prose. Most importantly, process one line at
            // a time so paragraph breaks and list layout are not flattened into a single run.
            var contentStart = 0;
            while (contentStart < line.Length && line[contentStart] is ' ' or '\t')
                contentStart++;

            var indentation = line[..contentStart];
            var content = HorizontalWhitespaceNormRegex.Replace(line[contentStart..], " ").TrimEnd();
            content = WordApostropheRegex.Replace(content, "'");
            content = SuffixSplitRegex.Replace(content, string.Empty);
            content = SpaceBeforePunctRegex.Replace(content, "$1");
            content = SpaceAfterOpenRegex.Replace(content, "$1");
            lines[index] = indentation + content;
        }

        return string.Join('\n', lines).Trim('\n');
    }

    internal static string BuildThreadPreview(string text)
    {
        var collapsed = CollapseWhitespace(RemoveQuickReplySuffix(SanitizeResponseText(text)));
        if (collapsed.Length <= 120)
            return collapsed;

        return collapsed[..117] + "...";
    }

    internal static string MergeStreamingAndFinalResponse(
        string? streamingResponse,
        string? finalResponse,
        out string? tailToAppend)
    {
        tailToAppend = null;

        var current = streamingResponse ?? string.Empty;
        if (string.IsNullOrWhiteSpace(finalResponse))
            return current;

        var final = finalResponse!;
        if (string.IsNullOrEmpty(current))
        {
            tailToAppend = final;
            return final;
        }

        if (string.Equals(current, final, StringComparison.Ordinal))
            return current;

        if (final.StartsWith(current, StringComparison.Ordinal))
        {
            tailToAppend = final[current.Length..];
            return final;
        }

        var trimmedCurrent = current.TrimEnd();
        if (trimmedCurrent.Length > 0 &&
            final.StartsWith(trimmedCurrent, StringComparison.Ordinal))
        {
            tailToAppend = final[trimmedCurrent.Length..];
            return final;
        }

        if (current.StartsWith(final, StringComparison.Ordinal))
            return current;

        var overlap = FindSuffixPrefixOverlap(current, final);
        if (overlap >= Math.Min(64, current.Length / 2) &&
            overlap < final.Length)
        {
            tailToAppend = final[overlap..];
            return current + tailToAppend;
        }

        return final.Length > current.Length ? final : current;
    }

    /// <summary>
    /// Heuristic gate used to decide whether an incoming streamed "thinking" chunk is actually
    /// a resend of content that's already been streamed (e.g. an upstream SDK bug re-emitting
    /// the entire reasoning block as a single delta after a whitespace/line-break-only
    /// reconciliation miss), as opposed to a genuine incremental delta. A genuine incremental
    /// delta is always small relative to what's already been accumulated and does not reproduce
    /// earlier content from the start, so this only returns true when the chunk is at least as
    /// long as what's already streamed AND its opening text — compared with whitespace
    /// differences ignored — actually matches the opening of what's already streamed.
    /// </summary>
    internal static bool LooksLikeFullReasoningResend(string current, string chunk)
    {
        if (string.IsNullOrEmpty(current) || string.IsNullOrEmpty(chunk))
            return false;

        if (chunk.Length < current.Length)
            return false;

        var probeLength = Math.Min(current.Length, 48);
        if (probeLength == 0)
            return false;

        var currentProbe = CollapseWhitespace(current[..probeLength]);
        if (currentProbe.Length == 0)
            return false;

        var chunkProbeLength = Math.Min(chunk.Length, probeLength * 2);
        var chunkProbe = CollapseWhitespace(chunk[..chunkProbeLength]);
        return chunkProbe.StartsWith(currentProbe, StringComparison.Ordinal);
    }

    internal static string BuildTimedStatusText(
        string? statusText,
        DateTimeOffset? startedAt,
        DateTimeOffset? completedAt,
        DateTimeOffset now)
    {
        var status = AgentThreadRegistry.HumanizeThreadStatus(statusText);
        if (string.IsNullOrWhiteSpace(status))
            status = completedAt is null ? "Running" : "Completed";

        var effectiveStartedAt = startedAt ?? completedAt ?? now;
        return StatusTimingPresentation.BuildStatus(status, effectiveStartedAt, completedAt, now);
    }

    internal static string CollapseWhitespace(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

        return string.Join(" ", text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
    }

    internal static string FormatJson(JsonElement element)
    {
        return JsonSerializer.Serialize(element, new JsonSerializerOptions
        {
            WriteIndented = true
        });
    }

    private static string StripApprovalGroupBlock(string text)
    {
        const string sentinel = "APPROVAL_GROUP_JSON:";
        var namedFenceIndex = FindProtocolNamedFenceSentinelIndex(text, sentinel);
        if (namedFenceIndex >= 0)
            return StripJsonBlockAt(text, sentinel, namedFenceIndex);

        // Strip any top-level APPROVAL_GROUP_JSON block.
        // The AgentThreadRegistry parses these from the raw response before sanitization, so
        // stripping here only affects display; parsing is unaffected.
        var sentinelIdx = FindTopLevelSentinelIndex(text, sentinel);
        if (sentinelIdx >= 0)
        {
            // Approval metadata is not necessarily the final machine-readable footer. Preserve
            // a following quick-reply block so the renderer can still turn it into buttons.
            var quickRepliesIdx = FindTopLevelSentinelIndex(text, "QUICK_REPLIES_JSON:");
            if (quickRepliesIdx > sentinelIdx)
                return $"{text[..sentinelIdx].TrimEnd()}\n\n{text[quickRepliesIdx..].TrimStart()}";

            return text[..sentinelIdx].TrimEnd();
        }
        return text;
    }

    private static string StripHostCommandBlock(string text)
    {
        if (HostCommandParser.TryExtract(text, out var body, out _))
            return body;

        const string marker = "HOST_COMMAND_JSON:";
        var markerIndex = FindTopLevelSentinelIndex(text, marker);
        if (markerIndex < 0)
            return text;

        var arrayStart = text.IndexOf('[', markerIndex + marker.Length);
        if (arrayStart < 0 || !TryFindBalancedJsonArrayEnd(text, arrayStart, out var arrayEnd))
            return text[..markerIndex].TrimEnd();

        var before = text[..markerIndex].TrimEnd();
        var after = text[(arrayEnd + 1)..].TrimStart();
        if (before.Length == 0) return after;
        if (after.Length == 0) return before;
        return before + "\n\n" + after;
    }

    private static string StripInboxMessageBlock(string text)
    {
        // Do not strip when the last occurrence of the sentinel is inside a backtick inline
        // code span (i.e. the same line has a backtick before the sentinel).  A real
        // INBOX_MESSAGE_JSON block always starts on a bare line — top-level or inside a code
        // fence — never immediately after a backtick character.
        const string sentinel = "INBOX_MESSAGE_JSON:";
        var normalized = text.Replace("\r\n", "\n").Replace('\r', '\n');
        int lastMarkerIdx = normalized.LastIndexOf(sentinel, StringComparison.Ordinal);
        if (lastMarkerIdx >= 0)
        {
            int prevNewline = lastMarkerIdx > 0
                ? normalized.LastIndexOf('\n', lastMarkerIdx - 1)
                : -1;
            int lineStart = prevNewline < 0 ? 0 : prevNewline + 1;
            if (normalized[lineStart..lastMarkerIdx].Contains('`'))
                return text;
        }

        // Strip complete block (already handled by parser).
        if (InboxMessageParser.TryExtract(text, out var body, out _))
            return body;

        // Strip partial block (still streaming), but only when the sentinel is on its
        // own top-level line. Inline references and code-fenced examples must remain visible.
        var sentinelIdx = FindTopLevelSentinelIndex(text, sentinel);
        if (sentinelIdx >= 0)
            return text[..sentinelIdx].TrimEnd();

        return text;
    }

    private static string StripInboxMessageFileBlock(string text)
    {
        const string sentinel = AgentArtifactStore.InboxMessageFileMarker;

        var extractions = InboxMessageFileReferenceParser.ExtractAll(text, out var visibleText);
        if (extractions.Count > 0)
            return visibleText;

        var sentinelIdx = FindTopLevelSentinelIndex(text, sentinel);
        if (sentinelIdx >= 0)
            return text[..sentinelIdx].TrimEnd();

        return text;
    }

    private static string StripTaskPlanResponse(string text)
    {
        // A task-plan response is only a candidate until SquadDash has completed structural and
        // semantic preflight. Hiding the model-authored narration prevents premature claims such
        // as "the plan conforms" from appearing as authoritative. The host renders a summary from
        // the validated, persisted plan after preflight succeeds.
        return FindInspectableSentinelIndex(text, "TASKS_JSON:") >= 0 ||
               FindInspectableSentinelIndex(text, TaskPlanResponseResolver.FileMarker) >= 0
            ? string.Empty
            : text;
    }

    private static string StripHostOwnedJsonBlocks(string text)
    {
        foreach (var marker in InspectableProtocolMarkers)
            text = StripInspectableJsonBlock(text, marker);
        foreach (var marker in HiddenProtocolMarkers)
        {
            // Hidden envelopes are never user-facing content. Accept the same fenced variation as
            // the protocol parser so a successfully consumed payload cannot leak after streaming
            // or transcript hydration merely because the model wrapped it in Markdown.
            while (StructuredJsonBlockParser.TryExtractObject<JsonElement>(
                       text,
                       marker,
                       out var extraction) &&
                   extraction is not null &&
                   !string.Equals(text, extraction.VisibleText, StringComparison.Ordinal))
            {
                text = extraction.VisibleText;
            }

            int fencedMarkerIndex;
            while ((fencedMarkerIndex = FindCompleteHiddenJsonSentinelIndex(text, marker)) >= 0)
                text = StripJsonBlockAt(text, marker, fencedMarkerIndex);

            // While a response streams there may not be a complete object yet. Hide only a real
            // top-level or protocol-named-fence marker; a later marker mention in prose or inline
            // code must never redirect sanitation away from an earlier valid envelope.
            var incompleteMarkerIndex = FindTopLevelSentinelIndex(text, marker);
            if (incompleteMarkerIndex < 0)
                incompleteMarkerIndex = FindProtocolNamedFenceSentinelIndex(text, marker);
            text = StripJsonBlockAt(text, marker, incompleteMarkerIndex);
        }
        return text;
    }

    private static string StripLikelyUnmarkedStepResult(string text)
    {
        if (!StructuredJsonBlockParser.TryExtractUnlabeledJsonFenceObject<JsonElement>(text, out var extraction) ||
            extraction is null ||
            extraction.Payload.ValueKind != JsonValueKind.Object)
            return text;

        var payload = extraction.Payload;
        var distinctiveFields = new[]
        {
            "status", "completionKind", "groupId", "taskId", "revision", "commit", "deferredWork",
        };
        if (distinctiveFields.Any(field => !payload.TryGetProperty(field, out _)))
            return text;

        return extraction.VisibleText;
    }

    private static string StripInspectableJsonBlock(string text, string sentinel)
    {
        var sentinelIdx = FindInspectableSentinelIndex(text, sentinel);
        return StripJsonBlockAt(text, sentinel, sentinelIdx);
    }

    private static string StripTopLevelJsonBlock(string text, string sentinel)
    {
        var sentinelIdx = FindTopLevelSentinelIndex(text, sentinel);
        return StripJsonBlockAt(text, sentinel, sentinelIdx);
    }

    private static string StripJsonBlockAt(string text, string sentinel, int sentinelIdx)
    {
        if (sentinelIdx < 0)
            return text;

        var markerInsideFence = IsInsideMarkdownFence(text, sentinelIdx);

        // Hide an incomplete payload while it streams. Once the object closes, preserve any
        // accidental visible prose that follows it and consume an optional Markdown fence.
        var braceStart = text.IndexOf('{', sentinelIdx + sentinel.Length);
        if (braceStart < 0 || !TryFindBalancedJsonObjectEnd(text, braceStart, out var braceEnd))
            return StripTrailingOpeningFence(text[..sentinelIdx].TrimEnd(), markerInsideFence);

        var payloadEnd = braceEnd + 1;
        var cursor = payloadEnd;
        while (cursor < text.Length && text[cursor] is ' ' or '\t' or '\r' or '\n')
            cursor++;

        var betweenMarkerAndJson = text[(sentinelIdx + sentinel.Length)..braceStart];
        var hasOpeningFence = betweenMarkerAndJson
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)
            .Any(line => line.TrimStart().StartsWith("```", StringComparison.Ordinal));
        if ((hasOpeningFence || markerInsideFence) && cursor < text.Length &&
            text.AsSpan(cursor).StartsWith("```".AsSpan(), StringComparison.Ordinal))
        {
            var fenceLineEnd = text.IndexOf('\n', cursor);
            payloadEnd = fenceLineEnd < 0 ? text.Length : fenceLineEnd + 1;
        }

        var before = StripTrailingOpeningFence(text[..sentinelIdx].TrimEnd(), markerInsideFence);
        var after = text[payloadEnd..].TrimStart();
        if (before.Length == 0) return after;
        if (after.Length == 0) return before;
        return before + "\n\n" + after;
    }

    private static string StripTrailingOpeningFence(string text, bool markerInsideFence)
    {
        if (!markerInsideFence)
            return text;

        var openingFenceStart = text.LastIndexOf('\n');
        var openingFenceLine = openingFenceStart < 0 ? text : text[(openingFenceStart + 1)..];
        return openingFenceLine.TrimStart().StartsWith("```", StringComparison.Ordinal)
            ? openingFenceStart < 0 ? string.Empty : text[..openingFenceStart].TrimEnd()
            : text;
    }

    private static int FindInspectableSentinelIndex(string text, string sentinel)
    {
        var markerIndex = FindTopLevelSentinelIndex(text, sentinel);
        if (markerIndex >= 0)
            return markerIndex;

        markerIndex = FindProtocolNamedFenceSentinelIndex(text, sentinel);
        if (markerIndex >= 0)
            return markerIndex;

        // Protocol parsing accepts a marker anywhere outside code. Use the same boundary for
        // transcript sanitation and the inspectable JSON pill so accepted payloads never leak
        // merely because a model prefaced the marker with prose on the same line.
        return FindInlineSentinelOutsideCode(text, sentinel);
    }

    private static int FindProtocolNamedFenceSentinelIndex(string text, string sentinel)
    {
        var label = sentinel.Trim().TrimEnd(':');
        var openingFence = "```" + label;
        var offset = 0;

        while (offset < text.Length)
        {
            var lineEnd = text.IndexOf('\n', offset);
            if (lineEnd < 0)
                lineEnd = text.Length;

            var lineLength = lineEnd - offset;
            if (lineLength > 0 && text[offset + lineLength - 1] == '\r')
                lineLength--;

            var line = text.Substring(offset, lineLength);
            var leadingWhitespace = line.Length - line.TrimStart().Length;
            var trimmed = line[leadingWhitespace..];
            if (trimmed.StartsWith(openingFence, StringComparison.Ordinal) &&
                string.IsNullOrWhiteSpace(trimmed[openingFence.Length..]))
            {
                return offset + leadingWhitespace + 3;
            }

            offset = lineEnd == text.Length ? text.Length : lineEnd + 1;
        }

        return -1;
    }

    private static int FindInlineSentinelOutsideCode(string text, string sentinel)
    {
        var inFence = false;
        var offset = 0;

        while (offset < text.Length)
        {
            var lineEnd = text.IndexOf('\n', offset);
            if (lineEnd < 0)
                lineEnd = text.Length;

            var lineLength = lineEnd - offset;
            if (lineLength > 0 && text[offset + lineLength - 1] == '\r')
                lineLength--;

            var line = text.Substring(offset, lineLength);
            var trimmed = line.TrimStart();
            if (trimmed.StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
            }
            else if (!inFence)
            {
                var markerInLine = line.IndexOf(sentinel, StringComparison.Ordinal);
                if (markerInLine >= 0 && !IsInsideInlineCode(line, markerInLine))
                    return offset + markerInLine;
            }

            offset = lineEnd == text.Length ? text.Length : lineEnd + 1;
        }

        return -1;
    }

    private static bool IsInsideInlineCode(string line, int index)
    {
        var inCode = false;
        for (var cursor = 0; cursor < index; cursor++)
        {
            if (line[cursor] != '`')
                continue;

            var runLength = CountBacktickRun(line, cursor);
            if (runLength < 3)
                inCode = !inCode;
            cursor += runLength - 1;
        }

        return inCode;
    }

    private static bool TryFindBalancedJsonObjectEnd(string text, int braceStart, out int braceEnd)
        => TryFindBalancedJsonContainerEnd(text, braceStart, '{', '}', out braceEnd);

    private static bool TryFindBalancedJsonArrayEnd(string text, int bracketStart, out int bracketEnd)
        => TryFindBalancedJsonContainerEnd(text, bracketStart, '[', ']', out bracketEnd);

    private static bool TryFindBalancedJsonContainerEnd(
        string text,
        int containerStart,
        char open,
        char close,
        out int containerEnd)
    {
        var depth = 0;
        var inString = false;
        var escaped = false;
        for (var index = containerStart; index < text.Length; index++)
        {
            var ch = text[index];
            if (escaped) { escaped = false; continue; }
            if (ch == '\\' && inString) { escaped = true; continue; }
            if (ch == '"') { inString = !inString; continue; }
            if (inString) continue;
            if (ch == open) depth++;
            else if (ch == close && --depth == 0)
            {
                containerEnd = index;
                return true;
            }
        }

        containerEnd = -1;
        return false;
    }

    private static int FindCompleteHiddenJsonSentinelIndex(string text, string sentinel)
    {
        var searchStart = 0;
        while (searchStart < text.Length)
        {
            var markerIndex = text.IndexOf(sentinel, searchStart, StringComparison.Ordinal);
            if (markerIndex < 0)
                return -1;

            var lineStart = markerIndex == 0 ? 0 : text.LastIndexOf('\n', markerIndex - 1) + 1;
            var prefix = text[lineStart..markerIndex];
            var markerOwnsLine = string.IsNullOrWhiteSpace(prefix);
            if (markerOwnsLine)
            {
                var braceStart = text.IndexOf('{', markerIndex + sentinel.Length);
                if (braceStart >= 0 && TryFindBalancedJsonObjectEnd(text, braceStart, out _))
                    return markerIndex;
            }

            searchStart = markerIndex + sentinel.Length;
        }

        return -1;
    }

    private static int FindTopLevelSentinelIndex(string text, string sentinel)
    {
        var inFence = false;
        var offset  = 0;

        while (offset < text.Length)
        {
            var lineEnd = text.IndexOf('\n', offset);
            if (lineEnd < 0)
                lineEnd = text.Length;

            var lineLength = lineEnd - offset;
            if (lineLength > 0 && text[offset + lineLength - 1] == '\r')
                lineLength--;

            var line = text.Substring(offset, lineLength);
            var leadingWhitespace = line.Length - line.TrimStart().Length;
            var trimmed = line[leadingWhitespace..];

            if (trimmed.StartsWith("```", StringComparison.Ordinal))
                inFence = !inFence;
            else if (!inFence && trimmed.StartsWith(sentinel, StringComparison.Ordinal))
                return offset + leadingWhitespace;

            offset = lineEnd == text.Length ? text.Length : lineEnd + 1;
        }

        return -1;
    }

    private static bool IsInsideMarkdownFence(string text, int index)
    {
        var inFence = false;
        var offset = 0;
        while (offset < index)
        {
            var lineEnd = text.IndexOf('\n', offset);
            if (lineEnd < 0 || lineEnd > index)
                lineEnd = index;
            var line = text[offset..lineEnd].TrimStart();
            if (line.StartsWith("```", StringComparison.Ordinal))
                inFence = !inFence;
            offset = lineEnd < index ? lineEnd + 1 : index;
        }
        return inFence;
    }

    private static string StripAwaitInputSentinel(string text) =>
        text.Replace(PromptExecutionController.QueueAwaitInputSentinel, string.Empty,
                     StringComparison.Ordinal);

    private static string StripVerificationUnavailableSentinel(string text) =>
        PlanTaskVerificationRetryPolicy.IsUnavailableResult(text)
            ? string.Empty
            : text;

    private static string RemoveQuickReplySuffix(string text) =>
        QuickReplyOptionParser.TryExtract(text, out var body, out _) ? body : text;

    private static bool ShouldRepairFusedBoundary(string text, int punctuationIndex)
    {
        if (punctuationIndex <= 0 || punctuationIndex >= text.Length - 1)
            return false;

        var punctuation = text[punctuationIndex];
        var previous = text[punctuationIndex - 1];
        var next = text[punctuationIndex + 1];

        if (char.IsWhiteSpace(next))
            return false;

        if (!char.IsLetterOrDigit(previous) && previous is not ')' and not ']' and not '}' and not '"' and not '\'' and not '`')
            return false;

        if ((punctuation == '.' || punctuation == ':') &&
            (char.IsDigit(previous) || char.IsDigit(next)))
            return false;

        if (punctuation == '.' && (previous == '.' || next == '.'))
            return false;

        if (punctuation == ':' && (next == '/' || next == '\\'))
            return false;

        if (IsInsideUrlToken(text, punctuationIndex))
            return false;

        var nextLetter = FindNextBoundaryLetter(text, punctuationIndex + 1);
        if (nextLetter is null)
            return false;

        return char.IsUpper(nextLetter.Value);
    }

    private static bool IsInsideUrlToken(string text, int index)
    {
        var tokenStart = index;
        while (tokenStart > 0 && !char.IsWhiteSpace(text[tokenStart - 1]))
            tokenStart--;

        var tokenEnd = index + 1;
        while (tokenEnd < text.Length && !char.IsWhiteSpace(text[tokenEnd]))
            tokenEnd++;

        var token = text.AsSpan(tokenStart, tokenEnd - tokenStart);
        return token.Contains("://".AsSpan(), StringComparison.Ordinal);
    }

    private static char? FindNextBoundaryLetter(string text, int start)
    {
        for (var index = start; index < text.Length; index++)
        {
            var ch = text[index];
            if (ch is '*' or '_' or '~' or '`')
                continue;

            return char.IsLetter(ch) ? ch : null;
        }

        return null;
    }

    private static bool IsFusionPunctuation(char ch) =>
        ch is '.' or ':' or '!' or '?';

    private static int CountBacktickRun(string text, int start)
    {
        var index = start;
        while (index < text.Length && text[index] == '`')
            index++;

        return index - start;
    }

    private static bool IsFenceDelimiterAt(string text, int index)
    {
        var lineStart = text.LastIndexOf('\n', Math.Max(0, index - 1));
        lineStart = lineStart < 0 ? 0 : lineStart + 1;

        for (var cursor = lineStart; cursor < index; cursor++)
            if (!char.IsWhiteSpace(text[cursor]))
                return false;

        return true;
    }

    private static void AppendRange(ref StringBuilder? builder, string text, int start, int length)
    {
        if (builder is null)
            return;

        builder.Append(text, start, length);
    }

    private static int CountTrailingLineFeeds(StringBuilder builder)
    {
        var count = 0;
        for (var index = builder.Length - 1; index >= 0; index--)
        {
            var ch = builder[index];
            if (ch == '\n')
            {
                count++;
                continue;
            }

            if (ch == '\r')
                continue;

            break;
        }

        return count;
    }

    private static int FindSuffixPrefixOverlap(string left, string right)
    {
        var max = Math.Min(left.Length, right.Length);
        for (var length = max; length > 0; length--)
            if (left.AsSpan(left.Length - length, length)
                    .SequenceEqual(right.AsSpan(0, length)))
                return length;

        return 0;
    }
}
