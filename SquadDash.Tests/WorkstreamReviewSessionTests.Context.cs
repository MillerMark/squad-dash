using System.Diagnostics;
using System.Text.Json;

namespace SquadDash.Tests;

internal sealed partial class WorkstreamReviewSessionTests {
    [Test]
    public async Task ContextProvider_UsesRealRequestsAndPersistsSessionsAcrossReopen() {
        var session = Open("ContextBoundary");
        var id = WorkstreamReviewSession.WorkstreamId("B");
        var before = Load(session, id);
        string prepared;
        await using (var bridge = SquadSdkProcess.CreateContextReviewProvider(session)) {
            prepared = await bridge.PrepareSessionAsync(session.WorkspacePath);
            Assert.That(prepared, Does.StartWith("context-review-"));
            var next = TranscriptConversationManager.BuildFreshContextState(before, prepared, DateTimeOffset.UtcNow);
            session.Store.Save(session.WorkspacePath, next);
            await bridge.RunPromptAsync("EXPLICIT_CONTEXT_REVIEW", session.WorkspacePath, prepared);
        }
        session = Reopen(session);
        await using var restored = SquadSdkProcess.CreateContextReviewProvider(session);
        var saved = Load(session, id);
        Assert.That(saved.SessionId, Is.EqualTo(prepared));
        Assert.That(saved.Turns, Has.Count.EqualTo(before.Turns.Count));
        Assert.That(TranscriptConversationManager.FindContextBoundaryTurnIndex(saved), Is.EqualTo(before.Turns.Count - 1));
        Assert.That(await restored.PrepareSessionAsync(session.WorkspacePath, saved.SessionId), Is.EqualTo(prepared));
        using var request = JsonDocument.Parse(File.ReadLines(Path.Combine(session.StateRoot, "context-requests.jsonl")).Last());
        Assert.That(request.RootElement.GetProperty("sessionId").GetString(), Is.EqualTo(prepared));
    }

    [Test]
    public async Task ContextProvider_FailureIsVisibleAndPreservesDurableState() {
        var session = Open("ContextRestartFailure");
        var before = Snapshot(session.StorePath);
        await using var bridge = SquadSdkProcess.CreateContextReviewProvider(session);
        File.WriteAllText(Path.Combine(session.StateRoot, "provider-failure"), "one-shot");
        var failure = Assert.ThrowsAsync<InvalidOperationException>(
            async () => await bridge.PrepareSessionAsync(session.WorkspacePath));
        Assert.That(failure!.Message, Does.Contain("Controlled provider replacement failure"));
        Assert.That(Snapshot(session.StorePath), Is.EqualTo(before));
        Assert.That(await bridge.PrepareSessionAsync(session.WorkspacePath), Does.StartWith("context-review-"));
    }

    [Test]
    public async Task ContextProvider_OnlyOwnedLiveContextInstanceCanPassBarrier() {
        var session = Open("ContextMenus");
        await using var controlled = SquadSdkProcess.CreateContextReviewProvider(session);
        await using var ordinary = new SquadSdkProcess(() => throw new AssertionException("Must not start arbitrary process."));
        Assert.ThrowsAsync<InvalidOperationException>(async () => await ordinary.PrepareSessionAsync(session.WorkspacePath));
        Assert.ThrowsAsync<InvalidOperationException>(async () => await controlled.PrepareSessionAsync(_repo));
        session.Dispose();
        Assert.ThrowsAsync<InvalidOperationException>(async () => await controlled.PrepareSessionAsync(session.WorkspacePath));
        WorkstreamReviewSession.ResetProcessForTests();
        var other = Open("Panes");
        Assert.Throws<InvalidOperationException>(() => SquadSdkProcess.CreateContextReviewProvider(other));
    }
}
