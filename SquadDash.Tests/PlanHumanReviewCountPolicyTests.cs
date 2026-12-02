namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanHumanReviewCountPolicyTests
{
    [Test]
    public void CollectDiagnostics_UsesStructuredCountWithoutInspectingQuestionLanguage()
    {
        var group = MakeGroup(
            gates:
            [
                MakeGate(
                    "PLAN-1-GATE-001",
                    [HumanProof(
                        "aggregate-english",
                        "Does every required manual scenario have an observed outcome?")]),
                MakeGate(
                    "PLAN-1-GATE-002",
                    [HumanProof(
                        "aggregate-spanish",
                        "¿Cada escenario manual requerido tiene un resultado observado?")]),
            ]);

        Assert.That(PlanHumanReviewCountPolicy.CollectDiagnostics(group), Is.Empty);
    }

    [Test]
    public void CollectDiagnostics_ReturnsEveryOversizedCheckpointAcrossThePlan()
    {
        var requirements = MakeHumanProofs(
            PlanHumanReviewCountPolicy.RecommendedMaximumChecksPerCheckpoint + 1);
        var task = new DecomposedSubTask(
            "PLAN-1-001",
            "Prepare the review fixtures.",
            [],
            "high",
            Title: "Prepare fixtures",
            ProofRequirements: requirements);
        var group = new DecomposedTaskGroup(
            "PLAN-1",
            "Count review items",
            "feature/review-count",
            "Count structured human checks.",
            [task],
            ApprovalGates:
            [
                MakeGate("PLAN-1-GATE-001", requirements),
                MakeGate("PLAN-1-GATE-002", requirements),
            ]);

        var diagnostics = PlanHumanReviewCountPolicy.CollectDiagnostics(group);

        Assert.Multiple(() =>
        {
            Assert.That(diagnostics, Has.Count.EqualTo(3));
            Assert.That(diagnostics[0], Does.Contain("task 'PLAN-1-001'"));
            Assert.That(diagnostics[1], Does.Contain("approval gate 'PLAN-1-GATE-001'"));
            Assert.That(diagnostics[2], Does.Contain("approval gate 'PLAN-1-GATE-002'"));
            Assert.That(diagnostics, Has.All.Contain("26 structured human checks"));
            Assert.That(diagnostics, Has.All.Contain("permits up to 25"));
        });
    }

    [Test]
    public void CollectDiagnostics_AtRecommendedMaximumDoesNotRequestSplit()
    {
        var requirements = MakeHumanProofs(
            PlanHumanReviewCountPolicy.RecommendedMaximumChecksPerCheckpoint);
        var group = MakeGroup(gates: [MakeGate("PLAN-1-GATE-001", requirements)]);

        Assert.That(PlanHumanReviewCountPolicy.CollectDiagnostics(group), Is.Empty);
    }

    [Test]
    public void CollectDiagnostics_DoesNotCountWorkerProofs()
    {
        var requirements = Enumerable.Range(
                1,
                PlanHumanReviewCountPolicy.RecommendedMaximumChecksPerCheckpoint + 1)
            .Select(index => new DecomposedTaskProofRequirement(
                $"test-{index}",
                "test",
                $"Run automated test {index}."))
            .ToArray();
        var task = new DecomposedSubTask(
            "PLAN-1-001",
            "Run the automated checks.",
            [],
            "high",
            Title: "Run checks",
            ProofRequirements: requirements);
        var group = new DecomposedTaskGroup(
            "PLAN-1",
            "Count review items",
            "feature/review-count",
            "Count structured human checks.",
            [task]);

        Assert.That(PlanHumanReviewCountPolicy.CollectDiagnostics(group), Is.Empty);
    }

    private static DecomposedTaskGroup MakeGroup(IReadOnlyList<DecomposedGate> gates)
    {
        var task = new DecomposedSubTask(
            "PLAN-1-001",
            "Prepare the review fixture.",
            [],
            "high",
            Title: "Prepare fixture");
        return new DecomposedTaskGroup(
            "PLAN-1",
            "Count review items",
            "feature/review-count",
            "Count structured human checks.",
            [task],
            ApprovalGates: gates);
    }

    private static DecomposedGate MakeGate(
        string gateId,
        IReadOnlyList<DecomposedTaskProofRequirement> requirements) =>
        new(
            gateId,
            "Review the prepared outcomes.",
            ["PLAN-1-001"],
            [],
            requirements,
            "Do you approve the recorded disposition?");

    private static IReadOnlyList<DecomposedTaskProofRequirement> MakeHumanProofs(int count) =>
        Enumerable.Range(1, count)
            .Select(index => HumanProof($"result-{index}", $"Does result {index} appear?"))
            .ToArray();

    private static DecomposedTaskProofRequirement HumanProof(string id, string question) =>
        new(
            id,
            "human-observation",
            "Observe the prepared result.",
            Question: question,
            Title: "Prepared result");
}
