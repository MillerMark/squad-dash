import assert from "node:assert/strict";
import { spawnSync } from "node:child_process";
import test from "node:test";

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
