using System;
using System.Collections.Generic;
using System.Text.Json;
using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
public class PlanReviewNavigationResolverTests
{
    private const string PlanId = "PLAN-001";
    private const string GateId = "GATE-001";

    [Test]
    public void Resolve_MessageWinsOverCard()
    {
        var message = MakeMessage(new DurableApprovalState(PlanId, [GateId], [], Version: 2));
        var card = new TranscriptApprovalCardTag(PlanId, GateId, 10);

        var target = PlanReviewNavigationResolver.Resolve(MakePlan(MakeGate()), message, [card]);

        Assert.That(target, Is.EqualTo(new PlanReviewNavigationTarget(GateId, message.Id)));
    }

    [Test]
    public void Resolve_AbsentMessageFallsBackToHistoricalCard()
    {
        var card = new TranscriptApprovalCardTag(PlanId, GateId, 1);

        var target = PlanReviewNavigationResolver.Resolve(MakePlan(MakeGate()), null, [card]);

        Assert.That(target, Is.EqualTo(new PlanReviewNavigationTarget(GateId, Card: card)));
        Assert.That(target!.Card, Is.SameAs(card));
    }

    [Test]
    public void Resolve_NeitherTargetReturnsNull()
    {
        Assert.That(PlanReviewNavigationResolver.Resolve(MakePlan(MakeGate()), null, []), Is.Null);
    }

    private static IEnumerable<TestCaseData> InvalidMessages()
    {
        var active = new DurableApprovalState(PlanId, [GateId], []);
        yield return new TestCaseData(MakeMessage(active) with { Id = "other-message" })
            .SetName("{m}_NonCanonicalMessage");
        yield return new TestCaseData(MakeMessage(active) with
            { Id = DurableApprovalRequestManager.BuildMessageId("OTHER-PLAN") })
            .SetName("{m}_OtherPlanMessageId");
        yield return new TestCaseData(MakeMessage(active) with
            { Id = DurableApprovalRequestManager.BuildMessageId(PlanId).ToLowerInvariant() })
            .SetName("{m}_MessageIdCaseMismatch");
        yield return new TestCaseData(MakeMessage(active with { PlanId = "OTHER-PLAN" }))
            .SetName("{m}_OtherPlanState");
        yield return new TestCaseData(MakeMessage(active with { PlanId = PlanId.ToLowerInvariant() }))
            .SetName("{m}_PlanIdCaseMismatch");
        yield return new TestCaseData(MakeMessage(active with { ActiveGateIds = ["OTHER-GATE"] }))
            .SetName("{m}_OtherActiveGate");
        yield return new TestCaseData(MakeMessage(active with { ActiveGateIds = [GateId.ToLowerInvariant()] }))
            .SetName("{m}_GateIdCaseMismatch");
        yield return new TestCaseData(MakeMessage(active with
        {
            ActiveGateIds = [],
            ResolvedCheckpoints = [new ResolvedCheckpointEntry(GateId, DateTimeOffset.UnixEpoch)],
        })).SetName("{m}_ResolvedCheckpoint");
        yield return new TestCaseData(MakeMessage(active with { Archived = true }))
            .SetName("{m}_ArchivedMessage");
        yield return new TestCaseData(MakeMessage(active) with { Attachments = [] })
            .SetName("{m}_MissingState");
        yield return new TestCaseData(MakeMessage(active) with
        {
            Attachments = [new InboxAttachment
            {
                Type = DurableApprovalRequestManager.AttachmentType,
                Content = "{invalid-json",
            }],
        }).SetName("{m}_MalformedState");
    }

    [TestCaseSource(nameof(InvalidMessages))]
    public void Resolve_InvalidMessageDoesNotNavigateToInbox(InboxMessage message)
    {
        Assert.That(PlanReviewNavigationResolver.Resolve(MakePlan(MakeGate()), message, []), Is.Null);
    }

    [TestCaseSource(nameof(InvalidMessages))]
    public void Resolve_InvalidMessageFallsBackToCard(InboxMessage message)
    {
        var card = new TranscriptApprovalCardTag(PlanId, GateId, 1);

        var target = PlanReviewNavigationResolver.Resolve(MakePlan(MakeGate()), message, [card]);

        Assert.That(target, Is.EqualTo(new PlanReviewNavigationTarget(GateId, Card: card)));
    }

    [Test]
    public void Resolve_LaterGateMessageWinsOverEarlierGateCard()
    {
        var plan = MakePlan(MakeGate(), MakeGate("GATE-002"));
        var message = MakeMessage(new DurableApprovalState(PlanId, ["GATE-002"], []));
        var card = new TranscriptApprovalCardTag(PlanId, GateId, 20);

        var target = PlanReviewNavigationResolver.Resolve(plan, message, [card]);

        Assert.That(target, Is.EqualTo(new PlanReviewNavigationTarget("GATE-002", message.Id)));
    }

    [Test]
    public void Resolve_MessageUsesPlanGateOrderNotActiveGateOrder()
    {
        var plan = MakePlan(MakeGate("GATE-002"), MakeGate());
        var message = MakeMessage(new DurableApprovalState(PlanId, [GateId, "GATE-002"], []));

        var target = PlanReviewNavigationResolver.Resolve(plan, message, []);

        Assert.That(target, Is.EqualTo(new PlanReviewNavigationTarget("GATE-002", message.Id)));
    }

    [Test]
    public void Resolve_CardsUseFirstPlanGateWithMatchNotCardOrderOrGlobalVersion()
    {
        var plan = MakePlan(MakeGate("NO-CARD"), MakeGate("GATE-002"), MakeGate());
        var firstCard = new TranscriptApprovalCardTag(PlanId, "GATE-002", 1);
        var laterCard = new TranscriptApprovalCardTag(PlanId, GateId, 20);

        var target = PlanReviewNavigationResolver.Resolve(plan, null, [laterCard, firstCard]);

        Assert.That(target, Is.EqualTo(new PlanReviewNavigationTarget("GATE-002", Card: firstCard)));
    }

    [Test]
    public void Resolve_CardUsesNewestMatchingVersionWithStableTieBreak()
    {
        var newest = new TranscriptApprovalCardTag(PlanId, GateId, 9);
        var tied = new TranscriptApprovalCardTag(PlanId, GateId, 9);
        TranscriptApprovalCardTag[] cards =
        [
            new(PlanId, GateId, 1),
            new("OTHER-PLAN", GateId, 100),
            new(PlanId, "OTHER-GATE", 100),
            newest,
            new(PlanId, GateId, 4),
            tied,
        ];

        var target = PlanReviewNavigationResolver.Resolve(MakePlan(MakeGate()), null, cards);

        Assert.That(target, Is.EqualTo(new PlanReviewNavigationTarget(GateId, Card: newest)));
        Assert.That(target!.Card, Is.SameAs(newest));
    }

    [TestCase("OTHER-PLAN", GateId)]
    [TestCase("plan-001", GateId)]
    [TestCase(PlanId, "OTHER-GATE")]
    [TestCase(PlanId, "gate-001")]
    public void Resolve_UnrelatedCardReturnsNull(string planId, string gateId)
    {
        var card = new TranscriptApprovalCardTag(planId, gateId, 1);

        Assert.That(PlanReviewNavigationResolver.Resolve(MakePlan(MakeGate()), null, [card]), Is.Null);
    }

    [TestCase(PlanGateStatus.Pending)]
    [TestCase(PlanGateStatus.Approved)]
    [TestCase(PlanGateStatus.Skipped)]
    public void Resolve_NonAwaitingGateIgnoresBothTargets(string status)
    {
        var plan = MakePlan(MakeGate(status: status));
        var message = MakeMessage(new DurableApprovalState(PlanId, [GateId], []));
        var card = new TranscriptApprovalCardTag(PlanId, GateId, 1);

        Assert.That(PlanReviewNavigationResolver.Resolve(plan, message, [card]), Is.Null);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Resolve_SkipsNonAwaitingGateBeforeAwaitingGate(bool useMessage)
    {
        var plan = MakePlan(MakeGate(status: PlanGateStatus.Approved), MakeGate("GATE-002"));
        var message = useMessage
            ? MakeMessage(new DurableApprovalState(PlanId, [GateId, "GATE-002"], []))
            : null;
        var awaitingCard = new TranscriptApprovalCardTag(PlanId, "GATE-002", 1);
        TranscriptApprovalCardTag[] cards = [new(PlanId, GateId, 20), awaitingCard];

        var target = PlanReviewNavigationResolver.Resolve(plan, message, cards);

        var expected = useMessage
            ? new PlanReviewNavigationTarget("GATE-002", message!.Id)
            : new PlanReviewNavigationTarget("GATE-002", Card: awaitingCard);
        Assert.That(target, Is.EqualTo(expected));
    }

    [Test]
    public void Resolve_NoGatesReturnsNull()
    {
        var message = MakeMessage(new DurableApprovalState(PlanId, [GateId], []));
        var card = new TranscriptApprovalCardTag(PlanId, GateId, 1);

        Assert.That(PlanReviewNavigationResolver.Resolve(MakePlan(), message, [card]), Is.Null);
    }

    private static PlanApprovalGate MakeGate(
        string gateId = GateId,
        string status = PlanGateStatus.AwaitingApproval) =>
        new(gateId, "Review changes", ["T1"], ["T2"], status);

    private static Plan MakePlan(params PlanApprovalGate[] gates) =>
        new(PlanId, "rev1", PlanSource.DecomposeDecision,
            PlanLifecycleStatus.AwaitingApproval, "Test plan", "main", "Summary",
            [
                new PlanTask("T1", "First task", "Description", [], "high", PlanTaskStatus.Complete),
                new PlanTask("T2", "Second task", "Description", ["T1"], "high", PlanTaskStatus.Pending),
            ],
            gates, new PlanProgress(1, 2), new PlanTimestamps(DateTimeOffset.UnixEpoch));

    private static InboxMessage MakeMessage(DurableApprovalState state) =>
        new()
        {
            Id = DurableApprovalRequestManager.BuildMessageId(PlanId),
            Attachments =
            [
                new InboxAttachment
                {
                    Type = DurableApprovalRequestManager.AttachmentType,
                    Content = JsonSerializer.Serialize(state),
                },
            ],
        };
}
