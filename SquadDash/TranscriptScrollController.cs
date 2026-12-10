using System;
using System.Diagnostics;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media.Animation;
using System.Windows.Threading;

namespace SquadDash;

/// <summary>
/// Centralizes all auto-scroll logic for <c>OutputTextBox</c> (the transcript RichTextBox).
///
/// <para>
/// <b>Motivation.</b> Before this class, scroll requests were scattered across six call
/// sites — <c>AppendLine</c>, <c>AppendText</c>, <c>AppendThinkingText</c>,
/// <c>ScrollTranscriptThread</c>, <c>ScrollToPromptParagraph</c>, and the
/// <c>scrollOutputToEnd</c> delegate passed to <c>TranscriptConversationManager</c>.
/// Each site called <c>Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =&gt; ScrollToEnd())</c>
/// independently, producing hundreds of stacked dispatcher items per streaming turn.
/// Because those items execute after the layout pass, several could fire against intermediate
/// layout states (e.g., before newly added blocks are measured), causing the scroll thumb to
/// jump to unexpected positions.
/// </para>
///
/// <para>
/// <b>Design contract.</b>
/// <list type="bullet">
///   <item>Exactly one <c>Dispatcher.BeginInvoke</c> is ever queued at a time
///         (<see cref="_pendingScrollRequest"/> debounce flag).</item>
///   <item>Auto-scroll is suppressed while the user has scrolled away from the bottom
///         (<see cref="IsUserScrolledAway"/> gate).</item>
///   <item>Auto-scroll silently resumes the moment the user scrolls back within
///         <see cref="NearBottomThreshold"/> pixels of the bottom — no "Jump to bottom"
///         button is shown. The transcript is a continuous stream, not a chat log of
///         discrete messages, so a button would be visual noise. Silent resume (matching
///         the behaviour of VS Code's terminal and most log viewers) is the right call here.
///   </item>
///   <item>Programmatic scrolls (initiated by this class itself) are bracketed with
///         <see cref="_isProgrammaticScroll"/> so the <c>ScrollChanged</c> handler does
///         not misclassify them as user interaction.</item>
/// </list>
/// </para>
///
/// <para>
/// <b>Threading.</b> All methods must be called on the UI thread. The class holds no
/// cross-thread state.
/// </para>
/// </summary>
internal sealed class TranscriptScrollController
{
    // -------------------------------------------------------------------------
    // Constants
    // -------------------------------------------------------------------------

    /// <summary>
    /// Distance from the bottom (in device-independent pixels) within which the viewport
    /// is considered "at the bottom" for auto-scroll purposes.
    /// </summary>
    private const double NearBottomThreshold = 50.0;

    /// <summary>
    /// Seconds of scroll inactivity after which the floating scroll-to-bottom button
    /// auto-hides itself.
    /// </summary>
    private const double ScrollButtonAutoHideSeconds = 10.0;

    // -------------------------------------------------------------------------
    // Fields
    // -------------------------------------------------------------------------

    private readonly RichTextBox _outputTextBox;
    private readonly Dispatcher _dispatcher;
    private readonly TranscriptInactiveSelectionAdorner _inactiveSelectionAdorner;

    /// <summary>
    /// The inner <see cref="ScrollViewer"/> obtained from the
    /// <c>PART_ContentHost</c> template part of <see cref="_outputTextBox"/>.
    /// Null until the first time the template is applied (<see cref="OnOutputTextBoxLoaded"/>).
    /// </summary>
    private ScrollViewer? _sv;

    /// <summary>
    /// True while a <see cref="Dispatcher.BeginInvoke"/> scroll-to-end call is already
    /// queued. Set to <c>true</c> when a request is enqueued, cleared to <c>false</c>
    /// when the queued lambda executes. Prevents multiple concurrent dispatcher items.
    /// </summary>
    private bool _pendingScrollRequest;
    private long _pendingScrollQueuedAt;

    /// <summary>
    /// True when this class itself initiated a programmatic scroll, so that the
    /// <see cref="OnScrollChanged"/> handler does not interpret the resulting
    /// <c>ScrollChanged</c> event as user interaction.
    /// </summary>
    private bool _isProgrammaticScroll;

    /// <summary>
    /// True while a UI operation outside the transcript is allowed to trigger a delayed
    /// layout pass, but must not move the transcript viewport. WPF can report the final
    /// offset correction from such a pass as a standalone <c>ScrollChanged</c> event with
    /// <c>ExtentHeightChange == 0</c>, making it otherwise indistinguishable from a real
    /// scroll gesture.
    /// </summary>
    private bool _isPreservingViewportThroughLayout;
    private bool _isPreservingViewportThroughMaterialization;

    /// <summary>
    /// Identifies the newest pending viewport-preservation request. A superseded dispatcher
    /// callback must not restore an older captured offset or clear the newer request's guard.
    /// </summary>
    private long _viewportPreservationVersion;
    private long _materializationViewportPreservationVersion;
    private readonly DispatcherTimer _materializationViewportSettleTimer;
    private Action? _pendingMaterializationViewportSettle;
    private long _pendingMaterializationViewportSettleVersion;

    /// <summary>
    /// True while the initial transcript history is being loaded from disk into the
    /// <see cref="FlowDocument"/>. When set, <see cref="RequestScrollToEnd"/> and the
    /// extent-grow re-anchor inside <see cref="OnScrollChanged"/> are suppressed so that
    /// O(N) per-turn scroll operations do not fight layout during the load loop.
    /// Cleared by <see cref="EndLoad"/>, which issues exactly one
    /// <see cref="RequestScrollToEnd"/> after all turns have been appended.
    /// </summary>
    private bool _isLoadingTranscript;

    /// <summary>
    /// Optional reference to the floating "scroll to bottom" button overlaid on the
    /// transcript. Set by <see cref="SetScrollToBottomButton"/> after the XAML visual
    /// tree is constructed. Null until wired; all button show/hide calls are silent no-ops
    /// while null.
    /// </summary>
    private Button? _scrollToBottomButton;

    /// <summary>
    /// Fires <see cref="ScrollButtonAutoHideSeconds"/> after the last call to
    /// <see cref="ShowScrollButton"/> to auto-hide the floating button during periods
    /// of user inactivity.
    /// </summary>
    private readonly DispatcherTimer _autoHideTimer;

    /// <summary>
    /// The last distance-from-bottom recorded during a genuine user scroll gesture.
    /// Persists across WPF FlowDocument shrink/re-expand cycles so that
    /// <see cref="OnScrollChanged"/> can restore the viewport to the user's chosen
    /// reading position after the content returns to its original size.
    /// Negative means "not yet recorded" (e.g. user has never scrolled away).
    /// </summary>
    private double _savedDistanceFromBottom = -1;

    /// <summary>
    /// True after a locked viewport has gone through an extent shrink. The next
    /// extent grow should restore the saved reading position. Plain bottom-appends
    /// should not trigger this, otherwise the viewport drifts downward while new
    /// content arrives below the user's current view.
    /// </summary>
    private bool _pendingLockedViewportReanchor;

    /// <summary>
    /// The <c>VerticalOffset</c> captured at the moment the extent shrank while
    /// <see cref="IsUserScrolledAway"/> was <c>true</c>. WPF clamps
    /// <c>VerticalOffset</c> to the temporarily-reduced <c>ScrollableHeight</c>
    /// during the shrink, so we save the pre-shrink absolute offset here and
    /// restore it on the subsequent grow rather than recomputing from
    /// <see cref="_savedDistanceFromBottom"/>, which may have been set long before
    /// the shrink and would not account for streaming content added in between.
    /// </summary>
    private double _savedOffsetBeforeShrink = -1;

    /// <summary>
    /// Counts genuine user-scroll events that passed all gates in
    /// <see cref="OnScrollChanged"/>. Used to log the first few scroll events to
    /// the persistent file log for diagnosing scroll-button issues on remote/VM
    /// sessions where the live trace window may not be available.
    /// </summary>
    private int _scrollEventCount;

    /// <summary>
    /// Counts <see cref="OnScrollChanged"/> calls blocked by Gate 2
    /// (<c>ExtentHeightChange != 0</c>). Logged every 20th block to the
    /// file log so we can detect if content-change events are swallowing user scrolls.
    /// </summary>
    private int _gate2BlockCount;

    /// <summary>
    /// Set by <see cref="ForceScrollToBottom"/> so that <see cref="ExecutePendingScrollToEnd"/>
    /// bypasses the <see cref="IsUserScrolledAway"/> guard. Needed because WPF layout events
    /// that fire between <see cref="ForceScrollToBottom"/> and the deferred
    /// <see cref="ExecutePendingScrollToEnd"/> callback can re-set <see cref="IsUserScrolledAway"/>
    /// to <c>true</c> (e.g. content-growth or clamp events that pass all three gates), which
    /// would cause the prompt-submission scroll to be silently skipped.
    /// </summary>
    private bool _forceScrollPending;

    /// <summary>
    /// True while a near-top virtual-prepend request has been queued but not yet
    /// delivered. Scroll and layout can fire many near-top events in one gesture;
    /// coalescing keeps the expensive FlowDocument prepend out of that burst.
    /// </summary>
    private bool _prependRequestQueued;
    private bool _viewportMaterializationQueued;
    private double _pendingViewportMaterializationDirection;
    private bool _pendingViewportMaterializationAtTop;

    // -------------------------------------------------------------------------
    // Constructor
    // -------------------------------------------------------------------------

    /// <summary>
    /// Initialises the controller and wires scroll-event handlers.
    /// </summary>
    /// <param name="outputTextBox">
    /// The transcript <see cref="RichTextBox"/>. Must not be null.
    /// The controller subscribes to <c>outputTextBox.Loaded</c> to obtain the inner
    /// <see cref="ScrollViewer"/> after the control template is applied, and then
    /// subscribes to <c>ScrollViewer.ScrollChanged</c> to detect user interaction.
    /// </param>
    /// <param name="dispatcher">
    /// The UI dispatcher used to post deferred scroll operations. Typically
    /// <c>Application.Current.Dispatcher</c> or the window's <c>Dispatcher</c>.
    /// </param>
    public TranscriptScrollController(RichTextBox outputTextBox, Dispatcher dispatcher)
    {
        _outputTextBox = outputTextBox ?? throw new ArgumentNullException(nameof(outputTextBox));
        _dispatcher = dispatcher ?? throw new ArgumentNullException(nameof(dispatcher));
        _inactiveSelectionAdorner = TranscriptInactiveSelectionAdorner.Attach(_outputTextBox);

        _autoHideTimer = new DispatcherTimer(DispatcherPriority.Normal, _dispatcher)
        {
            Interval = TimeSpan.FromSeconds(ScrollButtonAutoHideSeconds),
        };
        _autoHideTimer.Tick += OnAutoHideTimerTick;

        _materializationViewportSettleTimer = new DispatcherTimer(
            DispatcherPriority.ContextIdle,
            _dispatcher)
        {
            // FlowDocument can emit a standalone offset correction well after the
            // synchronous UpdateLayout call. Keep classification suppressed through
            // that tail; real input cancels this timer immediately.
            Interval = TimeSpan.FromMilliseconds(350),
        };
        _materializationViewportSettleTimer.Tick += (_, _) =>
        {
            _materializationViewportSettleTimer.Stop();
            var version = _pendingMaterializationViewportSettleVersion;
            var settle = _pendingMaterializationViewportSettle;
            _pendingMaterializationViewportSettle = null;
            if (_materializationViewportPreservationVersion != version)
                return;
            try
            {
                settle?.Invoke();
            }
            finally
            {
                if (_materializationViewportPreservationVersion == version)
                    _isPreservingViewportThroughMaterialization = false;
            }
        };

        // Subscribe to Loaded persistently (not one-shot). WPF re-fires Loaded each time
        // the control's template is re-applied (e.g. after an RDP session reconnect that
        // causes the visual tree to be rebuilt). That gives us a new PART_ContentHost
        // ScrollViewer we must re-subscribe to, or all subsequent scroll events are lost.
        _outputTextBox.Loaded += OnOutputTextBoxLoaded;
        _outputTextBox.PreviewMouseWheel += OnOutputTextBoxPreviewMouseWheel;
        _outputTextBox.PreviewKeyDown += OnOutputTextBoxPreviewKeyDown;

        // If the control is already in the visual tree, wire immediately so we don't
        // wait for the next Loaded event.
        if (_outputTextBox.IsLoaded)
            WireScrollViewer();
    }

    // -------------------------------------------------------------------------
    // Public state
    // -------------------------------------------------------------------------

    /// <summary>
    /// Gets a value indicating whether the user has manually scrolled away from the
    /// bottom of the transcript.
    /// When <c>true</c>, <see cref="RequestScrollToEnd"/> is a no-op so that the
    /// user's reading position is not disturbed by incoming streamed content.
    /// Automatically reverts to <c>false</c> when the viewport is scrolled back
    /// within <see cref="NearBottomThreshold"/> pixels of the bottom.
    /// </summary>
    public bool IsUserScrolledAway { get; private set; }

    /// <summary>
    /// Optional sink for scroll-event trace entries.  Assign a <see cref="ILiveTraceTarget"/>
    /// (typically the <c>TraceWindow</c>) to start capturing events; set back to
    /// <c>null</c> (or let the window's <c>Closed</c> handler do it) to stop.
    /// All <see cref="ScrollTrace"/> calls are zero-overhead no-ops while this is null.
    /// </summary>
    public ILiveTraceTarget? TraceTarget { get; set; }

    /// <summary>
    /// Gets a value indicating whether the initial transcript-history load is in progress.
    /// While <c>true</c>, <see cref="RequestScrollToEnd"/> and the extent-grow re-anchor
    /// inside <c>OnScrollChanged</c> are no-ops. Call <see cref="BeginLoad"/> before
    /// starting a history load and <see cref="EndLoad"/> after the last turn has been
    /// appended.
    /// </summary>
    public bool IsLoadingTranscript => _isLoadingTranscript;

    // -------------------------------------------------------------------------
    // Public API — load suppression
    // -------------------------------------------------------------------------

    /// <summary>
    /// Marks the start of an initial transcript-history load. Suppresses per-turn scroll
    /// operations until <see cref="EndLoad"/> is called.
    /// </summary>
    /// <remarks>
    /// Resets <see cref="IsUserScrolledAway"/> and the pending-scroll debounce flag so
    /// the controller starts the load from a clean state.
    /// </remarks>
    public void BeginLoad()
    {
        _isLoadingTranscript = true;
        IsUserScrolledAway   = false;
        _pendingScrollRequest = false;
        _pendingLockedViewportReanchor = false;
        ScrollTrace("LOAD BEGIN", "transcript history load started — per-turn scroll suppressed");
    }

    /// <summary>
    /// Marks the end of an initial transcript-history load. Clears the suppression flag
    /// and issues exactly one <see cref="RequestScrollToEnd"/> so the user lands at the
    /// bottom after all turns have been rendered.
    /// </summary>
    public void EndLoad()
    {
        _isLoadingTranscript  = false;
        IsUserScrolledAway    = false;
        _pendingScrollRequest = false;
        _pendingLockedViewportReanchor = false;
        ScrollTrace("LOAD END", "transcript history load complete — scrolling to bottom once");
        RequestScrollToEnd();
    }

    // -------------------------------------------------------------------------
    // Public API — called from MainWindow
    // -------------------------------------------------------------------------

    /// <summary>
    /// Requests a scroll to the end of the transcript, if the user has not scrolled away.
    ///
    /// <para>
    /// <b>Replaces all former <c>ScrollToEndIfAtBottom(thread)</c> call sites</b> in
    /// <c>AppendLine</c> (×2), <c>AppendText</c>, <c>AppendThinkingText</c>,
    /// and the <c>scrollOutputToEnd</c> delegate passed to
    /// <c>TranscriptConversationManager</c>.
    /// </para>
    ///
    /// <para>
    /// Only one <see cref="Dispatcher.BeginInvoke"/> item is ever pending at a time.
    /// Subsequent calls while a request is already queued are silently dropped — the
    /// queued item will do the right thing once layout settles.
    /// </para>
    /// </summary>
    public void RequestScrollToEnd()
        => RequestScrollToEnd(DispatcherPriority.ContextIdle);

    private void RequestScrollToEnd(DispatcherPriority priority)
    {
        if (IsUserScrolledAway)
        {
            ScrollTrace("SKIPPED", "IsUserScrolledAway=true");
            return;
        }

        if (_isLoadingTranscript)
        {
            ScrollTrace("SKIPPED", "IsLoadingTranscript=true — load in progress");
            return;
        }

        if (_pendingScrollRequest)
            return;

        _pendingScrollQueuedAt = Stopwatch.GetTimestamp();
        ScrollTrace("SCROLL → END", "auto-scroll to bottom");
        _pendingScrollRequest = true;
        _dispatcher.BeginInvoke(priority, ExecutePendingScrollToEnd);
    }

    /// <summary>
    /// Called from <c>SelectTranscriptThread</c> (line ~2837 in MainWindow.xaml.cs)
    /// immediately after <c>OutputTextBox.Document</c> is replaced with the new
    /// thread's document.
    ///
    /// <para>
    /// Switching threads always resets <see cref="IsUserScrolledAway"/> to
    /// <c>false</c> — the user explicitly chose to view this thread, so auto-scroll
    /// should be live from the start.
    /// </para>
    ///
    /// <para>
    /// <b>Replaces the <c>ScrollTranscriptThread</c> call</b> at the end of
    /// <c>SelectTranscriptThread</c>.
    /// </para>
    /// </summary>
    /// <param name="scrollToStart">
    /// When <c>true</c>, scroll to the top of the document (used when navigating to
    /// a thread for the first time to show the beginning of the transcript).
    /// When <c>false</c>, scroll to the end (resume live tail).
    /// </param>
    public void OnThreadSelected(bool scrollToStart, bool scrollToEnd = true)
    {
        CancelPendingViewportPreservation("thread selection");
        ScrollTrace("THREAD SWITCH", $"scrollToStart={scrollToStart} scrollToEnd={scrollToEnd} → IsUserScrolledAway reset to false");

        // Thread switch always re-enables auto-scroll regardless of previous state.
        IsUserScrolledAway = false;
        _pendingScrollRequest = false;
        _pendingLockedViewportReanchor = false;
        _forceScrollPending = false;

        // Hide the button immediately — no fade; the transcript content is changing
        // entirely so the old scroll position is irrelevant.
        HideScrollButton(immediate: true);

        if (scrollToStart)
        {
            _dispatcher.BeginInvoke(DispatcherPriority.Loaded, ExecuteScrollToStart);
        }
        else if (!scrollToEnd)
        {
            ScrollTrace("THREAD SWITCH", "preserving viewport; no queued ScrollToEnd/UpdateLayout");
        }
        else
        {
            // Unconditional scroll to end on explicit thread selection — bypass the
            // IsUserScrolledAway guard by going directly through RequestScrollToEnd
            // (which is now false) rather than calling the private executor.
            RequestScrollToEnd();
        }
    }

    /// <summary>
    /// Scrolls the viewport to the specified absolute vertical offset, or to the end
    /// if there is not enough content below <paramref name="targetOffset"/> to fill
    /// the viewport.
    ///
    /// <para>
    /// <b>Replaces the body of <c>ScrollToPromptParagraph</c></b> (lines ~4182–4197).
    /// The caller is responsible for computing <paramref name="targetOffset"/> from the
    /// paragraph's <c>ContentStart.GetCharacterRect()</c> + <c>sv.VerticalOffset</c>
    /// exactly as before; this method takes over the actual scroll operation so that
    /// <see cref="_isProgrammaticScroll"/> is set correctly and the
    /// <see cref="IsUserScrolledAway"/> flag is respected / updated.
    /// </para>
    ///
    /// <para>
    /// This method always executes the scroll regardless of
    /// <see cref="IsUserScrolledAway"/> — prompt navigation is an explicit user
    /// action and should never be blocked. It also clears
    /// <see cref="IsUserScrolledAway"/> because the prompt-nav buttons position the
    /// user intentionally above the bottom.
    /// </para>
    /// </summary>
    /// <param name="targetOffset">
    /// The desired <c>VerticalOffset</c> to scroll to. Typically computed as
    /// <c>sv.VerticalOffset + paragraph.ContentStart.GetCharacterRect(...).Top</c>.
    /// </param>
    public void ScrollToOffset(double targetOffset)
    {
        CancelPendingViewportPreservation("prompt navigation");
        var sv = EnsureScrollViewer();
        if (sv is null)
            return;

        // Prompt-nav positions the user above the bottom; that is intentional, so
        // suppress auto-scroll until the user explicitly returns to the bottom.
        IsUserScrolledAway = true;

        _isProgrammaticScroll = true;
        try
        {
            // Clamp to the scrollable range so the last prompt scrolls as close to
            // the viewport top as the content allows (rather than jumping to the end).
            var clampedOffset = Math.Min(targetOffset, sv.ScrollableHeight);
            sv.ScrollToVerticalOffset(clampedOffset);

            // If we ended up at the very bottom, re-enable auto-scroll.
            if (clampedOffset >= sv.ScrollableHeight)
            {
                IsUserScrolledAway = false;
                _savedDistanceFromBottom = -1;
                _savedOffsetBeforeShrink = -1;
            }
            else
            {
                // Update the saved reading position to this new programmatic location.
                // Without this, a subsequent shrink/re-expand cycle would use a stale
                // _savedDistanceFromBottom (captured from an earlier manual scroll) and
                // re-anchor to the wrong offset.
                _savedDistanceFromBottom = sv.ScrollableHeight - clampedOffset;
                _savedOffsetBeforeShrink = clampedOffset;
            }
        }
        finally
        {
            _isProgrammaticScroll = false;
        }
    }

    /// <summary>
    /// Restores a viewport anchor after a layout-only reflow, such as splitting the
    /// transcript area into multiple columns. Unlike prompt navigation, this preserves
    /// the user's reading lock state based on the restored distance from the bottom.
    /// </summary>
    public void RestoreViewportAnchorOffset(double targetOffset)
    {
        var sv = EnsureScrollViewer();
        if (sv is null)
            return;

        _pendingScrollRequest = false;
        _pendingLockedViewportReanchor = false;

        _isProgrammaticScroll = true;
        try
        {
            var clampedOffset = Math.Clamp(targetOffset, 0, sv.ScrollableHeight);
            sv.ScrollToVerticalOffset(clampedOffset);

            var distanceFromBottom = sv.ScrollableHeight - clampedOffset;
            IsUserScrolledAway = distanceFromBottom > NearBottomThreshold;
            if (IsUserScrolledAway)
            {
                _savedDistanceFromBottom = distanceFromBottom;
                _savedOffsetBeforeShrink = clampedOffset;
                ShowScrollButton();
            }
            else
            {
                _savedDistanceFromBottom = -1;
                _savedOffsetBeforeShrink = -1;
                HideScrollButton(immediate: true);
            }
        }
        finally
        {
            _isProgrammaticScroll = false;
        }
    }

    // -------------------------------------------------------------------------
    // Public API — scroll-to-bottom button
    // -------------------------------------------------------------------------

    /// <summary>
    /// Wires the floating scroll-to-bottom button overlay to this controller.
    /// Call once from <c>MainWindow</c> after <c>InitializeComponent()</c>, passing
    /// the named XAML button. Thereafter the controller owns show/hide/animation for
    /// that element; <c>MainWindow</c> only needs to forward click and transcript
    /// mouse-down events.
    /// </summary>
    public void SetScrollToBottomButton(Button button)
    {
        _scrollToBottomButton = button;
    }

    /// <summary>
    /// Scrolls immediately to the bottom, resumes auto-scroll, and hides the button.
    /// Call from the button's <c>Click</c> handler in <c>MainWindow</c>.
    /// </summary>
    public void ScrollToBottom()
    {
        CancelPendingViewportPreservation("scroll-to-bottom");
        var executeSw = Stopwatch.StartNew();
        IsUserScrolledAway = false;
        _pendingScrollRequest = false;
        _pendingLockedViewportReanchor = false;
        _savedDistanceFromBottom = -1;
        _savedOffsetBeforeShrink = -1;
        HideScrollButton(immediate: true);

        var sv = EnsureScrollViewer();
        if (sv is null)
            return;

        var updateSw = Stopwatch.StartNew();
        sv.UpdateLayout();
        updateSw.Stop();

        var scrollSw = Stopwatch.StartNew();
        _isProgrammaticScroll = true;
        try
        {
            sv.ScrollToVerticalOffset(sv.ScrollableHeight);
        }
        finally
        {
            _isProgrammaticScroll = false;
        }
        scrollSw.Stop();
        executeSw.Stop();

        if (executeSw.ElapsedMilliseconds >= 20 || updateSw.ElapsedMilliseconds >= 20)
        {
            var message =
                $"SCROLL_TO_BOTTOM_CLICK updateLayout={updateSw.ElapsedMilliseconds}ms " +
                $"scroll={scrollSw.ElapsedMilliseconds}ms total={executeSw.ElapsedMilliseconds}ms " +
                $"extent={sv.ExtentHeight:0.#} viewport={sv.ViewportHeight:0.#} scrollable={sv.ScrollableHeight:0.#}";
            SquadDashTrace.Write(TraceCategory.Performance, message);
            ScrollTrace("SCROLL → END CLICK", message);
        }
    }

    /// <summary>
    /// Forces an unconditional scroll to the end of the transcript, overriding
    /// <see cref="IsUserScrolledAway"/>.  Use when a user-initiated event (e.g.
    /// prompt submission) must always bring the new content into view regardless
    /// of the current scroll position.
    ///
    /// <para>Emits a <c>"PROMPT SUBMITTED"</c> trace entry so the action is
    /// visible in the <see cref="LiveTraceWindow"/>.</para>
    /// </summary>
    public void ForceScrollToBottom()
    {
        CancelPendingViewportPreservation("forced scroll-to-bottom");
        ScrollTrace("PROMPT SUBMITTED", "forced scroll to bottom (overrides lock)");
        IsUserScrolledAway = false;
        _pendingScrollRequest = false;
        _pendingLockedViewportReanchor = false;
        _forceScrollPending = true;
        RequestScrollToEnd();
    }

    /// <summary>
    /// Reveals a prompt that the user explicitly submitted for immediate execution. This is a
    /// one-shot, active-transcript operation; ordinary streaming and queue-drain scrolling keep
    /// the existing ContextIdle path so transcript virtualization and multi-panel layout remain
    /// coalesced. Render priority prevents the confirmation from being starved by background work.
    /// </summary>
    public void RevealDirectSubmission()
    {
        CancelPendingViewportPreservation("direct prompt submission");
        ScrollTrace("DIRECT PROMPT SUBMITTED", "forced render-priority reveal");
        IsUserScrolledAway = false;
        _pendingScrollRequest = false;
        _pendingLockedViewportReanchor = false;
        _forceScrollPending = true;
        RequestScrollToEnd(DispatcherPriority.Render);
    }

    /// <summary>
    /// Optional callback invoked when the user scrolls within 400 px of the top of the
    /// transcript and there may be older turns to prepend.  Set by <c>MainWindow</c>
    /// after both the scroll controller and the conversation manager are constructed.
    /// The callback is fire-and-forget safe — it is responsible for its own re-entrancy
    /// guard in <c>TranscriptConversationManager</c>.
    /// </summary>
    public Action? RequestPrependOlderTurns { get; set; }

    /// <summary>
    /// Optional callback used by a virtualized transcript to replace placeholders at
    /// the current reading position before ordinary idle backfill reaches them.
    /// </summary>
    public Action<TextPointer?, double, bool>? RequestMaterializeViewport { get; set; }

    /// <summary>
    /// Returns the current <c>ScrollableHeight</c> of the inner <see cref="ScrollViewer"/>,
    /// or 0 if the viewer is not yet available.
    /// Used by <c>TranscriptConversationManager.PrependOlderTurnsAsync</c> to measure
    /// how much the extent grew after a prepend batch so it can restore the viewport.
    /// </summary>
    public double GetScrollableHeight()
    {
        var sv = EnsureScrollViewer();
        return sv?.ScrollableHeight ?? 0;
    }

    /// <summary>Returns the current viewport height, or 0 before the content host exists.</summary>
    public double GetViewportHeight()
    {
        var sv = EnsureScrollViewer();
        return sv?.ViewportHeight ?? 0;
    }

    /// <summary>
    /// Returns the current text viewport width. This is the effective wrapping width,
    /// rather than the outer panel width, so it is suitable for turn-height caching.
    /// </summary>
    public double GetViewportWidth()
    {
        var sv = EnsureScrollViewer();
        return sv?.ViewportWidth ?? _outputTextBox.ActualWidth;
    }

    /// <summary>Invalidates transcript overlays whose geometry follows document layout.</summary>
    public void InvalidateAdornmentGeometry() => _inactiveSelectionAdorner.InvalidateHighlight();

    /// <summary>
    /// Returns the current <c>VerticalOffset</c> of the inner <see cref="ScrollViewer"/>,
    /// or 0 if the viewer is not yet available.
    /// </summary>
    public double GetVerticalOffset()
    {
        var sv = EnsureScrollViewer();
        return sv?.VerticalOffset ?? 0;
    }

    /// <summary>
    /// Scrolls the inner <see cref="ScrollViewer"/> to an absolute vertical offset,
    /// bracketed in <see cref="_isProgrammaticScroll"/> so the
    /// <see cref="OnScrollChanged"/> handler does not classify the resulting event as
    /// user interaction.  Used by <c>PrependOlderTurnsAsync</c> to restore the viewport
    /// after prepending older turns so visible content does not jump.
    /// </summary>
    public void ScrollToAbsoluteOffset(double target)
    {
        var sv = EnsureScrollViewer();
        if (sv is null) return;
        _isProgrammaticScroll = true;
        try
        {
            sv.ScrollToVerticalOffset(target);
            // Keep _savedDistanceFromBottom and _savedOffsetBeforeShrink in sync so
            // that any subsequent shrink/re-expand re-anchor restores to this new
            // position rather than to a stale pre-prepend reading offset.
            if (IsUserScrolledAway)
            {
                _savedDistanceFromBottom = sv.ScrollableHeight - target;
                _savedOffsetBeforeShrink = target;
            }
        }
        finally { _isProgrammaticScroll = false; }
    }

    /// <summary>
    /// Returns the text position at the top of the visible transcript. The position is
    /// used as a stable logical anchor while a virtual placeholder is replaced.
    /// </summary>
    public TextPointer? GetViewportTopPointer()
    {
        var sv = EnsureScrollViewer();
        if (sv is null || !_outputTextBox.IsArrangeValid || !_outputTextBox.IsMeasureValid)
            return null;

        try
        {
            return _outputTextBox.GetPositionFromPoint(
                new Point(Math.Max(1, _outputTextBox.ActualWidth * 0.5), 8),
                snapToText: true);
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Suppresses classification of deferred WPF layout corrections while one or more
    /// transcript placeholders are replaced. The caller restores the captured logical
    /// viewport before calling <see cref="EndMaterializationViewportPreservation"/>.
    /// </summary>
    public long BeginMaterializationViewportPreservation()
    {
        _materializationViewportSettleTimer.Stop();
        _pendingMaterializationViewportSettle = null;
        var version = ++_materializationViewportPreservationVersion;
        _isPreservingViewportThroughMaterialization = true;
        return version;
    }

    /// <summary>
    /// Releases a materialization viewport guard only after deferred layout and scroll
    /// notifications have drained. A real input gesture cancels the guard immediately.
    /// </summary>
    public void EndMaterializationViewportPreservation(long version, Action? settleViewport = null)
    {
        if (_materializationViewportPreservationVersion != version)
            return;
        _pendingMaterializationViewportSettleVersion = version;
        _pendingMaterializationViewportSettle = settleViewport;
        _materializationViewportSettleTimer.Stop();
        _materializationViewportSettleTimer.Start();
    }

    /// <summary>
    /// Runs an operation that may invalidate surrounding layout while preserving this
    /// transcript's viewport through WPF's deferred Render pass.
    /// </summary>
    /// <remarks>
    /// Queue-tab creation is one example: making the queue strip visible changes the space
    /// available to the transcript. With a very large FlowDocument paragraph, WPF may spend
    /// more than a second repaginating and then emit a large standalone vertical-offset
    /// correction. The correction is layout-driven, not user input, so scroll classification
    /// remains suppressed until a ContextIdle callback restores the captured position.
    /// </remarks>
    public void PreserveViewportThroughLayout(Action operation, string reason)
    {
        ArgumentNullException.ThrowIfNull(operation);

        // Several composer updates can be nested in one UI action (for example, creating a
        // queue slot and then showing its attachment strip). The outer request already owns
        // the pre-layout anchor and deferred restore; recapturing after an intermediate
        // property change could replace it with a transient offset.
        if (_isPreservingViewportThroughLayout)
        {
            operation();
            return;
        }

        var sv = EnsureScrollViewer();
        if (sv is null)
        {
            operation();
            return;
        }

        double capturedOffset = sv.VerticalOffset;
        double capturedDistanceFromBottom = sv.ScrollableHeight - capturedOffset;
        // Preserve the user's intent, not a transient layout measurement. During a
        // shrink/re-expand cycle the controller can still be in follow-tail mode while WPF
        // temporarily reports a gap larger than NearBottomThreshold. Treat an unlocked
        // controller as bottom-anchored so this guard cannot turn that transient gap into a
        // permanent reading lock.
        bool capturedAtBottom = !IsUserScrolledAway
                                || capturedDistanceFromBottom <= NearBottomThreshold;
        long version = ++_viewportPreservationVersion;
        _isPreservingViewportThroughLayout = true;

        ScrollTrace(
            "VIEWPORT PRESERVE BEGIN",
            $"reason={reason}, offset={capturedOffset:0.#}px, distFromBottom={capturedDistanceFromBottom:0.#}px, atBottom={capturedAtBottom}");

        try
        {
            operation();
        }
        catch
        {
            if (_viewportPreservationVersion == version)
                _isPreservingViewportThroughLayout = false;
            throw;
        }

        _ = _dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            // A newer preservation request owns the guard and will perform the final restore.
            if (_viewportPreservationVersion != version)
                return;

            try
            {
                if (capturedAtBottom)
                    ScrollToBottom();
                else
                    RestoreViewportAnchorOffset(capturedOffset);

                ScrollTrace(
                    "VIEWPORT PRESERVE END",
                    $"reason={reason}, restored={(capturedAtBottom ? "bottom" : $"offset {capturedOffset:0.#}px")}");
            }
            finally
            {
                if (_viewportPreservationVersion == version)
                    _isPreservingViewportThroughLayout = false;
            }
        });
    }

    /// <summary>
    /// Hides the floating button with a short fade-out. Call when the user clicks
    /// anywhere in the main transcript area (transcript <c>PreviewMouseDown</c>).
    /// </summary>
    public void DismissScrollButton() => HideScrollButton(immediate: false);

    public void ScrollPageUp()
    {
        CancelPendingViewportPreservation("page up");
        var sv = EnsureScrollViewer();
        sv?.PageUp();
    }

    public void ScrollPageDown()
    {
        CancelPendingViewportPreservation("page down");
        var sv = EnsureScrollViewer();
        sv?.PageDown();
    }

    /// <summary>
    /// Re-synchronises the scroll-button visibility to match the current scroll position.
    /// Call from <c>MainWindow.Window_Activated</c> so that an RDP session reconnect —
    /// which can leave the viewport scrolled to the top without firing the events that
    /// normally show/hide the button — is corrected the moment the user sees the window.
    /// </summary>
    public void SyncScrollState()
    {
        var sv = EnsureScrollViewer();
        if (sv is null) return;

        double distFromBottom = sv.ScrollableHeight - sv.VerticalOffset;
        bool wasScrolledAway = IsUserScrolledAway;

        // If a scroll-to-end is already queued (e.g. from a RE-ANCHOR cycle that fired
        // just before window activation), the current distFromBottom is a transient gap
        // that will be closed by the pending dispatch.  Treating it as a user-scroll-away
        // would flip IsUserScrolledAway=true, causing ExecutePendingScrollToEnd to skip
        // itself (line: "if (IsUserScrolledAway && !wasForced) return") and leave the
        // viewport stranded at ~50 % after the subsequent virtualization re-expand.
        // Guard: only upgrade false→true when no scroll-to-end is already in flight.
        bool pendingScrollToEnd = _pendingScrollRequest;
        IsUserScrolledAway = distFromBottom > NearBottomThreshold && !pendingScrollToEnd;

        SquadDashTrace.Write(TraceCategory.Scroll,
            $"SyncScrollState (window activated): distFromBottom={distFromBottom:0.#}px" +
            $"  scrollableH={sv.ScrollableHeight:0.#}px  locked={IsUserScrolledAway}" +
            (pendingScrollToEnd ? "  [pendingScrollRequest — lock suppressed]" : "") +
            (wasScrolledAway != IsUserScrolledAway ? "  *** corrected ***" : ""));

        // Activation is also the recovery point for an affordance that may have
        // auto-hidden while the app was inactive.  A locked viewport must always
        // make the button available again, even when the lock state itself did not
        // change during this call.
        if (IsUserScrolledAway)
        {
            ShowScrollButton();
            QueueViewportMaterialization(
                verticalChange: 0,
                fillForwardAtTop: sv.VerticalOffset <= 1);
        }
        else if (!IsUserScrolledAway && wasScrolledAway)
            HideScrollButton(immediate: true);
    }

    private void CancelPendingViewportPreservation(string reason)
    {
        if (!_isPreservingViewportThroughLayout && !_isPreservingViewportThroughMaterialization)
            return;

        _viewportPreservationVersion++;
        _materializationViewportPreservationVersion++;
        _materializationViewportSettleTimer.Stop();
        _pendingMaterializationViewportSettle = null;
        _isPreservingViewportThroughLayout = false;
        _isPreservingViewportThroughMaterialization = false;
        ScrollTrace("VIEWPORT PRESERVE CANCEL", reason);
    }

    /// <summary>
    /// The lambda enqueued by <see cref="RequestScrollToEnd"/>. Executes after a
    /// layout pass, ensuring all newly added blocks have been measured before the
    /// viewport is moved.
    /// </summary>
    private void ExecutePendingScrollToEnd()
    {
        var executeSw = Stopwatch.StartNew();
        var queueMs = _pendingScrollQueuedAt == 0
            ? 0
            : (long)((Stopwatch.GetTimestamp() - _pendingScrollQueuedAt) * 1000.0 / Stopwatch.Frequency);
        _pendingScrollRequest = false;

        bool wasForced = _forceScrollPending;
        _forceScrollPending = false;

        if (IsUserScrolledAway && !wasForced)
        {
            ScrollTrace("SKIPPED", "IsUserScrolledAway=true");
            return;
        }

        if (IsUserScrolledAway)
        {
            // _forceScrollPending was set — override the lock and re-enable auto-scroll.
            IsUserScrolledAway = false;
            ScrollTrace("PROMPT SUBMITTED", "forced scroll overriding IsUserScrolledAway lock");
        }

        var sv = EnsureScrollViewer();
        if (sv is null)
            return;

        // Bracket UpdateLayout() inside _isProgrammaticScroll so that any ScrollChanged
        // events fired by WPF during the synchronous layout pass (e.g. from a
        // FlowDocument shrink/re-expand cycle or block-swap reflow settling) are ignored
        // by Gate 1 and never reach the user-scroll classifier.  Without this guard a
        // spurious ScrollChanged(ExtentHeightChange=0, VerticalChange!=0) fired mid-layout
        // can set IsUserScrolledAway=true; the subsequent ScrollToVerticalOffset then
        // scrolls to the bottom (correctly, under _isProgrammaticScroll) but its own
        // ScrollChanged is also ignored by Gate 1, leaving IsUserScrolledAway stuck at
        // true.  All subsequent streaming Gate 2 extent-grow events skip the re-anchor
        // because IsUserScrolledAway=true, so auto-scroll stops following.
        // Gate 2 re-anchors that would normally queue inside UpdateLayout are redundant
        // here because we are about to call ScrollToVerticalOffset(ScrollableHeight)
        // unconditionally on the very next line.
        _isProgrammaticScroll = true;
        var updateSw = Stopwatch.StartNew();
        var scrollSw = new Stopwatch();
        try
        {
            sv.UpdateLayout();
            updateSw.Stop();

            scrollSw.Start();
            sv.ScrollToVerticalOffset(sv.ScrollableHeight);
            scrollSw.Stop();
        }
        finally
        {
            _isProgrammaticScroll = false;
        }
        executeSw.Stop();

        if (executeSw.ElapsedMilliseconds >= 20 || updateSw.ElapsedMilliseconds >= 20)
        {
            var message =
                $"SCROLL_TO_END_EXEC queue={queueMs}ms updateLayout={updateSw.ElapsedMilliseconds}ms " +
                $"scroll={scrollSw.ElapsedMilliseconds}ms total={executeSw.ElapsedMilliseconds}ms " +
                $"extent={sv.ExtentHeight:0.#} viewport={sv.ViewportHeight:0.#} scrollable={sv.ScrollableHeight:0.#}";
            SquadDashTrace.Write(TraceCategory.Performance, message);
            ScrollTrace("SCROLL → END EXEC", message);
        }
    }

    /// <summary>
    /// Scrolls to the very beginning of the document. Used by
    /// <see cref="OnThreadSelected"/> when <c>scrollToStart</c> is <c>true</c>.
    /// </summary>
    private void ExecuteScrollToStart()
    {
        var sv = EnsureScrollViewer();
        if (sv is null)
        {
            // Fallback: use the RichTextBox API which does not require the inner ScrollViewer.
            _outputTextBox.CaretPosition = _outputTextBox.Document.ContentStart;
            _outputTextBox.ScrollToHome();
            return;
        }

        _isProgrammaticScroll = true;
        try
        {
            sv.ScrollToTop();
        }
        finally
        {
            _isProgrammaticScroll = false;
        }
    }

    // -------------------------------------------------------------------------
    // Private — ScrollViewer wiring
    // -------------------------------------------------------------------------

    private void OnOutputTextBoxLoaded(object sender, RoutedEventArgs e)
    {
        // Keep the subscription alive (do NOT unsubscribe here). WPF can re-fire
        // Loaded after an RDP session reconnect when the visual tree is rebuilt.
        WireScrollViewer();
    }

    /// <summary>
    /// Obtains the inner <see cref="ScrollViewer"/> from <c>PART_ContentHost</c> and
    /// subscribes to its <see cref="ScrollViewer.ScrollChanged"/> event.
    /// Safe to call multiple times: if the template produced a new ScrollViewer (e.g.
    /// after an RDP reconnect that rebuilt the visual tree), the old subscription is
    /// removed and a new one is established. Replacements preserve the old viewer's
    /// tail-follow or reading intent instead of treating their initial offset as input.
    /// </summary>
    private void WireScrollViewer()
    {
        var newSv = _outputTextBox.Template?.FindName("PART_ContentHost", _outputTextBox) as ScrollViewer;

        if (newSv is null)
        {
            SquadDashTrace.Write(TraceCategory.Scroll, "WireScrollViewer: FAILED — PART_ContentHost not found (template not yet applied?).");
            return;
        }

        if (ReferenceEquals(newSv, _sv))
        {
            // Same instance — already wired, nothing to do.
            SquadDashTrace.Write(TraceCategory.Scroll, "WireScrollViewer: same ScrollViewer instance, no rewire needed.");
            return;
        }

        // Capture semantic viewport ownership before detaching the old template part.
        // A replacement ScrollViewer starts at offset zero even when the old viewer was
        // following the tail.  Its initial geometry is therefore not evidence that the
        // user intentionally scrolled away.
        var oldSv = _sv;
        var isReplacement = oldSv is not null;
        var wasScrolledAway = IsUserScrolledAway;
        var previousOffset = oldSv?.VerticalOffset ?? 0;

        // Unsubscribe from the old instance (if any) to avoid duplicate events.
        if (oldSv is not null)
        {
            oldSv.ScrollChanged -= OnScrollChanged;
            oldSv.PreviewMouseDown -= OnScrollViewerPreviewMouseDown;
            SquadDashTrace.Write(TraceCategory.Scroll, "WireScrollViewer: old ScrollViewer instance detached (template was re-applied).");
        }

        _sv = newSv;
        _sv.ScrollChanged += OnScrollChanged;
        _sv.PreviewMouseDown += OnScrollViewerPreviewMouseDown;
        _inactiveSelectionAdorner.RefreshScrollViewerSubscription();

        if (isReplacement)
        {
            CancelPendingViewportPreservation("scroll viewer replaced");
            IsUserScrolledAway = wasScrolledAway;

            SquadDashTrace.Write(TraceCategory.Scroll,
                $"WireScrollViewer: replacement wired. previousOffset={previousOffset:0.#}px" +
                $"  newScrollableH={newSv.ScrollableHeight:0.#}px  newVerticalOffset={newSv.VerticalOffset:0.#}px" +
                $"  preservingLocked={wasScrolledAway}");

            if (wasScrolledAway)
            {
                // Preserve a deliberate reading position across the new template and
                // demand-load its virtualized turn. The old absolute offset is the best
                // available fallback when WPF has discarded the old visual-tree anchor.
                ShowScrollButton();
                _ = _dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
                {
                    if (!ReferenceEquals(_sv, newSv))
                        return;
                    RestoreViewportAnchorOffset(previousOffset);
                    QueueViewportMaterialization(
                        verticalChange: 0,
                        fillForwardAtTop: newSv.VerticalOffset <= 1);
                });
            }
            else
            {
                // The old viewer was following the tail. Keep that intent and move the
                // replacement viewer after its document has completed layout instead of
                // converting its transient offset-zero state into a reading lock.
                HideScrollButton(immediate: true);
                RequestScrollToEnd();
            }

            return;
        }

        // On first wiring there is no prior semantic viewport state to preserve, so
        // synchronize from the viewer's actual geometry.
        double distFromBottom = _sv.ScrollableHeight - _sv.VerticalOffset;
        wasScrolledAway = IsUserScrolledAway;
        IsUserScrolledAway = distFromBottom > NearBottomThreshold;

        SquadDashTrace.Write(TraceCategory.Scroll,
            $"WireScrollViewer: ScrollViewer wired. distFromBottom={distFromBottom:0.#}px" +
            $"  scrollableH={_sv.ScrollableHeight:0.#}px  verticalOffset={_sv.VerticalOffset:0.#}px" +
            $"  IsUserScrolledAway={IsUserScrolledAway}" +
            (wasScrolledAway != IsUserScrolledAway ? "  *** state corrected ***" : ""));

        if (IsUserScrolledAway && !wasScrolledAway)
        {
            // Reconnect left us scrolled away — show the button immediately.
            ShowScrollButton();
        }
        else if (!IsUserScrolledAway && wasScrolledAway)
        {
            HideScrollButton(immediate: true);
        }
    }

    /// <summary>
    /// Lazily resolves the inner <see cref="ScrollViewer"/> in case
    /// <see cref="WireScrollViewer"/> was called before the template was ready.
    /// Returns <c>null</c> if the template is still unavailable.
    /// </summary>
    private ScrollViewer? EnsureScrollViewer()
    {
        if (_sv is null)
            WireScrollViewer();
        return _sv;
    }

    private void OnOutputTextBoxPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Delta != 0)
            CancelPendingViewportPreservation("mouse wheel");
    }

    private void OnOutputTextBoxPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var key = e.Key == Key.System ? e.SystemKey : e.Key;
        if (IsScrollNavigationKey(key))
            CancelPendingViewportPreservation($"keyboard ({key})");
    }

    private void OnScrollViewerPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton is MouseButton.Left or MouseButton.Middle)
            CancelPendingViewportPreservation($"pointer ({e.ChangedButton})");
    }

    private static bool IsScrollNavigationKey(Key key) =>
        key is Key.PageUp
            or Key.PageDown
            or Key.Home
            or Key.End
            or Key.Up
            or Key.Down;

    // -------------------------------------------------------------------------
    // Private — user-scroll detection
    // -------------------------------------------------------------------------

    /// <summary>
    /// Handles <c>ScrollViewer.ScrollChanged</c> to detect whether the user has
    /// manually scrolled away from the bottom.
    ///
    /// <para>
    /// <b>Algorithm (three-gate design):</b>
    /// <list type="number">
    ///   <item><b>Programmatic guard.</b>  If <see cref="_isProgrammaticScroll"/> is
    ///         set, this scroll was initiated by us (e.g. <c>ScrollToEnd</c> from
    ///         <see cref="ExecutePendingScrollToEnd"/>). Ignore it entirely.</item>
    ///   <item><b>Content-change guard.</b>  If <c>e.ExtentHeightChange != 0</c>,
    ///         the content itself grew or shrank — a new paragraph was added, a
    ///         tool-entry's <c>DetailTextBox.Text</c> was updated, a thinking block
    ///         expanded, etc.  This is <em>not</em> a user gesture; skip the event.
    ///         <para>This guard prevents two failure modes:
    ///         (a) content growth while the user is scrolled away shifts the
    ///         extent-based arithmetic but must not change the lock state; and
    ///         (b) content <em>shrinkage</em> can cause WPF to clamp
    ///         <c>VerticalOffset</c> downward, producing a spurious negative
    ///         <c>VerticalChange</c> that would otherwise be mis-classified as
    ///         the user dragging the scroll thumb upward.</para>
    ///         <para>When extent <em>grows</em> and the user is not scrolled away,
    ///         a re-anchor scroll is issued via <see cref="RequestScrollToEnd"/>.
    ///         This handles the WPF <see cref="FlowDocument"/> layout
    ///         collapse/re-expand cycle: the document briefly shrinks (clamping
    ///         <c>VerticalOffset</c> to the smaller <c>ScrollableHeight</c>) then
    ///         re-expands, but WPF does <em>not</em> automatically restore
    ///         <c>VerticalOffset</c> during the grow phase.  Without re-anchoring,
    ///         the viewport is left stranded partway up the document even though
    ///         <see cref="IsUserScrolledAway"/> is still <c>false</c>.</para></item>
    ///   <item><b>No-movement guard.</b>  If <c>e.VerticalChange == 0</c>, nothing
    ///         moved vertically (could be a horizontal scroll, a background
    ///         re-layout pass, or a programmatic scroll that was already at its
    ///         target). No action needed.</item>
    ///   <item><b>WPF-clamp guard.</b>  When an extent shrink forces
    ///         <c>VerticalOffset</c> down to the new <c>ScrollableHeight</c>, WPF
    ///         fires a separate <c>ScrollChanged</c> with <c>ExtentHeightChange=0</c>
    ///         and <c>VerticalChange&lt;0</c>, landing with
    ///         <c>distanceFromBottom ≈ 0</c>.  This is NOT a user gesture; treating
    ///         it as one would set <see cref="IsUserScrolledAway"/>=<c>true</c> and
    ///         block subsequent EXTENT GROW re-anchors, leaving the viewport stranded
    ///         mid-document while content streams in.</item>
    ///   <item><b>User-scroll classification.</b>  All three gates passed — this is
    ///         a genuine user drag or mousewheel event.  Update
    ///         <see cref="IsUserScrolledAway"/> from the current distance to the
    ///         bottom: <c>distanceFromBottom = ScrollableHeight − VerticalOffset</c>.
    ///         If ≤ <see cref="NearBottomThreshold"/> the user has returned to (or
    ///         stayed at) the bottom → clear the flag, auto-scroll resumes silently.
    ///         If &gt; threshold the user has scrolled away → set the flag, lock
    ///         position.  Both directions are handled by a single assignment so that
    ///         scrolling down <em>but still above the threshold</em> correctly keeps
    ///         the lock engaged.</item>
    /// </list>
    /// </para>
    /// </summary>
    private void OnScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        _inactiveSelectionAdorner.InvalidateHighlight();

        // Gate 1: programmatic scroll — we caused this, ignore.
        if (_isProgrammaticScroll || _isPreservingViewportThroughLayout ||
            _isPreservingViewportThroughMaterialization)
        {
            ScrollTrace("IGNORED", _isProgrammaticScroll
                ? "programmatic scroll (our own)"
                : _isPreservingViewportThroughMaterialization
                    ? "viewport-preserved transcript materialization"
                    : "viewport-preserved layout reflow");
            return;
        }

        // Gate 2: content grew or shrank — not a user gesture.
        // Skipping here prevents (a) false locks from content additions and
        // (b) spurious upward-scroll detection when extent shrinkage clamps
        // VerticalOffset, which produces a negative VerticalChange that is
        // indistinguishable from a real upward scroll without this guard.
        // When extent grows and the user is not locked away, re-anchor to
        // bottom — this recovers from the WPF FlowDocument collapse/re-expand
        // cycle where VerticalOffset is clamped during the shrink phase but is
        // not automatically restored during the re-expand phase.
        if (e.ExtentHeightChange != 0)
        {
            _gate2BlockCount++;
            if (_gate2BlockCount <= 5 || _gate2BlockCount % 20 == 0)
            {
                SquadDashTrace.Write(TraceCategory.Scroll,
                    $"OnScrollChanged Gate2 block #{_gate2BlockCount}: ExtentHeightChange={e.ExtentHeightChange:+0.#;-0.#}px" +
                    $"  VerticalChange={e.VerticalChange:+0.#;-0.#}px  locked={IsUserScrolledAway}");
            }
            if (e.ExtentHeightChange > 0 && !IsUserScrolledAway)
            {
                if (_isLoadingTranscript)
                {
                    ScrollTrace("EXTENT GROW (loading)", $"content grew +{e.ExtentHeightChange:0.#}px \u2014 load in progress, re-anchor suppressed");
                    return;
                }
                ScrollTrace("EXTENT GROW \u2192 RE-ANCHOR", $"content grew +{e.ExtentHeightChange:0.#}px, IsUserScrolledAway=False \u2014 re-issuing scroll to end");
                RequestScrollToEnd();
            }
            else if (e.ExtentHeightChange > 0)
            {
                // Content grew while the user is scrolled away. Most of the time that
                // just means new content was appended below the viewport, so we should
                // preserve the current VerticalOffset exactly. Only restore to the saved
                // distance-from-bottom after a preceding extent shrink told us WPF
                // clamped the viewport during a collapse / re-expand cycle.
                if (_pendingLockedViewportReanchor && _savedOffsetBeforeShrink >= 0)
                {
                    var sv2 = (ScrollViewer)sender;
                    // Restore the exact absolute offset that was in effect the moment
                    // the extent shrank. Using the pre-shrink absolute offset (rather
                    // than ScrollableHeight − _savedDistanceFromBottom) avoids a
                    // spurious upward jump when streaming has added content at the
                    // bottom between the user's last manual scroll and this re-anchor.
                    double targetOffset = Math.Clamp(_savedOffsetBeforeShrink, 0, sv2.ScrollableHeight);
                    _isProgrammaticScroll = true;
                    try { sv2.ScrollToVerticalOffset(targetOffset); }
                    finally { _isProgrammaticScroll = false; }
                    _pendingLockedViewportReanchor = false;
                    _savedOffsetBeforeShrink = -1;
                    ScrollTrace("EXTENT GROW (locked)", $"content grew +{e.ExtentHeightChange:0.#}px \u2014 restored to pre-shrink offset={targetOffset:0.#}px");
                }
                else
                {
                    ScrollTrace("EXTENT GROW (locked)", $"content grew +{e.ExtentHeightChange:0.#}px, IsUserScrolledAway=True \u2014 preserving current viewport");
                }
            }
            else
            {
                if (IsUserScrolledAway)
                {
                    var sv3 = (ScrollViewer)sender;
                    _pendingLockedViewportReanchor = true;
                    _savedOffsetBeforeShrink = sv3.VerticalOffset;
                }
                else
                {
                    // Content shrank while the user was at the bottom (e.g., search-prepended
                    // turns were removed after the user returned to the bottom via the scroll
                    // button). WPF clamps VerticalOffset to the new ScrollableHeight, which may
                    // arrive as a separate ScrollChanged event (ExtentHeightChange=0,
                    // VerticalChange<0) that is misclassified as a user scroll upward, flipping
                    // IsUserScrolledAway=True and blocking subsequent EXTENT GROW re-anchors.
                    // Schedule a deferred re-anchor so the viewport returns to the bottom cleanly
                    // once the WPF-clamp event and any remaining shrink layout settle.
                    _ = _dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
                    {
                        if (!IsUserScrolledAway)
                            RequestScrollToEnd();
                    });
                }
                ScrollTrace("EXTENT SHRINK", $"content shrank {e.ExtentHeightChange:0.#}px \u2014 saved offset={_savedOffsetBeforeShrink:0.#}px, will re-anchor on re-expand");
            }
            return;
        }

        // Gate 3: nothing moved vertically — no action needed.
        if (e.VerticalChange == 0)
        {
            ScrollTrace("IGNORED", "VerticalChange=0");
            return;
        }

        // Genuine user drag / mousewheel: classify by distance from bottom.
        // ScrollableHeight == ExtentHeight - ViewportHeight, so
        // ScrollableHeight - VerticalOffset == ExtentHeight - ViewportHeight - VerticalOffset,
        // which is the number of pixels of content below the visible viewport.
        var sv = (ScrollViewer)sender;
        double distanceFromBottom = sv.ScrollableHeight - sv.VerticalOffset;

        // When an extent shrink clamps VerticalOffset to the reduced ScrollableHeight,
        // WPF fires a separate ScrollChanged (ExtentHeightChange=0, VerticalChange<0)
        // with the offset landing at or within 1 px of ScrollableHeight. This is NOT a
        // user gesture. Treating it as one would set IsUserScrolledAway=True and block
        // the next EXTENT GROW re-anchor, leaving the viewport stranded mid-document
        // while content streams in (producing the visible thrash). Skip it entirely.
        bool isProbablyWpfClamp = e.VerticalChange < 0 && distanceFromBottom <= 1.0;
        if (isProbablyWpfClamp)
        {
            ScrollTrace("IGNORED", $"WPF offset-clamp (VerticalChange={e.VerticalChange:+0.#;-0.#}px, distFromBottom={distanceFromBottom:0.#}px \u2248 0)");
            return;
        }

        bool wasScrolledAway = IsUserScrolledAway;
        IsUserScrolledAway = distanceFromBottom > NearBottomThreshold;
        _pendingLockedViewportReanchor = false;

        ScrollTrace("USER SCROLL", $"VerticalChange={e.VerticalChange:+0.#;-0.#}px, distFromBottom={distanceFromBottom:0.#}px, locked={IsUserScrolledAway}");
        QueueViewportMaterialization(e.VerticalChange, sv.VerticalOffset <= 1);

        // Log the first 10 genuine user-scroll events and all lock-state transitions
        // to the persistent file so scroll-button issues can be diagnosed on VM/remote
        // sessions where the live trace window isn't open.
        _scrollEventCount++;
        bool lockStateChanged = IsUserScrolledAway != wasScrolledAway;
        if (_scrollEventCount <= 10 || lockStateChanged)
        {
            SquadDashTrace.Write(TraceCategory.Scroll,
                $"OnScrollChanged #{_scrollEventCount}: VerticalChange={e.VerticalChange:+0.#;-0.#}px" +
                $"  distFromBottom={distanceFromBottom:0.#}px" +
                $"  scrollableH={sv.ScrollableHeight:0.#}px" +
                $"  viewportH={sv.ViewportHeight:0.#}px" +
                $"  locked={IsUserScrolledAway}" +
                (lockStateChanged ? "  *** LOCK STATE CHANGED ***" : ""));
        }

        if (IsUserScrolledAway)
        {
            _savedDistanceFromBottom = distanceFromBottom;
            // Show (or refresh the 10 s auto-hide timer) whenever the user is scrolled
            // away — this covers both the initial scroll-up AND continued scrolling while
            // already away from the bottom.
            ShowScrollButton();
        }
        else if (wasScrolledAway)
        {
            _savedDistanceFromBottom = -1;
            // User scrolled back to the bottom: hide the button.
            HideScrollButton();
        }

        // Near-top detection: when the user has scrolled within 400 px of the very
        // top of the transcript, trigger a virtual prepend of the next batch of older
        // turns after input/layout settles. The callback is fire-and-forget safe and
        // guards against re-entrancy internally.
        if (sv.VerticalOffset < 400 && RequestPrependOlderTurns is { } prepend)
        {
            QueuePrependOlderTurns(prepend, sv.VerticalOffset);
        }
    }

    private void QueueViewportMaterialization(double verticalChange, bool fillForwardAtTop)
    {
        if (RequestMaterializeViewport is null)
            return;
        _pendingViewportMaterializationDirection = verticalChange;
        _pendingViewportMaterializationAtTop = fillForwardAtTop;
        if (_viewportMaterializationQueued)
            return;

        _viewportMaterializationQueued = true;
        _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            _viewportMaterializationQueued = false;
            TextPointer? pointer = null;
            try
            {
                pointer = _outputTextBox.GetPositionFromPoint(
                    new Point(Math.Max(1, _outputTextBox.ActualWidth * 0.5), 8),
                    snapToText: true);
            }
            catch (InvalidOperationException)
            {
                // Layout was invalidated again; a later scroll or idle slice retries.
            }
            RequestMaterializeViewport?.Invoke(
                pointer,
                _pendingViewportMaterializationDirection,
                _pendingViewportMaterializationAtTop);
        });
    }

    private void QueuePrependOlderTurns(Action prepend, double verticalOffset)
    {
        if (_prependRequestQueued)
        {
            ScrollTrace("NEAR TOP", $"VerticalOffset={verticalOffset:0.#}px — prepend already queued");
            return;
        }

        _prependRequestQueued = true;
        ScrollTrace("NEAR TOP", $"VerticalOffset={verticalOffset:0.#}px — queueing prepend of older turns");

        _ = _dispatcher.BeginInvoke(DispatcherPriority.ContextIdle, () =>
        {
            _prependRequestQueued = false;

            var sv = EnsureScrollViewer();
            if (sv is null)
                return;

            if (sv.VerticalOffset >= 400)
            {
                ScrollTrace("NEAR TOP", $"prepend skipped after settle; VerticalOffset={sv.VerticalOffset:0.#}px");
                return;
            }

            prepend();
        });
    }

    // -------------------------------------------------------------------------
    // Private — floating scroll-to-bottom button animations
    // -------------------------------------------------------------------------

    /// <summary>
    /// Makes the button visible (if not already) and fades it in to full opacity,
    /// then starts (or restarts) the 10-second auto-hide timer.
    /// Safe to call repeatedly while the button is already visible — it just resets
    /// the timer, keeping the button alive as long as the user keeps scrolling.
    /// </summary>
    private void ShowScrollButton()
    {
        if (_scrollToBottomButton is null)
        {
            SquadDashTrace.Write(TraceCategory.Scroll, "ShowScrollButton: SKIPPED — _scrollToBottomButton is null (SetScrollToBottomButton not called?).");
            return;
        }

        ScrollTrace("BUTTON SHOWN", "scroll-to-bottom button made visible");
        var shouldAnimate = _scrollToBottomButton.Visibility != Visibility.Visible ||
                            _scrollToBottomButton.Opacity < 0.99;
        SquadDashTrace.Write(TraceCategory.Scroll,
            shouldAnimate ? "ShowScrollButton: fading button in." : "ShowScrollButton: refreshing auto-hide timer.");
        _autoHideTimer.Stop();

        var btn = _scrollToBottomButton;
        btn.Visibility = Visibility.Visible;

        if (shouldAnimate)
        {
            var fadeIn = new DoubleAnimation(1.0, TimeSpan.FromMilliseconds(250))
            {
                EasingFunction = new CubicEase { EasingMode = EasingMode.EaseOut },
            };
            btn.BeginAnimation(UIElement.OpacityProperty, fadeIn);
        }

        _autoHideTimer.Start();
    }

    /// <summary>
    /// Fades the button out and collapses it once the fade completes.
    /// </summary>
    /// <param name="immediate">
    /// When <c>true</c>, skips the animation and hides the button instantly (e.g.,
    /// on thread switch where the visual state should reset without transition).
    /// </param>
    private void HideScrollButton(bool immediate = false)
    {
        if (_scrollToBottomButton is null)
            return;

        ScrollTrace("BUTTON HIDDEN", immediate ? "immediate (thread switch or forced scroll)" : "fade-out");
        SquadDashTrace.Write(TraceCategory.Scroll, $"HideScrollButton: {(immediate ? "immediate" : "fade-out")}.");
        _autoHideTimer.Stop();

        var btn = _scrollToBottomButton;

        if (immediate)
        {
            // Remove any running animation and snap to hidden state synchronously.
            btn.BeginAnimation(UIElement.OpacityProperty, null);
            btn.Opacity = 0.0;
            // Close any open tooltip directly — works even when mouse is still hovering.
            if (btn.ToolTip is ToolTip tt) tt.IsOpen = false;
            btn.Visibility = Visibility.Collapsed;
            return;
        }

        var fadeOut = new DoubleAnimation(0.0, TimeSpan.FromMilliseconds(300));
        fadeOut.Completed += (_, _) =>
        {
            // Guard against a ShowScrollButton() call arriving during the fade-out:
            // if opacity has been driven back up by a new animation, do not collapse.
            if (btn.Opacity < 0.05)
            {
                btn.BeginAnimation(UIElement.OpacityProperty, null);
                // Close any open tooltip directly — works even when mouse is still hovering.
                if (btn.ToolTip is ToolTip tt2) tt2.IsOpen = false;
                btn.Visibility = Visibility.Collapsed;
            }
        };
        btn.BeginAnimation(UIElement.OpacityProperty, fadeOut);
    }

    /// <summary>
    /// Handles <see cref="DispatcherTimer.Tick"/> for <see cref="_autoHideTimer"/>.
    /// Fires once after <see cref="ScrollButtonAutoHideSeconds"/> seconds of inactivity
    /// (no user scrolling and no button interaction) to auto-hide the floating button.
    /// </summary>
    private void OnAutoHideTimerTick(object? sender, EventArgs e)
    {
        _autoHideTimer.Stop();
        HideScrollButton();
    }

    // -------------------------------------------------------------------------
    // Private — trace
    // -------------------------------------------------------------------------

    /// <summary>
    /// Emits a scroll trace entry to <see cref="TraceTarget"/>, if one is registered.
    /// All calls are zero-overhead no-ops while <see cref="TraceTarget"/> is null (i.e.
    /// while the <see cref="TraceWindow"/> is closed).
    /// </summary>
    private void ScrollTrace(string eventName, string detail = "") =>
        TraceTarget?.AddEntry(TraceCategory.Scroll, $"{eventName,-24}  {detail}".TrimEnd());
}
