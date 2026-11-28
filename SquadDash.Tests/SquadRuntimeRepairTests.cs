using System.IO;
using System.Text;
using System.Text.Json.Nodes;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class SquadRuntimeRepairTests {
    private const string Rpc = @"node_modules\vscode-jsonrpc\package.json";
    private const string Copilot = @"node_modules\@github\copilot-sdk\package.json";
    private const string Session = @"node_modules\@github\copilot-sdk\dist\session.js";
    private const string Declaration = @"node_modules\@github\copilot-sdk\dist\session.d.ts";
    private const string Js = """
        import { ConnectionError, ResponseError } from "vscode-jsonrpc/node";
        import { createSessionRpc } from "./generated/rpc.js";
        // Preserve unrelated string literals, even when they mention the old module.
        const example = "vscode-jsonrpc/node";

        """;
    private const string Dts = """
        /**
         * Copilot Session - represents a single conversation session with the Copilot CLI.
         * @module session
         */
        import type { MessageConnection } from "vscode-jsonrpc/node";
        import { createSessionRpc } from "./generated/rpc.js";
        export declare class CopilotSession {}

        """;

    [Test]
    public void Repair_MissingDependenciesIsFailure() {
        using var fixture = new RepairFixture(populate: false);
        var result = fixture.Repair();
        Assert.That(result.Success, Is.False);
        Assert.That(result.Message, Does.Contain("dependencies were not found"));
    }

    [TestCase("\n", false)]
    [TestCase("\r\n", false)]
    [TestCase("\n", true)]
    [TestCase("\r\n", true)]
    public void Repair_ExactLockedShapesPreserveOtherBytesAndAreIdempotent(string newline, bool bom) {
        using var fixture = new RepairFixture();
        foreach (var file in new[] { Rpc, Session, Declaration }) {
            var text = File.ReadAllText(fixture.Path(file)).Replace("\r\n", "\n").Replace("\n", newline);
            fixture.Write(file, (bom ? "\uFEFF" : "") + text);
        }
        var rpcBefore = File.ReadAllText(fixture.Path(Rpc));
        var jsBefore = File.ReadAllText(fixture.Path(Session));
        var dtsBefore = File.ReadAllText(fixture.Path(Declaration));
        var evidence = new[] { "package-lock.json", Copilot }.ToDictionary(file => file, file => File.ReadAllBytes(fixture.Path(file)));

        var first = fixture.Repair();
        Assert.That(first.Success, Is.True, first.Message);
        var rpc = File.ReadAllText(fixture.Path(Rpc));
        var exports = JsonNode.Parse(rpc)!["exports"]!;
        Assert.Multiple(() => {
            Assert.That(first.StandardOutput, Does.Contain("Repairable:").And.Contain("Repaired:"));
            Assert.That(exports["./node.js"]!["node"]!.GetValue<string>(), Is.EqualTo("./lib/node/main.js"));
            Assert.That(rpc[..rpcBefore.LastIndexOf('}')], Is.EqualTo(rpcBefore[..rpcBefore.LastIndexOf('}')]));
            Assert.That(File.ReadAllText(fixture.Path(Session)), Is.EqualTo(
                jsBefore.Replace("from \"vscode-jsonrpc/node\";", "from \"vscode-jsonrpc/node.js\";")));
            Assert.That(File.ReadAllText(fixture.Path(Declaration)), Is.EqualTo(
                dtsBefore.Replace("from \"vscode-jsonrpc/node\";", "from \"vscode-jsonrpc/node.js\";")));
            foreach (var file in new[] { Rpc, Session, Declaration })
                Assert.That(File.ReadAllBytes(fixture.Path(file)).AsSpan().StartsWith(new byte[] { 0xef, 0xbb, 0xbf }), Is.EqualTo(bom));
            foreach (var (file, bytes) in evidence)
                Assert.That(File.ReadAllBytes(fixture.Path(file)), Is.EqualTo(bytes));
        });
        var snapshot = fixture.Snapshot();
        var timestamps = snapshot.Keys.ToDictionary(file => file, file => File.GetLastWriteTimeUtc(fixture.Path(file)));
        var second = fixture.Repair();
        Assert.That(second.Success, Is.True, second.Message);
        Assert.That(second.StandardOutput, Does.Contain("Already repaired:").And.Not.Contain("Repairable:"));
        fixture.AssertUnchanged(snapshot);
        foreach (var (file, timestamp) in timestamps)
            Assert.That(File.GetLastWriteTimeUtc(fixture.Path(file)), Is.EqualTo(timestamp));
    }

    [TestCase("9.0.2", "1.0.11")]
    [TestCase("9.1.0", "2.0.0")]
    [TestCase("8.2.2", "0.1.33")]
    [TestCase("8.2.1-custom.1", "0.1.32-custom.1")]
    [TestCase("8.2.1+custom", "0.1.32+custom")]
    public void Repair_UnallowlistedVersionsAreByteIdentical(string rpcVersion, string copilotVersion) {
        using var fixture = new RepairFixture(rpcVersion, copilotVersion);
        fixture.Write(Rpc, $$$"""{"name":"vscode-jsonrpc","version":"{{{rpcVersion}}}","exports":{"./custom":"./custom.js"}}""");
        File.WriteAllBytes(fixture.Path(Session), [0xff, 0x00, 0xfe]);
        File.Delete(fixture.Path(Declaration));
        var snapshot = fixture.Snapshot();
        var result = fixture.Repair();
        Assert.That(result.Success, Is.True, result.Message);
        Assert.That(result.StandardOutput, Does.Contain("Unaffected by this repair:").And.Contain("compatibility not assessed").And.Not.Contain("Repaired:"));
        fixture.AssertUnchanged(snapshot);
    }

    [Test]
    public void Repair_EachDependencyHasItsOwnVersionGate() {
        using var fixture = new RepairFixture("9.0.2", "0.1.32");
        var rpcBefore = File.ReadAllBytes(fixture.Path(Rpc));
        var result = fixture.Repair();
        Assert.That(result.Success, Is.True, result.Message);
        Assert.That(File.ReadAllBytes(fixture.Path(Rpc)), Is.EqualTo(rpcBefore));
        Assert.That(File.ReadAllText(fixture.Path(Session)), Does.Contain("from \"vscode-jsonrpc/node.js\""));
    }

    [TestCase("package-lock.json")]
    [TestCase(Rpc)]
    [TestCase(Copilot)]
    [TestCase(Session)]
    [TestCase(Declaration)]
    public void Repair_MissingRequiredEvidenceOrBundleFileFailsWithoutAnyWrites(string file) {
        using var fixture = new RepairFixture();
        File.Delete(fixture.Path(file));
        var snapshot = fixture.Snapshot();
        var result = fixture.Repair();
        Assert.That(result.Success, Is.False);
        Assert.That(result.Message, Does.Contain(System.IO.Path.GetFileName(file)));
        fixture.AssertUnchanged(snapshot);
    }

    [TestCase("package-lock.json", "{}")]
    [TestCase("package-lock.json", "not json")]
    [TestCase("package-lock.json", """{"lockfileVersion":1,"packages":{}}""")]
    [TestCase("package-lock.json", """{"lockfileVersion":3,"packages":{}}""")]
    [TestCase(Rpc, """{"name":"vscode-jsonrpc","version":"8.2.1","version":"9.0.2"}""")]
    [TestCase(Rpc, """{"name":"vscode-jsonrpc","version":"8.2.1","exports":{"./node":null,"./node.js":null}}""")]
    [TestCase(Rpc, """{"name":"vscode-jsonrpc","version":"8.2.1","exports":{".":"./custom.js"}}""")]
    [TestCase(Rpc, """{"name":"vscode-jsonrpc","version":"8.2.1","main":"./custom.js"}""")]
    [TestCase(Rpc, """{"name":"vscode-jsonrpc","version":"9.0.2"}""")]
    [TestCase(Copilot, """{"name":"@github/copilot-sdk","version":"0.1.33"}""")]
    [TestCase(Copilot, """{"name":"@github/copilot-sdk"}""")]
    [TestCase(Copilot, """{"name":"@github/copilot-sdk","version":"unknown"}""")]
    [TestCase(Session, "import rpc from \"vscode-jsonrpc/node\";\n")]
    [TestCase(Session, "// import { ConnectionError, ResponseError } from \"vscode-jsonrpc/node\";\n")]
    [TestCase(Session, "unrecognized source without any matching import")]
    [TestCase(Session, "import rpc from \"vscode-jsonrpc/node.js\";\n")]
    [TestCase(Declaration, "unrecognized declaration")]
    public void Repair_UnknownShapesAreFailuresNotFalseAlreadyRepaired(string file, string content) {
        using var fixture = new RepairFixture();
        fixture.Write(file, content);
        var snapshot = fixture.Snapshot();
        var result = fixture.Repair();
        Assert.That(result.Success, Is.False, result.StandardOutput);
        Assert.That(result.Message, Does.Contain("compatibility repair failed"));
        fixture.AssertUnchanged(snapshot);
    }

    [TestCase("package-lock.json")]
    [TestCase(Rpc)]
    [TestCase(Session)]
    public void Repair_InvalidUtf8FailsWithoutLossyReencoding(string file) {
        using var fixture = new RepairFixture();
        File.WriteAllBytes(fixture.Path(file), [0xff, 0x00, 0xfe]);
        var snapshot = fixture.Snapshot();
        var result = fixture.Repair();
        Assert.That(result.Success, Is.False);
        fixture.AssertUnchanged(snapshot);
    }

    [TestCase(".squaddash-repair.new")]
    [TestCase(".squaddash-repair.bak")]
    public void Repair_InterruptedRepairRetainsRecoveryEvidence(string suffix) {
        using var fixture = new RepairFixture();
        fixture.Write(Session + suffix, "previous recovery evidence");
        var snapshot = fixture.Snapshot();
        var result = fixture.Repair();
        Assert.That(result.Success, Is.False);
        Assert.That(result.Message, Does.Contain("Interrupted repair").And.Contain(suffix));
        fixture.AssertUnchanged(snapshot);
    }

    [Test]
    public void Repair_ReplaceFailureRollsBackEarlierBundleWrites() {
        using var fixture = new RepairFixture();
        var snapshot = fixture.Snapshot();
        using (var heldFile = new FileStream(fixture.Path(Session), FileMode.Open, FileAccess.Read, FileShare.Read)) {
            var result = fixture.Repair();
            Assert.That(result.Success, Is.False);
            Assert.That(result.Message, Does.Contain("compatibility repair failed"));
        }
        fixture.AssertUnchanged(snapshot);
    }

    [Test]
    public void Repair_RecognizesMixedAlreadyRepairedAndBrokenBundle() {
        using var fixture = new RepairFixture();
        fixture.Write(Session, Js.Replace("from \"vscode-jsonrpc/node\";", "from \"vscode-jsonrpc/node.js\";"));
        var original = File.ReadAllBytes(fixture.Path(Session));
        var result = fixture.Repair();
        Assert.That(result.Success, Is.True, result.Message);
        Assert.That(result.StandardOutput, Does.Contain("Already repaired:").And.Contain("Repairable:"));
        Assert.That(File.ReadAllBytes(fixture.Path(Session)), Is.EqualTo(original));
    }

    private sealed class RepairFixture : IDisposable {
        private readonly string root = System.IO.Path.GetFullPath(System.IO.Path.Combine(
            "artifacts", "compatibility-repair-tests", Guid.NewGuid().ToString("N")));

        public RepairFixture(string rpcVersion = "8.2.1", string copilotVersion = "0.1.32", bool populate = true) {
            Directory.CreateDirectory(root);
            if (!populate) return;
            Write("package-lock.json", $$$"""
                {"lockfileVersion":3,"packages":{
                  "node_modules/vscode-jsonrpc":{"version":"{{{rpcVersion}}}"},
                  "node_modules/@github/copilot-sdk":{"version":"{{{copilotVersion}}}"}
                }}
                """);
            // Raw 8.2.1 shape from the root's nested locked vscode-jsonrpc fixture;
            // import shapes come from the versioned embedded Copilot patch.
            Write(Rpc, $$"""
                {
                  "name": "vscode-jsonrpc", "version": "{{rpcVersion}}",
                  "main": "./lib/node/main.js",
                  "browser": {"./lib/node/main.js":"./lib/browser/main.js"},
                  "typings": "./lib/common/api.d.ts",
                  "customMetadata": "preserve exactly \u003E ☃"
                }

                """);
            Write(Copilot, $$"""{"name":"@github/copilot-sdk","version":"{{copilotVersion}}"}""");
            Write(Session, Js);
            Write(Declaration, Dts);
            Write(@"node_modules\unrelated\package.json", """{ "bytes" : "untouched" }""");
        }

        public string Path(string relative) => System.IO.Path.Combine(root, relative);
        public void Write(string relative, string content) {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path(relative))!);
            File.WriteAllText(Path(relative), content, new UTF8Encoding(false));
        }
        public SquadCommandResult Repair() => SquadRuntimeCompatibility.Repair(root, "Fixture bundle");
        public Dictionary<string, byte[]> Snapshot() => Directory.GetFiles(root, "*", SearchOption.AllDirectories)
            .ToDictionary(file => System.IO.Path.GetRelativePath(root, file), File.ReadAllBytes);
        public void AssertUnchanged(Dictionary<string, byte[]> snapshot) {
            var after = Snapshot();
            Assert.That(after.Keys, Is.EquivalentTo(snapshot.Keys), "No leftover staging files or lost recovery evidence");
            foreach (var (file, bytes) in snapshot)
                Assert.That(after[file], Is.EqualTo(bytes), file);
        }
        public void Dispose() => Directory.Delete(root, recursive: true);
    }
}
