using System.Text.Json;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanExecutionJournalTests
{
    private TestWorkspace _workspace = null!;

    [SetUp]
    public void SetUp() => _workspace = new TestWorkspace();

    [TearDown]
    public void TearDown() => _workspace.Dispose();

    [Test]
    public void TryReadLatestCandidate_RecoversExactCorrelatedCandidateWithProofEvidence()
    {
        var candidate = new DecomposeStepResult(
            "PLAN-1", "TASK-1", "revision-1", "complete", "abcdef1234567890",
            "Implemented the task.", [],
            new DecomposeStepVerification("passed", "dotnet test", "Passed."),
            ProofEvidence:
            [
                new DecomposeStepProofEvidence(
                    "focused-tests", "automated-test", "Focused tests passed.", []),
            ],
            CompletionKind: DecomposeStepCompletionKind.Changed);
        PlanExecutionJournal.Append(
            _workspace.RootPath,
            "PLAN-1",
            "TASK-1",
            "candidate-handoff-returned",
            JsonSerializer.Serialize(new { Candidate = candidate }));

        var found = PlanExecutionJournal.TryReadLatestCandidate(
            _workspace.RootPath,
            "PLAN-1",
            "TASK-1",
            "revision-1",
            "abcdef1234567890",
            out var recovered);

        Assert.Multiple(() =>
        {
            Assert.That(found, Is.True);
            Assert.That(recovered!.Summary, Is.EqualTo(candidate.Summary));
            Assert.That(recovered!.ProofEvidence?.Single().RequirementId, Is.EqualTo("focused-tests"));
        });
    }

    [Test]
    public void TryReadLatestCandidate_RejectsWrongRevisionOrCommit()
    {
        var candidate = new DecomposeStepResult(
            "PLAN-1", "TASK-1", "revision-1", "complete", "abcdef1234567890",
            "Implemented the task.", [],
            new DecomposeStepVerification("passed", "dotnet test", "Passed."));
        PlanExecutionJournal.Append(
            _workspace.RootPath,
            "PLAN-1",
            "TASK-1",
            "candidate-handoff-returned",
            JsonSerializer.Serialize(new { Candidate = candidate }));

        Assert.Multiple(() =>
        {
            Assert.That(PlanExecutionJournal.TryReadLatestCandidate(
                _workspace.RootPath, "PLAN-1", "TASK-1", "revision-2", "abcdef1234567890", out _), Is.False);
            Assert.That(PlanExecutionJournal.TryReadLatestCandidate(
                _workspace.RootPath, "PLAN-1", "TASK-1", "revision-1", "bbbbbbb123456789", out _), Is.False);
        });
    }
}
