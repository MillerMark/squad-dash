using System.IO;
using System.Runtime.CompilerServices;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class ReviewExecutionBarrierContractTests {
    private const string ProviderBarrier = "WorkstreamReviewSession.ThrowIfProviderExecutionForbidden();";

    [TestCase("public async Task RunPromptAsync(")]
    [TestCase("public async Task<string> PrepareSessionAsync(")]
    [TestCase("public async Task RunNamedAgentDelegationAsync(")]
    [TestCase("public async Task RunNamedAgentDirectAsync(")]
    [TestCase("public async Task<SquadSdkSteerResult> SteerAsync(")]
    [TestCase("private async Task<PendingBridgeRequest> RunBridgeRequestOnceAsync<TRequest>(")]
    [TestCase("private async Task SendBridgeRequestWithRestartAsync<TRequest>(")]
    [TestCase("private void EnsureProcessStarted()")]
    [TestCase("private ProcessStartInfo BuildDefaultStartInfo()")]
    [TestCase("private async Task SendBridgeRequestAsync<TRequest>(")]
    [TestCase("public async Task RunLoopAsync(")]
    [TestCase("public async Task StartRemoteAsync(")]
    [TestCase("public async Task ListSubSquadsAsync(")]
    [TestCase("public async Task ActivateSubSquadAsync(")]
    [TestCase("public async Task ListPersonalAgentsAsync(")]
    [TestCase("public async Task InitPersonalSquadAsync(")]
    [TestCase("public async Task<string> RunDocRevisionAsync(")]
    public void BridgeEntry_RejectsReviewBeforeInitializationOrDispatch(string declaration) {
        var controlled = declaration is "public async Task RunPromptAsync(" or
            "public async Task<string> PrepareSessionAsync(" or
            "private async Task<PendingBridgeRequest> RunBridgeRequestOnceAsync<TRequest>(" or
            "private async Task SendBridgeRequestWithRestartAsync<TRequest>(" or
            "private void EnsureProcessStarted()" or "private async Task SendBridgeRequestAsync<TRequest>(";
        Assert.That(MethodBodyStart("SquadSdkProcess.cs", declaration),
            Does.StartWith(controlled ? "RequireProviderOrControlledContextReview(" : ProviderBarrier));
    }

    [TestCase("internal async Task BeginContinuousExecutionAsync(")]
    [TestCase("internal async Task ExecuteCodeHealthTurnAsync(")]
    [TestCase("private async Task RunFreshSessionMutationAsync(")]
    [TestCase("private async Task RunClearSessionMutationAsync(")]
    public void ControllerProviderEntry_RejectsReviewBeforeLeasesOrSessionWrites(string declaration) {
        Assert.That(MethodBodyStart("PromptExecutionController.cs", declaration), Does.StartWith(ProviderBarrier));
    }

    [Test]
    public void Coordinator_OnlySimulationMayPassEarlyReviewBarrier() {
        var body = MethodBodyStart("PromptExecutionController.cs", "private async Task ExecuteCoordinatorTurnAsync(");
        Assert.That(body, Does.StartWith(
            "if (CurrentDispatchedItem?.IsSimEntry != true && _activeDraftSimEntry is null)"));
        Assert.That(body.IndexOf(ProviderBarrier, StringComparison.Ordinal),
            Is.LessThan(body.IndexOf("dispatchCapture ??=", StringComparison.Ordinal)));
        Assert.That(body, Does.Contain(
            "var forceFreshSession = WorkstreamReviewSession.IsActive ? false : _prepareBridgeForTurn();"));
    }

    [TestCase("public PromptQueueItem? DequeueFirstReady()", "if (WorkstreamReviewSession.IsActive)")]
    [TestCase("public PromptQueueItem? GetAutoDispatchCandidate(", "if (WorkstreamReviewSession.IsActive || manuallyPaused)")]
    public void QueueSelection_ChecksReviewBeforeInspectingOrRemovingFixtures(string declaration, string condition) {
        var body = MethodBodyStart("PromptQueue.cs", declaration);
        Assert.That(body, Does.StartWith(condition));
        Assert.That(body[condition.Length..].TrimStart(), Does.StartWith("return null;"));
    }

    private static string MethodBodyStart(string fileName, string declaration, [CallerFilePath] string testFile = "") {
        var source = File.ReadAllText(Path.Combine(Path.GetDirectoryName(testFile)!, "..", "SquadDash", fileName));
        var start = source.IndexOf(declaration, StringComparison.Ordinal);
        Assert.That(start, Is.GreaterThanOrEqualTo(0), $"Missing declaration: {declaration}");
        return source[(source.IndexOf('{', start) + 1)..].TrimStart();
    }
}
