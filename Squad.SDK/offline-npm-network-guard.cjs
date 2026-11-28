// Only npm's exact patch-package postinstall may spawn; its Node child cannot spawn again.
const violations = [];
const forbid = name => function () {
    violations.push(name);
    throw new Error(`Offline npm lifecycle forbids ${name}`);
};
const path = require("node:path");
const childProcess = require("node:child_process");
const spawn = childProcess.ChildProcess.prototype.spawn;
const npmParent = process.env.SQUAD_OFFLINE_NPM_CLI &&
    path.resolve(process.argv[1] || "") === path.resolve(process.env.SQUAD_OFFLINE_NPM_CLI) &&
    process.argv[2] === "ci";
childProcess.ChildProcess.prototype.spawn = function (options) {
    const script = "patch-package --error-on-fail --error-on-warn";
    const shell = process.platform === "win32" ? process.env.ComSpec : "sh";
    const args = process.platform === "win32" ? [shell, "/d", "/s", "/c", script] : [shell, "-c", script];
    if (!npmParent || options.file !== shell ||
        JSON.stringify(options.args) !== JSON.stringify(args) ||
        !process.env.NODE_OPTIONS ||
        !options.envPairs?.includes(`NODE_OPTIONS=${process.env.NODE_OPTIONS}`) ||
        !options.envPairs.includes("npm_lifecycle_event=postinstall"))
        return forbid("ChildProcess.spawn")();
    return spawn.call(this, options);
};
for (const name of ["spawnSync", "exec", "execSync", "execFile", "execFileSync", "fork"])
    childProcess[name] = forbid(`child_process.${name}`);
const net = require("node:net");
net.Socket.prototype.connect = forbid("net.Socket.connect");
net.Server.prototype.listen = forbid("net.Server.listen");
require("node:tls").connect = forbid("tls.connect");
for (const name of ["node:http", "node:https"]) {
    const module = require(name);
    module.request = forbid(`${name}.request`);
    module.get = forbid(`${name}.get`);
}
const dns = require("node:dns");
for (const name of Object.keys(dns)) {
    if (name === "lookup" || name === "lookupService" || name.startsWith("resolve")) {
        if (typeof dns[name] === "function") dns[name] = forbid(`dns.${name}`);
        if (typeof dns.promises[name] === "function") dns.promises[name] = forbid(`dns.${name}`);
    }
}
dns.Resolver = forbid("dns.Resolver");
dns.promises.Resolver = forbid("dns.promises.Resolver");
const dgram = require("node:dgram");
for (const name of ["bind", "connect", "send"])
    dgram.Socket.prototype[name] = forbid(`dgram.${name}`);
dgram.createSocket = forbid("dgram.createSocket");
require("node:worker_threads").Worker = forbid("Worker");
globalThis.fetch = forbid("fetch");
globalThis.WebSocket = forbid("WebSocket");
globalThis.EventSource = forbid("EventSource");
require("node:module").syncBuiltinESMExports();
process.on("exit", () => {
    if (violations.length) {
        console.error(`Offline npm boundary violated: ${violations.join(", ")}`);
        process.exitCode = 1;
    }
});
