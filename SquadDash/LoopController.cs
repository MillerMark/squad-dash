using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;

namespace SquadDash;

internal enum LoopStopState { None, StopRequested, Aborted }

internal enum LoopIterationProgressKind
{
    CoordinatorOutput,
    ToolActivity,
    WorkerActivity,
    VerificationActivity,
    CommitObserved,
    RestartCheckpoint,
}

/// <summary>
/// Drives the Native-Loop-in-Bridge feature.
/// Runs iterations on a background Task; all WPF UI callbacks are marshalled
/// by the caller (MainWindow) via Dispatcher before being passed as delegates.
/// </summary>
internal sealed class LoopController {

    internal const string CopilotTrailer = "Co-authored-by: Copilot <223556219+Copilot@users.noreply.github.com>";

    private readonly Func<string, string?, Task> _executePromptAsync;
    private readonly Action                      _abortPrompt;
    private readonly Action<int>                 _onIterationStarted;
    private readonly Action                      _onStopped;
    private readonly Action<string>              _onError;
    private readonly Action<int>                 _onIterationCompleted;
    private readonly Action<DateTimeOffset>      _onWaiting;
    private readonly Func<Task>                  _onBeforeIteration;
    private readonly Func<Task>                  _onBeforeWait;
    private readonly ILoopClock                  _clock;
    private readonly Func<bool>                  _isIterationTimeoutSuspended;
    private readonly SemaphoreSlim               _iterationProgressSignal = new(0, 1);

    private volatile bool         _stopRequested;
    private volatile bool         _recoveryHoldRequested;
    private CancellationTokenSource? _cts;
    private CancellationTokenSource? _waitCts;
    private string? _workspacePath;
    private string? _filterText;
    private IReadOnlyList<string>? _featureGroups;
    private bool _hostAssignsExactPlanTask;

    internal bool          IsRunning  { get; private set; }
    internal LoopStopState StopState  { get; private set; }
    /// <summary>
    /// Preserves the typed exception that ended the most recent run. The UI uses this to
    /// distinguish a controlled preflight pause from an execution failure without parsing
    /// human-readable error text.
    /// </summary>
    internal Exception? LastTerminalException { get; set; }

    /// <param name="executePromptAsync">
    ///   <c>(prompt, sessionId) =&gt; …</c> — second arg is an optional session-id
    ///   override (null = use the active conversation session).
    ///   Must be dispatched to the UI thread by MainWindow before passing.
    /// </param>
    /// <param name="abortPrompt">Calls <c>_bridge.AbortPrompt()</c>.</param>
    /// <param name="onIterationStarted">Fired with the 1-based iteration number.</param>
    /// <param name="onStopped">Fired when the loop exits normally or via RequestStop.</param>
    /// <param name="onError">Fired with a human-readable message on timeout or abort.</param>
    /// <param name="onIterationCompleted">Fired with the 1-based iteration number after success.</param>
    /// <param name="onWaiting">Fired with the target start time of the next iteration when the loop enters the inter-iteration delay.</param>
    /// <param name="onBeforeIteration">Awaited at the top of each cycle, before the loop prompt fires. Use this to drain a prompt queue before each iteration.</param>
    /// <param name="onBeforeWait">Awaited after each iteration completes, before the inter-iteration delay. Use this to drain a prompt queue after each iteration.</param>
    internal LoopController(
        Func<string, string?, Task> executePromptAsync,
        Action                      abortPrompt,
        Action<int>                 onIterationStarted,
        Action                      onStopped,
        Action<string>              onError,
        Action<int>                 onIterationCompleted,
        Action<DateTimeOffset>      onWaiting,
        Func<Task>?                 onBeforeIteration = null,
        Func<Task>?                 onBeforeWait      = null,
        ILoopClock?                 clock             = null,
        Func<bool>?                 isIterationTimeoutSuspended = null) {

        _executePromptAsync   = executePromptAsync;
        _abortPrompt          = abortPrompt;
        _onIterationStarted   = onIterationStarted;
        _onStopped            = onStopped;
        _onError              = onError;
        _onIterationCompleted = onIterationCompleted;
        _onWaiting            = onWaiting;
        _onBeforeIteration    = onBeforeIteration ?? (() => Task.CompletedTask);
        _onBeforeWait         = onBeforeWait      ?? (() => Task.CompletedTask);
        _clock                = clock             ?? SystemLoopClock.Instance;
        _isIterationTimeoutSuspended = isIterationTimeoutSuspended ?? (() => false);
    }

    /// <summary>
    /// Renews the active iteration's inactivity lease from an explicit host-observed progress
    /// event. The signal is coalesced; progress is evidence that work is alive, not a counter.
    /// </summary>
    internal void RenewIterationLease(LoopIterationProgressKind kind)
    {
        if (!IsRunning)
            return;

        try
        {
            if (_iterationProgressSignal.CurrentCount == 0)
                _iterationProgressSignal.Release();
            SquadDashTrace.Write("Loop", $"Iteration inactivity lease renewed kind={kind}.");
        }
        catch (SemaphoreFullException)
        {
            // Another progress event already renewed the same lease window.
        }
    }

    internal Func<Task> BeforeStartAsync { get; set; } = () => Task.CompletedTask;
    internal Func<bool, Task> AfterStopAsync { get; set; } = _ => Task.CompletedTask;

    /// <summary>
    /// Reserves execution, then starts the loop on a background Task.
    /// Does nothing if already running.
    /// </summary>
    /// <param name="resumeFromIteration">
    /// When resuming after an auto-pause (e.g. queue interrupt), pass the last
    /// completed iteration number so the counter continues rather than restarting at 1.
    /// </param>
    internal async Task StartAsync(
        LoopMdConfig config,
        bool continuousContext,
        string? workspacePath = null,
        int resumeFromIteration = 0,
        string? filterText = null,
        IReadOnlyList<string>? featureGroups = null,
        bool hostAssignsExactPlanTask = false,
        bool waitForFirstPromptDispatch = false) {
        if (IsRunning)
            return;

        IsRunning = true;
        try {
            await BeforeStartAsync();
        }
        catch {
            IsRunning = false;
            throw;
        }

        _stopRequested = false;
        _recoveryHoldRequested = false;
        LastTerminalException = null;
        _workspacePath = workspacePath;
        _filterText    = filterText;
        _featureGroups = featureGroups;
        _hostAssignsExactPlanTask = hostAssignsExactPlanTask;
        _cts           = new CancellationTokenSource();
        var firstPromptDispatch = waitForFirstPromptDispatch
            ? new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)
            : null;
        // The loop reports completion via callbacks. Callers that own a durable host effect can
        // additionally wait until the first prompt has actually been handed to the dispatcher.
        _ = Task.Run(() => RunLoopAsync(
            config,
            continuousContext,
            _cts.Token,
            resumeFromIteration,
            firstPromptDispatch));
        if (firstPromptDispatch is not null)
            await firstPromptDispatch.Task;
    }

    /// <summary>Graceful stop: finishes the current iteration then halts.</summary>
    internal void RequestStop() {
        _stopRequested = true;
        if (StopState == LoopStopState.None)
            StopState = LoopStopState.StopRequested;
    }

    /// <summary>
    /// Stops after the active prompt settles without reporting that interrupted iteration as
    /// completed. The host preserves the execution envelope and decides when it may resume.
    /// </summary>
    internal void RequestRecoveryHold() {
        _recoveryHoldRequested = true;
        RequestStop();
    }

    /// <summary>
    /// Immediately aborts the loop and cancels its CTS. The caller may suppress the
    /// ordinary prompt-abort callback when it has already issued a richer system
    /// interruption directly to the bridge.
    /// </summary>
    internal void RequestAbort(bool abortActivePrompt = true) {
        StopState      = LoopStopState.Aborted;
        _stopRequested = true;
        if (abortActivePrompt)
            _abortPrompt();
        _cts?.Cancel();
    }

    /// <summary>
    /// Interrupts the current inter-iteration wait so queued prompts are processed immediately.
    /// Safe to call from any thread.
    /// </summary>
    internal void CancelLoopWait() => _waitCts?.Cancel();

    private async Task RunLoopAsync(
        LoopMdConfig      config,
        bool              continuousContext,
        CancellationToken ct,
        int               resumeFromIteration = 0,
        TaskCompletionSource? firstPromptDispatch = null) {

        IsRunning = true;
        StopState = LoopStopState.None;
        int iteration = resumeFromIteration;
        bool terminalErrorReported = false;
        string? terminalError = null;
        var consecutiveBeforeIterationCancellations = 0;

        try {
            while (!_stopRequested && !ct.IsCancellationRequested) {
                // Drain any queued prompts before firing this iteration.
                // A stray exception from the hook (e.g. an aborted queued item whose
                // cancellation escapes the delegate) must not kill the loop.
                try {
                    await _onBeforeIteration();
                    consecutiveBeforeIterationCancellations = 0;
                } catch (OperationCanceledException) when (_stopRequested || ct.IsCancellationRequested) {
                    break;
                } catch (OperationCanceledException ex) when (!_stopRequested && !ct.IsCancellationRequested) {
                    consecutiveBeforeIterationCancellations++;
                    SquadDashTrace.Write(
                        "Loop",
                        $"_onBeforeIteration was canceled: {ex.Message} " +
                        $"consecutive={consecutiveBeforeIterationCancellations}.");
                    if (consecutiveBeforeIterationCancellations >= 3)
                        throw new InvalidOperationException(
                            "Loop preparation was canceled repeatedly before a turn could start.",
                            ex);
                    await Task.Yield();
                    continue;
                }
                if (_stopRequested) break;

                iteration++;
                _onIterationStarted(iteration);

                while (_iterationProgressSignal.Wait(0)) { }

                // continuousContext=false → each iteration gets its own session so
                // agent state does not accumulate across rounds.
                var sessionId = continuousContext ? null : Guid.NewGuid().ToString("N");

                var expandedInstructions = ExpandVariables(
                    config.Instructions,
                    config,
                    iteration,
                    _workspacePath,
                    _filterText,
                    _featureGroups,
                    _hostAssignsExactPlanTask);
                var prompt     = BuildAugmentedPrompt(expandedInstructions, config.Commands);
                var promptTask = _executePromptAsync(prompt, sessionId);
                firstPromptDispatch?.TrySetResult();

                var inactivityLimit = TimeSpan.FromMinutes(config.TimeoutMinutes);
                var timedOut = false;
                while (!promptTask.IsCompleted && !ct.IsCancellationRequested)
                {
                    using var leaseCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var progressObserved = _iterationProgressSignal.WaitAsync(leaseCts.Token);
                    var inactivityExpired = Task.Delay(inactivityLimit, leaseCts.Token);
                    var completed = await Task.WhenAny(promptTask, progressObserved, inactivityExpired);
                    leaseCts.Cancel();

                    if (completed == promptTask)
                        break;
                    if (ct.IsCancellationRequested)
                        break;
                    if (completed == progressObserved)
                        continue;
                    if (_isIterationTimeoutSuspended())
                    {
                        SquadDashTrace.Write(
                            "Loop",
                            $"Iteration {iteration} inactivity limit reached while a restart checkpoint owns continuation; timeout suspended.");
                        continue;
                    }

                    timedOut = true;
                    break;
                }

                if (timedOut) {
                    // Timeout fired before the prompt finished — abort it, then report.
                    _abortPrompt();
                    try { await promptTask; } catch { /* swallow post-abort exception */ }
                    terminalError = $"Iteration {iteration} timed out after {config.TimeoutMinutes} min without confirmed progress";
                    break;
                }

                await promptTask; // propagate any exception thrown by the prompt itself

                if (_recoveryHoldRequested)
                    break;

                _onIterationCompleted(iteration);

                // Check max_iterations (0 = unlimited)
                if (config.Options != null) {
                    var maxOpt = config.Options.FirstOrDefault(o => o.Key == "max_iterations");
                    if (maxOpt != null &&
                        int.TryParse(maxOpt.RawValue, out var maxIter) &&
                        maxIter > 0 &&
                        iteration >= maxIter) {
                        _stopRequested = true;
                    }
                }

                if (_stopRequested) break;

                var roundCompletedAt = _clock.UtcNow;
                await _onBeforeWait();
                if (_stopRequested) break;

                var waitStartedAt = _clock.UtcNow;
                var configuredDelay = TimeSpan.FromMinutes(config.IntervalMinutes);
                var nextAt = waitStartedAt + configuredDelay;
                _onWaiting(nextAt);
                var waitCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                _waitCts = waitCts;
                bool interrupted = false;
                try {
                    await _clock.Delay(configuredDelay, waitCts.Token);
                } catch (OperationCanceledException) when (!ct.IsCancellationRequested) {
                    // Wait interrupted by CancelLoopWait() — a queue item arrived; proceed to next iteration.
                    interrupted = true;
                } finally {
                    _waitCts = null;
                    waitCts.Dispose();
                }

                var iterStartedAt = _clock.UtcNow;
                var diag = new LoopBoundaryDiagnostics(
                    Iteration: iteration,
                    RoundCompletedAt: roundCompletedAt,
                    WaitStartedAt: waitStartedAt,
                    IterationStartedAt: iterStartedAt,
                    DelaySource: interrupted ? "queue-interrupt" : "configured",
                    ConfiguredDelay: configuredDelay,
                    ActualDelay: iterStartedAt - waitStartedAt,
                    QueueDrainOccurred: false);
                SquadDashTrace.Write("Loop", diag.BuildTraceMessage());
            }
        } catch (Exception ex) {
            firstPromptDispatch?.TrySetException(ex);
            if (_cts?.IsCancellationRequested != true) {
                LastTerminalException = ex;
                terminalError = ex is PlanRecoverySourceChangedException
                    ? $"Plan recovery paused: {ex.Message}"
                    : $"Loop stopped after an unexpected error: {ex.Message}";
            }
            SquadDashTrace.Write("Loop", $"RunLoopAsync unhandled: {ex}");
        } finally {
            if (firstPromptDispatch is { Task.IsCompleted: false })
            {
                firstPromptDispatch.TrySetException(
                    LastTerminalException ??
                    new InvalidOperationException(
                        "The loop stopped before its first provider turn was dispatched."));
            }
            try {
                await AfterStopAsync(terminalError is null && StopState != LoopStopState.Aborted);
            }
            catch (Exception ex) {
                LastTerminalException = ex;
                terminalError = $"Loop finalization failed: {ex.Message}";
                SquadDashTrace.Write("Loop", $"Ownership finalization failed: {ex}");
            }
            IsRunning = false;
            if (terminalError is not null) {
                ReportTerminalError(terminalError, ref terminalErrorReported);
            } else if (StopState == LoopStopState.Aborted) {
                if (!terminalErrorReported)
                    ReportTerminalError("Loop aborted.", ref terminalErrorReported);
            } else if (!terminalErrorReported) {
                _onStopped();
            }
        }
    }

    private void ReportTerminalError(string message, ref bool terminalErrorReported) {
        // Claim the terminal outcome before invoking host code. If that callback throws,
        // finally must not reinterpret the same run as a normal stop and emit a second,
        // contradictory terminal event.
        terminalErrorReported = true;
        try {
            _onError(message);
        } catch (Exception ex) {
            SquadDashTrace.Write(
                "Loop",
                $"Terminal error callback failed after '{message}': {ex}");
        }
    }

    /// <summary>
    /// Appends a HOST_COMMAND_JSON reference block to the loop instructions if the
    /// loop.md frontmatter declared any <c>commands</c>. AI invokes commands by
    /// appending a HOST_COMMAND_JSON block at the very end of its response.
    /// </summary>
    internal static string BuildAugmentedPrompt(string instructions, IReadOnlyList<string>? commands) {
        if (commands is null || commands.Count == 0)
            return instructions;

        var sb = new System.Text.StringBuilder(instructions);
        sb.AppendLine();
        sb.AppendLine();
        sb.AppendLine("---");
        sb.AppendLine("## SquadDash loop commands (available this iteration)");
        sb.AppendLine();
        sb.AppendLine("To invoke a SquadDash command, append a HOST_COMMAND_JSON block at the **very end** of your response (after all other content including <system_notification>):");
        sb.AppendLine();
        sb.AppendLine("```");
        sb.AppendLine("HOST_COMMAND_JSON:");
        sb.AppendLine("[");
        sb.AppendLine("  { \"command\": \"command_name\" }");
        sb.AppendLine("]");
        sb.AppendLine("```");
        sb.AppendLine();
        sb.AppendLine("Available commands this iteration:");
        sb.AppendLine();

        foreach (var cmd in commands) {
            switch (cmd.Trim().ToLowerInvariant()) {
                case "stop_loop":
                    sb.AppendLine("- **stop_loop** — Stops the loop after this iteration completes.");
                    break;
                case "start_loop":
                    sb.AppendLine("- **start_loop** — Starts (or restarts) the SquadDash native loop.");
                    break;
                default:
                    sb.AppendLine($"- **{cmd}**");
                    break;
            }
        }

        sb.AppendLine();
        sb.AppendLine("Only emit HOST_COMMAND_JSON when the condition for that command has been met. Do not emit it on every iteration.");
        return sb.ToString().TrimEnd();
    }

    private static string ExpandVariables(
        string text,
        LoopMdConfig config,
        int iteration,
        string? workspacePath,
        string? filterText = null,
        IReadOnlyList<string>? featureGroups = null,
        bool hostAssignsExactPlanTask = false) {
        // Conditional blocks must be evaluated before plain substitution so that {{key}}
        // tokens inside included blocks are resolved in the pass below.
        text = LoopMdParser.PreprocessConditionals(text, config.Options);

        // Option variables — replace {{key}} with the raw value from the options block.
        // Group-type options are UI-only headers with no substitutable value; skip them.
        if (config.Options != null)
            foreach (var opt in config.Options)
            {
                if (opt.Type == "group") continue;
                text = text.Replace($"{{{{{opt.Key}}}}}", opt.RawValue, StringComparison.Ordinal);
            }

        // System variables
        text = text.Replace("{{iteration}}", iteration.ToString(System.Globalization.CultureInfo.InvariantCulture), StringComparison.Ordinal);
        text = text.Replace("{{copilot_trailer}}", CopilotTrailer, StringComparison.Ordinal);
        text = text.Replace("{{workspace_path}}", workspacePath ?? string.Empty, StringComparison.Ordinal);
        text = text.Replace("{{build_command}}", DetectBuildCommand(workspacePath), StringComparison.Ordinal);
        text = text.Replace("{{feature_groups}}", BuildFeatureGroupsBlock(featureGroups), StringComparison.Ordinal);

        // [**FILTER**] — inject the task-filter instruction (bracket syntax, not {{...}}).
        text = text.Replace(
            "[**FILTER**]",
            BuildFilterInstruction(filterText, hostAssignsExactPlanTask),
            StringComparison.Ordinal);

        return text;
    }

    internal static string BuildFilterInstruction(string? filterText, bool hostAssignsExactPlanTask) =>
        hostAssignsExactPlanTask
            ? $"Approved plan ID: {filterText?.Trim() ?? string.Empty}. The host supplies the exact task for this iteration."
            : LoopMdParser.BuildFilterInstruction(filterText);

    internal static string BuildFeatureGroupsBlock(IReadOnlyList<string>? featureGroups) {
        if (featureGroups is null || featureGroups.Count == 0)
            return string.Empty;
        return string.Join("\n", featureGroups.Select(g => $"- {g}"));
    }

    internal static string DetectBuildCommand(string? workspacePath) {
        if (workspacePath == null || !Directory.Exists(workspacePath))
            return string.Empty;
        if (Directory.GetFiles(workspacePath, "*.sln").Length > 0 ||
            Directory.GetFiles(workspacePath, "*.csproj").Length > 0)
            return "dotnet build";
        if (File.Exists(Path.Combine(workspacePath, "package.json")))
            return "npm run build";
        if (File.Exists(Path.Combine(workspacePath, "Cargo.toml")))
            return "cargo build";
        if (File.Exists(Path.Combine(workspacePath, "go.mod")))
            return "go build ./...";
        if (File.Exists(Path.Combine(workspacePath, "Makefile")))
            return "make";
        return string.Empty;
    }
}
