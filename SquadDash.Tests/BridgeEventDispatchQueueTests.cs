namespace SquadDash.Tests;

[TestFixture]
internal sealed class BridgeEventDispatchQueueTests {
    [Test]
    public void RejectedDispatch_ReleasesClaimSoPendingEventCanBeRescheduled() {
        var queue = new BridgeEventDispatchQueue();
        var evt = new SquadSdkEvent { Type = "tool_complete" };

        Assert.That(queue.EnqueueAndTryClaimDispatch(evt), Is.True);

        queue.ReleaseDispatchClaim();

        Assert.That(queue.TryClaimDispatchForPendingEvents(), Is.True);
        Assert.That(queue.TryDequeue(out var dequeued), Is.True);
        Assert.That(dequeued, Is.SameAs(evt));
        Assert.That(queue.CompleteDrainPass(out var remaining), Is.False);
        Assert.That(remaining, Is.Zero);
    }

    [Test]
    public void EventArrivingDuringClaim_IsRetainedForContinuationPass() {
        var queue = new BridgeEventDispatchQueue();
        var first = new SquadSdkEvent { Type = "response_delta" };
        var second = new SquadSdkEvent { Type = "done" };

        Assert.That(queue.EnqueueAndTryClaimDispatch(first), Is.True);
        Assert.That(queue.EnqueueAndTryClaimDispatch(second), Is.False);
        Assert.That(queue.TryDequeue(out _), Is.True);

        Assert.That(queue.CompleteDrainPass(out var remaining), Is.True);
        Assert.That(remaining, Is.EqualTo(1));
        Assert.That(queue.TryDequeue(out var dequeued), Is.True);
        Assert.That(dequeued, Is.SameAs(second));
        Assert.That(queue.CompleteDrainPass(out remaining), Is.False);
        Assert.That(remaining, Is.Zero);
    }

    [Test]
    public void EmptyDrain_ReleasesClaimForNextBridgeEvent() {
        var queue = new BridgeEventDispatchQueue();

        Assert.That(queue.EnqueueAndTryClaimDispatch(new SquadSdkEvent { Type = "done" }), Is.True);
        Assert.That(queue.TryDequeue(out _), Is.True);
        Assert.That(queue.CompleteDrainPass(out _), Is.False);

        Assert.That(queue.EnqueueAndTryClaimDispatch(new SquadSdkEvent { Type = "tool_start" }), Is.True);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void StaleNonterminalDrain_SkipsToCurrentEventOrEmpty(bool includeCurrentEvent) {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var binding = new SquadRuntimeBinding("workspace", 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), new SquadWorkspaceMutationSafety(false, "legacy"), () => false);
        var queue = new BridgeEventDispatchQueue();
        foreach (var type in new[] { "response_delta", "sdk_diagnostics", "subagent_completed", "subagent_failed" })
            queue.EnqueueAndTryClaimDispatch(new SquadSdkEvent { Type = type, RuntimeBinding = binding });
        var current = new SquadSdkEvent { Type = "response_delta" };
        if (includeCurrentEvent)
            queue.EnqueueAndTryClaimDispatch(current);

        Assert.That(queue.TryDequeue(out var delivered), Is.EqualTo(includeCurrentEvent));
        Assert.That(delivered, includeCurrentEvent ? Is.SameAs(current) : Is.Null);
        Assert.That(queue.TryDequeue(out _), Is.False);
        Assert.That(queue.CompleteDrainPass(out var remaining), Is.False);
        Assert.That(remaining, Is.Zero);
        Assert.That(queue.EnqueueAndTryClaimDispatch(current), Is.True);
    }

    [TestCase("done", "error")]
    [TestCase("loop_stopped", "loop_error")]
    [TestCase("aborted", "error")]
    [TestCase("error", "error")]
    [TestCase("loop_error", "loop_error")]
    [TestCase("personal_agents_listed", "personal_error")]
    [TestCase("personal_init_done", "personal_error")]
    [TestCase("personal_error", "personal_error")]
    public void StaleTerminalDrain_ReportsRuntimeChangeWithOriginalOwnership(string type, string errorType) {
        var candidate = SquadRuntimeCapabilityConsistencyTests.Candidate("0.13.0");
        var binding = new SquadRuntimeBinding("workspace", 1, candidate,
            SquadRuntimeCompatibility.Assess(candidate), new SquadWorkspaceMutationSafety(false, "legacy"), () => false);
        var queue = new BridgeEventDispatchQueue();
        queue.EnqueueAndTryClaimDispatch(new SquadSdkEvent {
            Type = type, RuntimeBinding = binding, RequestId = "request", SessionId = "session",
            BridgeProcessGeneration = 3, WorkstreamStableId = "owner",
            WorkstreamContextBoundaryId = "boundary", WorkstreamContextRevision = 7
        });

        Assert.That(queue.TryDequeue(out var delivered), Is.True);
        Assert.Multiple(() => {
            Assert.That(delivered.Type, Is.EqualTo(errorType));
            Assert.That(delivered.Message, Is.EqualTo(SquadRuntimeBinding.StaleMessage));
            Assert.That(delivered.DiagnosticPhase, Is.EqualTo("runtime_changed"));
            Assert.That(delivered.RequestId, Is.EqualTo("request"));
            Assert.That(delivered.SessionId, Is.EqualTo("session"));
            Assert.That(delivered.BridgeProcessGeneration, Is.EqualTo(3));
            Assert.That(delivered.WorkstreamStableId, Is.EqualTo("owner"));
            Assert.That(delivered.WorkstreamContextBoundaryId, Is.EqualTo("boundary"));
            Assert.That(delivered.WorkstreamContextRevision, Is.EqualTo(7));
        });
        Assert.That(queue.TryDequeue(out _), Is.False);
    }
}
