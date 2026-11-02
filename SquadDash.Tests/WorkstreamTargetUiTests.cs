using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Threading;
using System.Xml.Linq;

namespace SquadDash.Tests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[NonParallelizable]
internal sealed class WorkstreamTargetUiTests {
    private TestWorkspace _sandbox = null!;
    private WorkspaceConversationStore _store = null!;
    private PromptQueueCoordinator _queue = null!;
    private WorkstreamCatalogController _catalog = null!;
    private string _workspace = null!;
    private string _default = null!;
    private string? _draft;
    private bool _idle;

    [SetUp]
    public void SetUp() {
        _sandbox = new();
        _workspace = _sandbox.GetPath("workspace");
        Directory.CreateDirectory(_workspace);
        _store = new(_sandbox.GetPath("private"));
        _default = _store.Load(_workspace).WorkstreamStableId!;
        _queue = new(new PromptQueue());
        _idle = true;
        _draft = null;
        _queue.ConfigureWorkstreams(_store, _workspace, () => _idle);
        _catalog = new(_store, _workspace, _queue, () => _draft);
    }

    [TearDown]
    public void TearDown() {
        _idle = true;
        if (_queue.RunningWorkstreamId is not null)
            _queue.FinishWorkstreamDispatch(false);
        _catalog.Dispose();
        _sandbox.Dispose();
    }

    private PromptQueueItem Enqueue(string text = "prompt") {
        _queue.Queue.Enqueue(text, _queue.NextSequenceNumber());
        return _queue.Queue.Items[^1];
    }

    [Test]
    public void CatalogCreate_TrimsName_PreservesViewedExecutionAndQueue() {
        var item = Enqueue();
        _queue.RetargetQueuedItem(item.Id, _default);
        var before = _store.LoadWorkstreams(_workspace);
        var created = _catalog.Create("  B  ");
        var after = _store.LoadWorkstreams(_workspace);
        Assert.Multiple(() => {
            Assert.That(created.DisplayName, Is.EqualTo("B"));
            Assert.That(Guid.TryParseExact(created.StableId, "D", out _), Is.True);
            Assert.That(_catalog.ViewedId, Is.EqualTo(_default));
            Assert.That(_catalog.ExecutionId, Is.EqualTo(_default));
            Assert.That(after.Queue.Entries, Is.EqualTo(before.Queue.Entries));
            Assert.That(after.ActiveWorkstreamId, Is.EqualTo(before.ActiveWorkstreamId));
            Assert.That(after.Workstreams.Single(stream => stream.StableId == _default).DisplayName, Is.EqualTo("Default"));
        });
    }

    [TestCase("")]
    [TestCase(" \r\n\t ")]
    [TestCase("default")]
    [TestCase(" DEFAULT ")]
    public void CatalogCreate_RejectsInvalidOrDuplicateNameWithoutCreating(string name) {
        Assert.Throws<ArgumentException>(() => _catalog.Create(name));
        Assert.That(_catalog.Workstreams, Has.Count.EqualTo(1));
    }

    [Test]
    public void CatalogRename_PreservesIdentityAndContentAndSurvivesStaleSaveAndReload() {
        var stream = _catalog.Create("B");
        var original = _store.SaveWorkstream(_workspace, stream.StableId,
            WorkspaceConversationState.Empty with {
                PromptDraft = "saved draft",
                InactiveSecondaryPanes = [new("agent-b", 1, "right", 42, 0, 0)]
            });
        var queueItem = Enqueue();
        _catalog.Target(queueItem.Id, stream.StableId);
        var queued = _store.LoadWorkstreams(_workspace).Queue;
        var notifications = 0;
        _queue.QueuedIndicatorsChanged += () => notifications++;
        _catalog.Rename(stream.StableId, "  Renamed  ");
        var saved = _store.SaveWorkstream(_workspace, stream.StableId, original with { PromptDraft = "new draft" });
        var reopened = new WorkspaceConversationStore(_sandbox.GetPath("private"));
        var restored = reopened.LoadWorkstream(_workspace, stream.StableId, markViewed: false);
        Assert.Multiple(() => {
            Assert.That(saved.WorkstreamDisplayName, Is.EqualTo("Renamed"));
            Assert.That(restored.WorkstreamDisplayName, Is.EqualTo("Renamed"));
            Assert.That(restored.WorkstreamStableId, Is.EqualTo(stream.StableId));
            Assert.That(restored.PromptDraft, Is.EqualTo("new draft"));
            Assert.That(restored.InactiveSecondaryPanes, Is.EqualTo(original.InactiveSecondaryPanes));
            Assert.That(reopened.LoadWorkstreams(_workspace).Queue.Entries, Is.EqualTo(queued.Entries));
            Assert.That(notifications, Is.EqualTo(1));
            Assert.That(WorkstreamTargetPresentation.For(queueItem, _catalog.ExecutionId, _catalog.Workstreams).ToolTip,
                Is.EqualTo("This prompt will run in the Renamed workstream."));
        });
    }

    [Test]
    public void RenameDefault_SurvivesLegacyLoadAndProtectedEmptySave() {
        var state = _store.SaveWorkstream(_workspace, _default, WorkspaceConversationState.Empty with { PromptDraft = "keep" });
        _catalog.Rename(_default, "Primary");
        var saved = _store.SaveWorkstream(_workspace, _default, WorkspaceConversationState.Empty);
        Assert.Multiple(() => {
            Assert.That(saved.WorkstreamDisplayName, Is.EqualTo("Primary"));
            Assert.That(saved.PromptDraft, Is.EqualTo(state.PromptDraft));
            Assert.That(_store.Load(_workspace).WorkstreamDisplayName, Is.EqualTo("Primary"));
        });
    }

    [TestCase("")]
    [TestCase("  ")]
    [TestCase("Default")]
    [TestCase(" default ")]
    public void Rename_RejectsInvalidNamesWithoutChangingCatalog(string name) {
        var stream = _catalog.Create("B");
        var before = _store.LoadWorkstreams(_workspace);
        Assert.Throws<ArgumentException>(() => _catalog.Rename(stream.StableId, name));
        Assert.That(_store.LoadWorkstreams(_workspace).Workstreams, Is.EqualTo(before.Workstreams));
    }

    [Test]
    public void Rename_AllowsCaseOnlyChangeButRejectsMissingIdentity() {
        var stream = _catalog.Create("B");
        _catalog.Rename(stream.StableId, "b");
        Assert.That(_catalog.Workstreams.Single(candidate => candidate.StableId == stream.StableId).DisplayName, Is.EqualTo("b"));
        Assert.Throws<InvalidOperationException>(() => _catalog.Rename(Guid.NewGuid().ToString("D"), "Missing"));
    }

    [Test]
    public void NativeTargetMenu_IsSortedAndSeparated_ExistingQueuedTargetDoesNotNavigateOrReorder() {
        var z = _catalog.Create("Zulu");
        _catalog.Create("alpha");
        var first = Enqueue("first");
        var second = Enqueue("second");
        var menu = WorkstreamTargetMenu.Create(_catalog, first.Id, _ => Assert.Fail("Unexpected inline editor"), ex => Assert.Fail(ex.Message));
        Assert.Multiple(() => {
            Assert.That(menu.Header, Is.EqualTo("Target workstream"));
            Assert.That(((MenuItem)menu.Items[0]).Header, Is.EqualTo("New workstream\u2026"));
            Assert.That(menu.Items[1], Is.TypeOf<Separator>());
            Assert.That(((Separator)menu.Items[1]).Opacity, Is.EqualTo(0.5));
            Assert.That(menu.Items.OfType<MenuItem>().Skip(1).Select(item => ((TextBlock)item.Header).Text),
                Is.EqualTo(new[] { "alpha", "Default", "Zulu" }));
        });
        var target = menu.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, z.StableId));
        target.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Multiple(() => {
            Assert.That(first.TargetWorkstreamStableId, Is.EqualTo(z.StableId));
            Assert.That(_catalog.ViewedId, Is.EqualTo(_default));
            Assert.That(_queue.Queue.Items, Is.EqualTo(new[] { first, second }));
            Assert.That(_store.LoadWorkstreams(_workspace).Queue.Entries.Select(item => item.SourceQueueItemId),
                Is.EqualTo(new[] { first.Id, second.Id }));
        });
    }

    [TestCase(false)]
    [TestCase(true)]
    public void NativeNewMenu_TargetsOrigin_SelectsCreatedIdentity_RequestsInlineEditor(bool queued) {
        _catalog.Create("New workstream");
        var item = queued ? Enqueue() : null;
        string? editId = null;
        var menu = WorkstreamTargetMenu.Create(_catalog, item?.Id, id => editId = id, ex => Assert.Fail(ex.Message));
        ((MenuItem)menu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Multiple(() => {
            Assert.That(editId, Is.Not.Null.And.Not.EqualTo(_default));
            Assert.That(_catalog.ViewedId, Is.EqualTo(editId));
            Assert.That(queued ? item!.TargetWorkstreamStableId : _queue.DraftTargetWorkstreamId, Is.EqualTo(editId));
            Assert.That(_catalog.Workstreams.Single(stream => stream.StableId == editId).DisplayName, Is.EqualTo("New workstream 2"));
            Assert.That(_catalog.ExecutionId, Is.EqualTo(_default));
            Assert.That(WorkstreamCatalogController.NewNamePlaceholder, Is.EqualTo("(new workstream name)"));
        });
    }

    [Test]
    public void NativeTargetMenu_RefreshesNamesOnOpening_ReportsDeletedItemRatherThanCreatingOrRetargeting() {
        var stream = _catalog.Create("Before");
        var item = Enqueue();
        Exception? reported = null;
        var menu = WorkstreamTargetMenu.Create(_catalog, item.Id, _ => Assert.Fail("Unexpected editor"), ex => reported = ex);
        _catalog.Rename(stream.StableId, "After");
        menu.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent, menu));
        Assert.That(menu.Items.OfType<MenuItem>().Skip(1).Select(child => ((TextBlock)child.Header).Text),
            Does.Contain("After").And.Not.Contain("Before"));
        _queue.Queue.RemoveItem(item);
        var count = _catalog.Workstreams.Count;
        ((MenuItem)menu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.That(reported, Is.TypeOf<InvalidOperationException>());
        Assert.That(_catalog.Workstreams, Has.Count.EqualTo(count));
    }

    [TestCase("claimed")]
    [TestCase("locked")]
    [TestCase("system")]
    public void NativeTargetMenu_DisablesManagedTargets_AndCreateGuardRechecks(string guard) {
        var item = Enqueue();
        if (guard == "claimed") item.IsClaimed = true;
        if (guard == "locked") item.IsLocked = true;
        if (guard == "system") item.IsSystemInjected = true;
        var menu = WorkstreamTargetMenu.Create(_catalog, item.Id, _ => { }, _ => { });
        Assert.That(menu.IsEnabled, Is.False);
        Assert.Throws<InvalidOperationException>(() => _catalog.CreateForTarget(item.Id));
        Assert.That(_catalog.Workstreams, Has.Count.EqualTo(1));
    }

    [Test]
    public void Delete_CancelLeavesCatalogUntouched_ConfirmedDeletionSelectsRecentAndTombstonesIdentity() {
        var b = _catalog.Create("B");
        var c = _catalog.Create("C");
        _catalog.Select(b.StableId);
        _catalog.Select(c.StableId);
        var before = _store.LoadWorkstreams(_workspace);
        string? confirmation = null;
        Assert.That(_catalog.Delete(c.StableId, message => { confirmation = message; return false; }), Is.False);
        Assert.That(_store.LoadWorkstreams(_workspace).Workstreams, Is.EqualTo(before.Workstreams));
        Assert.That(confirmation, Is.EqualTo("Permanently delete the \"C\" workstream and its saved transcripts? This cannot be undone."));
        Assert.That(_catalog.Delete(c.StableId, _ => true), Is.True);
        Assert.Multiple(() => {
            Assert.That(_catalog.ViewedId, Is.EqualTo(b.StableId));
            Assert.That(_store.LoadWorkstreams(_workspace).Tombstones.Any(entry => entry.StableId == c.StableId), Is.True);
        });
    }

    [TestCase("draft")]
    [TestCase("queue")]
    [TestCase("running")]
    public void Delete_RechecksGuardsAfterNativeConfirmation(string guard) {
        var b = _catalog.Create("B");
        _catalog.Select(b.StableId);
        Assert.Throws<InvalidOperationException>(() => _catalog.Delete(b.StableId, _ => {
            if (guard == "draft") _draft = "typed while confirmation was open";
            if (guard == "queue") Enqueue();
            if (guard == "running") {
                _queue.BeginWorkstreamDispatchAsync(b.StableId, null, _ => Task.CompletedTask).GetAwaiter().GetResult();
                _idle = false;
            }
            return true;
        }));
        Assert.That(_catalog.Workstreams.Any(stream => stream.StableId == b.StableId), Is.True);
    }

    [Test]
    public void Delete_FinalStreamDoesNotOpenConfirmation() {
        Assert.Throws<InvalidOperationException>(() => _catalog.Delete(_default, _ => {
            Assert.Fail("Final stream should be guarded before opening confirmation.");
            return true;
        }));
    }

    [Test]
    public async Task TargetIndicators_FollowExecutionNotViewed_AndRemainOwnedUntilChildrenFinish() {
        var b = _catalog.Create("B");
        var item = Enqueue();
        _catalog.Target(item.Id, b.StableId);
        _catalog.Select(b.StableId);
        Assert.That(Presentation(item).ShowGlyph, Is.True);
        await _queue.BeginWorkstreamDispatchAsync(b.StableId, null, _ => Task.CompletedTask);
        _idle = false;
        _catalog.Select(_default);
        Assert.That(Presentation(item).ShowGlyph, Is.False);
        Assert.Throws<InvalidOperationException>(() => _queue.FinishWorkstreamDispatch(true));
        Assert.That(_queue.RunningWorkstreamId, Is.EqualTo(b.StableId));
        _catalog.Target(item.Id, _default);
        Assert.That(Presentation(item).ShowGlyph, Is.True);
        _idle = true;
        _queue.FinishWorkstreamDispatch(true);
        Assert.That(_catalog.ExecutionId, Is.EqualTo(b.StableId));
        Assert.That(Presentation(item).ShowGlyph, Is.True);
    }

    [Test]
    public async Task Catalog_NotifiesForTargetRunningLastRunRestoreRenameAndViewed_AndUnsubscribes() {
        var b = _catalog.Create("B");
        var item = Enqueue();
        var changes = 0;
        _catalog.Changed += () => changes++;
        _catalog.Target(item.Id, b.StableId);
        _catalog.Select(b.StableId);
        _queue.NotifyQueueRestored();
        _catalog.Rename(b.StableId, "Renamed");
        Assert.That(changes, Is.EqualTo(4));
        await _queue.BeginWorkstreamDispatchAsync(b.StableId, null, _ => Task.CompletedTask);
        Assert.That(changes, Is.EqualTo(6));
        _queue.FinishWorkstreamDispatch(true);
        Assert.That(changes, Is.EqualTo(7));
        _catalog.Dispose();
        _queue.NotifyQueueRestored();
        Assert.That(changes, Is.EqualTo(7));
    }

    [Test]
    public void ProductionGlyphFactory_UsesExactResourceAndTracksFontSize_LeftOfLabel() {
        var b = _catalog.Create("B");
        var item = Enqueue();
        _catalog.Target(item.Id, b.StableId);
        var label = new TextBlock { Text = "Queue #1", FontSize = 12 };
        var glyph = Presentation(item).CreateGlyph(LoadTargetGlyph, label);
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(glyph);
        panel.Children.Add(label);
        foreach (var size in new[] { 12d, 16d, 22d }) {
            label.FontSize = size;
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Render);
            panel.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));
            panel.Arrange(new Rect(panel.DesiredSize));
            Assert.Multiple(() => {
                Assert.That(glyph, Is.TypeOf<Viewbox>());
                Assert.That(glyph.ActualHeight, Is.EqualTo(label.FontSize).Within(0.001));
                Assert.That(glyph.ActualWidth, Is.EqualTo(label.FontSize).Within(0.001));
                Assert.That(glyph.ToolTip, Is.EqualTo("This prompt will run in the B workstream."));
                Assert.That(panel.Children[0], Is.SameAs(glyph));
            });
        }
    }

    [Test]
    public void Create_PreservesUnresolvedQueueTargetsWithoutImplicitMigration() {
        var missing = new QueuedPromptEntry("missing target", false) { SourceQueueItemId = "missing" };
        _store.SaveWorkspaceQueue(_workspace, WorkspaceQueueState.Empty with { Entries = [missing] });
        var before = _store.LoadWorkstreams(_workspace).Queue;
        _catalog.Create("B");
        Assert.That(_store.LoadWorkstreams(_workspace).Queue.Entries, Is.EqualTo(before.Entries));
        Assert.That(_store.LoadWorkstreams(_workspace).Queue.Entries[0].TargetWorkstreamStableId, Is.Null);
    }

    [Test]
    public void NativeTargetMenu_DisplaysUnderscoresLiterally() {
        _catalog.Create("B_1");
        var menu = WorkstreamTargetMenu.Create(_catalog, null, _ => { }, ex => Assert.Fail(ex.Message));
        Assert.That(menu.Items.OfType<MenuItem>().Skip(1).Select(item => ((TextBlock)item.Header).Text), Does.Contain("B_1"));
    }

    [Test]
    public async Task ProductionGlyphRefresh_UpdatesSameVisualAcrossEveryCatalogNotification() {
        var b = _catalog.Create("B");
        var item = Enqueue();
        var glyph = Presentation(item).CreateGlyph(LoadTargetGlyph, new TextBlock());
        _catalog.Changed += () => Presentation(item).ApplyTo(glyph);
        Assert.That(glyph.Visibility, Is.EqualTo(Visibility.Collapsed));
        _catalog.Target(item.Id, b.StableId);
        Assert.That(glyph.Visibility, Is.EqualTo(Visibility.Visible));
        _catalog.Rename(b.StableId, "Renamed");
        Assert.That(glyph.ToolTip, Is.EqualTo("This prompt will run in the Renamed workstream."));
        _catalog.Select(b.StableId);
        Assert.That(glyph.Visibility, Is.EqualTo(Visibility.Visible));
        await _queue.BeginWorkstreamDispatchAsync(b.StableId, null, _ => Task.CompletedTask);
        Assert.That(glyph.Visibility, Is.EqualTo(Visibility.Collapsed));
        _queue.FinishWorkstreamDispatch(true);
        Assert.That(glyph.Visibility, Is.EqualTo(Visibility.Collapsed));
        item.TargetWorkstreamStableId = _default;
        _queue.NotifyQueueRestored();
        Assert.That(glyph.Visibility, Is.EqualTo(Visibility.Visible));
        Assert.That(glyph.ToolTip, Is.EqualTo("This prompt will run in the Default workstream."));
    }

    private WorkstreamTargetPresentation Presentation(PromptQueueItem item) =>
        WorkstreamTargetPresentation.For(item, _catalog.ExecutionId, _catalog.Workstreams);

    private static FrameworkElement LoadTargetGlyph() {
        for (var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory); directory is not null; directory = directory.Parent) {
            var path = Path.Combine(directory.FullName, "SquadDash", "Themes", "WorkstreamIcons.xaml");
            if (!File.Exists(path)) continue;
            XNamespace xaml = "http://schemas.microsoft.com/winfx/2006/xaml";
            var element = new XElement(XDocument.Load(path).Descendants().Single(node => (string?)node.Attribute(xaml + "Key") == "TargetIcon"));
            element.Attribute(xaml + "Key")!.Remove();
            element.Attribute(xaml + "Shared")!.Remove();
            return (FrameworkElement)XamlReader.Parse(element.ToString());
        }
        throw new FileNotFoundException("Could not locate Themes/WorkstreamIcons.xaml.");
    }
}
