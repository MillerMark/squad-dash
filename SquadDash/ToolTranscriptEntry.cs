using System;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media.Imaging;
using System.Collections.Generic;

namespace SquadDash;

internal sealed class TranscriptTurnView {
    public TranscriptTurnView(
        TranscriptThreadState ownerThread,
        string prompt,
        DateTimeOffset startedAt,
        Section narrativeSection,
        IReadOnlyList<Block> topLevelBlocks) {
        OwnerThread = ownerThread;
        Prompt = prompt;
        StartedAt = startedAt;
        NarrativeSection = narrativeSection;
        TopLevelBlocks = topLevelBlocks;
        ResponseTextBuilder = new StringBuilder();
        ThoughtEntries = new List<TranscriptThoughtEntry>();
        ThoughtBlocks = new List<TranscriptThoughtBlockView>();
        CommentaryEntries = new List<TranscriptCommentaryEntry>();
        ThinkingBlocks = new List<TranscriptThinkingBlockView>();
        ResponseEntries = new List<TranscriptResponseEntry>();
        ToolEntries = new List<ToolTranscriptEntry>();
        HostCommandEntries = new List<HostCommandTranscriptEntry>();
        HostNotices = new List<TranscriptHostNoticeEntry>();
        AgentReports = new List<AgentReportInfo>();
        NextNarrativeSequence = 1;
        PlanId = ownerThread.PlanId;
        PlanWorkItemKind = ownerThread.PlanWorkItemKind;
        PlanWorkItemId = ownerThread.PlanWorkItemId;
    }

    public TranscriptThreadState OwnerThread { get; }
    public Guid CompletionId { get; init; } = Guid.NewGuid();
    public TranscriptTurnRecord? PersistedRecord { get; set; }
    public SquadWorkspaceOpeningService.HistoricalResponse? HistoricalResponse { get; set; }
    public string Prompt { get; }
    public bool IsSystemInjected { get; set; }
    public bool SuppressTranscript { get; set; }
    public DateTimeOffset StartedAt { get; }
    public string? PlanId { get; }
    public string? PlanWorkItemKind { get; }
    public string? PlanWorkItemId { get; }
    public Section NarrativeSection { get; }
    public IReadOnlyList<Block> TopLevelBlocks { get; }
    public StringBuilder ResponseTextBuilder { get; }
    public List<TranscriptThoughtEntry> ThoughtEntries { get; }
    public List<TranscriptThoughtBlockView> ThoughtBlocks { get; }
    public List<TranscriptCommentaryEntry> CommentaryEntries { get; }
    public List<TranscriptThinkingBlockView> ThinkingBlocks { get; }
    public List<TranscriptResponseEntry> ResponseEntries { get; }
    public List<ToolTranscriptEntry> ToolEntries { get; }
    public List<HostCommandTranscriptEntry> HostCommandEntries { get; }
    public List<TranscriptHostNoticeEntry> HostNotices { get; }
    public List<AgentReportInfo> AgentReports { get; }
    public int NextNarrativeSequence { get; set; }
    public TranscriptThoughtEntry? ActiveThoughtEntry { get; set; }
    public TranscriptCommentaryEntry? ActiveCommentaryEntry { get; set; }
}

internal sealed record TranscriptHostNoticeEntry(
    int Sequence,
    string Text,
    DateTimeOffset OccurredAt) : ICopyable
{
    public string GetCopyText()
    {
        if (SteeringTranscriptEntryFactory.TryDecodeHostNotice(Text, out var providerPrompt, out var isSystem))
        {
            var display = SteeringTranscriptEntryFactory.ParsePersistedPrompt(providerPrompt);
            var attachmentSummary = display.AttachmentCount switch
            {
                0 => string.Empty,
                1 => "\n📎 1 attachment",
                _ => $"\n📎 {display.AttachmentCount} attachments",
            };
            var marker = isSystem
                ? SteeringTranscriptEntryFactory.SystemMarkerText
                : SteeringTranscriptEntryFactory.MarkerText;
            return $"{marker}: {display.Prompt}{attachmentSummary}";
        }

        return $"[SquadDash] {Text}";
    }
}

internal sealed class TranscriptThinkingBlockView : ICopyable {
    public TranscriptThinkingBlockView(
        TranscriptTurnView turn,
        int sequence,
        TextBlock headerTextBlock,
        Expander expander,
        StackPanel contentPanel) {
        Turn = turn;
        Sequence = sequence;
        HeaderTextBlock = headerTextBlock;
        Expander = expander;
        ContentPanel = contentPanel;
        ToolEntries = new List<ToolTranscriptEntry>();
    }

    public TranscriptTurnView Turn { get; }
    public int Sequence { get; }
    public TextBlock HeaderTextBlock { get; }
    public Expander Expander { get; }
    public StackPanel ContentPanel { get; }
    public List<ToolTranscriptEntry> ToolEntries { get; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? LastUpdatedAt { get; set; }
    public bool UserPinnedOpen { get; set; }

    internal bool ShouldCollapse() => !UserPinnedOpen;

    public string GetCopyText() {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("[Tooling...]");
        foreach (var entry in ToolEntries.OrderBy(e => e.StartedAt)) {
            var line = entry.GetCopyText();
            if (!string.IsNullOrWhiteSpace(line))
                sb.AppendLine("  " + line);
        }
        return sb.ToString().TrimEnd();
    }
}

internal sealed class TranscriptThoughtBlockView : ICopyable {
    public TranscriptThoughtBlockView(
        TranscriptTurnView turn,
        int sequence,
        TextBlock headerTextBlock,
        Expander expander,
        StackPanel contentPanel) {
        Turn = turn;
        Sequence = sequence;
        HeaderTextBlock = headerTextBlock;
        Expander = expander;
        ContentPanel = contentPanel;
        ThoughtEntries = new List<TranscriptThoughtEntry>();
    }

    public TranscriptTurnView Turn { get; }
    public int Sequence { get; }
    public TextBlock HeaderTextBlock { get; }
    public Expander Expander { get; }
    public StackPanel ContentPanel { get; }
    public List<TranscriptThoughtEntry> ThoughtEntries { get; }
    public DateTimeOffset StartedAt { get; set; }
    public DateTimeOffset? LastUpdatedAt { get; set; }
    public bool UserPinnedOpen { get; set; }

    internal bool ShouldCollapse() => !UserPinnedOpen;

    public string GetCopyText() {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("[Thinking...]");
        foreach (var entry in ThoughtEntries) {
            var text = entry.RawTextBuilder.ToString().Trim();
            if (!string.IsNullOrWhiteSpace(text))
                sb.AppendLine($"  {entry.Speaker}: {text}");
        }
        return sb.ToString().TrimEnd();
    }
}

internal sealed class TranscriptCommentaryEntry : ICopyable {
    public TranscriptCommentaryEntry(
        TranscriptTurnView turn,
        int sequence,
        string? messageId,
        string speaker,
        Paragraph paragraph) {
        Turn = turn;
        Sequence = sequence;
        MessageId = messageId;
        Speaker = speaker;
        Paragraph = paragraph;
        RawTextBuilder = new StringBuilder();
    }

    public TranscriptTurnView Turn { get; }
    public int Sequence { get; }
    public string? MessageId { get; }
    public string Speaker { get; }
    public Paragraph Paragraph { get; }
    public StringBuilder RawTextBuilder { get; }

    public string GetCopyText() => RawTextBuilder.ToString().TrimEnd();
}

internal sealed class TranscriptThoughtEntry {
    public TranscriptThoughtEntry(
        TranscriptTurnView turn,
        int sequence,
        string speaker,
        TextBlock textBlock) {
        Turn = turn;
        Sequence = sequence;
        Speaker = speaker;
        TextBlock = textBlock;
        RawTextBuilder = new StringBuilder();
    }

    public TranscriptTurnView Turn { get; }
    public int Sequence { get; }
    public string Speaker { get; }
    public TextBlock TextBlock { get; }
    public StringBuilder RawTextBuilder { get; }
}

internal sealed class TranscriptResponseEntry {
    public TranscriptResponseEntry(
        TranscriptTurnView turn,
        int sequence,
        Section section,
        bool allowQuickReplies = true) {
        Turn = turn;
        Sequence = sequence;
        Section = section;
        TranscriptAttachmentSourceFactory.SetRole(section, "assistant");
        AllowQuickReplies = allowQuickReplies;
        RawTextBuilder = new StringBuilder();
    }

    public TranscriptTurnView Turn { get; }
    public int Sequence { get; }
    public Section Section { get; }
    public bool AllowQuickReplies { get; set; }
    public StringBuilder RawTextBuilder { get; }
    public bool HasPendingRender { get; set; }
    public DateTimeOffset? LastRenderedAt { get; set; }
    public string? InboxMessageId { get; set; }
    public IReadOnlyList<TranscriptProtocolJsonBlock>? ProtocolJsonBlocks { get; set; }
}

internal sealed class ToolTranscriptEntry : ICopyable {
    public ToolTranscriptEntry(
        string toolCallId,
        TranscriptTurnView turn,
        TranscriptThinkingBlockView thinkingBlock,
        ToolTranscriptDescriptor descriptor,
        string? argsJson,
        DateTimeOffset startedAt,
        Expander expander,
        TextBlock iconTextBlock,
        Image emojiImage,
        TextBlock messageTextBlock,
        TextBox detailTextBox,
        Button transcriptButton) {
        ToolCallId = toolCallId;
        Turn = turn;
        ThinkingBlock = thinkingBlock;
        Descriptor = descriptor;
        ArgsJson = argsJson;
        StartedAt = startedAt;
        Expander = expander;
        IconTextBlock = iconTextBlock;
        EmojiImage = emojiImage;
        MessageTextBlock = messageTextBlock;
        DetailTextBox = detailTextBox;
        TranscriptButton = transcriptButton;
    }

    public string ToolCallId { get; }
    public TranscriptTurnView Turn { get; }
    public TranscriptThinkingBlockView ThinkingBlock { get; }
    public ToolTranscriptDescriptor Descriptor { get; }
    public string? ArgsJson { get; }
    public DateTimeOffset StartedAt { get; }
    public DateTimeOffset? FinishedAt { get; set; }
    public string? ProgressText { get; set; }
    public string? OutputText { get; set; }
    public string? DetailContent { get; set; }
    public IReadOnlyList<CapturedFileEdit>? CapturedEdits { get; set; }
    public bool IsSimulatedEdit { get; set; }
    public bool IsCompleted { get; set; }
    public bool Success { get; set; }
    public int PollCount { get; set; } = 0;
    public string? TranscriptThreadId { get; set; }
    public Expander Expander { get; }
    public TextBlock IconTextBlock { get; }
    public Image EmojiImage { get; }
    public TextBlock MessageTextBlock { get; }
    public TextBox DetailTextBox { get; }
    public Button TranscriptButton { get; }

    public string GetCopyText() {
        var icon    = IconTextBlock.Text?.Trim() ?? string.Empty;
        var emoji   = ToolTranscriptFormatter.GetToolEmoji(Descriptor).Trim();
        var message = TranscriptCopyService.ExtractInlineText(MessageTextBlock.Inlines).Trim();
        return string.Join(" ", new[] { icon, emoji, message }.Where(p => !string.IsNullOrWhiteSpace(p)));
    }
}

/// <summary>Records a host command invocation for transcript display.</summary>
internal sealed class HostCommandTranscriptEntry {
    public HostCommandTranscriptEntry(
        TranscriptTurnView turn,
        HostCommandInvocation invocation,
        HostCommandDescriptor descriptor,
        HostCommandResult result,
        DateTimeOffset executedAt) {
        Turn = turn;
        Invocation = invocation;
        Descriptor = descriptor;
        Result = result;
        ExecutedAt = executedAt;
    }

    public TranscriptTurnView Turn { get; }
    public HostCommandInvocation Invocation { get; }
    public HostCommandDescriptor Descriptor { get; }
    public HostCommandResult Result { get; }
    public DateTimeOffset ExecutedAt { get; }
}
