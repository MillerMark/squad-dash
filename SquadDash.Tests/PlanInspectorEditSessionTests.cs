extern alias ProductionApp;

using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;

namespace SquadDash.Tests;

using PlanInspectorEditSession = ProductionApp::SquadDash.PlanInspectorEditSession;
using PlanInspectorExitChoice = ProductionApp::SquadDash.PlanInspectorExitChoice;
using PlanViewerWindow = ProductionApp::SquadDash.PlanViewerWindow;
using AvalonEditMarkdownEditor = ProductionApp::SquadDash.AvalonEditMarkdownEditor;
using ApplicationSettingsStore = ProductionApp::SquadDash.ApplicationSettingsStore;
using DecomposedSubTask = ProductionApp::SquadDash.DecomposedSubTask;
using DecomposedTaskContractExample = ProductionApp::SquadDash.DecomposedTaskContractExample;
using DecomposedTaskGroup = ProductionApp::SquadDash.DecomposedTaskGroup;
using PendingDecomposePlan = ProductionApp::SquadDash.PendingDecomposePlan;
using PendingDecomposePlanAdapter = ProductionApp::SquadDash.PendingDecomposePlanAdapter;
using PendingDecomposePlanStore = ProductionApp::SquadDash.PendingDecomposePlanStore;
using Plan = ProductionApp::SquadDash.Plan;
using PlanDefinitionEditResult = ProductionApp::SquadDash.PlanDefinitionEditResult;
using PlanApprovalGate = ProductionApp::SquadDash.PlanApprovalGate;
using PlanGateManager = ProductionApp::SquadDash.PlanGateManager;
using PlanGateStatus = ProductionApp::SquadDash.PlanGateStatus;
using PlanTaskProofRequirement = ProductionApp::SquadDash.PlanTaskProofRequirement;
using HumanCheckpointEditor = ProductionApp::SquadDash.HumanCheckpointEditor;
using PlanLifecycleStatus = ProductionApp::SquadDash.PlanLifecycleStatus;
using PlanTaskStatus = ProductionApp::SquadDash.PlanTaskStatus;
using SquadDashPaths = ProductionApp::SquadDash.SquadDashPaths;

[TestFixture]
[NonParallelizable]
internal sealed class PlanInspectorEditSessionTests
{
    [Test]
    public void IsDirty_EmptySnapshotIsClean()
    {
        var session = new PlanInspectorEditSession(() => Array.Empty<string?>());

        Assert.That(session.IsDirty, Is.False);
    }

    [TestCase("Original", "original")]
    [TestCase("Original", "Original ")]
    [TestCase(null, "")]
    [TestCase("", null)]
    [TestCase("\u00e9", "e\u0301")]
    public void IsDirty_UsesOrdinalValuesAndBecomesCleanOnRevert(string? original, string? edited)
    {
        var value = original;
        var session = new PlanInspectorEditSession(() => new[] { value });
        Assert.That(session.IsDirty, Is.False);

        value = edited;
        Assert.That(session.IsDirty, Is.True);

        value = original;
        Assert.That(session.IsDirty, Is.False);
    }

    [Test]
    public void Constructor_CopiesMutableSourceInsteadOfRetainingItsArray()
    {
        string?[] values = ["Original", null];
        var session = new PlanInspectorEditSession(() => values);

        values[0] = "Dictated edit";
        Assert.That(session.IsDirty, Is.True);

        values[0] = "Original";
        Assert.That(session.IsDirty, Is.False);
    }

    [Test]
    public void Constructor_MaterializesDeferredValuesAndReadsCurrentSource()
    {
        var values = new List<string?> { "Original" };
        var session = new PlanInspectorEditSession(() => values.Select(value => value));

        values = ["Replacement"];
        Assert.That(session.IsDirty, Is.True);

        values = ["Original"];
        Assert.That(session.IsDirty, Is.False);
    }

    [Test]
    public void AcceptChanges_CopiesCurrentValuesAndReplacesOriginalBaseline()
    {
        string?[] values = ["Original"];
        var session = new PlanInspectorEditSession(() => values);
        values[0] = "Saved edit";

        session.AcceptChanges();
        Assert.That(session.IsDirty, Is.False);

        values[0] = "Another edit";
        Assert.That(session.IsDirty, Is.True);

        values[0] = "Original";
        Assert.That(session.IsDirty, Is.True);

        values[0] = "Saved edit";
        Assert.That(session.IsDirty, Is.False);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void IsDirty_AddedOrRemovedRowsAreDirtyUntilRestored(bool addRow)
    {
        var values = new List<string?> { "First", "Second" };
        var session = new PlanInspectorEditSession(() => values);

        if (addRow)
            values.Add(null);
        else
            values.RemoveAt(1);

        Assert.That(session.IsDirty, Is.True);

        if (addRow)
            values.RemoveAt(2);
        else
            values.Add("Second");

        Assert.That(session.IsDirty, Is.False);
    }

    [Test]
    public void IsDirty_RowOrderMatters()
    {
        var values = new List<string?> { "First", "Second" };
        var session = new PlanInspectorEditSession(() => values);

        values.Reverse();
        Assert.That(session.IsDirty, Is.True);

        values.Reverse();
        Assert.That(session.IsDirty, Is.False);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void TryLeave_CleanOrRevertedValuesExitWithoutEitherCallback(bool revertEdit)
    {
        var value = "Original";
        var session = new PlanInspectorEditSession(() => new[] { value });
        if (revertEdit)
        {
            value = "Edit";
            Assert.That(session.IsDirty, Is.True);
            value = "Original";
        }

        var canLeave = session.TryLeave(
            () => throw new InvalidOperationException("Clean exit must not confirm."),
            () => throw new InvalidOperationException("Clean exit must not save."),
            out var error);

        Assert.Multiple(() =>
        {
            Assert.That(canLeave, Is.True);
            Assert.That(error, Is.Null);
        });
    }

    [TestCase(null, true)]
    [TestCase("Cannot save contract example.", false)]
    [TestCase("", false)]
    public void TryLeave_SaveConfirmsThenSavesAndOnlyNullErrorPermitsExit(string? saveError, bool expectedExit)
    {
        var value = "Original";
        var session = new PlanInspectorEditSession(() => new[] { value });
        value = "Dictated contract example";
        var calls = new List<string>();

        var canLeave = session.TryLeave(
            () =>
            {
                calls.Add("confirm");
                return PlanInspectorExitChoice.Save;
            },
            () =>
            {
                calls.Add("save");
                return saveError;
            },
            out var error);

        Assert.Multiple(() =>
        {
            Assert.That(canLeave, Is.EqualTo(expectedExit));
            Assert.That(error, Is.EqualTo(saveError));
            Assert.That(calls, Is.EqualTo(new[] { "confirm", "save" }));
            Assert.That(value, Is.EqualTo("Dictated contract example"));
        });
        if (!expectedExit)
            Assert.That(session.IsDirty, Is.True, "A failed save must preserve the unsaved draft.");
    }

    [TestCase(PlanInspectorExitChoice.Discard, true)]
    [TestCase(PlanInspectorExitChoice.Cancel, false)]
    public void TryLeave_DiscardOrCancelNeverSaves(PlanInspectorExitChoice choice, bool expectedExit)
    {
        var value = "Original";
        var session = new PlanInspectorEditSession(() => new[] { value });
        value = "Unsaved edit";
        var confirmations = 0;

        var canLeave = session.TryLeave(
            () =>
            {
                confirmations++;
                return choice;
            },
            () => throw new InvalidOperationException("Discard and Cancel must not save."),
            out var error);

        Assert.Multiple(() =>
        {
            Assert.That(canLeave, Is.EqualTo(expectedExit));
            Assert.That(error, Is.Null);
            Assert.That(confirmations, Is.EqualTo(1));
            Assert.That(value, Is.EqualTo("Unsaved edit"));
        });
        if (choice == PlanInspectorExitChoice.Cancel)
            Assert.That(session.IsDirty, Is.True);
    }

    [Test]
    public void TryLeave_FailedSaveCanBeRetriedAndAcceptedWithoutStaleError()
    {
        var value = "Original";
        var session = new PlanInspectorEditSession(() => new[] { value });
        value = "Unsaved edit";

        Assert.That(session.TryLeave(() => PlanInspectorExitChoice.Save, () => "Save failed", out var error),
            Is.False);
        Assert.That(error, Is.EqualTo("Save failed"));
        Assert.That(session.IsDirty, Is.True);

        var canLeave = session.TryLeave(
            () => PlanInspectorExitChoice.Save,
            () =>
            {
                session.AcceptChanges();
                return null;
            },
            out error);

        Assert.Multiple(() =>
        {
            Assert.That(canLeave, Is.True);
            Assert.That(error, Is.Null);
            Assert.That(session.IsDirty, Is.False);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void TryDiscard_FreshGateRollsBackEvenWhenClean_OnlyOnce(bool dirty)
    {
        var value = "Original";
        var session = new PlanInspectorEditSession(() => new[] { value });
        var discards = 0;
        session.TrackGateCreation("fresh-gate", () => { discards++; return null; });
        if (dirty)
            value = "Draft";

        Assert.That(session.FreshGateId, Is.EqualTo("fresh-gate"));
        Assert.That(session.IsDirty, Is.EqualTo(dirty));
        Assert.That(session.TryDiscard(out var error), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(error, Is.Null);
            Assert.That(discards, Is.EqualTo(1));
            Assert.That(session.FreshGateId, Is.Null);
        });
        Assert.That(session.TryDiscard(out error), Is.True);
        Assert.That(error, Is.Null);
        Assert.That(discards, Is.EqualTo(1), "A successful rollback must release its callback.");
    }

    [TestCase(false)]
    [TestCase(true)]
    public void TryLeave_CleanFreshGateCommitsWithoutCallbacks(bool revertDraft)
    {
        var value = "Original";
        var session = new PlanInspectorEditSession(() => new[] { value });
        session.TrackGateCreation("fresh-gate",
            () => throw new AssertionException("Clean navigation must retain the gate."));
        if (revertDraft)
        {
            value = "Draft";
            Assert.That(session.IsDirty, Is.True);
            value = "Original";
        }

        Assert.That(session.IsDirty, Is.False, "Creation alone must not make a field draft dirty.");
        Assert.That(session.TryLeave(
            () => throw new AssertionException("Clean navigation must not prompt."),
            () => throw new AssertionException("Clean navigation must not save."), out var error), Is.True);
        Assert.That(error, Is.Null);
        Assert.That(session.FreshGateId, Is.Null);
        Assert.That(session.TryDiscard(out error), Is.True);
        Assert.That(error, Is.Null);
    }

    [TestCase(PlanInspectorExitChoice.Discard)]
    [TestCase(PlanInspectorExitChoice.Save)]
    [TestCase(PlanInspectorExitChoice.Cancel)]
    public void TryLeave_DirtyFreshGateHonorsNoYesAndCancel(PlanInspectorExitChoice choice)
    {
        var value = "Original";
        var session = new PlanInspectorEditSession(() => new[] { value });
        var calls = new List<string>();
        session.TrackGateCreation("fresh-gate", () => { calls.Add("discard"); return null; });
        value = "Draft";

        var canLeave = session.TryLeave(
            () => { calls.Add("confirm"); return choice; },
            () => { calls.Add("save"); return null; }, out var error);

        Assert.Multiple(() =>
        {
            Assert.That(canLeave, Is.EqualTo(choice != PlanInspectorExitChoice.Cancel));
            Assert.That(error, Is.Null);
            Assert.That(calls, Is.EqualTo(choice switch
            {
                PlanInspectorExitChoice.Discard => new[] { "confirm", "discard" },
                PlanInspectorExitChoice.Save => new[] { "confirm", "save" },
                _ => new[] { "confirm" },
            }));
            Assert.That(session.FreshGateId,
                Is.EqualTo(choice == PlanInspectorExitChoice.Cancel ? "fresh-gate" : null));
            Assert.That(value, Is.EqualTo("Draft"));
        });

        if (choice == PlanInspectorExitChoice.Cancel)
            Assert.That(session.IsDirty, Is.True, "Cancel must leave the field draft open and dirty.");
        calls.Clear();
        Assert.That(session.TryDiscard(out error), Is.True);
        Assert.That(error, Is.Null);
        Assert.That(calls, Is.EqualTo(choice == PlanInspectorExitChoice.Cancel
            ? new[] { "discard" } : Array.Empty<string>()));
        Assert.That(session.FreshGateId, Is.Null);
    }

    [TestCase("Save failed")]
    [TestCase("")]
    public void TryLeave_FreshGateSaveFailureRetainsMarkerUntilSuccessfulRetry(string failure)
    {
        var value = "Original";
        var session = new PlanInspectorEditSession(() => new[] { value });
        session.TrackGateCreation("fresh-gate",
            () => throw new AssertionException("Saving must not roll back the gate."));
        value = "Draft";
        var saves = 0;

        Assert.That(session.TryLeave(() => PlanInspectorExitChoice.Save,
            () => { saves++; return failure; }, out var error), Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(error, Is.EqualTo(failure));
            Assert.That(session.FreshGateId, Is.EqualTo("fresh-gate"));
            Assert.That(session.IsDirty, Is.True);
            Assert.That(value, Is.EqualTo("Draft"));
        });

        Assert.That(session.TryLeave(() => PlanInspectorExitChoice.Save,
            () => { saves++; return null; }, out error), Is.True);
        Assert.That(error, Is.Null);
        Assert.That(saves, Is.EqualTo(2));
        Assert.That(session.FreshGateId, Is.Null);
        Assert.That(session.TryDiscard(out error), Is.True);
        Assert.That(error, Is.Null);
    }

    [TestCase(false, "Rollback failed")]
    [TestCase(true, "Rollback failed")]
    [TestCase(false, "")]
    [TestCase(true, "")]
    public void TryDiscard_FreshGateFailureRetainsMarkerAndCallbackForRetry(bool navigate, string failure)
    {
        var value = "Original";
        var session = new PlanInspectorEditSession(() => new[] { value });
        string? discardError = failure;
        var discards = 0;
        session.TrackGateCreation("fresh-gate", () => { discards++; return discardError; });
        value = "Draft";

        bool Discard(out string? error) => navigate
            ? session.TryLeave(() => PlanInspectorExitChoice.Discard,
                () => throw new AssertionException("No must not save."), out error)
            : session.TryDiscard(out error);

        Assert.That(Discard(out var error), Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(error, Is.EqualTo(failure));
            Assert.That(discards, Is.EqualTo(1));
            Assert.That(session.FreshGateId, Is.EqualTo("fresh-gate"));
            Assert.That(session.IsDirty, Is.True);
            Assert.That(value, Is.EqualTo("Draft"));
        });

        discardError = null;
        Assert.That(Discard(out error), Is.True);
        Assert.That(error, Is.Null);
        Assert.That(discards, Is.EqualTo(2));
        Assert.That(session.FreshGateId, Is.Null);
        Assert.That(session.TryDiscard(out error), Is.True);
        Assert.That(error, Is.Null);
        Assert.That(discards, Is.EqualTo(2));
    }

    [Test]
    public void AcceptChanges_FreshGateIsCommittedAndLaterDraftDiscardDoesNotRollBack()
    {
        var value = "Original";
        var session = new PlanInspectorEditSession(() => new[] { value });
        session.TrackGateCreation("fresh-gate",
            () => throw new AssertionException("An accepted gate must not be rolled back."));
        value = "Saved";

        session.AcceptChanges();
        Assert.That(session.IsDirty, Is.False);
        Assert.That(session.FreshGateId, Is.Null);
        value = "Later draft";
        Assert.That(session.IsDirty, Is.True);
        Assert.That(session.TryDiscard(out var error), Is.True);
        Assert.That(error, Is.Null);
        value = "Saved";
        Assert.That(session.IsDirty, Is.False);
    }

    [Test]
    public void LiveTextBox_ProgrammaticDictationWithoutKeyboardEventsBlocksExitAndRevertIsClean()
    {
        WpfTestContext.Run(() =>
        {
            var text = new TextBox { Text = "Original example" };
            var row = new StackPanel();
            row.Children.Add(text);
            var root = new StackPanel();
            root.Children.Add(new Border { Tag = "example-id", Child = row });
            var session = new PlanInspectorEditSession(() => ReadEditorValues(root));
            var keyboardEvents = 0;
            text.PreviewKeyDown += (_, _) => keyboardEvents++;
            text.KeyDown += (_, _) => keyboardEvents++;
            text.PreviewTextInput += (_, _) => keyboardEvents++;
            text.TextInput += (_, _) => keyboardEvents++;

            Assert.That(session.IsDirty, Is.False);
            text.Text = "Voice-dictated contract example";

            Assert.That(session.IsDirty, Is.True);
            Assert.That(session.TryLeave(() => PlanInspectorExitChoice.Save, () => "Save failed", out var error),
                Is.False);
            Assert.That(error, Is.EqualTo("Save failed"));
            Assert.That(session.IsDirty, Is.True);
            Assert.That(text.Text, Is.EqualTo("Voice-dictated contract example"));

            text.Text = "Original example";
            Assert.Multiple(() =>
            {
                Assert.That(session.IsDirty, Is.False);
                Assert.That(keyboardEvents, Is.Zero);
            });
        });
    }

    [TestCase(null, true)]
    [TestCase(null, false)]
    [TestCase(false, true)]
    [TestCase(true, null)]
    public void LiveCheckBox_NullAndBooleanChangesAreDirtyUntilReverted(bool? original, bool? edited)
    {
        WpfTestContext.Run(() =>
        {
            var check = new CheckBox { IsThreeState = true, IsChecked = original };
            var session = new PlanInspectorEditSession(() => ReadEditorValues(check));
            Assert.That(ReadEditorValues(check), Is.EqualTo(new[] { original?.ToString() }));
            Assert.That(session.IsDirty, Is.False);

            check.IsChecked = edited;
            Assert.That(ReadEditorValues(check), Is.EqualTo(new[] { edited?.ToString() }));
            Assert.That(session.IsDirty, Is.True);

            check.IsChecked = original;
            Assert.That(session.IsDirty, Is.False);
        });
    }

    [Test]
    public void ReadEditorValues_TraversesNestedEditorsInOrderAndIncludesExampleIds()
    {
        WpfTestContext.Run(() =>
        {
            var row = new StackPanel();
            row.Children.Add(new TextBox { Text = "Example text" });
            row.Children.Add(new CheckBox { IsChecked = false });
            row.Children.Add(new CheckBox { IsThreeState = true, IsChecked = null });
            var example = new Border { Tag = "example-1", Child = row };
            var root = new StackPanel();
            root.Children.Add(new TextBlock { Text = "Ignored label" });
            root.Children.Add(new Border { Child = new TextBox { Text = "Title" } });
            root.Children.Add(example);
            root.Children.Add(new Border { Tag = "empty-example" });
            root.Children.Add(new Border { Tag = 42 });
            var session = new PlanInspectorEditSession(() => ReadEditorValues(root));

            Assert.That(ReadEditorValues(root),
                Is.EqualTo(new string?[] { "Title", "example-1", "Example text", "False", null, "empty-example" }));
            Assert.That(session.IsDirty, Is.False);

            example.Tag = "replacement-example";
            Assert.That(session.IsDirty, Is.True, "Identical text in a different example is still a change.");

            example.Tag = "example-1";
            Assert.That(session.IsDirty, Is.False);

            root.Children.Remove(example);
            Assert.That(session.IsDirty, Is.True);

            root.Children.Insert(2, example);
            Assert.That(session.IsDirty, Is.False);
        });
    }

    [Test]
    public void LiveMarkdownEditor_ReadsGetTextAndDetectsProgrammaticEditAndRevert()
    {
        RunWithEditorResources(() =>
        {
            using var workspace = new TestWorkspace();
            using var editor = new AvalonEditMarkdownEditor(
                new ApplicationSettingsStore(workspace.GetPath("settings.json")));
            editor.SetText("Original\n**example**");
            var root = new Border { Child = editor };
            var session = new PlanInspectorEditSession(() => ReadEditorValues(root));

            Assert.That(ReadEditorValues(root), Is.EqualTo(new[] { editor.GetText() }));
            Assert.That(session.IsDirty, Is.False);

            editor.SetText("Dictated\n**contract example**");
            Assert.That(ReadEditorValues(root), Is.EqualTo(new[] { "Dictated\n**contract example**" }));
            Assert.That(session.IsDirty, Is.True);

            editor.SetText("Original\n**example**");
            Assert.That(session.IsDirty, Is.False);
        });
    }

    [Test]
    public void Viewer_RefreshAndRebuildPreserveDirtyDocumentControlsAndAvalonEditor()
    {
        RunWithViewer(fixture =>
        {
            var draft = BeginTaskDraft(fixture.Window);
            var oldViewer = GetField<FlowDocumentScrollViewer>(fixture.Window, "_detailViewer");
            var avalonDocument = draft.Description.Editor.Document;

            InvokeViewer(fixture.Window, "RefreshDetailPanel");
            AssertDraftPreserved(fixture.Window, draft);

            InvokeViewer(fixture.Window, "BuildContent", fixture.Pending, fixture.Durable);
            AssertDraftPreserved(fixture.Window, draft);
            var newViewer = GetField<FlowDocumentScrollViewer>(fixture.Window, "_detailViewer");
            Assert.Multiple(() =>
            {
                Assert.That(newViewer, Is.Not.SameAs(oldViewer));
                Assert.That(newViewer.Document, Is.SameAs(draft.Document));
                Assert.That(oldViewer.Document, Is.Not.SameAs(draft.Document),
                    "The old viewer must release the document before it is reparented.");
            });

            draft.Description.SetText("Still editable after reparenting");
            Assert.Multiple(() =>
            {
                Assert.That(draft.Description.Editor.Document, Is.SameAs(avalonDocument));
                Assert.That(draft.Description.GetText(), Is.EqualTo("Still editable after reparenting"));
                Assert.That(draft.Session.IsDirty, Is.True);
            });
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Viewer_LiveUpdateFreezesOrDeletesSelectedTask_KeepsDraftAndRejectsSave(bool deleteTask)
    {
        RunWithViewer(fixture =>
        {
            var draft = BeginTaskDraft(fixture.Window);
            var updated = fixture.Durable with
            {
                LifecycleStatus = PlanLifecycleStatus.Executing,
                Tasks = deleteTask
                    ? fixture.Durable.Tasks.Where(task => task.TaskId != ViewerFixture.TaskId).ToArray()
                    : fixture.Durable.Tasks.Select(task => task.TaskId == ViewerFixture.TaskId
                        ? task with { Status = PlanTaskStatus.Executing }
                        : task).ToArray(),
                Progress = fixture.Durable.Progress with
                {
                    TotalCount = deleteTask ? 1 : 2,
                    ExecutingTaskId = deleteTask ? null : ViewerFixture.TaskId,
                },
            };

            InvokeViewer(fixture.Window, "ApplyLiveUpdate", updated);
            DrainViewerDispatcher();

            Assert.That(GetField<Plan>(fixture.Window, "_durablePlan"), Is.SameAs(updated));
            AssertDraftPreserved(fixture.Window, draft);
            var error = InvokeViewer(fixture.Window, "SaveInspectorChanges");
            Assert.Multiple(() =>
            {
                Assert.That(error, Is.TypeOf<string>().And.Not.Empty);
                Assert.That(fixture.SaveCalls, Is.Zero, "Invalidated drafts must not reach persistence.");
                Assert.That(GetField<TextBlock>(fixture.Window, "_inspectorEditorStatus").Text,
                    Is.EqualTo(error));
            });
            AssertDraftPreserved(fixture.Window, draft);
            Assert.DoesNotThrow(() => draft.Description.SetText("Draft\n**description**"),
                "The preserved Avalon editor must not have been disposed by the live rebuild.");
        });
    }

    [Test]
    public void Viewer_SaveFailureKeepsCurrentDraft_RetryPersistsValuesAndExitsEditing()
    {
        RunWithViewer(fixture =>
        {
            var draft = BeginTaskDraft(fixture.Window);
            fixture.SaveError = "Simulated persistence failure";

            Assert.That(InvokeViewer(fixture.Window, "SaveInspectorChanges"), Is.EqualTo(fixture.SaveError));
            Assert.That(fixture.SaveCalls, Is.EqualTo(1));
            Assert.That(GetField<TextBlock>(fixture.Window, "_inspectorEditorStatus").Text,
                Is.EqualTo(fixture.SaveError));
            AssertDraftPreserved(fixture.Window, draft);
            Assert.That(fixture.Store.Load(ViewerFixture.GroupId)!.Group.Tasks[0].Title, Is.EqualTo("First"));

            fixture.SaveError = null;
            Assert.That(InvokeViewer(fixture.Window, "SaveInspectorChanges"), Is.Null);
            DrainViewerDispatcher();

            var saved = fixture.Store.Load(ViewerFixture.GroupId)!.Group.Tasks
                .Single(task => task.Id == ViewerFixture.TaskId);
            var displayed = GetField<PendingDecomposePlan>(fixture.Window, "_plan").Group.Tasks
                .Single(task => task.Id == ViewerFixture.TaskId);
            Assert.Multiple(() =>
            {
                Assert.That(fixture.SaveCalls, Is.EqualTo(2));
                Assert.That(GetField<bool>(fixture.Window, "_isInspectorEditing"), Is.False);
                Assert.That(GetField<PlanInspectorEditSession?>(fixture.Window, "_inspectorEditSession"), Is.Null);
                Assert.That(GetField<object>(fixture.Window, "_selectedElement"), Is.EqualTo(draft.Selection));
                Assert.That(saved.Title, Is.EqualTo("Draft title"));
                Assert.That(saved.Description, Is.EqualTo("Draft\n**description**"));
                Assert.That(saved.ContractExamples!.Single().Input, Is.EqualTo("Dictated contract input"));
                Assert.That(displayed.Title, Is.EqualTo(saved.Title));
                Assert.That(displayed.Description, Is.EqualTo(saved.Description));
                Assert.That(displayed.ContractExamples!.Single().Input,
                    Is.EqualTo(saved.ContractExamples!.Single().Input));
            });
        });
    }

    [Test]
    public void Viewer_RefreshPlanThenSave_PreservesUpdatedNonEditorTaskFields()
    {
        RunWithViewer(fixture =>
        {
            BeginTaskDraft(fixture.Window);
            var updated = fixture.Durable with
            {
                Tasks = fixture.Durable.Tasks.Select(task => task.TaskId == ViewerFixture.TaskId
                    ? task with { DependsOn = [ViewerFixture.GroupId + "-002"], Priority = "high" }
                    : task).ToArray(),
            };
            var pending = PendingDecomposePlanAdapter.FromPlan(updated);
            fixture.Window.RefreshPlan(pending, updated);
            Assert.That(GetField<Plan>(fixture.Window, "_durablePlan"), Is.SameAs(updated),
                "Save callbacks must see the published state before the deferred visual rebuild.");
            DrainViewerDispatcher();

            Assert.That(InvokeViewer(fixture.Window, "SaveInspectorChanges"), Is.Null);
            var saved = fixture.Store.Load(ViewerFixture.GroupId)!.Group.Tasks
                .Single(task => task.Id == ViewerFixture.TaskId);
            Assert.Multiple(() =>
            {
                Assert.That(saved.Title, Is.EqualTo("Draft title"));
                Assert.That(saved.DependsOn, Is.EqualTo(new[] { ViewerFixture.GroupId + "-002" }));
                Assert.That(saved.Priority, Is.EqualTo("high"));
            });
        });
    }

    [Test]
    public void Viewer_LeavingRevertedDraft_RemovesEditorEvenWithoutFurtherNavigation()
    {
        RunWithViewer(fixture =>
        {
            var draft = BeginTaskDraft(fixture.Window);
            draft.Title.Text = "First";
            draft.ExampleInput.Text = "Original input";
            draft.Description.SetText("Original description");
            Assert.That(draft.Session.IsDirty, Is.False);

            Assert.That(InvokeViewer(fixture.Window, "TryLeaveInspectorEdit"), Is.True);
            Assert.Multiple(() =>
            {
                Assert.That(fixture.SaveCalls, Is.Zero);
                Assert.That(GetField<bool>(fixture.Window, "_isInspectorEditing"), Is.False);
                Assert.That(GetField<PlanInspectorEditSession?>(fixture.Window, "_inspectorEditSession"), Is.Null);
                Assert.That(GetField<AvalonEditMarkdownEditor?>(fixture.Window, "_taskDescriptionEditor"), Is.Null);
                Assert.That(GetField<object>(fixture.Window, "_selectedElement"), Is.EqualTo(draft.Selection));
            });
        });
    }

    [TestCase(true, false)]
    [TestCase(false, false)]
    [TestCase(true, true)]
    [TestCase(false, true)]
    public void Viewer_ReviewGuidanceSave_UsesSynchronousPublishedState(bool publishChanges, bool titleOnly)
    {
        RunWithViewer(fixture =>
        {
            var plan = fixture.Durable with
            {
                LifecycleStatus = PlanLifecycleStatus.AwaitingApproval,
                ApprovalGates =
                [
                    new PlanApprovalGate("gate-one", "Original guidance", [ViewerFixture.TaskId],
                        [ViewerFixture.GroupId + "-002"], PlanGateStatus.AwaitingApproval,
                        Question: "Is the behavior correct?"),
                ],
            };
            PlanViewerWindow? window = null;
            var saveCalls = 0;
            window = new PlanViewerWindow(
                PendingDecomposePlanAdapter.FromPlan(plan), plan.Branch, 12,
                durablePlan: plan, isReadOnlyFixture: true,
                onGatesChanged: updated =>
                {
                    saveCalls++;
                    if (publishChanges)
                        window!.RefreshPlan(PendingDecomposePlanAdapter.FromPlan(updated), updated);
                });
            try
            {
                InvokeViewer(window, "SelectElement", "gate", "0");
                ViewerField("_isInspectorEditing").SetValue(window, true);
                InvokeViewer(window, "RefreshDetailPanel");
                var document = GetField<FlowDocument>(window, "_detailDocument");
                var editor = document.Blocks.OfType<BlockUIContainer>()
                    .SelectMany(block => EditorDescendants(block.Child)).OfType<TextBox>()
                    .Single(text => text.Text == (titleOnly ? "Human checkpoint" : "Original guidance"));
                var session = GetField<PlanInspectorEditSession>(window, "_inspectorEditSession");
                editor.Text = "Dictated review guidance";

                var error = InvokeViewer(window, "SaveInspectorChanges");
                Assert.That(saveCalls, Is.EqualTo(1));
                if (publishChanges)
                {
                    Assert.That(error, Is.Null);
                    Assert.That(session.IsDirty, Is.False);
                    var savedGate = GetField<Plan>(window, "_durablePlan").ApprovalGates[0];
                    Assert.That(titleOnly ? savedGate.Title : savedGate.Message,
                        Is.EqualTo(editor.Text));
                }
                else
                {
                    Assert.That(error, Is.TypeOf<string>().And.Not.Empty);
                    Assert.That(session.IsDirty, Is.True);
                }
                DrainViewerDispatcher();
                Assert.That(GetField<FlowDocument>(window, "_detailDocument"), Is.SameAs(document));
                Assert.That(editor.Text, Is.EqualTo("Dictated review guidance"));
            }
            finally
            {
                ViewerField("_inspectorEditSession").SetValue(window, null);
                ViewerField("_isInspectorEditing").SetValue(window, false);
                window.Close();
                DrainViewerDispatcher();
            }
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Viewer_CheckpointFields_HideSchemaAndTrackEveryDraftField(bool active)
    {
        RunWithCheckpoint(active, (window, readPlan) =>
        {
            var panel = CheckpointPanel(window);
            var boxes = EditorDescendants(panel).OfType<TextBox>().ToArray();
            var labels = EditorDescendants(panel).OfType<TextBlock>().Select(text => text.Text).ToArray();
            var session = GetField<PlanInspectorEditSession>(window, "_inspectorEditSession");
            Assert.Multiple(() =>
            {
                Assert.That(boxes.Select(box => box.Text),
                    Is.EqualTo(new[] { "Preview review", "Does it render?", "Check both themes." }));
                Assert.That(labels, Does.Contain("After Step 1 \u00b7 before Step 2"));
                Assert.That(labels.Any(text => text.Contains("ID") || text.Contains("proofType") ||
                    text.Contains("accessMode")), Is.False);
                Assert.That(boxes[0].AcceptsReturn, Is.False);
                Assert.That(boxes[2].AcceptsReturn, Is.True);
                Assert.That(session.IsDirty, Is.False);
            });
            foreach (var box in boxes)
            {
                var original = box.Text;
                box.Text += " Edited";
                Assert.That(session.IsDirty, Is.True);
                Assert.That(session.TryLeave(() => PlanInspectorExitChoice.Cancel,
                    () => throw new AssertionException("Cancel must not save."), out _), Is.False);
                box.Text = original;
                Assert.That(session.IsDirty, Is.False);
            }
            boxes[0].Text = "Renamed preview";
            boxes[2].Text = "";
            Assert.That(InvokeViewer(window, "SaveInspectorChanges"), Is.Null);
            var gate = readPlan().ApprovalGates.Single();
            Assert.Multiple(() =>
            {
                Assert.That(gate.Title, Is.EqualTo("Renamed preview"));
                Assert.That(gate.Message, Is.Empty);
                Assert.That(gate.ProofRequirements, Is.Null.Or.Empty);
                Assert.That(gate.GateId, Is.EqualTo("checkpoint-one"));
                Assert.That(gate.AfterTaskIds, Is.EqualTo(new[] { ViewerFixture.TaskId }));
                Assert.That(gate.BeforeTaskIds, Is.EqualTo(new[] { ViewerFixture.GroupId + "-002" }));
            });
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Viewer_CheckpointRows_DefaultGenerateRemoveAndPreserveDraftOnInvalidSave(bool active)
    {
        RunWithCheckpoint(active, (window, readPlan) =>
        {
            var panel = CheckpointPanel(window);
            var session = GetField<PlanInspectorEditSession>(window, "_inspectorEditSession");
            ClickEditorButton(panel, "+ Add check");
            Assert.That(session.IsDirty, Is.True);
            var error = InvokeViewer(window, "SaveInspectorChanges");
            Assert.That(error, Is.TypeOf<string>().And.Contains("Check 1"));
            Assert.That(session.IsDirty, Is.True);
            Assert.That(readPlan().ApprovalGates[0].ProofRequirements, Is.Null.Or.Empty);
            var boxes = EditorDescendants(panel).OfType<TextBox>().ToArray();
            boxes[3].Text = "Is dark mode readable?";
            var document = GetField<FlowDocument>(window, "_detailDocument");
            window.RefreshPlan(PendingDecomposePlanAdapter.FromPlan(readPlan()), readPlan());
            DrainViewerDispatcher();
            Assert.That(GetField<FlowDocument>(window, "_detailDocument"), Is.SameAs(document));
            Assert.That(boxes[3].Text, Is.EqualTo("Is dark mode readable?"));
            Assert.That(InvokeViewer(window, "SaveInspectorChanges"), Is.Null);
            var proof = readPlan().ApprovalGates.Single().ProofRequirements!.Single();
            Assert.Multiple(() =>
            {
                Assert.That(proof.RequirementId, Does.Match("^[a-z][a-z0-9]*(?:-[a-z0-9]+)*$"));
                Assert.That(proof.ProofType, Is.EqualTo("human-observation"));
                Assert.That(proof.AccessMode, Is.EqualTo("directly-reachable"));
                Assert.That(proof.Description, Is.EqualTo("Is dark mode readable?"));
                Assert.That(proof.Question, Is.EqualTo(proof.Description));
            });
            if (!active)
            {
                DrainViewerDispatcher();
                InvokeViewer(window, "SelectElement", "gate", "checkpoint-one");
                ViewerField("_isInspectorEditing").SetValue(window, true);
                InvokeViewer(window, "RefreshDetailPanel");
            }
            panel = CheckpointPanel(window);
            session = GetField<PlanInspectorEditSession>(window, "_inspectorEditSession");
            ClickEditorButton(panel, "\u2715");
            Assert.That(session.IsDirty, Is.True);
            Assert.That(InvokeViewer(window, "SaveInspectorChanges"), Is.Null);
            Assert.That(readPlan().ApprovalGates.Single().ProofRequirements, Is.Null.Or.Empty);
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Viewer_CheckpointSplit_ConvertsQuestionsAndRetainsTrailingInstructions(bool active)
    {
        RunWithCheckpoint(active, (window, readPlan) =>
        {
            var panel = CheckpointPanel(window);
            var boxes = EditorDescendants(panel).OfType<TextBox>().ToArray();
            boxes[1].Text = "Does it render? Does it persist? Restart to check.";
            Assert.That(InvokeViewer(window, "SaveInspectorChanges"),
                Is.TypeOf<string>().And.Contains("one Yes/No"));
            ClickEditorButton(panel, "Split into separate checks");
            boxes = EditorDescendants(panel).OfType<TextBox>().ToArray();
            Assert.Multiple(() =>
            {
                Assert.That(boxes[1].Text, Is.EqualTo("Are all individual checks satisfied?"));
                Assert.That(boxes[2].Text, Does.Contain("Check both themes.").And.Contains("Restart to check."));
                Assert.That(boxes[3].Text, Is.EqualTo("Does it render?"));
                Assert.That(boxes[5].Text, Is.EqualTo("Does it persist?"));
            });
            boxes[3].Text = "Is light mode readable? Is dark mode readable? Check contrast.";
            ClickEditorButton(panel, "Split into separate checks");
            Assert.That(InvokeViewer(window, "SaveInspectorChanges"), Is.Null);
            var checks = readPlan().ApprovalGates.Single().ProofRequirements!;
            Assert.Multiple(() =>
            {
                Assert.That(checks.Select(check => check.Question), Is.EqualTo(new[]
                {
                    "Is light mode readable?", "Is dark mode readable?", "Does it persist?",
                }));
                Assert.That(checks.Take(2).Select(check => check.Description),
                    Is.All.EqualTo("Check contrast."));
                Assert.That(checks.Select(check => check.RequirementId).Distinct().Count(), Is.EqualTo(3));
            });
        });
    }

    [Test]
    public void Viewer_CheckpointChecks_EnforceLimitForAddingAndSplitting()
    {
        RunWithCheckpoint(false, (window, _) =>
        {
            var panel = CheckpointPanel(window);
            for (var index = 0; index < HumanCheckpointEditor.MaxChecks; index++)
                ClickEditorButton(panel, "+ Add check");
            var add = EditorDescendants(panel).OfType<Button>()
                .Single(button => Equals(button.Content, "+ Add check"));
            Assert.That(add.IsEnabled, Is.False);
            var boxes = EditorDescendants(panel).OfType<TextBox>().ToArray();
            boxes[1].Text = "Does it render? Does it persist?";
            var split = EditorDescendants(panel).OfType<Button>()
                .Single(button => Equals(button.Content, "Split into separate checks") &&
                    button.Visibility == Visibility.Visible);
            Assert.That(split.IsEnabled, Is.False);
            Assert.That(EditorDescendants(panel).OfType<TextBlock>().Any(text =>
                text.Text.Contains("Remove some checks first")), Is.True);
            split.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(EditorDescendants(panel).OfType<TextBox>().Count(),
                Is.EqualTo(3 + 2 * HumanCheckpointEditor.MaxChecks));
            var removes = EditorDescendants(panel).OfType<Button>()
                .Where(button => Equals(button.Content, "\u2715")).Take(2).ToArray();
            foreach (var remove in removes)
                remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(add.IsEnabled, Is.True);
            Assert.That(split.IsEnabled, Is.True);
            split.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.That(add.IsEnabled, Is.False);
            Assert.That(EditorDescendants(panel).OfType<TextBox>().Count(),
                Is.EqualTo(3 + 2 * HumanCheckpointEditor.MaxChecks));
        });
    }

    [TestCase(true, false, false)]
    [TestCase(true, true, false)]
    [TestCase(false, false, false)]
    [TestCase(false, true, false)]
    [TestCase(true, false, true)]
    [TestCase(true, true, true)]
    [TestCase(false, false, true)]
    [TestCase(false, true, true)]
    public void Viewer_FreshBeforeOrAfterGate_CancelEditRemovesPersistedCheckpoint(
        bool before, bool dirty, bool publishDuringSave)
    {
        RunWithViewer(fixture =>
        {
            fixture.PublishDuringSave = publishDuringSave;
            var original = PrepareGatePlan(fixture);
            var session = BeginGateCreation(fixture, original, before);
            var gateId = session.FreshGateId;
            if (dirty)
                GetField<TextBox>(fixture.Window, "_inspectorPrimaryEditor").Text = "Unsaved checkpoint title";
            Assert.That(session.IsDirty, Is.EqualTo(dirty));
            var created = ReadSavedPlan(fixture).ApprovalGates.Single();
            Assert.Multiple(() =>
            {
                Assert.That(created.GateId, Is.EqualTo(gateId));
                Assert.That(created.AfterTaskIds, Is.EqualTo(new[] { ViewerFixture.TaskId }));
                Assert.That(created.BeforeTaskIds, Is.EqualTo(new[] { ViewerFixture.GroupId + "-002" }));
                Assert.That(created.PresentationAnchor, Is.EqualTo(before
                    ? "task-before:" + ViewerFixture.GroupId + "-002"
                    : "task-after:" + ViewerFixture.TaskId));
            });

            ClickInspectorToolbar(fixture.Window, "Cancel edit");
            DrainViewerDispatcher();

            Assert.Multiple(() =>
            {
                Assert.That(ReadSavedPlan(fixture).ApprovalGates, Is.Empty);
                Assert.That(ReadSavedPlan(fixture).SuppressedApprovalGates, Is.Null.Or.Empty);
                Assert.That(GetField<Plan>(fixture.Window, "_durablePlan").ApprovalGates, Is.Empty);
                Assert.That(GetField<Plan>(fixture.Window, "_durablePlan").SuppressedApprovalGates,
                    Is.Null.Or.Empty);
                Assert.That(GetField<PendingDecomposePlan>(fixture.Window, "_plan").Group.ApprovalGates,
                    Is.Null.Or.Empty);
                Assert.That(GetField<bool>(fixture.Window, "_isInspectorEditing"), Is.False);
                Assert.That(GetField<PlanInspectorEditSession?>(fixture.Window, "_inspectorEditSession"), Is.Null);
                Assert.That(session.FreshGateId, Is.Null);
                Assert.That(fixture.SaveCalls, Is.EqualTo(2));
            });
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Viewer_ExpandedBeforeOrAfterGate_CancelEditRestoresPersistedBoundaryAndContract(bool before)
    {
        RunWithViewer(fixture =>
        {
            fixture.PublishDuringSave = true;
            var original = PrepareGatePlan(fixture, existingGate: true);
            var prior = original.ApprovalGates.Single();
            var session = BeginGateCreation(fixture, original, before);
            var expanded = ReadSavedPlan(fixture).ApprovalGates.Single();
            Assert.Multiple(() =>
            {
                Assert.That(expanded.GateId, Is.EqualTo(prior.GateId));
                Assert.That(expanded.BeforeTaskIds, Is.EquivalentTo(new[]
                {
                    ViewerFixture.GroupId + "-002", ViewerFixture.GroupId + "-003",
                }));
                Assert.That(expanded.BeforeTaskIds, Is.Not.EqualTo(prior.BeforeTaskIds));
                Assert.That(expanded.PresentationAnchor, Is.Not.EqualTo(prior.PresentationAnchor));
            });
            var boxes = EditorDescendants(CheckpointPanel(fixture.Window)).OfType<TextBox>().ToArray();
            boxes[0].Text = "Discard this title";
            boxes[1].Text = "Discard this question?";
            boxes[2].Text = "Discard these instructions.";
            boxes[3].Text = "Discard this check?";
            Assert.That(session.IsDirty, Is.True);

            ClickInspectorToolbar(fixture.Window, "Cancel edit");
            DrainViewerDispatcher();

            AssertGateDefinition(ReadSavedPlan(fixture).ApprovalGates.Single(), prior);
            AssertGateDefinition(GetField<Plan>(fixture.Window, "_durablePlan").ApprovalGates.Single(), prior);
            Assert.Multiple(() =>
            {
                Assert.That(session.FreshGateId, Is.Null);
                Assert.That(GetField<bool>(fixture.Window, "_isInspectorEditing"), Is.False);
                Assert.That(GetField<PlanInspectorEditSession?>(fixture.Window, "_inspectorEditSession"), Is.Null);
                Assert.That(fixture.SaveCalls, Is.EqualTo(2));
            });
        });
    }

    [TestCase(true)]
    [TestCase(false)]
    public void Viewer_FreshGate_CleanNavigationRetainsPersistedDefaultAndClearsTracking(bool before)
    {
        RunWithViewer(fixture =>
        {
            var original = PrepareGatePlan(fixture);
            var session = BeginGateCreation(fixture, original, before);
            var created = ReadSavedPlan(fixture).ApprovalGates.Single();
            var selection = GetField<object>(fixture.Window, "_selectedElement");

            InvokeViewer(fixture.Window, "SelectElement", "task", ViewerFixture.TaskId);
            DrainViewerDispatcher();

            AssertGateDefinition(ReadSavedPlan(fixture).ApprovalGates.Single(), created);
            Assert.Multiple(() =>
            {
                Assert.That(fixture.SaveCalls, Is.EqualTo(1), "Clean navigation must not persist a rollback.");
                Assert.That(session.FreshGateId, Is.Null);
                Assert.That(GetField<bool>(fixture.Window, "_isInspectorEditing"), Is.False);
                Assert.That(GetField<PlanInspectorEditSession?>(fixture.Window, "_inspectorEditSession"), Is.Null);
                Assert.That(GetField<object>(fixture.Window, "_selectedElement"), Is.Not.EqualTo(selection));
            });
            Assert.That(session.TryDiscard(out var error), Is.True);
            Assert.That(error, Is.Null);
            Assert.That(fixture.SaveCalls, Is.EqualTo(1), "The abandoned session must not retain its rollback.");
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Viewer_FreshGate_SaveCommitsThenLaterCancelOnlyDiscardsFieldDraft(bool editBeforeSave)
    {
        RunWithViewer(fixture =>
        {
            var original = PrepareGatePlan(fixture);
            BeginGateCreation(fixture, original, before: true);
            var created = ReadSavedPlan(fixture).ApprovalGates.Single();
            if (editBeforeSave)
                GetField<TextBox>(fixture.Window, "_inspectorPrimaryEditor").Text = "Committed checkpoint";

            ClickInspectorToolbar(fixture.Window, "Save changes");
            DrainViewerDispatcher();

            var saved = ReadSavedPlan(fixture).ApprovalGates.Single();
            Assert.Multiple(() =>
            {
                Assert.That(saved.GateId, Is.EqualTo(created.GateId));
                Assert.That(saved.Title, Is.EqualTo(editBeforeSave ? "Committed checkpoint" : "Human checkpoint"));
                Assert.That(fixture.SaveCalls, Is.EqualTo(2));
                Assert.That(GetField<bool>(fixture.Window, "_isInspectorEditing"), Is.False);
                Assert.That(GetField<PlanInspectorEditSession?>(fixture.Window, "_inspectorEditSession"), Is.Null);
            });

            ClickInspectorToolbar(fixture.Window, "Edit Approval");
            var laterSession = GetField<PlanInspectorEditSession>(fixture.Window, "_inspectorEditSession");
            Assert.That(laterSession.FreshGateId, Is.Null);
            GetField<TextBox>(fixture.Window, "_inspectorPrimaryEditor").Text = "Discard only this later draft";
            Assert.That(laterSession.IsDirty, Is.True);
            ClickInspectorToolbar(fixture.Window, "Cancel edit");
            DrainViewerDispatcher();

            AssertGateDefinition(ReadSavedPlan(fixture).ApprovalGates.Single(), saved);
            AssertGateDefinition(GetField<Plan>(fixture.Window, "_durablePlan").ApprovalGates.Single(), saved);
            Assert.That(fixture.SaveCalls, Is.EqualTo(2));
            Assert.That(GetField<bool>(fixture.Window, "_isInspectorEditing"), Is.False);
        });
    }

    [Test]
    public void Viewer_FreshGate_SaveFailurePreservesTrackingAndCancelStillRemovesCheckpoint()
    {
        RunWithViewer(fixture =>
        {
            var original = PrepareGatePlan(fixture);
            var session = BeginGateCreation(fixture, original, before: true);
            var created = ReadSavedPlan(fixture).ApprovalGates.Single();
            var title = GetField<TextBox>(fixture.Window, "_inspectorPrimaryEditor");
            title.Text = "Unsaved checkpoint";
            fixture.SaveError = "Simulated checkpoint save failure";

            ClickInspectorToolbar(fixture.Window, "Save changes");
            DrainViewerDispatcher();

            Assert.Multiple(() =>
            {
                Assert.That(GetField<PlanInspectorEditSession>(fixture.Window, "_inspectorEditSession"),
                    Is.SameAs(session));
                Assert.That(session.FreshGateId, Is.EqualTo(created.GateId));
                Assert.That(session.IsDirty, Is.True);
                Assert.That(title.Text, Is.EqualTo("Unsaved checkpoint"));
                Assert.That(GetField<TextBlock>(fixture.Window, "_inspectorEditorStatus").Text,
                    Is.EqualTo(fixture.SaveError));
                Assert.That(GetField<bool>(fixture.Window, "_isInspectorEditing"), Is.True);
            });
            AssertGateDefinition(ReadSavedPlan(fixture).ApprovalGates.Single(), created);

            fixture.SaveError = null;
            ClickInspectorToolbar(fixture.Window, "Cancel edit");
            DrainViewerDispatcher();

            Assert.That(ReadSavedPlan(fixture).ApprovalGates, Is.Empty);
            Assert.That(session.FreshGateId, Is.Null);
            Assert.That(GetField<bool>(fixture.Window, "_isInspectorEditing"), Is.False);
            Assert.That(fixture.SaveCalls, Is.EqualTo(3));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Viewer_GateRollbackFailurePreservesSessionDraftAndPersistedGateUntilRetry(bool expanded)
    {
        RunWithViewer(fixture =>
        {
            var original = PrepareGatePlan(fixture, existingGate: expanded);
            var session = BeginGateCreation(fixture, original, before: false);
            var created = ReadSavedPlan(fixture).ApprovalGates.Single();
            var document = GetField<FlowDocument>(fixture.Window, "_detailDocument");
            var title = GetField<TextBox>(fixture.Window, "_inspectorPrimaryEditor");
            title.Text = "Keep this draft on failure";
            fixture.SaveError = "Simulated checkpoint rollback failure";

            ClickInspectorToolbar(fixture.Window, "Cancel edit");
            DrainViewerDispatcher();

            Assert.Multiple(() =>
            {
                Assert.That(GetField<PlanInspectorEditSession>(fixture.Window, "_inspectorEditSession"),
                    Is.SameAs(session));
                Assert.That(GetField<FlowDocument>(fixture.Window, "_detailDocument"), Is.SameAs(document));
                Assert.That(GetField<TextBox>(fixture.Window, "_inspectorPrimaryEditor"), Is.SameAs(title));
                Assert.That(title.Text, Is.EqualTo("Keep this draft on failure"));
                Assert.That(session.IsDirty, Is.True);
                Assert.That(session.FreshGateId, Is.EqualTo(created.GateId));
                Assert.That(GetField<bool>(fixture.Window, "_isInspectorEditing"), Is.True);
                Assert.That(GetField<bool>(fixture.Window, "_isSavingInspector"), Is.False);
                Assert.That(GetField<TextBlock>(fixture.Window, "_inspectorEditorStatus").Text,
                    Is.EqualTo(fixture.SaveError));
                Assert.That(fixture.SaveCalls, Is.EqualTo(2));
            });
            AssertGateDefinition(ReadSavedPlan(fixture).ApprovalGates.Single(), created);
            AssertGateDefinition(GetField<Plan>(fixture.Window, "_durablePlan").ApprovalGates.Single(), created);

            fixture.SaveError = null;
            ClickInspectorToolbar(fixture.Window, "Cancel edit");
            DrainViewerDispatcher();

            var saved = ReadSavedPlan(fixture);
            if (expanded)
                AssertGateDefinition(saved.ApprovalGates.Single(), original.ApprovalGates.Single());
            else
                Assert.That(saved.ApprovalGates, Is.Empty);
            Assert.Multiple(() =>
            {
                Assert.That(fixture.SaveCalls, Is.EqualTo(3));
                Assert.That(session.FreshGateId, Is.Null);
                Assert.That(GetField<bool>(fixture.Window, "_isInspectorEditing"), Is.False);
                Assert.That(GetField<bool>(fixture.Window, "_isSavingInspector"), Is.False);
                Assert.That(GetField<PlanInspectorEditSession?>(fixture.Window, "_inspectorEditSession"), Is.Null);
            });
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void Viewer_GateRollbackPreservesUnrelatedChangesInCurrentPersistedPlan(bool expanded)
    {
        RunWithViewer(fixture =>
        {
            var original = PrepareGatePlan(fixture, existingGate: expanded);
            var session = BeginGateCreation(fixture, original, before: true);
            var current = GetField<Plan>(fixture.Window, "_durablePlan");
            var updated = current with
            {
                Summary = "Updated independently while the checkpoint editor was open.",
                Tasks = current.Tasks.Select(task => task.TaskId == ViewerFixture.GroupId + "-002"
                    ? task with { Title = "Independently renamed task", Priority = "high" }
                    : task).ToArray(),
            };
            PublishGatePlan(fixture, updated);
            Assert.That(GetField<PlanInspectorEditSession>(fixture.Window, "_inspectorEditSession"),
                Is.SameAs(session));

            ClickInspectorToolbar(fixture.Window, "Cancel edit");
            DrainViewerDispatcher();

            foreach (var plan in new[] { ReadSavedPlan(fixture), GetField<Plan>(fixture.Window, "_durablePlan") })
            {
                Assert.Multiple(() =>
                {
                    Assert.That(plan.Summary, Is.EqualTo(updated.Summary));
                    Assert.That(plan.Tasks.Single(task => task.TaskId == ViewerFixture.GroupId + "-002").Title,
                        Is.EqualTo("Independently renamed task"));
                    Assert.That(plan.Tasks.Single(task => task.TaskId == ViewerFixture.GroupId + "-002").Priority,
                        Is.EqualTo("high"));
                });
                if (expanded)
                    AssertGateDefinition(plan.ApprovalGates.Single(), original.ApprovalGates.Single());
                else
                    Assert.That(plan.ApprovalGates, Is.Empty);
            }
            Assert.That(session.FreshGateId, Is.Null);
            Assert.That(fixture.SaveCalls, Is.EqualTo(2));
        });
    }

    private static Plan PrepareGatePlan(ViewerFixture fixture, bool existingGate = false)
    {
        var first = fixture.Durable.Tasks[0];
        var second = fixture.Durable.Tasks[1] with { DependsOn = [first.TaskId] };
        var plan = fixture.Durable with
        {
            Tasks = existingGate
                ? [first, second, second with { TaskId = ViewerFixture.GroupId + "-003", Title = "Third" }]
                : [first, second],
            Progress = fixture.Durable.Progress with { TotalCount = existingGate ? 3 : 2 },
            ApprovalGates = existingGate
                ?
                [
                    new PlanApprovalGate("authored-checkpoint", "Keep the authored instructions.",
                        [first.TaskId], [second.TaskId], PlanGateStatus.Pending,
                        PresentationAnchor: "task-before:" + second.TaskId,
                        ProofRequirements:
                        [
                            new PlanTaskProofRequirement("authored-check", "human-observation",
                                "Inspect both themes.", Question: "Are both themes readable?",
                                AccessMode: "directly-reachable", Title: "Theme review"),
                        ],
                        AfterTaskIdsSpecified: true, BeforeTaskIdsSpecified: true,
                        Question: "Is the implementation ready?", Title: "Authored review"),
                ]
                : [],
        };
        return PublishGatePlan(fixture, plan);
    }

    private static Plan PublishGatePlan(ViewerFixture fixture, Plan plan)
    {
        var pending = fixture.Store.Save(PendingDecomposePlanAdapter.FromPlan(plan).Group);
        var durable = PendingDecomposePlanAdapter.ToPlan(pending, pending.CreatedAt!.Value);
        fixture.Window.RefreshPlan(pending, durable);
        DrainViewerDispatcher();
        return durable;
    }

    private static PlanInspectorEditSession BeginGateCreation(ViewerFixture fixture, Plan original, bool before)
    {
        var updated = before
            ? PlanGateManager.AddGateBefore(original, original.Tasks.Last().TaskId, "Review before this task.")
            : PlanGateManager.AddGateAfter(original, ViewerFixture.TaskId, "Review after this task.");
        Assert.That(updated, Is.Not.SameAs(original), "The production gate manager must change the boundary.");
        var gate = updated.ApprovalGates.Single();
        updated = PlanGateManager.SetPresentationAnchor(updated, gate.GateId, before
            ? "task-before:" + original.Tasks.Last().TaskId
            : "task-after:" + ViewerFixture.TaskId);
        Assert.That(InvokeViewer(fixture.Window, "ApplyStagedGateCreation", original, updated, gate.GateId),
            Is.True);
        DrainViewerDispatcher();
        var session = GetField<PlanInspectorEditSession>(fixture.Window, "_inspectorEditSession");
        Assert.Multiple(() =>
        {
            Assert.That(session, Is.Not.Null);
            Assert.That(session.FreshGateId, Is.EqualTo(gate.GateId));
            Assert.That(session.IsDirty, Is.False);
            Assert.That(GetField<bool>(fixture.Window, "_isInspectorEditing"), Is.True);
            Assert.That(ReadSavedPlan(fixture).ApprovalGates.Single().GateId, Is.EqualTo(gate.GateId));
        });
        return session;
    }

    private static Plan ReadSavedPlan(ViewerFixture fixture)
    {
        var pending = fixture.Store.Load(ViewerFixture.GroupId)!;
        return PendingDecomposePlanAdapter.ToPlan(pending, pending.CreatedAt!.Value);
    }

    private static void AssertGateDefinition(PlanApprovalGate actual, PlanApprovalGate expected)
    {
        Assert.Multiple(() =>
        {
            Assert.That(actual.GateId, Is.EqualTo(expected.GateId));
            Assert.That(actual.Status, Is.EqualTo(expected.Status));
            Assert.That(actual.AfterTaskIds, Is.EqualTo(expected.AfterTaskIds));
            Assert.That(actual.BeforeTaskIds, Is.EqualTo(expected.BeforeTaskIds));
            Assert.That(actual.AfterTaskIdsSpecified, Is.EqualTo(expected.AfterTaskIdsSpecified));
            Assert.That(actual.BeforeTaskIdsSpecified, Is.EqualTo(expected.BeforeTaskIdsSpecified));
            Assert.That(actual.PresentationAnchor, Is.EqualTo(expected.PresentationAnchor));
            Assert.That(actual.Title, Is.EqualTo(expected.Title));
            Assert.That(actual.Message, Is.EqualTo(expected.Message));
            Assert.That(actual.Question, Is.EqualTo(expected.Question));
            Assert.That(actual.ProofRequirements, Is.EqualTo(expected.ProofRequirements));
        });
    }

    private static void ClickInspectorToolbar(PlanViewerWindow window, string caption) =>
        ClickEditorButton(GetField<Panel>(window, "_inspectorToolbarPanel"), caption);

    private static StackPanel CheckpointPanel(PlanViewerWindow window) =>
        (StackPanel)GetField<FlowDocument>(window, "_detailDocument").Blocks
            .OfType<BlockUIContainer>().Single().Child;

    private static void ClickEditorButton(Panel panel, string caption) =>
        EditorDescendants(panel).OfType<Button>()
            .Single(button => Equals(button.Content, caption) && button.Visibility == Visibility.Visible)
            .RaiseEvent(new RoutedEventArgs(Button.ClickEvent));

    private static void RunWithCheckpoint(bool active, Action<PlanViewerWindow, Func<Plan>> action)
    {
        RunWithViewer(fixture =>
        {
            var plan = fixture.Durable with
            {
                LifecycleStatus = active ? PlanLifecycleStatus.AwaitingApproval : fixture.Durable.LifecycleStatus,
                ApprovalGates =
                [
                    new PlanApprovalGate("checkpoint-one", "Check both themes.", [ViewerFixture.TaskId],
                        [ViewerFixture.GroupId + "-002"],
                        active ? PlanGateStatus.AwaitingApproval : PlanGateStatus.Pending,
                        Question: "Does it render?", Title: "Preview review"),
                ],
            };
            PlanViewerWindow? window = null;
            window = new PlanViewerWindow(
                PendingDecomposePlanAdapter.FromPlan(plan), plan.Branch, 12,
                durablePlan: plan, isReadOnlyFixture: true,
                saveDefinitionEdit: group =>
                {
                    var saved = fixture.Store.Save(group);
                    plan = PendingDecomposePlanAdapter.ToPlan(saved, saved.CreatedAt!.Value);
                    return new PlanDefinitionEditResult(saved, plan);
                },
                onGatesChanged: updated =>
                {
                    plan = updated;
                    window!.RefreshPlan(PendingDecomposePlanAdapter.FromPlan(plan), plan);
                });
            try
            {
                InvokeViewer(window, "SelectElement", "gate", "0");
                ViewerField("_isInspectorEditing").SetValue(window, true);
                InvokeViewer(window, "RefreshDetailPanel");
                action(window, () => plan);
            }
            finally
            {
                ViewerField("_inspectorEditSession").SetValue(window, null);
                ViewerField("_isInspectorEditing").SetValue(window, false);
                window.Close();
                DrainViewerDispatcher();
            }
        });
    }

    [Test]
    public void Viewer_StartClick_DisablesUntilExecutingStateArrives()
    {
        RunWithViewer(fixture =>
        {
            var approved = fixture.Durable with { LifecycleStatus = PlanLifecycleStatus.Approved };
            var startCalls = 0;
            var window = new PlanViewerWindow(
                PendingDecomposePlanAdapter.FromPlan(approved), approved.Branch, 12,
                durablePlan: approved,
                onStartPlan: _ => startCalls++,
                onPausePlan: _ => { },
                isReadOnlyFixture: true);
            try
            {
                var holder = GetField<Border>(window, "_contentHolder");
                var start = EditorDescendants(holder).OfType<Button>()
                    .Single(button => Equals(button.Content, "Start"));

                start.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.That(start.IsEnabled, Is.False,
                    "The clicked control must disable before the asynchronous start can yield.");
                DrainViewerDispatcher();

                holder = GetField<Border>(window, "_contentHolder");
                var starting = EditorDescendants(holder).OfType<Button>()
                    .Single(button => Equals(button.Content, "Starting…"));
                Assert.That(starting.IsEnabled, Is.False);
                starting.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Assert.Multiple(() =>
                {
                    Assert.That(startCalls, Is.EqualTo(1));
                    Assert.That(starting.IsEnabled, Is.False);
                    Assert.That(GetField<bool>(window, "_isStartActionPending"), Is.True);
                });

                var executing = approved with { LifecycleStatus = PlanLifecycleStatus.Executing };
                InvokeViewer(window, "ApplyLiveUpdate", executing);
                DrainViewerDispatcher();

                holder = GetField<Border>(window, "_contentHolder");
                var pause = EditorDescendants(holder).OfType<Button>()
                    .Single(button => Equals(button.Content, "Pause"));
                Assert.Multiple(() =>
                {
                    Assert.That(pause.IsEnabled, Is.True);
                    Assert.That(GetField<bool>(window, "_isStartActionPending"), Is.False);
                });
            }
            finally
            {
                window.Close();
                DrainViewerDispatcher();
            }
        });
    }

    private static void RunWithEditorResources(Action action)
    {
        WpfTestContext.Run(() =>
        {
            var application = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
            Assert.That(application.Dispatcher.HasShutdownStarted, Is.False,
                "The shared application dispatcher must remain alive for WPF tests.");
            application.Dispatcher.Invoke(() =>
            {
                var resources = application.Resources;
                const string key = "ThemedButtonStyle";
                var hadLocalValue = resources.Keys.Cast<object>().Contains(key);
                var previous = hadLocalValue ? resources[key] : null;
                var previousShutdownMode = application.ShutdownMode;
                try
                {
                    application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
                    resources[key] = new Style(typeof(Button));
                    action();
                }
                finally
                {
                    if (hadLocalValue)
                        resources[key] = previous;
                    else
                        resources.Remove(key);
                    application.ShutdownMode = previousShutdownMode;
                }
            });
        });
    }

    private static void RunWithViewer(Action<ViewerFixture> action)
    {
        RunWithEditorResources(() =>
        {
            using var workspace = new TestWorkspace();
            var appDataField = typeof(SquadDashPaths).GetField(
                "_reviewAppData", BindingFlags.Static | BindingFlags.NonPublic)
                ?? throw new MissingFieldException(typeof(SquadDashPaths).FullName, "_reviewAppData");
            var previousAppData = (string?)appDataField.GetValue(null);
            try
            {
                // The production task editor creates its own settings store; even Load can migrate files.
                SquadDashPaths.ResetReviewAppDataForTests();
                SquadDashPaths.ConfigureReviewAppData(workspace.GetPath("app-data"));
                using var fixture = new ViewerFixture(workspace);
                action(fixture);
            }
            finally
            {
                SquadDashPaths.ResetReviewAppDataForTests();
                if (previousAppData is not null)
                    SquadDashPaths.ConfigureReviewAppData(previousAppData);
            }
        });
    }

    private static InspectorDraft BeginTaskDraft(PlanViewerWindow window)
    {
        InvokeViewer(window, "SelectElement", "task", ViewerFixture.TaskId);
        ViewerField("_isInspectorEditing").SetValue(window, true);
        InvokeViewer(window, "RefreshDetailPanel");
        var document = GetField<FlowDocument>(window, "_detailDocument");
        var panel = (StackPanel)document.Blocks.OfType<BlockUIContainer>().Single().Child;
        var draft = new InspectorDraft(
            document,
            panel,
            GetField<TextBox>(window, "_inspectorPrimaryEditor"),
            EditorDescendants(panel).OfType<TextBox>().Single(editor => editor.Text == "Original input"),
            GetField<AvalonEditMarkdownEditor>(window, "_taskDescriptionEditor"),
            GetField<PlanInspectorEditSession>(window, "_inspectorEditSession"),
            GetField<object>(window, "_selectedElement"));
        Assert.That(draft.Session.IsDirty, Is.False);
        draft.Title.Text = "Draft title";
        draft.ExampleInput.Text = "Dictated contract input";
        draft.Description.SetText("Draft\n**description**");
        Assert.That(draft.Session.IsDirty, Is.True);
        return draft;
    }

    private static void AssertDraftPreserved(PlanViewerWindow window, InspectorDraft draft)
    {
        Assert.Multiple(() =>
        {
            Assert.That(GetField<FlowDocument>(window, "_detailDocument"), Is.SameAs(draft.Document));
            Assert.That(draft.Document.Blocks.OfType<BlockUIContainer>().Single().Child, Is.SameAs(draft.Panel));
            Assert.That(GetField<TextBox>(window, "_inspectorPrimaryEditor"), Is.SameAs(draft.Title));
            Assert.That(EditorDescendants(draft.Panel), Does.Contain(draft.ExampleInput));
            Assert.That(GetField<AvalonEditMarkdownEditor>(window, "_taskDescriptionEditor"),
                Is.SameAs(draft.Description));
            Assert.That(GetField<PlanInspectorEditSession>(window, "_inspectorEditSession"),
                Is.SameAs(draft.Session));
            Assert.That(GetField<object>(window, "_selectedElement"), Is.EqualTo(draft.Selection));
            Assert.That(GetField<bool>(window, "_isInspectorEditing"), Is.True);
            Assert.That(draft.Title.Text, Is.EqualTo("Draft title"));
            Assert.That(draft.ExampleInput.Text, Is.EqualTo("Dictated contract input"));
            Assert.That(draft.Description.GetText(), Is.EqualTo("Draft\n**description**"));
            Assert.That(draft.Session.IsDirty, Is.True);
        });
    }

    private static IEnumerable<UIElement> EditorDescendants(UIElement element)
    {
        yield return element;
        if (element is AvalonEditMarkdownEditor)
            yield break;
        if (element is Border { Child: { } child })
        {
            foreach (var descendant in EditorDescendants(child))
                yield return descendant;
        }
        else if (element is Panel panel)
        {
            foreach (UIElement item in panel.Children)
                foreach (var descendant in EditorDescendants(item))
                    yield return descendant;
        }
    }

    private static FieldInfo ViewerField(string name) =>
        typeof(PlanViewerWindow).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)
        ?? throw new MissingFieldException(typeof(PlanViewerWindow).FullName, name);

    private static T GetField<T>(PlanViewerWindow window, string name) => (T)ViewerField(name).GetValue(window)!;

    private static object? InvokeViewer(PlanViewerWindow window, string name, params object?[] arguments)
    {
        var method = typeof(PlanViewerWindow).GetMethod(name, BindingFlags.Instance | BindingFlags.NonPublic)
            ?? throw new MissingMethodException(typeof(PlanViewerWindow).FullName, name);
        return method.Invoke(window, arguments);
    }

    private static void DrainViewerDispatcher()
    {
        var frame = new DispatcherFrame();
        Dispatcher.CurrentDispatcher.BeginInvoke(
            DispatcherPriority.ApplicationIdle, new Action(() => frame.Continue = false));
        Dispatcher.PushFrame(frame);
    }

    private sealed record InspectorDraft(
        FlowDocument Document, StackPanel Panel, TextBox Title, TextBox ExampleInput,
        AvalonEditMarkdownEditor Description, PlanInspectorEditSession Session, object Selection);

    private sealed class ViewerFixture : IDisposable
    {
        internal const string GroupId = "INSPECTOR-20261202";
        internal const string TaskId = GroupId + "-001";

        internal ViewerFixture(TestWorkspace workspace)
        {
            Store = new PendingDecomposePlanStore(workspace.GetPath(".squad"));
            Pending = Store.Save(new DecomposedTaskGroup(
                GroupId, "Inspector plan", "feature/inspector", "Exercise inspector editing.",
                [
                    new DecomposedSubTask(TaskId, "Original description", [], "mid", "First",
                        ContractExamples:
                        [
                            new DecomposedTaskContractExample(
                                "example-one", "Example", "Original input", "Original result"),
                        ]),
                    new DecomposedSubTask(GroupId + "-002", "Second description", [], "mid", "Second"),
                ]));
            Durable = PendingDecomposePlanAdapter.ToPlan(Pending, Pending.CreatedAt!.Value);
            Window = new PlanViewerWindow(
                Pending, activeBranch: Pending.Group.Branch, quickReplyFontSize: 12,
                durablePlan: Durable, saveDefinitionEdit: Save, isReadOnlyFixture: true);
        }

        internal PendingDecomposePlanStore Store { get; }
        internal PendingDecomposePlan Pending { get; }
        internal Plan Durable { get; }
        internal PlanViewerWindow Window { get; }
        internal string? SaveError { get; set; }
        internal bool PublishDuringSave { get; set; }
        internal int SaveCalls { get; private set; }

        private PlanDefinitionEditResult Save(DecomposedTaskGroup group)
        {
            SaveCalls++;
            if (SaveError is { } error)
                throw new System.IO.IOException(error);
            var saved = Store.Save(group);
            var result = new PlanDefinitionEditResult(
                saved, PendingDecomposePlanAdapter.ToPlan(saved, saved.CreatedAt!.Value));
            if (PublishDuringSave)
                Window.RefreshPlan(result.DisplayedPlan, result.DurablePlan);
            return result;
        }

        public void Dispose()
        {
            // Teardown must never open the dirty-draft confirmation, including on assertion failure.
            ViewerField("_inspectorEditSession").SetValue(Window, null);
            ViewerField("_isInspectorEditing").SetValue(Window, false);
            Window.Close();
            DrainViewerDispatcher();
        }
    }

    private static IEnumerable<string?> ReadEditorValues(UIElement element)
    {
        var method = typeof(PlanViewerWindow).GetMethod(
            "ReadInspectorEditorValues", BindingFlags.Static | BindingFlags.NonPublic,
            binder: null, types: [typeof(UIElement)], modifiers: null);
        Assert.That(method, Is.Not.Null, "The production inspector traversal method must exist.");
        return (IEnumerable<string?>)method!.Invoke(null, [element])!;
    }
}
