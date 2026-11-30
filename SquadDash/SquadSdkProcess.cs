using System;
using System.Diagnostics.CodeAnalysis;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace SquadDash;

internal sealed record SquadSdkProcessResetEventArgs(
    int ProcessGeneration,
    bool HadActiveProcess,
    int PendingPromptCount,
    int PendingCancelCount,
    string Reason);

public sealed class SquadSdkProcess : IAsyncDisposable {
    private static readonly TimeSpan DefaultPromptInactivityTimeout = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan DefaultPromptTimeoutPollInterval = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan DefaultBridgeHealthProbeTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DefaultBackgroundCancelResponseTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan BridgeDeltaTraceInterval = TimeSpan.FromSeconds(1);
    private const string SessionResetEventType = "session_reset";
    private const int TracePreviewChars = 240;

    public event EventHandler<SquadSdkEvent>? EventReceived;
    public event EventHandler<string>? ErrorReceived;
    internal event EventHandler<SquadSdkProcessResetEventArgs>? ProcessReset;

    private readonly SemaphoreSlim _promptLock = new(1, 1);
    private readonly WorkstreamActivityTracker _workstreamActivity = new();
    private int _processFinalizations;
    private Exception? _processFinalizationFailure;
    internal string? ExecutionWorkstreamId { get; set; }
    internal string? ExecutionContextBoundaryId { get; set; }
    internal long ExecutionContextRevision { get; set; }
    private readonly Dictionary<string, string> _sessionWorkstreamOwners = new(StringComparer.Ordinal);

    internal bool IsExecutionIdle {
        get {
            lock (_stateLock)
                return _pendingRequests.Count == 0 && _pendingBackgroundCancels.Count == 0 &&
                    _pendingSteers.Count == 0 && _processFinalizations == 0 && _workstreamActivity.IsIdle;
        }
    }

    internal async Task WaitForExecutionIdleAsync() {
        while (!IsExecutionIdle) {
            lock (_stateLock) {
                if (_processFinalizationFailure is { } failure)
                    throw new InvalidOperationException("Bridge shutdown could not be finalized. Execution remains blocked.", failure);
            }
            await Task.Delay(25).ConfigureAwait(false);
        }
    }
    private readonly SemaphoreSlim _stdinWriteLock = new(1, 1);
    private readonly Func<ProcessStartInfo>? _processStartInfoFactory;
    private WorkstreamReviewSession? _contextReviewOwner;
    private readonly object _stateLock = new();
    private readonly Queue<string> _recentErrorLines = new();
    private readonly Dictionary<string, PendingBridgeRequest> _pendingRequests = new(StringComparer.Ordinal);
    private readonly HashSet<string> _sessionPreparationRequestIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingBackgroundCancelRequest> _pendingBackgroundCancels = new(StringComparer.Ordinal);
    private readonly Dictionary<string, TaskCompletionSource<bool>> _pendingBridgeHealthChecks = new(StringComparer.Ordinal);
    private readonly Dictionary<string, PendingSteerRequest> _pendingSteers = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SquadRuntimeBinding> _requestRuntimeBindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SquadRuntimeBinding> _sessionRuntimeBindings = new(StringComparer.Ordinal);
    private readonly Dictionary<string, SquadRuntimeBinding> _personalRequests = new(StringComparer.Ordinal);
    internal Func<SquadRuntimeBinding?>? RuntimeBindingProvider { get; set; }
    private readonly HashSet<string> _userAbortRequestIds = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string> _systemInterruptReasons = new(StringComparer.Ordinal);
    private readonly TimeSpan _promptInactivityTimeout;
    private readonly TimeSpan _promptTimeoutPollInterval;
    private readonly TimeSpan _bridgeHealthProbeTimeout;
    private readonly IWorkspacePaths? _workspacePaths;

    private bool _disposed;
    private Process? _activeProcess;
    private StreamWriter? _activeProcessInput;
    private Task? _outputReaderTask;
    private string? _activePromptRequestId;
    private int _processGeneration;
    private int _activeProcessGeneration;
    private DateTimeOffset _lastBridgeDeltaTraceAt = DateTimeOffset.Now;
    private int _pendingBridgeThinkingDeltaCount;
    private int _pendingBridgeThinkingDeltaChars;
    private int _pendingBridgeResponseDeltaCount;
    private int _pendingBridgeResponseDeltaChars;
    private int _suppressedConptyAttachConsoleStderrLines;

    /// <summary>
    /// Optional BYOK provider settings. When set (and <see cref="ByokProviderSettings.ProviderUrl"/> is
    /// non-empty), the corresponding <c>COPILOT_PROVIDER_*</c> environment variables are injected into
    /// the bridge child process, bypassing GitHub authentication entirely.
    /// Must be assigned before the bridge is first started.
    /// </summary>
    internal ByokProviderSettings? ByokProviderSettings { get; set; }

    /// <summary>
    /// Enables verbose diagnostics from the JavaScript bridge child process.
    /// </summary>
    internal bool BridgeDiagnosticsEnabled { get; set; }

    /// <summary>
    /// Optional GitHub Copilot model override passed to new SDK sessions. Null means
    /// the bridge lets the Copilot/Squad runtime choose automatically.
    /// </summary>
    internal string? CopilotDefaultModel { get; set; }

    /// <summary>
    /// Resolved model profile that determines the provider configuration and model for this bridge.
    /// When set, takes precedence over <see cref="ByokProviderSettings"/> and <see cref="CopilotDefaultModel"/>.
    /// </summary>
    internal ModelProfile? ActiveProfile { get; set; }

    /// <summary>
    /// Host-validated named-agent routes exposed to coordinator sessions. Each route carries the
    /// model/provider profile that must be used when that roster agent is launched.
    /// </summary>
    internal IReadOnlyList<SquadSdkNamedAgentRoute> NamedAgentRoutes { get; set; } = [];

    /// <summary>
    /// Optional host-resolved route for genuinely temporary workers. Null preserves the
    /// provider SDK's native task path; a value exposes SquadDash's routed temporary-agent
    /// tool so a category assignment can differ from the parent session.
    /// </summary>
    internal SquadSdkNamedAgentRoute? TemporaryAgentRoute { get; set; }

    internal SquadSdkProcess(IWorkspacePaths workspacePaths)
        : this(processStartInfoFactory: null, options: null, workspacePaths: workspacePaths) {
    }

    internal SquadSdkProcess(Func<ProcessStartInfo> processStartInfoFactory) {
        _processStartInfoFactory = processStartInfoFactory;
        _promptInactivityTimeout = DefaultPromptInactivityTimeout;
        _promptTimeoutPollInterval = DefaultPromptTimeoutPollInterval;
        _bridgeHealthProbeTimeout = DefaultBridgeHealthProbeTimeout;
    }

    internal static SquadSdkProcess CreateContextReviewProvider(WorkstreamReviewSession owner) {
        ContextReviewProvider.Validate(owner);
        return new SquadSdkProcess(() => ContextReviewProvider.CreateStartInfo(owner)) {
            _contextReviewOwner = owner
        };
    }

    private void RequireProviderOrControlledContextReview(string? workingDirectory = null) {
        if (_contextReviewOwner is not { } owner) {
            WorkstreamReviewSession.ThrowIfProviderExecutionForbidden();
            return;
        }
        ContextReviewProvider.Validate(owner);
        if (workingDirectory is not null &&
            !string.Equals(FileSystemPaths.Normalize(workingDirectory), owner.WorkspacePath, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException("Controlled context requests must stay in their isolated review workspace.");
    }

    internal SquadSdkProcess(
        Func<ProcessStartInfo>? processStartInfoFactory,
        SquadSdkProcessOptions? options,
        IWorkspacePaths? workspacePaths = null) {
        _processStartInfoFactory = processStartInfoFactory;
        _workspacePaths = workspacePaths;
        _promptInactivityTimeout = options?.PromptInactivityTimeout > TimeSpan.Zero
            ? options.PromptInactivityTimeout
            : DefaultPromptInactivityTimeout;
        _promptTimeoutPollInterval = options?.PromptTimeoutPollInterval > TimeSpan.Zero
            ? options.PromptTimeoutPollInterval
            : DefaultPromptTimeoutPollInterval;
        _bridgeHealthProbeTimeout = options?.BridgeHealthProbeTimeout > TimeSpan.Zero
            ? options.BridgeHealthProbeTimeout
            : DefaultBridgeHealthProbeTimeout;
    }

    public async Task RunPromptAsync(
        string prompt,
        string workingDirectory,
        string? sessionId = null,
        string? configDirectory = null,
        SquadSdkPlanDelegationGuard? planDelegationGuard = null) {
        RequireProviderOrControlledContextReview(workingDirectory);
        await RunBoundPromptAsync(prompt, workingDirectory, null, sessionId, configDirectory, planDelegationGuard)
            .ConfigureAwait(false);
    }

    internal async Task RunBoundPromptAsync(
        string prompt,
        string workingDirectory,
        SquadRuntimeBinding? expectedRuntimeBinding,
        string? sessionId = null,
        string? configDirectory = null,
        SquadSdkPlanDelegationGuard? planDelegationGuard = null) {
        RequireProviderOrControlledContextReview(workingDirectory);
        if (string.IsNullOrWhiteSpace(prompt))
            throw new ArgumentException("Prompt cannot be empty.", nameof(prompt));
        if (string.IsNullOrWhiteSpace(workingDirectory))
            throw new ArgumentException("Working directory cannot be empty.", nameof(workingDirectory));

        SquadDashTrace.Write(
            "Bridge",
            $"RunPromptAsync requested promptChars={prompt.Length} promptLines={CountLines(prompt)} " +
            $"promptPreview=\"{BuildTracePreview(prompt)}\" cwd={workingDirectory} sessionId={sessionId ?? "(new)"}");

        var runtimeBinding = expectedRuntimeBinding ?? CaptureRuntime(workingDirectory);
        runtimeBinding?.EnsureMatches(runtimeBinding.Candidate, workingDirectory);
        await _promptLock.WaitAsync().ConfigureAwait(false);
        try {
            ThrowIfDisposed();
            await RunPromptWithSessionRecoveryAsync(
                prompt,
                workingDirectory,
                sessionId,
                configDirectory,
                planDelegationGuard, runtimeBinding).ConfigureAwait(false);
        }
        finally {
            _promptLock.Release();
        }
    }

    public async Task<string> PrepareSessionAsync(
        string workingDirectory,
        string? sessionId = null,
        string? configDirectory = null) {
        RequireProviderOrControlledContextReview(workingDirectory);
        if (string.IsNullOrWhiteSpace(workingDirectory))
            throw new ArgumentException("Working directory cannot be empty.", nameof(workingDirectory));

        var runtimeBinding = CaptureRuntime(workingDirectory);
        if (!await _promptLock.WaitAsync(0).ConfigureAwait(false))
            throw new InvalidOperationException("Cannot prepare a provider session while another coordinator request is active. Retry after it finishes.");
        try {
            ThrowIfDisposed();
            var requestId = Guid.NewGuid().ToString("N");
            var request = new SquadSdkPrepareSessionRequest(
                workingDirectory,
                sessionId,
                configDirectory,
                requestId,
                Model: ResolveRequestModel(ActiveProfile?.Model ?? CopilotDefaultModel),
                ReasoningEffort: NormalizeReasoningEffort(ActiveProfile?.ReasoningEffort),
                NamedAgentRoutes: NamedAgentRoutes,
                TemporaryAgentRoute: TemporaryAgentRoute,
                ProfileId: ActiveProfile?.Id);
            var pending = await RunBridgeRequestOnceAsync(
                request,
                requestId,
                sessionId,
                allowRecoverableSessionReset: false, runtimeBinding).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(pending.PreparedSessionId))
                throw new InvalidOperationException("Session preparation completed without a session_ready response.");
            return pending.PreparedSessionId!;
        }
        finally {
            _promptLock.Release();
        }
    }

    public async Task RunNamedAgentDelegationAsync(
        string selectedOption,
        string targetAgentHandle,
        string workingDirectory,
        string? sessionId,
        string? configDirectory = null,
        string? approvalGroupContext = null) {
        WorkstreamReviewSession.ThrowIfProviderExecutionForbidden();
        if (string.IsNullOrWhiteSpace(selectedOption))
            throw new ArgumentException("Selected option cannot be empty.", nameof(selectedOption));
        if (string.IsNullOrWhiteSpace(targetAgentHandle))
            throw new ArgumentException("Target agent handle cannot be empty.", nameof(targetAgentHandle));
        if (string.IsNullOrWhiteSpace(workingDirectory))
            throw new ArgumentException("Working directory cannot be empty.", nameof(workingDirectory));
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("Named-agent delegation requires an active Squad session.", nameof(sessionId));

        SquadDashTrace.Write(
            "Bridge",
            $"RunNamedAgentDelegationAsync requested optionChars={selectedOption.Length} " +
            $"optionPreview=\"{BuildTracePreview(selectedOption)}\" targetAgent={targetAgentHandle} cwd={workingDirectory} sessionId={sessionId}");

        var runtimeBinding = CaptureRuntime(workingDirectory);
        await _promptLock.WaitAsync().ConfigureAwait(false);
        try {
            var requestId = Guid.NewGuid().ToString("N");
            var request = new SquadSdkDelegateRequest(
                selectedOption,
                targetAgentHandle,
                workingDirectory,
                sessionId,
                configDirectory,
                requestId,
                Model: ResolveRequestModel(ActiveProfile?.Model ?? CopilotDefaultModel),
                ApprovalGroupContext: approvalGroupContext,
                NamedAgentRoutes: NamedAgentRoutes,
                TemporaryAgentRoute: TemporaryAgentRoute,
                ProfileId: ActiveProfile?.Id);
            await RunBridgeRequestOnceAsync(
                request,
                requestId,
                sessionId,
                allowRecoverableSessionReset: false, runtimeBinding).ConfigureAwait(false);
        }
        finally {
            _promptLock.Release();
        }
    }

    public async Task RunNamedAgentDirectAsync(
        string targetAgentHandle,
        string selectedOption,
        string? handoffContext,
        string workingDirectory,
        string? coordinatorSessionId,
        string? configDirectory = null,
        string? approvalGroupContext = null) {
        WorkstreamReviewSession.ThrowIfProviderExecutionForbidden();
        if (string.IsNullOrWhiteSpace(targetAgentHandle))
            throw new ArgumentException("Target agent handle cannot be empty.", nameof(targetAgentHandle));
        if (string.IsNullOrWhiteSpace(selectedOption))
            throw new ArgumentException("Selected option cannot be empty.", nameof(selectedOption));
        if (string.IsNullOrWhiteSpace(workingDirectory))
            throw new ArgumentException("Working directory cannot be empty.", nameof(workingDirectory));

        SquadDashTrace.Write(
            "Bridge",
            $"RunNamedAgentDirectAsync targetAgent={targetAgentHandle} optionChars={selectedOption.Length} " +
            $"optionPreview=\"{BuildTracePreview(selectedOption)}\" handoffChars={handoffContext?.Length ?? 0} cwd={workingDirectory}");

        // Log the fully-evaluated prompt for diagnostic purposes (developer mode only)
        if (SquadDashEnvironment.IsDeveloperMode) {
            try {
                var logger = new CodeHealthPromptLogger(workingDirectory);
                var metadata = $"Task: {targetAgentHandle}\n" +
                              $"Timestamp: {DateTime.Now:yyyy-MM-dd HH:mm:ss}\n" +
                              $"Workspace: {workingDirectory}\n" +
                              $"Session ID: {coordinatorSessionId ?? "(none)"}\n" +
                              $"Handoff Context Length: {handoffContext?.Length ?? 0} chars\n" +
                              $"Prompt Length: {selectedOption.Length} chars";
                logger.LogPrompt(targetAgentHandle, selectedOption, metadata);
            }
            catch (Exception ex) {
                SquadDashTrace.Write("Bridge", $"Failed to log code health prompt: {ex.Message}");
            }
        }

        var runtimeBinding = CaptureRuntime(workingDirectory);
        await _promptLock.WaitAsync().ConfigureAwait(false);
        try {
            var requestId = Guid.NewGuid().ToString("N");
            var agentRoute = ResolveNamedAgentRoute(targetAgentHandle);
            var request = new SquadSdkNamedAgentRequest(
                targetAgentHandle,
                selectedOption,
                handoffContext,
                workingDirectory,
                coordinatorSessionId,
                configDirectory,
                requestId,
                Model: ResolveRequestModel(agentRoute?.Model ?? ActiveProfile?.Model ?? CopilotDefaultModel),
                ReasoningEffort: NormalizeReasoningEffort(agentRoute?.ReasoningEffort ?? ActiveProfile?.ReasoningEffort),
                ApprovalGroupContext: approvalGroupContext,
                AgentRoute: agentRoute,
                TemporaryAgentRoute: TemporaryAgentRoute);
            await RunBridgeRequestOnceAsync(
                request,
                requestId,
                sessionId: coordinatorSessionId,
                allowRecoverableSessionReset: false, runtimeBinding).ConfigureAwait(false);
        }
        finally {
            _promptLock.Release();
        }
    }

    /// <summary>
    /// Delivers a user update to an already-running provider session. This control
    /// path intentionally bypasses <see cref="_promptLock"/> so it can operate while
    /// the original prompt owns that lock.
    /// </summary>
    public async Task<SquadSdkSteerResult> SteerAsync(
        string sessionId,
        string steeringTurnId,
        string prompt) {
        WorkstreamReviewSession.ThrowIfProviderExecutionForbidden();
        if (string.IsNullOrWhiteSpace(sessionId))
            throw new ArgumentException("A live provider session is required.", nameof(sessionId));
        if (string.IsNullOrWhiteSpace(steeringTurnId))
            throw new ArgumentException("A live provider turn is required.", nameof(steeringTurnId));
        if (string.IsNullOrWhiteSpace(prompt))
            throw new ArgumentException("Steering prompt cannot be empty.", nameof(prompt));

        ThrowIfDisposed();
        var normalizedSessionId = sessionId.Trim();
        var normalizedSteeringTurnId = steeringTurnId.Trim();
        var requestId = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<SquadSdkSteerResult>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateLock) {
            if (_activeProcess is null || _activeProcessInput is null)
                throw new InvalidOperationException("The Squad bridge is not running.");
        }
        var runtimeBinding = CaptureSessionRuntime(normalizedSessionId);
        lock (_stateLock) {
            _pendingSteers[requestId] = new PendingSteerRequest(completion, runtimeBinding, normalizedSessionId);
        }

        SquadDashTrace.Write(
            "Bridge",
            $"SteerAsync requested requestId={requestId} sessionId={normalizedSessionId} steeringTurnId={normalizedSteeringTurnId} promptChars={prompt.Length} promptPreview=\"{BuildTracePreview(prompt)}\"");
        try {
            await SendBridgeRequestAsync(new SquadSdkSteerRequest(
                    normalizedSessionId,
                    normalizedSteeringTurnId,
                    prompt,
                    requestId), runtimeBinding)
                .ConfigureAwait(false);
            var result = await completion.Task.ConfigureAwait(false);
            runtimeBinding?.EnsureCurrent();
            return result;
        }
        finally {
            lock (_stateLock) {
                _pendingSteers.Remove(requestId);
            }
        }
    }

    private SquadSdkNamedAgentRoute? ResolveNamedAgentRoute(string targetAgentHandle) {
        var normalized = targetAgentHandle.Trim().TrimStart('@');
        return NamedAgentRoutes.FirstOrDefault(route =>
            string.Equals(route.Handle, normalized, StringComparison.OrdinalIgnoreCase));
    }

    private static int CountLines(string text)
    {
        if (string.IsNullOrEmpty(text))
            return 0;

        var lines = 1;
        foreach (var ch in text)
        {
            if (ch == '\n')
                lines++;
        }

        return lines;
    }

    private static string BuildTracePreview(string? text)
    {
        if (string.IsNullOrEmpty(text))
            return string.Empty;

        var normalized = text
            .Replace("\r", "\\r", StringComparison.Ordinal)
            .Replace("\n", "\\n", StringComparison.Ordinal);
        return normalized.Length <= TracePreviewChars
            ? normalized
            : normalized[..TracePreviewChars] + $"...(+{normalized.Length - TracePreviewChars} chars)";
    }

    private static string BuildSentRequestTrace<TRequest>(TRequest request, string payload)
    {
        var requestType = request?.GetType().Name ?? "(null)";
        return request switch
        {
            SquadSdkPromptRequest promptRequest =>
                $"Sent request type={promptRequest.Type} requestId={promptRequest.RequestId ?? "(none)"} " +
                $"payloadChars={payload.Length} promptChars={promptRequest.Prompt.Length} promptLines={CountLines(promptRequest.Prompt)} " +
                $"promptPreview=\"{BuildTracePreview(promptRequest.Prompt)}\" cwd={promptRequest.Cwd} sessionId={promptRequest.SessionId ?? "(new)"} " +
                $"namedAgentRoutes={promptRequest.NamedAgentRoutes?.Count ?? 0}",
            SquadSdkDelegateRequest delegateRequest =>
                $"Sent request type={delegateRequest.Type} requestId={delegateRequest.RequestId ?? "(none)"} " +
                $"payloadChars={payload.Length} selectedOptionChars={delegateRequest.SelectedOption.Length} " +
                $"targetAgent={delegateRequest.TargetAgent} cwd={delegateRequest.Cwd} sessionId={delegateRequest.SessionId} " +
                $"namedAgentRoutes={delegateRequest.NamedAgentRoutes?.Count ?? 0}",
            SquadSdkNamedAgentRequest namedAgentRequest =>
                $"Sent request type={namedAgentRequest.Type} requestId={namedAgentRequest.RequestId ?? "(none)"} " +
                $"payloadChars={payload.Length} selectedOptionChars={namedAgentRequest.SelectedOption.Length} " +
                $"handoffChars={namedAgentRequest.HandoffContext?.Length ?? 0} targetAgent={namedAgentRequest.TargetAgent} " +
                $"cwd={namedAgentRequest.Cwd} sessionId={namedAgentRequest.SessionId ?? "(new)"} " +
                $"profile={namedAgentRequest.AgentRoute?.ProfileAlias ?? "(coordinator-default)"} model={namedAgentRequest.Model ?? "(auto)"}",
            SquadSdkPrepareSessionRequest prepareSessionRequest =>
                $"Sent request type={prepareSessionRequest.Type} requestId={prepareSessionRequest.RequestId ?? "(none)"} " +
                $"payloadChars={payload.Length} cwd={prepareSessionRequest.Cwd} sessionId={prepareSessionRequest.SessionId ?? "(new)"} " +
                $"namedAgentRoutes={prepareSessionRequest.NamedAgentRoutes?.Count ?? 0}",
            SquadSdkSteerRequest steerRequest =>
                $"Sent request type={steerRequest.Type} requestId={steerRequest.RequestId} " +
                $"payloadChars={payload.Length} promptChars={steerRequest.Prompt.Length} " +
                $"promptPreview=\"{BuildTracePreview(steerRequest.Prompt)}\" sessionId={steerRequest.SessionId}",
            SquadSdkRcPromptBroadcastRequest rcPromptRequest =>
                $"Sent request type={rcPromptRequest.Type} payloadChars={payload.Length} textChars={rcPromptRequest.Text.Length} " +
                $"textPreview=\"{BuildTracePreview(rcPromptRequest.Text)}\"",
            _ => $"Sent request type={requestType} payloadChars={payload.Length}"
        };
    }

    private SquadRuntimeBinding? CaptureRuntime(string workingDirectory) {
        if (RuntimeBindingProvider is null)
            return null;
        var binding = RuntimeBindingProvider() ?? throw new SquadRuntimeChangedException();
        binding.EnsureMatches(binding.Candidate, workingDirectory);
        return binding;
    }

    private SquadRuntimeBinding? CaptureSessionRuntime(string sessionId) {
        SquadRuntimeBinding? binding;
        lock (_stateLock)
            _sessionRuntimeBindings.TryGetValue(sessionId, out binding);
        if (binding is null && RuntimeBindingProvider is not null)
            throw new SquadRuntimeChangedException();
        binding?.EnsureCurrent();
        return binding;
    }

    private async Task RunPromptWithSessionRecoveryAsync(
        string prompt,
        string workingDirectory,
        string? sessionId,
        string? configDirectory,
        SquadSdkPlanDelegationGuard? planDelegationGuard,
        SquadRuntimeBinding? runtimeBinding) {
        runtimeBinding?.EnsureCurrent();
        var effectiveSessionId = ResolvePromptSessionIdForProvider(sessionId);

        try {
            await RunPromptOnceAsync(
                prompt,
                workingDirectory,
                effectiveSessionId,
                configDirectory,
                planDelegationGuard,
                allowRecoverableSessionReset: !string.IsNullOrWhiteSpace(effectiveSessionId), runtimeBinding).ConfigureAwait(false);
        }
        catch (RecoverableSessionResetException ex) when (!string.IsNullOrWhiteSpace(effectiveSessionId)) {
            runtimeBinding?.EnsureCurrent();
            var retryUnavailableAutomaticModel =
                IsAutomaticCopilotModelSelected() && IsModelUnavailableError(ex.Message);
            var retryRejectedSessionBeforePromptAcceptance =
                !retryUnavailableAutomaticModel && ex.CanRetryPromptWithFreshSession;
            var retryWithFreshSession =
                retryUnavailableAutomaticModel || retryRejectedSessionBeforePromptAcceptance;
            SquadDashTrace.Write(
                "Bridge",
                retryUnavailableAutomaticModel
                    ? $"Session {effectiveSessionId} uses an unavailable model selected by Copilot auto; resetting the bridge and retrying once with a fresh automatic session. {ex.Message}"
                    : retryRejectedSessionBeforePromptAcceptance
                        ? $"Session {effectiveSessionId} was rejected before session_ready or prompt activity; resetting the bridge and retrying once with a fresh session. {ex.Message}"
                        : $"Session {effectiveSessionId} was rejected after session_ready or prompt activity; resetting bridge process without automatic fresh-session retry. {ex.Message}");
            ResetProcess();

            if (retryWithFreshSession) {
                EventReceived?.Invoke(this, new SquadSdkEvent {
                    Type = SessionResetEventType,
                    Message = retryUnavailableAutomaticModel
                        ? "Squad detected that the model pinned to this automatic session is no longer available. The transcript is being preserved while the prompt is retried once in a fresh automatic session."
                        : "Squad detected that the owned provider session was rejected before the prompt was accepted. The transcript is being preserved while the prompt is retried once in a fresh session."
                });

                await RunPromptOnceAsync(
                    prompt,
                    workingDirectory,
                    sessionId: null,
                    configDirectory,
                    planDelegationGuard,
                    allowRecoverableSessionReset: false, runtimeBinding).ConfigureAwait(false);
                return;
            }

            EventReceived?.Invoke(this, new SquadSdkEvent {
                Type = SessionResetEventType,
                Message = "Squad reset the rejected provider session context. Because session_ready or prompt activity had already occurred, the prompt was not retried automatically; rerun with a fresh session if you want to continue."
            });

            throw new InvalidOperationException(
                "The provider rejected the owned session context; automatic fresh-session fallback is disabled for this send.",
                ex);
        }
    }

    private string? ResolvePromptSessionIdForProvider(string? sessionId) {
        if (string.IsNullOrWhiteSpace(sessionId))
            return null;

        if (!ShouldStartFreshPromptSessionForLocalByok())
            return sessionId;

        SquadDashTrace.Write(
            "Bridge",
            $"Local BYOK provider active - starting a fresh SDK session instead of resuming {sessionId}.");
        return null;
    }

    private bool ShouldStartFreshPromptSessionForLocalByok() {
        if (ActiveProfile is { ProviderUrl.Length: > 0 } profile)
            return IsLocalProviderUrl(profile.ProviderUrl);

        if (ByokProviderSettings is not { ProviderUrl.Length: > 0 } byok)
            return false;

        return IsLocalProviderUrl(byok.ProviderUrl);
    }

    private bool IsAutomaticCopilotModelSelected() {
        if (ActiveProfile is { } profile) {
            var isCopilot = string.Equals(profile.ProviderType, "copilot", StringComparison.OrdinalIgnoreCase) ||
                            string.IsNullOrWhiteSpace(profile.ProviderUrl);
            return isCopilot && ResolveRequestModel(profile.Model) is null;
        }

        return ByokProviderSettings is null && ResolveRequestModel(CopilotDefaultModel) is null;
    }

    internal static bool IsModelUnavailableError(string? message) {
        if (string.IsNullOrWhiteSpace(message))
            return false;

        return message.Contains("model", StringComparison.OrdinalIgnoreCase) &&
               (message.Contains("is not available", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("model not found", StringComparison.OrdinalIgnoreCase) ||
                message.Contains("could not find or access model", StringComparison.OrdinalIgnoreCase));
    }

    internal static bool IsLocalProviderUrl(string? providerUrl) {
        if (!Uri.TryCreate(providerUrl, UriKind.Absolute, out var uri))
            return false;

        var host = uri.Host;
        return string.Equals(uri.Host, "localhost", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(uri.Host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(uri.Host, "::1", StringComparison.OrdinalIgnoreCase) ||
               uri.Port == 11434 ||
               host.Contains("ollama", StringComparison.OrdinalIgnoreCase);
    }

    private async Task RunPromptOnceAsync(
        string prompt,
        string workingDirectory,
        string? sessionId,
        string? configDirectory,
        SquadSdkPlanDelegationGuard? planDelegationGuard,
        bool allowRecoverableSessionReset,
        SquadRuntimeBinding? runtimeBinding = null) {
        var requestId = Guid.NewGuid().ToString("N");
        var request = new SquadSdkPromptRequest(
            prompt,
            workingDirectory,
            sessionId,
            configDirectory,
            requestId,
            Model: ResolveRequestModel(ActiveProfile?.Model ?? CopilotDefaultModel),
            ReasoningEffort: NormalizeReasoningEffort(ActiveProfile?.ReasoningEffort),
            NamedAgentRoutes: NamedAgentRoutes,
            TemporaryAgentRoute: TemporaryAgentRoute,
            PlanDelegationGuard: planDelegationGuard,
            ProfileId: ActiveProfile?.Id);
        await RunBridgeRequestOnceAsync(
            request,
            requestId,
            sessionId,
            allowRecoverableSessionReset, runtimeBinding).ConfigureAwait(false);
    }

    private async Task<PendingBridgeRequest> RunBridgeRequestOnceAsync<TRequest>(
        TRequest request,
        string requestId,
        string? sessionId,
        bool allowRecoverableSessionReset,
        SquadRuntimeBinding? runtimeBinding = null) {
        RequireProviderOrControlledContextReview();
        if (RuntimeBindingProvider is not null &&
             request is SquadSdkPromptRequest or SquadSdkDelegateRequest or SquadSdkNamedAgentRequest or SquadSdkPrepareSessionRequest or SquadSdkRunLoopRequest)
            runtimeBinding ??= RuntimeBindingProvider() ?? throw new SquadRuntimeChangedException();
        runtimeBinding?.EnsureCurrent();
        ClearRecentErrors();

        var completion = new TaskCompletionSource<BridgeRequestOutcome>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingRequest = new PendingBridgeRequest(
            completion,
            sessionId,
            allowRecoverableSessionReset,
            suppressSessionReadyPublication: request is SquadSdkPrepareSessionRequest);
        pendingRequest.WorkstreamStableId = ExecutionWorkstreamId;
        pendingRequest.ContextBoundaryId = ExecutionContextBoundaryId;
        pendingRequest.ContextRevision = ExecutionContextRevision;
        pendingRequest.IsLoop = request is SquadSdkRunLoopRequest;
        pendingRequest.RuntimeBinding = runtimeBinding;

        lock (_stateLock) {
            if (runtimeBinding is not null) {
                _requestRuntimeBindings[requestId] = runtimeBinding;
                if (sessionId is not null)
                    _sessionRuntimeBindings[sessionId] = runtimeBinding;
            }
            if (sessionId is not null && pendingRequest.WorkstreamStableId is { } owner)
                _sessionWorkstreamOwners[sessionId] = owner;
            _pendingRequests[requestId] = pendingRequest;
            if (request is SquadSdkPrepareSessionRequest)
                _sessionPreparationRequestIds.Add(requestId);
            _activePromptRequestId = requestId;
        }

        try {
            await SendBridgeRequestWithRestartAsync(request, pendingRequest, runtimeBinding).ConfigureAwait(false);
            pendingRequest.MarkActivity();
            var outcome = pendingRequest.IsLoop
                ? await pendingRequest.Completion.Task.ConfigureAwait(false)
                : await WaitForPromptOutcomeAsync(pendingRequest).ConfigureAwait(false);
            if (outcome == BridgeRequestOutcome.Aborted) {
                // A system interruption is more specific than the generic user-abort
                // signal. Prefer it even if both signals raced for the same request.
                if (TryRemoveSystemInterruptReason(requestId, out var interruptReason)) {
                    TryRemoveUserAbortRequestId(requestId);
                    throw new OperationCanceledException(interruptReason);
                }

                if (TryRemoveUserAbortRequestId(requestId))
                    throw new OperationCanceledException("Prompt aborted by user.");

                throw new OperationCanceledException("The Squad bridge reported the prompt was aborted without a local abort request.");
            }

            SquadDashTrace.Write("Bridge", "Prompt completed.");
            await WaitForInjectedBridgeToSettleAsync().ConfigureAwait(false);
            runtimeBinding?.EnsureCurrent();
            return pendingRequest;
        }
        finally {
            lock (_stateLock) {
                _pendingRequests.Remove(requestId);
                _userAbortRequestIds.Remove(requestId);
                _systemInterruptReasons.Remove(requestId);
                if (string.Equals(_activePromptRequestId, requestId, StringComparison.Ordinal))
                    _activePromptRequestId = null;
            }
        }
    }

    private async Task SendBridgeRequestWithRestartAsync<TRequest>(TRequest request, PendingBridgeRequest? pendingRequest = null,
        SquadRuntimeBinding? runtimeBinding = null) {
        RequireProviderOrControlledContextReview();
        runtimeBinding?.EnsureCurrent();
        Task? outputReaderTask = null;
        try {
            EnsureProcessStarted();
            lock (_stateLock) {
                outputReaderTask = _outputReaderTask;
            }
            await SendBridgeRequestAsync(request, runtimeBinding).ConfigureAwait(false);
        }
        catch (Exception ex) when (IsRecoverableWriteFailure(ex)) {
            // If the process exited before we could write (race condition with a fast-exiting
            // process), wait briefly for the output reader to flush any in-flight events before
            // deciding whether to restart. If the pending request is already resolved the process
            // handled it — no restart needed.
            if (outputReaderTask is not null) {
                try { await Task.WhenAny(outputReaderTask, Task.Delay(500)).ConfigureAwait(false); }
                catch { }
            }

            if (pendingRequest?.Completion.Task.IsCompleted == true) {
                SquadDashTrace.Write("Bridge", $"Prompt write failed but request already resolved; not restarting: {ex.Message}");
                return;
            }

            runtimeBinding?.EnsureCurrent();
            SquadDashTrace.Write("Bridge", $"Prompt write failed. Restarting bridge and retrying once: {ex.Message}");
            ResetProcess();
            EnsureProcessStarted();
            await SendBridgeRequestAsync(request, runtimeBinding).ConfigureAwait(false);
        }
    }

    private async Task<BridgeRequestOutcome> WaitForPromptOutcomeAsync(PendingBridgeRequest pendingRequest) {
        while (true) {
            var completedTask = await Task
                .WhenAny(pendingRequest.Completion.Task, Task.Delay(_promptTimeoutPollInterval))
                .ConfigureAwait(false);
            if (completedTask == pendingRequest.Completion.Task)
                return await pendingRequest.Completion.Task.ConfigureAwait(false);

            var idleFor = pendingRequest.GetInactivityDuration(DateTimeOffset.UtcNow);
            if (idleFor < _promptInactivityTimeout)
                continue;

            var lastActivityAt = pendingRequest.GetLastActivityAt();
            SquadDashTrace.Write(
                "Bridge",
                $"Bridge inactivity check reached after {idleFor.TotalSeconds:0}s. lastActivityAt={lastActivityAt:O}. Probing bridge health.");
            if (await ProbeBridgeHealthAsync().ConfigureAwait(false)) {
                if (pendingRequest.Completion.Task.IsCompleted)
                    return await pendingRequest.Completion.Task.ConfigureAwait(false);

                pendingRequest.MarkActivity();
                SquadDashTrace.Write(
                    "Bridge",
                    "Bridge responded to the inactivity health check; the active request remains governed by its request-tree inactivity lease.");
                continue;
            }

            SquadDashTrace.Write(
                "Bridge",
                $"Prompt inactivity timeout reached after {idleFor.TotalSeconds:0}s. lastActivityAt={lastActivityAt:O}. Bridge health check did not respond; restarting bridge process.");
            ResetProcess();
            throw new TimeoutException(BuildFailureMessage(
                $"Timed out waiting for Squad to finish responding after {_promptInactivityTimeout.TotalSeconds:0} seconds without bridge activity; the bridge health check did not respond."));
        }
    }

    private async Task<bool> ProbeBridgeHealthAsync() {
        var requestId = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (_stateLock) {
            if (_activeProcess is null || _activeProcessInput is null)
                return false;
            _pendingBridgeHealthChecks[requestId] = completion;
        }

        try {
            await SendBridgeRequestAsync(new SquadSdkHealthCheckRequest(requestId)).ConfigureAwait(false);
            var completed = await Task.WhenAny(
                completion.Task,
                Task.Delay(_bridgeHealthProbeTimeout)).ConfigureAwait(false);
            return completed == completion.Task && await completion.Task.ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException) {
            SquadDashTrace.Write("Bridge", $"Bridge health check failed: {ex.Message}");
            return false;
        }
        finally {
            lock (_stateLock) {
                _pendingBridgeHealthChecks.Remove(requestId);
            }
        }
    }

    private void EnsureProcessStarted(SquadRuntimeBinding? runtimeBinding = null) {
        RequireProviderOrControlledContextReview();
        runtimeBinding?.EnsureCurrent();
        Process? staleProcess = null;

        lock (_stateLock) {
            if (_activeProcess is not null) {
                try {
                    if (!_activeProcess.HasExited && _activeProcessInput is not null)
                        return;
                }
                catch {
                }

                staleProcess = _activeProcess;
                _activeProcess = null;
                _activeProcessInput = null;
                _outputReaderTask = null;
                if (_activePromptRequestId is null)
                    _pendingRequests.Clear();
            }
        }

        if (staleProcess is not null)
            TryKill(staleProcess);

        var startInfo = _processStartInfoFactory?.Invoke() ?? BuildValidatedDefaultStartInfo();
        runtimeBinding?.EnsureCurrent();
        var process = new Process {
            StartInfo = startInfo,
            EnableRaisingEvents = true
        };

        process.ErrorDataReceived += (_, e) => {
            if (string.IsNullOrWhiteSpace(e.Data))
                return;

            if (IsBridgeDiagnosticStderr(e.Data)) {
                SquadDashTrace.Write("Bridge", $"diagnostic: {e.Data}");
                return;
            }

            if (ShouldSuppressBridgeStderr(e.Data)) {
                if (IsConptyAttachConsoleStart(e.Data))
                    SquadDashTrace.Write("Bridge", "suppressed benign node-pty AttachConsole stderr block.");
                return;
            }

            if (!IsBenignBridgeStderr(e.Data))
                EnqueueError(e.Data);

            SquadDashTrace.Write("Bridge", $"stderr: {e.Data}");
            ErrorReceived?.Invoke(this, e.Data);
        };

        process.Exited += (_, _) => HandleProcessExited(process);

        var startSw = Stopwatch.StartNew();
        var processStarted = false;
        try {
            processStarted = process.Start();
            if (!processStarted)
                throw new InvalidOperationException("Failed to start Squad SDK process.");
        }
        finally {
            if (!processStarted)
                process.Dispose();
        }
        startSw.Stop();

        process.BeginErrorReadLine();
        var processGeneration = Interlocked.Increment(ref _processGeneration);
        var readerTask = Task.Run(() => ReadOutputLoopAsync(process, processGeneration));

        lock (_stateLock) {
            _activeProcess = process;
            _activeProcessGeneration = processGeneration;
            _activeProcessInput = process.StandardInput;
            _outputReaderTask = readerTask;
        }

        SquadDashTrace.Write(
            "Bridge",
            $"Started persistent bridge process pid={process.Id} generation={processGeneration} in {startSw.ElapsedMilliseconds}ms. {SquadDashRuntimeStamp.BuildBridgeStamp()}");
    }

    /// <summary>
    /// Returns the full path to <c>node.exe</c> to use when starting the Squad SDK bridge.
    /// </summary>
    /// <remarks>
    /// When SquadDash is launched via the Windows Explorer context-menu ("Open SquadDash Here")
    /// the child process inherits Explorer's stripped-down PATH, which often omits the
    /// Node.js installation directory even when Node.js is correctly installed system-wide.
    /// Using a bare <c>"node"</c> as <see cref="ProcessStartInfo.FileName"/> therefore fails
    /// silently.  This method probes all three PATH scopes (Process → User → Machine) as well
    /// as the well-known install locations used by the Node.js Windows installer, nvm-windows,
    /// Volta, and fnm, before falling back to the bare name.
    /// </remarks>
    private static string ResolveNodeExecutablePath() {
        // 1. Check well-known install directories first so we can avoid even touching
        //    PATH when the standard installer location is present.
        var pf    = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        var pfx86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        var appData      = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        var localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);

        var wellKnownCandidates = new[] {
            Path.Combine(pf,    "nodejs",       "node.exe"),
            Path.Combine(pfx86, "nodejs",       "node.exe"),
            Path.Combine(appData,      "nvm",         "node.exe"),
            Path.Combine(localAppData, "Volta", "bin", "node.exe"),
            Path.Combine(localAppData, "fnm",          "node.exe"),
        };

        foreach (var candidate in wellKnownCandidates) {
            if (File.Exists(candidate)) {
                SquadDashTrace.Write("Bridge", $"Resolved node.exe via well-known path: {candidate}");
                return candidate;
            }
        }

        // 2. Walk all three PATH scopes (Process, User, Machine) so we pick up any
        //    custom or version-manager-managed Node.js that may not be inherited by the
        //    current process (common in Explorer-spawned shell extensions).
        foreach (var scope in new[] {
                     EnvironmentVariableTarget.Process,
                     EnvironmentVariableTarget.User,
                     EnvironmentVariableTarget.Machine
                 }) {
            var pathValue = Environment.GetEnvironmentVariable("PATH", scope);
            if (string.IsNullOrWhiteSpace(pathValue))
                continue;

            foreach (var rawDir in pathValue.Split(
                         Path.PathSeparator,
                         StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)) {
                var dir = rawDir.Trim().Trim('"');
                if (string.IsNullOrWhiteSpace(dir))
                    continue;

                var nodeExe = Path.Combine(dir, "node.exe");
                if (File.Exists(nodeExe)) {
                    SquadDashTrace.Write("Bridge", $"Resolved node.exe via PATH ({scope}): {nodeExe}");
                    return nodeExe;
                }
            }
        }

        // 3. Fall back to the bare name — the OS will resolve it using the inherited PATH.
        //    This preserves backward-compatibility for non-standard Node.js installations.
        SquadDashTrace.Write("Bridge", "node.exe not found in well-known locations or PATH scopes; falling back to bare 'node'.");
        return "node";
    }

    private ProcessStartInfo BuildValidatedDefaultStartInfo() {
        var startInfo = BuildDefaultStartInfo();
        var prerequisite = SquadBridgePrerequisites.ValidateAsync(startInfo.FileName, new SystemProcessRunner())
            .GetAwaiter().GetResult();
        if (!prerequisite.Success)
            throw new InvalidOperationException(prerequisite.Message);
        var compatibilityResult = SquadRuntimeCompatibility.Repair(startInfo.WorkingDirectory, "Bundled Squad SDK");
        if (!compatibilityResult.Success)
            throw new InvalidOperationException(compatibilityResult.ToDisplayText());
        return startInfo;
    }

    private ProcessStartInfo BuildDefaultStartInfo() {
        WorkstreamReviewSession.ThrowIfProviderExecutionForbidden();
        var sdkDirectory = _workspacePaths?.SquadSdkDirectory
            ?? throw new InvalidOperationException("WorkspacePaths not configured");
        var bridgeScriptPath = ResolveBridgeScriptPath(sdkDirectory);

        var psi = new ProcessStartInfo {
            FileName = ResolveNodeExecutablePath(),
            WorkingDirectory = sdkDirectory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8
        };
        psi.ArgumentList.Add(bridgeScriptPath);

        if (ActiveProfile is { ProviderUrl: { Length: > 0 } } activeProfile) {
            PopulateProfileEnvironment(psi, activeProfile);
        } else if (ByokProviderSettings is { ProviderUrl: { Length: > 0 } providerUrl } byok) {
            var normalizedProviderUrl = ByokProviderSettings.NormalizeProviderUrl(providerUrl) ?? providerUrl;
            psi.EnvironmentVariables["COPILOT_PROVIDER_BASE_URL"] = normalizedProviderUrl;

            if (!string.IsNullOrEmpty(byok.Model))
                psi.EnvironmentVariables["COPILOT_PROVIDER_MODEL_ID"] = byok.Model;

            if (!string.IsNullOrEmpty(byok.ProviderType))
                psi.EnvironmentVariables["COPILOT_PROVIDER_TYPE"] = byok.ProviderType;

            var wireApi = ResolveByokWireApi(byok);
            if (!string.IsNullOrEmpty(wireApi))
                psi.EnvironmentVariables["COPILOT_PROVIDER_WIRE_API"] = wireApi;

            if (!string.IsNullOrEmpty(byok.ApiKey))
                psi.EnvironmentVariables["COPILOT_PROVIDER_API_KEY"] = byok.ApiKey;

            if (byok.OfflineMode)
                psi.EnvironmentVariables["COPILOT_OFFLINE"] = "true";

            SquadDashTrace.Write("Bridge",
                $"BYOK active — url={normalizedProviderUrl} model={byok.Model ?? "(none)"} type={byok.ProviderType ?? "(default)"} wireApi={wireApi ?? "(default)"} apiKey={(string.IsNullOrEmpty(byok.ApiKey) ? "not set" : "set")} offline={byok.OfflineMode}");
        } else {
            SquadDashTrace.Write("Bridge", "BYOK not configured — using default GitHub Copilot provider.");
        }

        if (BridgeDiagnosticsEnabled || string.Equals(
                Environment.GetEnvironmentVariable("SQUADDASH_BRIDGE_DIAGNOSTICS"),
                "true",
                StringComparison.OrdinalIgnoreCase)) {
            psi.EnvironmentVariables["SQUADDASH_BRIDGE_DIAGNOSTICS"] = "true";
        }

        var applicationRoot = _workspacePaths?.ApplicationRoot
            ?? throw new InvalidOperationException("WorkspacePaths not configured");
        psi.EnvironmentVariables["SQUADDASH_APP_ROOT"] = applicationRoot;
        psi.EnvironmentVariables["SQUADDASH_RESTART_REQUEST_PATH"] =
            new RestartCoordinatorStateStore().GetRequestPathForWatcher(applicationRoot);

        return psi;
    }

    internal static string? ResolveByokWireApi(ByokProviderSettings byok) {
        var detected = ByokProviderSettings.DetectWireApiFromProviderUrl(
            byok.ProviderUrl,
            byok.ProviderType);
        if (detected is not null)
            return detected;

        if (!string.Equals(byok.ProviderType, "openai", StringComparison.OrdinalIgnoreCase))
            return null;

        if (!Uri.TryCreate(byok.ProviderUrl, UriKind.Absolute, out var uri))
            return null;

        var host = uri.Host;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase) ||
            uri.Port == 11434 ||
            host.Contains("ollama", StringComparison.OrdinalIgnoreCase)) {
            return "completions";
        }

        return null;
    }

    internal static string? ResolveProfileWireApi(ModelProfile profile) {
        var configured = profile.WireApi?.Trim().ToLowerInvariant();
        if (configured is "responses" or "completions")
            return configured;

        var detected = ByokProviderSettings.DetectWireApiFromProviderUrl(
            profile.ProviderUrl,
            profile.ProviderType);
        if (detected is not null)
            return detected;

        if (!string.Equals(profile.ProviderType, "openai", StringComparison.OrdinalIgnoreCase))
            return null;

        if (!Uri.TryCreate(profile.ProviderUrl, UriKind.Absolute, out var uri))
            return null;

        var host = uri.Host;
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "127.0.0.1", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(host, "::1", StringComparison.OrdinalIgnoreCase) ||
            uri.Port == 11434 ||
            host.Contains("ollama", StringComparison.OrdinalIgnoreCase)) {
            return "completions";
        }

        return null;
    }

    internal static SquadSdkNamedAgentRoute BuildNamedAgentRoute(
        string handle,
        string displayName,
        string? role,
        string? charterContent,
        ModelProfile? profile) {
        var isCopilot = profile is null ||
                        string.Equals(profile.ProviderType, "copilot", StringComparison.OrdinalIgnoreCase);
        var model = ResolveRequestModel(profile?.Model);
        SquadSdkProviderConfiguration? provider = null;
        if (!isCopilot && !string.IsNullOrWhiteSpace(profile?.ProviderUrl)) {
            provider = new SquadSdkProviderConfiguration(
                ByokProviderSettings.NormalizeProviderUrl(profile.ProviderUrl) ?? profile.ProviderUrl,
                profile.ProviderType,
                ResolveProfileWireApi(profile),
                ApplicationSettingsStore.DecryptSettingValue(profile.ApiKey));
        }

        return new SquadSdkNamedAgentRoute(
            handle.Trim().TrimStart('@').ToLowerInvariant(),
            displayName.Trim(),
            string.IsNullOrWhiteSpace(role) ? null : role.Trim(),
            string.IsNullOrWhiteSpace(charterContent) ? null : charterContent.Trim(),
            string.IsNullOrWhiteSpace(model) ? null : model.Trim(),
            NormalizeReasoningEffort(profile?.ReasoningEffort),
            provider,
            profile?.Id,
            profile?.Alias);
    }

    internal static SquadSdkNamedAgentRoute? BuildTemporaryAgentRoute(ModelProfile? profile) {
        if (profile is null)
            return null;

        return BuildNamedAgentRoute(
            "temporary-agent",
            "Temporary Agent",
            "General-purpose temporary worker",
            charterContent: null,
            profile);
    }

    internal static string? NormalizeReasoningEffort(string? reasoningEffort) {
        var normalized = reasoningEffort?.Trim();
        if (string.IsNullOrWhiteSpace(normalized) ||
            string.Equals(normalized, "Auto", StringComparison.OrdinalIgnoreCase))
            return null;

        if (string.Equals(normalized, "low", StringComparison.OrdinalIgnoreCase))
            return "low";
        if (string.Equals(normalized, "medium", StringComparison.OrdinalIgnoreCase))
            return "medium";
        if (string.Equals(normalized, "high", StringComparison.OrdinalIgnoreCase))
            return "high";
        if (string.Equals(normalized, "max", StringComparison.OrdinalIgnoreCase))
            return "max";

        return normalized;
    }

    internal static string? ResolveRequestModel(string? model) {
        var normalized = model?.Trim();
        return string.IsNullOrWhiteSpace(normalized) ||
               string.Equals(normalized, "auto", StringComparison.OrdinalIgnoreCase)
            ? null
            : normalized;
    }

    /// <summary>
    /// Populates <c>COPILOT_PROVIDER_*</c> environment variables on <paramref name="psi"/>
    /// from the resolved <paramref name="profile"/>. Only sets variables for non-empty values.
    /// </summary>
    internal static void PopulateProfileEnvironment(ProcessStartInfo psi, ModelProfile profile) {
        var providerUrl = ByokProviderSettings.NormalizeProviderUrl(profile.ProviderUrl) ?? profile.ProviderUrl;
        psi.EnvironmentVariables["COPILOT_PROVIDER_BASE_URL"] = providerUrl;

        if (!string.IsNullOrEmpty(profile.Model))
            psi.EnvironmentVariables["COPILOT_PROVIDER_MODEL_ID"] = profile.Model;

        if (!string.IsNullOrEmpty(profile.ProviderType))
            psi.EnvironmentVariables["COPILOT_PROVIDER_TYPE"] = profile.ProviderType;

        var wireApi = ResolveProfileWireApi(profile);
        if (!string.IsNullOrEmpty(wireApi))
            psi.EnvironmentVariables["COPILOT_PROVIDER_WIRE_API"] = wireApi;

        if (!string.IsNullOrEmpty(profile.ApiKey))
            psi.EnvironmentVariables["COPILOT_PROVIDER_API_KEY"] = profile.ApiKey;

        if (profile.OfflineMode)
            psi.EnvironmentVariables["COPILOT_OFFLINE"] = "true";

        SquadDashTrace.Write("Bridge",
            $"ActiveProfile — url={providerUrl} model={profile.Model ?? "(none)"} type={profile.ProviderType ?? "(default)"} wireApi={wireApi ?? "(default)"} apiKey={(string.IsNullOrEmpty(profile.ApiKey) ? "not set" : "set")} offline={profile.OfflineMode}");
    }

    private static string ResolveBridgeScriptPath(string sdkDirectory) {
        var bridgeScriptPath = Path.Combine(sdkDirectory, "runPrompt.js");
        if (Directory.Exists(sdkDirectory) && !File.Exists(bridgeScriptPath)) {
            var sourcePath = Path.Combine(sdkDirectory, "runPrompt.ts");
            var buildHint = File.Exists(sourcePath)
                ? $"Run npm run build in {sdkDirectory} to regenerate the Squad SDK bridge."
                : "Rebuild or reinstall SquadDash so the Squad SDK bridge files are present.";

            throw new InvalidOperationException(
                $"Squad SDK bridge script was not found at {bridgeScriptPath}. {buildHint}");
        }

        return bridgeScriptPath;
    }

    private async Task SendBridgeRequestAsync<TRequest>(TRequest request, SquadRuntimeBinding? runtimeBinding = null) {
        RequireProviderOrControlledContextReview();
        if (request is SquadSdkSteerRequest steer) {
            runtimeBinding ??= CaptureSessionRuntime(steer.SessionId);
        }
        else if ((runtimeBinding is not null || RuntimeBindingProvider is not null) &&
                 request is SquadSdkPromptRequest or SquadSdkDelegateRequest or SquadSdkNamedAgentRequest or SquadSdkPrepareSessionRequest or SquadSdkRunLoopRequest) {
            runtimeBinding ??= RuntimeBindingProvider?.Invoke() ?? throw new SquadRuntimeChangedException();
        }

        await _stdinWriteLock.WaitAsync().ConfigureAwait(false);
        try {
            // Reobserve after queued writers, not before waiting: workspace ownership can change without a CLI switch.
            var outgoing = BuildRuntimeBoundRequest(request!, runtimeBinding);
            var payload = JsonSerializer.Serialize(outgoing);
            runtimeBinding?.EnsureCurrent();
            StreamWriter? input;
            lock (_stateLock) {
                input = _activeProcessInput;
            }

            if (input is null)
                throw new InvalidOperationException("The Squad bridge is not running.");

            await input.WriteLineAsync(payload).ConfigureAwait(false);
            await input.FlushAsync().ConfigureAwait(false);
            SquadDashTrace.Write("Bridge", BuildSentRequestTrace(request, payload));
        }
        catch (Exception ex) when (ex is not SquadRuntimeChangedException &&
                                   ex is IOException or ObjectDisposedException or InvalidOperationException) {
            throw new InvalidOperationException("Failed to write to the Squad bridge.", ex);
        }
        finally {
            _stdinWriteLock.Release();
        }
    }

    internal static object BuildRuntimeBoundRequest(object request, SquadRuntimeBinding? binding) {
        var cwd = request switch {
            SquadSdkPromptRequest prompt => prompt.Cwd,
            SquadSdkDelegateRequest delegation => delegation.Cwd,
            SquadSdkNamedAgentRequest named => named.Cwd,
            SquadSdkPrepareSessionRequest prepare => prepare.Cwd,
            SquadSdkRunLoopRequest loop => loop.Cwd,
            SquadSdkSteerRequest => binding?.WorkspaceDirectory ?? string.Empty,
            _ => null
        };
        if (cwd is null)
            return request;
        binding = SquadBridgePromptBuilder.RefreshCastingBinding(binding, cwd);
        var protectCasting = binding?.ProtectCasting != false;
        // Unbound steering inherits its existing bridge session's resolved paths.
        // All workspace-bearing routes resolve linked/external state in the host, not from the prompt.
        var teamRoot = string.IsNullOrWhiteSpace(cwd) ? null
            : SquadWorkspaceLayoutResolver.ResolveTeamFilePath(cwd);
        string[]? protectedPaths = teamRoot is null ? null : [
            Path.Combine(teamRoot, "casting", "registry.json"),
            Path.Combine(teamRoot, "casting", "history.json"),
            Path.Combine(teamRoot, "casting", "policy.json")
        ];
        var instruction = SquadBridgePromptBuilder.CastingInstruction(binding);
        string AppendInstruction(string text) => string.IsNullOrEmpty(instruction)
            ? text : text + Environment.NewLine + instruction;
        return request switch {
            SquadSdkPromptRequest prompt => prompt with {
                ProtectCasting = protectCasting, CastingTeamRoot = teamRoot, CastingProtectedPaths = protectedPaths,
                Prompt = AppendInstruction(prompt.Prompt) },
            SquadSdkDelegateRequest delegation => delegation with {
                ProtectCasting = protectCasting, CastingTeamRoot = teamRoot, CastingProtectedPaths = protectedPaths,
                SelectedOption = AppendInstruction(delegation.SelectedOption) },
            SquadSdkNamedAgentRequest named => named with {
                ProtectCasting = protectCasting, CastingTeamRoot = teamRoot, CastingProtectedPaths = protectedPaths,
                SelectedOption = AppendInstruction(named.SelectedOption) },
            SquadSdkSteerRequest steer => steer with {
                ProtectCasting = protectCasting, CastingTeamRoot = teamRoot, CastingProtectedPaths = protectedPaths,
                Prompt = AppendInstruction(steer.Prompt) },
            SquadSdkPrepareSessionRequest prepare => prepare with {
                ProtectCasting = protectCasting, CastingTeamRoot = teamRoot, CastingProtectedPaths = protectedPaths },
            SquadSdkRunLoopRequest loop => loop with {
                ProtectCasting = protectCasting, CastingTeamRoot = teamRoot, CastingProtectedPaths = protectedPaths },
            _ => request
        };
    }

    private async Task ReadOutputLoopAsync(Process process, int processGeneration) {
        try {
            while (true) {
                string? line = await process.StandardOutput.ReadLineAsync().ConfigureAwait(false);
                if (line is null)
                    break;

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                try {
                    var evt = JsonSerializer.Deserialize<SquadSdkEvent>(
                        line,
                        new JsonSerializerOptions {
                            PropertyNameCaseInsensitive = true
                        });

                    if (evt is null)
                        continue;

                    evt.BridgeProcessGeneration = processGeneration;
                    TraceReceivedEvent(evt);
                    HandleBridgeEvent(evt);
                }
                catch {
                    SquadDashTrace.Write("Bridge", $"Received non-json stdout line: {line}");
                    ErrorReceived?.Invoke(this, "[non-json] " + line);
                }
            }
        }
        catch (Exception ex) {
            SquadDashTrace.Write("Bridge", $"stdout reader failed: {ex}");
            ErrorReceived?.Invoke(this, ex.Message);
            TryKill(process);
        }
    }

    private void HandleBridgeEvent(SquadSdkEvent evt) {
        if (evt.Type is "personal_agents_listed" or "personal_init_done" or "personal_error") {
            SquadRuntimeBinding? binding;
            lock (_stateLock) {
                if (evt.RequestId is null || !_personalRequests.Remove(evt.RequestId, out binding)) {
                    SquadDashTrace.Write("Bridge", "Discarding an unbound Personal Squad result.");
                    return;
                }
            }
            if (!binding.IsCurrent()) {
                EventReceived?.Invoke(this, new SquadSdkEvent {
                    Type = "personal_error", RequestId = evt.RequestId,
                    Message = SquadRuntimeBinding.StaleMessage
                });
                return;
            }
            evt.RuntimeBinding = binding;
        }
        _workstreamActivity.Observe(evt);
        if (TryCompleteBridgeHealthCheck(evt))
            return;

        if (TryCompleteSteer(evt))
            return;

        var backgroundCancelHandled = TryCompleteBackgroundCancel(evt);

        var pendingRequest = ResolvePendingRequest(evt);
        if (evt.RequestId is not null && pendingRequest is not null) {
            evt.WorkstreamContextBoundaryId = pendingRequest.ContextBoundaryId;
            evt.WorkstreamContextRevision = pendingRequest.ContextRevision;
        }
        bool suppressPreparationPublication;
        lock (_stateLock) {
            if (evt.RequestId is { } requestId && _requestRuntimeBindings.TryGetValue(requestId, out var requestBinding))
                evt.RuntimeBinding = requestBinding;
            else if (evt.SessionId is { } sessionId && _sessionRuntimeBindings.TryGetValue(sessionId, out var sessionBinding))
                evt.RuntimeBinding = sessionBinding;
            evt.RuntimeBinding ??= pendingRequest?.RuntimeBinding;
            var boundSession = evt.Type switch {
                "session_ready" => evt.SessionId,
                "subagent_session_ready" => evt.ProviderSessionId,
                _ => null
            };
            if (boundSession is not null && evt.RuntimeBinding is { } runtimeBinding)
                _sessionRuntimeBindings[boundSession] = runtimeBinding;
            if (evt.SessionId is { } eventSession &&
                _sessionWorkstreamOwners.TryGetValue(eventSession, out var sessionOwner))
                evt.WorkstreamStableId = sessionOwner;
            else if (evt.RequestId is not null)
                evt.WorkstreamStableId = pendingRequest?.WorkstreamStableId;
            if (evt.Type == "session_ready" && evt.SessionId is { } readySession &&
                pendingRequest?.WorkstreamStableId is { } readyOwner)
                _sessionWorkstreamOwners[readySession] = evt.WorkstreamStableId = readyOwner;
            suppressPreparationPublication = pendingRequest?.SuppressSessionReadyPublication == true ||
                (evt.RequestId is not null && _sessionPreparationRequestIds.Contains(evt.RequestId));
        }
        // Retain the distinction when a loop's iteration completion is queued for UI delivery.
        evt.IsLoopIterationDone = evt.Type == "done" && pendingRequest?.IsLoop == true;
        var publication = evt.ForCurrentRuntime();
        if (!ReferenceEquals(publication, evt)) {
            if (publication is not null)
                EventReceived?.Invoke(this, publication);
            pendingRequest?.MarkActivity();
            if (evt.Type is "done" && pendingRequest?.IsLoop != true ||
                evt.Type is "loop_stopped" or "aborted" or "error" or "loop_error")
                pendingRequest?.Completion.TrySetException(new SquadRuntimeChangedException());
            return;
        }
        var isRecoverableSessionReset =
            pendingRequest is not null &&
            string.Equals(evt.Type, "error", StringComparison.Ordinal) &&
            pendingRequest.AllowRecoverableSessionReset &&
            (ShouldResetSessionAndRetry(pendingRequest.SessionId, evt.Message) ||
             (IsAutomaticCopilotModelSelected() &&
              !pendingRequest.HasObservablePromptActivity &&
              IsModelUnavailableError(evt.Message)));
        string? sessionReadyMismatchMessage = null;
        var hasSessionReadyMismatch =
            pendingRequest is not null &&
            TryBuildSessionReadyMismatchMessage(pendingRequest, evt, out sessionReadyMismatchMessage);

        if ((!backgroundCancelHandled || string.Equals(evt.Type, "background_task_cancelled", StringComparison.Ordinal)) &&
            !isRecoverableSessionReset &&
            !hasSessionReadyMismatch &&
            !string.Equals(evt.Type, "aborted", StringComparison.Ordinal) &&
            !suppressPreparationPublication)
            EventReceived?.Invoke(this, evt);

        if (pendingRequest is null)
            return;

        pendingRequest.MarkActivity();
        pendingRequest.ObservePromptActivity(evt.Type);
        if (hasSessionReadyMismatch) {
            pendingRequest.Completion.TrySetException(new InvalidOperationException(sessionReadyMismatchMessage!));
            return;
        }

        if (string.Equals(evt.Type, "session_ready", StringComparison.Ordinal))
            pendingRequest.ObserveSessionReady(evt.SessionId);

        switch (evt.Type) {
            case "done" when !pendingRequest.IsLoop:
            case "loop_stopped":
                pendingRequest.Completion.TrySetResult(BridgeRequestOutcome.Completed);
                break;

            case "aborted":
                pendingRequest.Completion.TrySetResult(BridgeRequestOutcome.Aborted);
                break;

            case "loop_error":
            case "error":
                if (isRecoverableSessionReset) {
                    pendingRequest.Completion.TrySetException(
                        new RecoverableSessionResetException(
                            evt.Message ?? "Unknown error",
                            pendingRequest.HasSessionReady,
                            pendingRequest.HasObservablePromptActivity));
                }
                else {
                    pendingRequest.Completion.TrySetException(
                        new InvalidOperationException(evt.Message ?? "Unknown error"));
                }
                break;
        }
    }

    private bool TryCompleteBridgeHealthCheck(SquadSdkEvent evt) {
        if (!string.Equals(evt.Type, "bridge_health", StringComparison.Ordinal) ||
            string.IsNullOrWhiteSpace(evt.RequestId))
            return false;

        TaskCompletionSource<bool>? completion;
        lock (_stateLock) {
            _pendingBridgeHealthChecks.TryGetValue(evt.RequestId, out completion);
        }
        if (completion is null)
            return false;

        SquadDashTrace.Write("Bridge", $"Bridge health check acknowledged requestId={evt.RequestId}.");
        completion.TrySetResult(true);
        return true;
    }

    private bool TryCompleteSteer(SquadSdkEvent evt) {
        var isSteerResult = string.Equals(evt.Type, "steer_result", StringComparison.Ordinal);
        if (string.IsNullOrWhiteSpace(evt.RequestId))
            // A steering result is control-plane traffic even if a malformed or
            // late response no longer has a waiter. Never publish it as a prompt event.
            return isSteerResult;

        if (!isSteerResult && !string.Equals(evt.Type, "error", StringComparison.Ordinal))
            return false;

        PendingSteerRequest? pending;
        lock (_stateLock) {
            _pendingSteers.TryGetValue(evt.RequestId, out pending);
        }
        if (pending is null) {
            if (isSteerResult) {
                SquadDashTrace.Write(
                    "Bridge",
                    $"Ignoring late steering result requestId={evt.RequestId} accepted={evt.Accepted?.ToString() ?? "(unknown)"}.");
                return true;
            }
            return false;
        }

        var completion = pending.Completion;
        if (pending.RuntimeBinding is { } binding && !binding.IsCurrent()) {
            completion.TrySetException(new SquadRuntimeChangedException());
            return true;
        }
        if (evt.SessionId is { } acknowledgedSession &&
            !string.Equals(acknowledgedSession, pending.SessionId, StringComparison.Ordinal)) {
            completion.TrySetException(new InvalidOperationException("The steering acknowledgement targeted a different provider session."));
            return true;
        }

        if (isSteerResult) {
            var accepted = evt.Accepted == true;
            var result = new SquadSdkSteerResult(accepted, evt.SessionId, evt.Message);
            if (accepted)
                completion.TrySetResult(result);
            else
                completion.TrySetException(new InvalidOperationException(
                    evt.Message ?? "The active agent did not accept the steering prompt."));
            return true;
        }

        if (string.Equals(evt.Type, "error", StringComparison.Ordinal)) {
            completion.TrySetException(new InvalidOperationException(
                evt.Message ?? "The steering prompt could not be delivered."));
            return true;
        }

        return false;
    }

    private PendingBridgeRequest? ResolvePendingRequest(SquadSdkEvent evt) {
        lock (_stateLock) {
            if (!string.IsNullOrWhiteSpace(evt.RequestId))
                return _pendingRequests.TryGetValue(evt.RequestId, out var matched)
                    ? matched
                    : null;

            if (_pendingRequests.Count == 1)
                return _pendingRequests.Values.Single();

            return null;
        }
    }

    private static bool TryBuildSessionReadyMismatchMessage(
        PendingBridgeRequest pendingRequest,
        SquadSdkEvent evt,
        [NotNullWhen(true)] out string? message) {
        message = null;
        if (!string.Equals(evt.Type, "session_ready", StringComparison.Ordinal))
            return false;

        var expectedSessionId = string.IsNullOrWhiteSpace(pendingRequest.SessionId)
            ? null
            : pendingRequest.SessionId.Trim();
        if (string.IsNullOrWhiteSpace(expectedSessionId))
            return false;

        var observedSessionId = string.IsNullOrWhiteSpace(evt.SessionId)
            ? null
            : evt.SessionId.Trim();
        if (string.Equals(expectedSessionId, observedSessionId, StringComparison.Ordinal))
            return false;

        message = $"Owned session mismatch: expected session_ready for '{expectedSessionId}' but received '{observedSessionId ?? "(none)"}'.";
        return true;
    }

    private bool TryCompleteBackgroundCancel(SquadSdkEvent evt) {
        if (string.IsNullOrWhiteSpace(evt.RequestId))
            return false;

        PendingBackgroundCancelRequest? pendingCancel;
        lock (_stateLock) {
            if (!_pendingBackgroundCancels.TryGetValue(evt.RequestId, out pendingCancel))
                return false;
        }

        if (string.Equals(evt.Type, "background_task_cancelled", StringComparison.Ordinal)) {
            var cancelled = evt.Cancelled == true;
            SquadDashTrace.Write(
                "Bridge",
                $"Background cancel acknowledgement requestId={evt.RequestId} taskId={evt.TaskId ?? pendingCancel.TaskId} sessionId={evt.SessionId ?? pendingCancel.SessionId ?? "(auto)"} cancelled={cancelled}");
            pendingCancel.Completion.TrySetResult(cancelled);
            return true;
        }

        if (string.Equals(evt.Type, "error", StringComparison.Ordinal)) {
            SquadDashTrace.Write(
                "Bridge",
                $"Background cancel failed requestId={evt.RequestId} taskId={pendingCancel.TaskId} message={evt.Message ?? "(none)"}");
            pendingCancel.Completion.TrySetResult(false);
            return true;
        }

        return false;
    }

    private void HandleProcessExited(Process process) {
        int processGeneration;
        string[] pendingRequestIds;
        PendingBridgeRequest[] pendingRequests;
        PendingBackgroundCancelRequest[] pendingCancels;
        TaskCompletionSource<bool>[] pendingHealthChecks;
        string[] pendingSteerIds;
        TaskCompletionSource<SquadSdkSteerResult>[] pendingSteers;
        Task? outputReaderTask;

        lock (_stateLock) {
            if (!ReferenceEquals(_activeProcess, process))
                return;

            pendingRequestIds = _pendingRequests.Keys.ToArray();
            pendingRequests = _pendingRequests.Values.ToArray();
            pendingCancels = _pendingBackgroundCancels.Values.ToArray();
            _pendingBackgroundCancels.Clear();
            pendingHealthChecks = _pendingBridgeHealthChecks.Values.ToArray();
            _pendingBridgeHealthChecks.Clear();
            pendingSteerIds = _pendingSteers.Keys.ToArray();
            pendingSteers = _pendingSteers.Values.Select(request => request.Completion).ToArray();
            outputReaderTask = _outputReaderTask;
            processGeneration = _activeProcessGeneration;
            _processFinalizations++;
            _activeProcess = null;
            _activeProcessGeneration = 0;
            _activeProcessInput = null;
            _outputReaderTask = null;
            _activePromptRequestId = null;
        }

        foreach (var pendingCancel in pendingCancels)
            pendingCancel.Completion.TrySetResult(false);

        foreach (var pendingHealthCheck in pendingHealthChecks)
            pendingHealthCheck.TrySetResult(false);

        SquadDashTrace.Write(
            "Bridge",
            $"Bridge process exited with {pendingRequests.Length} pending prompt request(s) and {pendingSteers.Length} pending steering request(s); waiting for stdout reader before failing them.");
        _ = CompleteExitedProcessRequestsAsync(
            pendingRequestIds,
            pendingRequests,
            pendingSteerIds,
            pendingSteers,
            outputReaderTask,
            processGeneration);
    }

    private async Task CompleteExitedProcessRequestsAsync(
        string[] pendingRequestIds,
        PendingBridgeRequest[] pendingRequests,
        string[] pendingSteerIds,
        TaskCompletionSource<SquadSdkSteerResult>[] pendingSteers,
        Task? outputReaderTask,
        int processGeneration) {
        if (outputReaderTask is not null) {
            try {
                await outputReaderTask.ConfigureAwait(false);
            }
            catch (Exception ex) {
                SquadDashTrace.Write("Bridge", $"Exited bridge stdout reader failed: {ex}");
            }
        }

        lock (_stateLock) {
            foreach (var requestId in pendingRequestIds)
                _pendingRequests.Remove(requestId);
            foreach (var requestId in pendingSteerIds)
                _pendingSteers.Remove(requestId);
            _workstreamActivity.RetireProcess(processGeneration);
            _processFinalizations--;
        }

        var message = BuildFailureMessage("The Squad SDK process exited before the prompt completed.");
        foreach (var pendingRequest in pendingRequests.Where(request => !request.Completion.Task.IsCompleted))
            pendingRequest.Completion.TrySetException(new InvalidOperationException(message));
        foreach (var pendingSteer in pendingSteers.Where(request => !request.Task.IsCompleted))
            pendingSteer.TrySetException(new InvalidOperationException(message));
    }

    private void EnqueueError(string text) {
        lock (_recentErrorLines) {
            if (_recentErrorLines.Count >= 12)
                _recentErrorLines.Dequeue();

            _recentErrorLines.Enqueue(text);
        }
    }

    private void ClearRecentErrors() {
        lock (_recentErrorLines) {
            _recentErrorLines.Clear();
        }
    }

    private string BuildFailureMessage(string fallbackMessage) {
        string[] recentErrors;
        lock (_recentErrorLines) {
            recentErrors = _recentErrorLines.ToArray();
        }

        if (recentErrors.Length == 0)
            return fallbackMessage;

        return $"{fallbackMessage}{Environment.NewLine}{Environment.NewLine}{string.Join(Environment.NewLine, recentErrors)}";
    }

    private bool ShouldSuppressBridgeStderr(string text) {
        if (IsBenignBridgeStderr(text))
            return true;

        if (IsConptyAttachConsoleStart(text)) {
            _suppressedConptyAttachConsoleStderrLines = 14;
            return true;
        }

        if (_suppressedConptyAttachConsoleStderrLines <= 0)
            return false;

        if (!IsConptyAttachConsoleContinuation(text)) {
            _suppressedConptyAttachConsoleStderrLines = 0;
            return false;
        }

        _suppressedConptyAttachConsoleStderrLines--;
        if (text.Contains("Node.js v", StringComparison.OrdinalIgnoreCase))
            _suppressedConptyAttachConsoleStderrLines = 0;
        return true;
    }

    private static bool IsBenignBridgeStderr(string text) =>
        text.Contains("ExperimentalWarning: SQLite is an experimental feature", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("Use `node --trace-warnings", StringComparison.OrdinalIgnoreCase);

    private static bool IsBridgeDiagnosticStderr(string text) =>
        text.StartsWith("[SquadDash bridge diagnostic]", StringComparison.Ordinal);

    private static bool IsConptyAttachConsoleStart(string text) =>
        text.Contains("node-pty", StringComparison.OrdinalIgnoreCase) &&
        text.Contains("conpty_console_list_agent.js", StringComparison.OrdinalIgnoreCase);

    private static bool IsConptyAttachConsoleContinuation(string text) =>
        text.Contains("getConsoleProcessList(shellPid)", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("Error: AttachConsole failed", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("node-pty", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("conpty_console_list_agent.js", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("node:internal/", StringComparison.OrdinalIgnoreCase) ||
        text.Contains("Node.js v", StringComparison.OrdinalIgnoreCase) ||
        text.TrimStart().StartsWith("[CLI subprocess]     at ", StringComparison.OrdinalIgnoreCase) ||
        text.TrimStart().StartsWith("[CLI subprocess]                          ^", StringComparison.OrdinalIgnoreCase);

    private static bool ShouldResetSessionAndRetry(string? sessionId, string? message) {
        if (string.IsNullOrWhiteSpace(sessionId) || string.IsNullOrWhiteSpace(message))
            return false;

        return message.Contains("CAPIError: 400", StringComparison.OrdinalIgnoreCase) ||
               (message.Contains("CAPIError", StringComparison.OrdinalIgnoreCase) &&
                message.Contains("Bad Request", StringComparison.OrdinalIgnoreCase)) ||
               message.Contains("Session not found", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("Session was not created with authentication info or custom provider", StringComparison.OrdinalIgnoreCase) ||
               message.Contains("session.send failed", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsRecoverableWriteFailure(Exception ex) {
        if (ex is SquadRuntimeChangedException)
            return false;
        if (ex is IOException or ObjectDisposedException)
            return true;

        return ex is InvalidOperationException;
    }

    private async Task WaitForInjectedBridgeToSettleAsync() {
        if (_processStartInfoFactory is null)
            return;

        Process? process;
        lock (_stateLock) {
            process = _activeProcess;
        }

        if (process is null)
            return;

        try {
            await Task.WhenAny(process.WaitForExitAsync(), Task.Delay(75)).ConfigureAwait(false);
        }
        catch {
        }
    }

    /// <summary>
    /// Kills the active bridge process (if any) so it will restart with fresh env vars on the next request.
    /// Call this after updating <see cref="ActiveProfile"/> (or legacy <see cref="ByokProviderSettings"/>)
    /// to ensure the new settings take effect.
    /// </summary>
    internal void RestartBridgeForNewSettings() =>
        _ = ResetProcess(new OperationCanceledException("The Squad bridge was restarted before the prompt completed."));

    internal SquadSdkForceStopResult ForceStopRunningWork(string reason) {
        var normalizedReason = string.IsNullOrWhiteSpace(reason) ? "user-requested" : reason.Trim();
        SquadDashTrace.Write("Bridge", $"ForceStopRunningWork requested reason={normalizedReason}");
        var result = ResetProcess(new OperationCanceledException("Running Squad work was force-stopped by the user."));
        SquadDashTrace.Write(
            "Bridge",
            $"ForceStopRunningWork completed reason={normalizedReason} generation={result.ProcessGeneration} hadProcess={result.HadActiveProcess} pendingPrompts={result.PendingPromptCount} pendingCancels={result.PendingCancelCount}");
        return result;
    }

    private SquadSdkForceStopResult ResetProcess(Exception? pendingPromptException = null) {
        Process? processToKill;
        Task? retiringOutputReader;
        int processGeneration;
        PendingBridgeRequest[] pendingRequests = [];
        PendingBackgroundCancelRequest[] pendingCancels;
        TaskCompletionSource<bool>[] pendingHealthChecks;
        TaskCompletionSource<SquadSdkSteerResult>[] pendingSteers;
        string[] pendingPersonalRequests;

        lock (_stateLock) {
            processToKill = _activeProcess;
            retiringOutputReader = _outputReaderTask;
            if (processToKill is not null)
                _processFinalizations++;
            processGeneration = _activeProcessGeneration;
            if (pendingPromptException is not null) {
                SquadDashTrace.Write(
                    "Bridge",
                    $"ResetProcess completing {_pendingRequests.Count} pending prompt request(s) with {pendingPromptException.GetType().Name}: {pendingPromptException.Message}");
                pendingRequests = _pendingRequests.Values.ToArray();
                _pendingRequests.Clear();
            }
            pendingCancels = _pendingBackgroundCancels.Values.ToArray();
            _pendingBackgroundCancels.Clear();
            pendingHealthChecks = _pendingBridgeHealthChecks.Values.ToArray();
            _pendingBridgeHealthChecks.Clear();
            pendingSteers = _pendingSteers.Values.Select(request => request.Completion).ToArray();
            _pendingSteers.Clear();
            pendingPersonalRequests = _personalRequests.Keys.ToArray();
            _personalRequests.Clear();
            _activeProcess = null;
            _activeProcessGeneration = 0;
            _activeProcessInput = null;
            _outputReaderTask = null;
            _activePromptRequestId = null;
        }

        foreach (var pendingCancel in pendingCancels)
            pendingCancel.Completion.TrySetResult(false);
        foreach (var requestId in pendingPersonalRequests)
            EventReceived?.Invoke(this, new SquadSdkEvent {
                Type = "personal_error", RequestId = requestId,
                Message = "The bridge reset before the Personal Squad request completed. Refresh and retry."
            });
        foreach (var pendingHealthCheck in pendingHealthChecks)
            pendingHealthCheck.TrySetResult(false);
        foreach (var pendingSteer in pendingSteers)
            pendingSteer.TrySetException(
                pendingPromptException ?? new InvalidOperationException(
                    "The Squad bridge was reset before the steering prompt was accepted."));

        if (pendingPromptException is Exception promptException) {
            foreach (var pendingRequest in pendingRequests)
                pendingRequest.Completion.TrySetException(promptException);
        }

        if (processToKill is not null) {
            TryKill(processToKill);
            _ = FinishRetiringProcessAsync(processToKill, retiringOutputReader, processGeneration);
        }

        var result = new SquadSdkForceStopResult(
            processGeneration,
            processToKill is not null,
            pendingRequests.Length,
            pendingCancels.Length);
        try {
            ProcessReset?.Invoke(this, new SquadSdkProcessResetEventArgs(
                result.ProcessGeneration,
                result.HadActiveProcess,
                result.PendingPromptCount,
                result.PendingCancelCount,
                pendingPromptException?.Message ?? "Bridge process reset."));
        }
        catch (Exception ex) {
            SquadDashTrace.Write("Bridge", $"ProcessReset observer failed: {ex.Message}");
        }

        return result;
    }

    private async Task FinishRetiringProcessAsync(Process process, Task? outputReader, int generation) {
        try {
            await process.WaitForExitAsync().ConfigureAwait(false);
            if (outputReader is not null)
                await outputReader.ConfigureAwait(false);
            lock (_stateLock) {
                _workstreamActivity.RetireProcess(generation);
                _processFinalizations--;
            }
        }
        catch (Exception ex) {
            lock (_stateLock)
                _processFinalizationFailure = ex;
            SquadDashTrace.Write("Bridge", $"Bridge shutdown could not be finalized; execution remains blocked: {ex}");
            ErrorReceived?.Invoke(this, $"Bridge shutdown could not be finalized: {ex.Message}");
        }
    }

    private static void TryKill(Process process) {
        try {
            if (!process.HasExited)
                process.Kill(entireProcessTree: true);
        }
        catch {
        }
    }

    public async ValueTask DisposeAsync() {
        var sw = Stopwatch.StartNew();
        _disposed = true;
        ResetProcess(new OperationCanceledException("The Squad bridge was disposed before the prompt completed."));
        SquadDashTrace.Write(TraceCategory.Shutdown, $"SDK DisposeAsync: ResetProcess (kill) {sw.ElapsedMilliseconds}ms.");

        try {
            if (await _promptLock.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false))
                _promptLock.Release();
        }
        catch {
        }

        _stdinWriteLock.Dispose();
        _promptLock.Dispose();
        await Task.CompletedTask.ConfigureAwait(false);
    }

    private void ThrowIfDisposed() {
        if (_disposed)
            throw new ObjectDisposedException(nameof(SquadSdkProcess));
    }

    public void AbortPrompt() {
        string? requestId;
        lock (_stateLock) {
            requestId = _activePromptRequestId;
            if (!string.IsNullOrWhiteSpace(requestId) &&
                !_systemInterruptReasons.ContainsKey(requestId))
                _userAbortRequestIds.Add(requestId);
        }

        if (string.IsNullOrWhiteSpace(requestId)) {
            SquadDashTrace.Write("Bridge", "AbortPrompt requested, but no active prompt request was registered.");
            return;
        }

        SquadDashTrace.Write("Bridge", $"AbortPrompt requested requestId={requestId}.");

        _ = SendAbortRequestAsync(requestId);
    }

    public void InterruptPrompt(string reason) {
        string? requestId;
        lock (_stateLock) {
            requestId = _activePromptRequestId;
            if (!string.IsNullOrWhiteSpace(requestId)) {
                // The system reason owns this request from this point forward, even if
                // an ordinary abort was registered moments earlier by loop teardown.
                _userAbortRequestIds.Remove(requestId);
                _systemInterruptReasons[requestId] = string.IsNullOrWhiteSpace(reason)
                    ? "The prompt was interrupted by SquadDash."
                    : reason.Trim();
            }
        }

        if (string.IsNullOrWhiteSpace(requestId)) {
            SquadDashTrace.Write("Bridge", "InterruptPrompt requested, but no active prompt request was registered.");
            return;
        }

        SquadDashTrace.Write("Bridge", $"InterruptPrompt requested requestId={requestId} reason={reason}");
        _ = SendAbortRequestAsync(requestId);
    }

    private bool TryRemoveUserAbortRequestId(string requestId) {
        lock (_stateLock) {
            return _userAbortRequestIds.Remove(requestId);
        }
    }

    private bool TryRemoveSystemInterruptReason(string requestId, out string reason) {
        lock (_stateLock) {
            if (_systemInterruptReasons.Remove(requestId, out var storedReason)) {
                reason = storedReason;
                return true;
            }
        }

        reason = string.Empty;
        return false;
    }

    public async Task RunLoopAsync(
        string loopMdPath,
        string cwd,
        string? sessionId = null,
        string? displayLoopMdPath = null) {
        WorkstreamReviewSession.ThrowIfProviderExecutionForbidden();
        if (string.IsNullOrWhiteSpace(loopMdPath))
            throw new ArgumentException("Loop markdown path cannot be empty.", nameof(loopMdPath));
        if (string.IsNullOrWhiteSpace(cwd))
            throw new ArgumentException("Working directory cannot be empty.", nameof(cwd));

        var requestId = Guid.NewGuid().ToString("N");
        SquadDashTrace.Write("Bridge", $"RunLoopAsync loopMdPath={loopMdPath} cwd={cwd} sessionId={sessionId ?? "(auto)"}");

        await RunBridgeRequestOnceAsync(new SquadSdkRunLoopRequest(
                loopMdPath.Trim(),
                cwd.Trim(),
                requestId,
                sessionId?.Trim(),
                displayLoopMdPath?.Trim()), requestId, sessionId, allowRecoverableSessionReset: false, CaptureRuntime(cwd))
            .ConfigureAwait(false);
    }

    public async Task<bool> CancelBackgroundTaskAsync(string taskId, string? sessionId = null) {
        if (string.IsNullOrWhiteSpace(taskId))
            throw new ArgumentException("Background task id cannot be empty.", nameof(taskId));

        var normalizedTaskId = taskId.Trim();
        var normalizedSessionId = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
        var requestId = Guid.NewGuid().ToString("N");
        var completion = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var pendingCancel = new PendingBackgroundCancelRequest(
            normalizedTaskId,
            normalizedSessionId,
            completion);

        lock (_stateLock) {
            _pendingBackgroundCancels[requestId] = pendingCancel;
        }

        SquadDashTrace.Write(
            "Bridge",
            $"CancelBackgroundTaskAsync requested requestId={requestId} taskId={normalizedTaskId} sessionId={normalizedSessionId ?? "(auto)"}");

        try {
            await SendBridgeRequestAsync(new SquadSdkCancelBackgroundTaskRequest(
                    normalizedTaskId,
                    normalizedSessionId,
                    requestId))
                .ConfigureAwait(false);

            var completedTask = await Task
                .WhenAny(completion.Task, Task.Delay(DefaultBackgroundCancelResponseTimeout))
                .ConfigureAwait(false);
            if (completedTask == completion.Task) {
                var cancelled = await completion.Task.ConfigureAwait(false);
                SquadDashTrace.Write(
                    "Bridge",
                    $"CancelBackgroundTaskAsync completed requestId={requestId} taskId={normalizedTaskId} cancelled={cancelled}");
                return cancelled;
            }

            SquadDashTrace.Write(
                "Bridge",
                $"CancelBackgroundTaskAsync timed out waiting for acknowledgement requestId={requestId} taskId={normalizedTaskId}");
            return false;
        }
        catch (Exception ex) {
            SquadDashTrace.Write("Bridge", $"Failed to send background task cancel request for {normalizedTaskId}: {ex.Message}");
            ErrorReceived?.Invoke(this, ex.Message);
            throw;
        }
        finally {
            lock (_stateLock) {
                _pendingBackgroundCancels.Remove(requestId);
            }
        }
    }

    private async Task SendAbortRequestAsync(string requestId) {
        try {
            await SendBridgeRequestAsync(new SquadSdkAbortRequest(requestId)).ConfigureAwait(false);
        }
        catch (Exception ex) {
            SquadDashTrace.Write("Bridge", $"Failed to send abort request for {requestId}: {ex.Message}");
            ErrorReceived?.Invoke(this, ex.Message);
        }
    }

    private void TraceReceivedEvent(SquadSdkEvent evt) {
        switch (evt.Type) {
            case "thinking_delta":
            case "subagent_thinking_delta":
                _pendingBridgeThinkingDeltaCount++;
                _pendingBridgeThinkingDeltaChars += (evt.Text ?? evt.ReasoningText)?.Length ?? 0;
                FlushBridgeDeltaTrace(force: false);
                return;

            case "response_delta":
                _pendingBridgeResponseDeltaCount++;
                _pendingBridgeResponseDeltaChars += evt.Chunk?.Length ?? 0;
                FlushBridgeDeltaTrace(force: false);
                return;

            default:
                FlushBridgeDeltaTrace(force: true);
                SquadDashTrace.Write(
                    "Bridge",
                    BuildReceivedEventTrace(evt));
                return;
        }
    }

    private static string BuildReceivedEventTrace(SquadSdkEvent evt) {
        var builder = new StringBuilder()
            .Append("Received event type=")
            .Append(evt.Type ?? "(null)")
            .Append(" requestId=")
            .Append(evt.RequestId ?? "(none)");

        if (!string.IsNullOrWhiteSpace(evt.ToolName)) {
            builder
                .Append(" tool=")
                .Append(evt.ToolName)
                .Append(" toolCallId=")
                .Append(evt.ToolCallId ?? "(none)")
                .Append(" success=")
                .Append(evt.Success?.ToString() ?? "(unknown)")
                .Append(" argsPresent=")
                .Append(evt.Args.ValueKind is not JsonValueKind.Undefined and not JsonValueKind.Null)
                .Append(" outputChars=")
                .Append(evt.OutputText?.Length ?? 0);
        }

        if (string.Equals(evt.Type, "tool_args_rewritten", StringComparison.Ordinal)) {
            builder
                .Append(" reason=")
                .Append(evt.Reason ?? "(none)")
                .Append(" originalCommand=")
                .Append(BuildTracePreview(evt.OriginalCommand))
                .Append(" command=")
                .Append(BuildTracePreview(evt.Command));
        }

        if (!string.IsNullOrWhiteSpace(evt.ParentToolCallId) ||
            !string.IsNullOrWhiteSpace(evt.AgentId) ||
            !string.IsNullOrWhiteSpace(evt.AgentName) ||
            !string.IsNullOrWhiteSpace(evt.AgentDisplayName)) {
            builder
                .Append(" parentToolCallId=")
                .Append(evt.ParentToolCallId ?? "(none)")
                .Append(" agentId=")
                .Append(evt.AgentId ?? "(none)")
                .Append(" agentName=")
                .Append(evt.AgentName ?? "(none)")
                .Append(" agentDisplayName=")
                .Append(evt.AgentDisplayName ?? "(none)")
                .Append(" workingDirectory=")
                .Append(evt.WorkingDirectory ?? "(none)");
        }

        if (evt.BackgroundAgentCount is not null || evt.BackgroundShellCount is not null) {
            builder
                .Append(" backgroundAgents=")
                .Append(evt.BackgroundAgentCount?.ToString() ?? "(unknown)")
                .Append(" backgroundShells=")
                .Append(evt.BackgroundShellCount?.ToString() ?? "(unknown)");
        }

        return builder.ToString();
    }

    private void FlushBridgeDeltaTrace(bool force) {
        var now = DateTimeOffset.Now;
        if (!force && now - _lastBridgeDeltaTraceAt < BridgeDeltaTraceInterval)
            return;

        if (_pendingBridgeThinkingDeltaCount == 0 && _pendingBridgeResponseDeltaCount == 0)
            return;

        SquadDashTrace.Write(
            "Bridge",
            $"Received stream_delta summary elapsedMs={(now - _lastBridgeDeltaTraceAt).TotalMilliseconds:0} " +
            $"thinkingCount={_pendingBridgeThinkingDeltaCount} thinkingChars={_pendingBridgeThinkingDeltaChars} " +
            $"responseCount={_pendingBridgeResponseDeltaCount} responseChars={_pendingBridgeResponseDeltaChars}");

        _pendingBridgeThinkingDeltaCount = 0;
        _pendingBridgeThinkingDeltaChars = 0;
        _pendingBridgeResponseDeltaCount = 0;
        _pendingBridgeResponseDeltaChars = 0;
        _lastBridgeDeltaTraceAt = now;
    }

    public async Task StopLoopAsync() {
        var requestId = Guid.NewGuid().ToString("N");
        SquadDashTrace.Write("Bridge", "StopLoopAsync");
        await SendBridgeRequestAsync(new SquadSdkRunLoopStopRequest(requestId))
            .ConfigureAwait(false);
    }

    public async Task StartRemoteAsync(
        string repo,
        string branch,
        string machine,
        string squadDir,
        string cwd,
        int port = 0,
        string? sessionId = null,
        string? tunnelMode = null,
        string? tunnelToken = null,
        string? rcToken = null) {
        WorkstreamReviewSession.ThrowIfProviderExecutionForbidden();
        if (string.IsNullOrWhiteSpace(repo))
            throw new ArgumentException("Repo name cannot be empty.", nameof(repo));
        if (string.IsNullOrWhiteSpace(cwd))
            throw new ArgumentException("Working directory cannot be empty.", nameof(cwd));

        var requestId = Guid.NewGuid().ToString("N");
        SquadDashTrace.Write("Bridge", $"StartRemoteAsync repo={repo} branch={branch} port={port} tunnelMode={tunnelMode ?? "none"}");

        await SendBridgeRequestWithRestartAsync(
            new SquadSdkRcStartRequest(port, repo, branch, machine, squadDir, cwd, requestId, sessionId,
                string.IsNullOrWhiteSpace(tunnelMode) ? null : tunnelMode,
                string.IsNullOrWhiteSpace(tunnelToken) ? null : tunnelToken,
                string.IsNullOrWhiteSpace(rcToken) ? null : rcToken))
            .ConfigureAwait(false);
    }

    public async Task StopRemoteAsync() {
        SquadDashTrace.Write("Bridge", "StopRemoteAsync");
        var requestId = Guid.NewGuid().ToString("N");
        try {
            await SendBridgeRequestAsync(new SquadSdkRcStopRequest(requestId)).ConfigureAwait(false);
        }
        catch (Exception ex) {
            SquadDashTrace.Write("Bridge", $"Failed to send rc_stop request: {ex.Message}");
        }
    }

    public async Task BroadcastRcStatusAsync(bool busy) {
        try {
            await SendBridgeRequestAsync(new SquadSdkRcStatusBroadcastRequest(busy ? "busy" : "idle"))
                .ConfigureAwait(false);
        }
        catch (Exception ex) {
            SquadDashTrace.Write("Bridge", $"Failed to broadcast rc_status: {ex.Message}");
        }
    }

    public async Task BroadcastRcCommitAsync(string sha, string? commitUrl) {
        try {
            await SendBridgeRequestAsync(new SquadSdkRcCommitBroadcastRequest(sha, commitUrl))
                .ConfigureAwait(false);
        }
        catch (Exception ex) {
            SquadDashTrace.Write("Bridge", $"Failed to broadcast rc_commit: {ex.Message}");
        }
    }

    public async Task BroadcastRcAgentRosterAsync(IReadOnlyList<(string Handle, string DisplayName, string AccentHex)> agents) {
        try {
            var agentDtos = agents
                .Select(a => new RcAgentRosterEntry(a.Handle, a.DisplayName, a.AccentHex))
                .ToList();
            await SendBridgeRequestAsync(new SquadSdkRcAgentRosterBroadcastRequest(agentDtos))
                .ConfigureAwait(false);
        }
        catch (Exception ex) {
            SquadDashTrace.Write("Bridge", $"Failed to broadcast rc_agent_roster: {ex.Message}");
        }
    }

    public async Task BroadcastRcPromptAsync(string text) {
        try {
            await SendBridgeRequestAsync(new SquadSdkRcPromptBroadcastRequest(text))
                .ConfigureAwait(false);
        }
        catch (Exception ex) {
            SquadDashTrace.Write("Bridge", $"Failed to broadcast rc_prompt: {ex.Message}");
        }
    }

    public async Task ListSubSquadsAsync(string cwd) {
        WorkstreamReviewSession.ThrowIfProviderExecutionForbidden();
        SquadDashTrace.Write("Bridge", $"ListSubSquadsAsync cwd={cwd}");
        var requestId = Guid.NewGuid().ToString("N");
        try {
            await SendBridgeRequestAsync(new SquadSdkSubSquadsListRequest(cwd, requestId))
                .ConfigureAwait(false);
        }
        catch (Exception ex) {
            SquadDashTrace.Write("Bridge", $"Failed to send subsquads_list request: {ex.Message}");
        }
    }

    public async Task ActivateSubSquadAsync(string cwd, string subSquadName) {
        WorkstreamReviewSession.ThrowIfProviderExecutionForbidden();
        SquadDashTrace.Write("Bridge", $"ActivateSubSquadAsync cwd={cwd} subSquadName={subSquadName}");
        var requestId = Guid.NewGuid().ToString("N");
        try {
            await SendBridgeRequestAsync(new SquadSdkSubSquadsActivateRequest(subSquadName, cwd, requestId))
                .ConfigureAwait(false);
        }
        catch (Exception ex) {
            SquadDashTrace.Write("Bridge", $"Failed to send subsquads_activate request: {ex.Message}");
        }
    }

    public async Task ListPersonalAgentsAsync() {
        WorkstreamReviewSession.ThrowIfProviderExecutionForbidden();
        await SendPersonalRequestAsync(initialize: false).ConfigureAwait(false);
    }

    public async Task InitPersonalSquadAsync() {
        WorkstreamReviewSession.ThrowIfProviderExecutionForbidden();
        await SendPersonalRequestAsync(initialize: true).ConfigureAwait(false);
    }

    private async Task SendPersonalRequestAsync(bool initialize) {
        var binding = RuntimeBindingProvider?.Invoke();
        if (binding is null || !binding.IsCurrent() || !binding.Assessment.PersonalSquadEligible) {
            EventReceived?.Invoke(this, new SquadSdkEvent {
                Type = "personal_error",
                Message = "Personal Squad is unsupported for the selected runtime. " +
                    (binding?.Assessment.Diagnostic ?? "Refresh the selected CLI assessment first.")
            });
            return;
        }
        var requestId = Guid.NewGuid().ToString("N");
        await _promptLock.WaitAsync().ConfigureAwait(false);
        try {
            ThrowIfDisposed();
            EnsureProcessStarted(binding);
            lock (_stateLock)
                _personalRequests[requestId] = binding;
            // Do not restart/replay here: reset clears Personal response bindings,
            // and an init write failure does not prove the mutation was not applied.
            if (initialize)
                await SendBridgeRequestAsync(new SquadSdkPersonalInitRequest(requestId), binding).ConfigureAwait(false);
            else
                await SendBridgeRequestAsync(new SquadSdkPersonalListRequest(requestId), binding).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or ObjectDisposedException or System.ComponentModel.Win32Exception) {
            lock (_stateLock)
                _personalRequests.Remove(requestId);
            EventReceived?.Invoke(this, new SquadSdkEvent {
                Type = "personal_error", RequestId = requestId, Message = ex.Message, RuntimeBinding = binding
            });
        }
        finally {
            _promptLock.Release();
        }
    }

    public async Task<string> RunDocRevisionAsync(
        string instructions,
        string selectedText,
        string fullDocumentText,
        string workingDirectory,
        CancellationToken cancellationToken = default) {
        WorkstreamReviewSession.ThrowIfProviderExecutionForbidden();
        return (await RunBoundDocRevisionAsync(instructions, selectedText, fullDocumentText,
            workingDirectory, cancellationToken).ConfigureAwait(false)).Text;
    }

    internal Task<SquadDocRevisionResult> RunBoundDocRevisionAsync(
        string instructions,
        string selectedText,
        string fullDocumentText,
        string workingDirectory,
        CancellationToken cancellationToken = default) =>
        Task.Run(PrepareDocRevision(instructions, selectedText, fullDocumentText,
            workingDirectory, cancellationToken), cancellationToken);

    internal Func<Task<SquadDocRevisionResult>> PrepareDocRevision(
        string instructions,
        string selectedText,
        string fullDocumentText,
        string workingDirectory,
        CancellationToken cancellationToken = default) {
        WorkstreamReviewSession.ThrowIfProviderExecutionForbidden();
        var runtimeBinding = RuntimeBindingProvider is null ? null
            : RuntimeBindingProvider() ?? throw new SquadRuntimeChangedException();
        runtimeBinding?.EnsureCurrent();
        return () => RunDocRevisionCoreAsync(instructions, selectedText, fullDocumentText,
            workingDirectory, runtimeBinding, cancellationToken);
    }

    private async Task<SquadDocRevisionResult> RunDocRevisionCoreAsync(
        string instructions,
        string selectedText,
        string fullDocumentText,
        string workingDirectory,
        SquadRuntimeBinding? runtimeBinding,
        CancellationToken cancellationToken) {
        runtimeBinding?.EnsureCurrent();
        var prompt =
            $"""
             You are a precise document editor. The user wants a specific passage in a markdown document revised.

             Full document (for context only — do not edit this):
             ```
             {fullDocumentText}
             ```

             Passage to revise:
             ```
             {selectedText}
             ```

             Revision instructions: {instructions}

             Respond with ONLY the revised passage text. Do not include any explanation, preamble, markdown code fences, or anything other than the revised text itself.
             """;

        var sessionId = "doc-revision-" + Guid.NewGuid().ToString("N")[..8];
        // Do NOT override WorkingDirectory — runPrompt.js must run from the SDK directory.
        // workingDirectory is only used as context in the prompt request payload.
        var psi = _processStartInfoFactory?.Invoke() ?? BuildValidatedDefaultStartInfo();

        var process = new Process { StartInfo = psi };
        var accumulated = new StringBuilder();
        var lastDocRevisionDeltaTraceAt = DateTimeOffset.Now;
        var pendingDocRevisionThinkingDeltaCount = 0;
        var pendingDocRevisionThinkingDeltaChars = 0;
        var pendingDocRevisionResponseDeltaCount = 0;
        var pendingDocRevisionResponseDeltaChars = 0;

        void FlushDocRevisionDeltaTrace(bool force) {
            var now = DateTimeOffset.Now;
            if (!force && now - lastDocRevisionDeltaTraceAt < BridgeDeltaTraceInterval)
                return;

            if (pendingDocRevisionThinkingDeltaCount == 0 && pendingDocRevisionResponseDeltaCount == 0)
                return;

            SquadDashTrace.Write(
                "DocRevision",
                $"stream_delta summary elapsedMs={(now - lastDocRevisionDeltaTraceAt).TotalMilliseconds:0} " +
                $"thinkingCount={pendingDocRevisionThinkingDeltaCount} thinkingChars={pendingDocRevisionThinkingDeltaChars} " +
                $"responseCount={pendingDocRevisionResponseDeltaCount} responseChars={pendingDocRevisionResponseDeltaChars}");

            pendingDocRevisionThinkingDeltaCount = 0;
            pendingDocRevisionThinkingDeltaChars = 0;
            pendingDocRevisionResponseDeltaCount = 0;
            pendingDocRevisionResponseDeltaChars = 0;
            lastDocRevisionDeltaTraceAt = now;
        }

        SquadDashTrace.Write("DocRevision", $"Starting doc-revision session {sessionId}, cwd={workingDirectory}, selLen={selectedText.Length}");

        try {
            runtimeBinding?.EnsureCurrent();
            process.Start();

            var request = new SquadSdkPromptRequest(
                prompt,
                runtimeBinding?.WorkspaceDirectory ?? workingDirectory,
                sessionId,
                Model: ResolveRequestModel(ActiveProfile?.Model ?? CopilotDefaultModel),
                ReasoningEffort: NormalizeReasoningEffort(ActiveProfile?.ReasoningEffort));
            var payload = JsonSerializer.Serialize(BuildRuntimeBoundRequest(request, runtimeBinding));
            runtimeBinding?.EnsureCurrent();
            await process.StandardInput.WriteLineAsync(payload).ConfigureAwait(false);
            await process.StandardInput.FlushAsync().ConfigureAwait(false);

            var options = new JsonSerializerOptions { PropertyNameCaseInsensitive = true };

            while (!cancellationToken.IsCancellationRequested) {
                var readTask = process.StandardOutput.ReadLineAsync();
                string? line;
                if (cancellationToken.CanBeCanceled) {
                    var cancelTask = Task.Delay(Timeout.Infinite, cancellationToken);
                    var completed = await Task.WhenAny(readTask, cancelTask).ConfigureAwait(false);
                    if (completed == cancelTask)
                        break;
                    line = await readTask.ConfigureAwait(false);
                } else {
                    line = await readTask.ConfigureAwait(false);
                }
                runtimeBinding?.EnsureCurrent();

                if (line is null) {
                    SquadDashTrace.Write("DocRevision", "stdout EOF — process exited");
                    break;
                }

                if (string.IsNullOrWhiteSpace(line))
                    continue;

                try {
                    var evt = JsonSerializer.Deserialize<SquadSdkEvent>(line, options);
                    if (evt is null)
                        continue;

                    if (string.Equals(evt.Type, "thinking_delta", StringComparison.Ordinal)) {
                        pendingDocRevisionThinkingDeltaCount++;
                        pendingDocRevisionThinkingDeltaChars += evt.Text?.Length ?? 0;
                        FlushDocRevisionDeltaTrace(force: false);
                    }
                    else if (string.Equals(evt.Type, "response_delta", StringComparison.Ordinal)) {
                        pendingDocRevisionResponseDeltaCount++;
                        pendingDocRevisionResponseDeltaChars += evt.Chunk?.Length ?? 0;
                        FlushDocRevisionDeltaTrace(force: false);
                        // runPrompt.ts emits "response_delta" { chunk } for streamed text.
                        if (evt.Chunk is null)
                            continue;
                        accumulated.Append(evt.Chunk);
                    }
                    else if (string.Equals(evt.Type, "done", StringComparison.Ordinal)) {
                        FlushDocRevisionDeltaTrace(force: true);
                        SquadDashTrace.Write("DocRevision", $"done, accumulated {accumulated.Length} chars");
                        break;
                    }
                    else if (string.Equals(evt.Type, "error", StringComparison.Ordinal)) {
                        FlushDocRevisionDeltaTrace(force: true);
                        SquadDashTrace.Write("DocRevision", $"error event: {evt.Message}");
                        throw new InvalidOperationException(evt.Message ?? "Document revision failed.");
                    }
                    else {
                        FlushDocRevisionDeltaTrace(force: true);
                        SquadDashTrace.Write("DocRevision", $"event type={evt.Type ?? "(null)"} requestId={evt.RequestId ?? "(none)"}");
                    }
                }
                catch (JsonException) {
                    FlushDocRevisionDeltaTrace(force: true);
                    SquadDashTrace.Write("DocRevision", $"non-json: {(line.Length > 200 ? line[..200] : line)}");
                }
            }
        }
        finally {
            FlushDocRevisionDeltaTrace(force: true);
            try { process.Kill(); } catch { }
            process.Dispose();
        }

        cancellationToken.ThrowIfCancellationRequested();
        runtimeBinding?.EnsureCurrent();
        var result = accumulated.ToString().Trim();
        SquadDashTrace.Write("DocRevision", $"Returning {result.Length} chars");
        return new SquadDocRevisionResult(result, runtimeBinding);
    }
}

internal enum BridgeRequestOutcome {
    Completed,
    Aborted
}

internal sealed record PendingSteerRequest(
    TaskCompletionSource<SquadSdkSteerResult> Completion,
    SquadRuntimeBinding? RuntimeBinding,
    string SessionId);

internal sealed class PendingBridgeRequest {
    public SquadRuntimeBinding? RuntimeBinding { get; set; }
    public bool IsLoop { get; set; }
    public string? WorkstreamStableId { get; set; }
    public string? ContextBoundaryId { get; set; }
    public long ContextRevision { get; set; }
    private long _lastActivityAtUtcTicks;
    private string? _preparedSessionId;
    private int _sessionReadyObserved;

    public PendingBridgeRequest(
        TaskCompletionSource<BridgeRequestOutcome> completion,
        string? sessionId,
        bool allowRecoverableSessionReset,
        bool suppressSessionReadyPublication) {
        Completion = completion;
        SessionId = sessionId;
        AllowRecoverableSessionReset = allowRecoverableSessionReset;
        SuppressSessionReadyPublication = suppressSessionReadyPublication;
        MarkActivity();
    }

    public TaskCompletionSource<BridgeRequestOutcome> Completion { get; }
    public string? SessionId { get; }
    public bool AllowRecoverableSessionReset { get; }
    public bool HasObservablePromptActivity { get; private set; }
    public bool HasSessionReady => Volatile.Read(ref _sessionReadyObserved) != 0;
    public bool SuppressSessionReadyPublication { get; }
    public string? PreparedSessionId => Volatile.Read(ref _preparedSessionId);

    public void MarkActivity() =>
        Interlocked.Exchange(ref _lastActivityAtUtcTicks, DateTimeOffset.UtcNow.Ticks);

    public void ObservePromptActivity(string? eventType) {
        if (eventType is "thinking_started" or "thinking_delta" or
            "response" or "response_delta" or "commentary_delta" or
            "tool" or "tool_start" or "tool_progress" or "tool_complete" or
            "permission_request" ||
            eventType?.StartsWith("subagent_", StringComparison.Ordinal) == true)
            HasObservablePromptActivity = true;
    }

    public DateTimeOffset GetLastActivityAt() =>
        new(Interlocked.Read(ref _lastActivityAtUtcTicks), TimeSpan.Zero);

    public TimeSpan GetInactivityDuration(DateTimeOffset now) =>
        now - GetLastActivityAt();

    public void ObserveSessionReady(string? sessionId) {
        Volatile.Write(ref _sessionReadyObserved, 1);
        var normalized = string.IsNullOrWhiteSpace(sessionId) ? null : sessionId.Trim();
        if (!string.IsNullOrWhiteSpace(normalized))
            Volatile.Write(ref _preparedSessionId, normalized);
    }
}

internal sealed class PendingBackgroundCancelRequest {
    public PendingBackgroundCancelRequest(
        string taskId,
        string? sessionId,
        TaskCompletionSource<bool> completion) {
        TaskId = taskId;
        SessionId = sessionId;
        Completion = completion;
    }

    public string TaskId { get; }
    public string? SessionId { get; }
    public TaskCompletionSource<bool> Completion { get; }
}

internal sealed record SquadSdkForceStopResult(
    int ProcessGeneration,
    bool HadActiveProcess,
    int PendingPromptCount,
    int PendingCancelCount);

internal sealed class SquadSdkProcessOptions {
    public TimeSpan PromptInactivityTimeout { get; init; } = TimeSpan.FromMinutes(15);
    public TimeSpan PromptTimeoutPollInterval { get; init; } = TimeSpan.FromMilliseconds(250);
    public TimeSpan BridgeHealthProbeTimeout { get; init; } = TimeSpan.FromSeconds(5);
}

internal sealed record SquadSdkPromptRequest(
    [property: JsonPropertyName("prompt")] string Prompt,
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("sessionId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionId = null,
    [property: JsonPropertyName("configDir")] string? ConfigDirectory = null,
    [property: JsonPropertyName("requestId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequestId = null,
    [property: JsonPropertyName("type")] string Type = "prompt",
    [property: JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null,
    [property: JsonPropertyName("reasoningEffort"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReasoningEffort = null,
    [property: JsonPropertyName("namedAgentRoutes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SquadSdkNamedAgentRoute>? NamedAgentRoutes = null,
    [property: JsonPropertyName("temporaryAgentRoute"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SquadSdkNamedAgentRoute? TemporaryAgentRoute = null,
    [property: JsonPropertyName("planDelegationGuard"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SquadSdkPlanDelegationGuard? PlanDelegationGuard = null,
    [property: JsonPropertyName("profileId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProfileId = null,
    [property: JsonPropertyName("protectCasting")] bool ProtectCasting = true,
    [property: JsonPropertyName("castingTeamRoot"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CastingTeamRoot = null,
    [property: JsonPropertyName("castingProtectedPaths"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? CastingProtectedPaths = null);

internal sealed record SquadSdkPrepareSessionRequest(
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("sessionId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionId = null,
    [property: JsonPropertyName("configDir")] string? ConfigDirectory = null,
    [property: JsonPropertyName("requestId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequestId = null,
    [property: JsonPropertyName("type")] string Type = "prepare_session",
    [property: JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null,
    [property: JsonPropertyName("reasoningEffort"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReasoningEffort = null,
    [property: JsonPropertyName("namedAgentRoutes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SquadSdkNamedAgentRoute>? NamedAgentRoutes = null,
    [property: JsonPropertyName("temporaryAgentRoute"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SquadSdkNamedAgentRoute? TemporaryAgentRoute = null,
    [property: JsonPropertyName("profileId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProfileId = null,
    [property: JsonPropertyName("protectCasting")] bool ProtectCasting = true,
    [property: JsonPropertyName("castingTeamRoot"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CastingTeamRoot = null,
    [property: JsonPropertyName("castingProtectedPaths"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? CastingProtectedPaths = null);

public sealed record SquadSdkKnownPlanWork(
    [property: JsonPropertyName("planId")] string PlanId,
    [property: JsonPropertyName("workItemIds")] IReadOnlyList<string> WorkItemIds);

public sealed record SquadSdkActivePlanDelegation(
    [property: JsonPropertyName("planId")] string PlanId,
    [property: JsonPropertyName("revision")] string Revision,
    [property: JsonPropertyName("workItemId")] string WorkItemId,
    [property: JsonPropertyName("phase")] string Phase,
    [property: JsonPropertyName("attemptId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AttemptId,
    [property: JsonPropertyName("branch")] string Branch,
    [property: JsonPropertyName("currentBranch")] string CurrentBranch,
    [property: JsonPropertyName("workspacePath")] string WorkspacePath,
    [property: JsonPropertyName("agentHandles")] IReadOnlyList<string> AgentHandles);

public sealed record SquadSdkPlanDelegationGuard(
    [property: JsonPropertyName("knownPlans")] IReadOnlyList<SquadSdkKnownPlanWork> KnownPlans,
    [property: JsonPropertyName("active"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SquadSdkActivePlanDelegation? Active = null);

internal sealed record SquadSdkDelegateRequest(
    [property: JsonPropertyName("selectedOption")] string SelectedOption,
    [property: JsonPropertyName("targetAgent")] string TargetAgent,
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("configDir")] string? ConfigDirectory = null,
    [property: JsonPropertyName("requestId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequestId = null,
    [property: JsonPropertyName("type")] string Type = "delegate",
    [property: JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null,
    [property: JsonPropertyName("approvalGroupContext"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ApprovalGroupContext = null,
    [property: JsonPropertyName("namedAgentRoutes"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<SquadSdkNamedAgentRoute>? NamedAgentRoutes = null,
    [property: JsonPropertyName("temporaryAgentRoute"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SquadSdkNamedAgentRoute? TemporaryAgentRoute = null,
    [property: JsonPropertyName("profileId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProfileId = null,
    [property: JsonPropertyName("protectCasting")] bool ProtectCasting = true,
    [property: JsonPropertyName("castingTeamRoot"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CastingTeamRoot = null,
    [property: JsonPropertyName("castingProtectedPaths"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? CastingProtectedPaths = null);

internal sealed record SquadSdkNamedAgentRequest(
    [property: JsonPropertyName("targetAgent")] string TargetAgent,
    [property: JsonPropertyName("selectedOption")] string SelectedOption,
    [property: JsonPropertyName("handoffContext"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? HandoffContext,
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("sessionId")] string? SessionId = null,
    [property: JsonPropertyName("configDir")] string? ConfigDirectory = null,
    [property: JsonPropertyName("requestId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequestId = null,
    [property: JsonPropertyName("type")] string Type = "named_agent",
    [property: JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model = null,
    [property: JsonPropertyName("reasoningEffort"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReasoningEffort = null,
    [property: JsonPropertyName("approvalGroupContext"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ApprovalGroupContext = null,
    [property: JsonPropertyName("agentRoute"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SquadSdkNamedAgentRoute? AgentRoute = null,
    [property: JsonPropertyName("temporaryAgentRoute"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] SquadSdkNamedAgentRoute? TemporaryAgentRoute = null,
    [property: JsonPropertyName("protectCasting")] bool ProtectCasting = true,
    [property: JsonPropertyName("castingTeamRoot"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CastingTeamRoot = null,
    [property: JsonPropertyName("castingProtectedPaths"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? CastingProtectedPaths = null);

internal sealed record SquadSdkNamedAgentRoute(
    [property: JsonPropertyName("handle")] string Handle,
    [property: JsonPropertyName("displayName")] string DisplayName,
    [property: JsonPropertyName("role"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Role,
    [property: JsonPropertyName("charterContent"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CharterContent,
    [property: JsonPropertyName("model"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Model,
    [property: JsonPropertyName("reasoningEffort"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ReasoningEffort = null,
    [property: JsonPropertyName("provider")] SquadSdkProviderConfiguration? Provider = null,
    [property: JsonPropertyName("profileId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProfileId = null,
    [property: JsonPropertyName("profileAlias"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ProfileAlias = null);

internal sealed record SquadSdkProviderConfiguration(
    [property: JsonPropertyName("baseUrl")] string BaseUrl,
    [property: JsonPropertyName("type"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Type = null,
    [property: JsonPropertyName("wireApi"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? WireApi = null,
    [property: JsonPropertyName("apiKey"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ApiKey = null);

internal sealed record SquadSdkAbortRequest(
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("type")] string Type = "abort");

internal sealed record SquadSdkSteerRequest(
    [property: JsonPropertyName("sessionId")] string SessionId,
    [property: JsonPropertyName("steeringTurnId")] string SteeringTurnId,
    [property: JsonPropertyName("prompt")] string Prompt,
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("type")] string Type = "steer",
    [property: JsonPropertyName("protectCasting")] bool ProtectCasting = true,
    [property: JsonPropertyName("castingTeamRoot"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CastingTeamRoot = null,
    [property: JsonPropertyName("castingProtectedPaths"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? CastingProtectedPaths = null);

public sealed record SquadSdkSteerResult(
    bool Accepted,
    string? SessionId,
    string? Message);

internal sealed record SquadSdkHealthCheckRequest(
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("type")] string Type = "health_check");

internal sealed record SquadSdkCancelBackgroundTaskRequest(
    [property: JsonPropertyName("taskId")] string TaskId,
    [property: JsonPropertyName("sessionId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionId = null,
    [property: JsonPropertyName("requestId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RequestId = null,
    [property: JsonPropertyName("type")] string Type = "cancel_background_task");

internal sealed record SquadSdkRunLoopRequest(
    [property: JsonPropertyName("type")] string Type,
    [property: JsonPropertyName("loopMdPath")] string LoopMdPath,
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("requestId")] string? RequestId,
    [property: JsonPropertyName("sessionId")] string? SessionId,
    [property: JsonPropertyName("displayLoopMdPath"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? DisplayLoopMdPath,
    [property: JsonPropertyName("protectCasting")] bool ProtectCasting = true,
    [property: JsonPropertyName("castingTeamRoot"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? CastingTeamRoot = null,
    [property: JsonPropertyName("castingProtectedPaths"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] IReadOnlyList<string>? CastingProtectedPaths = null)
{
    public SquadSdkRunLoopRequest(
        string loopMdPath,
        string cwd,
        string? requestId,
        string? sessionId,
        string? displayLoopMdPath = null)
        : this("run_loop", loopMdPath, cwd, requestId, sessionId, displayLoopMdPath) { }
}

internal sealed record SquadSdkRunLoopStopRequest(
    [property: JsonPropertyName("requestId")] string? RequestId,
    [property: JsonPropertyName("type")] string Type = "run_loop_stop");

internal sealed record SquadSdkRcStartRequest(
    [property: JsonPropertyName("port")] int Port,
    [property: JsonPropertyName("repo")] string Repo,
    [property: JsonPropertyName("branch")] string Branch,
    [property: JsonPropertyName("machine")] string Machine,
    [property: JsonPropertyName("squadDir")] string SquadDir,
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("sessionId"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SessionId = null,
    [property: JsonPropertyName("tunnelMode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TunnelMode = null,
    [property: JsonPropertyName("tunnelToken"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? TunnelToken = null,
    [property: JsonPropertyName("rcToken"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? RcToken = null,
    [property: JsonPropertyName("type")] string Type = "rc_start");

internal sealed record SquadSdkRcStopRequest(
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("type")] string Type = "rc_stop");

internal sealed record SquadSdkRcCommitBroadcastRequest(
    [property: JsonPropertyName("sha")] string Sha,
    [property: JsonPropertyName("url")] string? Url,
    [property: JsonPropertyName("type")] string Type = "rc_commit_broadcast");

internal sealed record SquadSdkRcStatusBroadcastRequest(
    [property: JsonPropertyName("status")] string Status,
    [property: JsonPropertyName("type")] string Type = "rc_status_broadcast");

internal sealed record RcAgentRosterEntry(
    [property: JsonPropertyName("handle")] string Handle,
    [property: JsonPropertyName("displayName")] string DisplayName,
    [property: JsonPropertyName("accentHex")] string AccentHex);

internal sealed record SquadSdkRcAgentRosterBroadcastRequest(
    [property: JsonPropertyName("agents")] List<RcAgentRosterEntry> Agents,
    [property: JsonPropertyName("type")] string Type = "rc_agent_roster_broadcast");

internal sealed record SquadSdkRcPromptBroadcastRequest(
    [property: JsonPropertyName("text")] string Text,
    [property: JsonPropertyName("type")] string Type = "rc_prompt_broadcast");

internal sealed record SquadSdkSubSquadsListRequest(
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("type")] string Type = "subsquads_list");

internal sealed record SquadSdkSubSquadsActivateRequest(
    [property: JsonPropertyName("subSquadName")] string SubSquadName,
    [property: JsonPropertyName("cwd")] string Cwd,
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("type")] string Type = "subsquads_activate");

internal sealed record SquadSdkPersonalListRequest(
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("type")] string Type = "personal_list");

internal sealed record SquadSdkPersonalInitRequest(
    [property: JsonPropertyName("requestId")] string RequestId,
    [property: JsonPropertyName("type")] string Type = "personal_init");

internal sealed class RecoverableSessionResetException : InvalidOperationException {
    public RecoverableSessionResetException(
        string message,
        bool sessionReadyObserved,
        bool observablePromptActivityObserved)
        : base(message) {
        SessionReadyObserved = sessionReadyObserved;
        ObservablePromptActivityObserved = observablePromptActivityObserved;
    }

    public bool SessionReadyObserved { get; }
    public bool ObservablePromptActivityObserved { get; }
    public bool CanRetryPromptWithFreshSession =>
        !SessionReadyObserved && !ObservablePromptActivityObserved;
}
