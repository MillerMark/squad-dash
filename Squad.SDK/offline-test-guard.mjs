import childProcess from "node:child_process";
import net from "node:net";
import tls from "node:tls";
import http from "node:http";
import https from "node:https";
import dns from "node:dns";
import dgram from "node:dgram";
import workerThreads from "node:worker_threads";
import { syncBuiltinESMExports } from "node:module";
import { mkdtempSync, realpathSync, rmSync, writeFileSync } from "node:fs";
import { fileURLToPath } from "node:url";
import { tmpdir } from "node:os";
import path from "node:path";

// Loaded before test imports: even a caught escape attempt must fail the run.
const violations = [];
const spawnSync = childProcess.spawnSync;
const npmCli = process.env.npm_execpath ??
    path.join(path.dirname(process.execPath), "node_modules", "npm", "bin", "npm-cli.js");
const forbid = name => function offlineForbidden() {
    violations.push(name);
    throw new Error(`Offline test forbids ${name}; inject a fake instead.`);
};
for (const name of ["spawn", "spawnSync", "exec", "execSync", "execFile", "execFileSync", "fork"])
    childProcess[name] = forbid(`child_process.${name}`);
childProcess.ChildProcess.prototype.spawn = forbid("ChildProcess.spawn");
workerThreads.Worker = forbid("Worker");
net.Socket.prototype.connect = forbid("net.Socket.connect");
net.Server.prototype.listen = forbid("net.Server.listen");
tls.connect = forbid("tls.connect");
for (const module of [http, https]) {
    module.request = forbid("http.request");
    module.get = forbid("http.get");
}
for (const name of Object.keys(dns)) {
    if (name === "lookup" || name === "lookupService" || name.startsWith("resolve")) {
        if (typeof dns[name] === "function") dns[name] = forbid(`dns.${name}`);
        if (typeof dns.promises[name] === "function") dns.promises[name] = forbid(`dns.promises.${name}`);
    }
}
dgram.createSocket = forbid("dgram.createSocket");
for (const name of ["bind", "connect", "send"])
    dgram.Socket.prototype[name] = forbid(`dgram.Socket.${name}`);
dgram.Socket = Object.assign(forbid("dgram.Socket"), { prototype: dgram.Socket.prototype });
dns.Resolver = forbid("dns.Resolver");
dns.promises.Resolver = forbid("dns.promises.Resolver");
globalThis.fetch = forbid("fetch");
globalThis.WebSocket = forbid("WebSocket");
globalThis.EventSource = forbid("EventSource");
syncBuiltinESMExports();

const profile = mkdtempSync(path.join(tmpdir(), "squad-offline-tests-"));
const npmUserConfig = path.join(profile, "npm-user.config");
const npmGlobalConfig = path.join(profile, "npm-global.config");
writeFileSync(npmUserConfig, "");
writeFileSync(npmGlobalConfig, "");

// The only subprocess capability: real npm lifecycle tests, inside the isolated profile,
// with local artifacts, an isolated cache and a network-denying preload in every Node child.
export function runOfflineNpm(directory, args) {
    const relative = path.relative(realpathSync(profile), realpathSync(directory));
    const commands = [
        ["pack", "--json", "--ignore-scripts"],
        ["install", "--package-lock-only", "--ignore-scripts"],
        ["ci", "--omit=dev", "--ignore-scripts=false", "--engine-strict"]
    ];
    if (!relative || relative.startsWith("..") || path.isAbsolute(relative) ||
        !commands.some(command => JSON.stringify(command) === JSON.stringify(args)))
        return forbid("unapproved offline npm invocation")();
    const env = { ...process.env };
    for (const name of Object.keys(env))
        if (/^(npm_config_|NODE_OPTIONS$|NODE_PATH$)/i.test(name)) delete env[name];
    env.NODE_OPTIONS = `--require=${JSON.stringify(fileURLToPath(new URL("./offline-npm-network-guard.cjs", import.meta.url)))}`;
    env.SQUAD_OFFLINE_NPM_CLI = npmCli;
    env.npm_config_cache = path.join(profile, "npm-cache");
    env.npm_config_userconfig = npmUserConfig;
    env.npm_config_globalconfig = npmGlobalConfig;
    env.npm_config_offline = "true";
    env.npm_config_registry = "https://offline.invalid";
    return spawnSync(process.execPath, [npmCli, ...args, "--offline", "--no-audit", "--no-fund"], {
        cwd: directory, env, encoding: "utf8", windowsHide: true, timeout: 60_000
    });
}
for (const name of Object.keys(process.env)) {
    if (/^(OLLAMA_COMPAT_|COPILOT_|SQUADDASH_BRIDGE_DIAGNOSTICS$|GH_TOKEN$|GITHUB_TOKEN$)/i.test(name))
        delete process.env[name];
}
for (const name of ["HOME", "USERPROFILE", "APPDATA", "LOCALAPPDATA", "COPILOT_HOME"])
    process.env[name] = profile;
process.on("exit", () => {
    rmSync(profile, { recursive: true, force: true });
    if (violations.length) {
        console.error(`Offline boundary violated: ${violations.join(", ")}`);
        process.exitCode = 1;
    }
});
