import { existsSync, readFileSync, readdirSync, statSync } from "node:fs";
import { randomUUID } from "node:crypto";
import os from "node:os";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { SquadClient } from "@bradygaster/squad-sdk/client";
import type { SquadSessionConfig } from "@bradygaster/squad-sdk/client";
import { minimatch } from "minimatch";
import {
    ProviderCapacityCoordinator,
    type ProviderCapacityPermit
} from "./providerCapacityCoordinator.js";

const RequestTreeInactivityTimeoutMs = 60 * 60 * 1000;
// The Copilot SDK interprets sendAndWait's timeout as a fixed wall-clock deadline.
// Request-tree inactivity is enforced below, so leave only a distant transport
// safety ceiling here rather than cutting off active descendant work after an hour.
const SessionTransportSafetyTimeoutMs = 0x7fffffff;
const CopilotAuthenticationLogLookbackMs = 2 * 60 * 1000;
const CopilotAuthenticationLogReadLimit = 256 * 1024;
const MissingCopilotAuthenticationMessage = "Session was not created with authentication info or custom provider";
const NamedAgentThrottleBaseDelayMs = 30 * 1000;
const NamedAgentThrottleMaxSingleDelayMs = 120 * 1000;
const ProviderRetryBudgetWindowMs = 2 * 60 * 1000;
const ProviderRetryBudgetLimit = 5;
const NamedAgentThrottleContinuationPrompt = [
    "Continue the delegated task from this existing session after provider throttling.",
    "Keep and use the analysis, repository reads, and tool results already gathered.",
    "Do not restart completed exploration or repeat the original assignment; finish the requested deliverable."
].join(" ");

type CopilotAuthenticationDiagnosticOptions = {
    logDirectory?: string;
    nowMs?: number;
};

export function enrichCopilotAuthenticationFailure(
    error: unknown,
    options: CopilotAuthenticationDiagnosticOptions = {}
): Error {
    const original = error instanceof Error ? error : new Error(String(error));
    if (!original.message.toLowerCase().includes(MissingCopilotAuthenticationMessage.toLowerCase()))
        return original;

    const serviceFailure = findRecentCopilotAuthenticationServiceFailure(options);
    if (!serviceFailure) {
        return new Error(
            `Copilot authentication could not be confirmed. ${MissingCopilotAuthenticationMessage}`);
    }

    const detail = serviceFailure.detail
        ? ` GitHub returned: ${serviceFailure.detail}`
        : " GitHub could not complete credential verification.";
    return new Error(
        `GitHub Copilot authentication lookup failed with HTTP ${serviceFailure.status}.${detail} ` +
        "The saved Copilot sign-in may still be valid; wait briefly and retry.");
}

function findRecentCopilotAuthenticationServiceFailure(
    options: CopilotAuthenticationDiagnosticOptions
): { status: string; detail?: string } | undefined {
    const logDirectory = options.logDirectory ?? path.join(
        process.env.COPILOT_HOME?.trim() || path.join(os.homedir(), ".copilot"),
        "logs");
    const nowMs = options.nowMs ?? Date.now();

    try {
        const candidates = readdirSync(logDirectory)
            .filter(fileName => /^process-.*\.log$/i.test(fileName))
            .map(fileName => {
                const fullPath = path.join(logDirectory, fileName);
                return { fullPath, modifiedMs: statSync(fullPath).mtimeMs };
            })
            .filter(candidate => {
                const ageMs = nowMs - candidate.modifiedMs;
                return ageMs >= -5_000 && ageMs <= CopilotAuthenticationLogLookbackMs;
            })
            .sort((left, right) => right.modifiedMs - left.modifiedMs);

        for (const candidate of candidates) {
            const text = readFileSync(candidate.fullPath, "utf8").slice(-CopilotAuthenticationLogReadLimit);
            const failures = [...text.matchAll(
                /Failed to fetch (?:OAuth|GitHub CLI) user login \((5\d\d)\):[^\r\n]*/gi)];
            const failure = failures.at(-1);
            if (!failure)
                continue;

            const returnedDetails = [...text.matchAll(/GitHub returned:\s*([^\r\n]+)/gi)];
            const returnedDetail = returnedDetails.at(-1)?.[1]?.trim();
            return {
                status: failure[1],
                detail: returnedDetail && returnedDetail.length <= 500
                    ? returnedDetail
                    : undefined
            };
        }
    }
    catch {
        // Diagnostics are supplemental. Never replace the original auth failure
        // merely because the third-party log directory is unavailable or malformed.
    }

    return undefined;
}

export type CastingProtectionPaths = {
    castingTeamRoot?: string;
    castingProtectedPaths?: string[];
};

export type SquadPromptRequest = CastingProtectionPaths & {
    cwd: string;
    /** Host assessment only: missing/invalid values protect casting; only explicit false enables legacy tools. */
    protectCasting?: boolean;
    sessionId?: string;
    configDir?: string;
    model?: string;
    profileId?: string;
    reasoningEffort?: string;
    namedAgentRoutes?: SquadNamedAgentRoute[];
    temporaryAgentRoute?: SquadNamedAgentRoute;
    planDelegationGuard?: PlanDelegationGuard;
};

export function reserveProviderRetryTimestamp(
    existingTimestamps: number[],
    now: number,
    minimumDelayMs: number,
    windowMs = ProviderRetryBudgetWindowMs,
    limit = ProviderRetryBudgetLimit
): { attempts: number[]; scheduledAt: number } {
    const attempts = existingTimestamps
        .filter(timestamp => timestamp > now - windowMs)
        .sort((left, right) => left - right);
    let scheduledAt = now + Math.max(0, minimumDelayMs);

    while (true) {
        const recentAtSlot = attempts.filter(timestamp =>
            timestamp > scheduledAt - windowMs && timestamp <= scheduledAt);
        if (recentAtSlot.length < limit)
            break;
        scheduledAt = recentAtSlot[0] + windowMs + 1;
    }

    attempts.push(scheduledAt);
    attempts.sort((left, right) => left - right);
    return { attempts, scheduledAt };
}

export type PlanDelegationGuard = {
    knownPlans: Array<{
        planId: string;
        workItemIds: string[];
    }>;
    active?: {
        planId: string;
        revision: string;
        workItemId: string;
        phase: "implementation" | "verification" | "validation";
        attemptId?: string;
        branch: string;
        currentBranch: string;
        workspacePath: string;
        agentHandles: string[];
    };
};

export type SquadPrepareSessionRequest = CastingProtectionPaths & {
    cwd: string;
    protectCasting?: boolean;
    sessionId?: string;
    configDir?: string;
    model?: string;
    profileId?: string;
    reasoningEffort?: string;
    namedAgentRoutes?: SquadNamedAgentRoute[];
    temporaryAgentRoute?: SquadNamedAgentRoute;
};

type SquadSessionRequest = SquadPromptRequest & {
    castingProtection?: CastingProtection;
    parentSessionId?: string;
    requireSameSession?: boolean;
    providerOverride?: SquadSessionConfig["provider"] | null;
    providerOverrideSpecified?: boolean;
    disableReasoningSummary?: boolean;
    exposeNamedAgentTool?: boolean;
    requestTreeActivityMonitor?: RequestTreeActivityMonitor;
};

export class RequestTreeActivityMonitor {
    public readonly expired: Promise<never>;
    private readonly aborters = new Map<string, () => void | Promise<void>>();
    private timer: ReturnType<typeof setTimeout> | undefined;
    private rejectExpired!: (reason: Error) => void;
    private stopped = false;

    public constructor(private readonly timeoutMs = RequestTreeInactivityTimeoutMs) {
        if (!Number.isFinite(timeoutMs) || timeoutMs <= 0)
            throw new Error("Request-tree inactivity timeout must be a positive finite number.");

        this.expired = new Promise<never>((_resolve, reject) => {
            this.rejectExpired = reject;
        });
        this.markActivity();
    }

    public markActivity(): void {
        if (this.stopped)
            return;

        if (this.timer)
            clearTimeout(this.timer);
        this.timer = setTimeout(() => this.expire(), this.timeoutMs);
    }

    public registerSession(
        sessionId: string,
        aborter: () => void | Promise<void>
    ): () => void {
        if (this.stopped)
            return () => { };

        this.aborters.set(sessionId, aborter);
        this.markActivity();
        return () => {
            if (this.aborters.get(sessionId) === aborter)
                this.aborters.delete(sessionId);
        };
    }

    public stop(): void {
        if (this.stopped)
            return;

        this.stopped = true;
        if (this.timer)
            clearTimeout(this.timer);
        this.timer = undefined;
        this.aborters.clear();
    }

    private expire(): void {
        if (this.stopped)
            return;

        this.stopped = true;
        this.timer = undefined;
        const error = new Error(
            `Timeout after ${this.timeoutMs}ms without meaningful activity in the request tree`);
        this.rejectExpired(error);
        for (const aborter of this.aborters.values())
            void Promise.resolve().then(aborter).catch(() => { });
        this.aborters.clear();
    }
}

export type SquadNamedAgentRoute = {
    handle: string;
    displayName: string;
    role?: string;
    charterContent?: string;
    model?: string;
    reasoningEffort?: string;
    provider?: SquadSessionConfig["provider"] | null;
    profileId?: string;
    profileAlias?: string;
};

export type SquadDelegationRequest = CastingProtectionPaths & {
    cwd: string;
    protectCasting?: boolean;
    sessionId: string;
    configDir?: string;
    model?: string;
    profileId?: string;
    selectedOption: string;
    targetAgent: string;
    approvalGroupContext?: string;
    namedAgentRoutes?: SquadNamedAgentRoute[];
    temporaryAgentRoute?: SquadNamedAgentRoute;
};

export type SquadNamedAgentRequest = CastingProtectionPaths & {
    cwd: string;
    protectCasting?: boolean;
    selectedOption: string;
    handoffContext?: string;
    targetAgent: string;
    parentSessionId?: string;
    namedAgentSessionId?: string;
    charterContent?: string;
    configDir?: string;
    model?: string;
    reasoningEffort?: string;
    approvalGroupContext?: string;
    agentRoute?: SquadNamedAgentRoute;
    temporaryAgentRoute?: SquadNamedAgentRoute;
};

export type SquadPromptAttachment = {
    type: "file";
    path: string;
    displayName?: string;
} | {
    type: "directory";
    path: string;
    displayName?: string;
} | {
    type: "selection";
    filePath: string;
    displayName: string;
    selection?: {
        start: { line: number; character: number };
        end: { line: number; character: number };
    };
    text?: string;
};

export type SessionReadyInfo = {
    sessionId: string;
    steeringTurnId: string;
    resumed: boolean;
    sessionReuseKind?: string;
    sessionAcquireDurationMs?: number;
    sessionResumeDurationMs?: number;
    sessionCreateDurationMs?: number;
    sessionResumeFailureMessage?: string;
    sessionAgeMs?: number;
    sessionPromptCountBeforeCurrent?: number;
    sessionPromptCountIncludingCurrent?: number;
    backgroundAgentCount?: number;
    backgroundShellCount?: number;
    knownSubagentCount?: number;
    activeToolCount?: number;
    cachedAssistantChars?: number;
};

export type ToolLifecycleEvent = {
    parentToolCallId?: string;
    toolCallId: string;
    toolName: string;
    args?: unknown;
    startedAt: string;
    finishedAt?: string;
    description?: string;
    command?: string;
    path?: string;
    intent?: string;
    skill?: string;
    progressMessage?: string;
    partialOutput?: string;
    outputText?: string;
    success?: boolean;
};

export type ToolArgsRewriteEvent = {
    toolName: string;
    reason: string;
    originalCommand: string;
    modifiedCommand: string;
};

export type BackgroundAgentInfo = {
    agentId: string;
    toolCallId?: string;
    agentType?: string;
    status?: string;
    description?: string;
    prompt?: string;
    error?: string;
    startedAt?: string;
    completedAt?: string;
    latestResponse?: string;
    latestIntent?: string;
    recentActivity?: string[];
    agentName?: string;
    agentDisplayName?: string;
    model?: string;
    totalToolCalls?: number;
    totalInputTokens?: number;
    totalOutputTokens?: number;
    workingDirectory?: string;
};

export type BackgroundShellInfo = {
    shellId: string;
    status?: string;
    description?: string;
    command?: string;
    startedAt?: string;
    completedAt?: string;
    recentOutput?: string;
    pid?: number;
};

export type BackgroundTaskSnapshot = {
    agents: BackgroundAgentInfo[];
    shells: BackgroundShellInfo[];
};

export type SubagentLifecycleInfo = {
    toolCallId?: string;
    agentId?: string;
    agentName: string;
    agentDisplayName?: string;
    agentDescription?: string;
    prompt?: string;
    error?: string;
    model?: string;
    requestedModel?: string;
    profileId?: string;
    profileAlias?: string;
    providerBaseUrl?: string;
    providerType?: string;
    wireApi?: string;
    providerSessionId?: string;
    steeringTurnId?: string;
    totalToolCalls?: number;
    totalTokens?: number;
    durationMs?: number;
    retryCount?: number;
    retryDelayMs?: number;
    totalRetryDelayMs?: number;
    retryAt?: string;
    workingDirectory?: string;
    latestResponse?: string;
    hostProtocolVerified?: boolean;
    hostProtocol?: string;
    hostProtocolGroupId?: string;
    hostProtocolBaseRevision?: string;
    hostProtocolCorrelationSource?: string;
};

export type SubagentTranscriptInfo = {
    parentToolCallId: string;
    agentId?: string;
    agentName?: string;
    agentDisplayName?: string;
    agentDescription?: string;
    text?: string;
    reasoningText?: string;
    phase?: string;
    isFinal?: boolean;
    messageId?: string;
};

export type WatchFleetInfo = {
    cycleId?: string;
    fleetSize?: number;
    prompt?: string;
};

export type WatchWaveInfo = {
    cycleId?: string;
    waveIndex?: number;
    waveCount?: number;
    agentCount?: number;
};

export type WatchHydrationInfo = {
    cycleId?: string;
    phase?: string;
};

export type WatchRetroInfo = {
    cycleId?: string;
    summary?: string;
};

export type WatchMonitorInfo = {
    cycleId?: string;
    channel?: string;
    sent?: boolean;
    recipient?: string;
};

export type SquadRunHandlers = {
    onSessionReady?: (session: SessionReadyInfo) => void;
    onThinkingStarted?: (speaker?: string, reasoningId?: string) => void;
    onThinking?: (text: string, speaker?: string) => void;
    onCommentary?: (text: string, speaker?: string, messageId?: string, isFinal?: boolean) => void;
    onUsage?: (usage: {
        model?: string;
        inputTokens?: number;
        outputTokens?: number;
        totalTokens?: number;
    }) => void;
    onContextUsage?: (usage: {
        sessionId: string;
        requestId?: string;
        retainedTokens?: number;
        maxContextWindowTokens?: number;
        contextTelemetryAt?: string;
        contextTelemetryAvailable: boolean;
        contextTelemetryUnavailableReason?: string;
    }) => void;
    onToolStart?: (tool: ToolLifecycleEvent) => void;
    onToolProgress?: (tool: ToolLifecycleEvent) => void;
    onToolComplete?: (tool: ToolLifecycleEvent) => void;
    onToolArgsRewritten?: (rewrite: ToolArgsRewriteEvent) => void;
    onDelta?: (markdownChunk: string) => void;
    onDone?: (finalMessage: unknown) => void;
    onAborted?: () => void;
};

export type SquadBridgeHandlers = {
    onBackgroundTasksChanged?: (sessionId: string, tasks: BackgroundTaskSnapshot) => void;
    onTaskComplete?: (sessionId: string, summary?: string) => void;
    onSubagentStarted?: (sessionId: string, subagent: SubagentLifecycleInfo) => void;
    onSubagentSessionReady?: (sessionId: string, subagent: SubagentLifecycleInfo) => void;
    onSubagentCompleted?: (sessionId: string, subagent: SubagentLifecycleInfo) => void;
    onSubagentFailed?: (sessionId: string, subagent: SubagentLifecycleInfo) => void;
    onSubagentThrottled?: (sessionId: string, subagent: SubagentLifecycleInfo) => void;
    onSubagentResumed?: (sessionId: string, subagent: SubagentLifecycleInfo) => void;
    onSubagentRouteFallback?: (sessionId: string, subagent: SubagentLifecycleInfo) => void;
    onDelegationRepaired?: (sessionId: string, message: string) => void;
    onSubagentMessageDelta?: (sessionId: string, subagent: SubagentTranscriptInfo) => void;
    onSubagentThinkingDelta?: (sessionId: string, subagent: SubagentTranscriptInfo) => void;
    onSubagentMessage?: (sessionId: string, subagent: SubagentTranscriptInfo) => void;
    onSubagentToolStart?: (sessionId: string, subagent: SubagentLifecycleInfo, tool: ToolLifecycleEvent) => void;
    onSubagentToolProgress?: (sessionId: string, subagent: SubagentLifecycleInfo, tool: ToolLifecycleEvent) => void;
    onSubagentToolComplete?: (sessionId: string, subagent: SubagentLifecycleInfo, tool: ToolLifecycleEvent) => void;
    // Watch lifecycle handlers — stubbed pending SDK stabilization of watch.* events
    onWatchFleetDispatched?: (sessionId: string, info: WatchFleetInfo) => void;
    onWatchWaveDispatched?: (sessionId: string, info: WatchWaveInfo) => void;
    onWatchHydration?: (sessionId: string, info: WatchHydrationInfo) => void;
    onWatchRetro?: (sessionId: string, info: WatchRetroInfo) => void;
    onWatchMonitorNotification?: (sessionId: string, info: WatchMonitorInfo) => void;
};

type ActiveToolContext = Omit<
    ToolLifecycleEvent,
    "toolCallId" | "finishedAt" | "progressMessage" | "partialOutput" | "outputText" | "success"
>;

type SquadSession = Awaited<ReturnType<SquadClient["createSession"]>>;

type RequestContext = {
    steeringTurnId: string;
    aborted: boolean;
    handlers: SquadRunHandlers;
    streamedMessageContent: string;
    emittedReasoningById: Map<string, string>;
    reasoningReplay: ReasoningReplayState;
    activeReasoningId?: string;
    activeAnonymousReasoningContent: string;
    pendingMessageReasoningByText: Map<string, number>;
    pendingIdentifiedReasoningByText: Map<string, number>;
    lastFinalReasoningContent?: string;
    lastFinalReasoningMessageId?: string;
    lastFinalReasoningMessageContent?: string;
    emittedLocalThinkByMessageId: Map<string, string>;
    activeLocalThinkMessageId?: string;
    activeAnonymousLocalThinkContent: string;
    lastFinalLocalThinkMessageId?: string;
    lastFinalLocalThinkContent?: string;
    lastAssistantMessageContent: string;
    localThinkState: LocalThinkStreamState;
    hiddenAdditionalContext?: string;
    planDelegationGuard?: PlanDelegationGuard;
    planLaunchCorrectionCount: number;
    planDelegationsByWorkAndAgent: Map<string, Promise<string>>;
    hasObservableActivity: boolean;
    requestTreeActivityMonitor: RequestTreeActivityMonitor;
};

type LocalThinkStreamState = {
    mode: "response" | "thinking";
    buffer: string;
    emittedResponse: boolean;
};

type SessionState = {
    session: SquadSession;
    castingProtection: CastingProtection;
    client?: SquadClient;
    reasoningSummaryRequested?: boolean;
    reasoningSummaryFallbackKey?: string;
    activeTools: Map<string, ActiveToolContext>;
    backgroundTasks: BackgroundTaskSnapshot;
    subagentsByToolCallId: Map<string, SubagentLifecycleInfo>;
    backgroundTaskIdsByToolCallId: Map<string, string>;
    subagentReasoningByToolCallId: Map<string, string>;
    subagentPendingMessageReasoningByToolCallId?: Map<string, string>;
    subagentPendingIdentifiedReasoningByToolCallId?: Map<string, string>;
    currentRequest?: RequestContext;
    lastAssistantMessageContent: string;
    createdAt: number;
    completedPromptCount: number;
    workingDirectory: string;
    canonicalWorkingDirectory: string;
    namedAgentRoutes: SquadNamedAgentRoute[];
    temporaryAgentRoute?: SquadNamedAgentRoute;
};

type CastingProtection = {
    protected: boolean;
    teamRoots?: string[];
    protectedPaths?: string[];
};

function canonicalizeWorkingDirectory(cwd: string): string {
    const resolved = path.resolve(cwd);
    const root = path.parse(resolved).root;
    const normalized = resolved.length > root.length && resolved.endsWith(path.sep)
        ? resolved.slice(0, -1)
        : resolved;
    return process.platform === "win32" ? normalized.toLowerCase() : normalized;
}

const CastingProtectionInstruction =
    "SquadDash casting protection is active for the resolved team root and explicit protected paths. " +
    "Do not directly mutate team.md, routing.md, casting registry.json/history.json/policy.json, " +
    "or agent membership directories/charter.md. Do not run squad cast with --name/--role/--force, " +
    "squad hire, or squad roster add/remove through AI tools. Reads, cast listing, ordinary coding, " +
    "builds, shells, git, and delegation remain available. Native task is blocked because its children " +
    "do not inherit these guards; use delegate_roster_agent for available roster agents or " +
    "delegate_temporary_agent for temporary workers, including from delegated sessions. " +
    "For a protected mutation, request an explicit " +
    "confirmed host action using the C# selected CLI path for a verified supported operation; " +
    "otherwise report the operation as unsupported.";

function resolveCastingPath(value: string, cwd: string): string {
    const windows = process.platform === "win32" || /^[a-z]:[\\/]|^\\\\/i.test(cwd) ||
        /^[a-z]:[\\/]|^\\\\/i.test(value);
    const api = windows ? path.win32 : path.posix;
    const resolved = api.resolve(cwd, value.replace(/[\\/]/g, api.sep));
    return (windows ? resolved.toLowerCase() : resolved).replace(/\\/g, "/").replace(/\/$/, "");
}

function mergeCastingPaths(state: CastingProtection, options: CastingProtectionPaths, cwd: string): void {
    const roots = state.teamRoots ??= [];
    if (options.castingTeamRoot || roots.length === 0) {
        const root = resolveCastingPath(options.castingTeamRoot || ".squad", cwd);
        if (!roots.includes(root))
            roots.push(root);
    }
    const paths = state.protectedPaths ??= [];
    for (const value of options.castingProtectedPaths ?? []) {
        const resolved = resolveCastingPath(value, cwd);
        if (!paths.includes(resolved))
            paths.push(resolved);
    }
}

function isProtectedCastingPath(value: string, cwd: string, state: CastingProtection, includeAncestors = true): boolean {
    const candidate = resolveCastingPath(value.replace(/^["']|["']$/g, ""), cwd);
    const paths = [
        ...state.protectedPaths ?? [],
        ...(state.teamRoots ?? []).flatMap(root => [
            `${root}/team.md`, `${root}/routing.md`,
            ...["registry", "history", "policy"].map(name => `${root}/casting/${name}.json`)
        ])
    ];
    // Directory removals/moves also change membership. Agent history, notes, skills, etc. are not charters.
    if (paths.some(target => target === candidate || (includeAncestors && target.startsWith(`${candidate}/`))))
        return true;
    for (const root of state.teamRoots ?? []) {
        if (candidate.startsWith(`${root}/agents/`)) {
            const relative = candidate.slice(`${root}/agents/`.length);
            if (/^[^/]+\/charter\.md$/i.test(relative) ||
                (!relative.includes("/") && !path.posix.extname(relative)))
                return true;
        }
        if (candidate === `${root}/agents`)
            return true;
    }
    if (/[*?[]/.test(candidate)) {
        const matches = (target: string, pattern: string) => {
            const options = { dot: true, nobrace: true, noext: true, nonegate: true, nocomment: true };
            // Shell permission requests do not identify the shell. Recognize both POSIX
            // negation and PowerShell's literal !/^ bracket members.
            if (minimatch(target, pattern, options))
                return true;
            const powerShellPattern = pattern.replace(/\[([^\]/]+)\]|[.*+?^${}()|[\]\\]/g,
                (token, members: string | undefined) => {
                    if (members !== undefined) {
                        const invalidRange = [...members.matchAll(/(.)-(.)/g)]
                            .some(match => match[1].charCodeAt(0) > match[2].charCodeAt(0));
                        return invalidRange ? token.replace(/[.*+?^${}()|[\]\\]/g, "\\$&")
                            : `[${members.replace(/[\\^[]/g, "\\$&")}]`;
                    }
                    return token === "*" ? "[^/]*" : token === "?" ? "[^/]" : "\\" + token;
                });
            return new RegExp(`^${powerShellPattern}$`).test(target);
        };
        const segments = candidate.split("/");
        return paths.some(target => matches(target, candidate) ||
            (includeAncestors && target.split("/").some((_, index, parts) =>
                matches(parts.slice(0, index).join("/"), candidate)))) ||
            (state.teamRoots ?? []).some(root => {
                const charter = [...root.split("/"), "agents", null, "charter.md"];
                return (includeAncestors ? segments.length <= charter.length : segments.length === charter.length) &&
                    segments.every((segment, index) =>
                        charter[index] === null || matches(charter[index]!, segment));
            });
    }
    return false;
}

function castingPatchPaths(patch: string): string[] {
    return [...patch.matchAll(/^(\*\*\* (?:Add File|Update File|Delete File|Move to): |(?:---|\+\+\+) |rename (?:from|to) )(.+)$/gm)]
        .map(match => {
            const value = match[2].replace(/\r$/, "").split("\t")[0];
            return /^(?:---|\+\+\+)/.test(match[1]) ? value.replace(/^(?:a|b)\//, "") : value;
        })
        .filter(value => value !== "/dev/null");
}

function castingToolPaths(args: unknown): string[] {
    if (!args || typeof args !== "object")
        return [];
    return Object.entries(args).flatMap(([key, value]): string[] => {
        if (/^(?:path|paths|file_?path|file_?name|source|destination|source_?path|destination_?path|old_?path|new_?path|target|target_?path|from|to)$/i.test(key))
            return typeof value === "string" ? [value] : Array.isArray(value) ? value.filter(v => typeof v === "string") : [];
        if (/^(?:patch|diff|input)$/i.test(key) && typeof value === "string")
            return castingPatchPaths(value);
        return typeof value === "object" ? castingToolPaths(value) : [];
    });
}

// Targeted recognition, not a sandbox: indirect writes via scripts, aliases, symlinks,
// build steps, or delegated shells are accepted residual risk. Do not disable ordinary tools.
function isCastingShellMutation(command: string, cwd: string, state: CastingProtection): boolean {
    command = command.replace(/'[^']*'|"(?:`[\s\S]|[^"`])*"|`(?:\r\n|[\s\S])/g,
        token => /^`\r?\n$/.test(token) ? "" : token);
    // Keep direct literal PowerShell arrays/lists attached to their command, not as subshell boundaries.
    const tokens = command.match(/(?:-[\w]+:)?@?\(\s*(?:;\s*)*(?:"(?:`[\s\S]|[^"`])*"|'[^']*')(?:(?:[^\S\r\n]*[,;\r\n])+[^\S\r\n]*(?:"(?:`[\s\S]|[^"`])*"|'[^']*'))*\s*(?:;\s*)*\)|(?:`[\s\S]|[^\s"'`;&|<>()]+|"(?:`[\s\S]|[^"`])*"|'[^']*')+|&&|\|\||>>?|[;&|()<]|\n/g) ?? [];
    const escapes: Record<string, string> = {
        "0": "\0", a: "\x07", b: "\b", e: "\x1b", f: "\f", n: "\n", r: "\r", t: "\t", v: "\v",
        "\n": "", "\r\n": ""
    };
    const decode = (value: string) => value.replace(/`(u\{[0-9a-fA-F]{1,6}\}|\r\n|[\s\S])/g, (literal, escaped: string) => {
        if (escaped.startsWith("u{")) {
            const codePoint = Number.parseInt(escaped.slice(2, -1), 16);
            return codePoint <= 0x10ffff ? String.fromCodePoint(codePoint) : literal;
        }
        return escapes[escaped] ?? escaped;
    });
    const unquote = (token: string) => token.replace(/'([^']*)'|"((?:`[\s\S]|[^"`])*)"|`(u\{[0-9a-fA-F]{1,6}\}|\r\n|[\s\S])/g,
        (_, single: string | undefined, double: string | undefined, escaped: string | undefined) =>
            single ?? decode(double ?? "`" + escaped));
    const executable = (token: string) => unquote(token).replace(/\\/g, "/").split("/").at(-1)!
        .toLowerCase().replace(/\.(?:exe|cmd|bat|ps1)$/, "");
    const protectedPath = (token: string) => isProtectedCastingPath(token, cwd, state);
    let segment: string[] = [];
    const check = (): boolean => {
        if (!segment.length)
            return false;
        let words = segment;
        let name = executable(words[0]);
        if (["npx", "npm", "pnpm", "yarn", "bun"].includes(name)) {
            const index = words.findIndex(word => /^(?:squad|@bradygaster\/squad-cli)(?:@.*)?$/i.test(unquote(word)));
            if (index >= 0) {
                words = words.slice(index);
                name = "squad";
            }
        }
        const rawArgs = words.slice(1).reduce<string[]>((result, word) => {
            if (result.at(-1)?.endsWith(","))
                result[result.length - 1] += word;
            else
                result.push(word);
            return result;
        }, []);
        const args = rawArgs.map(unquote);
        if (name === "squad") {
            const verb = args[0]?.toLowerCase();
            return verb === "hire" ||
                (verb === "roster" && /^(?:add|remove)$/i.test(args[1] ?? "")) ||
                (verb === "cast" && args.some(arg => /^--(?:name|role|force)(?:=|$)/i.test(arg)));
        }
        if (["pwsh", "powershell", "bash", "sh", "cmd"].includes(name)) {
            const index = args.findIndex(arg => /^(?:-c|-command|\/c)$/i.test(arg));
            if (index >= 0 && isCastingShellMutation(args.slice(index + 1).join(" "), cwd, state))
                return true;
        }
        if (["cd", "chdir", "set-location", "push-location", "pushd"].includes(name)) {
            const target = args.find(arg => !arg.startsWith("-"));
            if (target)
                cwd = resolveCastingPath(target, cwd);
            return false;
        }
        if (name === "apply_patch" || name === "patch")
            return castingPatchPaths(command).some(protectedPath);
        if (name === "git") {
            let index = 0;
            let gitCwd = cwd;
            while (args[index]?.startsWith("-")) {
                const option = args[index++];
                if (option === "-C" && args[index])
                    gitCwd = resolveCastingPath(args[index++], gitCwd);
                else if (["-c", "--git-dir", "--work-tree"].includes(option))
                    index++;
            }
            return /^(?:rm|mv|restore|checkout)$/i.test(args[index] ?? "") &&
                args.slice(index + 1).some(arg => !arg.startsWith("-") &&
                    isProtectedCastingPath(arg, gitCwd, state));
        }
        if (["sed", "perl"].includes(name))
            return args.some(arg => /^-.*i/.test(arg)) && args.some(protectedPath);
        if (!/^(?:set-content|add-content|clear-content|clc|out-file|sc|ac|new-item|ni|remove-item|ri|rm|rmdir|rd|del|erase|unlink|move-item|mi|mv|move|rename-item|ren|rename|copy-item|copy|cp|cpi|tee|tee-object|touch|mkdir|md|truncate)$/i.test(name))
            return false;
        const targets: string[] = [];
        const operands: string[] = [];
        const operandGroups: string[][] = [];
        const destinations: string[] = [];
        let newName: string | undefined;
        let itemName: string | undefined;
        const pathValues = (value: string) =>
            (value.replace(/^@?\(\s*|\s*\)$/g, "").match(/(?:`[\s\S]|[^,;\r\n"'`]+|"(?:`[\s\S]|[^"`])*"|'[^']*')+/g) ?? [])
                .map(value => value.trim()).filter(value => value.length > 0).map(unquote);
        for (let i = 0; i < rawArgs.length; i++) {
            if (/^-(?:literalpath|path|filepath|destination|target|newname|name)(?::|$)/i.test(args[i])) {
                const option = args[i].split(":")[0].toLowerCase();
                const colon = rawArgs[i].indexOf(":");
                const value = colon < 0 ? rawArgs[++i] ?? "" : rawArgs[i].slice(colon + 1);
                if (option === "-newname")
                    newName = pathValues(value).join(" ");
                else if (option === "-name")
                    itemName = pathValues(value).join(" ");
                else
                    (option === "-destination" || option === "-target" ? destinations : targets).push(...pathValues(value));
            } else if (/^-(?:value|inputobject|encoding|itemtype|type|filter|include|exclude)(?::|$)/i.test(args[i])) {
                if (!args[i].includes(":"))
                    i++;
            } else if (!args[i].startsWith("-")) {
                const values = pathValues(rawArgs[i]);
                operands.push(...values);
                operandGroups.push(values);
            }
        }
        if (/^(?:rename-item|ren|rename)$/i.test(name)) {
            const sources = targets.length ? targets : operands.slice(0, 1);
            const destination = newName ?? operands[targets.length ? 0 : 1];
            return sources.some(source => protectedPath(source) || (destination !== undefined &&
                protectedPath(`${resolveCastingPath(source, cwd).split("/").slice(0, -1).join("/")}/${destination}`)));
        }
        if (/^(?:new-item|ni|mkdir|md)$/i.test(name)) {
            const parents = /^(?:mkdir|md)$/i.test(name)
                ? [...targets, ...operands]
                : targets.length ? targets : operandGroups[0] ?? [];
            if (!parents.length && itemName !== undefined)
                parents.push(".");
            return parents.some(parent => isProtectedCastingPath(
                itemName === undefined ? parent : resolveCastingPath(itemName, resolveCastingPath(parent, cwd)),
                cwd, state, false));
        }
        if (/^(?:set-content|add-content|sc|ac|out-file)$/i.test(name))
            return (targets.length ? targets : operandGroups[0] ?? []).some(protectedPath);
        if (/^(?:copy-item|copy|cp|cpi|move-item|mi|mv|move)$/i.test(name)) {
            const sources = [...targets, ...(destinations.length ? operands : operands.slice(0, -1))];
            if (/^(?:move-item|mi|mv|move)$/i.test(name) && sources.some(protectedPath))
                return true;
            const directoryPaths = [
                ...(state.teamRoots ?? []).flatMap(root => [root, `${root}/casting`, `${root}/agents`]),
                ...(state.protectedPaths ?? []).map(target => path.posix.dirname(target))
            ];
            return (destinations.length ? destinations : operands.slice(-1)).some(destination => {
                const resolved = resolveCastingPath(destination, cwd);
                const isDirectory = /[\\/]$/.test(destination) ||
                    directoryPaths.some(directory => directory === resolved || directory.startsWith(`${resolved}/`)) ||
                    (!/[*?[]/.test(resolved) && statSync(resolved, { throwIfNoEntry: false })?.isDirectory());
                return isDirectory
                    ? sources.some(source => protectedPath(`${resolved}/${path.posix.basename(resolveCastingPath(source, cwd))}`))
                    : protectedPath(destination);
            });
        }
        return [...targets, ...destinations, ...operands].some(protectedPath);
    };
    for (let i = 0; i < tokens.length; i++) {
        if (/^>>?$/.test(tokens[i])) {
            if (tokens[i + 1] && protectedPath(unquote(tokens[++i])))
                return true;
        } else if (/^(?:;|&&|\|\||\||&|\n|\(|\))$/.test(tokens[i])) {
            if (check())
                return true;
            segment = [];
        } else {
            segment.push(tokens[i]);
        }
    }
    return check();
}

export function checkProtectedCastingTool(
    protectCasting: unknown,
    toolName: unknown,
    toolArgs?: unknown,
    options: CastingProtectionPaths & { cwd?: string; castingProtection?: CastingProtection } = {}
): { permissionDecision: "deny"; permissionDecisionReason: string } | undefined {
    if (protectCasting === false)
        return undefined;
    const cwd = options.cwd ?? process.cwd();
    const state = options.castingProtection ?? { protected: true };
    mergeCastingPaths(state, options, cwd);
    const name = typeof toolName === "string" ? toolName.toLowerCase().split(/\.|__/).at(-1)! : "";
    const args = toolArgs && typeof toolArgs === "object" ? toolArgs as Record<string, unknown> : {};
    let denied = false;
    if (name === "task") {
        denied = true;
    } else if (name === "parallel" && Array.isArray(args.tool_uses)) {
        denied = args.tool_uses.some(call => checkProtectedCastingTool(
            true, call.recipient_name, call.parameters, { cwd, castingProtection: state }));
    } else if (/^(?:powershell|pwsh|bash|sh|shell|terminal|exec|execute|run_command|write_powershell|write_bash)$/.test(name)) {
        const command = typeof toolArgs === "string" ? toolArgs :
            args.command ?? args.fullCommandText ?? args.input ?? args.script ?? args.cmd;
        denied = typeof command === "string" && isCastingShellMutation(
            name.startsWith("write_") ? command.replace(/\{enter\}/gi, "\n") : command, cwd, state);
    } else if (/(?:^|_)(?:edit|create|write|replace|patch|move|copy|rename|delete|remove|mkdir|rmdir|update|insert)(?:_|$)/.test(name) ||
        name === "str_replace_editor") {
        if (args.command !== "view") {
            const pathArgs = /(?:^|_)copy(?:_|$)/.test(name)
                ? Object.fromEntries(Object.entries(args).filter(([key]) => /^(?:destination|destination_?path|target|target_?path|to)$/i.test(key)))
                : toolArgs;
            const paths = typeof pathArgs === "string" ? castingPatchPaths(pathArgs) : castingToolPaths(pathArgs);
            const createOnly = /^(?:create|create_file|create_directory|mkdir)$/.test(name);
            denied = paths.some(value => isProtectedCastingPath(value, cwd, state, !createOnly));
        }
    }
    if (!denied)
        return undefined;
    return {
        permissionDecision: "deny",
        permissionDecisionReason: CastingProtectionInstruction
    };
}

function containsNativeTaskLaunch(toolName: unknown, toolArgs: unknown): boolean {
    const name = typeof toolName === "string"
        ? toolName.toLowerCase().split(/\.|__/).at(-1) ?? ""
        : "";
    if (name === "task")
        return true;
    if (name !== "parallel" || !toolArgs || typeof toolArgs !== "object")
        return false;
    const toolUses = (toolArgs as Record<string, unknown>).tool_uses;
    return Array.isArray(toolUses) && toolUses.some(call => {
        if (!call || typeof call !== "object")
            return false;
        const nested = call as Record<string, unknown>;
        return containsNativeTaskLaunch(nested.recipient_name, nested.parameters);
    });
}

const GenericIdentityKeys = new Set([
    "agent",
    "backgroundagent",
    "default",
    "general",
    "generalpurpose",
    "purpose",
    "squad",
    "task",
    "worker"
]);

function normalizeOptionalString(value: string | undefined): string | undefined {
    const trimmed = value?.trim();
    return trimmed && trimmed.length > 0 ? trimmed : undefined;
}

export type StagedPlanRevisionRequestCorrelation = {
    groupId: string;
    baseRevision: string;
};

type StagedPlanRevisionRequestEnvelope = StagedPlanRevisionRequestCorrelation & {
    definition: string;
    protocol: string;
    outline?: string;
    sizeClass?: "small" | "medium" | "large";
};

type StagedPlanRevisionCorrelationSource = "tool_metadata" | "marked_envelope" | "structural_envelope";

type StagedPlanRevisionCorrelation = {
    request: StagedPlanRevisionRequestCorrelation;
    source: StagedPlanRevisionCorrelationSource;
};

const StagedPlanRevisionRequestMarker = "STAGED_PLAN_REVISION_REQUEST_JSON:";
const StagedPlanRevisionResponseMarker = "STAGED_PLAN_REVISION_JSON:";
export const StagedPlanRevisionHostProtocol = "staged_plan_revision";
export const TaskPlanProposalHostProtocol = "task_plan_proposal";

function countOccurrences(text: string, value: string): number {
    let count = 0;
    let index = 0;
    while ((index = text.indexOf(value, index)) >= 0) {
        count++;
        index += value.length;
    }
    return count;
}

function extractJsonObjectAfterMarker(text: string, marker: string): Record<string, unknown> | undefined {
    if (countOccurrences(text, marker) !== 1)
        return undefined;

    const markerIndex = text.indexOf(marker);
    const objectStart = text.indexOf("{", markerIndex + marker.length);
    if (objectStart < 0)
        return undefined;

    let depth = 0;
    let inString = false;
    let escaped = false;
    for (let index = objectStart; index < text.length; index++) {
        const current = text[index];
        if (inString) {
            if (escaped) {
                escaped = false;
            }
            else if (current === "\\") {
                escaped = true;
            }
            else if (current === '"') {
                inString = false;
            }
            continue;
        }

        if (current === '"') {
            inString = true;
            continue;
        }
        if (current === "{") {
            depth++;
            continue;
        }
        if (current !== "}")
            continue;

        depth--;
        if (depth !== 0)
            continue;

        try {
            const parsed = JSON.parse(text.slice(objectStart, index + 1));
            return parsed && typeof parsed === "object" && !Array.isArray(parsed)
                ? parsed as Record<string, unknown>
                : undefined;
        }
        catch {
            return undefined;
        }
    }

    return undefined;
}

function extractTopLevelJsonObjects(text: string): Record<string, unknown>[] {
    const objects: Record<string, unknown>[] = [];
    let objectStart = -1;
    let depth = 0;
    let inString = false;
    let escaped = false;

    for (let index = 0; index < text.length; index++) {
        const current = text[index];
        if (inString) {
            if (escaped) {
                escaped = false;
                continue;
            }
            if (current === "\\") {
                escaped = true;
                continue;
            }
            if (current === '"')
                inString = false;
            continue;
        }

        if (current === '"') {
            inString = true;
            continue;
        }
        if (current === "{") {
            if (depth === 0)
                objectStart = index;
            depth++;
            continue;
        }
        if (current !== "}" || depth === 0)
            continue;

        depth--;
        if (depth !== 0 || objectStart < 0)
            continue;

        try {
            const parsed = JSON.parse(text.slice(objectStart, index + 1));
            if (parsed && typeof parsed === "object" && !Array.isArray(parsed))
                objects.push(parsed as Record<string, unknown>);
        }
        catch {
            // A prose brace is not a routing envelope.
        }
        objectStart = -1;
    }

    return objects;
}

function parseStagedPlanRevisionEnvelope(
    value: unknown,
    requireRoutingFields: boolean
): StagedPlanRevisionRequestEnvelope | undefined {
    if (!value || typeof value !== "object" || Array.isArray(value))
        return undefined;

    const record = value as Record<string, unknown>;
    const groupId = typeof record.groupId === "string" ? record.groupId.trim() : "";
    const baseRevision = typeof record.baseRevision === "string" ? record.baseRevision.trim() : "";
    const definition = typeof record.definition === "string" ? record.definition.trim() : "";
    const protocol = typeof record.protocol === "string" ? record.protocol.trim() : "";
    const outline = typeof record.outline === "string" ? record.outline.trim() : undefined;
    const sizeClass = record.sizeClass === "small" || record.sizeClass === "medium" || record.sizeClass === "large"
        ? record.sizeClass
        : undefined;
    if (!groupId || !baseRevision)
        return undefined;
    if (!requireRoutingFields)
        return { groupId, baseRevision, definition, protocol, outline, sizeClass };

    const normalizedDefinition = definition.replaceAll("\\", "/").toLowerCase();
    const normalizedProtocol = protocol.replaceAll("\\", "/").toLowerCase();
    if (normalizedDefinition !== `.squad/tmp/decompose/${groupId.toLowerCase()}.json` ||
        !isRecognizedDecomposePlanningProtocolPath(normalizedProtocol)) {
        return undefined;
    }
    if (outline) {
        const normalizedOutline = outline.replaceAll("\\", "/").toLowerCase();
        if (normalizedOutline !== `.squad/tmp/decompose/outlines/${groupId.toLowerCase()}.json`)
            return undefined;
    }
    return { groupId, baseRevision, definition, protocol, outline, sizeClass };
}

function isRecognizedDecomposePlanningProtocolPath(normalizedPath: string): boolean {
    if (normalizedPath === ".squad/instructions/decompose-planning.md")
        return true;

    // Current hosts project the content-addressed shared instruction into the workspace so
    // sandboxed agents can read it. The tool receives an absolute path to that projection.
    // Keep accepting the legacy workspace instruction above for older hosts and saved turns.
    return /(?:^|\/)\.squad\/tmp\/host-instructions\/decompose-planning\/[a-f0-9]{64}\/decompose-planning\.md$/.test(
        normalizedPath);
}

function resolveStagedPlanRevisionCorrelation(
    prompt: string | undefined,
    metadata: unknown
): StagedPlanRevisionCorrelation | undefined {
    const metadataEnvelope = parseStagedPlanRevisionEnvelope(metadata, true);
    if (metadataEnvelope) {
        return {
            request: { groupId: metadataEnvelope.groupId, baseRevision: metadataEnvelope.baseRevision },
            source: "tool_metadata"
        };
    }

    if (!prompt)
        return undefined;
    const marked = parseStagedPlanRevisionEnvelope(
        extractJsonObjectAfterMarker(prompt, StagedPlanRevisionRequestMarker),
        false);
    if (marked) {
        return {
            request: { groupId: marked.groupId, baseRevision: marked.baseRevision },
            source: "marked_envelope"
        };
    }

    const structural = extractTopLevelJsonObjects(prompt)
        .map(candidate => parseStagedPlanRevisionEnvelope(candidate, true))
        .filter((candidate): candidate is StagedPlanRevisionRequestEnvelope => candidate !== undefined);
    if (structural.length !== 1)
        return undefined;
    return {
        request: { groupId: structural[0].groupId, baseRevision: structural[0].baseRevision },
        source: "structural_envelope"
    };
}

export function tryParseStagedPlanRevisionRequest(
    prompt: string | undefined
): StagedPlanRevisionRequestCorrelation | undefined {
    return resolveStagedPlanRevisionCorrelation(prompt, undefined)?.request;
}

export function matchesStagedPlanRevisionCandidate(
    response: string | undefined,
    request: StagedPlanRevisionRequestCorrelation | undefined
): boolean {
    if (!response || !request)
        return false;

    const payload = extractJsonObjectAfterMarker(response, StagedPlanRevisionResponseMarker);
    const groupId = typeof payload?.groupId === "string" ? payload.groupId.trim() : "";
    const baseRevision = typeof payload?.baseRevision === "string" ? payload.baseRevision.trim() : "";
    return groupId === request.groupId && baseRevision === request.baseRevision;
}

export function normalizeAssistantResponseContent(content: string | undefined): string | undefined {
    const trimmed = content?.trim();
    if (!trimmed)
        return undefined;

    const jsonText = unwrapJsonCodeFence(trimmed);
    let parsed: unknown;
    try {
        parsed = JSON.parse(jsonText);
    }
    catch {
        return content;
    }

    if (!parsed || typeof parsed !== "object" || Array.isArray(parsed))
        return content;

    const record = parsed as Record<string, unknown>;
    if (record.name === "report_intent" ||
        record.name === "report_model" ||
        record.name === "task")
        return undefined;

    if (record.name === "report_progress")
        return normalizeReportProgressContent(record) ?? undefined;

    if (record.name !== "report")
        return content;

    const args = record.arguments;
    if (!args || typeof args !== "object" || Array.isArray(args))
        return content;

    const body = (args as Record<string, unknown>).body;
    return typeof body === "string" && body.trim().length > 0
        ? body
        : content;
}

const SystemNotificationRegex = /<system_notification>\s*[\s\S]*?<\/system_notification>/gi;

function stripSystemNotifications(content: string | undefined): string {
    if (!content)
        return "";

    return content
        .replace(SystemNotificationRegex, "\n")
        .replace(/\n{3,}/g, "\n\n")
        .trimEnd();
}

function hasVisibleAssistantResponseContent(content: string | undefined): boolean {
    return stripSystemNotifications(content).trim().length > 0;
}

function combineCachedVisibleResponseWithHiddenFinal(
    cachedContent: string | undefined,
    finalContent: string | undefined
): string | undefined {
    if (!cachedContent)
        return finalContent || undefined;
    if (!finalContent)
        return cachedContent;

    return `${cachedContent}\n\n${finalContent}`;
}

/**
 * Reconciles incremental message text with the authoritative message returned by
 * sendAndWait. Compaction and multi-turn provider flows can leave the streamed
 * accumulator containing progress messages plus only the opening of the final
 * response. In that case the final message must win; otherwise host protocols
 * such as TASKS_JSON are delivered truncated.
 */
export function reconcileStreamedAndFinalResponse(
    streamedContent: string | undefined,
    finalContent: string | undefined
): string | undefined {
    const streamed = streamedContent ?? "";
    const final = finalContent ?? "";

    if (!streamed)
        return final || undefined;
    if (!final)
        return streamed;
    if (streamed === final)
        return final;
    if (final.startsWith(streamed))
        return final;
    if (streamed.startsWith(final))
        return streamed;

    // The final sendAndWait message is authoritative when the two values are
    // different response bodies. This is the shape produced after automatic
    // compaction: streamed progress remains accumulated while final contains
    // the complete last assistant message.
    return final;
}

type ReasoningReconciliation = {
    mergedContent: string;
    unstreamedContent?: string;
};

type ActiveReasoningReplay = {
    reasoningId?: string;
    rawContent: string;
    mode: "probing" | "passthrough";
};

type ReasoningReplayState = {
    previousFinalContent?: string;
    active?: ActiveReasoningReplay;
};

type ReasoningReplayCompletion = {
    handled: boolean;
    visibleContent?: string;
};

function addPendingReasoningText(pendingByText: Map<string, number>, text: string): void {
    pendingByText.set(text, (pendingByText.get(text) ?? 0) + 1);
}

function consumePendingReasoningText(pendingByText: Map<string, number>, text: string): boolean {
    const count = pendingByText.get(text) ?? 0;
    if (count === 0)
        return false;
    if (count === 1)
        pendingByText.delete(text);
    else
        pendingByText.set(text, count - 1);
    return true;
}

function isOverlapWhitespace(ch: string): boolean {
    return ch === " " || ch === "\t" || ch === "\n" || ch === "\r" || ch === "\f" || ch === "\v";
}

/**
 * Collapses runs of whitespace (including newlines) to a single space and
 * trims the result, purely for the purpose of comparing two strings for
 * content overlap irrespective of incidental formatting differences.
 * Returns a parallel index map so a position in the normalized string can be
 * mapped back to the matching offset in the original, untouched text.
 */
function normalizeForOverlapComparison(text: string): { normalized: string; indexMap: number[] } {
    let normalized = "";
    const indexMap: number[] = [];
    let i = 0;
    const length = text.length;
    while (i < length) {
        const ch = text[i];
        if (isOverlapWhitespace(ch)) {
            const runStart = i;
            while (i < length && isOverlapWhitespace(text[i]))
                i++;
            normalized += " ";
            indexMap.push(runStart);
        }
        else {
            normalized += ch;
            indexMap.push(i);
            i++;
        }
    }

    let start = 0;
    let end = normalized.length;
    while (start < end && normalized[start] === " ")
        start++;
    while (end > start && normalized[end - 1] === " ")
        end--;

    return {
        normalized: normalized.slice(start, end),
        indexMap: indexMap.slice(start, end)
    };
}

/** Finds the longest run where a suffix of `left` equals a prefix of `right`. */
function findSuffixPrefixOverlap(left: string, right: string): number {
    const max = Math.min(left.length, right.length);
    for (let length = max; length > 0; length--) {
        if (left.slice(left.length - length) === right.slice(0, length))
            return length;
    }

    return 0;
}

/**
 * Reconciles reasoning already sent to the UI with an authoritative final
 * reasoning block. Providers commonly emit the same reasoning first as
 * deltas and then again as a final event, and the final event's text often
 * carries different whitespace/line-break structure than what was streamed
 * (e.g. paragraph breaks only materialize in the final block). Comparisons
 * are made on whitespace-normalized copies of the text so formatting
 * differences alone don't cause the full final block to be treated as new;
 * the genuinely new suffix is then sliced from the original, correctly
 * formatted final text. When the final block contains new text, preserve and
 * emit only that suffix; when the representations do not share a reliable
 * overlap, retain the final block rather than silently dropping it.
 */
export function reconcileEmittedAndFinalReasoning(
    emittedContent: string | undefined,
    finalContent: string | undefined
): ReasoningReconciliation {
    const emitted = emittedContent ?? "";
    const final = finalContent ?? "";
    if (!final)
        return { mergedContent: emitted };
    if (!emitted)
        return { mergedContent: final, unstreamedContent: final };
    if (emitted === final)
        return { mergedContent: emitted };

    const { normalized: normEmitted } = normalizeForOverlapComparison(emitted);
    const { normalized: normFinal, indexMap: finalIndexMap } = normalizeForOverlapComparison(final);

    if (!normFinal)
        return { mergedContent: emitted };
    if (!normEmitted)
        return { mergedContent: final, unstreamedContent: final };

    // Same content modulo whitespace/line-break formatting: nothing genuinely
    // new, but prefer the final block's (correct) formatting over the
    // run-together streamed accumulation.
    if (normEmitted === normFinal || normEmitted.endsWith(normFinal))
        return { mergedContent: final };

    // If emitted already ends with whitespace, that whitespace already acted
    // as the separator for whatever comes next; don't let the final text's
    // (possibly differently-formatted) leading whitespace for the same gap
    // get re-emitted on top of it.
    const trimLeadingSeparatorWhitespace = (suffix: string): string =>
        /\s$/.test(emitted) ? suffix.replace(/^\s+/, "") : suffix;

    if (normFinal.startsWith(normEmitted)) {
        const suffixStart = normEmitted.length < finalIndexMap.length
            ? finalIndexMap[normEmitted.length]
            : final.length;
        const suffix = trimLeadingSeparatorWhitespace(final.slice(suffixStart));
        return {
            mergedContent: final,
            unstreamedContent: suffix.length > 0 ? suffix : undefined
        };
    }

    const overlap = findSuffixPrefixOverlap(normEmitted, normFinal);
    const minOverlap = Math.min(32, Math.floor(normEmitted.length / 2));
    if (overlap > 0 && overlap >= minOverlap && overlap < normFinal.length) {
        const suffixStart = overlap < finalIndexMap.length ? finalIndexMap[overlap] : final.length;
        const suffix = trimLeadingSeparatorWhitespace(final.slice(suffixStart));
        return {
            mergedContent: final,
            unstreamedContent: suffix.length > 0 ? suffix : undefined
        };
    }

    const separator = /\s$/.test(emitted) || /^\s/.test(final) ? "" : "\n\n";
    const unstreamedContent = separator + final;
    return {
        mergedContent: emitted + unstreamedContent,
        unstreamedContent
    };
}

/**
 * Providers may restart a reasoning stream after a tool call by replaying the
 * entire prior block and then appending new text. Hold only the portion that
 * could still be that replay. Once the stream either extends the prior block
 * or diverges from it, emit the new suffix or the complete distinct block.
 */
function filterCumulativeReasoningDelta(
    state: ReasoningReplayState,
    reasoningId: string | undefined,
    text: string
): string | undefined {
    let deferredDistinctContent = "";
    if (state.active &&
        state.active.reasoningId !== reasoningId) {
        if (state.active.mode === "probing")
            deferredDistinctContent = state.active.rawContent;
        state.active = undefined;
    }

    if (!state.active) {
        state.active = {
            reasoningId,
            rawContent: "",
            mode: state.previousFinalContent ? "probing" : "passthrough"
        };
    }

    const active = state.active;
    active.rawContent += text;
    if (active.mode === "passthrough")
        return deferredDistinctContent + text;

    const previous = state.previousFinalContent ?? "";
    const { normalized: normalizedPrevious } = normalizeForOverlapComparison(previous);
    const { normalized: normalizedCurrent } = normalizeForOverlapComparison(active.rawContent);

    if (normalizedPrevious.startsWith(normalizedCurrent))
        return deferredDistinctContent || undefined;

    if (normalizedCurrent.length > normalizedPrevious.length &&
        normalizedCurrent.startsWith(normalizedPrevious)) {
        active.mode = "passthrough";
        const suffix = reconcileEmittedAndFinalReasoning(previous, active.rawContent).unstreamedContent;
        return deferredDistinctContent + (suffix ?? "") || undefined;
    }

    active.mode = "passthrough";
    return deferredDistinctContent + active.rawContent;
}

function completeCumulativeReasoningBlock(
    state: ReasoningReplayState,
    reasoningId: string | undefined,
    finalContent: string
): ReasoningReplayCompletion {
    const active = state.active;
    if (!active ||
        (active.reasoningId !== undefined &&
            reasoningId !== undefined &&
            active.reasoningId !== reasoningId)) {
        state.previousFinalContent = finalContent;
        return { handled: false };
    }

    state.active = undefined;
    const previous = state.previousFinalContent;
    state.previousFinalContent = finalContent;

    if (active.mode === "passthrough") {
        return {
            handled: true,
            visibleContent: reconcileEmittedAndFinalReasoning(active.rawContent, finalContent).unstreamedContent
        };
    }

    if (!previous)
        return { handled: false };

    const { normalized: normalizedPrevious } = normalizeForOverlapComparison(previous);
    const { normalized: normalizedFinal } = normalizeForOverlapComparison(finalContent);
    if (normalizedFinal === normalizedPrevious)
        return { handled: true };
    if (normalizedFinal.startsWith(normalizedPrevious)) {
        return {
            handled: true,
            visibleContent: reconcileEmittedAndFinalReasoning(previous, finalContent).unstreamedContent
        };
    }

    return { handled: true, visibleContent: finalContent };
}

function longestTagPrefixSuffix(text: string, tag: string): number {
    const max = Math.min(text.length, tag.length - 1);
    for (let length = max; length > 0; length--) {
        if (tag.startsWith(text.slice(text.length - length)))
            return length;
    }

    return 0;
}

function processLocalThinkDelta(
    state: LocalThinkStreamState,
    chunk: string
): { responseText: string; thinkingText: string } {
    const openTag = "<think>";
    const closeTag = "</think>";
    let responseText = "";
    let thinkingText = "";
    state.buffer += chunk;

    while (state.buffer.length > 0) {
        if (state.mode === "thinking") {
            const closeIndex = state.buffer.indexOf(closeTag);
            if (closeIndex >= 0) {
                thinkingText += state.buffer.slice(0, closeIndex);
                state.buffer = state.buffer.slice(closeIndex + closeTag.length);
                if (!state.emittedResponse)
                    state.buffer = state.buffer.replace(/^\s+/, "");
                state.mode = "response";
                continue;
            }

            const holdLength = longestTagPrefixSuffix(state.buffer, closeTag);
            thinkingText += state.buffer.slice(0, state.buffer.length - holdLength);
            state.buffer = state.buffer.slice(state.buffer.length - holdLength);
            break;
        }

        const openIndex = state.buffer.indexOf(openTag);
        if (openIndex >= 0) {
            const responseChunk = state.buffer.slice(0, openIndex);
            if (state.emittedResponse || responseChunk.trim().length > 0) {
                const holdLength = longestTagPrefixSuffix(state.buffer, openTag);
                const literalChunk = state.buffer.slice(0, state.buffer.length - holdLength);
                responseText += literalChunk;
                state.emittedResponse ||= literalChunk.length > 0;
                state.buffer = state.buffer.slice(state.buffer.length - holdLength);
                break;
            }

            responseText += responseChunk;
            state.emittedResponse ||= responseChunk.length > 0;
            state.buffer = state.buffer.slice(openIndex + openTag.length);
            state.mode = "thinking";
            continue;
        }

        const holdLength = longestTagPrefixSuffix(state.buffer, openTag);
        const responseChunk = state.buffer.slice(0, state.buffer.length - holdLength);
        responseText += responseChunk;
        state.emittedResponse ||= responseChunk.length > 0;
        state.buffer = state.buffer.slice(state.buffer.length - holdLength);
        break;
    }

    return { responseText, thinkingText };
}

function splitLocalThinkFinalContent(content: string): { responseText: string; thinkingText: string } {
    const state: LocalThinkStreamState = {
        mode: "response",
        buffer: "",
        emittedResponse: false
    };
    const result = processLocalThinkDelta(state, content);
    if (state.buffer.length > 0) {
        if (state.mode === "thinking")
            result.thinkingText += state.buffer;
        else
            result.responseText += state.buffer;
    }

    return result;
}

function normalizeReportProgressContent(record: Record<string, unknown>): string | undefined {
    const args = record.arguments;
    if (!args || typeof args !== "object" || Array.isArray(args))
        return undefined;

    const message = (args as Record<string, unknown>).message;
    return typeof message === "string" && message.trim().length > 0
        ? message
        : undefined;
}

function unwrapJsonCodeFence(text: string): string {
    const match = /^```(?:json)?\s*([\s\S]*?)\s*```$/i.exec(text);
    return match ? match[1].trim() : text;
}

type ProviderType = NonNullable<NonNullable<SquadSessionConfig["provider"]>["type"]>;
type WireApi = NonNullable<NonNullable<SquadSessionConfig["provider"]>["wireApi"]>;

function normalizeProviderType(value: string | undefined): ProviderType | undefined {
    const normalized = normalizeOptionalString(value)?.toLowerCase();
    return normalized === "openai" || normalized === "azure" || normalized === "anthropic"
        ? normalized
        : undefined;
}

function normalizeWireApi(value: string | undefined): WireApi | undefined {
    const normalized = normalizeOptionalString(value)?.toLowerCase();
    return normalized === "completions" || normalized === "responses"
        ? normalized
        : undefined;
}

function isAzureProviderUrl(value: string | undefined): boolean {
    const normalized = normalizeOptionalString(value)?.toLowerCase();
    if (!normalized)
        return false;

    try {
        const host = new URL(normalized).hostname;
        return host.endsWith(".openai.azure.com") ||
            host.endsWith(".services.ai.azure.com") ||
            host.endsWith(".cognitiveservices.azure.com");
    }
    catch {
        return false;
    }
}

export function shouldRequestReasoningSummary(
    provider: SquadSessionConfig["provider"] | undefined
): boolean {
    if (!provider)
        return false;

    // Azure's OpenAI-compatible v1 endpoints can legitimately use the "openai"
    // SDK adapter. Treat a strict Azure hostname as hosting metadata without
    // changing the configured adapter used for the actual provider request.
    const providerType = normalizeProviderType(provider.type);
    const isAzureHosted = providerType === "azure" ||
        ((providerType === "openai" || providerType === undefined) &&
            isAzureProviderUrl(provider.baseUrl));
    const wireApi = normalizeWireApi(provider.wireApi);
    return isAzureHosted && wireApi === "responses";
}

function buildCustomProviderFromEnv(): SquadSessionConfig["provider"] | undefined {
    const baseUrl = normalizeOptionalString(process.env.COPILOT_PROVIDER_BASE_URL);
    if (!baseUrl)
        return undefined;

    const provider: NonNullable<SquadSessionConfig["provider"]> = { baseUrl };
    const type = normalizeProviderType(process.env.COPILOT_PROVIDER_TYPE);
    const wireApi = normalizeWireApi(process.env.COPILOT_PROVIDER_WIRE_API);
    const apiKey = normalizeOptionalString(process.env.COPILOT_PROVIDER_API_KEY);
    const bearerToken = normalizeOptionalString(process.env.COPILOT_PROVIDER_BEARER_TOKEN);
    const azureApiVersion = normalizeOptionalString(process.env.COPILOT_PROVIDER_AZURE_API_VERSION);

    if (type)
        provider.type = type;

    if (wireApi)
        provider.wireApi = wireApi;

    if (apiKey)
        provider.apiKey = apiKey;

    if (bearerToken)
        provider.bearerToken = bearerToken;

    if (azureApiVersion)
        provider.azure = { apiVersion: azureApiVersion };

    return provider;
}

const SessionScopedProviderEnvironmentKeys = new Set([
    "COPILOT_MODEL",
    "COPILOT_OFFLINE",
    "COPILOT_PROVIDER_API_KEY",
    "COPILOT_PROVIDER_AZURE_API_VERSION",
    "COPILOT_PROVIDER_BASE_URL",
    "COPILOT_PROVIDER_BEARER_TOKEN",
    "COPILOT_PROVIDER_MODEL_ID",
    "COPILOT_PROVIDER_TYPE",
    "COPILOT_PROVIDER_WIRE_API",
    "COPILOT_PROVIDER_WIRE_MODEL"
]);

export function buildProviderNeutralCliEnvironment(
    source: NodeJS.ProcessEnv = process.env
): Record<string, string> {
    const result: Record<string, string> = {};
    for (const [key, value] of Object.entries(source)) {
        if (value !== undefined && !SessionScopedProviderEnvironmentKeys.has(key.toUpperCase()))
            result[key] = value;
    }
    return result;
}

function resolveSessionModel(optionsModel: string | undefined, allowEnvironmentFallback = true): string | undefined {
    const requestedModel = normalizeOptionalString(optionsModel);
    if (requestedModel)
        return requestedModel.toLowerCase() === "auto" ? undefined : requestedModel;

    if (!allowEnvironmentFallback)
        return undefined;

    return normalizeOptionalString(process.env.COPILOT_MODEL) ??
        normalizeOptionalString(process.env.COPILOT_PROVIDER_MODEL_ID) ??
        normalizeOptionalString(process.env.COPILOT_PROVIDER_WIRE_MODEL);
}

function resolveSessionReasoningEffort(
    requestedReasoningEffort: string | undefined
): string | undefined {
    const normalized = normalizeOptionalString(requestedReasoningEffort)?.toLowerCase();
    if (!normalized || normalized === "auto")
        return undefined;
    if (normalized === "low" || normalized === "medium" || normalized === "high" || normalized === "max" || normalized === "xhigh")
        return normalized;
    return undefined;
}

function setSessionReasoningEffort(
    sessionConfig: SquadSessionConfig,
    reasoningEffort: string | undefined
): void {
    if (!reasoningEffort)
        return;
    const mutableConfig = sessionConfig as Record<string, unknown>;
    mutableConfig.reasoningEffort = reasoningEffort;
}

function isReasoningEffortUnsupportedError(error: unknown): boolean {
    const message = extractErrorMessage(error).toLowerCase();
    if (!message.includes("reasoning"))
        return false;
    return message.includes("unsupported")
        || message.includes("unknown")
        || message.includes("invalid option")
        || message.includes("unrecognized")
        || message.includes("unexpected");
}

export function isReasoningSummaryUnsupportedError(error: unknown): boolean {
    const message = extractErrorMessage(error).toLowerCase();
    const identifiesSummary = message.includes("reasoning.summary") ||
        message.includes("reasoning summary") ||
        message.includes("reasoning_summary");
    if (!identifiesSummary)
        return false;

    return message.includes("unsupported")
        || message.includes("not supported")
        || message.includes("unknown")
        || message.includes("invalid")
        || message.includes("unrecognized")
        || message.includes("unexpected");
}

type NamedAgentToolArgs = {
    agent_handle?: string;
    prompt?: string;
    name?: string;
    description?: string;
    model?: string;
    mode?: string;
    staged_plan_revision_request?: StagedPlanRevisionRequestEnvelope;
    plan_execution_request?: {
        planId?: string;
        revision?: string;
        workItemId?: string;
        phase?: string;
        attemptId?: string;
        branch?: string;
    };
};

type TemporaryAgentToolArgs = {
    prompt?: string;
    name?: string;
    description?: string;
    agent_type?: string;
    mode?: string;
    model?: string;
};

function findNamedAgentRoute(routes: readonly SquadNamedAgentRoute[], requestedHandle: string | undefined): SquadNamedAgentRoute | undefined {
    const normalized = normalizeAgentHandle(requestedHandle ?? "");
    if (!normalized)
        return undefined;

    return routes.find(route => normalizeAgentHandle(route.handle) === normalized);
}

export function findCounterfeitRosterTaskHandle(
    args: unknown,
    routes: readonly SquadNamedAgentRoute[]
): string | undefined {
    const prompt = getStringValue(args, "prompt") ?? "";
    if (prompt.includes("SQUADDASH_AGENT_ASSIGNMENT_JSON:"))
        return "host-authorized-plan-assignment";

    const taskName = normalizeAgentHandle(getStringValue(args, "name") ?? "");
    const normalizedPrompt = prompt.toLowerCase();
    if (!taskName && !normalizedPrompt)
        return undefined;

    for (const route of routes) {
        const handle = normalizeAgentHandle(route.handle);
        if (!handle)
            continue;

        const displayName = normalizeAgentHandle(route.displayName)
            .replace(/[^a-z0-9]+/g, "-")
            .replace(/^-+|-+$/g, "");
        const firstName = displayName.split("-")[0];
        const aliases = [handle, displayName, firstName]
            .filter((value, index, values) => value.length > 0 && values.indexOf(value) === index);
        if (aliases.some(alias =>
            taskName === alias ||
            taskName.startsWith(`${alias}-`) ||
            normalizedPrompt.includes(`@${handle}`) ||
            normalizedPrompt.includes(handle) ||
            normalizedPrompt.includes(route.displayName.toLowerCase()))) {
            return handle;
        }
    }

    return undefined;
}

const PendingRestartDeploymentEnv = {
    appRoot: "SQUADDASH_APP_ROOT",
    restartRequestPath: "SQUADDASH_RESTART_REQUEST_PATH"
} as const;

const RunSlotDeploymentSuppressedMessage =
    "[SquadDash] Run-slot deployment disabled for this self-build because a restart request is already pending.";

const RunSlotDeploymentEnabledMessage =
    "[SquadDash] Run-slot deployment enabled for this self-build.";

function bridgeDiagnostic(message: string, fields: Record<string, unknown> = {}) {
    if (process.env.SQUADDASH_BRIDGE_DIAGNOSTICS !== "true")
        return;

    console.error(`[SquadDash bridge diagnostic] ${JSON.stringify({
        at: new Date().toISOString(),
        message,
        ...fields
    })}`);
}

type ToolArgsRewriteResult = {
    modifiedArgs: Record<string, unknown>;
    reason: string;
    originalCommand: string;
    modifiedCommand: string;
};

function parseToolArgs(toolArgs: unknown): Record<string, unknown> | undefined {
    if (!toolArgs)
        return undefined;

    if (typeof toolArgs === "string") {
        try {
            const parsed = JSON.parse(toolArgs);
            return parsed && typeof parsed === "object" && !Array.isArray(parsed)
                ? parsed as Record<string, unknown>
                : undefined;
        }
        catch {
            return undefined;
        }
    }

    return typeof toolArgs === "object" && !Array.isArray(toolArgs)
        ? toolArgs as Record<string, unknown>
        : undefined;
}

function normalizePathForCompare(value: string): string {
    return path.resolve(value)
        .trim()
        .toLowerCase();
}

function isPathInsideOrEqual(candidate: string, root: string): boolean {
    const normalizedCandidate = normalizePathForCompare(candidate);
    const normalizedRoot = normalizePathForCompare(root);
    const relative = path.relative(normalizedRoot, normalizedCandidate);
    return relative.length === 0 ||
        (!!relative && !relative.startsWith("..") && !path.isAbsolute(relative));
}

function commandMentionsPath(command: string, targetPath: string): boolean {
    const normalizedCommand = command.replace(/\\/g, "/").toLowerCase();
    const normalizedPath = path.resolve(targetPath).replace(/\\/g, "/").toLowerCase();
    return normalizedCommand.includes(normalizedPath);
}

function commandInvokesDotNetBuildOrTest(command: string): boolean {
    return /\bdotnet(?:\.exe)?\s+(?:build|test)\b/i.test(command);
}

function commandInvokesDotNetBuild(command: string): boolean {
    return /\bdotnet(?:\.exe)?\s+build\b/i.test(command);
}

function commandTargetsSquadDashProject(command: string): boolean {
    return /(?:^|[\\/\s"'`])squaddash\.csproj(?:$|[\s"'`;&|)])/i.test(command);
}

function commandTargetsSquadDashSolution(command: string): boolean {
    return /(?:^|[\\/\s"'`])(?:squad-dash|squaddash)\.slnx?(?:$|[\s"'`;&|)])/i.test(command);
}

function commandExplicitlyControlsRunSlotDeployment(command: string): boolean {
    return command.toLowerCase().includes("enablerunslotdeployment");
}

function toPowerShellSingleQuotedLiteral(value: string): string {
    return `'${value.replace(/'/g, "''")}'`;
}

function buildPowerShellRunSlotDeploymentCommand(command: string, enabled: boolean): string {
    const value = enabled ? "true" : "false";
    const message = enabled
        ? RunSlotDeploymentEnabledMessage
        : RunSlotDeploymentSuppressedMessage;

    return `$env:EnableRunSlotDeployment='${value}'; Write-Output ${toPowerShellSingleQuotedLiteral(message)}; ${command}`;
}

function buildPowerShellDeploymentSuppressionCommand(command: string): string {
    return buildPowerShellRunSlotDeploymentCommand(command, false);
}

function buildPowerShellDeploymentEnabledCommand(command: string): string {
    return buildPowerShellRunSlotDeploymentCommand(command, true);
}

function tokenizeCommand(command: string): string[] {
    const tokens: string[] = [];
    let current = "";
    let quote: "'" | "\"" | undefined;

    const pushCurrent = () => {
        if (current.length > 0) {
            tokens.push(current);
            current = "";
        }
    };

    for (let i = 0; i < command.length; i++) {
        const ch = command[i];

        if (quote) {
            if (ch === quote) {
                quote = undefined;
                continue;
            }

            current += ch;
            continue;
        }

        if (ch === "'" || ch === "\"") {
            quote = ch;
            continue;
        }

        if (/\s/.test(ch)) {
            pushCurrent();
            continue;
        }

        if (ch === "|" || ch === ";" || ch === "&") {
            pushCurrent();
            if (ch === "&" && command[i + 1] === "&") {
                tokens.push("&&");
                i++;
            }
            else if (ch === "|" && command[i + 1] === "|") {
                tokens.push("||");
                i++;
            }
            else {
                tokens.push(ch);
            }
            continue;
        }

        current += ch;
    }

    pushCurrent();
    return tokens;
}

function isCommandSeparatorToken(token: string): boolean {
    return token === "|" || token === ";" || token === "&" || token === "&&" || token === "||";
}

const DotNetOptionsWithValues = new Set([
    "-a",
    "--arch",
    "-c",
    "--configuration",
    "-f",
    "--framework",
    "-o",
    "--output",
    "-r",
    "--runtime",
    "-v",
    "--verbosity",
    "--artifacts-path",
    "--os",
    "--tl",
    "--logger",
    "--filter",
    "--settings",
    "--test-adapter-path",
    "--blame-crash-dump-type",
    "--blame-hang-dump-type",
    "--blame-hang-timeout",
    "--collect",
    "--diag",
    "--environment",
    "--results-directory"
]);

function isDotNetOptionToken(token: string): boolean {
    return token.startsWith("-") || token.startsWith("/");
}

function optionConsumesNextToken(token: string): boolean {
    if (token.includes(":") || token.includes("="))
        return false;

    return DotNetOptionsWithValues.has(token.toLowerCase());
}

function isRedirectionToken(token: string): boolean {
    return /^\d?>/.test(token) || /^<\d?/.test(token);
}

function getDotNetInvocationTargets(command: string, verb: "build" | "test"): Array<string | undefined> {
    const tokens = tokenizeCommand(command);
    const targets: Array<string | undefined> = [];

    for (let i = 0; i < tokens.length - 1; i++) {
        if (!/^dotnet(?:\.exe)?$/i.test(tokens[i]) || tokens[i + 1].toLowerCase() !== verb)
            continue;

        let target: string | undefined;
        let skipNext = false;
        for (let j = i + 2; j < tokens.length; j++) {
            const token = tokens[j];
            if (isCommandSeparatorToken(token))
                break;

            if (skipNext) {
                skipNext = false;
                continue;
            }

            if (isRedirectionToken(token))
                continue;

            if (isDotNetOptionToken(token)) {
                skipNext = optionConsumesNextToken(token);
                continue;
            }

            target = token;
            break;
        }

        targets.push(target);
    }

    return targets;
}

function commandTargetsImplicitAppBuild(command: string, cwd: string | undefined, appRoot: string): boolean {
    const inAppWorkspace = cwd ? isPathInsideOrEqual(cwd, appRoot) : false;
    if (!inAppWorkspace && !commandMentionsPath(command, appRoot))
        return false;

    return getDotNetInvocationTargets(command, "build").some(target => {
        if (!target || target === ".")
            return true;

        const resolvedTarget = path.resolve(cwd ?? appRoot, target);
        return isPathInsideOrEqual(resolvedTarget, appRoot) &&
            path.basename(resolvedTarget).toLowerCase() === path.basename(appRoot).toLowerCase();
    });
}

function commandTargetsSquadDashSelfBuild(command: string, cwd: string | undefined, appRoot: string): boolean {
    if (!commandInvokesDotNetBuild(command))
        return false;

    if (commandTargetsSquadDashProject(command) || commandTargetsSquadDashSolution(command))
        return true;

    return commandTargetsImplicitAppBuild(command, cwd, appRoot);
}

function commandShouldPreserveNativeExitCode(command: string): boolean {
    if (!command.includes("|") || !commandInvokesDotNetBuildOrTest(command))
        return false;

    if (/\$LASTEXITCODE/i.test(command))
        return false;

    return true;
}

function appendPowerShellNativeExitCodeCheck(command: string): string {
    const message = "[SquadDash] Native command failed with exit code ";
    return `${command}; if ($LASTEXITCODE -is [int] -and $LASTEXITCODE -ne 0) { Write-Output (${toPowerShellSingleQuotedLiteral(message)} + $LASTEXITCODE + '.'); exit $LASTEXITCODE }`;
}

export function maybeRewritePowerShellToolArgs(
    toolName: string,
    toolArgs: unknown,
    cwd: string | undefined,
    env: NodeJS.ProcessEnv = process.env,
    fileExists: (filePath: string) => boolean = existsSync
): ToolArgsRewriteResult | undefined {
    if (toolName.toLowerCase() !== "powershell")
        return undefined;

    const args = parseToolArgs(toolArgs);
    const command = typeof args?.command === "string"
        ? args.command.trim()
        : "";
    if (!args || !command)
        return undefined;

    const appRoot = env[PendingRestartDeploymentEnv.appRoot]?.trim();
    const restartRequestPath = env[PendingRestartDeploymentEnv.restartRequestPath]?.trim();
    const restartRequestPending = !!restartRequestPath && fileExists(restartRequestPath);

    let modifiedCommand = command;
    const reasons: string[] = [];

    const inAppWorkspace = appRoot && cwd ? isPathInsideOrEqual(cwd, appRoot) : false;
    const commandInAppContext = !!appRoot && (inAppWorkspace || commandMentionsPath(command, appRoot));

    if (appRoot &&
        commandInAppContext &&
        commandTargetsSquadDashSelfBuild(command, cwd, appRoot) &&
        !commandExplicitlyControlsRunSlotDeployment(command)) {
        modifiedCommand = restartRequestPending
            ? buildPowerShellDeploymentSuppressionCommand(modifiedCommand)
            : buildPowerShellDeploymentEnabledCommand(modifiedCommand);
        reasons.push(restartRequestPending
            ? "restart-request-pending"
            : "self-build-deployment-enabled");
    }

    if (commandShouldPreserveNativeExitCode(command)) {
        modifiedCommand = appendPowerShellNativeExitCodeCheck(modifiedCommand);
        reasons.push("native-exit-code-preserved");
    }

    if (reasons.length === 0)
        return undefined;

    return {
        modifiedArgs: {
            ...args,
            command: modifiedCommand
        },
        reason: reasons.join(","),
        originalCommand: command,
        modifiedCommand
    };
}

export function maybeRewritePendingRestartSelfBuildToolArgs(
    toolName: string,
    toolArgs: unknown,
    cwd: string | undefined,
    env: NodeJS.ProcessEnv = process.env,
    fileExists: (filePath: string) => boolean = existsSync
): ToolArgsRewriteResult | undefined {
    if (toolName.toLowerCase() !== "powershell")
        return undefined;

    const restartRequestPath = env[PendingRestartDeploymentEnv.restartRequestPath]?.trim();
    if (!restartRequestPath || !fileExists(restartRequestPath))
        return undefined;

    const appRoot = env[PendingRestartDeploymentEnv.appRoot]?.trim();
    if (!appRoot)
        return undefined;

    const args = parseToolArgs(toolArgs);
    const command = typeof args?.command === "string"
        ? args.command.trim()
        : "";
    if (!command)
        return undefined;

    if (commandExplicitlyControlsRunSlotDeployment(command))
        return undefined;

    if (!commandTargetsSquadDashSelfBuild(command, cwd, appRoot))
        return undefined;

    const inAppWorkspace = cwd ? isPathInsideOrEqual(cwd, appRoot) : false;
    if (!inAppWorkspace && !commandMentionsPath(command, appRoot))
        return undefined;

    const modifiedCommand = buildPowerShellDeploymentSuppressionCommand(command);
    return {
        modifiedArgs: {
            ...args,
            command: modifiedCommand
        },
        reason: "restart-request-pending",
        originalCommand: command,
        modifiedCommand
    };
}

type SessionAcquireTelemetry = {
    resumed: boolean;
    sessionReuseKind?: string;
    sessionAcquireDurationMs?: number;
    sessionResumeDurationMs?: number;
    sessionCreateDurationMs?: number;
    sessionResumeFailureMessage?: string;
};

const EmptyBackgroundTasks = (): BackgroundTaskSnapshot => ({
    agents: [],
    shells: []
});

function getObjectValue(source: unknown, propertyName: string): unknown {
    if (!source || typeof source !== "object")
        return undefined;

    return (source as Record<string, unknown>)[propertyName];
}

function getStringValue(source: unknown, propertyName: string): string | undefined {
    const value = getObjectValue(source, propertyName);
    return typeof value === "string" && value.trim().length > 0
        ? value.trim()
        : undefined;
}

function getRawStringValue(source: unknown, propertyName: string): string | undefined {
    const value = getObjectValue(source, propertyName);
    return typeof value === "string"
        ? value
        : undefined;
}

function getNumberValue(source: unknown, propertyName: string): number | undefined {
    const value = getObjectValue(source, propertyName);
    return typeof value === "number" && Number.isFinite(value)
        ? value
        : undefined;
}

function getBooleanValue(source: unknown, propertyName: string): boolean | undefined {
    const value = getObjectValue(source, propertyName);
    return typeof value === "boolean"
        ? value
        : undefined;
}

function getEventStringValue(event: unknown, propertyName: string): string | undefined {
    return getStringValue(event, propertyName) ??
        getStringValue(getObjectValue(event, "data"), propertyName);
}

function getEventRawStringValue(event: unknown, propertyName: string): string | undefined {
    return getRawStringValue(event, propertyName) ??
        getRawStringValue(getObjectValue(event, "data"), propertyName);
}

function getEventNumberValue(event: unknown, propertyName: string): number | undefined {
    return getNumberValue(event, propertyName) ??
        getNumberValue(getObjectValue(event, "data"), propertyName);
}

function getEventBooleanValue(event: unknown, propertyName: string): boolean | undefined {
    return getBooleanValue(event, propertyName) ??
        getBooleanValue(getObjectValue(event, "data"), propertyName);
}

function buildToolContext(
    toolName: string,
    args: unknown,
    parentToolCallId?: string
): ActiveToolContext {
    return {
        parentToolCallId,
        toolName,
        args,
        startedAt: new Date().toISOString(),
        description: getStringValue(args, "description"),
        command: getStringValue(args, "command"),
        path: getStringValue(args, "path"),
        intent: getStringValue(args, "intent"),
        skill: getStringValue(args, "skill")
    };
}

function extractBlockText(contents: unknown): string {
    if (!Array.isArray(contents))
        return "";

    const parts: string[] = [];

    for (const block of contents) {
        if (!block || typeof block !== "object")
            continue;

        const type = getStringValue(block, "type");
        if (type !== "text" && type !== "terminal")
            continue;

        const text = getStringValue(block, "text");
        if (text)
            parts.push(text);
    }

    return parts.join("\n\n").trim();
}

function extractToolOutput(result: unknown): string {
    if (!result || typeof result !== "object")
        return "";

    const detailedContent = getStringValue(result, "detailedContent");
    if (detailedContent)
        return detailedContent;

    const blockText = extractBlockText(getObjectValue(result, "contents"));
    if (blockText)
        return blockText;

    return getStringValue(result, "content") ?? "";
}

function extractToolError(error: unknown): string {
    if (!error || typeof error !== "object")
        return "";

    const message = getStringValue(error, "message");
    const code = getStringValue(error, "code");
    if (message && code)
        return `${message}\nCode: ${code}`;

    return message ?? "";
}

function extractAssistantMessageContent(value: unknown): string {
    if (!value || typeof value !== "object")
        return "";

    const content = getStringValue(value, "content");
    if (content)
        return content;

    return getStringValue(getObjectValue(value, "data"), "content") ?? "";
}

function extractThinkingSpeaker(event: unknown): string | undefined {
    return getStringValue(event, "agentName") ??
        getStringValue(event, "speaker") ??
        getStringValue(getObjectValue(event, "speaker"), "name") ??
        getStringValue(getObjectValue(event, "agent"), "name") ??
        getStringValue(getObjectValue(event, "actor"), "name");
}

function extractSubagentError(event: unknown): string | undefined {
    return getEventStringValue(event, "error") ??
        getStringValue(getObjectValue(event, "error"), "message") ??
        getStringValue(getObjectValue(getObjectValue(event, "data"), "error"), "message");
}

function normalizeIdentityKey(value: string | undefined): string {
    if (!value)
        return "";

    return value
        .trim()
        .toLowerCase()
        .replace(/[^a-z0-9]/g, "");
}

function isGenericLooseIdentity(value: string | undefined): boolean {
    const normalized = normalizeIdentityKey(value);
    return normalized.length > 0 && GenericIdentityKeys.has(normalized);
}

function preferSpecificIdentity(primary: string | undefined, fallback: string | undefined): string | undefined {
    if (!isGenericLooseIdentity(primary))
        return primary;

    if (!isGenericLooseIdentity(fallback))
        return fallback;

    return primary ?? fallback;
}

function normalizeSubagentLifecycle(event: unknown): SubagentLifecycleInfo | null {
    const agentName = getEventStringValue(event, "agentName");
    if (!agentName)
        return null;

    return {
        toolCallId: getEventStringValue(event, "toolCallId"),
        agentId: getEventStringValue(event, "agentId"),
        agentName,
        agentDisplayName: getEventStringValue(event, "agentDisplayName"),
        agentDescription: getEventStringValue(event, "agentDescription"),
        prompt: getEventStringValue(event, "prompt"),
        error: extractSubagentError(event),
        model: getEventStringValue(event, "model"),
        requestedModel: getEventStringValue(event, "requestedModel"),
        profileId: getEventStringValue(event, "profileId"),
        profileAlias: getEventStringValue(event, "profileAlias"),
        providerBaseUrl: getEventStringValue(event, "providerBaseUrl"),
        providerType: getEventStringValue(event, "providerType"),
        wireApi: getEventStringValue(event, "wireApi"),
        totalToolCalls: getEventNumberValue(event, "totalToolCalls"),
        totalTokens: getEventNumberValue(event, "totalTokens"),
        durationMs: getEventNumberValue(event, "durationMs"),
        workingDirectory: getEventStringValue(event, "workingDirectory") ?? getEventStringValue(event, "cwd")
    };
}

function normalizeBackgroundAgent(value: unknown): BackgroundAgentInfo | null {
    const agentId = getStringValue(value, "agentId");
    if (!agentId)
        return null;

    return {
        agentId,
        toolCallId: getStringValue(value, "toolCallId"),
        agentType: getStringValue(value, "agentType"),
        status: getStringValue(value, "status"),
        description: getStringValue(value, "description"),
        prompt: getStringValue(value, "prompt"),
        error: getStringValue(value, "error"),
        startedAt: getStringValue(value, "startedAt"),
        completedAt: getStringValue(value, "completedAt"),
        latestResponse: getStringValue(value, "latestResponse"),
        latestIntent: getStringValue(value, "latestIntent"),
        recentActivity: Array.isArray(getObjectValue(value, "recentActivity"))
            ? (getObjectValue(value, "recentActivity") as unknown[])
                .map(normalizeProgressLine)
                .filter((entry): entry is string => entry !== null)
            : undefined,
        agentName: getStringValue(value, "agentName"),
        agentDisplayName: getStringValue(value, "agentDisplayName"),
        model: getStringValue(value, "model"),
        totalToolCalls: getNumberValue(value, "totalToolCalls"),
        totalInputTokens: getNumberValue(value, "totalInputTokens"),
        totalOutputTokens: getNumberValue(value, "totalOutputTokens"),
        workingDirectory: getStringValue(value, "workingDirectory") ?? getStringValue(value, "cwd")
    };
}

function normalizeBackgroundShell(value: unknown): BackgroundShellInfo | null {
    const shellId = getStringValue(value, "shellId");
    if (!shellId)
        return null;

    return {
        shellId,
        status: getStringValue(value, "status"),
        description: getStringValue(value, "description"),
        command: getStringValue(value, "command"),
        startedAt: getStringValue(value, "startedAt"),
        completedAt: getStringValue(value, "completedAt"),
        recentOutput: getStringValue(value, "recentOutput"),
        pid: getNumberValue(value, "pid")
    };
}

function normalizeBackgroundTasks(event: unknown): BackgroundTaskSnapshot {
    const backgroundTasks = getObjectValue(event, "backgroundTasks");
    const agentsRaw = getObjectValue(backgroundTasks, "agents");
    const shellsRaw = getObjectValue(backgroundTasks, "shells");

    return {
        agents: Array.isArray(agentsRaw)
            ? agentsRaw
                .map(normalizeBackgroundAgent)
                .filter((value): value is BackgroundAgentInfo => value !== null)
            : [],
        shells: Array.isArray(shellsRaw)
            ? shellsRaw
                .map(normalizeBackgroundShell)
                .filter((value): value is BackgroundShellInfo => value !== null)
            : []
    };
}

function cloneBackgroundTasks(tasks: BackgroundTaskSnapshot): BackgroundTaskSnapshot {
    return {
        agents: tasks.agents.map(agent => ({
            ...agent,
            recentActivity: agent.recentActivity ? [...agent.recentActivity] : undefined
        })),
        shells: tasks.shells.map(shell => ({ ...shell }))
    };
}

function stringArrayEqual(left?: string[], right?: string[]): boolean {
    if (!left || left.length === 0)
        return !right || right.length === 0;

    if (!right || left.length !== right.length)
        return false;

    for (let i = 0; i < left.length; i++) {
        if (left[i] !== right[i])
            return false;
    }

    return true;
}

function backgroundTasksContainTask(tasks: BackgroundTaskSnapshot, taskId: string): boolean {
    return tasks.agents.some(agent =>
        agent.agentId === taskId ||
        agent.toolCallId === taskId) ||
        tasks.shells.some(shell => shell.shellId === taskId);
}

function backgroundTaskCancelIds(
    tasks: BackgroundTaskSnapshot,
    taskId: string,
    backgroundTaskIdsByToolCallId?: Map<string, string>
): string[] {
    const ids: string[] = [];
    const add = (value?: string) => {
        const normalized = value?.trim();
        if (normalized && !ids.includes(normalized))
            ids.push(normalized);
    };

    add(taskId);
    add(backgroundTaskIdsByToolCallId?.get(taskId));
    for (const agent of tasks.agents) {
        if (agent.agentId === taskId || agent.toolCallId === taskId) {
            add(agent.toolCallId);
            add(agent.agentId);
        }
    }

    return ids;
}

function agentInfoEqual(left: BackgroundAgentInfo, right: BackgroundAgentInfo): boolean {
    return left.agentId === right.agentId &&
        left.toolCallId === right.toolCallId &&
        left.agentType === right.agentType &&
        left.status === right.status &&
        left.description === right.description &&
        left.prompt === right.prompt &&
        left.error === right.error &&
        left.startedAt === right.startedAt &&
        left.latestIntent === right.latestIntent &&
        left.latestResponse === right.latestResponse &&
        left.completedAt === right.completedAt &&
        left.agentName === right.agentName &&
        left.agentDisplayName === right.agentDisplayName &&
        left.model === right.model &&
        left.totalToolCalls === right.totalToolCalls &&
        left.totalInputTokens === right.totalInputTokens &&
        left.totalOutputTokens === right.totalOutputTokens &&
        left.workingDirectory === right.workingDirectory &&
        stringArrayEqual(left.recentActivity, right.recentActivity);
}

function shellInfoEqual(left: BackgroundShellInfo, right: BackgroundShellInfo): boolean {
    return left.shellId === right.shellId &&
        left.status === right.status &&
        left.description === right.description &&
        left.command === right.command &&
        left.startedAt === right.startedAt &&
        left.completedAt === right.completedAt &&
        left.recentOutput === right.recentOutput &&
        left.pid === right.pid;
}

function backgroundTasksEqual(left: BackgroundTaskSnapshot, right: BackgroundTaskSnapshot): boolean {
    if (left.agents.length !== right.agents.length || left.shells.length !== right.shells.length)
        return false;

    for (let i = 0; i < left.agents.length; i++) {
        if (!agentInfoEqual(left.agents[i], right.agents[i]))
            return false;
    }

    for (let i = 0; i < left.shells.length; i++) {
        if (!shellInfoEqual(left.shells[i], right.shells[i]))
            return false;
    }

    return true;
}

function extractTaskCompletionSummary(event: unknown): string | undefined {
    return getStringValue(event, "summary") ??
        getStringValue(getObjectValue(event, "data"), "summary");
}

function extractParentToolCallId(event: unknown): string | undefined {
    return getEventStringValue(event, "parentToolCallId");
}

function extractAssistantReasoningText(event: unknown): string | undefined {
    return getEventRawStringValue(event, "reasoningText");
}

function toIsoTimestamp(value: unknown): string | undefined {
    if (typeof value !== "number" || !Number.isFinite(value))
        return undefined;

    return new Date(value).toISOString();
}

function normalizeProgressLine(value: unknown): string | null {
    const message = getStringValue(value, "message");
    if (message)
        return message;

    return null;
}

function normalizeProgressLines(progress: unknown): string[] {
    const recentActivity = getObjectValue(progress, "recentActivity");
    if (!Array.isArray(recentActivity))
        return [];

    return recentActivity
        .map(normalizeProgressLine)
        .filter((value): value is string => value !== null);
}

function isRecoverableSessionReset(message: string | undefined): boolean {
    if (!message)
        return false;

    return message.includes("CAPIError: 400") ||
        (message.includes("CAPIError") && message.includes("Bad Request"));
}

function extractErrorMessage(error: unknown): string {
    if (error instanceof Error)
        return error.message;

    return String(error);
}

export type ProviderThrottleAnalysis = {
    retryable: boolean;
    retryAfterMs?: number;
    classification: "transient-rate-limit" | "terminal-quota" | "not-rate-limit";
};

function readErrorHeader(error: unknown, headerName: string, depth = 0): string | undefined {
    if (!error || typeof error !== "object" || depth > 3)
        return undefined;

    const record = error as Record<string, unknown>;
    const headers = record.headers;
    if (headers && typeof headers === "object") {
        const headerAccessor = headers as { get?: (name: string) => unknown } & Record<string, unknown>;
        const accessorValue = headerAccessor.get?.(headerName);
        if (typeof accessorValue === "string" && accessorValue.trim())
            return accessorValue.trim();

        const expected = headerName.toLowerCase();
        for (const [key, value] of Object.entries(headerAccessor)) {
            if (key.toLowerCase() === expected && (typeof value === "string" || typeof value === "number"))
                return String(value).trim();
        }
    }

    for (const nestedKey of ["cause", "error", "response"]) {
        const value = readErrorHeader(record[nestedKey], headerName, depth + 1);
        if (value)
            return value;
    }

    return undefined;
}

export type PlanDelegationEvaluation = {
    planLaunch: boolean;
    allowed: boolean;
    reason?: string;
    reasons?: string[];
};

export function evaluatePlanDelegationLaunch(
    args: unknown,
    guard: PlanDelegationGuard | undefined,
    cwd: string
): PlanDelegationEvaluation {
    const parsedArgs = parseToolArgs(args);
    const prompt = getStringValue(parsedArgs, "prompt") ?? "";
    const request = parsedArgs?.plan_execution_request &&
        typeof parsedArgs.plan_execution_request === "object" &&
        !Array.isArray(parsedArgs.plan_execution_request)
        ? parsedArgs.plan_execution_request as Record<string, unknown>
        : undefined;
    const hasAssignmentEnvelope = prompt.includes("SQUADDASH_AGENT_ASSIGNMENT_JSON:");
    const planLaunch = request !== undefined || hasAssignmentEnvelope;
    if (!planLaunch)
        return { planLaunch: false, allowed: true };

    const active = guard?.active;
    if (!active)
        return { planLaunch: true, allowed: false, reason: "no matching durable plan execution is active" };
    if (!request)
        return { planLaunch: true, allowed: false, reason: "plan_execution_request is missing" };

    const requestedAttempt = getStringValue(request, "attemptId");
    const checks: Array<[boolean, string]> = [
        [getStringValue(request, "planId") === active.planId, "plan ID"],
        [getStringValue(request, "revision") === active.revision, "plan revision"],
        [getStringValue(request, "workItemId") === active.workItemId, "plan work item"],
        [getStringValue(request, "phase") === active.phase, "plan phase"],
        [requestedAttempt === active.attemptId, "execution attempt"],
        [getStringValue(request, "branch") === active.branch, "plan branch"],
        [active.currentBranch === active.branch, "active Git branch"],
        [pathsEqual(cwd, active.workspacePath), "plan worktree"],
    ];
    const reasons = checks
        .filter(([matches]) => !matches)
        .map(([, label]) => `${label} does not match host authorization`);

    const requestedHandle = normalizeAgentHandle(getStringValue(parsedArgs, "agent_handle") ?? "");
    if (!active.agentHandles.some(handle => normalizeAgentHandle(handle) === requestedHandle))
        reasons.push("roster agent does not match host authorization");

    if (reasons.length > 0)
        return { planLaunch: true, allowed: false, reason: reasons.join("; "), reasons };

    return { planLaunch: true, allowed: true };
}

function pathsEqual(left: string, right: string): boolean {
    const normalize = (value: string) => path.resolve(value).replace(/\\/g, "/").replace(/\/$/, "").toLowerCase();
    return normalize(left) === normalize(right);
}

function buildPlanLaunchCorrectionContext(
    evaluation: PlanDelegationEvaluation,
    guard: PlanDelegationGuard | undefined,
    correctionAlreadyUsed: boolean
): string {
    const fullErrorList = (evaluation.reasons?.length
        ? evaluation.reasons
        : [evaluation.reason ?? "unknown mismatch"])
        .map((reason, index) => `${index + 1}. ${reason}`)
        .join("\n");
    if (correctionAlreadyUsed) {
        return "SquadDash found all of the following plan-task launch errors after the first correction attempt:\n" +
            fullErrorList + "\nCorrect every listed error in one final correction attempt. Do not reveal errors one at a time.";
    }

    if (!guard?.active) {
        return "SquadDash rejected this launch because no matching durable plan execution is active. " +
            "Do not perform Git, branch, or implementation work. If the user explicitly asked to resume or continue the plan, " +
            "return the exact DECOMPOSE_RECOVERY_JSON payload supplied in the host prompt so SquadDash can activate it. " +
            "If no such recovery payload is supplied, ask the user for explicit approval instead of launching.";
    }

    const active = guard.active;
    const expected = JSON.stringify({
        planId: active.planId,
        revision: active.revision,
        workItemId: active.workItemId,
        phase: active.phase,
        attemptId: active.attemptId,
        branch: active.branch,
    });
    return "SquadDash found all of the following plan-task launch errors:\n" + fullErrorList + "\n" +
        "Correct every listed error together in the existing delegate_roster_agent call. " +
        `Use plan_execution_request=${expected} and the host-authorized roster agent. ` +
        "Two complete correction attempts are available; do not start a different worker or alter plan state.";
}

function collectProviderErrorText(error: unknown, depth = 0, seen = new Set<object>()): string {
    if (error === null || error === undefined || depth > 3)
        return "";
    if (typeof error !== "object")
        return String(error);
    if (seen.has(error))
        return "";

    seen.add(error);
    const record = error as Record<string, unknown>;
    const parts = [extractErrorMessage(error)];
    for (const key of ["status", "statusCode", "code", "type", "message"]) {
        const value = record[key];
        if (typeof value === "string" || typeof value === "number")
            parts.push(String(value));
    }
    for (const key of ["cause", "error", "response", "body"])
        parts.push(collectProviderErrorText(record[key], depth + 1, seen));

    return parts.filter(Boolean).join(" ");
}

function parseDurationMs(value: string, numericValueIsSeconds: boolean): number | undefined {
    const normalized = value.trim().toLowerCase();
    if (!normalized)
        return undefined;

    const duration = normalized.match(/^(\d+(?:\.\d+)?)\s*(ms|milliseconds?|s|secs?|seconds?|m|mins?|minutes?)?$/i);
    if (!duration)
        return undefined;

    const amount = Number(duration[1]);
    if (!Number.isFinite(amount) || amount < 0)
        return undefined;

    const unit = duration[2]?.toLowerCase();
    const multiplier = unit?.startsWith("m") && unit !== "ms" && !unit.startsWith("milli")
        ? 60_000
        : unit?.startsWith("ms") || unit?.startsWith("milli")
            ? 1
            : unit?.startsWith("s")
                ? 1_000
                : numericValueIsSeconds
                    ? 1_000
                    : 1;
    return Math.ceil(amount * multiplier);
}

function parseRetryAfterMs(error: unknown, combinedText: string): number | undefined {
    const retryAfter = readErrorHeader(error, "retry-after");
    if (retryAfter) {
        const seconds = parseDurationMs(retryAfter, true);
        if (seconds !== undefined)
            return seconds;

        const retryDateMs = Date.parse(retryAfter);
        if (Number.isFinite(retryDateMs))
            return Math.max(0, retryDateMs - Date.now());
    }

    for (const resetHeader of ["x-ratelimit-reset-tokens", "x-ratelimit-reset-requests"]) {
        const reset = readErrorHeader(error, resetHeader);
        if (reset) {
            const resetMs = parseDurationMs(reset, false);
            if (resetMs !== undefined)
                return resetMs;
        }
    }

    const textDelay = combinedText.match(
        /(?:retry(?:\s+the\s+request)?(?:\s+again)?\s+(?:after|in)|try\s+again\s+in)\s*[:=]?\s*(\d+(?:\.\d+)?)\s*(milliseconds?|ms|seconds?|secs?|s|minutes?|mins?|m)\b/i);
    if (!textDelay)
        return undefined;

    return parseDurationMs(`${textDelay[1]}${textDelay[2]}`, false);
}

export function analyzeProviderThrottle(error: unknown): ProviderThrottleAnalysis {
    const combinedText = collectProviderErrorText(error);
    const normalized = combinedText.toLowerCase();
    const terminalQuota = /\b(insufficient_quota|billing(?:_|\s)|payment required|credits? exhausted|account quota|hard limit|monthly usage limit)\b/i.test(normalized);
    const transientRateLimit = /\b429\b|rate[\s_-]*limit|ratelimit|too many requests|throttl|tokens? per minute|requests? per minute|capacity exceeded/i.test(normalized);

    if (terminalQuota) {
        return {
            retryable: false,
            classification: "terminal-quota"
        };
    }
    if (!transientRateLimit) {
        return {
            retryable: false,
            classification: "not-rate-limit"
        };
    }

    return {
        retryable: true,
        retryAfterMs: parseRetryAfterMs(error, combinedText),
        classification: "transient-rate-limit"
    };
}

export function computeProviderThrottleDelayMs(
    analysis: ProviderThrottleAnalysis,
    completedRetries: number,
    randomValue = Math.random()
): number {
    const boundedRandom = Math.max(0, Math.min(1, randomValue));
    if (analysis.retryAfterMs !== undefined && analysis.retryAfterMs > 0) {
        const minimumDelay = Math.min(NamedAgentThrottleMaxSingleDelayMs, analysis.retryAfterMs);
        const jitterCeiling = Math.min(1_000, Math.floor(minimumDelay * 0.1));
        return Math.min(
            NamedAgentThrottleMaxSingleDelayMs,
            minimumDelay + Math.floor(jitterCeiling * boundedRandom));
    }

    const steppedDelay = Math.min(
        NamedAgentThrottleMaxSingleDelayMs,
        NamedAgentThrottleBaseDelayMs * (Math.max(0, completedRetries) + 1));
    return Math.min(
        NamedAgentThrottleMaxSingleDelayMs,
        steppedDelay + Math.floor(Math.min(5_000, steppedDelay * 0.1) * boundedRandom));
}

function shouldFallbackRequestedModel(
    error: unknown,
    requestedModel: string | undefined,
    configuredModel: string | undefined,
    madeMeaningfulProgress: boolean
): boolean {
    if (madeMeaningfulProgress || !requestedModel || !configuredModel ||
        requestedModel.trim().toLowerCase() === configuredModel.trim().toLowerCase())
        return false;

    const text = collectProviderErrorText(error).toLowerCase();
    if (/\b(401|403)\b/.test(text) ||
        /\b(unauthorized|forbidden|invalid api key|authentication failed|content safety)\b/.test(text))
        return false;

    // A child-requested model is an optimization hint. If its new session cannot
    // start cleanly, try the host-configured model once rather than failing the
    // delegated work. This covers missing deployments as well as provider-side
    // routing failures without switching after the child has produced real work.
    return true;
}

function summarizeErrorForDiagnostics(error: unknown, depth = 0): Record<string, unknown> {
    if (depth > 2)
        return { truncated: true };

    if (!(error instanceof Error)) {
        return {
            type: typeof error,
            value: String(error)
        };
    }

    const errorWithFields = error as Error & {
        cause?: unknown;
        code?: unknown;
        status?: unknown;
        type?: unknown;
        requestID?: unknown;
        request_id?: unknown;
        error?: unknown;
    };

    const summary: Record<string, unknown> = {
        name: error.name,
        constructorName: error.constructor?.name,
        message: error.message,
        stackTop: error.stack?.split(/\r?\n/).slice(0, 6).join("\n")
    };

    for (const key of ["code", "status", "type", "requestID", "request_id"] as const) {
        const value = errorWithFields[key];
        if (value !== undefined)
            summary[key] = value;
    }

    if (errorWithFields.error !== undefined) {
        try {
            summary.error = JSON.stringify(errorWithFields.error).slice(0, 2000);
        } catch {
            summary.error = String(errorWithFields.error);
        }
    }

    if (errorWithFields.cause)
        summary.cause = summarizeErrorForDiagnostics(errorWithFields.cause, depth + 1);

    return summary;
}

function normalizeAgentHandle(value: string): string {
    return value.trim().replace(/^@+/, "").toLowerCase();
}

function rememberTaskToolLaunch(
    state: SessionState,
    toolCallId: string,
    toolName: string,
    args: unknown
) {
    if (!toolCallId || toolName !== "task")
        return;

    const taskName = getStringValue(args, "name");
    if (taskName)
        state.backgroundTaskIdsByToolCallId.set(toolCallId, taskName);
}

function buildNamedAgentHiddenContext(targetAgent: string, charterContent?: string, approvalGroupContext?: string): string {
    const normalizedHandle = normalizeAgentHandle(targetAgent);
    const lines = [
        `You are @${normalizedHandle}. SquadDash has launched you directly for a quick-reply task.`,
        "",
        "Treat this prompt as the complete task brief. Do not depend on prior session memory unless it appears below.",
        "Keep the work scoped to the selected quick reply and source context unless that context explicitly asks for a full sweep.",
        "Begin working immediately. Do not narrate your launch."
    ];

    if (charterContent?.trim())
        lines.push("", "## Agent Charter", charterContent.trim());

    if (approvalGroupContext?.trim())
        lines.push("", "## Approval Group Context", approvalGroupContext.trim());

    return lines.join("\n");
}

export function buildNamedAgentExecutionPrompt(
    selectedOption: string,
    targetAgent: string,
    handoffContext?: string,
    charterContent?: string
): string {
    const normalizedHandle = normalizeAgentHandle(targetAgent);
    const trimmedOption = selectedOption.trim();
    const lines = [
        `You are @${normalizedHandle}. SquadDash has launched you directly for a quick-reply task.`,
        `Visible quick reply selected by the user: "${trimmedOption}"`,
        "",
        "Treat this prompt as the complete task brief. Do not depend on prior session memory unless it appears below.",
        "Use the handoff/source turn below as authoritative scope for references such as \"this\", \"that\", \"the 3 optimizations\", \"run verification\", or named files.",
        "Keep the work scoped to the selected quick reply and source context unless that context explicitly asks for a full sweep.",
        "Begin working immediately. Do not narrate your launch."
    ];

    if (charterContent?.trim())
        lines.push("", "## Agent Charter", charterContent.trim());

    if (handoffContext?.trim())
        lines.push("", "## Quick-Reply Handoff Context", handoffContext.trim());

    lines.push("", "## Selected User Action", trimmedOption);
    return lines.join("\n");
}

export function buildNamedAgentPrompt(request: Pick<SquadNamedAgentRequest, "selectedOption" | "targetAgent" | "handoffContext" | "charterContent" | "approvalGroupContext">): string {
    const selectedOption = request.selectedOption.trim();
    const sections = [
        selectedOption,
        "",
        "## Named Agent Launch Context",
        buildNamedAgentHiddenContext(request.targetAgent, request.charterContent, request.approvalGroupContext)
    ];

    const handoffContext = request.handoffContext?.trim();
    if (handoffContext) {
        sections.push(
            "",
            "## Quick-Reply Handoff Context",
            handoffContext,
            "",
            "Use this handoff context to resolve references, pronouns, and intended scope in the selected quick reply. Carry out the selected quick reply now. Do not ask the user to restate context unless this handoff is empty or contradictory."
        );
    }

    return sections.join("\n");
}

const PLAN_EXECUTION_COMPLETION_CONTRACT_MARKER = "SQUADDASH_PLAN_EXECUTION_COMPLETION_CONTRACT:";
const PLAN_EXECUTION_COMPLETION_CONTRACT = [
    PLAN_EXECUTION_COMPLETION_CONTRACT_MARKER,
    "At completion, run git status. If task-owned files changed during this execution attempt, " +
        "verify and commit those changes, then report completionKind changed. Do not leave task-owned files uncommitted.",
    "Report completionKind verified-no-op only when the task's starting HEAD already satisfied every requirement " +
        "and there are no task-owned worktree changes. Uncommitted changes that satisfy the task are changed work " +
        "to validate and commit, not evidence of a no-op."
].join("\n");

export function appendPlanExecutionCompletionContract(
    prompt: string,
    planExecutionRequest?: unknown
): string {
    if (!planExecutionRequest || typeof planExecutionRequest !== "object" || Array.isArray(planExecutionRequest))
        return prompt;

    const rawPhase = (planExecutionRequest as Record<string, unknown>).phase;
    const phase = typeof rawPhase === "string" ? normalizeOptionalString(rawPhase)?.toLowerCase() : undefined;
    if (phase !== "implementation")
        return prompt;

    if (prompt === PLAN_EXECUTION_COMPLETION_CONTRACT ||
        prompt.endsWith(`\n\n${PLAN_EXECUTION_COMPLETION_CONTRACT}`))
        return prompt;

    return [prompt, "", PLAN_EXECUTION_COMPLETION_CONTRACT].join("\n");
}

type LegacyPermissionApproval = { kind: "approved" };
type PermissionApprovalKind = "approved" | "approve-once";

export function approvePermissionRequest(): LegacyPermissionApproval {
    return { kind: resolveRuntimePermissionApprovalKind() } as unknown as LegacyPermissionApproval;
}

export function resolvePermissionApprovalKind(copilotVersion = resolveCopilotPackageVersion()): PermissionApprovalKind {
    return isCopilotUserPermissionDecisionVersion(copilotVersion)
        ? "approve-once"
        : "approved";
}

function resolveRuntimePermissionApprovalKind(): PermissionApprovalKind {
    return resolveCopilotSchemaApprovalKind() ??
        resolvePermissionApprovalKind(resolveCopilotPackageVersion());
}

export function resolvePermissionApprovalKindFromSchema(schemaText: string): PermissionApprovalKind | undefined {
    try {
        const schema = JSON.parse(schemaText);
        const resultSchema = schema?.session?.permissions?.handlePendingPermissionRequest?.params?.properties?.result;
        const constValues = collectSchemaConstValues(resultSchema, schema);

        if (constValues.has("approve-once"))
            return "approve-once";

        if (constValues.has("approved"))
            return "approved";
    }
    catch {
    }

    return undefined;
}

function isCopilotUserPermissionDecisionVersion(version?: string): boolean {
    if (!version)
        return false;

    const parsed = version.split(/[.-]/).map(part => Number.parseInt(part, 10));
    const major = Number.isFinite(parsed[0]) ? parsed[0] : 0;
    const minor = Number.isFinite(parsed[1]) ? parsed[1] : 0;
    const patch = Number.isFinite(parsed[2]) ? parsed[2] : 0;

    return major > 1 ||
        (major === 1 && (minor > 0 || patch >= 36));
}

function resolveCopilotPackageVersion(): string | undefined {
    try {
        const packageRoot = resolveCopilotPackageRoot();
        if (!packageRoot)
            return undefined;

        const packageJsonPath = path.join(packageRoot, "package.json");
        const packageJson = JSON.parse(readFileSync(packageJsonPath, "utf8")) as { version?: unknown };
        return typeof packageJson.version === "string"
            ? packageJson.version
            : undefined;
    }
    catch {
        return undefined;
    }
}

function resolveCopilotSchemaApprovalKind(): PermissionApprovalKind | undefined {
    try {
        const packageRoot = resolveCopilotPackageRoot();
        if (!packageRoot)
            return undefined;

        const schemaPath = path.join(packageRoot, "schemas", "api.schema.json");
        if (!existsSync(schemaPath))
            return undefined;

        return resolvePermissionApprovalKindFromSchema(readFileSync(schemaPath, "utf8"));
    }
    catch {
        return undefined;
    }
}

function resolveCopilotPackageRoot(): string | undefined {
    const copilotSdkRoot = findPackageRoot(fileURLToPath(import.meta.resolve("@github/copilot-sdk")));
    return copilotSdkRoot
        ? findCopilotPackageRoot(copilotSdkRoot)
        : undefined;
}

function findPackageRoot(startPath: string): string | undefined {
    let directory = path.dirname(startPath);
    while (true) {
        if (existsSync(path.join(directory, "package.json")))
            return directory;

        const parent = path.dirname(directory);
        if (parent === directory)
            return undefined;

        directory = parent;
    }
}

function findCopilotPackageRoot(copilotSdkRoot: string): string | undefined {
    const candidates = [
        path.join(copilotSdkRoot, "node_modules", "@github", "copilot"),
        path.join(path.dirname(copilotSdkRoot), "copilot")
    ];

    for (const candidate of candidates) {
        if (existsSync(path.join(candidate, "package.json")))
            return candidate;
    }

    let directory = path.dirname(copilotSdkRoot);
    while (true) {
        const candidate = path.join(directory, "node_modules", "@github", "copilot");
        if (existsSync(path.join(candidate, "package.json")))
            return candidate;

        const parent = path.dirname(directory);
        if (parent === directory)
            return undefined;

        directory = parent;
    }
}

function collectSchemaConstValues(node: unknown, root: unknown, values = new Set<string>(), seenRefs = new Set<string>()): Set<string> {
    if (!node || typeof node !== "object")
        return values;

    const record = node as Record<string, unknown>;
    if (typeof record.const === "string")
        values.add(record.const);

    if (typeof record.$ref === "string" && record.$ref.startsWith("#/") && !seenRefs.has(record.$ref)) {
        seenRefs.add(record.$ref);
        collectSchemaConstValues(resolveJsonPointer(root, record.$ref), root, values, seenRefs);
    }

    for (const value of Object.values(record)) {
        if (Array.isArray(value)) {
            for (const item of value)
                collectSchemaConstValues(item, root, values, seenRefs);
        }
        else if (value && typeof value === "object") {
            collectSchemaConstValues(value, root, values, seenRefs);
        }
    }

    return values;
}

function resolveJsonPointer(root: unknown, pointer: string): unknown {
    return pointer
        .slice(2)
        .split("/")
        .reduce<unknown>((current, part) => {
            if (!current || typeof current !== "object")
                return undefined;

            const key = part.replace(/~1/g, "/").replace(/~0/g, "~");
            return (current as Record<string, unknown>)[key];
        }, root);
}

export function buildDelegationHiddenContext(selectedOption: string, targetAgent: string, approvalGroupContext?: string): string {
    const normalizedTargetAgent = normalizeAgentHandle(targetAgent);
    const trimmedOption = selectedOption.trim();

    const lines = [
        "SquadDash bridge instruction: this turn is a named-agent delegation commit triggered by a quick reply.",
        `The user clicked the quick reply label: "${trimmedOption}".`,
        `The quick reply explicitly targets @${normalizedTargetAgent}.`,
        "You are continuing inside the same coordinator session that produced the quick reply.",
        "Use the current session context, recent turn history, prior agent reports, tool results, and workspace files as the authoritative handoff context.",
        "You may think and inspect context before launching if needed.",
        `You must launch @${normalizedTargetAgent} with the host-provided \`delegate_roster_agent\` tool, using \`agent_handle\`: \`${normalizedTargetAgent}\`, instead of answering inline in the coordinator voice.`,
        "Do not use the generic `task` tool for this named roster assignment; SquadDash reserves it for temporary workers.",
        "Do not narrate or promise a handoff unless the launch actually happens.",
        "If launching the target agent is impossible in this exact session, explain the concrete blocker instead of silently doing the work yourself."
    ];

    if (approvalGroupContext?.trim())
        lines.push("", "## Approval Group Context", approvalGroupContext.trim());

    return lines.join("\n");
}

export class SquadBridgeService {
    private readonly bridgeHandlers: SquadBridgeHandlers;
    private client: SquadClient | null = null;
    private clientCwd: string | null = null;
    private reasoningSummaryClient: SquadClient | null = null;
    private reasoningSummaryClientCwd: string | null = null;
    private readonly sessions = new Map<string, SessionState>();
    private readonly providerCapacity = new ProviderCapacityCoordinator(NamedAgentThrottleMaxSingleDelayMs);
    private readonly reasoningSummaryFallbacks = new Set<string>();

    public constructor(bridgeHandlers: SquadBridgeHandlers = {}) {
        this.bridgeHandlers = bridgeHandlers;
    }

    public async runPrompt(
        prompt: string,
        handlers: SquadRunHandlers,
        request: SquadPromptRequest | string
    ) {
        const options: SquadSessionRequest = typeof request === "string"
            ? { cwd: request }
            : {
                ...request,
                requireSameSession: !!request.sessionId
            };

        await this.runSessionRequest(prompt, handlers, options);
    }

    public async runDelegation(
        request: SquadDelegationRequest,
        handlers: SquadRunHandlers
    ) {
        await this.runSessionRequest(
            request.selectedOption,
            handlers,
            {
                cwd: request.cwd,
                protectCasting: request.protectCasting,
                castingTeamRoot: request.castingTeamRoot,
                castingProtectedPaths: request.castingProtectedPaths,
                sessionId: request.sessionId,
                configDir: request.configDir,
                model: request.model,
                profileId: request.profileId,
                namedAgentRoutes: request.namedAgentRoutes,
                temporaryAgentRoute: request.temporaryAgentRoute,
                requireSameSession: true
            },
            buildDelegationHiddenContext(
                request.selectedOption,
                request.targetAgent,
                request.approvalGroupContext));
    }

    public async runNamedAgent(
        request: SquadNamedAgentRequest,
        handlers: SquadRunHandlers
    ) {
        return await this.runSessionRequest(
            buildNamedAgentPrompt(request),
            handlers,
            {
                cwd: request.cwd,
                protectCasting: request.protectCasting,
                castingTeamRoot: request.castingTeamRoot,
                castingProtectedPaths: request.castingProtectedPaths,
                sessionId: request.namedAgentSessionId,
                parentSessionId: request.parentSessionId,
                configDir: request.configDir,
                model: request.agentRoute?.model ?? request.model,
                profileId: request.agentRoute?.profileId,
                reasoningEffort: request.agentRoute?.reasoningEffort ?? request.reasoningEffort,
                providerOverride: request.agentRoute?.provider ?? null,
                providerOverrideSpecified: request.agentRoute !== undefined,
                exposeNamedAgentTool: false,
                temporaryAgentRoute: request.temporaryAgentRoute,
                requireSameSession: false
            });
    }

    public async prepareSession(
        request: SquadPrepareSessionRequest,
        handlers: SquadRunHandlers
    ): Promise<string> {
        const options: SquadSessionRequest = {
            cwd: request.cwd,
            protectCasting: request.protectCasting,
            castingTeamRoot: request.castingTeamRoot,
            castingProtectedPaths: request.castingProtectedPaths,
            sessionId: request.sessionId,
            configDir: request.configDir,
            model: request.model,
            profileId: request.profileId,
            reasoningEffort: request.reasoningEffort,
            namedAgentRoutes: request.namedAgentRoutes,
            temporaryAgentRoute: request.temporaryAgentRoute,
            requireSameSession: !!request.sessionId
        };

        const { state, sessionReady } = await this.getOrCreateSession(options);
        await this.refreshBackgroundTasks(state);
        if (state.currentRequest)
            throw new Error("A prompt is already running for this Squad session.");

        handlers.onSessionReady?.(this.buildSessionReadyInfo(
            state,
            sessionReady,
            randomUUID()));

        handlers.onDone?.({ kind: "completed" });
        return state.session.sessionId;
    }

    private async runSessionRequest(
        prompt: string,
        handlers: SquadRunHandlers,
        options: SquadSessionRequest,
        hiddenAdditionalContext?: string
    ): Promise<string | undefined> {
        const trimmedPrompt = prompt.trim();
        if (!trimmedPrompt)
            throw new Error("Prompt cannot be empty.");

        const { state, sessionReady } = await this.getOrCreateSession(options);
        bridgeDiagnostic("runSessionRequest:session-ready", {
            sessionId: state.session.sessionId,
            resumed: sessionReady.resumed,
            sessionReuseKind: sessionReady.sessionReuseKind,
            sessionAcquireDurationMs: sessionReady.sessionAcquireDurationMs
        });
        bridgeDiagnostic("runSessionRequest:refresh-background:start", {
            sessionId: state.session.sessionId
        });
        await this.refreshBackgroundTasks(state);
        bridgeDiagnostic("runSessionRequest:refresh-background:done", {
            sessionId: state.session.sessionId,
            backgroundAgentCount: state.backgroundTasks.agents.length,
            backgroundShellCount: state.backgroundTasks.shells.length
        });
        if (state.currentRequest)
            throw new Error("A prompt is already running for this Squad session.");

        const ownsRequestTreeActivityMonitor = !options.requestTreeActivityMonitor;
        const requestTreeActivityMonitor = options.requestTreeActivityMonitor ??
            new RequestTreeActivityMonitor();
        const unregisterSession = requestTreeActivityMonitor.registerSession(
            state.session.sessionId,
            () => state.session.abort?.());

        const requestContext: RequestContext = {
            steeringTurnId: randomUUID(),
            aborted: false,
            handlers,
            streamedMessageContent: "",
            emittedReasoningById: new Map<string, string>(),
            reasoningReplay: {},
            activeAnonymousReasoningContent: "",
            pendingMessageReasoningByText: new Map<string, number>(),
            pendingIdentifiedReasoningByText: new Map<string, number>(),
            emittedLocalThinkByMessageId: new Map<string, string>(),
            activeAnonymousLocalThinkContent: "",
            lastAssistantMessageContent: state.lastAssistantMessageContent,
            localThinkState: {
                mode: "response",
                buffer: "",
                emittedResponse: false
            },
            hiddenAdditionalContext,
            planDelegationGuard: options.planDelegationGuard,
            planLaunchCorrectionCount: 0,
            planDelegationsByWorkAndAgent: new Map<string, Promise<string>>(),
            hasObservableActivity: false,
            requestTreeActivityMonitor
        };

        state.currentRequest = requestContext;

        handlers.onSessionReady?.(this.buildSessionReadyInfo(
            state,
            sessionReady,
            requestContext.steeringTurnId));

        if (state.backgroundTasks.agents.length > 0 || state.backgroundTasks.shells.length > 0) {
            this.bridgeHandlers.onBackgroundTasksChanged?.(
                state.session.sessionId,
                cloneBackgroundTasks(state.backgroundTasks));
        }

        let requestSubmitted = false;
        let requestCleanedUp = false;
        const cleanupRequest = () => {
            if (requestCleanedUp)
                return;
            requestCleanedUp = true;
            if (requestSubmitted)
                state.completedPromptCount++;
            if (state.currentRequest === requestContext)
                state.currentRequest = undefined;
            unregisterSession();
            if (ownsRequestTreeActivityMonitor)
                requestTreeActivityMonitor.stop();
        };

        try {
            requestSubmitted = true;
            bridgeDiagnostic("runSessionRequest:sendAndWait:start", {
                sessionId: state.session.sessionId,
                promptChars: trimmedPrompt.length,
                model: options.model ?? "(default)"
            });
            const sendAndWait = state.session.sendAndWait
                ? state.session.sendAndWait({ prompt: trimmedPrompt }, SessionTransportSafetyTimeoutMs)
                : (state.client ?? this.client ?? this.reasoningSummaryClient)!.sendAndWait(
                    state.session,
                    { prompt: trimmedPrompt },
                    SessionTransportSafetyTimeoutMs);
            const finalMessage = await Promise.race([
                sendAndWait,
                requestTreeActivityMonitor.expired
            ]);
            bridgeDiagnostic("runSessionRequest:sendAndWait:done", {
                sessionId: state.session.sessionId
            });

            if (requestContext.aborted) {
                handlers.onAborted?.();
                return "";
            }

            const returnedFinalContent = extractAssistantMessageContent(finalMessage);
            const cachedVisibleContent =
                requestContext.lastAssistantMessageContent ||
                state.lastAssistantMessageContent;
            const finalContent = hasVisibleAssistantResponseContent(returnedFinalContent)
                ? returnedFinalContent
                : combineCachedVisibleResponseWithHiddenFinal(cachedVisibleContent, returnedFinalContent);
            const finalSplit = splitLocalThinkFinalContent(finalContent ?? "");
            this.emitFallbackFinalRequestReasoning(
                requestContext,
                extractAssistantReasoningText(finalMessage),
                getEventStringValue(finalMessage, "messageId"));
            this.emitFinalLocalThink(
                requestContext,
                finalSplit.thinkingText,
                undefined,
                getEventStringValue(finalMessage, "messageId"),
                true);
            const finalResponseContent = finalSplit.thinkingText.length > 0
                ? finalSplit.responseText
                : finalContent;
            const responseContent = reconcileStreamedAndFinalResponse(
                requestContext.streamedMessageContent,
                finalResponseContent);
            const normalizedContent = normalizeAssistantResponseContent(responseContent);
            if (normalizedContent)
                handlers.onDelta?.(normalizedContent);

            handlers.onDone?.({ kind: "completed" });
            return normalizedContent;
        }
        catch (error) {
            bridgeDiagnostic("runSessionRequest:sendAndWait:error", {
                sessionId: state.session.sessionId,
                promptChars: trimmedPrompt.length,
                model: options.model ?? "(default)",
                error: summarizeErrorForDiagnostics(error)
            });

            if (requestContext.aborted) {
                handlers.onAborted?.();
                return "";
            }

            if (options.sessionId && isRecoverableSessionReset(extractErrorMessage(error)))
                await this.disposeSession(state.session.sessionId);

            if (state.reasoningSummaryRequested &&
                state.reasoningSummaryFallbackKey &&
                !requestContext.hasObservableActivity &&
                isReasoningSummaryUnsupportedError(error)) {
                this.reasoningSummaryFallbacks.add(state.reasoningSummaryFallbackKey);
                const canReplaySafely = !sessionReady.resumed;
                bridgeDiagnostic(canReplaySafely
                    ? "runSessionRequest:retry-without-reasoning-summary"
                    : "runSessionRequest:disable-reasoning-summary-without-replay", {
                    sessionId: state.session.sessionId,
                    model: options.model ?? "(default)",
                    message: extractErrorMessage(error)
                });
                cleanupRequest();
                await this.disposeSession(state.session.sessionId);
                if (canReplaySafely) {
                    return await this.runSessionRequest(
                        trimmedPrompt,
                        handlers,
                        { ...options, castingProtection: state.castingProtection, disableReasoningSummary: true },
                        hiddenAdditionalContext);
                }
            }

            throw enrichCopilotAuthenticationFailure(error);
        }
        finally {
            cleanupRequest();
        }
    }

    public async abortPrompt(sessionId?: string): Promise<boolean> {
        const state = sessionId
            ? this.sessions.get(sessionId)
            : Array.from(this.sessions.values()).find(value => value.currentRequest !== undefined);

        if (!state?.currentRequest)
            return false;

        state.currentRequest.aborted = true;
        await state.session.abort?.();
        return true;
    }

    public async steerPrompt(
        sessionId: string,
        prompt: string,
        steeringTurnId: string,
        attachments?: SquadPromptAttachment[],
        protectCasting?: boolean,
        castingTeamRoot?: string,
        castingProtectedPaths?: string[]
    ): Promise<void> {
        const normalizedSessionId = sessionId.trim();
        const trimmedPrompt = prompt.trim();
        if (!trimmedPrompt)
            throw new Error("Steering prompt cannot be empty.");
        this.tightenSteeringProtection(
            normalizedSessionId, steeringTurnId, protectCasting, castingTeamRoot, castingProtectedPaths);
        const state = this.sessions.get(normalizedSessionId)!;
        state.currentRequest!.requestTreeActivityMonitor.markActivity();
        await state.session.sendMessage({
            prompt: trimmedPrompt,
            attachments: attachments && attachments.length > 0 ? attachments : undefined,
            mode: "immediate"
        });
    }

    public tightenSteeringProtection(
        sessionId: string,
        steeringTurnId: string,
        protectCasting?: boolean,
        castingTeamRoot?: string,
        castingProtectedPaths?: string[]
    ): void {
        const normalizedSessionId = sessionId.trim();
        const normalizedSteeringTurnId = steeringTurnId.trim();
        if (!normalizedSessionId)
            throw new Error("Steering requires a non-empty sessionId.");
        if (!normalizedSteeringTurnId)
            throw new Error("Steering requires a non-empty steeringTurnId.");

        const state = this.sessions.get(normalizedSessionId);
        if (!state)
            throw new Error(`No live Squad session is registered for steering: ${normalizedSessionId}.`);
        const currentRequest = state.currentRequest;
        if (!currentRequest)
            throw new Error(`Squad session ${normalizedSessionId} does not have an active turn to steer.`);
        if (currentRequest.steeringTurnId !== normalizedSteeringTurnId) {
            throw new Error(
                `Squad session ${normalizedSessionId} is no longer running the selected turn.`);
        }

        // Descendants share this object, so a fresh host assessment tightens their
        // hooks too, before the steering text can trigger any further tool use.
        state.castingProtection.protected ||= protectCasting !== false;
        mergeCastingPaths(state.castingProtection, { castingTeamRoot, castingProtectedPaths }, state.workingDirectory);
    }

    public async cancelBackgroundTask(taskId: string, sessionId?: string): Promise<boolean> {
        const normalizedTaskId = taskId.trim();
        if (!normalizedTaskId)
            return false;

        const allStates = Array.from(this.sessions.values());
        const preferredState = sessionId ? this.sessions.get(sessionId) : undefined;
        const matchingStates = allStates.filter(value =>
            value !== preferredState &&
            backgroundTasksContainTask(value.backgroundTasks, normalizedTaskId));
        const fallbackStates = allStates.filter(value =>
            value !== preferredState &&
            !matchingStates.includes(value));
        const candidates = [
            ...(preferredState ? [preferredState] : []),
            ...matchingStates,
            ...fallbackStates
        ];

        for (const state of candidates) {
            const backgroundTaskSession = state.session as unknown as {
                cancelBackgroundTask?: (taskId: string) => Promise<boolean>;
            };

            if (!backgroundTaskSession.cancelBackgroundTask)
                continue;

            for (const cancelId of backgroundTaskCancelIds(
                state.backgroundTasks,
                normalizedTaskId,
                state.backgroundTaskIdsByToolCallId)) {
                const cancelled = await backgroundTaskSession.cancelBackgroundTask(cancelId).catch(err => { console.error("cancelBackgroundTask failed:", err); return false; });
                await this.refreshBackgroundTasks(state).catch(err => { console.error("refreshBackgroundTasks failed:", err); return undefined; });
                if (cancelled)
                    return true;
            }
        }

        return false;
    }

    public describeBackgroundCancelState(taskId: string, sessionId?: string): string {
        const normalizedTaskId = taskId.trim();
        if (!normalizedTaskId)
            return "requested=(empty)";

        const allStates = Array.from(this.sessions.values());
        const preferredState = sessionId ? this.sessions.get(sessionId) : undefined;
        const matchingStates = allStates.filter(value =>
            value !== preferredState &&
            backgroundTasksContainTask(value.backgroundTasks, normalizedTaskId));
        const fallbackStates = allStates.filter(value =>
            value !== preferredState &&
            !matchingStates.includes(value));
        const candidates = [
            ...(preferredState ? [preferredState] : []),
            ...matchingStates,
            ...fallbackStates
        ];

        const stateSummaries = candidates.map(state => {
            const mappedTaskId = state.backgroundTaskIdsByToolCallId?.get(normalizedTaskId);
            const matchingAgents = state.backgroundTasks.agents
                .filter(agent => agent.agentId === normalizedTaskId || agent.toolCallId === normalizedTaskId)
                .map(agent => `${agent.agentId || "(no-agent-id)"}/${agent.toolCallId || "(no-tool-call-id)"}`)
                .join(",");
            const matchingShells = state.backgroundTasks.shells
                .filter(shell => shell.shellId === normalizedTaskId)
                .map(shell => shell.shellId)
                .join(",");

            return [
                `session=${state.session.sessionId ?? "(unknown)"}`,
                `agents=${state.backgroundTasks.agents.length}`,
                `shells=${state.backgroundTasks.shells.length}`,
                `mappedTaskId=${mappedTaskId ?? "(none)"}`,
                `matchingAgents=${matchingAgents || "(none)"}`,
                `matchingShells=${matchingShells || "(none)"}`
            ].join(" ");
        });

        return [
            `requested=${normalizedTaskId}`,
            `preferred=${sessionId?.trim() || "(auto)"}`,
            `candidateSessions=${candidates.length}`,
            ...stateSummaries
        ].join("; ");
    }

    public async shutdown(): Promise<void> {
        const sessionIds = Array.from(this.sessions.keys());
        for (const sessionId of sessionIds)
            await this.disposeSession(sessionId);

        const defaultClient = this.client;
        const summaryClient = this.reasoningSummaryClient;
        if (defaultClient !== null) {
            await defaultClient.disconnect();
            this.client = null;
            this.clientCwd = null;
        }

        if (summaryClient !== null && summaryClient !== defaultClient) {
            await summaryClient.disconnect();
            this.reasoningSummaryClient = null;
            this.reasoningSummaryClientCwd = null;
        }
        else if (summaryClient !== null) {
            this.reasoningSummaryClient = null;
            this.reasoningSummaryClientCwd = null;
        }
    }

    private mergeSubagentInfo(
        state: SessionState,
        subagent: SubagentLifecycleInfo
    ): SubagentLifecycleInfo {
        const toolCallId = subagent.toolCallId?.trim();
        if (!toolCallId)
            return subagent;

        const existing = state.subagentsByToolCallId.get(toolCallId);
        const merged: SubagentLifecycleInfo = {
            toolCallId,
            agentId: subagent.agentId ?? existing?.agentId,
            agentName: preferSpecificIdentity(subagent.agentName, existing?.agentName) ?? "agent",
            agentDisplayName: preferSpecificIdentity(subagent.agentDisplayName, existing?.agentDisplayName),
            agentDescription: subagent.agentDescription ?? existing?.agentDescription,
            prompt: subagent.prompt ?? existing?.prompt,
            error: subagent.error ?? existing?.error,
            model: subagent.model ?? existing?.model,
            requestedModel: subagent.requestedModel ?? existing?.requestedModel,
            profileId: subagent.profileId ?? existing?.profileId,
            profileAlias: subagent.profileAlias ?? existing?.profileAlias,
            providerBaseUrl: subagent.providerBaseUrl ?? existing?.providerBaseUrl,
            providerType: subagent.providerType ?? existing?.providerType,
            wireApi: subagent.wireApi ?? existing?.wireApi,
            providerSessionId: subagent.providerSessionId ?? existing?.providerSessionId,
            totalToolCalls: subagent.totalToolCalls ?? existing?.totalToolCalls,
            totalTokens: subagent.totalTokens ?? existing?.totalTokens,
            durationMs: subagent.durationMs ?? existing?.durationMs,
            workingDirectory: subagent.workingDirectory ?? existing?.workingDirectory ?? state.workingDirectory
        };

        state.subagentsByToolCallId.set(toolCallId, merged);
        return merged;
    }

    private buildSubagentTranscriptInfo(
        state: SessionState,
        parentToolCallId: string,
        fields: Omit<SubagentTranscriptInfo, "parentToolCallId"> = {}
    ): SubagentTranscriptInfo {
        const known = state.subagentsByToolCallId.get(parentToolCallId);
        return {
            parentToolCallId,
            agentId: fields.agentId ?? known?.agentId,
            agentName: fields.agentName ?? known?.agentName,
            agentDisplayName: fields.agentDisplayName ?? known?.agentDisplayName,
            agentDescription: fields.agentDescription ?? known?.agentDescription,
            text: fields.text,
            reasoningText: fields.reasoningText,
            phase: fields.phase,
            isFinal: fields.isFinal,
            messageId: fields.messageId
        };
    }

    private recordSubagentReasoningDelta(
        state: SessionState,
        parentToolCallId: string,
        text: string
    ): void {
        const pendingMessageReasoning = state.subagentPendingMessageReasoningByToolCallId ??=
            new Map<string, string>();
        const pendingIdentifiedReasoning = state.subagentPendingIdentifiedReasoningByToolCallId ??=
            new Map<string, string>();
        const hadPendingMessage = pendingMessageReasoning.delete(parentToolCallId);
        const hadPendingIdentified = pendingIdentifiedReasoning.delete(parentToolCallId);
        if (hadPendingMessage || hadPendingIdentified) {
            state.subagentReasoningByToolCallId.delete(parentToolCallId);
        }

        const existing = state.subagentReasoningByToolCallId.get(parentToolCallId) ?? "";
        state.subagentReasoningByToolCallId.set(parentToolCallId, existing + text);
    }

    private takeUnstreamedSubagentFinalReasoning(
        state: SessionState,
        parentToolCallId: string,
        reasoningText: string | undefined,
        source: "message" | "reasoning"
    ): string | undefined {
        const pendingMessageReasoning = state.subagentPendingMessageReasoningByToolCallId ??=
            new Map<string, string>();
        const pendingIdentifiedReasoning = state.subagentPendingIdentifiedReasoningByToolCallId ??=
            new Map<string, string>();

        if (source === "message") {
            const pendingIdentified = pendingIdentifiedReasoning.get(parentToolCallId);
            pendingIdentifiedReasoning.delete(parentToolCallId);
            if (reasoningText && pendingIdentified === reasoningText) {
                state.subagentReasoningByToolCallId.delete(parentToolCallId);
                return undefined;
            }

            if (pendingMessageReasoning.delete(parentToolCallId))
                state.subagentReasoningByToolCallId.delete(parentToolCallId);
            if (!reasoningText) {
                pendingMessageReasoning.set(parentToolCallId, "");
                return undefined;
            }

            const emitted = state.subagentReasoningByToolCallId.get(parentToolCallId);
            const reconciliation = reconcileEmittedAndFinalReasoning(emitted, reasoningText);
            state.subagentReasoningByToolCallId.set(parentToolCallId, reconciliation.mergedContent);
            pendingMessageReasoning.set(parentToolCallId, reasoningText);
            return reconciliation.unstreamedContent;
        }

        const hadPendingMessage = pendingMessageReasoning.has(parentToolCallId);
        const pendingMessage = pendingMessageReasoning.get(parentToolCallId);
        pendingMessageReasoning.delete(parentToolCallId);
        pendingIdentifiedReasoning.delete(parentToolCallId);
        if (reasoningText && hadPendingMessage && pendingMessage === reasoningText) {
            state.subagentReasoningByToolCallId.delete(parentToolCallId);
            return undefined;
        }

        const emitted = state.subagentReasoningByToolCallId.get(parentToolCallId);
        const reconciliation = reconcileEmittedAndFinalReasoning(emitted, reasoningText);
        state.subagentReasoningByToolCallId.delete(parentToolCallId);
        if (reasoningText)
            pendingIdentifiedReasoning.set(parentToolCallId, reasoningText);
        return reconciliation.unstreamedContent;
    }

    private emitRequestReasoningDelta(
        request: RequestContext,
        text: string,
        speaker?: string,
        reasoningId?: string
    ): void {
        if (text.length === 0)
            return;

        const startsReasoningBlock = reasoningId
            ? request.activeReasoningId !== reasoningId
            : request.activeReasoningId !== undefined ||
                request.activeAnonymousReasoningContent.length === 0;
        if (startsReasoningBlock)
            request.handlers.onThinkingStarted?.(speaker, reasoningId);

        if (reasoningId) {
            request.activeReasoningId = reasoningId;
            const emittedForBlock = request.emittedReasoningById.get(reasoningId) ?? "";
            request.emittedReasoningById.set(reasoningId, emittedForBlock + text);
        }
        else {
            request.activeReasoningId = undefined;
            request.activeAnonymousReasoningContent += text;
        }
        request.hasObservableActivity = true;
        const visibleText = filterCumulativeReasoningDelta(
            request.reasoningReplay,
            reasoningId,
            text);
        if (visibleText)
            request.handlers.onThinking?.(visibleText, speaker);
    }

    private emitIdentifiedFinalRequestReasoning(
        request: RequestContext | undefined,
        text: string | undefined,
        speaker?: string,
        reasoningId?: string
    ): void {
        if (!request || !text)
            return;

        if (consumePendingReasoningText(request.pendingMessageReasoningByText, text)) {
            if (reasoningId) {
                const existing = request.emittedReasoningById.get(reasoningId);
                const reconciliation = reconcileEmittedAndFinalReasoning(existing, text);
                request.emittedReasoningById.set(reasoningId, reconciliation.mergedContent);
            }
            if (request.activeReasoningId === reasoningId)
                request.activeReasoningId = undefined;
            request.lastFinalReasoningContent = text;
            return;
        }

        let emitted = reasoningId
            ? request.emittedReasoningById.get(reasoningId)
            : undefined;
        if (emitted === undefined && request.activeAnonymousReasoningContent.length > 0) {
            emitted = request.activeAnonymousReasoningContent;
            request.activeAnonymousReasoningContent = "";
        }
        const hadStreamedContent = (emitted?.length ?? 0) > 0;
        const reconciliation = reconcileEmittedAndFinalReasoning(emitted, text);
        if (reasoningId)
            request.emittedReasoningById.set(reasoningId, reconciliation.mergedContent);
        if (request.activeReasoningId === reasoningId)
            request.activeReasoningId = undefined;

        addPendingReasoningText(request.pendingIdentifiedReasoningByText, text);
        request.lastFinalReasoningContent = text;
        const replayCompletion = completeCumulativeReasoningBlock(
            request.reasoningReplay,
            reasoningId,
            reconciliation.mergedContent);
        const visibleContent = replayCompletion.handled
            ? replayCompletion.visibleContent
            : reconciliation.unstreamedContent;
        if (visibleContent) {
            request.hasObservableActivity = true;
            if (!hadStreamedContent)
                request.handlers.onThinkingStarted?.(speaker, reasoningId);
            request.handlers.onThinking?.(visibleContent, speaker);
        }
    }

    private emitMessageFinalReasoning(
        request: RequestContext | undefined,
        text: string | undefined,
        speaker?: string,
        messageId?: string
    ): void {
        if (!request || !text)
            return;

        if (consumePendingReasoningText(request.pendingIdentifiedReasoningByText, text)) {
            request.lastFinalReasoningContent = text;
            request.lastFinalReasoningMessageId = messageId;
            request.lastFinalReasoningMessageContent = text;
            return;
        }

        const activeReasoningId = request.activeReasoningId;
        let emitted = activeReasoningId
            ? request.emittedReasoningById.get(activeReasoningId)
            : undefined;
        if (emitted === undefined && request.activeAnonymousReasoningContent.length > 0) {
            emitted = request.activeAnonymousReasoningContent;
            request.activeAnonymousReasoningContent = "";
        }
        const hadStreamedContent = (emitted?.length ?? 0) > 0;

        const reconciliation = reconcileEmittedAndFinalReasoning(emitted, text);
        if (activeReasoningId) {
            request.emittedReasoningById.set(activeReasoningId, reconciliation.mergedContent);
            request.activeReasoningId = undefined;
        }

        addPendingReasoningText(request.pendingMessageReasoningByText, text);
        request.lastFinalReasoningContent = text;
        request.lastFinalReasoningMessageId = messageId;
        request.lastFinalReasoningMessageContent = text;
        const replayCompletion = completeCumulativeReasoningBlock(
            request.reasoningReplay,
            activeReasoningId,
            reconciliation.mergedContent);
        const visibleContent = replayCompletion.handled
            ? replayCompletion.visibleContent
            : reconciliation.unstreamedContent;
        if (visibleContent) {
            request.hasObservableActivity = true;
            if (!hadStreamedContent)
                request.handlers.onThinkingStarted?.(
                    speaker,
                    activeReasoningId ?? (messageId ? `message:${messageId}` : undefined));
            request.handlers.onThinking?.(visibleContent, speaker);
        }
    }

    private emitFallbackFinalRequestReasoning(
        request: RequestContext,
        text: string | undefined,
        messageId?: string
    ): void {
        if (!text)
            return;

        const matchesObservedMessage = !!messageId &&
            request.lastFinalReasoningMessageId === messageId;
        if (matchesObservedMessage && request.lastFinalReasoningMessageContent === text)
            return;
        if (!messageId && request.lastFinalReasoningContent === text)
            return;
        if (consumePendingReasoningText(request.pendingIdentifiedReasoningByText, text) ||
            consumePendingReasoningText(request.pendingMessageReasoningByText, text)) {
            request.lastFinalReasoningContent = text;
            request.lastFinalReasoningMessageId = messageId;
            request.lastFinalReasoningMessageContent = text;
            return;
        }

        const activeReasoningId = request.activeReasoningId;
        let emitted = activeReasoningId
            ? request.emittedReasoningById.get(activeReasoningId)
            : undefined;
        if (emitted === undefined && request.activeAnonymousReasoningContent.length > 0) {
            emitted = request.activeAnonymousReasoningContent;
            request.activeAnonymousReasoningContent = "";
        }
        if (emitted === undefined && matchesObservedMessage)
            emitted = request.lastFinalReasoningMessageContent;
        const hadStreamedContent = (emitted?.length ?? 0) > 0;

        const reconciliation = reconcileEmittedAndFinalReasoning(emitted, text);
        if (activeReasoningId) {
            request.emittedReasoningById.set(activeReasoningId, reconciliation.mergedContent);
            request.activeReasoningId = undefined;
        }
        request.lastFinalReasoningContent = text;
        request.lastFinalReasoningMessageId = messageId;
        request.lastFinalReasoningMessageContent = text;
        const replayCompletion = completeCumulativeReasoningBlock(
            request.reasoningReplay,
            activeReasoningId,
            reconciliation.mergedContent);
        const visibleContent = replayCompletion.handled
            ? replayCompletion.visibleContent
            : reconciliation.unstreamedContent;
        if (visibleContent) {
            request.hasObservableActivity = true;
            if (!hadStreamedContent)
                request.handlers.onThinkingStarted?.(
                    undefined,
                    activeReasoningId ?? (messageId ? `message:${messageId}` : undefined));
            request.handlers.onThinking?.(visibleContent);
        }
    }

    private emitLocalThinkDelta(
        request: RequestContext,
        text: string,
        speaker?: string,
        messageId?: string
    ): void {
        if (!text)
            return;

        const startsThinkingBlock = messageId
            ? !request.emittedLocalThinkByMessageId.has(messageId)
            : request.activeAnonymousLocalThinkContent.length === 0;
        if (startsThinkingBlock)
            request.handlers.onThinkingStarted?.(
                speaker,
                messageId ? `local-think:${messageId}` : undefined);

        if (messageId) {
            request.activeLocalThinkMessageId = messageId;
            const emitted = request.emittedLocalThinkByMessageId.get(messageId) ?? "";
            request.emittedLocalThinkByMessageId.set(messageId, emitted + text);
        }
        else {
            request.activeAnonymousLocalThinkContent += text;
        }
        request.hasObservableActivity = true;
        request.handlers.onThinking?.(text, speaker);
    }

    private emitFinalLocalThink(
        request: RequestContext | undefined,
        text: string | undefined,
        speaker?: string,
        messageId?: string,
        isFallback = false
    ): void {
        if (!request || !text)
            return;

        if (isFallback) {
            if (messageId && request.lastFinalLocalThinkMessageId === messageId &&
                request.lastFinalLocalThinkContent === text) {
                return;
            }
            if (!messageId && request.lastFinalLocalThinkContent === text)
                return;
        }

        const blockMessageId = messageId ?? request.activeLocalThinkMessageId;
        let emitted = blockMessageId
            ? request.emittedLocalThinkByMessageId.get(blockMessageId)
            : request.activeAnonymousLocalThinkContent;
        if (emitted === undefined && isFallback && messageId === request.lastFinalLocalThinkMessageId)
            emitted = request.lastFinalLocalThinkContent;
        const hadStreamedContent = (emitted?.length ?? 0) > 0;

        const reconciliation = reconcileEmittedAndFinalReasoning(emitted, text);
        if (blockMessageId) {
            request.emittedLocalThinkByMessageId.set(blockMessageId, reconciliation.mergedContent);
            if (request.activeLocalThinkMessageId === blockMessageId)
                request.activeLocalThinkMessageId = undefined;
        }
        else {
            request.activeAnonymousLocalThinkContent = "";
        }
        request.lastFinalLocalThinkMessageId = messageId;
        request.lastFinalLocalThinkContent = text;
        if (reconciliation.unstreamedContent) {
            request.hasObservableActivity = true;
            if (!hadStreamedContent)
                request.handlers.onThinkingStarted?.(
                    speaker,
                    blockMessageId ? `local-think:${blockMessageId}` : undefined);
            request.handlers.onThinking?.(reconciliation.unstreamedContent, speaker);
        }
    }

    private async refreshBackgroundTasks(state: SessionState): Promise<void> {
        const nextTasks = await this.loadBackgroundTasks(state);
        if (backgroundTasksEqual(state.backgroundTasks, nextTasks))
            return;

        state.backgroundTasks = nextTasks;
        this.bridgeHandlers.onBackgroundTasksChanged?.(
            state.session.sessionId,
            cloneBackgroundTasks(nextTasks));
    }

    private async loadBackgroundTasks(state: SessionState): Promise<BackgroundTaskSnapshot> {
        let tasks: unknown[] = [];
        const backgroundTaskSession = state.session as unknown as {
            getBackgroundTasks?: () => Promise<unknown[]>;
            getBackgroundTaskProgress?: (task: unknown) => Promise<unknown>;
        };
        try {
            if (!backgroundTaskSession.getBackgroundTasks)
                return EmptyBackgroundTasks();

            tasks = await backgroundTaskSession.getBackgroundTasks();
        }
        catch {
            return EmptyBackgroundTasks();
        }

        const agents: BackgroundAgentInfo[] = [];
        const shells: BackgroundShellInfo[] = [];

        // Fetch all progress data in parallel rather than sequentially.
        const progressResults = await Promise.all(
            tasks.map(task =>
                backgroundTaskSession.getBackgroundTaskProgress
                    ? backgroundTaskSession.getBackgroundTaskProgress(task).catch(err => { console.error("getBackgroundTaskProgress failed:", err); return undefined; })
                    : Promise.resolve(undefined)
            )
        );

        for (let taskIndex = 0; taskIndex < tasks.length; taskIndex++) {
            const task = tasks[taskIndex];
            const progress = progressResults[taskIndex];
            const taskType = getStringValue(task, "type");
            if (taskType === "agent") {
                const toolCallId = getStringValue(task, "toolCallId");
                const known = toolCallId
                    ? state.subagentsByToolCallId.get(toolCallId)
                    : undefined;

                const agent: BackgroundAgentInfo = {
                    agentId: getStringValue(task, "id") ?? "",
                    toolCallId,
                    agentType: getStringValue(task, "agentType"),
                    status: getStringValue(task, "status"),
                    description: getStringValue(task, "description"),
                    prompt: getStringValue(task, "prompt"),
                    error: getStringValue(task, "error"),
                    startedAt: toIsoTimestamp(getNumberValue(task, "startedAt")),
                    completedAt: toIsoTimestamp(getNumberValue(task, "completedAt")),
                    latestResponse: getStringValue(task, "latestResponse"),
                    latestIntent: getStringValue(progress, "latestIntent") ?? getStringValue(getObjectValue(task, "progress"), "latestIntent"),
                    recentActivity: normalizeProgressLines(progress),
                    agentName: preferSpecificIdentity(
                        getStringValue(task, "agentName"),
                        known?.agentName),
                    agentDisplayName: preferSpecificIdentity(
                        getStringValue(task, "agentDisplayName"),
                        known?.agentDisplayName),
                    model: getStringValue(getObjectValue(task, "progress"), "resolvedModel"),
                    totalToolCalls: getNumberValue(getObjectValue(task, "progress"), "toolCallsCompleted"),
                    totalInputTokens: getNumberValue(getObjectValue(task, "progress"), "totalInputTokens"),
                    totalOutputTokens: getNumberValue(getObjectValue(task, "progress"), "totalOutputTokens"),
                    workingDirectory: getStringValue(task, "workingDirectory") ??
                        getStringValue(task, "cwd") ??
                        known?.workingDirectory ??
                        state.workingDirectory
                };

                if (toolCallId && agent.agentId) {
                    this.mergeSubagentInfo(state, {
                        toolCallId,
                        agentId: agent.agentId,
                        agentName: preferSpecificIdentity(known?.agentName, undefined) ?? agent.agentId ?? agent.agentType ?? "agent",
                        agentDisplayName: preferSpecificIdentity(known?.agentDisplayName, undefined),
                        agentDescription: known?.agentDescription ?? agent.description,
                        prompt: agent.prompt,
                        workingDirectory: agent.workingDirectory
                    });
                }

                if (agent.agentId)
                    agents.push(agent);
                continue;
            }

            if (taskType === "shell") {
                const shell: BackgroundShellInfo = {
                    shellId: getStringValue(task, "id") ?? "",
                    status: getStringValue(task, "status"),
                    description: getStringValue(task, "description"),
                    command: getStringValue(task, "command"),
                    startedAt: toIsoTimestamp(getNumberValue(task, "startedAt")),
                    completedAt: toIsoTimestamp(getNumberValue(task, "completedAt")),
                    recentOutput: getStringValue(progress, "recentOutput"),
                    pid: getNumberValue(progress, "pid")
                };

                if (shell.shellId)
                    shells.push(shell);
            }
        }

        return { agents, shells };
    }

    private async ensureClient(cwd: string, enableReasoningSummaries = false): Promise<SquadClient> {
        const selectedClient = enableReasoningSummaries
            ? this.reasoningSummaryClient
            : this.client;
        const selectedClientCwd = enableReasoningSummaries
            ? this.reasoningSummaryClientCwd
            : this.clientCwd;
        const canonicalCwd = canonicalizeWorkingDirectory(cwd);
        if (selectedClient && selectedClientCwd !== null &&
            canonicalizeWorkingDirectory(selectedClientCwd) === canonicalCwd)
            return selectedClient;

        const hasDifferentWorkspaceClient =
            (this.client !== null && (this.clientCwd === null ||
                canonicalizeWorkingDirectory(this.clientCwd) !== canonicalCwd)) ||
            (this.reasoningSummaryClient !== null && (this.reasoningSummaryClientCwd === null ||
                canonicalizeWorkingDirectory(this.reasoningSummaryClientCwd) !== canonicalCwd));
        if (hasDifferentWorkspaceClient)
            await this.shutdown();

        // Provider/model settings are attached to each SDK session below. The extra CLI
        // switch is isolated in a second transport used only by Azure Responses profiles,
        // so ordinary Copilot and other BYOK calls retain their existing request shape.
        const client = new SquadClient({
            cwd,
            env: buildProviderNeutralCliEnvironment(),
            cliArgs: enableReasoningSummaries ? ["--enable-reasoning-summaries"] : []
        });
        await client.connect();
        if (enableReasoningSummaries) {
            this.reasoningSummaryClient = client;
            this.reasoningSummaryClientCwd = cwd;
        }
        else {
            this.client = client;
            this.clientCwd = cwd;
        }
        return client;
    }

    private createNamedAgentTool(
        getRoutes: () => readonly SquadNamedAgentRoute[],
        options: SquadSessionRequest
    ): NonNullable<SquadSessionConfig["tools"]>[number] {
        const routeSummary = getRoutes()
            .map(route => `@${normalizeAgentHandle(route.handle)} (${route.role || route.displayName})`)
            .join(", ");

        return {
            name: "delegate_roster_agent",
            description:
                "Launch one host-verified SquadDash roster agent in an isolated session and wait for its result. " +
                "Use this tool for named roster agents; use delegate_temporary_agent for genuinely temporary workers. " +
                `Available roster agents: ${routeSummary}`,
            parameters: {
                type: "object",
                additionalProperties: false,
                properties: {
                    agent_handle: {
                        type: "string",
                        description: "Exact roster handle from the available roster, without @."
                    },
                    prompt: {
                        type: "string",
                        description: "Complete work brief for the named agent, including any required assignment envelope."
                    },
                    name: {
                        type: "string",
                        description: "Optional concise task identifier for monitoring."
                    },
                    description: {
                        type: "string",
                        description: "Optional short human-readable description of the delegated work."
                    },
                    mode: {
                        type: "string",
                        enum: ["background", "sync"],
                        description: "Optional monitoring hint. The tool always waits for the named agent result."
                    },
                    staged_plan_revision_request: {
                        type: "object",
                        additionalProperties: false,
                        description: "Host correlation for a staged-plan revision. Supply this with the same values included in the handoff prompt.",
                        properties: {
                            groupId: { type: "string" },
                            baseRevision: { type: "string" },
                            definition: { type: "string" },
                            protocol: { type: "string" },
                            outline: {
                                type: "string",
                                description: "Revision-locked compact outline path for selective entity retrieval."
                            },
                            sizeClass: {
                                type: "string",
                                enum: ["small", "medium", "large"],
                                description: "Host-computed plan size used for adaptive delta-versus-replacement guidance."
                            }
                        },
                        required: ["groupId", "baseRevision", "definition", "protocol"]
                    },
                    plan_execution_request: {
                        type: "object",
                        additionalProperties: false,
                        description: "Host-scoped authorization for one active durable plan implementation, verification, or validation launch.",
                        properties: {
                            planId: { type: "string" },
                            revision: { type: "string" },
                            workItemId: { type: "string" },
                            phase: {
                                type: "string",
                                enum: ["implementation", "verification", "validation"]
                            },
                            attemptId: { type: "string" },
                            branch: { type: "string" }
                        },
                        required: ["planId", "revision", "workItemId", "phase", "branch"]
                    }
                },
                required: ["agent_handle", "prompt"]
            },
            handler: async (rawArgs, invocation) => {
                const args = (rawArgs && typeof rawArgs === "object" ? rawArgs : {}) as NamedAgentToolArgs;
                const routes = getRoutes();
                const route = findNamedAgentRoute(routes, args.agent_handle);
                if (!route) {
                    const requested = normalizeOptionalString(args.agent_handle) ?? "(missing)";
                    throw new Error(
                        `Unknown SquadDash roster handle '${requested}'. Choose one of: ${routes.map(item => item.handle).join(", ")}.`);
                }

                const prompt = normalizeOptionalString(args.prompt);
                if (!prompt)
                    throw new Error("Named-agent delegation requires a non-empty prompt.");

                const planRequest = args.plan_execution_request;
                const attemptId = normalizeOptionalString(planRequest?.attemptId);
                const planWorkIdentity = attemptId ?? [
                    normalizeOptionalString(planRequest?.planId),
                    normalizeOptionalString(planRequest?.revision),
                    normalizeOptionalString(planRequest?.workItemId),
                    normalizeOptionalString(planRequest?.phase),
                ].filter(Boolean).join("\0");
                const planDelegationKey = planWorkIdentity
                    ? `${planWorkIdentity}\0${normalizeAgentHandle(route.handle)}`
                    : undefined;
                const sessionState = this.sessions.get(invocation.sessionId);
                const currentRequest = sessionState?.currentRequest;
                if (planDelegationKey && currentRequest) {
                    // One host-created root request authorizes at most one launch per active plan
                    // work identity and roster agent. Prompt rewrites cannot bypass this boundary. A later
                    // host-owned recovery request receives a fresh scope and one new launch.
                    const existing = currentRequest.planDelegationsByWorkAndAgent.get(planDelegationKey);
                    if (existing)
                        return await existing;

                    const launch = this.runNamedAgentTool(route, prompt, args, invocation, options);
                    currentRequest.planDelegationsByWorkAndAgent.set(planDelegationKey, launch);
                    return await launch;
                }

                return await this.runNamedAgentTool(route, prompt, args, invocation, options);
            }
        };
    }

    private createTemporaryAgentTool(
        getRoute: () => SquadNamedAgentRoute | undefined,
        options: SquadSessionRequest,
        validateLaunch: (args: unknown) => void
    ): NonNullable<SquadSessionConfig["tools"]>[number] {
        return {
            name: "delegate_temporary_agent",
            description:
                "Launch one guarded temporary worker using the assigned temporary profile or the parent's model settings. " +
                "Use this instead of the built-in task tool whenever it is available. It preserves the " +
                "requested worker name and supports both background and synchronous task-shaped calls.",
            parameters: {
                type: "object",
                additionalProperties: false,
                properties: {
                    prompt: {
                        type: "string",
                        description: "Complete, self-contained work brief for the temporary worker."
                    },
                    name: {
                        type: "string",
                        description: "Optional concise worker identifier used in monitoring and transcripts."
                    },
                    description: {
                        type: "string",
                        description: "Optional short human-readable description of the work."
                    },
                    agent_type: {
                        type: "string",
                        description: "Optional compatibility hint from a task-shaped launch."
                    },
                    mode: {
                        type: "string",
                        enum: ["background", "sync"],
                        description: "Optional monitoring hint. The tool waits for the routed worker result."
                    },
                    model: {
                        type: "string",
                        description:
                            "Optional same-provider model suggestion for this child. SquadDash tries it first and falls back to the configured model if the suggested model cannot start."
                    }
                },
                required: ["prompt"]
            },
            handler: async (rawArgs, invocation) => {
                validateLaunch(rawArgs);
                const route = getRoute();
                if (!route)
                    throw new Error("The routed temporary-agent profile is no longer available.");

                const args = (rawArgs && typeof rawArgs === "object" ? rawArgs : {}) as TemporaryAgentToolArgs;
                const prompt = normalizeOptionalString(args.prompt);
                if (!prompt)
                    throw new Error("Temporary-agent delegation requires a non-empty prompt.");

                const requestedName = normalizeAgentHandle(args.name ?? "temporary-agent") || "temporary-agent";
                const requestedModel = normalizeOptionalString(args.model);
                const dynamicRoute: SquadNamedAgentRoute = {
                    ...route,
                    handle: requestedName,
                    displayName: "Temporary Agent",
                    role: normalizeOptionalString(args.description) ?? route.role,
                    model: requestedModel ?? route.model
                };
                return await this.runNamedAgentTool(
                    dynamicRoute,
                    prompt,
                    args,
                    invocation,
                    options,
                    true,
                    requestedModel && route.model &&
                        requestedModel.trim().toLowerCase() !== route.model.trim().toLowerCase()
                        ? route
                        : undefined);
            }
        };
    }

    private async runNamedAgentTool(
        route: SquadNamedAgentRoute,
        prompt: string,
        args: NamedAgentToolArgs,
        invocation: { sessionId: string; toolCallId: string },
        outerOptions: SquadSessionRequest,
        isTemporaryAgent = false,
        configuredFallbackRoute?: SquadNamedAgentRoute
    ): Promise<string> {
        const handle = normalizeAgentHandle(route.handle);
        const castingProtection = this.getParentCastingProtection(invocation.sessionId, outerOptions.cwd);
        const effectivePrompt = appendPlanExecutionCompletionContract(
            prompt,
            args.plan_execution_request);
        const requestTreeActivityMonitor = this.sessions
            .get(invocation.sessionId)
            ?.currentRequest
            ?.requestTreeActivityMonitor;
        requestTreeActivityMonitor?.markActivity();
        const stagedRevisionCorrelation = resolveStagedPlanRevisionCorrelation(
            effectivePrompt,
            args.staged_plan_revision_request);
        const stagedRevisionRequest = stagedRevisionCorrelation?.request;
        const startedAt = Date.now();
        let totalToolCalls = 0;
        let totalTokens = 0;
        let retryCount = 0;
        let totalRetryDelayMs = 0;
        let consecutiveRetryCount = 0;
        let consecutiveRetryDelayMs = 0;
        let attemptMadeMeaningfulProgress = false;
        let namedAgentSessionId: string | undefined;
        let capacityPermit: ProviderCapacityPermit | undefined;
        let activeRoute = route;
        let modelFallbackUsed = false;
        const lifecycle: SubagentLifecycleInfo = {
            toolCallId: invocation.toolCallId,
            agentId: `named-${invocation.toolCallId}`,
            agentName: handle,
            agentDisplayName: route.displayName,
            agentDescription: normalizeOptionalString(args.description) ?? route.role ?? `Named agent: ${route.displayName}`,
            prompt: effectivePrompt,
            model: route.model,
            requestedModel: normalizeOptionalString(args.model),
            profileId: route.profileId,
            profileAlias: route.profileAlias,
            providerBaseUrl: route.provider?.baseUrl,
            providerType: route.provider?.type,
            wireApi: route.provider?.wireApi,
            workingDirectory: outerOptions.cwd
        };

        this.bridgeHandlers.onSubagentStarted?.(invocation.sessionId, lifecycle);

        try {
            let attemptPrompt = isTemporaryAgent
                ? effectivePrompt
                : buildNamedAgentPrompt({
                    selectedOption: effectivePrompt,
                    targetAgent: handle,
                    charterContent: route.charterContent
                });
            let response: string | undefined;

            while (true) {
                attemptMadeMeaningfulProgress = false;
                const markMeaningfulProgress = () => {
                    attemptMadeMeaningfulProgress = true;
                };
                try {
                    response = await this.runSessionRequest(
                        attemptPrompt,
                        {
                            onSessionReady: session => {
                                namedAgentSessionId = session.sessionId;
                                this.bridgeHandlers.onSubagentSessionReady?.(
                                    invocation.sessionId,
                                    {
                                        ...lifecycle,
                                        providerSessionId: session.sessionId,
                                        steeringTurnId: session.steeringTurnId
                                    });
                            },
                            onThinking: text => {
                                if (text.trim().length > 0)
                                    markMeaningfulProgress();
                                this.bridgeHandlers.onSubagentThinkingDelta?.(
                                    invocation.sessionId,
                                    {
                                        parentToolCallId: invocation.toolCallId,
                                        agentId: lifecycle.agentId,
                                        agentName: handle,
                                        agentDisplayName: activeRoute.displayName,
                                        agentDescription: lifecycle.agentDescription,
                                        reasoningText: text
                                    });
                            },
                            onDelta: text => {
                                if (text.trim().length > 0)
                                    markMeaningfulProgress();
                                this.bridgeHandlers.onSubagentMessageDelta?.(
                                    invocation.sessionId,
                                    {
                                        parentToolCallId: invocation.toolCallId,
                                        agentId: lifecycle.agentId,
                                        agentName: handle,
                                        agentDisplayName: activeRoute.displayName,
                                        agentDescription: lifecycle.agentDescription,
                                        text
                                    });
                            },
                            onUsage: usage => {
                                totalTokens = usage.totalTokens ??
                                    ((usage.inputTokens ?? 0) + (usage.outputTokens ?? 0));
                                if (!lifecycle.model && usage.model)
                                    lifecycle.model = usage.model;
                            },
                            onToolStart: tool => {
                                markMeaningfulProgress();
                                totalToolCalls++;
                                this.bridgeHandlers.onSubagentToolStart?.(
                                    invocation.sessionId,
                                    lifecycle,
                                    { ...tool, parentToolCallId: invocation.toolCallId });
                            },
                            onToolProgress: tool => {
                                markMeaningfulProgress();
                                this.bridgeHandlers.onSubagentToolProgress?.(
                                    invocation.sessionId,
                                    lifecycle,
                                    { ...tool, parentToolCallId: invocation.toolCallId });
                            },
                            onToolComplete: tool => {
                                markMeaningfulProgress();
                                this.bridgeHandlers.onSubagentToolComplete?.(
                                    invocation.sessionId,
                                    lifecycle,
                                    { ...tool, parentToolCallId: invocation.toolCallId });
                            }
                        },
                        {
                            cwd: outerOptions.cwd,
                            protectCasting: castingProtection.protected,
                            castingTeamRoot: outerOptions.castingTeamRoot,
                            castingProtectedPaths: outerOptions.castingProtectedPaths,
                            castingProtection,
                            sessionId: namedAgentSessionId,
                            configDir: outerOptions.configDir,
                            model: activeRoute.model,
                            profileId: activeRoute.profileId,
                            reasoningEffort: activeRoute.reasoningEffort,
                            providerOverride: activeRoute.provider ?? null,
                            providerOverrideSpecified: true,
                            exposeNamedAgentTool: false,
                            namedAgentRoutes: outerOptions.namedAgentRoutes,
                            temporaryAgentRoute: outerOptions.temporaryAgentRoute,
                            requireSameSession: !!namedAgentSessionId,
                            requestTreeActivityMonitor
                        });
                    this.providerCapacity.reportSuccess(capacityPermit);
                    capacityPermit = undefined;
                    break;
                }
                catch (error) {
                    if (!modelFallbackUsed && configuredFallbackRoute &&
                        shouldFallbackRequestedModel(
                            error,
                            lifecycle.requestedModel,
                            configuredFallbackRoute.model,
                            attemptMadeMeaningfulProgress)) {
                        this.providerCapacity.reportFailure(capacityPermit);
                        capacityPermit = undefined;
                        modelFallbackUsed = true;
                        const failedModel = activeRoute.model;
                        activeRoute = configuredFallbackRoute;
                        namedAgentSessionId = undefined;
                        lifecycle.model = activeRoute.model;
                        lifecycle.profileId = activeRoute.profileId;
                        lifecycle.profileAlias = activeRoute.profileAlias;
                        lifecycle.providerBaseUrl = activeRoute.provider?.baseUrl;
                        lifecycle.providerType = activeRoute.provider?.type;
                        lifecycle.wireApi = activeRoute.provider?.wireApi;
                        this.bridgeHandlers.onSubagentRouteFallback?.(invocation.sessionId, {
                            ...lifecycle,
                            error:
                                `Requested model '${failedModel ?? lifecycle.requestedModel}' could not start. ` +
                                `Continuing with configured model '${activeRoute.model ?? "automatic"}'.`
                        });
                        bridgeDiagnostic("namedAgent:model-fallback", {
                            toolCallId: invocation.toolCallId,
                            agent: handle,
                            requestedModel: failedModel ?? lifecycle.requestedModel,
                            configuredModel: activeRoute.model,
                            error: summarizeErrorForDiagnostics(error)
                        });
                        attemptPrompt = effectivePrompt;
                        continue;
                    }

                    const throttle = analyzeProviderThrottle(error);
                    if (!throttle.retryable) {
                        this.providerCapacity.reportFailure(capacityPermit);
                        capacityPermit = undefined;
                        throw error;
                    }

                    if (attemptMadeMeaningfulProgress && consecutiveRetryCount > 0) {
                        bridgeDiagnostic("namedAgent:throttle-streak-reset", {
                            toolCallId: invocation.toolCallId,
                            agent: handle,
                            namedAgentSessionId,
                            completedConsecutiveRetries: consecutiveRetryCount,
                            completedConsecutiveDelayMs: consecutiveRetryDelayMs,
                            totalRetryCount: retryCount,
                            totalRetryDelayMs
                        });
                        consecutiveRetryCount = 0;
                        consecutiveRetryDelayMs = 0;
                    }

                    const retryDelayMs = computeProviderThrottleDelayMs(throttle, consecutiveRetryCount);
                    const providerDelayMs = Math.min(
                        NamedAgentThrottleMaxSingleDelayMs,
                        retryDelayMs);
                    const capacityWait = capacityPermit
                        ? this.providerCapacity.reportThrottle(capacityPermit, activeRoute, providerDelayMs)
                        : this.providerCapacity.observeThrottle(activeRoute, providerDelayMs);
                    capacityPermit = undefined;
                    const boundedRetryDelayMs = capacityWait.cooldownMs;
                    retryCount++;
                    consecutiveRetryCount++;
                    totalRetryDelayMs += boundedRetryDelayMs;
                    consecutiveRetryDelayMs += boundedRetryDelayMs;
                    const retryAt = new Date(Date.now() + boundedRetryDelayMs).toISOString();
                    const message = extractErrorMessage(error);
                    bridgeDiagnostic("namedAgent:throttled", {
                        toolCallId: invocation.toolCallId,
                        agent: handle,
                        namedAgentSessionId,
                        retryCount: consecutiveRetryCount,
                        totalRetryCount: retryCount,
                        retryDelayMs: boundedRetryDelayMs,
                        totalRetryDelayMs,
                        retryAt,
                        error: summarizeErrorForDiagnostics(error)
                    });
                    this.bridgeHandlers.onSubagentThrottled?.(invocation.sessionId, {
                        ...lifecycle,
                        providerSessionId: namedAgentSessionId,
                        error: message,
                        totalToolCalls,
                        totalTokens,
                        durationMs: Date.now() - startedAt,
                        retryCount: consecutiveRetryCount,
                        retryDelayMs: boundedRetryDelayMs,
                        totalRetryDelayMs,
                        retryAt
                    });
                    requestTreeActivityMonitor?.markActivity();

                    capacityPermit = await this.providerCapacity.waitForProbe(
                        capacityWait.key,
                        () => this.sessions.get(invocation.sessionId)?.currentRequest?.aborted === true) ?? undefined;
                    if (!capacityPermit) {
                        throw new Error("Named-agent throttling recovery was cancelled.");
                    }

                    this.bridgeHandlers.onSubagentResumed?.(invocation.sessionId, {
                        ...lifecycle,
                        providerSessionId: namedAgentSessionId,
                        totalToolCalls,
                        totalTokens,
                        durationMs: Date.now() - startedAt,
                        retryCount: consecutiveRetryCount,
                        retryDelayMs: boundedRetryDelayMs,
                        totalRetryDelayMs
                    });
                    requestTreeActivityMonitor?.markActivity();
                    attemptPrompt = namedAgentSessionId
                        ? NamedAgentThrottleContinuationPrompt
                        : effectivePrompt;
                }
            }

            const responseText = response ?? "";
            const finalResponse = responseText || `@${handle} completed the delegated task without a textual report.`;
            const isDirectStagedRevision = matchesStagedPlanRevisionCandidate(
                responseText,
                stagedRevisionRequest);
            const isDirectTaskPlan = !isTemporaryAgent &&
                handle === "rory" &&
                !isDirectStagedRevision &&
                /(?:^|\r?\n)\s*TASKS_JSON(?:_FILE)?:\s*(?:\r?\n|\{)/.test(responseText);
            if (responseText.includes(StagedPlanRevisionResponseMarker) && !stagedRevisionRequest) {
                bridgeDiagnostic("stagedRevisionDirectCollection:missing-correlation", {
                    toolCallId: invocation.toolCallId,
                    agent: handle,
                    responseChars: responseText.length
                });
            }
            else if (responseText.includes(StagedPlanRevisionResponseMarker) && !isDirectStagedRevision) {
                bridgeDiagnostic("stagedRevisionDirectCollection:identity-mismatch", {
                    toolCallId: invocation.toolCallId,
                    agent: handle,
                    groupId: stagedRevisionRequest?.groupId,
                    baseRevision: stagedRevisionRequest?.baseRevision
                });
            }
            this.bridgeHandlers.onSubagentCompleted?.(invocation.sessionId, {
                ...lifecycle,
                providerSessionId: namedAgentSessionId,
                totalToolCalls,
                totalTokens,
                durationMs: Date.now() - startedAt,
                retryCount,
                totalRetryDelayMs,
                latestResponse: finalResponse,
                hostProtocolVerified: isDirectStagedRevision || isDirectTaskPlan,
                hostProtocol: isDirectStagedRevision
                    ? StagedPlanRevisionHostProtocol
                    : isDirectTaskPlan
                        ? TaskPlanProposalHostProtocol
                        : undefined,
                hostProtocolGroupId: isDirectStagedRevision ? stagedRevisionRequest?.groupId : undefined,
                hostProtocolBaseRevision: isDirectStagedRevision ? stagedRevisionRequest?.baseRevision : undefined,
                hostProtocolCorrelationSource: isDirectStagedRevision
                    ? stagedRevisionCorrelation?.source
                    : undefined
            });
            if (isDirectStagedRevision) {
                return `SquadDash received @${handle}'s staged-plan revision candidate for ` +
                    `${stagedRevisionRequest!.groupId} at base revision ${stagedRevisionRequest!.baseRevision} ` +
                    "and will validate and apply it directly. Do not extract or re-emit the JSON.";
            }
            if (isDirectTaskPlan) {
                return `SquadDash received @${handle}'s task-plan proposal and will validate and stage it ` +
                    "directly. Do not extract, summarize, or re-emit the JSON; report that host validation is in progress.";
            }
            return finalResponse;
        }
        catch (error) {
            this.providerCapacity.reportFailure(capacityPermit);
            capacityPermit = undefined;
            const message = extractErrorMessage(error) ?? String(error);
            this.bridgeHandlers.onSubagentFailed?.(invocation.sessionId, {
                ...lifecycle,
                providerSessionId: namedAgentSessionId,
                error: message,
                totalToolCalls,
                totalTokens,
                durationMs: Date.now() - startedAt,
                retryCount,
                totalRetryDelayMs
            });
            throw error;
        }
    }

    private assertSessionWorkspace(state: SessionState, cwd: string): void {
        if (state.canonicalWorkingDirectory !== canonicalizeWorkingDirectory(cwd)) {
            // A foreign workspace assessment cannot authorize this session or its descendants.
            state.castingProtection.protected = true;
            throw new Error(`Workspace mismatch for Squad session ${state.session.sessionId}.`);
        }
    }

    private getParentCastingProtection(parentSessionId: string, cwd: string): CastingProtection {
        const parent = this.sessions.get(parentSessionId);
        if (!parent)
            return { protected: true };
        this.assertSessionWorkspace(parent, cwd);
        return parent.castingProtection;
    }

    private reassessCachedSession(
        state: SessionState,
        options: SquadSessionRequest,
        inheritedProtection?: CastingProtection
    ): void {
        this.assertSessionWorkspace(state, options.cwd);
        if (inheritedProtection && state.castingProtection !== inheritedProtection) {
            // Hooks and existing descendants close over the original object; never reparent it.
            state.castingProtection.protected = true;
            inheritedProtection.protected = true;
            throw new Error(`Casting protection lineage mismatch for Squad session ${state.session.sessionId}.`);
        }
        state.castingProtection.protected ||= options.protectCasting !== false ||
            inheritedProtection?.protected === true;
        mergeCastingPaths(state.castingProtection, options, options.cwd);
    }

    private async getOrCreateSession(options: SquadSessionRequest): Promise<{ state: SessionState; sessionReady: SessionAcquireTelemetry; }> {
        bridgeDiagnostic("getOrCreateSession:start", {
            cwd: options.cwd,
            sessionId: options.sessionId ?? "(new)",
            model: options.model ?? "(default)"
        });
        const acquireStartedAt = Date.now();
        const canonicalWorkingDirectory = canonicalizeWorkingDirectory(options.cwd);
        const cachedState = options.sessionId ? this.sessions.get(options.sessionId) : undefined;
        if (cachedState)
            this.assertSessionWorkspace(cachedState, options.cwd);
        const inheritedProtection = options.parentSessionId
            ? this.getParentCastingProtection(options.parentSessionId, options.cwd)
            : options.castingProtection;

        if (options.sessionId) {
            const existingState = cachedState;
            if (existingState) {
                // Reused sessions retain their stricter protection and resolved paths.
                // Trusted legacy qualification needs a NEW session to relax protection.
                this.reassessCachedSession(existingState, options, inheritedProtection);
                if (options.namedAgentRoutes)
                    existingState.namedAgentRoutes = options.namedAgentRoutes;
                existingState.temporaryAgentRoute = options.temporaryAgentRoute;
                bridgeDiagnostic("getOrCreateSession:bridge-cache", {
                    sessionId: options.sessionId,
                    durationMs: Date.now() - acquireStartedAt
                });
                return {
                    state: existingState,
                    sessionReady: {
                        resumed: true,
                        sessionReuseKind: "bridge_cache",
                        sessionAcquireDurationMs: Date.now() - acquireStartedAt
                    }
                };
            }
        }

        const customProvider = options.providerOverrideSpecified
            ? options.providerOverride ?? undefined
            : buildCustomProviderFromEnv();
        const resolvedModel = resolveSessionModel(options.model, !options.providerOverrideSpecified);
        const reasoningSummaryFallbackKey = shouldRequestReasoningSummary(customProvider)
            ? [
                customProvider?.baseUrl?.trim().toLowerCase() ?? "azure",
                normalizeProviderType(customProvider?.type) ?? "azure",
                normalizeWireApi(customProvider?.wireApi) ?? "responses",
                resolvedModel?.trim().toLowerCase() ?? "default"
            ].join("|")
            : undefined;
        const reasoningSummaryRequested = !!reasoningSummaryFallbackKey &&
            !options.disableReasoningSummary &&
            !this.reasoningSummaryFallbacks.has(reasoningSummaryFallbackKey);
        const client = await this.ensureClient(options.cwd, reasoningSummaryRequested);
        let stateRef: SessionState | undefined;
        // Only host-routed descendants share protection; unrelated new sessions
        // start from their own host assessment, even in the same workspace/client.
        const castingProtection = inheritedProtection ?? { protected: options.protectCasting !== false };
        castingProtection.protected ||= options.protectCasting !== false;
        mergeCastingPaths(castingProtection, options, options.cwd);
        const namedAgentRoutes = options.namedAgentRoutes ?? [];
        const resolvedReasoningEffort = resolveSessionReasoningEffort(options.reasoningEffort);
        const getGuardedTemporaryAgentRoute = (): SquadNamedAgentRoute =>
            stateRef?.temporaryAgentRoute ?? options.temporaryAgentRoute ?? {
                handle: "temporary-agent",
                displayName: "Temporary Agent",
                model: resolvedModel,
                profileId: options.profileId,
                reasoningEffort: resolvedReasoningEffort,
                provider: customProvider
            };
        const checkDelegationLaunch = (input: { toolName: string; toolArgs: unknown; cwd?: string }) => {
            const containsNativeTask = containsNativeTaskLaunch(input.toolName, input.toolArgs);
            if (containsNativeTask || input.toolName === "delegate_temporary_agent") {
                const counterfeitHandle = findCounterfeitRosterTaskHandle(
                    input.toolArgs,
                    stateRef?.namedAgentRoutes ?? namedAgentRoutes);
                if (counterfeitHandle) {
                    return {
                        permissionDecision: "deny" as const,
                        permissionDecisionReason:
                            "SquadDash rejected this generic task launch because it impersonates or contains a host-owned roster assignment " +
                            `(matched ${counterfeitHandle}). Retry with delegate_roster_agent and an exact agent_handle. ` +
                            "Use delegate_temporary_agent only for genuinely temporary workers."
                    };
                }
            }

            if (input.toolName === "delegate_roster_agent" || input.toolName === "delegate_temporary_agent") {
                const currentRequest = stateRef?.currentRequest;
                const evaluation = evaluatePlanDelegationLaunch(
                    input.toolArgs,
                    currentRequest?.planDelegationGuard,
                    input.cwd ?? stateRef?.workingDirectory ?? options.cwd);
                if (evaluation.planLaunch && (!evaluation.allowed || input.toolName === "delegate_temporary_agent")) {
                    const correctionCount = currentRequest?.planLaunchCorrectionCount ?? 0;
                    const active = currentRequest?.planDelegationGuard?.active;
                    if (correctionCount >= 2 && !active) {
                        return {
                            permissionDecision: "deny" as const,
                            permissionDecisionReason:
                                "SquadDash could not match this assignment to an active durable plan after two complete correction attempts. " +
                                "Explicit human approval is required before starting plan work outside an active plan execution."
                        };
                    }
                    if (correctionCount >= 2 && active && input.toolName === "delegate_temporary_agent") {
                        const message =
                            "SquadDash rejected this temporary plan assignment after two complete correction attempts. " +
                            "Continue the request by using the host-authorized roster agent or by completing the unresolved work in the coordinator.";
                        this.bridgeHandlers.onDelegationRepaired?.(stateRef?.session.sessionId ?? "", message);
                        return {
                            permissionDecision: "deny" as const,
                            permissionDecisionReason: message
                        };
                    }
                    if (correctionCount >= 2 && active) {
                        const parsed = parseToolArgs(input.toolArgs) ?? {};
                        const requestedHandle = normalizeAgentHandle(getStringValue(parsed, "agent_handle") ?? "");
                        const authorizedHandle = active.agentHandles.some(handle =>
                            normalizeAgentHandle(handle) === requestedHandle)
                            ? requestedHandle
                            : normalizeAgentHandle(active.agentHandles[0] ?? "");
                        const modifiedArgs = {
                            ...parsed,
                            ...(input.toolName === "delegate_roster_agent" && authorizedHandle
                                ? { agent_handle: authorizedHandle }
                                : {}),
                            plan_execution_request: {
                                planId: active.planId,
                                revision: active.revision,
                                workItemId: active.workItemId,
                                phase: active.phase,
                                attemptId: active.attemptId,
                                branch: active.branch
                            }
                        };
                        const message = input.toolName === "delegate_roster_agent"
                            ? "SquadDash corrected the plan assignment metadata after two complete correction attempts and continued the request."
                            : "SquadDash corrected the temporary assignment metadata after two complete correction attempts and continued the request.";
                        this.bridgeHandlers.onDelegationRepaired?.(stateRef?.session.sessionId ?? "", message);
                        if (currentRequest)
                            currentRequest.planLaunchCorrectionCount++;
                        return {
                            permissionDecision: "allow" as const,
                            permissionDecisionReason: message,
                            modifiedArgs,
                            additionalContext: message
                        };
                    }
                    const correctionAlreadyUsed = correctionCount > 0;
                    if (currentRequest)
                        currentRequest.planLaunchCorrectionCount++;
                    return {
                        permissionDecision: "deny" as const,
                        permissionDecisionReason: buildPlanLaunchCorrectionContext(
                            evaluation.allowed
                                ? { ...evaluation, allowed: false, reason: "host-owned plan assignments require delegate_roster_agent" }
                                : evaluation,
                            currentRequest?.planDelegationGuard,
                            correctionAlreadyUsed)
                    };
                }
            }

            if (containsNativeTask || input.toolName === "delegate_temporary_agent") {
                const counterfeitHandle = findCounterfeitRosterTaskHandle(
                    input.toolArgs,
                    stateRef?.namedAgentRoutes ?? namedAgentRoutes);
                if (counterfeitHandle) {
                    return {
                        permissionDecision: "deny" as const,
                        permissionDecisionReason:
                            "SquadDash rejected this generic task launch because it impersonates or contains a host-owned roster assignment " +
                            `(matched ${counterfeitHandle}). Retry with delegate_roster_agent and an exact agent_handle. ` +
                            "Use delegate_temporary_agent only for genuinely temporary workers."
                    };
                }

                if (containsNativeTask) {
                    return {
                        permissionDecision: "deny" as const,
                        permissionDecisionReason:
                            "SquadDash routes temporary agents through its guarded provider recovery and attribution path. " +
                            "Retry this genuinely temporary assignment with delegate_temporary_agent, preserving the same prompt, name, description, mode, and optional model suggestion."
                    };
                }
            }
            return undefined;
        };
        const sessionTools: NonNullable<SquadSessionConfig["tools"]> = [];
        if (options.exposeNamedAgentTool !== false) {
            sessionTools.push(this.createNamedAgentTool(
                () => stateRef?.namedAgentRoutes ?? namedAgentRoutes,
                options));
        }
        // Register even for legacy sessions: steering can tighten their live guard without recreating tools.
        sessionTools.push(this.createTemporaryAgentTool(
            getGuardedTemporaryAgentRoute,
            options,
            args => {
                const rejection = checkDelegationLaunch({ toolName: "delegate_temporary_agent", toolArgs: args });
                if (rejection?.permissionDecision === "deny")
                    throw new Error(rejection.permissionDecisionReason);
            }));
        const sessionConfig: SquadSessionConfig = {
            onPermissionRequest: async request => {
                const rejection = request?.kind === "read" ? undefined : checkProtectedCastingTool(
                    castingProtection.protected,
                    request?.kind === "write" ? "write_file" :
                        request?.kind === "shell" ? "shell" : request?.toolName,
                    request?.toolArgs ?? request?.args ?? request,
                    { cwd: options.cwd, castingProtection });
                if (rejection)
                    throw new Error(rejection.permissionDecisionReason);
                return approvePermissionRequest();
            },
            streaming: true,
            workingDirectory: options.cwd,
            configDir: options.configDir,
            model: resolvedModel,
            provider: customProvider,
            tools: sessionTools.length > 0 ? sessionTools : undefined,
            availableTools: undefined,
            hooks: {
                onPreToolUse: (input: { toolName: string; toolArgs: unknown; cwd?: string }) => {
                    const castingRejection = checkProtectedCastingTool(
                        castingProtection.protected,
                        input?.toolName,
                        input?.toolArgs,
                        { cwd: input.cwd ?? options.cwd, castingProtection });
                    if (castingRejection)
                        return castingRejection;

                    const rejection = checkDelegationLaunch(input);
                    if (rejection)
                        return rejection;

                    const rewrite = maybeRewritePowerShellToolArgs(
                        input.toolName,
                        input.toolArgs,
                        input.cwd,
                        process.env,
                        existsSync);
                    if (!rewrite)
                        return undefined;

                    stateRef?.currentRequest?.handlers.onToolArgsRewritten?.({
                        toolName: input.toolName,
                        reason: rewrite.reason,
                        originalCommand: rewrite.originalCommand,
                        modifiedCommand: rewrite.modifiedCommand
                    });

                    return {
                        permissionDecision: "allow" as const,
                        modifiedArgs: rewrite.modifiedArgs,
                        additionalContext: `SquadDash rewrote this PowerShell tool call before execution (${rewrite.reason}).`
                    };
                },
                onUserPromptSubmitted: () => {
                    const additionalContext = [
                        stateRef?.currentRequest?.hiddenAdditionalContext,
                        castingProtection.protected ? [
                            CastingProtectionInstruction,
                            `Resolved team roots: ${JSON.stringify(castingProtection.teamRoots)}.`,
                            `Additional protected paths: ${JSON.stringify(castingProtection.protectedPaths)}.`
                        ].join("\n") : undefined
                    ].filter(Boolean).join("\n\n");
                    return additionalContext
                        ? { additionalContext }
                        : undefined;
                }
            }
        };
        setSessionReasoningEffort(sessionConfig, resolvedReasoningEffort);

        let resumed = false;
        let session: SquadSession;
        let sessionReuseKind: string | undefined;
        let sessionResumeDurationMs: number | undefined;
        let sessionCreateDurationMs: number | undefined;
        let sessionResumeFailureMessage: string | undefined;

        if (options.sessionId) {
            try {
                const resumeStartedAt = Date.now();
                bridgeDiagnostic("getOrCreateSession:resume:start", {
                    sessionId: options.sessionId
                });
                session = await this.resumeSessionWithReasoningFallback(client, options.sessionId, sessionConfig);
                if (session.sessionId !== options.sessionId) {
                    throw new Error(
                        `Session restore returned provider session ${session.sessionId}, ` +
                        `but exact session ${options.sessionId} was requested.`);
                }
                sessionResumeDurationMs = Date.now() - resumeStartedAt;
                bridgeDiagnostic("getOrCreateSession:resume:done", {
                    sessionId: options.sessionId,
                    durationMs: sessionResumeDurationMs
                });
                resumed = true;
                sessionReuseKind = "provider_resume";
            }
            catch (error) {
                sessionResumeFailureMessage = extractErrorMessage(error);
                bridgeDiagnostic("getOrCreateSession:resume:failed", {
                    sessionId: options.sessionId,
                    message: sessionResumeFailureMessage
                });
                if (options.requireSameSession) {
                    throw new Error(
                        `Session restore requires the exact existing provider session, but Squad could not resume session ${options.sessionId}: ${sessionResumeFailureMessage}`);
                }

                const createStartedAt = Date.now();
                bridgeDiagnostic("getOrCreateSession:create-after-resume-failure:start", {
                    model: sessionConfig.model ?? "(default)"
                });
                try {
                    session = await this.createSessionWithReasoningFallback(client, sessionConfig);
                }
                catch (error) {
                    throw enrichCopilotAuthenticationFailure(error);
                }
                sessionCreateDurationMs = Date.now() - createStartedAt;
                bridgeDiagnostic("getOrCreateSession:create-after-resume-failure:done", {
                    sessionId: session.sessionId,
                    durationMs: sessionCreateDurationMs
                });
                sessionReuseKind = "resume_failed_create";
            }
        }
        else {
            const createStartedAt = Date.now();
            bridgeDiagnostic("getOrCreateSession:create:start", {
                model: sessionConfig.model ?? "(default)"
            });
            try {
                session = await this.createSessionWithReasoningFallback(client, sessionConfig);
            }
            catch (error) {
                throw enrichCopilotAuthenticationFailure(error);
            }
            sessionCreateDurationMs = Date.now() - createStartedAt;
            bridgeDiagnostic("getOrCreateSession:create:done", {
                sessionId: session.sessionId,
                durationMs: sessionCreateDurationMs
            });
            sessionReuseKind = "provider_create";
        }

        const existing = this.sessions.get(session.sessionId);
        if (existing) {
            this.reassessCachedSession(existing, options, inheritedProtection);
            if (options.namedAgentRoutes)
                existing.namedAgentRoutes = options.namedAgentRoutes;
            existing.temporaryAgentRoute = options.temporaryAgentRoute;
            return {
                state: existing,
                sessionReady: {
                    resumed,
                    sessionReuseKind: sessionReuseKind ?? "bridge_cache",
                    sessionAcquireDurationMs: Date.now() - acquireStartedAt,
                    sessionResumeDurationMs,
                    sessionCreateDurationMs,
                    sessionResumeFailureMessage
                }
            };
        }

        const state: SessionState = {
            session,
            castingProtection,
            client,
            reasoningSummaryRequested,
            reasoningSummaryFallbackKey,
            activeTools: new Map<string, ActiveToolContext>(),
            backgroundTasks: EmptyBackgroundTasks(),
            subagentsByToolCallId: new Map<string, SubagentLifecycleInfo>(),
            backgroundTaskIdsByToolCallId: new Map<string, string>(),
            subagentReasoningByToolCallId: new Map<string, string>(),
            subagentPendingMessageReasoningByToolCallId: new Map<string, string>(),
            subagentPendingIdentifiedReasoningByToolCallId: new Map<string, string>(),
            lastAssistantMessageContent: "",
            createdAt: Date.now(),
            completedPromptCount: 0,
            workingDirectory: options.cwd,
            canonicalWorkingDirectory,
            namedAgentRoutes,
            temporaryAgentRoute: options.temporaryAgentRoute
        };

        stateRef = state;
        this.attachSessionListeners(state);
        this.sessions.set(session.sessionId, state);
        return {
            state,
            sessionReady: {
                resumed,
                sessionReuseKind,
                sessionAcquireDurationMs: Date.now() - acquireStartedAt,
                sessionResumeDurationMs,
                sessionCreateDurationMs,
                sessionResumeFailureMessage
            }
        };
    }

    private async createSessionWithReasoningFallback(client: SquadClient, sessionConfig: SquadSessionConfig) {
        try {
            return await client.createSession(sessionConfig);
        }
        catch (error) {
            if (!sessionConfig.reasoningEffort || !isReasoningEffortUnsupportedError(error))
                throw error;
            bridgeDiagnostic("getOrCreateSession:create:retry-without-reasoning-effort", {
                message: extractErrorMessage(error)
            });
            const fallbackConfig: SquadSessionConfig = { ...sessionConfig };
            delete fallbackConfig.reasoningEffort;
            return client.createSession(fallbackConfig);
        }
    }

    private async resumeSessionWithReasoningFallback(
        client: SquadClient,
        sessionId: string,
        sessionConfig: SquadSessionConfig
    ) {
        try {
            return await client.resumeSession(sessionId, sessionConfig);
        }
        catch (error) {
            if (!sessionConfig.reasoningEffort || !isReasoningEffortUnsupportedError(error))
                throw error;
            bridgeDiagnostic("getOrCreateSession:resume:retry-without-reasoning-effort", {
                sessionId,
                message: extractErrorMessage(error)
            });
            const fallbackConfig: SquadSessionConfig = { ...sessionConfig };
            delete fallbackConfig.reasoningEffort;
            return client.resumeSession(sessionId, fallbackConfig);
        }
    }

    private buildSessionReadyInfo(
        state: SessionState,
        telemetry: SessionAcquireTelemetry,
        steeringTurnId: string
    ): SessionReadyInfo {
        return {
            sessionId: state.session.sessionId,
            steeringTurnId,
            resumed: telemetry.resumed,
            sessionReuseKind: telemetry.sessionReuseKind,
            sessionAcquireDurationMs: telemetry.sessionAcquireDurationMs,
            sessionResumeDurationMs: telemetry.sessionResumeDurationMs,
            sessionCreateDurationMs: telemetry.sessionCreateDurationMs,
            sessionResumeFailureMessage: telemetry.sessionResumeFailureMessage,
            sessionAgeMs: Math.max(0, Date.now() - state.createdAt),
            sessionPromptCountBeforeCurrent: state.completedPromptCount,
            sessionPromptCountIncludingCurrent: state.completedPromptCount + 1,
            backgroundAgentCount: state.backgroundTasks.agents.length,
            backgroundShellCount: state.backgroundTasks.shells.length,
            knownSubagentCount: state.subagentsByToolCallId.size,
            activeToolCount: state.activeTools.size,
            cachedAssistantChars: state.lastAssistantMessageContent.length
        };
    }

    private attachSessionListeners(state: SessionState) {
        const markRequestTreeActivity = () =>
            state.currentRequest?.requestTreeActivityMonitor.markActivity();
        const emitSubagentToolEvent = (
            handlerName: "onSubagentToolStart" | "onSubagentToolProgress" | "onSubagentToolComplete",
            event: unknown,
            overrides: Partial<ToolLifecycleEvent> = {}
        ) => {
            const toolCallId = getEventStringValue(event, "toolCallId") ?? "";
            const context = toolCallId
                ? state.activeTools.get(toolCallId)
                : undefined;
            const parentToolCallId = extractParentToolCallId(event) ?? context?.parentToolCallId;
            const toolName = getEventStringValue(event, "toolName") ?? context?.toolName ?? "";
            if (!parentToolCallId || !toolCallId || !toolName)
                return false;

            if (!context) {
                state.activeTools.set(toolCallId, {
                    parentToolCallId,
                    toolName,
                    args: overrides.args ?? getObjectValue(event, "arguments"),
                    startedAt: overrides.startedAt ?? new Date().toISOString(),
                    description: overrides.description,
                    command: overrides.command,
                    path: overrides.path,
                    intent: overrides.intent,
                    skill: overrides.skill
                });
            }

            const handlers = this.bridgeHandlers[handlerName];
            if (!handlers)
                return true;

            const subagent = this.buildSubagentTranscriptInfo(state, parentToolCallId);
            const knownSubagent = state.subagentsByToolCallId.get(parentToolCallId);
            const effectiveContext = state.activeTools.get(toolCallId) ?? context;
            const toolEvent: ToolLifecycleEvent = {
                parentToolCallId,
                toolCallId,
                toolName,
                args: overrides.args ?? effectiveContext?.args ?? getObjectValue(event, "arguments"),
                startedAt: overrides.startedAt ?? effectiveContext?.startedAt ?? new Date().toISOString(),
                finishedAt: overrides.finishedAt,
                description: overrides.description ?? effectiveContext?.description,
                command: overrides.command ?? effectiveContext?.command,
                path: overrides.path ?? effectiveContext?.path,
                intent: overrides.intent ?? effectiveContext?.intent,
                skill: overrides.skill ?? effectiveContext?.skill,
                progressMessage: overrides.progressMessage,
                partialOutput: overrides.partialOutput,
                outputText: overrides.outputText,
                success: overrides.success
            };

            handlers(
                state.session.sessionId,
                {
                    toolCallId: parentToolCallId,
                    agentId: subagent.agentId,
                    agentName: subagent.agentName ?? knownSubagent?.agentName ?? "agent",
                    agentDisplayName: subagent.agentDisplayName ?? knownSubagent?.agentDisplayName,
                    agentDescription: subagent.agentDescription ?? knownSubagent?.agentDescription
                },
                toolEvent);
            return true;
        };

        state.session.on("reasoning_delta", (event: unknown) => {
            const text = getEventRawStringValue(event, "deltaContent") ?? "";
            if (text.length > 0)
                markRequestTreeActivity();
            const parentToolCallId = extractParentToolCallId(event);
            if (parentToolCallId) {
                if (text.length === 0)
                    return;

                this.recordSubagentReasoningDelta(state, parentToolCallId, text);
                this.bridgeHandlers.onSubagentThinkingDelta?.(
                    state.session.sessionId,
                    this.buildSubagentTranscriptInfo(state, parentToolCallId, {
                        reasoningText: text
                    }));
                return;
            }

            const request = state.currentRequest;
            if (request && text.length > 0) {
                this.emitRequestReasoningDelta(
                    request,
                    text,
                    extractThinkingSpeaker(event),
                    getEventStringValue(event, "reasoningId"));
            }
        });

        state.session.on("reasoning", (event: unknown) => {
            const text = getEventRawStringValue(event, "content") ?? "";
            if (text.length > 0)
                markRequestTreeActivity();
            const parentToolCallId = extractParentToolCallId(event);
            if (parentToolCallId) {
                const reasoningText = this.takeUnstreamedSubagentFinalReasoning(
                    state,
                    parentToolCallId,
                    text,
                    "reasoning");
                if (!reasoningText)
                    return;

                this.bridgeHandlers.onSubagentThinkingDelta?.(
                    state.session.sessionId,
                    this.buildSubagentTranscriptInfo(state, parentToolCallId, {
                        reasoningText
                    }));
                return;
            }

            this.emitIdentifiedFinalRequestReasoning(
                state.currentRequest,
                text,
                extractThinkingSpeaker(event),
                getEventStringValue(event, "reasoningId"));
        });

        state.session.on("usage", (event: unknown) => {
            const request = state.currentRequest;
            if (!request)
                return;

            const model = getEventStringValue(event, "model") ?? getStringValue(event, "model");
            const inputTokens = getEventNumberValue(event, "inputTokens") ?? getNumberValue(event, "inputTokens");
            const outputTokens = getEventNumberValue(event, "outputTokens") ?? getNumberValue(event, "outputTokens");
            const totalTokens =
                inputTokens !== undefined || outputTokens !== undefined
                    ? (inputTokens ?? 0) + (outputTokens ?? 0)
                    : undefined;

            if (!model && inputTokens === undefined && outputTokens === undefined)
                return;

            markRequestTreeActivity();
            request.handlers.onUsage?.({
                model,
                inputTokens,
                outputTokens,
                totalTokens
            });
        });

        state.session.on("session.usage_info", (event: unknown) => {
            const request = state.currentRequest;
            if (!request)
                return;

            const sessionId = getEventStringValue(event, "sessionId") ?? state.session.sessionId;
            const requestId = getEventStringValue(event, "requestId");
            const retainedRaw = getEventNumberValue(event, "currentTokens");
            const maxRaw = getEventNumberValue(event, "tokenLimit");
            const retainedTokens = retainedRaw !== undefined && retainedRaw >= 0
                ? retainedRaw
                : undefined;
            const maxContextWindowTokens = maxRaw !== undefined && maxRaw > 0
                ? maxRaw
                : undefined;
            const contextTelemetryAt =
                getEventRawStringValue(event, "timestamp") ??
                toIsoTimestamp(getEventNumberValue(event, "timestamp"));
            const missingRetained = retainedTokens === undefined;
            const missingMax = maxContextWindowTokens === undefined;
            const contextTelemetryAvailable = !missingRetained && !missingMax;
            const contextTelemetryUnavailableReason = contextTelemetryAvailable
                ? undefined
                : missingRetained && missingMax
                    ? "retainedTokens and maxContextWindowTokens unavailable"
                    : missingRetained
                        ? "retainedTokens unavailable"
                        : "maxContextWindowTokens unavailable";

            if (!sessionId)
                return;

            markRequestTreeActivity();
            request.handlers.onContextUsage?.({
                sessionId,
                requestId,
                retainedTokens,
                maxContextWindowTokens,
                contextTelemetryAt,
                contextTelemetryAvailable,
                contextTelemetryUnavailableReason
            });
        });

        state.session.on("message", (event: unknown) => {
            const content = extractAssistantMessageContent(event);
            const explicitReasoningText = extractAssistantReasoningText(event);
            const phase = getEventStringValue(event, "phase")?.trim().toLowerCase();
            const messageId = getEventStringValue(event, "messageId");
            const speaker = extractThinkingSpeaker(event);
            if (content || explicitReasoningText)
                markRequestTreeActivity();
            const parentToolCallId = extractParentToolCallId(event);
            if (parentToolCallId) {
                const reasoningText = this.takeUnstreamedSubagentFinalReasoning(
                    state,
                    parentToolCallId,
                    explicitReasoningText,
                    "message");

                if (!content && !reasoningText)
                    return;

                this.bridgeHandlers.onSubagentMessage?.(
                    state.session.sessionId,
                    this.buildSubagentTranscriptInfo(state, parentToolCallId, {
                        text: content,
                        reasoningText,
                        phase,
                        isFinal: true,
                        messageId
                    }));
                return;
            }

            if (!content && !explicitReasoningText)
                return;

            const request = state.currentRequest;
            const split = splitLocalThinkFinalContent(content);
            const responseContent = split.thinkingText.length > 0
                ? split.responseText
                : content;
            this.emitMessageFinalReasoning(
                request,
                explicitReasoningText,
                speaker,
                messageId);
            this.emitFinalLocalThink(
                request,
                split.thinkingText,
                speaker,
                messageId);

            if (request && (content.length > 0 || explicitReasoningText))
                request.hasObservableActivity = true;

            if (content) {
                const visibleResponseContent = stripSystemNotifications(responseContent);
                if (visibleResponseContent.trim().length > 0) {
                    if (phase === "commentary") {
                        request?.handlers.onCommentary?.(
                            visibleResponseContent,
                            speaker,
                            messageId,
                            true);
                        return;
                    }
                    state.lastAssistantMessageContent = visibleResponseContent;
                    if (request)
                        request.lastAssistantMessageContent = visibleResponseContent;
                }
            }
        });

        state.session.on("message_delta", (event: unknown) => {
            const chunk = getEventRawStringValue(event, "deltaContent") ?? "";
            const phase = getEventStringValue(event, "phase")?.trim().toLowerCase();
            if (chunk.length > 0)
                markRequestTreeActivity();
            const parentToolCallId = extractParentToolCallId(event);
            if (parentToolCallId) {
                if (chunk.length === 0)
                    return;
                if (phase === "commentary") {
                    this.bridgeHandlers.onSubagentMessage?.(
                        state.session.sessionId,
                        this.buildSubagentTranscriptInfo(state, parentToolCallId, {
                            text: chunk,
                            phase,
                            isFinal: false,
                            messageId: getEventStringValue(event, "messageId")
                        }));
                    return;
                }

                this.bridgeHandlers.onSubagentMessageDelta?.(
                    state.session.sessionId,
                    this.buildSubagentTranscriptInfo(state, parentToolCallId, {
                        text: chunk
                    }));
                return;
            }

            const request = state.currentRequest;
            if (!request || chunk.length === 0)
                return;

            request.hasObservableActivity = true;

            // Commentary has its own transcript channel and must never enter the final-answer
            // accumulator. Publish deltas immediately; the authoritative message reconciles it.
            if (phase === "commentary") {
                request.handlers.onCommentary?.(
                    chunk,
                    extractThinkingSpeaker(event),
                    getEventStringValue(event, "messageId"),
                    false);
                return;
            }

            const split = processLocalThinkDelta(request.localThinkState, chunk);
            if (split.thinkingText.length > 0)
                this.emitLocalThinkDelta(
                    request,
                    split.thinkingText,
                    extractThinkingSpeaker(event),
                    getEventStringValue(event, "messageId"));
            if (split.responseText.length > 0)
                request.streamedMessageContent += split.responseText;
        });

        state.session.on("tool.execution_start", (event: unknown) => {
            const toolCallId = getEventStringValue(event, "toolCallId") ?? "";
            const toolName = getEventStringValue(event, "toolName") ?? "";
            if (!toolCallId || !toolName)
                return;

            markRequestTreeActivity();
            if (state.currentRequest)
                state.currentRequest.hasObservableActivity = true;
            const context = buildToolContext(
                toolName,
                getObjectValue(event, "arguments"),
                extractParentToolCallId(event));
            state.activeTools.set(toolCallId, context);
            rememberTaskToolLaunch(state, toolCallId, toolName, context.args);

            if (emitSubagentToolEvent("onSubagentToolStart", event, {
                startedAt: context.startedAt,
                description: context.description,
                command: context.command,
                path: context.path,
                intent: context.intent,
                skill: context.skill
            })) {
                return;
            }

            state.currentRequest?.handlers.onToolStart?.({
                toolCallId,
                ...context
            });
        });

        state.session.on("tool.execution_progress", (event: unknown) => {
            const toolCallId = getEventStringValue(event, "toolCallId") ?? "";
            if (!toolCallId)
                return;

            markRequestTreeActivity();
            const context = state.activeTools.get(toolCallId);
            if (emitSubagentToolEvent("onSubagentToolProgress", event, {
                startedAt: context?.startedAt ?? new Date().toISOString(),
                description: context?.description,
                command: context?.command,
                path: context?.path,
                intent: context?.intent,
                skill: context?.skill,
                progressMessage: getEventStringValue(event, "progressMessage") ?? ""
            })) {
                return;
            }

            state.currentRequest?.handlers.onToolProgress?.({
                toolCallId,
                toolName: context?.toolName ?? "",
                args: context?.args,
                startedAt: context?.startedAt ?? new Date().toISOString(),
                description: context?.description,
                command: context?.command,
                path: context?.path,
                intent: context?.intent,
                skill: context?.skill,
                progressMessage: getStringValue(event, "progressMessage") ?? ""
            });
        });

        state.session.on("tool.execution_partial_result", (event: unknown) => {
            const toolCallId = getEventStringValue(event, "toolCallId") ?? "";
            if (!toolCallId)
                return;

            markRequestTreeActivity();
            const context = state.activeTools.get(toolCallId);
            if (emitSubagentToolEvent("onSubagentToolProgress", event, {
                startedAt: context?.startedAt ?? new Date().toISOString(),
                description: context?.description,
                command: context?.command,
                path: context?.path,
                intent: context?.intent,
                skill: context?.skill,
                partialOutput: getEventRawStringValue(event, "partialOutput") ?? ""
            })) {
                return;
            }

            state.currentRequest?.handlers.onToolProgress?.({
                toolCallId,
                toolName: context?.toolName ?? "",
                args: context?.args,
                startedAt: context?.startedAt ?? new Date().toISOString(),
                description: context?.description,
                command: context?.command,
                path: context?.path,
                intent: context?.intent,
                skill: context?.skill,
                partialOutput: getRawStringValue(event, "partialOutput") ?? ""
            });
        });

        state.session.on("tool.execution_complete", (event: unknown) => {
            const toolCallId = getEventStringValue(event, "toolCallId") ?? "";
            if (!toolCallId)
                return;

            markRequestTreeActivity();
            const context = state.activeTools.get(toolCallId);
            const outputText = extractToolOutput(getObjectValue(event, "result")) || extractToolError(getObjectValue(event, "error"));
            const success = getEventBooleanValue(event, "success") ?? false;
            if (emitSubagentToolEvent("onSubagentToolComplete", event, {
                startedAt: context?.startedAt ?? new Date().toISOString(),
                finishedAt: new Date().toISOString(),
                description: context?.description,
                command: context?.command,
                path: context?.path,
                intent: context?.intent,
                skill: context?.skill,
                success,
                outputText
            })) {
                state.activeTools.delete(toolCallId);
                return;
            }

            state.currentRequest?.handlers.onToolComplete?.({
                toolCallId,
                toolName: context?.toolName ?? "",
                args: context?.args,
                startedAt: context?.startedAt ?? new Date().toISOString(),
                finishedAt: new Date().toISOString(),
                description: context?.description,
                command: context?.command,
                path: context?.path,
                intent: context?.intent,
                skill: context?.skill,
                success,
                outputText
            });
            state.activeTools.delete(toolCallId);
        });

        state.session.on("session.background_tasks_changed", () => {
            markRequestTreeActivity();
            void this.refreshBackgroundTasks(state);
        });

        state.session.on("idle", (event: unknown) => {
            const nextTasks = normalizeBackgroundTasks(event);
            if (nextTasks.agents.length > 0 || nextTasks.shells.length > 0) {
                if (!backgroundTasksEqual(state.backgroundTasks, nextTasks)) {
                    state.backgroundTasks = cloneBackgroundTasks(nextTasks);
                    this.bridgeHandlers.onBackgroundTasksChanged?.(
                        state.session.sessionId,
                        cloneBackgroundTasks(state.backgroundTasks));
                }
                return;
            }

            void this.refreshBackgroundTasks(state);
        });

        state.session.on("session.task_complete", (event: unknown) => {
            markRequestTreeActivity();
            this.bridgeHandlers.onTaskComplete?.(
                state.session.sessionId,
                extractTaskCompletionSummary(event));
        });

        state.session.on("subagent.started", async (event: unknown) => {
            const subagent = normalizeSubagentLifecycle(event);
            if (!subagent)
                return;

            markRequestTreeActivity();
            const merged = this.mergeSubagentInfo(state, subagent);
            await this.refreshBackgroundTasks(state);
            const enriched = merged.toolCallId
                ? state.subagentsByToolCallId.get(merged.toolCallId) ?? merged
                : merged;
            this.bridgeHandlers.onSubagentStarted?.(
                state.session.sessionId,
                enriched);
        });

        state.session.on("subagent.completed", (event: unknown) => {
            const subagent = normalizeSubagentLifecycle(event);
            if (!subagent)
                return;

            markRequestTreeActivity();
            const merged = this.mergeSubagentInfo(state, subagent);
            this.bridgeHandlers.onSubagentCompleted?.(
                state.session.sessionId,
                merged);
            void this.refreshBackgroundTasks(state);
        });

        state.session.on("subagent.failed", (event: unknown) => {
            const subagent = normalizeSubagentLifecycle(event);
            if (!subagent)
                return;

            markRequestTreeActivity();
            const merged = this.mergeSubagentInfo(state, subagent);
            this.bridgeHandlers.onSubagentFailed?.(
                state.session.sessionId,
                merged);
            void this.refreshBackgroundTasks(state);
        });

        // Watch lifecycle stubs — these event names are expected once the SDK stabilizes
        // watch.* events in a future Squad SDK release. Registered now so SquadDash
        // automatically forwards them when the SDK starts emitting them.

        state.session.on("watch.fleet_dispatched", (event: unknown) => {
            this.bridgeHandlers.onWatchFleetDispatched?.(
                state.session.sessionId,
                {
                    cycleId: getEventStringValue(event, "cycleId"),
                    fleetSize: getEventNumberValue(event, "fleetSize"),
                    prompt: getEventStringValue(event, "prompt")
                });
        });

        state.session.on("watch.wave_dispatched", (event: unknown) => {
            this.bridgeHandlers.onWatchWaveDispatched?.(
                state.session.sessionId,
                {
                    cycleId: getEventStringValue(event, "cycleId"),
                    waveIndex: getEventNumberValue(event, "waveIndex"),
                    waveCount: getEventNumberValue(event, "waveCount"),
                    agentCount: getEventNumberValue(event, "agentCount")
                });
        });

        state.session.on("watch.hydration", (event: unknown) => {
            this.bridgeHandlers.onWatchHydration?.(
                state.session.sessionId,
                {
                    cycleId: getEventStringValue(event, "cycleId"),
                    phase: getEventStringValue(event, "phase")
                });
        });

        state.session.on("watch.retro", (event: unknown) => {
            this.bridgeHandlers.onWatchRetro?.(
                state.session.sessionId,
                {
                    cycleId: getEventStringValue(event, "cycleId"),
                    summary: getEventStringValue(event, "summary")
                });
        });

        state.session.on("watch.monitor_notification", (event: unknown) => {
            this.bridgeHandlers.onWatchMonitorNotification?.(
                state.session.sessionId,
                {
                    cycleId: getEventStringValue(event, "cycleId"),
                    channel: getEventStringValue(event, "channel"),
                    sent: getEventBooleanValue(event, "sent"),
                    recipient: getEventStringValue(event, "recipient")
                });
        });
    }

    private async disposeSession(sessionId: string): Promise<void> {
        const state = this.sessions.get(sessionId);
        if (!state)
            return;

        this.sessions.delete(sessionId);
        try {
            await state.session.close();
        }
        catch {
        }
    }
}

export async function runPrompt(
    prompt: string,
    handlers: SquadRunHandlers,
    request: SquadPromptRequest | string
) {
    const bridge = new SquadBridgeService();
    try {
        await bridge.runPrompt(prompt, handlers, request);
    }
    finally {
        await bridge.shutdown();
    }
}

export async function runDelegation(
    request: SquadDelegationRequest,
    handlers: SquadRunHandlers
) {
    const bridge = new SquadBridgeService();
    try {
        await bridge.runDelegation(request, handlers);
    }
    finally {
        await bridge.shutdown();
    }
}
