using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class PromptQueueTests {

    // ── Enqueue / Count ───────────────────────────────────────────────────────

    [Test]
    public void Enqueue_AddsItemWithCorrectTextAndSequenceNumber() {
        var queue = new PromptQueue();
        queue.Enqueue("hello", 1);

        Assert.That(queue.Count,          Is.EqualTo(1));
        Assert.That(queue.Items[0].Text,  Is.EqualTo("hello"));
        Assert.That(queue.Items[0].SequenceNumber, Is.EqualTo(1));
    }

    [Test]
    public void Enqueue_MultipleItems_PreservesOrder() {
        var queue = new PromptQueue();
        queue.Enqueue("first",  1);
        queue.Enqueue("second", 2);
        queue.Enqueue("third",  3);

        Assert.That(queue.Count, Is.EqualTo(3));
        Assert.That(queue.Items[0].Text, Is.EqualTo("first"));
        Assert.That(queue.Items[1].Text, Is.EqualTo("second"));
        Assert.That(queue.Items[2].Text, Is.EqualTo("third"));
    }

    // ── DequeueFirstReady ─────────────────────────────────────────────────────

    [Test]
    public void DequeueFirstReady_EmptyQueue_ReturnsNull() {
        var queue = new PromptQueue();
        Assert.That(queue.DequeueFirstReady(), Is.Null);
    }

    [Test]
    public void DequeueFirstReady_ReturnsFirstItem_AndRemovesIt() {
        var queue = new PromptQueue();
        queue.Enqueue("first",  1);
        queue.Enqueue("second", 2);

        var item = queue.DequeueFirstReady();

        Assert.That(item,        Is.Not.Null);
        Assert.That(item!.Text,  Is.EqualTo("first"));
        Assert.That(queue.Count, Is.EqualTo(1));
        Assert.That(queue.Items[0].Text, Is.EqualTo("second"));
    }

    [Test]
    public void DequeueFirstReady_SkipsEditingItems() {
        var queue = new PromptQueue();
        queue.Enqueue("first",  1);
        queue.Enqueue("second", 2);
        queue.Items[0].IsEditing = true;

        var item = queue.DequeueFirstReady();

        Assert.That(item!.Text,  Is.EqualTo("second"));
        Assert.That(queue.Count, Is.EqualTo(1),  "editing item should remain");
        Assert.That(queue.Items[0].Text, Is.EqualTo("first"));
    }

    [Test]
    public void DequeueFirstReady_AllEditing_ReturnsNull() {
        var queue = new PromptQueue();
        queue.Enqueue("first", 1);
        queue.Items[0].IsEditing = true;

        Assert.That(queue.DequeueFirstReady(), Is.Null);
        Assert.That(queue.Count, Is.EqualTo(1));
    }

    // ── Remove ────────────────────────────────────────────────────────────────

    [Test]
    public void Remove_ExistingId_RemovesItem() {
        var queue = new PromptQueue();
        queue.Enqueue("hello", 1);
        var id = queue.Items[0].Id;

        queue.Remove(id);

        Assert.That(queue.Count, Is.EqualTo(0));
    }

    [Test]
    public void Remove_UnknownId_DoesNotThrow() {
        var queue = new PromptQueue();
        queue.Enqueue("hello", 1);

        Assert.DoesNotThrow(() => queue.Remove("nonexistent-id"));
        Assert.That(queue.Count, Is.EqualTo(1));
    }

    [Test]
    public void RemoveByTag_RemovesOnlyMatchingItemsAndReportsCount() {
        var queue = new PromptQueue();
        queue.Enqueue("continue plan", 1, isSystemInjected: true, sourceTag: "plan-continuation");
        queue.Enqueue("user work", 2, sourceTag: "user");
        queue.Enqueue("duplicate continuation", 3, isSystemInjected: true, sourceTag: "plan-continuation");

        var removed = queue.RemoveByTag("plan-continuation");

        Assert.Multiple(() => {
            Assert.That(removed, Is.EqualTo(2));
            Assert.That(queue.Items.Select(item => item.Text), Is.EqualTo(new[] { "user work" }));
        });
    }

    [Test]
    public void RemoveByTagAndPlanScope_RetractsOnlyOriginatingPlanContinuation() {
        var queue = new PromptQueue();
        queue.EnqueueItem(new PromptQueueItem {
            Text = "continue plan one", SourceTag = "plan-continuation", PlanScopeId = "plan-1",
        });
        queue.EnqueueItem(new PromptQueueItem {
            Text = "continue plan two", SourceTag = "plan-continuation", PlanScopeId = "plan-2",
        });
        queue.Enqueue("user work", 3, sourceTag: "user");

        var removed = queue.RemoveByTagAndPlanScope("plan-continuation", "plan-1");

        Assert.Multiple(() => {
            Assert.That(removed, Is.EqualTo(1));
            Assert.That(queue.Items.Select(item => item.Text),
                Is.EqualTo(new[] { "continue plan two", "user work" }));
        });
    }

    [Test]
    public void Clear_RemovesEveryItemAndRaisesRemovalForEachOne() {
        var queue = new PromptQueue();
        queue.Enqueue("first", 1);
        queue.Enqueue("second", 2);
        var removed = new List<string>();
        queue.ItemRemoved += item => removed.Add(item.Text);

        queue.Clear();

        Assert.Multiple(() => {
            Assert.That(queue.Count, Is.Zero);
            Assert.That(removed, Is.EqualTo(new[] { "first", "second" }));
        });
    }

    // ── HasReadyItems ─────────────────────────────────────────────────────────

    [Test]
    public void HasReadyItems_EmptyQueue_ReturnsFalse() {
        var queue = new PromptQueue();
        Assert.That(queue.HasReadyItems, Is.False);
    }

    [Test]
    public void HasReadyItems_AllEditing_ReturnsFalse() {
        var queue = new PromptQueue();
        queue.Enqueue("x", 1);
        queue.Items[0].IsEditing = true;

        Assert.That(queue.HasReadyItems, Is.False);
    }

    [Test]
    public void HasReadyItems_AtLeastOneReady_ReturnsTrue() {
        var queue = new PromptQueue();
        queue.Enqueue("first",  1);
        queue.Enqueue("second", 2);
        queue.Items[0].IsEditing = true;

        Assert.That(queue.HasReadyItems, Is.True);
    }

    [Test]
    public void HeldRepair_IsPreservedWhileLaterUserWorkCanDispatch()
    {
        var queue = new PromptQueue();
        var heldRepair = new PromptQueueItem
        {
            Text = "repair completion record",
            IsLocked = true,
            IsHeld = true,
            HoldReason = PlanRepairReplayPolicy.BuildPausedPlanHoldReason("plan-1"),
            SourceTag = PlanRepairReplayPolicy.TaskResultRepairSourceTag,
        };
        var userWork = new PromptQueueItem { Text = "unrelated user prompt" };
        queue.EnqueueItem(heldRepair);
        queue.EnqueueItem(userWork);

        Assert.Multiple(() =>
        {
            Assert.That(queue.HasReadyItems, Is.True);
            Assert.That(queue.GetAutoDispatchCandidate(null, manuallyPaused: false), Is.SameAs(userWork));
            Assert.That(queue.DequeueFirstReady(), Is.SameAs(userWork));
            Assert.That(queue.Items, Does.Contain(heldRepair));
            Assert.That(queue.HasReadyItems, Is.False);
        });
    }

    [Test]
    public void ReleasedRepair_BecomesDispatchableWithoutBeingRecreated()
    {
        var queue = new PromptQueue();
        var repair = new PromptQueueItem
        {
            Text = "repair completion record",
            IsLocked = true,
            IsHeld = true,
            SourceTag = PlanRepairReplayPolicy.TaskResultRepairSourceTag,
        };
        queue.EnqueueItem(repair);

        Assert.That(queue.GetAutoDispatchCandidate(null, manuallyPaused: false), Is.Null);

        repair.IsHeld = false;
        repair.HoldReason = null;

        Assert.That(queue.GetAutoDispatchCandidate(null, manuallyPaused: false), Is.SameAs(repair));
    }

    [Test]
    public void AutoDispatch_ActiveLockedHostItem_RemainsEligible()
    {
        var queue = new PromptQueue();
        var repair = new PromptQueueItem
        {
            Text = "repair result envelope",
            IsLocked = true,
            SourceTag = PlanRepairReplayPolicy.TaskResultRepairSourceTag,
        };
        queue.EnqueueItem(repair);

        var candidate = queue.GetAutoDispatchCandidate(
            repair.Id,
            manuallyPaused: false,
            "guided-tour-dummy",
            "guided-tour-type");

        Assert.That(candidate, Is.SameAs(repair));
    }

    [Test]
    public void AutoDispatch_ActiveEditableFirstItem_HoldsQueue()
    {
        var queue = new PromptQueue();
        var active = new PromptQueueItem { Text = "user draft", IsLocked = false };
        queue.EnqueueItem(active);
        queue.EnqueueItem(new PromptQueueItem { Text = "later item" });

        Assert.That(queue.GetAutoDispatchCandidate(active.Id, manuallyPaused: false), Is.Null);
    }

    [Test]
    public void QueueWithUndispatchableItem_IsNotDrained()
    {
        var queue = new PromptQueue();
        var active = new PromptQueueItem { Text = "user draft", IsLocked = false };
        queue.EnqueueItem(active);

        Assert.Multiple(() =>
        {
            Assert.That(queue.GetAutoDispatchCandidate(active.Id, manuallyPaused: false), Is.Null);
            Assert.That(queue.IsDrained, Is.False);
        });
    }

    [Test]
    public void RemovingFinalItem_MakesQueueDrained()
    {
        var queue = new PromptQueue();
        var item = new PromptQueueItem { Text = "host repair", IsLocked = true };
        queue.EnqueueItem(item);
        queue.RemoveItem(item);

        Assert.That(queue.IsDrained, Is.True);
    }

    // ── FIFO drain order ──────────────────────────────────────────────────────

    [Test]
    public void DequeueFirstReady_DrainsFifo() {
        var queue = new PromptQueue();
        queue.Enqueue("a", 1);
        queue.Enqueue("b", 2);
        queue.Enqueue("c", 3);

        Assert.That(queue.DequeueFirstReady()!.Text, Is.EqualTo("a"));
        Assert.That(queue.DequeueFirstReady()!.Text, Is.EqualTo("b"));
        Assert.That(queue.DequeueFirstReady()!.Text, Is.EqualTo("c"));
        Assert.That(queue.DequeueFirstReady(),        Is.Null);
    }

    // ── IsDictated flag ───────────────────────────────────────────────────────

    [Test]
    public void Enqueue_IsDictated_DefaultsToFalse() {
        var queue = new PromptQueue();
        queue.Enqueue("hello", 1);

        Assert.That(queue.Items[0].IsDictated, Is.False);
    }

    [Test]
    public void Enqueue_WithIsDictated_True_SetsFlag() {
        var queue = new PromptQueue();
        queue.Enqueue("dictated text", 1, isDictated: true);

        Assert.That(queue.Items[0].IsDictated, Is.True);
    }

    [Test]
    public void Enqueue_WithIsSystemInjected_True_SetsFlag() {
        var queue = new PromptQueue();
        queue.Enqueue("follow-up", 1, isSystemInjected: true);

        Assert.That(queue.Items[0].IsSystemInjected, Is.True);
    }

    [Test]
    public void EnqueueItemAtFront_MakesInjectedFollowUpNextToDrain() {
        var queue = new PromptQueue();
        queue.Enqueue("queued user work", 1);

        queue.EnqueueItemAtFront(new PromptQueueItem {
            Text             = "agent follow-up",
            SequenceNumber   = 2,
            IsSystemInjected = true
        });

        Assert.Multiple(() => {
            Assert.That(queue.Items[0].Text, Is.EqualTo("agent follow-up"));
            Assert.That(queue.DequeueFirstReady()!.Text, Is.EqualTo("agent follow-up"));
        });
    }

    [Test]
    public void EnqueueAtFront_WithSystemInjection_PreservesRepairMetadata() {
        var queue = new PromptQueue();

        var item = queue.EnqueueAtFront(
            "full hidden repair prompt",
            7,
            sourceTag: "decompose-repair",
            isSystemInjected: true);

        Assert.Multiple(() => {
            Assert.That(queue.Items[0], Is.SameAs(item));
            Assert.That(item.Text, Is.EqualTo("full hidden repair prompt"));
            Assert.That(item.SourceTag, Is.EqualTo("decompose-repair"));
            Assert.That(item.IsSystemInjected, Is.True);
        });
    }

    [Test]
    public void DequeueFirstReady_PreservesIsDictatedFlag() {
        var queue = new PromptQueue();
        queue.Enqueue("typed",    1, isDictated: false);
        queue.Enqueue("dictated", 2, isDictated: true);

        var first  = queue.DequeueFirstReady();
        var second = queue.DequeueFirstReady();

        Assert.That(first!.IsDictated,  Is.False);
        Assert.That(second!.IsDictated, Is.True);
    }

    // ── Items is read-only view ───────────────────────────────────────────────

    [Test]
    public void Items_ReflectsCurrentState_AfterDequeue() {
        var queue = new PromptQueue();
        queue.Enqueue("x", 1);
        queue.Enqueue("y", 2);

        queue.DequeueFirstReady();

        Assert.That(queue.Items.Count,       Is.EqualTo(1));
        Assert.That(queue.Items[0].Text, Is.EqualTo("y"));
    }
}
