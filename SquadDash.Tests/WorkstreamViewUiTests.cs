using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using System.Xml.Linq;

namespace SquadDash.Tests;

[TestFixture, Apartment(ApartmentState.STA), NonParallelizable]
internal sealed class WorkstreamViewUiTests {
    private string _root = null!;
    private string _workspace = null!;
    private WorkspaceConversationStore _store = null!;
    private PromptQueueCoordinator _queue = null!;
    private WorkstreamCatalogController _catalog = null!;
    private readonly List<Exception> _errors = [];

    [SetUp]
    public void SetUp() {
        _root = Path.Combine(TestContext.CurrentContext.TestDirectory, "WorkstreamViewFixtures", Guid.NewGuid().ToString("N"));
        _workspace = Path.Combine(_root, "workspace");
        Directory.CreateDirectory(_workspace);
        _store = new(Path.Combine(_root, "private"));
        _store.Load(_workspace);
        _queue = new(new PromptQueue());
        _queue.ConfigureWorkstreams(_store, _workspace, () => true);
        _catalog = new(_store, _workspace, _queue, () => null);
        _errors.Clear();
    }

    [TearDown]
    public void TearDown() {
        _catalog.Dispose();
        if (_queue.RunningWorkstreamId is not null) _queue.FinishWorkstreamDispatch(false);
        Directory.Delete(_root, true);
    }

    private WorkstreamTranscriptPresentation Saved(string name) {
        var stream = _catalog.Create(name);
        return WorkstreamTranscriptPresentation.FromSavedState(_workspace,
            _store.LoadWorkstream(_workspace, stream.StableId, markViewed: false));
    }

    [TestCase("B", "A", false)]
    [TestCase("B", "B", true)]
    [TestCase("B", null, false)]
    [TestCase(null, null, true)]
    public void AutomaticCoordinatorActivationHonorsViewedOwner(string? viewed, string? execution, bool expected) {
        Assert.That(WorkstreamViewOwnership.CanActivatePrimaryCoordinator(viewed, execution), Is.EqualTo(expected));
    }

    [Test]
    public void RestoredPaneCardsBypassBothHistoryExpiryAndCountLimits() {
        var main = File.ReadAllText(SourceFile("MainWindow.xaml.cs"));
        var ui = File.ReadAllText(SourceFile("MainWindow.Workstreams.cs"));
        Assert.Multiple(() => {
            Assert.That(ui, Does.Contain("_restoredWorkstreamPaneThreads.UnionWith(WorkstreamViewOwnership.ResolvePanes(presentation, panes))"));
            Assert.That(main, Does.Contain("_restoredWorkstreamPaneThreads.Contains(candidate)"));
            Assert.That(main, Does.Contain("!_restoredWorkstreamPaneThreads.Contains(thread)"));
            Assert.That(main, Does.Contain(".ThenByDescending(_restoredWorkstreamPaneThreads.Contains)"));
            Assert.That(main, Does.Contain("!WorkstreamViewOwnership.CanActivatePrimaryCoordinator("));
        });
    }

    [Test]
    public void ReviewQueueIsHeldForUiAndShutdownWithoutChangingStoredQueueFlags() {
        var main = File.ReadAllText(SourceFile("MainWindow.xaml.cs")).Replace("\r\n", "\n");
        Assert.That(main, Does.Contain("private bool IsQueueDispatchHeld =>\n        WorkstreamReviewSession.IsActive ||"));
    }

    [Test]
    public void SupersededAndWorkspaceCancelledReadsCannotAdopt() {
        using var ownership = new WorkstreamViewOwnership();
        var b = Saved("B");
        var c = Saved("C");
        var first = ownership.BeginRead();
        var second = ownership.BeginRead();
        Assert.Multiple(() => {
            Assert.That(first.IsCancellationRequested, Is.True);
            Assert.That(ownership.TryAdopt(b, first), Is.False);
            Assert.That(ownership.TryAdopt(c, second), Is.True);
            Assert.That(ownership.Viewed, Is.SameAs(c));
        });
        var cancelled = ownership.BeginRead();
        ownership.Dispose();
        Assert.That(ownership.TryAdopt(b, cancelled), Is.False);
        Assert.That(ownership.Viewed, Is.Null);
    }

    [Test]
    public void ViewedOwnershipUsesReferencesNotCollidingThreadIds() {
        using var ownership = new WorkstreamViewOwnership();
        var b = Saved("B");
        var live = new TranscriptThreadState("coordinator", TranscriptThreadKind.Coordinator, "A", DateTimeOffset.Now);
        live.Document.Blocks.Add(new Paragraph(new Run("live A")));
        var document = live.Document;
        ownership.Adopt(b);
        Assert.Multiple(() => {
            Assert.That(ownership.IsDetached(b.Coordinator), Is.True);
            Assert.That(ownership.IsDetached(live), Is.False);
            Assert.That(ownership.OwnsViewed(live), Is.False);
            Assert.That(live.Document, Is.SameAs(document));
            Assert.That(new TextRange(document.ContentStart, document.ContentEnd).Text, Does.Contain("live A"));
        });
    }

    [Test]
    public void ExecutionPresentationRetainsOriginalCoordinatorAgentAndDocuments() {
        using var ownership = new WorkstreamViewOwnership();
        var state = _store.Load(_workspace);
        var live = new TranscriptThreadState("coordinator", TranscriptThreadKind.Coordinator, "A", DateTimeOffset.Now);
        var agent = new TranscriptThreadState("agent", TranscriptThreadKind.Agent, "Worker", DateTimeOffset.Now);
        var view = WorkstreamTranscriptPresentation.FromExecution(_workspace, state, live, [agent]);
        ownership.Adopt(view);
        Assert.Multiple(() => {
            Assert.That(ownership.Viewed!.Coordinator, Is.SameAs(live));
            Assert.That(ownership.Viewed.Agents.Single(), Is.SameAs(agent));
            Assert.That(ownership.IsDetached(agent), Is.False);
            Assert.That(ownership.IsDetached(live), Is.False);
        });
    }

    [Test]
    public void DetachedLazyRenderingIsOwnerKeyedAndNotSuppressedByPresentationFooters() {
        using var ownership = new WorkstreamViewOwnership();
        var b = Saved("B");
        var c = Saved("C");
        ownership.Adopt(b);
        b.Coordinator.Document.Blocks.Add(new Paragraph(new Run("footer")));
        Assert.That(ownership.TryBeginRender(b.Coordinator), Is.True);
        Assert.That(ownership.TryBeginRender(b.Coordinator), Is.False);
        ownership.Adopt(c);
        Assert.That(ownership.TryBeginRender(c.Coordinator), Is.True);
        var live = new TranscriptThreadState("coordinator", TranscriptThreadKind.Coordinator, "Live", DateTimeOffset.Now);
        Assert.That(ownership.TryBeginRender(live), Is.False);
    }

    [Test]
    public void ExecutionHydrationInvalidatesPendingReadsEvenWhenViewingDetachedHistory() {
        using var ownership = new WorkstreamViewOwnership();
        var viewed = Saved("B");
        var a = Saved("A");
        var c = Saved("C");
        ownership.Adopt(viewed);
        var pendingA = ownership.BeginRead();
        ownership.BeginExecutionTransition();
        Assert.Multiple(() => {
            Assert.That(pendingA.IsCancellationRequested, Is.True);
            Assert.That(ownership.TryAdopt(a, pendingA), Is.False);
            Assert.That(ownership.Viewed, Is.SameAs(viewed));
            Assert.That(ownership.IsExecutionTransition, Is.True);
        });
        var duringHydration = ownership.BeginRead();
        Assert.That(ownership.TryAdopt(c, duringHydration), Is.False);
        ownership.EndExecutionTransition();
        Assert.That(ownership.TryAdopt(c, duringHydration), Is.False);
        var afterHydration = ownership.BeginRead();
        Assert.That(ownership.TryAdopt(a, afterHydration), Is.True);
        Assert.That(ownership.TryAdopt(c, duringHydration), Is.False);
    }

    [Test]
    public void PaneCaptureExcludesRunningAndForeignOwnersAndKeepsOrder() {
        var first = new TranscriptThreadState("first", TranscriptThreadKind.Agent, "Worker", DateTimeOffset.Now);
        var running = new TranscriptThreadState("running", TranscriptThreadKind.Agent, "Worker", DateTimeOffset.Now);
        var second = new TranscriptThreadState("second", TranscriptThreadKind.Agent, "Worker", DateTimeOffset.Now);
        var foreign = new TranscriptThreadState("first", TranscriptThreadKind.Agent, "Worker", DateTimeOffset.Now);
        var panes = WorkstreamViewOwnership.CapturePanes([second, running, foreign, first],
            thread => !ReferenceEquals(thread, foreign), thread => ReferenceEquals(thread, running));
        Assert.That(panes.Select(pane => (pane.ThreadId, pane.Order)), Is.EqualTo(new[] { ("second", 0), ("first", 1) }));
    }

    [Test]
    public void PaneLayoutPersistsOnlyIdentityOrderAndLayoutWithoutSavingConversation() {
        var b = Saved("B");
        var before = _store.LoadWorkstream(_workspace, b.WorkstreamStableId, markViewed: false);
        var directory = _store.GetWorkspaceStateDirectory(_workspace);
        var layouts = new WorkstreamPaneLayoutStore(directory);
        layouts.Save(b.WorkstreamStableId, [new("pane", 0, "2.5", 999, 4, 10, "agent", 777, true)]);
        var json = File.ReadAllText(Path.Combine(directory, $"workstream-panes-{b.WorkstreamStableId}.json"));
        Assert.Multiple(() => {
            Assert.That(json, Does.Contain("2.5").And.Contain("agent"));
            Assert.That(json, Does.Not.Contain("Scroll").And.Not.Contain("Selection").And.Not.Contain("IsSelected"));
            Assert.That(_store.LoadWorkstream(_workspace, b.WorkstreamStableId, markViewed: false).InactiveSecondaryPanes,
                Is.EqualTo(before.InactiveSecondaryPanes));
            Assert.That(layouts.Load(b.WorkstreamStableId, []).Single().ScrollOffset, Is.Null);
            Assert.That(layouts.Load(b.WorkstreamStableId, []).Single().Layout, Is.EqualTo("2.5"));
        });
        layouts.Delete(b.WorkstreamStableId);
        Assert.That(layouts.Load(b.WorkstreamStableId, []), Is.Empty);
    }

    [Test]
    public void PaneRestoreResolvesOnlySelectedPresentationObjectsAndIgnoresMissingIds() {
        var b = Saved("B");
        var result = WorkstreamViewOwnership.ResolvePanes(b, [new("missing", 0), new("coordinator", 1), new("coordinator", 2)]);
        Assert.That(result, Has.Count.EqualTo(1));
        Assert.That(result[0], Is.SameAs(b.Coordinator));
    }

    [Test]
    public void NativeNameBindingAndViewedIndicatorRefreshAfterSelectAndRename() {
        using var panel = new WorkstreamsPanel(_catalog, _errors.Add, _ => false, _ => { });
        var label = new TextBlock { DataContext = panel };
        label.SetBinding(TextBlock.TextProperty, new Binding(nameof(WorkstreamsPanel.ViewedName)));
        var b = _catalog.Create("B");
        _catalog.Select(b.StableId);
        _catalog.Rename(b.StableId, "Renamed");
        DrainDispatcher();
        var row = Rows(panel).Single(row => Equals(row.Tag, b.StableId));
        Assert.Multiple(() => {
            Assert.That(label.Text, Is.EqualTo("Renamed"));
            Assert.That(row.ToolTip, Is.EqualTo("Viewed workstream"));
            Assert.That(Descendants<Button>(row).Single().FontWeight, Is.EqualTo(FontWeights.Bold));
            Assert.That(_errors, Is.Empty);
        });
    }

    [Test]
    public void NativeQueuedNewTargetKeepsOriginAndSelectsPlaceholderWithoutEditorReplacement() {
        _queue.Queue.Enqueue("first", _queue.NextSequenceNumber());
        _queue.Queue.Enqueue("second", _queue.NextSequenceNumber());
        var origin = _queue.Queue.Items[0];
        var other = _queue.Queue.Items[1];
        var otherTarget = other.TargetWorkstreamStableId;
        using var panel = new WorkstreamsPanel(_catalog, _errors.Add, _ => false, _ => { });
        var window = new Window { Content = panel, Width = 300, Height = 300, ShowInTaskbar = false };
        try {
            window.Show();
            var menu = WorkstreamTargetMenu.Create(_catalog, origin.Id, id => panel.BeginRename(id, true), _errors.Add);
            ((MenuItem)menu.Items[0]).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            DrainDispatcher();
            var editor = Descendants<TextBox>(panel).Single(box => box.Visibility == Visibility.Visible);
            _queue.NotifyQueueRestored();
            DrainDispatcher();
            Assert.Multiple(() => {
                Assert.That(origin.TargetWorkstreamStableId, Is.EqualTo(_catalog.ViewedId));
                Assert.That(other.TargetWorkstreamStableId, Is.EqualTo(otherTarget));
                Assert.That(_queue.Queue.Items[0], Is.SameAs(origin));
                Assert.That(editor.Text, Is.EqualTo(WorkstreamCatalogController.NewNamePlaceholder));
                Assert.That(editor.SelectedText, Is.EqualTo(editor.Text));
                Assert.That(editor.IsKeyboardFocused, Is.True);
                Assert.That(Descendants<TextBox>(panel).Single(box => box.Visibility == Visibility.Visible), Is.SameAs(editor));
                Assert.That(_errors, Is.Empty);
            });
            editor.Text = "  Native rename  ";
            editor.RaiseEvent(new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(editor), 0, Key.Enter) {
                RoutedEvent = Keyboard.KeyDownEvent
            });
            Assert.That(panel.ViewedName, Is.EqualTo("Native rename"));
            Assert.That(panel.IsRenaming, Is.False);
        }
        finally { panel.Dispose(); window.Close(); }
    }

    [Test]
    public void NativePanelUsesOriginalActivitySourceAndShowsDeleteGuardError() {
        var confirmations = 0;
        using var panel = new WorkstreamsPanel(_catalog, _errors.Add, _ => { confirmations++; return true; }, _ => { });
        var activity = new TranscriptSpinnerActivitySource();
        panel.SetActivity(_catalog.ViewedId, activity);
        var row = Rows(panel).Single();
        Assert.That(Descendants<ActivitySpinner>(row).Single().DataContext, Is.SameAs(activity));
        row.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Delete workstream…"))
            .RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.Multiple(() => {
            Assert.That(confirmations, Is.Zero);
            Assert.That(_errors, Has.Count.EqualTo(1));
            Assert.That(_catalog.Workstreams, Has.Count.EqualTo(1));
        });
    }

    [Test]
    public void ProductionNavigationUsesWorkstreamResourceAndBoundViewedNameBesideBranch() {
        var xaml = XDocument.Load(SourceFile("MainWindow.xaml"));
        XNamespace x = "http://schemas.microsoft.com/winfx/2006/xaml";
        var branch = xaml.Descendants().Single(node => (string?)node.Attribute(x + "Name") == "BranchIndicatorStrip");
        var nav = xaml.Descendants().Single(node => (string?)node.Attribute(x + "Name") == "WorkstreamNavigationButton");
        Assert.Multiple(() => {
            Assert.That(branch.Parent, Is.SameAs(nav.Parent));
            Assert.That(branch.ElementsAfterSelf().First(), Is.SameAs(nav));
            Assert.That(nav.Descendants().Any(node => (string?)node.Attribute("Content") == "{StaticResource Workstream}"), Is.True);
            Assert.That(nav.Descendants().Any(node => (string?)node.Attribute("Text") == "{Binding ViewedName}"), Is.True);
            Assert.That((string?)nav.Attribute("Click"), Is.EqualTo("WorkstreamNavigationButton_Click"));
        });
    }

    [Test]
    public void ProductionRenderingAndSearchHaveExplicitPresentationOwnershipGuards() {
        var main = File.ReadAllText(SourceFile("MainWindow.xaml.cs"));
        var search = File.ReadAllText(SourceFile("TranscriptSearchController.cs"));
        var ui = File.ReadAllText(SourceFile("MainWindow.Workstreams.cs"));
        Assert.Multiple(() => {
            Assert.That(main, Does.Contain("if (!_workstreamView.IsDetached(block.Turn.OwnerThread))"));
            Assert.That(main, Does.Contain("detachedPresentation ? null : _pendingTranscriptAttachments"));
            Assert.That(main, Does.Contain("new HashSet<TranscriptThreadState>(ReferenceEqualityComparer.Instance)"));
            Assert.That(main, Does.Not.Contain("cm.Opened += (_, _) => OnQueueTabClicked(capturedId)"));
            Assert.That(search, Does.Contain("SearchAgentThread(viewed.Coordinator, query, viewed.Coordinator)"));
            Assert.That(search, Does.Contain("viewed?.Agents ?? _agentThreadRegistry.ThreadOrder"));
            Assert.That(search, Does.Contain("thread.SavedTurns[match.TurnIndex].StartedAt"));
            Assert.That(ui, Does.Contain("ReadWorkstreamPresentationAsync(id, token)"));
            Assert.That(ui, Does.Not.Contain("LoadWorkstreamForExecutionAsync"));
            Assert.That(ui, Does.Contain("if (_workstreamView.IsExecutionTransition ||"));
            Assert.That(ui, Does.Contain("try { SaveViewedWorkstreamPanesCore(); }"));
            Assert.That(ui, Does.Contain("WorkstreamActivitySource(CoordinatorThread)"));
            Assert.That(main, Does.Contain("ApplyPendingWorkstreamPaneWidths();"));
            Assert.That(main, Does.Contain("if (!_changingWorkstreamPresentation && _workstreamView.Viewed is { IsExecutionOwned: false })"));
        });
    }

    private static IEnumerable<Border> Rows(WorkstreamsPanel panel) {
        var scroll = panel.Children.OfType<ScrollViewer>().Single();
        return ((StackPanel)scroll.Content).Children.OfType<Border>();
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static void DrainDispatcher() =>
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static string SourceFile(string name) {
        for (var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory); directory is not null; directory = directory.Parent) {
            var path = Path.Combine(directory.FullName, "SquadDash", name);
            if (File.Exists(path)) return path;
        }
        throw new FileNotFoundException(name);
    }
}
