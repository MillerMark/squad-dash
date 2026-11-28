import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import test from "node:test";
import { fileURLToPath } from "node:url";
import { mkdtempSync, readFileSync, rmSync, writeFileSync } from "node:fs";
import { tmpdir } from "node:os";
import path from "node:path";

const guard = new URL("./offline-test-guard.mjs", import.meta.url).href;
const probes = [
    ["child_process.spawnSync", "import { spawnSync } from 'node:child_process'; spawnSync('\\u0000');"],
    ["child_process.execFileSync", "import { execFileSync } from 'node:child_process'; execFileSync('\\u0000');"],
    ["ChildProcess.spawn", "import { ChildProcess } from 'node:child_process'; ChildProcess.prototype.spawn.call({}, {});"],
    ["fetch", "await fetch('offline-boundary-invalid-url');"],
    ["dgram.Socket", "import dgram from 'node:dgram'; new dgram.Socket('udp4');"],
    ...["bind", "connect", "send"].map(name => [
        `dgram.Socket.${name}`,
        `import dgram from 'node:dgram'; dgram.Socket.prototype.${name}.call({}, []);`
    ]),
    ["dns.Resolver", "import dns from 'node:dns'; new dns.Resolver();"],
    ["dns.promises.Resolver", "import dns from 'node:dns'; new dns.promises.Resolver();"],
    ["Worker", "import { Worker } from 'node:worker_threads'; new Worker('never-execute-squadcompat');"]
];

for (const [operation, source] of probes) {
    test(`caught ${operation} violation still fails the guarded child`, () => {
        // Imports stay top-level; the operation is deliberately caught by the probe.
        const separator = source.lastIndexOf("; ", source.length - 2);
        const imports = source.startsWith("import ") ? source.slice(0, separator + 1) : "";
        const operationSource = imports ? source.slice(separator + 2) : source;
        const result = spawnSync(process.execPath, [
            "--import", guard, "--input-type=module", "-e",
            `${imports}\ntry { ${operationSource} } catch {}`
        ], {
            encoding: "utf8",
            windowsHide: true,
            timeout: 10_000,
            env: { ...process.env, NODE_OPTIONS: "" }
        });
        assert.equal(result.error, undefined);
        assert.equal(result.status, 1, result.stderr);
        assert.ok(result.stderr.includes(`Offline boundary violated: ${operation}`), result.stderr);
    });
}

test("offline npm child preload fails even a caught network attempt", () => {
    const result = spawnSync(process.execPath, [
        "--require", fileURLToPath(new URL("./offline-npm-network-guard.cjs", import.meta.url)),
        "-e", "try { require('node:https').get('https://offline.invalid'); } catch {}"
    ], { encoding: "utf8", windowsHide: true, timeout: 10_000, env: { ...process.env, NODE_OPTIONS: "" } });
    assert.equal(result.error, undefined);
    assert.equal(result.status, 1);
    assert.match(result.stderr, /Offline npm boundary violated/);
});

for (const source of [
    "require('node:child_process').spawnSync(process.execPath, ['-e', 'process.exit(0)'], { env: { NODE_OPTIONS: '' } })",
    "require('node:child_process').spawn(process.execPath, ['-e', 'process.exit(0)'], { env: { NODE_OPTIONS: '' } })",
    "require('node:child_process').spawn('curl', ['--version'])"
]) {
    test(`offline npm preload rejects descendant escape: ${source}`, () => {
        const result = spawnSync(process.execPath, [
            "--require", fileURLToPath(new URL("./offline-npm-network-guard.cjs", import.meta.url)),
            "-e", `try { ${source}; } catch {}`
        ], { encoding: "utf8", windowsHide: true, timeout: 10_000, env: { ...process.env, NODE_OPTIONS: "" } });
        assert.equal(result.error, undefined);
        assert.equal(result.status, 1);
        assert.match(result.stderr, /Offline npm boundary violated/);
    });
}

test("offline npm capability rejects non-allowlisted commands", () => {
    const result = spawnSync(process.execPath, [
        "--input-type=module", "-e",
        `import { runOfflineNpm } from ${JSON.stringify(guard)};
         import { mkdtempSync } from 'node:fs';
         import path from 'node:path';
         try { runOfflineNpm(mkdtempSync(path.join(process.env.HOME, 'bad-')), ['view', 'squad']); } catch {}`
    ], { encoding: "utf8", windowsHide: true, timeout: 10_000, env: { ...process.env, NODE_OPTIONS: "" } });
    assert.equal(result.error, undefined);
    assert.equal(result.status, 1);
    assert.match(result.stderr, /unapproved offline npm invocation/);
});

test("approved scoped registry overrides conflicting npm configuration without network access", t => {
    const directory = mkdtempSync(path.join(tmpdir(), "squad-npm-config-"));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    const evidence = JSON.parse(readFileSync(new URL("../SquadDash/Assets/squad-acquisition-evidence.v1.json", import.meta.url)));
    const registry = evidence.npm.registry;
    writeFileSync(path.join(directory, "package.json"), '{"name":"offline-config","version":"1.0.0"}');
    writeFileSync(path.join(directory, ".npmrc"), "@bradygaster:registry=https://project.invalid\n");
    for (const file of ["user.config", "global.config"]) writeFileSync(path.join(directory, file), "");
    const env = { ...process.env };
    for (const name of Object.keys(env))
        if (/^(npm_config_|NODE_OPTIONS$|NODE_PATH$)/i.test(name)) delete env[name];
    Object.assign(env, {
        HOME: directory, USERPROFILE: directory, APPDATA: directory, LOCALAPPDATA: directory,
        npm_config_cache: path.join(directory, "cache"),
        npm_config_userconfig: path.join(directory, "user.config"),
        npm_config_globalconfig: path.join(directory, "global.config"),
        "npm_config_@bradygaster:registry": "https://environment.invalid"
    });
    const npmCli = process.env.npm_execpath ??
        path.join(path.dirname(process.execPath), "node_modules", "npm", "bin", "npm-cli.js");
    const result = spawnSync(process.execPath, [
        "--require", fileURLToPath(new URL("./offline-npm-network-guard.cjs", import.meta.url)),
        npmCli, "config", "get", "@bradygaster:registry", "--offline", "--no-audit", "--no-fund",
        `--registry=${registry}`, `--@bradygaster:registry=${registry}`
    ], { cwd: directory, env, encoding: "utf8", windowsHide: true, timeout: 10_000 });
    assert.equal(result.error, undefined);
    assert.equal(result.status, 0, result.stderr);
    assert.equal(result.stdout.trim(), registry);
});
