import assert from "node:assert/strict";
import { createHash } from "node:crypto";
import {
    copyFileSync, cpSync, existsSync, mkdirSync, mkdtempSync,
    readFileSync, readdirSync, rmSync, writeFileSync
} from "node:fs";
import { createRequire } from "node:module";
import path from "node:path";
import { fileURLToPath } from "node:url";
import { runInNewContext } from "node:vm";
import test from "node:test";
import { runOfflineNpm } from "./offline-test-guard.mjs";

const require = createRequire(import.meta.url);
const semver = require("semver");
const { parsePatchFile } = require("patch-package/dist/patch/parse.js");
const { executeEffects } = require("patch-package/dist/patch/apply.js");
const { reversePatch } = require("patch-package/dist/patch/reverse.js");
const { applyPatch, applyPatchesForApp } = require("patch-package/dist/applyPatches.js");
const sdk = path.dirname(fileURLToPath(import.meta.url));
const root = path.dirname(sdk);
const json = file => JSON.parse(readFileSync(file, "utf8"));
const manifest = json(path.join(sdk, "package.json"));
const lock = json(path.join(sdk, "package-lock.json"));
const requiredPatches = {
    "@bradygaster/squad-sdk": {
        version: "0.9.5-insider.1",
        hash: "cb3a452fba2d27c6a837f541a1548815621e69d16671856f1874cbdedd1e3017",
        files: ["dist/remote/bridge.d.ts", "dist/remote/bridge.js", "dist/remote/types.d.ts"],
        hunks: [1, 5, 1]
    },
    "@github/copilot-sdk": {
        version: "0.1.32",
        hash: "8139868852d9253eba840ce017a6736f80f5c50a97ec5066ae2f3a5a4a2e3f03",
        files: ["dist/session.d.ts", "dist/session.js"],
        hunks: [1, 1]
    }
};
const patchName = (name, version) => `${name.replaceAll("/", "+")}+${version}.patch`;
const patchFiles = directory => existsSync(directory)
    ? readdirSync(directory).filter(name => name.endsWith(".patch")).sort() : [];

test("fixed-pin spike: embedded root, client, resolution and personal imports are independent of workspace CLI", async () => {
    const entryPoints = [
        "@bradygaster/squad-sdk",
        "@bradygaster/squad-sdk/client",
        "@bradygaster/squad-sdk/resolution",
        "@bradygaster/squad-sdk/agents/personal"
    ];
    const packageRoot = path.join(sdk, "node_modules", "@bradygaster", "squad-sdk");
    for (const entryPoint of entryPoints) {
        const resolved = fileURLToPath(import.meta.resolve(entryPoint));
        assert.ok(resolved.startsWith(packageRoot + path.sep), entryPoint);
    }
    const [api, client, resolution, personal] = await Promise.all(entryPoints.map(name => import(name)));
    assert.equal(api.VERSION, "0.9.5-insider.1");
    assert.equal(typeof client.SquadClient, "function");
    assert.equal(typeof resolution.resolveSquadPaths, "function");
    assert.equal(api.resolveGlobalSquadPath, resolution.resolveGlobalSquadPath);
    assert.equal(api.resolvePersonalAgents, personal.resolvePersonalAgents);
    assert.equal(typeof personal.mergeSessionCast, "function");
});

function resolveLocked(from, name) {
    for (let parent = from; ; parent = path.posix.dirname(parent)) {
        if (parent === ".") parent = "";
        const key = `${parent ? `${parent}/` : ""}node_modules/${name}`;
        if (lock.packages[key]) return key;
        assert.notEqual(parent, "", `Missing locked dependency ${name} from ${from}`);
    }
}

function patchRunnerClosure() {
    const seen = new Set();
    function visit(key) {
        if (seen.has(key)) return;
        seen.add(key);
        const entry = lock.packages[key];
        for (const [name, range] of Object.entries({
            ...entry.dependencies, ...entry.optionalDependencies, ...entry.peerDependencies
        })) {
            const dependency = resolveLocked(key, name);
            assert.ok(semver.satisfies(lock.packages[dependency].version, range), dependency);
            visit(dependency);
        }
    }
    visit("node_modules/patch-package");
    return seen;
}

function fixture(t) {
    const base = path.join(root, "artifacts", "offline-sdk-tests");
    mkdirSync(base, { recursive: true });
    const directory = mkdtempSync(path.join(base, "packaging-"));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    return directory;
}

test("real offline npm production lifecycle omits dev, retains patch runner, applies patches and fails broken patches", t => {
    const directory = mkdtempSync(path.join(process.env.HOME, "npm-production-"));
    t.after(() => rmSync(directory, { recursive: true, force: true }));
    function npm(cwd, args, success = true) {
        const result = runOfflineNpm(cwd, args);
        assert.equal(result.error, undefined, result.error?.message);
        if (success) assert.equal(result.status, 0, result.stdout + result.stderr);
        else assert.notEqual(result.status, 0, "Broken postinstall patch must fail npm ci");
        return result;
    }
    function pack(name, content) {
        const target = path.join(directory, name);
        mkdirSync(target);
        writeFileSync(path.join(target, "package.json"), JSON.stringify({ name, version: "1.0.0" }));
        writeFileSync(path.join(target, "index.js"), content);
        const packed = JSON.parse(npm(target, ["pack", "--json", "--ignore-scripts"]).stdout);
        return path.join(target, packed[0].filename);
    }
    const production = pack("offline-production", 'module.exports = "before";\n');
    const development = pack("offline-development", 'module.exports = "dev";\n');

    // Bundle the real installed runner and its locked transitive closure, not a mock executable.
    const runner = path.join(directory, "runner");
    cpSync(path.join(sdk, "node_modules", "patch-package"), runner, { recursive: true });
    for (const key of patchRunnerClosure()) {
        if (key === "node_modules/patch-package") continue;
        const relative = key.replace(/^node_modules\/patch-package\//, "");
        const destination = path.join(runner, ...relative.split("/"));
        mkdirSync(path.dirname(destination), { recursive: true });
        cpSync(path.join(sdk, ...key.split("/")), destination, { recursive: true });
    }
    const runnerManifest = json(path.join(runner, "package.json"));
    runnerManifest.bundledDependencies = Object.keys(runnerManifest.dependencies);
    delete runnerManifest.devDependencies;
    writeFileSync(path.join(runner, "package.json"), JSON.stringify(runnerManifest));
    const runnerPack = JSON.parse(npm(runner, ["pack", "--json", "--ignore-scripts"]).stdout);
    const runnerTarball = path.join(runner, runnerPack[0].filename);

    const app = path.join(directory, "app");
    mkdirSync(path.join(app, "patches"), { recursive: true });
    const local = file => `file:${path.relative(app, file).split(path.sep).join("/")}`;
    writeFileSync(path.join(app, "package.json"), JSON.stringify({
        name: "offline-production-lifecycle", version: "1.0.0", private: true,
        scripts: { postinstall: manifest.scripts.postinstall },
        dependencies: { "offline-production": local(production), "patch-package": local(runnerTarball) },
        devDependencies: { "offline-development": local(development) }
    }));
    const patchPath = path.join(app, "patches", "offline-production+1.0.0.patch");
    const patch = [
        "diff --git a/node_modules/offline-production/index.js b/node_modules/offline-production/index.js",
        "index 1111111..2222222 100644",
        "--- a/node_modules/offline-production/index.js",
        "+++ b/node_modules/offline-production/index.js",
        "@@ -1 +1 @@",
        '-module.exports = "before";',
        '+module.exports = "patched";',
        ""
    ].join("\n");
    writeFileSync(patchPath, patch);
    npm(app, ["install", "--package-lock-only", "--ignore-scripts"]);
    const install = npm(app, ["ci", "--omit=dev", "--ignore-scripts=false", "--engine-strict"]);
    assert.match(install.stdout, /patch-package/);
    assert.equal(existsSync(path.join(app, "node_modules", "offline-development")), false);
    assert.equal(json(path.join(app, "node_modules", "patch-package", "package.json")).version, runnerManifest.version);
    assert.equal(readFileSync(path.join(app, "node_modules", "offline-production", "index.js"), "utf8"),
        'module.exports = "patched";\n');
    // npm ci starts from the same tarballs, so a broken patch cannot pass via an already-patched tree.
    writeFileSync(patchPath, patch.replace('-module.exports = "before";', '-module.exports = "never existed";'));
    const failure = npm(app, ["ci", "--omit=dev", "--ignore-scripts=false", "--engine-strict"], false);
    assert.match(failure.stdout + failure.stderr, /Failed to apply patch/);
    assert.equal(readFileSync(path.join(app, "node_modules", "offline-production", "index.js"), "utf8"),
        'module.exports = "before";\n');
});

test("root CLI is exactly locked and has no stale SDK patch lifecycle", () => {
    const pkg = json(path.join(root, "package.json"));
    const rootLock = json(path.join(root, "package-lock.json"));
    assert.equal(pkg.devDependencies["@bradygaster/squad-cli"], "0.12.0");
    assert.deepEqual(rootLock.packages[""].devDependencies, pkg.devDependencies);
    assert.deepEqual(rootLock.packages[""].dependencies, pkg.dependencies);
    assert.equal(rootLock.packages["node_modules/@bradygaster/squad-cli"].version, "0.12.0");
    assert.equal(rootLock.packages["node_modules/@bradygaster/squad-cli"].integrity,
        "sha512-EK4eaquow9jeByr/HGmXnsMDeRC+8iiJ0N9mYSDBMnZKD3hp4zP8BzE6F7TfC9El8jaAlXvofiCsUTUC+CNMyw==");
    assert.equal(rootLock.packages["node_modules/@bradygaster/squad-sdk"].version, "0.12.0");
    assert.equal(pkg.scripts?.postinstall, undefined);
    assert.ok(!rootLock.packages[""].hasInstallScript);
    assert.deepEqual(patchFiles(path.join(root, "patches")), []);
});

test("embedded manifest, lock and exact required patch set agree", () => {
    for (const field of ["dependencies", "devDependencies", "engines"])
        assert.deepEqual(lock.packages[""][field], manifest[field], field);
    assert.equal(manifest.dependencies["@bradygaster/squad-sdk"], "0.9.5-insider.1");
    assert.equal(manifest.scripts.postinstall, "patch-package --error-on-fail --error-on-warn");
    assert.equal(lock.packages[""].hasInstallScript, true);
    assert.deepEqual(patchFiles(path.join(sdk, "patches")),
        Object.entries(requiredPatches).map(([name, p]) => patchName(name, p.version)).sort());
    for (const [name, expected] of Object.entries(requiredPatches)) {
        const entry = lock.packages[`node_modules/${name}`];
        assert.equal(entry.version, expected.version);
        assert.ok(!entry.dev && !entry.devOptional);
        assert.equal(json(path.join(sdk, "node_modules", name, "package.json")).version, entry.version);
        const patch = readFileSync(path.join(sdk, "patches", patchName(name, entry.version)), "utf8");
        // Pin the reviewed hunks, not just filenames that could be blindly renamed.
        assert.equal(createHash("sha256").update(patch.replaceAll("\r\n", "\n")).digest("hex"), expected.hash);
        const effects = parsePatchFile(patch);
        assert.deepEqual(effects.map(e => e.path), expected.files.map(f => `node_modules/${name}/${f}`));
        assert.deepEqual(effects.map(e => e.hunks.length), expected.hunks);
    }
});

test("production pruning retains the entire patch runner dependency closure", () => {
    assert.equal(manifest.dependencies["patch-package"], "^8.0.1");
    assert.equal(manifest.devDependencies["patch-package"], undefined);
    const closure = patchRunnerClosure();
    assert.equal(closure.size, 56);
    for (const key of closure) {
        const entry = lock.packages[key];
        assert.ok(!entry.dev && !entry.devOptional && !entry.optional,
            `${key} must survive omission of dev and optional dependencies`);
        assert.equal(json(path.join(sdk, ...key.split("/"), "package.json")).version, entry.version, key);
    }
    assert.equal(lock.packages["node_modules/typescript"].dev, true);
    assert.equal(lock.packages["node_modules/eslint"].dev, true);
});

test("declared Node ranges reflect all locked engines, including production ESLint parsers", () => {
    for (const [directory, expected] of [[root, ">=22.12.0"], [sdk, "^22.13.0 || >=24"]]) {
        const pkg = json(path.join(directory, "package.json"));
        const packages = json(path.join(directory, "package-lock.json")).packages;
        assert.equal(pkg.engines.node, expected);
        assert.deepEqual(packages[""].engines, pkg.engines);
        for (const version of ["20.19.0", "22.5.0", "22.11.0", "22.12.0", "22.13.0", "22.22.1", "23.0.0", "24.0.0", "25.0.0"]) {
            const allAccept = Object.entries(packages).filter(([key]) => key)
                .every(([, entry]) => !entry.engines?.node || semver.satisfies(version, entry.engines.node));
            assert.equal(semver.satisfies(version, pkg.engines.node), allAccept, `${directory}: ${version}`);
        }
    }
    for (const name of ["eslint-scope", "eslint-visitor-keys", "espree"]) {
        const entry = lock.packages[`node_modules/${name}`];
        assert.ok(!entry.dev);
        assert.equal(entry.engines.node, "^20.19.0 || ^22.13.0 || >=24");
    }
});

for (const [name, expected] of Object.entries(requiredPatches)) {
    test(`${name}: exact hunks apply, survive packaging and reapply idempotently`, t => {
        const directory = fixture(t);
        const filename = patchName(name, expected.version);
        const patchFilePath = path.join(sdk, "patches", filename);
        const effects = parsePatchFile(readFileSync(patchFilePath, "utf8"));
        const originals = new Map();
        for (const effect of effects) {
            const source = path.join(sdk, ...effect.path.split("/"));
            const destination = path.join(directory, ...effect.path.split("/"));
            const content = readFileSync(source, "utf8");
            originals.set(source, content);
            mkdirSync(path.dirname(destination), { recursive: true });
            writeFileSync(destination, content);
            // Installed fixtures may be pristine or postinstall-patched; reverse only copies.
            try {
                executeEffects([effect], { cwd: directory, dryRun: true, bestEffort: false });
            } catch {
                executeEffects(reversePatch([effect]), { cwd: directory, dryRun: true, bestEffort: false });
                executeEffects(reversePatch([effect]), { cwd: directory, dryRun: false, bestEffort: false });
            }
        }
        const options = { patchFilePath, cwd: directory, reverse: false, bestEffort: false };
        assert.equal(applyPatch(options), true);
        const patched = effects.map(e => readFileSync(path.join(directory, ...e.path.split("/")), "utf8"));
        executeEffects(reversePatch(effects), { cwd: directory, dryRun: true, bestEffort: false });
        assert.equal(applyPatch(options), true);
        assert.deepEqual(effects.map(e => readFileSync(path.join(directory, ...e.path.split("/")), "utf8")), patched);

        // Simulate payload retention without running npm, TypeScript or any subprocess.
        const payload = path.join(directory, "payload");
        mkdirSync(payload);
        for (const file of ["package.json", "package-lock.json", "ollamaCompatProxy.mjs"])
            copyFileSync(path.join(sdk, file), path.join(payload, file));
        cpSync(path.join(sdk, "patches"), path.join(payload, "patches"), { recursive: true });
        cpSync(path.join(directory, "node_modules"), path.join(payload, "node_modules"), { recursive: true });
        for (const file of ["package.json", "package-lock.json", "ollamaCompatProxy.mjs"])
            assert.deepEqual(readFileSync(path.join(payload, file)), readFileSync(path.join(sdk, file)));
        for (const file of patchFiles(path.join(sdk, "patches")))
            assert.deepEqual(readFileSync(path.join(payload, "patches", file)), readFileSync(path.join(sdk, "patches", file)));
        assert.equal(applyPatch({ ...options, cwd: payload, patchFilePath: path.join(payload, "patches", filename) }), true);
        assert.deepEqual(effects.map(e => readFileSync(path.join(payload, ...e.path.split("/")), "utf8")), patched);

        if (name === "@github/copilot-sdk") {
            assert.ok(patched.every(text => text.includes('from "vscode-jsonrpc/node.js"')));
            assert.ok(patched.every(text => !text.includes('from "vscode-jsonrpc/node"')));
        } else {
            assert.ok(patched[1].includes("this.config.onAudioChunk?.(data, connId)"));
            assert.ok(patched[1].includes("this.server.listen(this.config.port, '0.0.0.0'"));
            assert.ok(patched[1].includes("broadcastEvent(event)"));
        }
        for (const [file, content] of originals) assert.equal(readFileSync(file, "utf8"), content);

        writeFileSync(path.join(directory, ...effects[0].path.split("/")), "incompatible fixture\n");
        assert.equal(applyPatch(options), false, "incompatible required patches must fail");
    });
}

test("installer stages reproducible build and production installs with lock, patches and runtime mjs", () => {
    const installer = readFileSync(path.join(root, "installer", "build-installer.ps1"), "utf8");
    const bundle = installer.slice(installer.indexOf('Write-Host "`n▶ Bundling Squad.SDK..."'),
        installer.indexOf("# 5. Compile installer"));
    assert.ok(bundle.length > 0);
    assert.doesNotMatch(bundle, /\bnpm install\b|Push-Location "\$root\\Squad\.SDK"|Copy-Item "node_modules"/);
    assert.match(bundle, /\$sdkBuild = Join-Path \$artifacts "sdk-build"/);
    assert.match(bundle, /\$sdkPayload = Join-Path \$artifacts "publish\\sdk"/);
    assert.match(bundle, /foreach \(\$destination in @\(\$sdkBuild, \$sdkPayload\)\)/);
    assert.match(bundle, /Copy-Item "\$sdkSource\\package\.json", "\$sdkSource\\package-lock\.json" -Destination \$destination/);
    assert.match(bundle, /Copy-Item "\$sdkSource\\patches" -Destination \$destination -Recurse/);
    assert.match(bundle, /Get-ChildItem -File -Filter "\*\.js" \| Copy-Item -Destination \$sdkPayload/);
    assert.match(bundle, /Get-ChildItem -LiteralPath \$sdkSource -File -Filter "\*\.mjs"/);
    assert.match(bundle, /JSON\.stringify\(actual\) !== JSON\.stringify\(expected\)/);
    assert.match(bundle, /SDK patch version mismatch/);
    assert.match(bundle, /Installed SDK package/);
    assert.match(bundle, /if \(\$LASTEXITCODE -ne 0\) \{ throw "SDK patch\/version validation failed/);
    const build = bundle.indexOf("Push-Location $sdkBuild");
    const compile = bundle.indexOf("npm run build");
    const production = bundle.indexOf("Push-Location $sdkPayload");
    assert.ok(build >= 0 && compile > build && production > compile);
    for (const [section, flags, destination] of [
        [bundle.slice(build, production), "--include=dev", "$sdkBuild"],
        [bundle.slice(production), "--omit=dev", "$sdkPayload"]
    ]) {
        assert.ok(section.includes(`npm ci ${flags} --ignore-scripts=false --engine-strict`));
        assert.match(section, /if \(\$LASTEXITCODE -ne 0\) \{ throw /);
        assert.ok(section.includes(`Assert-SdkPatchSet -SdkPath ${destination} -CheckInstalled`));
        assert.match(section, /finally\s*\{\s*Pop-Location/);
    }
});

test("installer supports fresh isolated staging and explicitly disables run-slot deployment", () => {
    const installer = readFileSync(path.join(root, "installer", "build-installer.ps1"), "utf8");
    const spec = readFileSync(path.join(root, "installer", "SquadDash.iss"), "utf8");
    assert.match(installer, /\[string\]\$StagingName = ""/);
    assert.match(installer, /if \(Test-Path -LiteralPath \$artifacts\) \{\s*throw "Named staging directory already exists/);
    assert.match(installer, /if \(-not \$StagingName\) \{\s*Remove-Item \$artifacts/);
    assert.equal((installer.match(/-p:EnableRunSlotDeployment=false/g) ?? []).length, 2);
    assert.match(installer, /"\/DArtifactsDirectory=\$artifacts"/);
    assert.match(spec, /OutputDir=\{#ArtifactsDirectory\}/);
    assert.equal((spec.match(/Source: "\{#ArtifactsDirectory\}\\publish\\/g) ?? []).length, 3);
});

test("installer's actual validator rejects missing patches, lock drift and installed drift offline", () => {
    const installer = readFileSync(path.join(root, "installer", "build-installer.ps1"), "utf8");
    const validator = installer.match(/\$validate = @'\r?\n([\s\S]*?)\r?\n'@/);
    assert.ok(validator, "installer must contain its offline patch/version validator");
    const patches = patchFiles(path.join(sdk, "patches"));
    function validate({ names = patches, packages = lock.packages, installed = {}, checkInstalled = true } = {}) {
        const fakeFs = {
            readdirSync: () => names,
            readFileSync: file => {
                if (path.basename(file) === "package-lock.json") return JSON.stringify({ packages });
                const relative = path.relative(path.join(sdk, "node_modules"), path.dirname(file));
                const name = relative.split(path.sep).join("/");
                return JSON.stringify({ version: installed[name] ?? lock.packages[`node_modules/${name}`].version });
            }
        };
        return runInNewContext(validator[1], {
            require: name => {
                if (name === "node:fs") return fakeFs;
                assert.equal(name, "node:path");
                return path;
            },
            process: { argv: ["node", sdk, checkInstalled ? "True" : "False"] }
        });
    }
    assert.doesNotThrow(() => validate());
    assert.doesNotThrow(() => validate({ checkInstalled: false }));
    assert.throws(() => validate({ names: [] }), /Required SDK patch set is missing/);
    assert.throws(() => validate({ names: [...patches, "@bradygaster+squad-sdk+0.10.0.patch"] }), /unexpected versions/);
    assert.throws(() => validate({
        packages: { ...lock.packages, "node_modules/@github/copilot-sdk": { version: "0.1.33" } }
    }), /SDK patch version mismatch/);
    for (const name of [...Object.keys(requiredPatches), "patch-package"])
        assert.throws(() => validate({ installed: { [name]: "99.0.0" } }), /does not match package-lock/);
});

for (const scenario of ["valid", "missing package", "incompatible content", "version drift"]) {
    test(`production patch runner fails closed: ${scenario}`, t => {
        const directory = fixture(t);
        copyFileSync(path.join(sdk, "package.json"), path.join(directory, "package.json"));
        cpSync(path.join(sdk, "patches"), path.join(directory, "patches"), { recursive: true });
        for (const [name, expected] of Object.entries(requiredPatches)) {
            const packageDirectory = path.join(directory, "node_modules", name);
            mkdirSync(packageDirectory, { recursive: true });
            copyFileSync(path.join(sdk, "node_modules", name, "package.json"), path.join(packageDirectory, "package.json"));
            for (const file of expected.files) {
                const destination = path.join(packageDirectory, ...file.split("/"));
                mkdirSync(path.dirname(destination), { recursive: true });
                copyFileSync(path.join(sdk, "node_modules", name, ...file.split("/")), destination);
            }
        }
        const target = path.join(directory, "node_modules", "@github", "copilot-sdk");
        if (scenario === "missing package") rmSync(target, { recursive: true });
        if (scenario === "incompatible content")
            writeFileSync(path.join(target, "dist", "session.js"), "incompatible fixture\n");
        if (scenario === "version drift") {
            const pkg = json(path.join(target, "package.json"));
            pkg.version = "0.1.33";
            writeFileSync(path.join(target, "package.json"), JSON.stringify(pkg));
        }
        const cwd = process.cwd();
        const nodeEnv = process.env.NODE_ENV;
        const exit = new Error("intercepted patch-package exit");
        let status;
        const exitMock = t.mock.method(process, "exit", code => { status = code; throw exit; });
        const messages = [];
        const logMock = t.mock.method(console, "log", (...args) => messages.push(args.join(" ")));
        try {
            process.chdir(directory);
            process.env.NODE_ENV = "production";
            assert.throws(() => applyPatchesForApp({
                appPath: directory,
                patchDir: "patches",
                reverse: false,
                bestEffort: false,
                shouldExitWithError: manifest.scripts.postinstall.includes("--error-on-fail"),
                shouldExitWithWarning: manifest.scripts.postinstall.includes("--error-on-warn")
            }), error => error === exit);
            assert.equal(status, scenario === "valid" ? 0 : 1, messages.join("\n"));
            if (scenario === "missing package") assert.match(messages.join("\n"), /not present/);
            if (scenario === "incompatible content") assert.match(messages.join("\n"), /Failed to apply patch/);
            if (scenario === "version drift") assert.match(messages.join("\n"), /version mismatch/);
        } finally {
            process.chdir(cwd);
            if (nodeEnv === undefined) delete process.env.NODE_ENV;
            else process.env.NODE_ENV = nodeEnv;
            exitMock.mock.restore();
            logMock.mock.restore();
        }
    });
}
