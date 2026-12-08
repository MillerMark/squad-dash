using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class SquadReleaseReviewInventoryTests {
    private const string FixturePath = @"SquadDash.Tests\Fixtures\SquadCompatibility\";
    private static readonly string[] SmokeRequirements = [
        "sdk-smoke-consent", "sdk-smoke-open", "sdk-smoke-response", "sdk-smoke-delegation",
        "sdk-smoke-transcript", "sdk-smoke-continuation", "sdk-smoke-closure"
    ];
    private static readonly string[] ReleaseRequirements = [
        "release-hosted-session", "release-legacy-personal", "release-v2-personal-hidden",
        "release-casting-guidance", "release-upgrade-recovery", "release-remote-control"
    ];
    private static readonly string[] MissingPrerequisites = [
        "exact-artifacts-and-producer-captures", "isolated-profile-live-procedure",
        "full-authenticated-and-native-contracts", "upgrade-release-artifact-and-ui-boundaries",
        "current-composed-build-and-release-freshness", "release-approval-and-default-promotion"
    ];
    private static readonly Dictionary<string, string> MandatoryEvidence = new(StringComparer.Ordinal) {
        ["task001-contract"] = FixturePath + "compatibility-fixture-contract.v1.json",
        ["synthetic-layouts"] = FixturePath + "layouts.v1.json",
        ["task001-offline"] = FixturePath + "offline-characterization.v1.json",
        ["sdk-offline"] = FixturePath + "sdk-offline-contract-report.v1.json",
        ["sdk-inspection"] = FixturePath + "sdk-spike-inspection.v1.json",
        ["upgrade-output"] = FixturePath + "upgrade-dry-run.v1.json",
        ["step009-contract-tests"] = @"SquadDash.Tests\WorkspaceUpgradeSafetyContractTests.cs",
        ["step009-lifecycle-tests"] = @"SquadDash.Tests\WorkspaceUpgradeLifecycleCharacterizationTests.cs"
    };

    private static string RepositoryRoot {
        get {
            for (var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
                 directory is not null; directory = directory.Parent) {
                if (File.Exists(Path.Combine(directory.FullName, FixturePath, "release-manual-review-kit.v1.json")))
                    return directory.FullName;
            }
            throw new DirectoryNotFoundException("Release-review fixture source checkout is required.");
        }
    }

    private static JsonNode Read(string relativePath) =>
        JsonNode.Parse(File.ReadAllText(Path.Combine(RepositoryRoot, relativePath)))!;

    private static JsonNode ReadInventory() => Read(FixturePath + "release-manual-review-kit.v1.json");
    private static string Text(JsonNode node, string key) => node[key]!.GetValue<string>();
    private static JsonNode[] Rows(JsonNode node, string key) => node[key]!.AsArray().Select(row => row!).ToArray();
    private static string[] Strings(JsonNode node, string key) =>
        node[key]!.AsArray().Select(value => value!.GetValue<string>()).ToArray();

    [Test]
    public void ReviewInventory_PreservesNonRunnableDeferredReleaseAndConsentBoundaries() {
        var kit = ReadInventory();
        Assert.That(UnsupportedClaims(kit), Is.Empty);
        Assert.That(kit["schemaVersion"]!.GetValue<int>(), Is.EqualTo(1));
        Assert.That(Text(kit, "outputId"), Is.EqualTo("release-manual-review-kit"));
        Assert.That(Text(kit, "branch"), Is.EqualTo("compatibility/squad-012-through-2x"));

        var authorization = kit["authorization"]!;
        foreach (var key in new[] { "additionalLiveChecks", "defaultPromotion", "dependencyOrPinChanges", "sdkRemedy" })
            Assert.That(authorization[key]!.GetValue<bool>(), Is.False, key);
        Assert.That(Strings(authorization, "excludedOperations"), Is.EquivalentTo(new[] {
            "Recreating the rejected VM or multi-version procedure",
            "Requesting additional live checks under smoke consent",
            "Provisioning accounts, credentials or isolated authentication",
            "Acquiring, downloading or installing versions",
            "Launching the app, real Squad CLI, squad upgrade --help, network, authentication or model calls",
            "Changing exposure, listener or token policy",
            "Exercising migration or remote control",
            "External agent hosts and experimental backends"
        }));

        var gate = kit["deferredReleaseGate"]!;
        Assert.That(Text(gate, "gateId"), Is.EqualTo("SQUADCOMPAT-20261124-GATE-002"));
        Assert.That(Text(gate, "planRecordedStatus"), Is.EqualTo("pending"));
        Assert.That(Rows(gate, "requirements").Select(row => Text(row, "requirementId")),
            Is.EquivalentTo(ReleaseRequirements));
        foreach (var row in Rows(gate, "requirements"))
            Assert.That(Text(row, "boundary"), Is.Not.Empty, Text(row, "requirementId"));
        Assert.That(Text(gate, "prerequisite"), Does.Contain("Separately approved revision"));
        Assert.That(Text(Rows(gate, "requirements").Single(row =>
            Text(row, "requirementId") == "release-remote-control"), "boundary"),
            Does.Contain("unchanged security/exposure").And.Contain("No external-host management or experimental backend"));
        Assert.That(kit["provenance"]!["currentTestCandidate"]!["smokeEvidenceAppliesToCurrentCandidate"]!
            .GetValue<bool>(), Is.False, "Offline/build evidence cannot refresh the historical human attestation.");
    }

    [Test]
    public void AcceptedSmoke_HasExactlySevenDatedApprovalsBoundToHistoricalIdentityAndEvidence() {
        var kit = ReadInventory();
        Assert.That(UnsupportedClaims(kit), Is.Empty);
        var smoke = kit["acceptedSmoke"]!;
        Assert.That(Text(smoke, "gateId"), Is.EqualTo("SQUADCOMPAT-20261124-GATE-001"));
        Assert.That(Text(smoke, "ownerTaskId"), Is.EqualTo("SQUADCOMPAT-20261124-007"));
        Assert.That(Text(smoke, "proofType"), Is.EqualTo("human-observation"));
        Assert.That(Text(smoke, "observer"), Is.EqualTo("Mark003 (@MillerMark)"));
        Assert.That(Text(smoke, "reviewTarget"),
            Is.EqualTo("v1:5A4B0660694E5DFB8F08C85A6CE181F150BB8885E5F6E001B215604BCEDB9DF7"));
        Assert.That(Text(smoke, "attestationSource"),
            Is.EqualTo(@".squad\plans\SQUADCOMPAT-20261124.json: approvalGates[gateId=SQUADCOMPAT-20261124-GATE-001].humanReviewSelections and proofEvidence"));
        Assert.That(Text(smoke, "preparationRevision"), Is.EqualTo("56b3fe1e96b8d522"));
        Assert.That(Text(smoke, "ownershipId"), Is.EqualTo("95f142bd-ed95-4f70-b2e0-124716ed6a55"));
        Assert.That(Text(smoke["activeCli"]!, "selection"), Is.EqualTo("GlobalNpm"));
        Assert.That(Text(smoke["activeCli"]!, "distribution"), Is.EqualTo("npm"));
        Assert.That(Text(smoke["activeCli"]!, "package"), Is.EqualTo("@bradygaster/squad-cli"));
        Assert.That(Text(smoke, "desiredTask001Cli"), Is.EqualTo("0.13.1"));
        Assert.That(smoke["satisfiesTask001Exact013Row"]!.GetValue<bool>(), Is.False);
        Assert.That(smoke["workspace"]!["producerVersion"], Is.Null);
        Assert.That(Rows(smoke, "observations").Select(row => Text(row, "requirementId")),
            Is.EquivalentTo(SmokeRequirements));
        var resolvedAt = DateTimeOffset.Parse(Text(smoke, "resolvedAt"));
        foreach (var row in Rows(smoke, "observations")) {
            Assert.That(DateTimeOffset.Parse(Text(row, "updatedAt")), Is.LessThanOrEqualTo(resolvedAt));
            Assert.That(Text(row, "claim"), Is.Not.Empty);
        }
        Assert.That(Strings(smoke, "preparationEvidenceIds"), Is.EquivalentTo(new[] {
            "smoke-current-manifest", "smoke-current-inbox", "smoke-current-verification"
        }));
        Assert.That(Text(smoke["fullIdentityIndex"]!, "evidenceId"), Is.EqualTo("smoke-current-manifest"));
        var identities = Rows(smoke, "recordedArtifactIdentities").ToDictionary(row => Text(row, "role"));
        Assert.That(Text(identities["prepared-executable"], "sha256"),
            Is.EqualTo("7fc0b9507e249efa3acbd538b19c1032cf25708395bd24c55c43571586ef49cc"));
        Assert.That(Text(identities["prepared-managed-assembly"], "sha256"),
            Is.EqualTo("ced71fb475c6f99f8213d048a3d9dc276c852e50da3812e5e41b1ea7099a6d6f"));
        foreach (var identity in identities.Values)
            Assert.That(Text(identity, "sha256"), Does.Match("^[0-9a-f]{64}$"));
    }

    [Test]
    public void MissingPrerequisites_AndHistoricalFailuresCannotBeFilledBySmokeOrSyntheticEvidence() {
        var kit = ReadInventory();
        Assert.That(UnsupportedClaims(kit), Is.Empty);
        var missing = Rows(kit, "missingPrerequisites");
        Assert.That(missing.Select(row => Text(row, "id")), Is.EquivalentTo(MissingPrerequisites));
        foreach (var row in missing) {
            Assert.That(Strings(row, "ownerTaskIds"), Is.Not.Empty);
            Assert.That(Strings(row, "downstreamTaskIds"), Is.Not.Empty);
            Assert.That(Text(row, "reason"), Is.Not.Empty);
            Assert.That(Text(row, "resolutionBoundary"), Is.Not.Empty);
        }

        var contract = Read(MandatoryEvidence["task001-contract"]);
        var artifacts = Rows(kit["task001ExactArtifacts"]!, "rows");
        Assert.That(artifacts.Select(row => Text(row, "id")),
            Is.EquivalentTo(Rows(contract, "artifacts").Select(row => Text(row, "id"))));
        foreach (var row in artifacts) {
            var original = Rows(contract, "artifacts").Single(item => Text(item, "id") == Text(row, "id"));
            foreach (var field in new[] {
                "version", "distribution", "requestedLane", "treeFileCount", "treeSha256",
                "packageJsonSha256", "entryPointSha256", "releaseArchiveSha256", "artifactSha256"
            })
                Assert.That(JsonNode.DeepEquals(row[field], original[field]), Is.True, $"{Text(row, "id")}.{field}");
            Assert.That(row["workspaceProducerCapture"], Is.Null);
            Assert.That(Text(row, "status"), Is.EqualTo(Text(row, "id") == "embedded-sdk"
                ? "fixed-pin-offline-and-bounded-smoke-only" : Text(original, "status")));
        }

        var mismatch = kit["knownSdkMismatch"]!;
        var report = Read(MandatoryEvidence["sdk-offline"]);
        var failed = Rows(report, "contracts").Single(row => Text(row, "id") == Text(mismatch, "contractId"));
        Assert.That(Text(failed, "status"), Is.EqualTo("failed"));
        Assert.That(Text(mismatch, "status"), Is.EqualTo("failed-contract-preserved"));
        Assert.That(Text(mismatch, "sdk"), Is.EqualTo(Text(report["scope"]!, "fixedSdk")));
        var historical = kit["historicalTraceInventory"]!;
        Assert.That(Text(historical, "qualification"), Is.EqualTo("blocked-not-executed"));
        foreach (var name in new[] { "outcomes", "cliIdentityOutcomes" }) {
            var counts = historical[name]!;
            Assert.That(counts["passed"]!.GetValue<int>(), Is.Zero);
            Assert.That(counts["total"]!.GetValue<int>(), Is.EqualTo(
                counts["blocked"]!.GetValue<int>() + (counts["unexecuted"]?.GetValue<int>() ?? 0)));
        }
        Assert.That(historical["combinedRows"]!.GetValue<int>(), Is.EqualTo(
            historical["outcomes"]!["total"]!.GetValue<int>() + historical["cliIdentityOutcomes"]!["total"]!.GetValue<int>()));
        foreach (var row in Rows(kit, "downstreamHandoff").Where(row =>
            Text(row, "taskId") is "SQUADCOMPAT-20261124-012" or "SQUADCOMPAT-20261124-013"))
            Assert.That(Text(row, "disposition"), Is.EqualTo("deferred-blocked"));
    }

    [Test]
    public void EvidenceReferences_ResolveAndLocalBytesMatchRecordedSha256WithoutRequiringIgnoredArtifacts() {
        var kit = ReadInventory();
        var inventory = Rows(kit, "inventory");
        Assert.That(inventory.Select(row => Text(row, "id")), Is.Unique);
        Assert.That(inventory.Select(row => Text(row, "path")), Is.Unique);
        var byId = inventory.ToDictionary(row => Text(row, "id"));
        foreach (var (id, path) in MandatoryEvidence) {
            Assert.That(byId.ContainsKey(id), Is.True, $"Missing mandatory evidence {id}");
            Assert.That(Text(byId[id], "path"), Is.EqualTo(path), id);
            Assert.That(File.Exists(Path.Combine(RepositoryRoot, path)), Is.True, path);
        }
        foreach (var reference in EvidenceReferences(kit))
            Assert.That(byId.ContainsKey(reference), Is.True, $"Dangling evidence reference: {reference}");

        foreach (var row in inventory) {
            var relativePath = Text(row, "path");
            Assert.That(Text(row, "sha256"), Does.Match("^[0-9a-f]{64}$"), relativePath);
            var path = Path.GetFullPath(Path.Combine(RepositoryRoot, relativePath));
            Assert.That(path.StartsWith(RepositoryRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase),
                Is.True, "Only repository-local evidence may be read.");
            var mandatory = MandatoryEvidence.ContainsKey(Text(row, "id"));
            if (!mandatory) {
                Assert.That(relativePath, Does.StartWith(@"artifacts\sdk-live-spike\"));
                if (!File.Exists(path)) continue; // Ignored historical artifacts need not exist in a clean checkout.
            }
            Assert.That(MatchesRecordedBytes(File.ReadAllBytes(path), row, allowCheckoutNewlines: mandatory),
                Is.True, $"Evidence bytes/hash changed: {relativePath}");
        }
    }

    [Test]
    public void EvidenceHash_AllowsTrackedCheckoutNewlinesButRejectsChangedContentAndOptionalRawByteDrift() {
        var row = Rows(ReadInventory(), "inventory").Single(item => Text(item, "id") == "synthetic-layouts");
        var bytes = File.ReadAllBytes(Path.Combine(RepositoryRoot, MandatoryEvidence["synthetic-layouts"]));
        var lf = Encoding.UTF8.GetString(bytes).Replace("\r\n", "\n");
        var variants = new[] { Encoding.UTF8.GetBytes(lf), Encoding.UTF8.GetBytes(lf.Replace("\n", "\r\n")) };
        foreach (var variant in variants) {
            Assert.That(MatchesRecordedBytes(variant, row, allowCheckoutNewlines: true), Is.True);
            Assert.That(MatchesRecordedBytes(variant, row, allowCheckoutNewlines: false),
                Is.EqualTo(Convert.ToHexString(SHA256.HashData(variant))
                    .Equals(Text(row, "sha256"), StringComparison.OrdinalIgnoreCase)));
            var corrupted = (byte[])variant.Clone();
            corrupted[0] ^= 1;
            Assert.That(MatchesRecordedBytes(corrupted, row, allowCheckoutNewlines: true), Is.False);
        }
    }

    [TestCase("release-qualified")]
    [TestCase("gate-passed")]
    [TestCase("requirement-passed")]
    [TestCase("prerequisite-passed")]
    [TestCase("different-cli")]
    [TestCase("different-sdk")]
    [TestCase("different-build")]
    [TestCase("different-candidate")]
    [TestCase("unattested-observation")]
    [TestCase("missing-preparation-evidence")]
    public void UnsupportedPassMutation_IsRejectedByTheSameEvidenceRules(string mutation) {
        var kit = ReadInventory();
        Assert.That(UnsupportedClaims(kit), Is.Empty, "The unmodified production evidence must be accepted first.");
        var changed = kit.DeepClone();
        switch (mutation) {
            case "release-qualified": changed["releaseQualified"] = true; break;
            case "gate-passed": changed["deferredReleaseGate"]!["passed"] = true; break;
            case "requirement-passed": changed["deferredReleaseGate"]!["requirements"]![0]!["status"] = "passed"; break;
            case "prerequisite-passed": changed["missingPrerequisites"]![0]!["status"] = "passed"; break;
            case "different-cli": changed["acceptedSmoke"]!["activeCli"]!["version"] = "0.13.1"; break;
            case "different-sdk": changed["acceptedSmoke"]!["embeddedSdk"] = "2.0.0"; break;
            case "different-build": changed["acceptedSmoke"]!["buildVersion"] = "unobserved-build"; break;
            case "different-candidate": changed["acceptedSmoke"]!["candidateCommit"] = new string('0', 40); break;
            case "unattested-observation": changed["acceptedSmoke"]!["observations"]![0]!["answer"] = "no"; break;
            case "missing-preparation-evidence": changed["acceptedSmoke"]!["preparationEvidenceIds"]![0] = "invented-evidence"; break;
            default: throw new ArgumentOutOfRangeException(nameof(mutation));
        }
        Assert.That(UnsupportedClaims(changed), Is.Not.Empty, $"Unsupported claim escaped detection: {mutation}");
        Assert.That(UnsupportedClaims(kit), Is.Empty, "Mutation must not alter preserved evidence.");
    }

    private static List<string> UnsupportedClaims(JsonNode kit) {
        var errors = new List<string>();
        foreach (var key in new[] { "runnable", "releaseQualified" })
            if (kit[key]!.GetValue<bool>()) errors.Add(key);
        var gate = kit["deferredReleaseGate"]!;
        if (gate["passed"]!.GetValue<bool>() || gate["observationsSuppliedBySmoke"]!.GetValue<bool>() ||
            Text(gate, "effectiveReadiness") != "deferred-blocked") errors.Add("release gate");
        foreach (var row in Rows(gate, "requirements"))
            if (Text(row, "status") != "deferred-blocked") errors.Add(Text(row, "requirementId"));
        foreach (var row in Rows(kit, "missingPrerequisites")) {
            var status = Text(row, "status");
            if (status is not ("blocked" or "deferred-blocked") &&
                !(Text(row, "id") == "current-composed-build-and-release-freshness" && status == "unavailable-parent-owned"))
                errors.Add(Text(row, "id"));
        }
        var smoke = kit["acceptedSmoke"]!;
        if (Text(smoke, "status") != "approved" ||
            Text(smoke, "candidateCommit") != "64f6ce0e24f78ba7ef259bf4e3706ef39fae0b5b" ||
            Text(smoke, "buildVersion") != "1.0.0+667f3444def07232fd5ee3384307dcd31507827c" ||
            Text(smoke, "buildSourceHead") != "667f3444def07232fd5ee3384307dcd31507827c" ||
            Text(smoke, "embeddedSdk") != "0.9.5-insider.1" ||
            Text(smoke["activeCli"]!, "version") != "0.13.0")
            errors.Add("smoke lineage");
        var observations = Rows(smoke, "observations");
        if (observations.Length != SmokeRequirements.Length ||
            !observations.Select(row => Text(row, "requirementId")).Order().SequenceEqual(SmokeRequirements.Order()))
            errors.Add("smoke observation coverage");
        foreach (var row in observations)
            if (Text(row, "answer") != "yes" || Text(row, "status") != "passed-human-observation")
                errors.Add(Text(row, "requirementId"));
        var evidenceIds = Rows(kit, "inventory").Select(row => Text(row, "id")).ToHashSet(StringComparer.Ordinal);
        foreach (var reference in EvidenceReferences(kit))
            if (!evidenceIds.Contains(reference)) errors.Add($"missing evidence: {reference}");
        return errors;
    }

    private static IEnumerable<string> EvidenceReferences(JsonNode node) {
        if (node is JsonObject obj) {
            foreach (var (key, value) in obj) {
                if (value is null) continue;
                if (key is "evidenceId" or "sourceEvidenceId") yield return value.GetValue<string>();
                else if (key is "evidenceIds" or "preparationEvidenceIds")
                    foreach (var reference in value.AsArray()) yield return reference!.GetValue<string>();
                else
                    foreach (var reference in EvidenceReferences(value)) yield return reference;
            }
        }
        else if (node is JsonArray array)
            foreach (var value in array)
                if (value is not null)
                    foreach (var reference in EvidenceReferences(value)) yield return reference;
    }

    private static bool MatchesRecordedBytes(byte[] bytes, JsonNode row, bool allowCheckoutNewlines) {
        bool Matches(byte[] candidate) => candidate.LongLength == row["bytes"]!.GetValue<long>() &&
            Convert.ToHexString(SHA256.HashData(candidate)).Equals(Text(row, "sha256"), StringComparison.OrdinalIgnoreCase);
        if (Matches(bytes)) return true;
        if (!allowCheckoutNewlines) return false;
        // Git may convert tracked UTF-8 text on checkout. Reconstruct only LF/CRLF bytes,
        // then compare BOTH length and raw SHA256 to the inventory, not a normalized-text identity.
        var encoding = new UTF8Encoding(false, true);
        var lf = encoding.GetString(bytes).Replace("\r\n", "\n");
        return Matches(encoding.GetBytes(lf)) || Matches(encoding.GetBytes(lf.Replace("\n", "\r\n")));
    }
}
