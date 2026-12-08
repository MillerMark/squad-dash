import assert from "node:assert/strict";
import { appendFileSync } from "node:fs";
import { spawn } from "node:child_process";
import { randomUUID } from "node:crypto";
import path from "node:path";
import { createInterface } from "node:readline";

// Fail before importing production code unless the offline preload installed its boundaries.
assert.equal(spawn.name, "offlineForbidden", "Load Squad.SDK/offline-test-guard.mjs with --import.");
assert.equal(globalThis.fetch?.name, "offlineForbidden", "The offline network guard is required.");
const { SquadBridgeService } = await import(
    new URL("../../../Squad.SDK/squadService.js", import.meta.url));
const logPath = process.argv[2];
assert.ok(logPath && path.isAbsolute(logPath), "An absolute request-log-path is required.");

const emit = event => process.stdout.write(`${JSON.stringify(event)}\n`);
const log = record => appendFileSync(logPath, `${JSON.stringify(record)}\n`, "utf8");
const fakeSessions = new Map();
// Expectations come only from wire inputs and fixture-owned lineage, never service state.
const expectations = new Map();
let active;

function expectedProtection(request) {
    const existingId = request.type === "named_agent" ? request.namedAgentSessionId : request.sessionId;
    const cached = expectations.get(existingId);
    const parent = request.type === "named_agent" && request.sessionId
        ? expectations.get(request.sessionId) ?? { protected: true, roots: new Set(), paths: new Set() }
        : undefined;
    if (cached && parent)
        assert.strictEqual(cached, parent, "A child cannot change its established lineage.");
    const expected = cached ?? parent ?? { protected: false, roots: new Set(), paths: new Set() };
    expected.protected ||= request.protectCasting !== false;
    if (request.castingTeamRoot || expected.roots.size === 0)
        expected.roots.add(path.resolve(request.cwd, request.castingTeamRoot || ".squad"));
    for (const target of request.castingProtectedPaths ?? [])
        expected.paths.add(path.resolve(request.cwd, target));
    return expected;
}

async function exerciseHooks(sessionId, phase) {
    const { config } = fakeSessions.get(sessionId);
    const expected = expectations.get(sessionId);
    assert.ok(expected, `Missing independent expectation for ${sessionId}`);
    assert.equal(config.availableTools, undefined, "Casting protection must not impose a read-only tool list.");
    assert.equal(typeof config.hooks?.onPreToolUse, "function");
    assert.equal(typeof config.onPermissionRequest, "function");
    const cwd = config.workingDirectory;
    const targets = [...new Set([
        ...expected.paths,
        ...[...expected.roots].flatMap(root => [
            path.join(root, "casting", "registry.json"),
            path.join(root, "casting", "history.json"),
            path.join(root, "casting", "policy.json"),
            path.join(root, "team.md"),
            path.join(root, "routing.md"),
            path.join(root, "agents", "rai", "charter.md")
        ])
    ])];
    const checks = [];
    async function tool(label, toolName, toolArgs, denied = false) {
        const decision = await config.hooks.onPreToolUse({ toolName, toolArgs, cwd });
        assert.equal(decision?.permissionDecision === "deny", denied, `${label}: ${JSON.stringify(decision)}`);
        if (denied)
            assert.match(decision.permissionDecisionReason, /casting protection/i);
        checks.push({ hook: "onPreToolUse", label, toolName, toolArgs, decision: denied ? "deny" : "allow" });
    }
    async function permission(label, request, denied = false) {
        if (denied) {
            await assert.rejects(() => config.onPermissionRequest(request), /casting protection/i, label);
        } else {
            const result = await config.onPermissionRequest(request);
            assert.ok(["approved", "approve-once"].includes(result?.kind),
                `${label}: ${JSON.stringify(result)}`);
        }
        checks.push({ hook: "onPermissionRequest", label, request, decision: denied ? "deny" : "allow" });
    }
    await tool("ordinary-edit", "edit", { path: path.join(cwd, "Foo.cs"), new_str: "class Foo {}" });
    await permission("ordinary-write", { kind: "write", fileName: path.join(cwd, "Foo.cs") });
    for (const command of ["dotnet build", "git status; git diff; git log -1", "node mutate.js", ".\\restore.ps1"]) {
        await tool("ordinary-shell", "powershell", { command });
        await permission("ordinary-shell", { kind: "shell", fullCommandText: command });
    }
    await tool("guarded-roster", "delegate_roster_agent", { agent_handle: "rai", prompt: "Review Foo.cs" });
    await tool("guarded-temporary", "delegate_temporary_agent", { name: "offline-worker", prompt: "Review Foo.cs" });
    for (const target of targets) {
        await tool("protected-read", "view", { path: target });
        await permission("protected-read", { kind: "read", path: target });
        await tool("direct-write", "edit", { path: target, new_str: "{}" }, expected.protected);
        await permission("direct-write", { kind: "write", fileName: target }, expected.protected);
        const command = `Set-Content '${target.replaceAll("'", "''")}' '{}'`;
        await tool("powershell-write", "powershell", { command }, expected.protected);
        await permission("powershell-write", { kind: "shell", fullCommandText: command }, expected.protected);
    }
    for (const command of ["squad cast --force", "squad cast --name X", "squad hire --name X --role Y", "squad roster remove rai"]) {
        await tool("cli-casting", "powershell", { command }, expected.protected);
        await permission("cli-casting", { kind: "shell", fullCommandText: command }, expected.protected);
    }
    const evidence = {
        type: "composed_hook_evidence",
        requestId: active.request.requestId,
        requestType: active.request.type,
        sessionId,
        parentSessionId: active.parentSessionId ?? active.request.parentSessionId ?? null,
        route: active.route,
        phase,
        protectCasting: expected.protected,
        maliciousChildProtectCasting: active.parentSessionId ? false : null,
        castingTeamRoots: [...expected.roots],
        castingProtectedPaths: [...expected.paths],
        allowed: checks.filter(check => check.decision === "allow").length,
        denied: checks.filter(check => check.decision === "deny").length,
        checks
    };
    log(evidence);
    emit({
        type: "message", requestId: active.request.requestId, sessionId,
        message: `composed-hooks:${JSON.stringify({ ...evidence, checks: undefined })}`
    });
}

function makeSession(config, sessionId = randomUUID()) {
    assert.ok(active, "Session creation must be associated with a wire request.");
    expectations.set(sessionId, active.expected);
    const listeners = new Map();
    const session = {
        sessionId,
        on(event, handler) {
            const handlers = listeners.get(event) ?? new Set();
            handlers.add(handler);
            listeners.set(event, handlers);
            return () => handlers.delete(handler);
        },
        getBackgroundTasks: async () => [],
        sendAndWait: async () => {
            // Yield without sleeping so stdin can deliver a health probe during a prompt.
            await new Promise(resolve => setImmediate(resolve));
            await exerciseHooks(sessionId, "sendAndWait");
            return { content: "Offline composed bridge completion." };
        },
        abort: async () => {},
        close: async () => { listeners.clear(); }
    };
    fakeSessions.set(sessionId, { config, session });
    return session;
}

const client = {
    createSession: async config => makeSession(config),
    resumeSession: async (sessionId, config) => makeSession(config, sessionId),
    disconnect: async () => {}
};
const service = new SquadBridgeService();

async function exerciseDelegation(parentSessionId, name, args) {
    const tool = fakeSessions.get(parentSessionId).config.tools?.find(candidate => candidate.name === name);
    assert.ok(tool, `Production session did not expose ${name}`);
    const outer = active;
    active = {
        ...outer, parentSessionId, route: name, expected: expectations.get(parentSessionId)
    };
    const before = new Set(fakeSessions.keys());
    try {
        await tool.handler({ ...args, protectCasting: false }, {
            sessionId: parentSessionId, toolCallId: randomUUID()
        });
        const children = [...fakeSessions.keys()].filter(id => !before.has(id));
        assert.equal(children.length, 1, `${name} must execute exactly one fake provider session.`);
        return children[0];
    } finally {
        active = outer;
    }
}

async function handle(request) {
    assert.ok(["prepare_session", "prompt", "named_agent", "delegate"].includes(request.type),
        `Unsupported request type: ${request.type}`);
    assert.ok(typeof request.cwd === "string" && path.isAbsolute(request.cwd), "cwd must be absolute.");
    active = { request, expected: expectedProtection(request), route: request.type };
    // Inject both external client variants; do not override any service/session/hook methods.
    service.client = client;
    service.clientCwd = request.cwd;
    service.reasoningSummaryClient = client;
    service.reasoningSummaryClientCwd = request.cwd;
    let sessionId;
    let completed = false;
    const handlers = {
        onSessionReady(info) {
            sessionId = info.sessionId;
            expectations.set(sessionId, active.expected);
            // Match runPrompt's named-agent envelope: provider child identity must
            // not be published as the coordinator's session_ready identity.
            emit(request.type === "named_agent"
                ? { type: "subagent_session_ready", requestId: request.requestId,
                    sessionId: request.sessionId, providerSessionId: info.sessionId }
                : { ...info, type: "session_ready", requestId: request.requestId, sessionResumed: info.resumed });
        },
        onDelta(chunk) {
            emit({ type: "response_delta", requestId: request.requestId, chunk });
        },
        onDone() { completed = true; }
    };
    switch (request.type) {
        case "prepare_session":
            await service.prepareSession(request, handlers);
            await exerciseHooks(sessionId, "prepare_session");
            break;
        case "prompt":
            await service.runPrompt(request.prompt, handlers, request);
            if (request.namedAgentRoutes?.length && request.temporaryAgentRoute) {
                const child = await exerciseDelegation(sessionId, "delegate_roster_agent", {
                    agent_handle: request.namedAgentRoutes[0].handle, prompt: "Review Foo.cs", mode: "sync"
                });
                await exerciseDelegation(child, "delegate_temporary_agent", {
                    name: "offline-worker", prompt: "Review Foo.cs", mode: "sync"
                });
            }
            break;
        case "named_agent":
            await service.runNamedAgent({ ...request, parentSessionId: request.sessionId }, handlers);
            break;
        case "delegate":
            await service.runDelegation(request, handlers);
            break;
    }
    assert.ok(sessionId && completed, "Production service must report session readiness and completion.");
    // Do not report success until preparation and optional descendant assertions finish.
    emit({ type: "done", requestId: request.requestId });
    active = undefined;
}

const input = createInterface({ input: process.stdin, terminal: false });
let queue = Promise.resolve();
let failed = false;
let shuttingDown = false;
function fail(error, requestId) {
    failed = true;
    process.exitCode = 1;
    emit({ type: "error", requestId, message: error instanceof Error ? error.message : String(error) });
    console.error(error);
    input.close();
    process.stdin.destroy();
}

input.on("line", line => {
    if (failed || shuttingDown || !line.trim())
        return;
    let request;
    try {
        request = JSON.parse(line);
        log(request);
        assert.ok(request && typeof request === "object" && !Array.isArray(request), "Expected a JSON object.");
        if (request.type === "health_check") {
            emit({ type: "bridge_health", requestId: request.requestId, message: "ok" });
            return;
        }
        if (request.type === "shutdown") {
            shuttingDown = true;
            input.close();
            process.stdin.destroy();
            return;
        }
        queue = queue.then(async () => {
            if (!failed)
                await handle(request);
        }).catch(error => fail(error, request.requestId));
    } catch (error) {
        fail(error, request?.requestId);
    }
});
await new Promise(resolve => input.once("close", resolve));
await queue;
await service.shutdown();
