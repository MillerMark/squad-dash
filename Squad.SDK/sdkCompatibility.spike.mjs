import assert from "node:assert/strict";
import fs from "node:fs";
import os from "node:os";
import path from "node:path";
import { test } from "node:test";
import { SquadClient } from "@bradygaster/squad-sdk/client";
import {
    ensurePersonalSquadDir, loadDirConfig, resolveGlobalSquadPath,
    resolvePersonalSquadDir, resolveSquad, resolveSquadPaths
} from "@bradygaster/squad-sdk/resolution";
import { mergeSessionCast, resolvePersonalAgents } from "@bradygaster/squad-sdk/agents/personal";
import { FSStorageProvider } from "@bradygaster/squad-sdk/storage";
import { RemoteBridge, parseCommand } from "@bradygaster/squad-sdk/remote";
import { SquadBridgeService } from "./squadService.js";

const layouts = JSON.parse(fs.readFileSync(new URL(
    "../SquadDash.Tests/Fixtures/SquadCompatibility/layouts.v1.json", import.meta.url), "utf8"));

function isolatedState(t) {
    assert.match(process.env.HOME ?? "", /squad-offline-tests-/,
        "Run this suite with --import ./offline-test-guard.mjs");
    const directory = fs.mkdtempSync(path.join(os.tmpdir(), "squad-fixed-pin-"));
    const names = ["HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "COPILOT_HOME", "XDG_CONFIG_HOME", "SQUAD_NO_PERSONAL"];
    const previous = new Map(names.map(name => [name, process.env[name]]));
    for (const name of names) process.env[name] = directory;
    delete process.env.SQUAD_NO_PERSONAL;
    t.mock.method(os, "homedir", () => directory);
    t.after(() => {
        for (const [name, value] of previous) {
            if (value === undefined) delete process.env[name];
            else process.env[name] = value;
        }
        fs.rmSync(directory, { recursive: true, force: true });
    });
    return directory;
}

function write(file, content) {
    fs.mkdirSync(path.dirname(file), { recursive: true });
    fs.writeFileSync(file, content);
}

function snapshot(directory) {
    const entries = {};
    function visit(current) {
        for (const entry of fs.readdirSync(current, { withFileTypes: true }).sort((a, b) => a.name.localeCompare(b.name))) {
            const file = path.join(current, entry.name);
            const key = path.relative(directory, file);
            assert.equal(entry.isSymbolicLink(), false, key);
            entries[key] = entry.isDirectory() ? "directory" : fs.readFileSync(file).toString("base64");
            if (entry.isDirectory()) visit(file);
        }
    }
    visit(directory);
    return entries;
}

function seedTeam(directory) {
    write(path.join(directory, "team.md"), "# Synthetic team\n\n## Members\n\n| Rai | Reviewer |\n");
    write(path.join(directory, "agents", "rai", "charter.md"), "# Rai\n\n**Role:** Reviewer\n");
    write(path.join(directory, "casting", "registry.json"), '{"agents":{"rai":{"role":"reviewer"}}}\n');
    write(path.join(directory, "casting", "policy.json"), '{"fixture":true}\n');
    write(path.join(directory, "casting", "history.json"), '{"fixture":true}\n');
    write(path.join(directory, "templates", "marker.txt"), "synthetic template: must not auto-load\n");
}

// This is one fixed-SDK pass over synthetic inputs, not a release/version cross-product.
test("fixed-pin spike: 18 synthetic layouts characterize installed resolution without workspace writes", t => {
    const directory = isolatedState(t);
    process.env.SQUAD_NO_PERSONAL = "1";
    assert.equal(layouts.embeddedSdk, "0.9.5-insider.1");
    const expected = {
        "missing-config": ["local", "squad"], "minimal-config": ["local", "squad"],
        "absent-teamRoot": ["local", "squad"], "legacy-dot": ["remote", "project"],
        "local": ["remote", "squad"], "linked-orphan": ["remote", "linked"],
        "external": ["remote", "project"], "external-missing-key": ["remote", "project"],
        "two-layer": ["remote", "squad"], "unknown-backend": ["remote", "squad"],
        "unknown-schema": ["remote", "squad"], "unknown-fields": ["remote", "squad"],
        "malformed-json": ["local", "squad"], "wrong-types": ["local", "squad"],
        "missing-version": ["local", "squad"], "worktree": ["remote", "squad"],
        "worktree-linked": ["remote", "linked"], "partial-linked": ["remote", "absent"]
    };
    assert.equal(layouts.layouts.length, 18);
    assert.deepEqual(layouts.layouts.map(layout => layout.id).sort(), Object.keys(expected).sort());
    for (const layout of layouts.layouts) {
        const base = path.join(directory, layout.id);
        const project = path.join(base, "project");
        const squad = path.join(project, ".squad");
        const linked = path.join(base, "linked", ".squad");
        const absent = path.join(base, "absent", ".squad");
        fs.mkdirSync(path.join(project, ".git"), { recursive: true });
        seedTeam(squad);
        if (layout.config !== null) write(path.join(squad, "config.json"), layout.config);
        if (layout.topology.includes("linked")) seedTeam(linked);
        if (layout.topology === "external")
            seedTeam(path.join(resolveGlobalSquadPath(), "projects", "fixture"));
        let cwd = project;
        if (layout.topology.startsWith("worktree")) {
            cwd = path.join(base, "worktree");
            const gitdir = path.join(project, ".git", "worktrees", "synthetic");
            fs.mkdirSync(gitdir, { recursive: true });
            write(path.join(cwd, ".git"), `gitdir: ${gitdir}\n`);
        }
        const before = snapshot(directory);
        const result = resolveSquadPaths(cwd);
        const [mode, target] = expected[layout.id];
        assert.equal(result.mode, mode, layout.id);
        assert.equal(result.projectDir, squad, layout.id);
        assert.equal(result.teamDir, { project, squad, linked, absent }[target], layout.id);
        assert.equal(result.personalDir, null, layout.id);
        assert.equal(result.config?.stateBackend ?? null, layout.expectedBackend, layout.id);
        assert.deepEqual(result.config, loadDirConfig(squad), layout.id);
        assert.equal(resolveSquad(cwd), squad, layout.id);
        assert.deepEqual(snapshot(directory), before, `${layout.id}: all bytes and directory membership`);
    }
});

test("fixed-pin spike: first incompatibility isolates legacy dot teamRoot rather than missing SDK imports", t => {
    const directory = isolatedState(t);
    process.env.SQUAD_NO_PERSONAL = "1";
    const project = path.join(directory, "project");
    const squad = path.join(project, ".squad");
    seedTeam(squad);
    const config = path.join(squad, "config.json");
    write(config, '{"version":1,"teamRoot":"."}');
    const before = snapshot(directory);
    const legacy = resolveSquadPaths(project);
    assert.equal(legacy.teamDir, project);
    assert.notEqual(legacy.teamDir, squad,
        "Host TryResolveTeamSquadDirectory normalizes '.' to the project .squad; SDK does not");
    assert.equal(fs.existsSync(path.join(legacy.teamDir, "team.md")), false);
    assert.equal(fs.existsSync(path.join(squad, "team.md")), true);
    assert.deepEqual(snapshot(directory), before);
    // Change only the pointer in the disposable specimen to isolate the cause.
    write(config, '{"version":1,"teamRoot":".squad"}');
    const normalized = snapshot(directory);
    assert.equal(resolveSquadPaths(project).teamDir, squad);
    assert.deepEqual(snapshot(directory), normalized);
});

test("fixed-pin spike: personal discovery creates only global root and preserves legacy ghost merge semantics", async t => {
    const directory = isolatedState(t);
    assert.deepEqual(snapshot(directory), {});
    assert.equal(resolvePersonalSquadDir(), null);
    const global = resolveGlobalSquadPath();
    assert.ok(fs.existsSync(global), "A discovery call implicitly creates the global directory");
    assert.ok(Object.values(snapshot(directory)).every(value => value === "directory"));
    const personal = ensurePersonalSquadDir();
    const config = path.join(personal, "config.json");
    assert.deepEqual(JSON.parse(fs.readFileSync(config, "utf8")), { defaultModel: "auto", ghostProtocol: true });
    write(path.join(personal, "agents", "rai", "charter.md"), "# Personal Rai\n\n**Role:** Personal reviewer\n");
    write(path.join(personal, "agents", "helper", "charter.md"), "# Helper\n\n**Role:** Personal helper\n");
    const project = path.join(directory, "project");
    fs.mkdirSync(path.join(project, ".git"), { recursive: true });
    const before = snapshot(directory);
    assert.equal(resolveSquad(project), null, "No implicit personal-as-project fallback at this export");
    assert.equal(resolveSquadPaths(project), null);
    const agents = await resolvePersonalAgents();
    assert.deepEqual(agents.map(agent => agent.name).sort(), ["helper", "rai"]);
    for (const agent of agents) {
        assert.equal(agent.source, "personal");
        assert.equal(agent.personal.origin, "personal");
        assert.equal(agent.personal.ghostProtocol, true);
        assert.equal(agent.personal.sourceDir, path.join(personal, "agents", agent.name));
    }
    const projectAgent = { name: "RAI", role: "Project reviewer" };
    assert.deepEqual(mergeSessionCast([projectAgent], agents).map(agent => agent.name), ["RAI", "helper"]);
    assert.equal(ensurePersonalSquadDir(), personal);
    assert.deepEqual(snapshot(directory), before);
    seedTeam(path.join(project, ".squad"));
    const withProject = snapshot(directory);
    const resolved = resolveSquadPaths(project);
    assert.equal(resolved.personalDir, personal);
    assert.equal(resolved.teamDir, path.join(project, ".squad"));
    assert.deepEqual(snapshot(directory), withProject);
    process.env.SQUAD_NO_PERSONAL = "0";
    assert.equal(resolvePersonalSquadDir(), null);
    assert.deepEqual(await resolvePersonalAgents(), []);
    assert.deepEqual(snapshot(directory), withProject, "Any nonempty suppression value is truthy in the pinned SDK");
});

async function mockTransport(t, cwd) {
    // Execute the installed Squad adapter; replace only its downstream Copilot transport.
    const client = new SquadClient({ cwd, cliPath: process.execPath, autoStart: false,
        autoReconnect: false, useLoggedInUser: false, env: {} });
    const configs = [];
    const sessions = [];
    const calls = [];
    const makeSession = (config, sessionId = `fixed-pin-${sessions.length + 1}`) => {
        configs.push(config);
        const listeners = new Map();
        const session = {
            sessionId,
            on(type, handler) {
                listeners.set(type, handler);
                return () => listeners.delete(type);
            },
            emit(type, data) { listeners.get(type)?.({ type, data }); },
            async send(options) { calls.push(["send", sessionId, options]); },
            async sendAndWait(options) {
                calls.push(["sendAndWait", sessionId, options]);
                return { data: { content: "Synthetic completion" } };
            },
            async abort() { calls.push(["abort", sessionId]); },
            async destroy() { calls.push(["destroy", sessionId]); listeners.clear(); }
        };
        sessions.push(session);
        return session;
    };
    client.client = {
        async start() { calls.push(["start"]); },
        async stop() { calls.push(["stop"]); return []; },
        async createSession(config) { return makeSession(config); },
        async resumeSession(id, config) { calls.push(["resume", id]); return makeSession(config, id); },
        async getStatus() { return { version: "synthetic-2.x", protocolVersion: 2, ignored: true }; },
        async getAuthStatus() { return { isAuthenticated: false, statusMessage: "offline synthetic status" }; },
        async listModels() {
            return [{ id: "synthetic-model", name: "Synthetic", capabilities: { supports: { vision: true } },
                policy: { state: "enabled" }, billing: { multiplier: 1 },
                supportedReasoningEfforts: ["low", "high"], defaultReasoningEffort: "high", ignored: true }];
        }
    };
    await client.connect();
    t.after(async () => {
        if (client.isConnected()) await client.disconnect();
    });
    return { client, configs, sessions, calls };
}

test("fixed-pin spike: installed adapter forwards mocked metadata without live authentication or provider calls", async t => {
    const directory = isolatedState(t);
    const { client } = await mockTransport(t, directory);
    assert.deepEqual(await client.getStatus(), { version: "synthetic-2.x", protocolVersion: 2 });
    const auth = await client.getAuthStatus();
    assert.equal(auth.isAuthenticated, false);
    assert.equal(auth.statusMessage, "offline synthetic status");
    assert.deepEqual(await client.listModels(), [{
        id: "synthetic-model", name: "Synthetic", capabilities: { supports: { vision: true } },
        policy: { state: "enabled" }, billing: { multiplier: 1 },
        supportedReasoningEfforts: ["low", "high"], defaultReasoningEffort: "high"
    }]);
    assert.deepEqual(snapshot(directory), {});
});

test("fixed-pin spike: coordinator and named requests cross installed adapter without template loads or internal roster writes", async t => {
    const directory = isolatedState(t);
    seedTeam(path.join(directory, ".squad"));
    const before = snapshot(directory);
    const storageCalls = [];
    for (const name of Object.getOwnPropertyNames(FSStorageProvider.prototype)) {
        if (!/^(read|write|append|mkdir|copy|rename|delete|list|exists)/.test(name)) continue;
        const original = FSStorageProvider.prototype[name];
        if (typeof original !== "function") continue;
        t.mock.method(FSStorageProvider.prototype, name, function (...args) {
            storageCalls.push([name, ...args]);
            return original.apply(this, args);
        });
    }
    const { client, configs, calls } = await mockTransport(t, directory);
    const service = new SquadBridgeService();
    service.client = client;
    service.clientCwd = directory;
    t.after(() => service.shutdown());
    const completed = [];
    await service.runPrompt("Synthetic coordinator request", { onDone: value => completed.push(value.kind) },
        { cwd: directory, model: "synthetic-coordinator", protectCasting: true });
    const named = await service.runNamedAgent({
        cwd: directory, selectedOption: "Synthetic named request", targetAgent: "rai", protectCasting: true,
        agentRoute: { handle: "rai", displayName: "Rai", profileId: "synthetic-profile", model: "synthetic-named" }
    }, { onDone: value => completed.push(value.kind) });
    assert.equal(named, "Synthetic completion");
    assert.deepEqual(completed, ["completed", "completed"]);
    assert.deepEqual(configs.map(config => config.model), ["synthetic-coordinator", "synthetic-named"]);
    const prompts = calls.filter(call => call[0] === "sendAndWait").map(call => call[2].prompt);
    assert.equal(prompts[0], "Synthetic coordinator request");
    assert.match(prompts[1], /Synthetic named request/);
    assert.equal(storageCalls.length, 0,
        "No installed FSStorageProvider template/global/roster access above the mocked transport");
    await service.shutdown();
    assert.deepEqual(calls.filter(call => call[0] === "destroy").map(call => call[1]), ["fixed-pin-1", "fixed-pin-2"]);
    assert.deepEqual(snapshot(directory), before);
});

test("fixed-pin spike: installed adapter preserves streaming tool correlation, steering identity, abort and exact resume", async t => {
    const directory = isolatedState(t);
    const { client, sessions, calls } = await mockTransport(t, directory);
    const service = new SquadBridgeService();
    service.client = client;
    service.clientCwd = directory;
    t.after(() => service.shutdown());
    const id = await service.prepareSession({ cwd: directory, model: "synthetic-model" }, {});
    const raw = sessions[0];
    let finish;
    let submitted;
    const started = new Promise(resolve => { submitted = resolve; });
    raw.sendAndWait = () => {
        submitted();
        return new Promise(resolve => { finish = resolve; });
    };
    const deltas = [], commentary = [], tools = [], ready = [], done = [];
    let aborted = 0;
    const pending = service.runPrompt("Synthetic streaming request", {
        onSessionReady: value => ready.push(value),
        onDelta: text => deltas.push(text),
        onCommentary: (text, speaker, messageId, isFinal) => commentary.push({ text, messageId, isFinal }),
        onToolStart: value => tools.push(["start", value]),
        onToolProgress: value => tools.push(["progress", value]),
        onToolComplete: value => tools.push(["complete", value]),
        onDone: value => done.push(value),
        onAborted: () => aborted++
    }, { cwd: directory, sessionId: id });
    await Promise.race([started, pending.then(() => assert.fail("Request completed before transport submission"))]);
    try {
        raw.emit("assistant.message_delta", { messageId: "message-1", deltaContent: "Synthetic delta" });
        raw.emit("assistant.message_delta", {
            messageId: "commentary-1", deltaContent: "Synthetic commentary", phase: "commentary"
        });
        raw.emit("tool.execution_start", { toolCallId: "tool-1", toolName: "view", arguments: { path: "sample.cs" } });
        raw.emit("tool.execution_progress", { toolCallId: "tool-1", progressMessage: "Reading synthetic source" });
        raw.emit("tool.execution_complete", { toolCallId: "tool-1", success: true, result: { content: "synthetic source" } });
        assert.equal(service.sessions.get(id).currentRequest.streamedMessageContent, "Synthetic delta");
        assert.deepEqual(commentary, [{ text: "Synthetic commentary", messageId: "commentary-1", isFinal: false }]);
        assert.deepEqual(deltas, [], "Final-answer text is buffered until successful completion");
        assert.deepEqual(tools.map(([kind, tool]) => [kind, tool.toolCallId, tool.toolName, tool.args]),
            ["start", "progress", "complete"].map(kind => [kind, "tool-1", "view", { path: "sample.cs" }]));
        assert.equal(tools[1][1].progressMessage, "Reading synthetic source");
        assert.equal(tools[2][1].success, true);
        assert.equal(tools[2][1].outputText, "synthetic source");
        const turn = ready[0].steeringTurnId;
        await assert.rejects(service.steerPrompt(id, "Wrong turn", "stale"), /selected turn/);
        await service.steerPrompt(id, "Keep session identity", turn);
        assert.deepEqual(calls.filter(call => call[0] === "send"), [
            ["send", id, { prompt: "Keep session identity", attachments: undefined, mode: "immediate" }]
        ]);
        assert.equal(await service.abortPrompt(id), true);
        assert.deepEqual(calls.filter(call => call[0] === "abort"), [["abort", id]]);
    } finally {
        finish({ data: { content: "Ignored after abort" } });
        await pending;
    }
    assert.equal(aborted, 1);
    assert.deepEqual(done, []);
    assert.equal(await service.abortPrompt(id), false);
    await service.disposeSession(id);
    assert.equal(service.sessions.has(id), false);
    await service.runPrompt("Resume synthetic session", { onSessionReady: value => ready.push(value) },
        { cwd: directory, sessionId: id });
    assert.equal(ready[1].sessionId, id);
    assert.equal(ready[1].sessionReuseKind, "provider_resume");
    assert.notEqual(ready[1].steeringTurnId, ready[0].steeringTurnId);
    assert.deepEqual(calls.filter(call => call[0] === "resume"), [["resume", id]]);
    await service.shutdown();
    assert.deepEqual(calls.filter(call => call[0] === "destroy"), [["destroy", id], ["destroy", id]]);
    assert.deepEqual(snapshot(directory), {});
});

test("fixed-pin spike: remote command and broadcast seams execute without sockets or private-delivery claims", t => {
    isolatedState(t);
    const received = [], first = [], second = [];
    // Bypass constructor audit streams/timers and start() network/auth machinery.
    // This exercises installed methods, not an authenticated WebSocket connection.
    const bridge = Object.assign(Object.create(RemoteBridge.prototype), {
        config: {
            maxHistory: 2,
            onPrompt: text => received.push(["prompt", text]),
            onDirectMessage: (agent, text) => received.push(["direct", agent, text]),
            onCommand: (name, args) => received.push(["command", name, args]),
            onPermissionResponse: (id, approved) => received.push(["permission", id, approved])
        },
        messages: [], messageIdCounter: 0,
        connections: new Map([
            ["first", { ws: { readyState: 1, send: text => first.push(JSON.parse(text)) } }],
            ["second", { ws: { readyState: 1, send: text => second.push(JSON.parse(text)) } }],
            ["closed", { ws: { readyState: 3, send: () => assert.fail("closed socket received data") } }]
        ])
    });
    assert.equal(parseCommand("{"), null);
    assert.equal(parseCommand('{"text":"missing type"}'), null);
    for (const command of [
        { type: "prompt", text: "Synthetic prompt" },
        { type: "direct", agentName: "rai", text: "Synthetic direct" },
        { type: "command", name: "status", args: [] },
        { type: "permission_response", id: "permission-1", approved: false }
    ]) bridge.handleClientCommand(parseCommand(JSON.stringify(command)));
    assert.deepEqual(received, [
        ["prompt", "Synthetic prompt"], ["direct", "rai", "Synthetic direct"],
        ["command", "status", []], ["permission", "permission-1", false]
    ]);
    assert.deepEqual(first, [], "Dispatch alone is not a private-message delivery receipt");
    bridge.sendDelta("session-1", "rai", "Synthetic delta");
    const one = bridge.addMessage("user", "one");
    const two = bridge.addMessage("assistant", "two", "rai");
    const three = bridge.addMessage("assistant", "three", "rai");
    assert.equal(one.id, "msg-1");
    assert.deepEqual(bridge.getMessageHistory(), [two, three]);
    assert.deepEqual(first, second, "Current delivery is broadcast, not recipient-scoped");
    assert.deepEqual(first[0], { type: "delta", sessionId: "session-1", agentName: "rai", content: "Synthetic delta" });
    bridge.getMessageHistory().pop();
    assert.equal(bridge.getMessageHistory().length, 2);
});
