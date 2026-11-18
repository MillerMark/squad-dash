extern alias ProductionApp;

using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Text.Json;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using DockLayout = ProductionApp::SquadDash.PanelDocking.DockLayout;
using DockZone = ProductionApp::SquadDash.PanelDocking.DockZone;
using SyntheticInsertKind = ProductionApp::SquadDash.PanelDocking.SyntheticInsertKind;

namespace SquadDash.Tests;

// A separate process owns WPF Application, production statics and a disposable review profile.
// Only fixture setup/inspection uses reflection; UI actions go through production routed events.
internal sealed partial class WorkstreamUiHarness {
    private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Static |
        BindingFlags.Public | BindingFlags.NonPublic;
    private static readonly Assembly Production = typeof(ProductionApp::SquadDash.MainWindow).Assembly;
    private readonly string _scenario;
    private Window _window = null!;
    private readonly ProductionApp::SquadDash.App _app;
    private Dispatcher Dispatcher => _app.Dispatcher;
    private int _result = 1;
    private readonly Dictionary<Border, DropShadowEffect> _navigationFlashes = new();

    private WorkstreamUiHarness(string scenario, ProductionApp::SquadDash.App? app = null) {
        _scenario = scenario;
        _app = app ?? new();
    }

    [STAThread]
    public static int Main(string[] args) {
        if (args.Length != 6 || args[0] != "--app-root" ||
            args[2] != "--workstream-review-profile" || args[4] != "--workstream-review-scenario")
            return 2;
        // Relative WPF theme URIs must resolve as they do in the production executable.
        Assembly.SetEntryAssembly(Production);
        var harness = new WorkstreamUiHarness(
            Environment.GetEnvironmentVariable("SQUADDASH_UI_TEST_SCENARIO")!);
        harness._app.InitializeComponent();
        harness._app.ShutdownMode = ShutdownMode.OnExplicitShutdown;
        harness._app.Startup += (_, _) => harness.RunTests();
        harness._app.Run();
        return harness._result;
    }

    private async void RunTests() {
        try {
            await Until(() => _app.MainWindow is ProductionApp::SquadDash.MainWindow,
                "production App startup");
            _window = _app.MainWindow;
            _window.ShowInTaskbar = false;
            await Ready();
            var review = Read(Production.GetType("SquadDash.WorkstreamReviewSession", true)!, "Current")!;
            var stateDirectory = (string)Invoke(Read(review, "Store")!, "GetWorkspaceStateDirectory",
                Read(review, "WorkspacePath"))!;
            // Seed a non-default persisted order so a registry-order reconstruction cannot pass.
            File.WriteAllText(Path.Combine(stateDirectory, $"workstream-panes-{Id("B")}.json"),
                JsonSerializer.Serialize(new[] {
                    new { PaneId = "b2", Order = 0, ThreadId = "review-B-agent-2", Layout = "1.5" },
                    new { PaneId = "b1", Order = 1, ThreadId = "review-B-agent-1", Layout = "0.75" }
                }));
            switch (_scenario) {
                case "navigation-title-chip": await NavigationTitleChip(); break;
                case "coordinator-title-context": await CoordinatorTitleContext(); break;
                case "agent-title-target": await AgentTitleTarget(); break;
                case "navigation-appearance": await NavigationAppearance(); break;
                case "unloaded-pane-restoration": await UnloadedPaneRestoration(); break;
                case "unloaded-coordinator-focus": await UnloadedCoordinatorFocus(); break;
                case "same-view-selection": await SameViewSelection(); break;
                case "loaded-running-selection": await LoadedRunningSelection(); break;
                case "transcript-order-roundtrip": await TranscriptOrderRoundtrip(); break;
                case "transcript-order-primary-agent": await TranscriptOrderPrimaryAgent(); break;
                case "inline-rename-focus": await InlineRenameFocus(); break;
                case "queued-glyph-notifications": await QueuedGlyphNotifications(); break;
                case "queued-review-dispatch": await QueuedReviewDispatch(); break;
                case "docking-lifecycle": await DockingLifecycle(); break;
                case "nine-top-slots": await NineTopSlots(); break;
                case "legacy-docking-layout": await LegacyDockingLayout(); break;
                case "workspace-catalog-lifecycle": await WorkspaceCatalogLifecycle(); break;
                case "dropdown-selection": await DropdownSelection(); break;
                case "dropdown-new-workstream": await DropdownNewWorkstream(); break;
                case "shared-toggle-state": await SharedToggleState(); break;
                case "tools-panel-order": await ToolsPanelOrder(); break;
                case "vertical-layout": await VerticalLayout(); break;
                case "context-production": await ContextProduction(); break;
                case "context-virtualized": await ContextVirtualized(); break;
                case "context-review-live": await ContextReviewLive(); break;
                default: throw new ArgumentException("Unknown scenario: " + _scenario);
            }
            _result = 0;
            Console.WriteLine("PASS " + _scenario);
        }
        catch (Exception ex) {
            Console.Error.WriteLine(ex);
        }
        finally {
            try {
                if (_window is not null) {
                    if (Read(_window, "_reviewCoordinatorActive") is true)
                        await ReviewAction("CompleteCoordinator");
                    if (Read(_window, "_reviewAgentActive") is true)
                        await ReviewAction("CompleteAgent");
                    if (Read(Queue, "RunningWorkstreamId") is not null)
                        Invoke(Queue, "FinishWorkstreamDispatch", false, null);
                    await (Task)Invoke(Read(_window, "_conversationManager")!, "WaitForPendingSavesAsync")!;
                    _window.Close();
                }
                else _app.Shutdown();
            }
            catch (Exception ex) {
                _result = 1;
                Console.Error.WriteLine("Harness cleanup failed: " + ex);
                _app.Shutdown(1);
            }
        }
    }

    private async Task Ready() {
        await Until(() => Read(_window, "_workstreamsPanel") is not null &&
            Read(Queue, "IsConfigured") is true &&
            Read(_window, "_queueStateHydrationInProgress") is false &&
            Read(_window, "_workstreamReadPending") is false &&
            Read(Read(_window, "_workstreamView")!, "Viewed") is not null, "workspace/view initialization");
        await Dispatcher.InvokeAsync(() => _window.UpdateLayout(), DispatcherPriority.ApplicationIdle);
    }

    private object Queue => Read(_window, "_promptQueueCoordinator")!;
    private object Catalog => Read(_window, "_workstreamCatalog")!;
    private FrameworkElement Panel => (FrameworkElement)Read(_window, "_workstreamsPanel")!;
    private Border WorkstreamsShell => Named<Border>("WorkstreamsPanelBorder");
    private object Docking => Read(_window, "_dockingService")!;
    private DockLayout Layout => (DockLayout)Read(Docking, "CurrentLayout")!;
    private object View => Read(Read(_window, "_workstreamView")!, "Viewed")!;
    private object ViewedCoordinator => Read(View, "Coordinator")!;
    private object ExecutionCoordinator => Read(_window, "CoordinatorThread")!;
    private object[] Panes => ((IEnumerable)Read(_window, "_secondaryTranscripts")!).Cast<object>().ToArray();
    private T Named<T>(string name) where T : class => (T)_window.FindName(name);
    private static string Id(string name) => (string)Invoke(
        Production.GetType("SquadDash.WorkstreamReviewSession", true)!, "WorkstreamId", name)!;
    private static FlowDocument Document(object thread) => (FlowDocument)Read(thread, "Document")!;
    private static string Text(object thread) =>
        new TextRange(Document(thread).ContentStart, Document(thread).ContentEnd).Text;
    private static Border Border(object pane) => (Border)Read(pane, "PanelBorder")!;
    private static object Thread(object pane) => Read(pane, "Thread")!;
    private static string ThreadId(object pane) => (string)Read(Thread(pane), "ThreadId")!;

    private Border Row(string id) => Descendants<Border>(Panel).Single(row => Equals(row.Tag, id));
    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
    private static void Click(MenuItem item) => item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
    private async Task Select(string name) {
        EnsureNavigationOpen();
        _window.Activate();
        _navigationFlashes.Clear();
        var borders = Panes.Select(Border).Prepend(Named<Border>("MainTranscriptBorder")).ToArray();
        var descriptor = DependencyPropertyDescriptor.FromProperty(UIElement.EffectProperty, typeof(Border));
        void ObserveFlash(object? sender, EventArgs _) {
            if (sender is Border { Effect: DropShadowEffect effect } border && effect.Color == Colors.CornflowerBlue)
                _navigationFlashes[border] = effect;
        }
        foreach (var border in borders) descriptor.AddValueChanged(border, ObserveFlash);
        try {
            Click(Descendants<Button>(Row(Id(name))).Single());
            await Until(() => Equals(Read(View, "WorkstreamStableId"), Id(name)) &&
                Read(_window, "_workstreamReadPending") is false, "select " + name);
            await Dispatcher.InvokeAsync(() => _window.UpdateLayout(), DispatcherPriority.ApplicationIdle);
        }
        finally {
            foreach (var border in borders) descriptor.RemoveValueChanged(border, ObserveFlash);
        }
    }

    private void EnsureNavigationOpen() {
        var navigation = Named<Button>("WorkstreamNavigationButton");
        if (WorkstreamsShell.Visibility != Visibility.Visible)
            Click(Named<MenuItem>("ViewWorkstreamsMenuItem"));
        navigation.ContextMenu.IsOpen = false;
        _window.UpdateLayout();
    }

    private async Task<ContextMenu> OpenNavigationMenu() {
        var navigation = Named<Button>("WorkstreamNavigationButton");
        var wasVisible = WorkstreamsShell.Visibility == Visibility.Visible;
        Click(navigation);
        await Arrange();
        var menu = navigation.ContextMenu;
        Check(menu.IsOpen && menu.IsVisible && menu.ActualHeight > 0,
            "Production button opens an arranged dropdown");
        Check(ReferenceEquals(menu.PlacementTarget, navigation) && menu.Placement == PlacementMode.Bottom,
            "Dropdown anchors below button with native screen-edge fallback");
        CheckVisibility(wasVisible);
        return menu;
    }

    private void CheckVisibility(bool visible) {
        Check(WorkstreamsShell.Visibility == (visible ? Visibility.Visible : Visibility.Collapsed) &&
            Equals(Read(_window, "_workstreamsPanelVisible"), visible) &&
            Named<MenuItem>("ViewWorkstreamsMenuItem").IsChecked == visible,
            "Docked shell, shared state and Tools check agree: " + visible);
    }

    private async Task DropdownSelection() {
        CheckVisibility(false);
        var menu = await OpenNavigationMenu();
        var streams = ((IEnumerable)Read(Catalog, "Workstreams")!).Cast<object>().ToArray();
        var items = menu.Items.Cast<object>().TakeWhile(item => item is not Separator).Cast<MenuItem>().ToArray();
        Check(items.Select(item => item.Tag).SequenceEqual(streams.Select(stream => Read(stream, "StableId"))),
            "Dropdown contains every catalog identity in catalog order");
        Check(items.All(item => item.IsCheckable) &&
            items.Where(item => item.IsChecked).Select(item => item.Tag).SequenceEqual(new[] { Read(Catalog, "ViewedId") }),
            "Only the viewed workstream is checked");
        Check(menu.Items.Count == streams.Length + 3 && menu.Items[streams.Length] is Separator &&
            menu.Items.OfType<MenuItem>().TakeLast(2).Select(item => item.Header)
                .SequenceEqual(new[] { "New Workstream", "Workstreams panel" }),
            "Exactly two commands follow the catalog separator");
        var navigation = Named<Button>("WorkstreamNavigationButton");
        var menuTop = menu.PointToScreen(new Point());
        var menuBottom = menu.PointToScreen(new Point(0, menu.ActualHeight));
        var buttonTop = navigation.PointToScreen(new Point());
        var buttonBottom = navigation.PointToScreen(new Point(0, navigation.ActualHeight));
        Check(menuTop.Y >= buttonBottom.Y - 2 || menuBottom.Y <= buttonTop.Y + 2,
            "Actual popup is below or above the button, not overlapping it");
        Click(items.Single(item => Equals(item.Tag, Id("B"))));
        await Until(() => Equals(Read(View, "WorkstreamStableId"), Id("B")) &&
            Read(_window, "_workstreamReadPending") is false, "dropdown selects B");
        await Arrange();
        Check(!menu.IsOpen, "Selection dismisses dropdown");
        CheckVisibility(false);
        await CheckNavigationLabels("B");
        var view = View;
        var document = Document(ViewedCoordinator);
        menu = await OpenNavigationMenu();
        Check(menu.Items.OfType<MenuItem>().Single(item => item.IsChecked).Tag?.ToString() == Id("B"),
            "Reopened dropdown reflects selected workstream");
        Click(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, Id("B"))));
        await Arrange();
        Check(ReferenceEquals(view, View) && ReferenceEquals(document, Document(ViewedCoordinator)),
            "Selecting current dropdown entry retains presentation");
        CheckVisibility(false);
        EnsureNavigationOpen();
        await CheckLabels("B");
        await Rename("B", "B_under_score");
        menu = await OpenNavigationMenu();
        Check(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Tag, Id("B"))).Header
            is TextBlock { Text: "B_under_score" }, "Renamed labels preserve literal underscores");
        await CheckLabels("B_under_score");
        menu.IsOpen = false;
    }

    private async Task DropdownNewWorkstream() {
        var panel = Panel;
        var catalog = Catalog;
        var count = ((IEnumerable)Read(catalog, "Workstreams")!).Cast<object>().Count();
        EnsureNavigationOpen();
        await Move("workstreams", DockZone.Left);
        Click(Named<Button>("WorkstreamsPanelCloseButton"));
        CheckVisibility(false);
        var menu = await OpenNavigationMenu();
        Click(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "New Workstream")));
        await Arrange();
        CheckVisibility(true);
        CheckWorkstreamsParent("LeftZonePanel");
        var editor = Descendants<TextBox>(Panel).Single(box => box.IsVisible);
        Check(editor.IsKeyboardFocused && editor.SelectionLength == editor.Text.Length &&
            Read(Panel, "IsRenaming") is true && !menu.IsOpen,
            "New command dismisses menu, shows panel and selects inline name for editing");
        editor.Text = "Created from dropdown";
        Enter(editor);
        await Arrange();
        var streams = ((IEnumerable)Read(Catalog, "Workstreams")!).Cast<object>().ToArray();
        Check(streams.Length == count + 1 &&
            streams.Count(stream => Equals(Read(stream, "DisplayName"), "Created from dropdown")) == 1,
            "Dropdown creates and renames exactly one catalog entry");
        Check(ReferenceEquals(panel, Panel) && ReferenceEquals(catalog, Catalog),
            "New command reuses the docked content and catalog");
        menu = await OpenNavigationMenu();
        Check(menu.Items.OfType<MenuItem>().Count(item => item.Header is TextBlock { Text: "Created from dropdown" }) == 1,
            "New workstream appears in subsequent navigation menu");
        menu.IsOpen = false;
    }

    private async Task SharedToggleState() {
        var panel = Panel;
        var catalog = Catalog;
        CheckVisibility(false);
        EnsureNavigationOpen();
        await Move("workstreams", DockZone.Left);
        Click(Named<Button>("WorkstreamsPanelCloseButton"));
        CheckVisibility(false);
        var toolsItem = Named<MenuItem>("ViewWorkstreamsMenuItem");
        Click(toolsItem);
        await Arrange();
        CheckVisibility(true);
        CheckWorkstreamsParent("LeftZonePanel");
        Click(toolsItem);
        CheckVisibility(false);
        var menu = await OpenNavigationMenu();
        Click(menu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Workstreams panel")));
        await Arrange();
        CheckVisibility(true);
        Check(Panel.IsKeyboardFocusWithin && !menu.IsOpen, "Panel command focuses existing panel");
        CheckWorkstreamsParent("LeftZonePanel");
        Check(ReferenceEquals(panel, Panel) && ReferenceEquals(catalog, Catalog),
            "All entry points preserve content and catalog");
        Click(Named<MenuItem>("SaveLayoutSlot1MenuItem"));
        Click(Named<Button>("WorkstreamsPanelCloseButton"));
        CheckVisibility(false);
        await Move("workstreams", DockZone.Top);
        Click(Named<MenuItem>("RestoreLayoutSlot1MenuItem"));
        await Arrange();
        CheckVisibility(true);
        CheckWorkstreamsParent("LeftZonePanel");
    }

    private async Task ToolsPanelOrder() {
        var tools = Named<MenuItem>("PanelsMenuItem");
        var original = tools.Items.Cast<object>().ToArray();
        var separatorIndex = Array.FindIndex(original, item => item is Separator);
        var trailing = original.Skip(separatorIndex).ToArray();
        var workstreams = Named<MenuItem>("ViewWorkstreamsMenuItem");
        Check(original.Count(item => ReferenceEquals(item, workstreams)) == 1 &&
            separatorIndex > Array.IndexOf(original, workstreams) && workstreams.IsCheckable,
            "One production Workstreams entry precedes first separator");
        workstreams.IsChecked = true;
        tools.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent, tools));
        CheckVisibility(false);
        Check(tools.Items.Cast<object>().TakeWhile(item => item is not Separator).Cast<MenuItem>()
            .Select(item => item.Header).SequenceEqual(new[] {
                "Approvals", "Buttons", "Code Health", "Inbox", "Loop", "Notes", "Plans", "Tasks", "Workstreams"
            }), "Production Tools panels are alphabetized");
        Check(tools.Items.Cast<object>().Skip(separatorIndex).SequenceEqual(trailing) &&
            tools.Items.Count == original.Length &&
            original.All(item => tools.Items.Contains(item)), "Sorting retains instances and trailing commands");
        Click(workstreams);
        await Arrange();
        CheckVisibility(true);
        tools.RaiseEvent(new RoutedEventArgs(MenuItem.SubmenuOpenedEvent, tools));
        CheckVisibility(true);
        Click(workstreams);
        CheckVisibility(false);
    }

    private async Task NavigationTitleChip() {
        var navigation = Named<Button>("WorkstreamNavigationButton");
        Check(WorkstreamsShell.Visibility == Visibility.Collapsed, "Navigation starts closed");
        await OpenNavigationMenu();
        Check(ReferenceEquals(navigation.DataContext, Panel), "Navigation remains catalog-bound");
        CheckVisibility(false);
        navigation.ContextMenu.IsOpen = false;
        CheckVisibility(false);
        await Select("B");
        await CheckLabels("B");
        await Rename("B", "B renamed");
        await CheckLabels("B renamed");
        Check(Equals(Read(View, "WorkstreamStableId"), Id("B")), "Rename preserves viewed identity");
        Check(ReferenceEquals(Document(ViewedCoordinator).Parent, Read(_window, "ActiveTranscriptBox")),
            "Title belongs to the actual displayed coordinator document");
    }

    private async Task CoordinatorTitleContext() {
        await ReviewAction("StartA");
        var execution = ExecutionCoordinator;
        var prompt = SetCoordinatorTitlePrompt(execution, "Working A", DateTimeOffset.Now.AddMinutes(-5));
        await Arrange();
        Invoke(_window, "ScanAndUpdateCoordinatorIntent");
        var primary = Named<TextBlock>("TranscriptTitleTextBlock");
        Check(primary.Text == ExpectedCoordinatorTitle(prompt), "Primary execution title includes intention and relative time");
        CheckTitleTarget(primary, null);
        Check(ReferenceEquals(Named<FrameworkElement>("TranscriptTitleSpinner").DataContext, Read(_window, "_leadAgent")),
            "Execution coordinator retains lead-agent activity");

        // A viewed identity change must also refresh a coordinator retained in the primary host.
        var ownership = Read(_window, "_workstreamView")!;
        var executionView = View;
        var manager = Read(_window, "_conversationManager")!;
        var read = (Task)Invoke(manager, "ReadWorkstreamPresentationAsync", Id("B"), CancellationToken.None)!;
        await read;
        Invoke(ownership, "Adopt", Read(read, "Result"));
        Invoke(_window, "RefreshWorkstreamPresentationLabels");
        Check(primary.Text.StartsWith(ExpectedCoordinatorTitle(prompt)), "Primary retains its own context while viewing B");
        CheckTitleTarget(primary, "A");
        Invoke(ownership, "Adopt", executionView);
        Invoke(_window, "RefreshWorkstreamPresentationLabels");
        CheckTitleTarget(primary, null);

        await Select("B");
        var viewedPrompt = SetCoordinatorTitlePrompt(ViewedCoordinator, "Review B", DateTimeOffset.Now.AddMinutes(-10));
        await Arrange();
        Invoke(_window, "RestartCoordinatorIntentDebounce");
        await Until(() => primary.Text == ExpectedCoordinatorTitle(viewedPrompt), "Detached primary scans B, not execution A");
        CheckTitleTarget(primary, null);
        Check(ReferenceEquals(Named<FrameworkElement>("TranscriptTitleSpinner").DataContext, Read(ViewedCoordinator, "SpinnerActivity")),
            "Detached coordinator owns its spinner activity");
        var pane = Panes.Single(entry => ReferenceEquals(Thread(entry), execution));
        var secondary = (TextBlock)Read(pane, "TitleBlock")!;
        Check(Equals(Read(pane, "CachedTitleFullText"), ExpectedCoordinatorTitle(prompt)),
            "Secondary coordinator includes scanned intention and relative time");
        CheckTitleTarget(secondary, "A");
        await Rename("A", "A renamed");
        CheckTitleTarget(secondary, "A renamed");

        Write(prompt, "Timestamp", DateTimeOffset.Now.AddHours(-2));
        Write(viewedPrompt, "Timestamp", DateTimeOffset.Now.AddHours(-3));
        Invoke(_window, "EnsureTranscriptTitleRefreshTimerRunning");
        var timer = (DispatcherTimer)Read(_window, "_transcriptTitleRefreshTimer")!;
        var interval = timer.Interval;
        timer.Interval = TimeSpan.FromMilliseconds(20);
        try {
            await Until(() => primary.Text == ExpectedCoordinatorTitle(viewedPrompt) &&
                Equals(Read(pane, "CachedTitleFullText"), ExpectedCoordinatorTitle(prompt)),
                "Periodic refresh updates relative times in both coordinator hosts");
        }
        finally { timer.Interval = interval; }
        CheckTitleTarget(secondary, "A renamed");

        await Select("A");
        CheckTitleTarget(secondary, null);
        Check(Equals(Read(pane, "CachedTitleFullText"), ExpectedCoordinatorTitle(prompt)),
            "Switching back retains full secondary context");
        await Select("B");
        CheckTitleTarget(secondary, "A renamed");
        Check(secondary.Text.StartsWith("Coordinator - Working A"), "Repeated switches preserve execution intent");

        // The pre-workstream path uses the same scanner and never shows a target.
        var catalogField = _window.GetType().GetField("_workstreamCatalog", Members)!;
        var catalog = catalogField.GetValue(_window);
        catalogField.SetValue(_window, null);
        try {
            Invoke(_window, "ApplySecondaryTranscriptTitleFit", pane);
            CheckTitleTarget(secondary, null);
            Check(Equals(Read(pane, "CachedTitleFullText"), ExpectedCoordinatorTitle(prompt)),
                "Disabled workstreams retain the same coordinator title format");
        }
        finally { catalogField.SetValue(_window, catalog); }
    }

    private async Task AgentTitleTarget() {
        await ReviewAction("StartA");
        var agent = Read(_window, "_reviewAgent")!;
        var document = Document(agent);
        var pane = Panes.Single(entry => ReferenceEquals(Thread(entry), agent));
        var secondary = (TextBlock)Read(pane, "TitleBlock")!;
        CheckTitleTarget(secondary, null);

        await Select("B");
        Check(ReferenceEquals(Panes.Single(entry => ReferenceEquals(Thread(entry), agent)), pane),
            "Switching workstreams preserves the running agent pane");
        CheckTitleTarget(secondary, "A");
        foreach (var entry in Panes.Where(entry => ThreadId(entry).StartsWith("review-B-agent-")))
            CheckTitleTarget((TextBlock)Read(entry, "TitleBlock")!, null);
        var coordinator = Panes.Single(entry => ReferenceEquals(Thread(entry), ExecutionCoordinator));
        CheckTitleTarget((TextBlock)Read(coordinator, "TitleBlock")!, "A");

        await Rename("A", "A renamed");
        CheckTitleTarget(secondary, "A renamed");
        Check(((ToolTip)secondary.ToolTip).Content is TextBlock secondaryTip &&
            secondaryTip.Text.Contains("Workstream: A renamed"), "Agent tooltip names the owning workstream");
        Invoke(_window, "ApplyCachedSecondaryTranscriptTitleFit", pane);
        CheckTitleTarget(secondary, "A renamed");

        await Select("A");
        CheckTitleTarget(secondary, null);
        await Select("B");
        CheckTitleTarget(secondary, "A renamed");

        Invoke(_window, "SelectTranscriptThreadCore", agent, false, false, null);
        await Arrange();
        var primary = Named<TextBlock>("TranscriptTitleTextBlock");
        CheckTitleTarget(primary, "A renamed");
        Check(((ToolTip)primary.ToolTip).Content is TextBlock primaryTip &&
            primaryTip.Text.Contains("Workstream: A renamed"), "Primary agent tooltip retains the target");
        Check(Invoke(_window, "TryApplyCachedMainTranscriptTitleFit") is true,
            "Primary agent resize uses cached title inputs");
        CheckTitleTarget(primary, "A renamed");

        await Select("A");
        Check(ReferenceEquals(Read(_window, "_selectedTranscriptThread"), agent),
            "Selecting the already-open coordinator leaves the active primary agent in place");
        CheckTitleTarget(primary, null);
        Check(((ToolTip)primary.ToolTip).Content is TextBlock sameViewTip &&
            !sameViewTip.Text.Contains("Workstream:"), "Returning home clears the tooltip target");
        await Select("B");
        pane = Panes.Single(entry => ReferenceEquals(Thread(entry), agent));
        secondary = (TextBlock)Read(pane, "TitleBlock")!;
        CheckTitleTarget(secondary, "A renamed");
        Check(ReferenceEquals(Document(agent), document), "Target updates preserve the agent document");

        await ReviewAction("CompleteCoordinator");
        await ReviewAction("CompleteAgent");
        CheckTitleTarget(secondary, "A renamed");

        var catalogField = _window.GetType().GetField("_workstreamCatalog", Members)!;
        var catalog = catalogField.GetValue(_window);
        catalogField.SetValue(_window, null);
        try {
            Invoke(_window, "ApplySecondaryTranscriptTitleFit", pane);
            CheckTitleTarget(secondary, null);
        }
        finally { catalogField.SetValue(_window, catalog); }
    }

    private static object SetCoordinatorTitlePrompt(object thread, string title, DateTimeOffset timestamp) {
        var prompts = (IList)Read(thread, "PromptParagraphs")!;
        var prompt = prompts[prompts.Count - 1]!;
        prompts.Clear();
        prompts.Add(prompt);
        Write(prompt, "Title", title);
        Write(prompt, "Timestamp", timestamp);
        return prompt;
    }

    private string ExpectedCoordinatorTitle(object prompt) =>
        $"Coordinator - {Read(prompt, "Title")} - {Invoke(_window, "FormatRelativeTime", Read(prompt, "Timestamp"))}";

    private static void CheckTitleTarget(TextBlock title, string? target) {
        var glyphs = title.Inlines.OfType<InlineUIContainer>().ToArray();
        Check(glyphs.Length == (target is null ? 0 : 1), "Target glyph appears only for a different viewed workstream");
        if (target is null) return;
        Check(glyphs[0].Child is Viewbox { Child: Canvas canvas } &&
            canvas.Children.OfType<System.Windows.Shapes.Path>().Count() == 3,
            "Transcript uses the existing three-ring TargetIcon");
        Check(title.Inlines.LastInline is Run run && run.Text == target,
            "Target suffix uses the owning workstream's display name");
        Check(title.Inlines.OfType<Run>().Any(run => run.Text == " - "), "Target suffix follows a separator");
    }

    private async Task NavigationAppearance() {
        var navigation = Named<Button>("WorkstreamNavigationButton");
        var branch = Named<TextBlock>("BranchNameText");
        var name = Named<TextBlock>("ViewedWorkstreamName");
        Named<Border>("BranchIndicatorStrip").Visibility = Visibility.Visible;
        branch.Text = "feat/workstreams-docked-panel";
        var originalSize = branch.FontSize;
        foreach (var fontSize in new[] { originalSize, 10.0, 14.0, 18.0, 24.0 }) {
            _window.Resources["FontSizeSmall"] = fontSize;
            foreach (var behindVisible in new[] { false, true }) {
                Named<Border>("BranchBehindIconHost").Visibility =
                    behindVisible ? Visibility.Visible : Visibility.Collapsed;
                await Arrange();
                var branchBaseline = branch.TranslatePoint(new Point(0, branch.BaselineOffset), _window).Y;
                var nameBaseline = name.TranslatePoint(new Point(0, name.BaselineOffset), _window).Y;
                Check(Math.Abs(branchBaseline - nameBaseline) < 0.01,
                    $"Text baselines match at font size {fontSize}, behind={behindVisible}: {branchBaseline} / {nameBaseline}");
                Check(name.FontSize == branch.FontSize && name.FontFamily.Equals(branch.FontFamily) &&
                    name.FontWeight == branch.FontWeight && name.FontStyle == branch.FontStyle,
                    "Navigation typography matches branch indicator");
            }
        }
        _window.Resources.Remove("FontSizeSmall");
        Check(navigation.BorderThickness == new Thickness(0) && navigation.FocusVisualStyle is null,
            "Flat navigation has no border or focus outline");
        Check(navigation.Background is SolidColorBrush { Color.A: 0 },
            "Navigation background is transparent at rest");
        var chrome = (Border)navigation.Template.FindName("border", navigation);
        Check(chrome.BorderThickness == new Thickness(0), "Rendered button chrome has no border");
        navigation.Focus();
        await Arrange();
        Check(chrome.BorderThickness == new Thickness(0), "Keyboard focus does not add a border");
        Check(Named<ContentControl>("WorkstreamIcon").IsVisible && name.IsVisible &&
            Descendants<TextBlock>(navigation).Any(text => text.Text == "\u25BE" && text.IsVisible),
            "Icon, workstream name and dropdown arrow remain visible");
        await OpenNavigationMenu();
        Check(chrome.BorderThickness == new Thickness(0), "Opening the dropdown does not add a border");
        navigation.ContextMenu.IsOpen = false;
    }

    private async Task Arrange() =>
        await Dispatcher.InvokeAsync(() => _window.UpdateLayout(), DispatcherPriority.ApplicationIdle);

    private async Task VerticalLayout() {
        var grid = Named<Grid>("MainGrid");
        var agents = Named<Border>("StatusPanelBorder");
        var transcript = Named<Grid>("TranscriptPanelsGrid");
        var prompt = Named<Border>("PromptBorder");
        var editorRow = Named<RowDefinition>("PromptEditorRow");
        Invoke(_window, "SetTranscriptFullScreen", false);
        Invoke(_window, "SetPromptFullScreen", false);
        Invoke(_window, "SetAgentsPanelFocusMode", false);
        _window.WindowState = WindowState.Normal;

        void CheckNormalLayout() {
            var available = grid.ActualHeight - grid.RowDefinitions[0].ActualHeight
                - grid.RowDefinitions[1].ActualHeight - grid.RowDefinitions[3].ActualHeight;
            Check(Math.Abs(agents.MaxHeight - available / 3) < 0.01,
                "Agents cap follows the actual shared panel budget");
            Check(agents.ActualHeight <= agents.MaxHeight + 0.01, "Agents remain inside their cap");
            Check(grid.RowDefinitions[Grid.GetRow(transcript)].Height.IsStar &&
                grid.RowDefinitions[Grid.GetRow(prompt)].Height.IsAuto && editorRow.Height.IsAuto,
                "Normal transcript and prompt retain pre-minimum sizing");
            Check(transcript.ActualHeight > 100 && Named<RichTextBox>("PromptTextBox").ActualHeight > 30,
                "Transcript and prompt editor remain usable");
            var promptBottom = prompt.TranslatePoint(new Point(0, prompt.ActualHeight), grid).Y;
            Check(promptBottom <= grid.ActualHeight - Math.Min(0, prompt.Margin.Bottom) + 0.01,
                "Prompt stays inside the available grid plus its existing decorative margin");
        }

        foreach (var onTop in new[] { false, true }) {
            Invoke(_window, "SetPromptPanelOnTop", onTop);
            foreach (var height in new[] { 750.0, 1440.0, 750.0 }) {
                _window.Height = height;
                await Arrange();
                CheckNormalLayout();
            }
            var banner = Named<Border>("CodeHealthBannerBorder");
            banner.Visibility = Visibility.Visible;
            await Arrange();
            CheckNormalLayout();
            banner.Visibility = Visibility.Collapsed;
            await Arrange();
            CheckNormalLayout();

            Invoke(_window, "SetPromptFullScreen", true);
            await Arrange();
            Check(agents.Visibility == Visibility.Collapsed && transcript.Visibility == Visibility.Collapsed &&
                editorRow.Height.IsStar && grid.RowDefinitions[Grid.GetRow(prompt)].Height.IsStar,
                "Prompt fullscreen expands both prompt rows and hides other panels");
            Invoke(_window, "SetPromptFullScreen", false);
            await Arrange();
            CheckNormalLayout();

            Invoke(_window, "SetTranscriptFullScreen", true);
            await Arrange();
            Check(agents.Visibility == Visibility.Collapsed && prompt.Visibility == Visibility.Collapsed &&
                grid.RowDefinitions[Grid.GetRow(prompt)].ActualHeight == 0,
                "Transcript fullscreen releases the prompt row");
            Invoke(_window, "ShowFullScreenPrompt");
            await Arrange();
            Check(prompt.IsVisible && grid.RowDefinitions[Grid.GetRow(prompt)].Height.IsAuto,
                "Fullscreen prompt peek keeps natural sizing");
            Invoke(_window, "HideFullScreenPrompt");
            Invoke(_window, "SetTranscriptFullScreen", false);
            await Arrange();
            CheckNormalLayout();
        }
    }

    private async Task Move(string id, DockZone zone) {
        Invoke(Docking, "MovePanel", id, zone, -1, SyntheticInsertKind.None);
        await Arrange();
    }

    private void CheckWorkstreamsParent(string gridName) {
        var parent = Named<Grid>(gridName);
        Check(ReferenceEquals(VisualTreeHelper.GetParent(WorkstreamsShell), parent) &&
            parent.Children.Contains(WorkstreamsShell), "Actual docked parent: " + gridName);
        Check(WorkstreamsShell.IsVisible && WorkstreamsShell.ActualWidth > 0 &&
            WorkstreamsShell.ActualHeight > 0 && Panel.IsVisible && Panel.ActualHeight > 0,
            "Shell and catalog have arranged bounds: " + gridName);
        Check(ReferenceEquals(Panel.Parent, Named<Border>("WorkstreamsPanelContentHost")),
            "Existing catalog content belongs to docked shell");
    }

    private async Task DockingLifecycle() {
        var panel = Panel;
        var catalog = Catalog;
        EnsureNavigationOpen();
        await Arrange();
        CheckWorkstreamsParent("TopZonePanelsGrid");
        Check(Descendants<TextBlock>(WorkstreamsShell).Count(text => text.Text == "Workstreams") == 1,
            "Only framework header supplies panel title");
        await Move("workstreams", DockZone.Left);
        CheckWorkstreamsParent("LeftZonePanel");
        Click(Named<Button>("WorkstreamsPanelCloseButton"));
        await Arrange();
        Check(WorkstreamsShell.Visibility == Visibility.Collapsed &&
            Named<ColumnDefinition>("LeftZoneColumn").ActualWidth == 0,
            "Close releases the empty side zone");
        Check(ReferenceEquals(panel, Panel) && ReferenceEquals(catalog, Catalog) &&
            Read(panel, "_disposed") is false, "Hiding preserves active catalog and content");
        EnsureNavigationOpen();
        await Arrange();
        CheckWorkstreamsParent("LeftZonePanel");
        Check(Layout.Slots.Single(slot => slot.PanelId == "workstreams").Zone == DockZone.Left,
            "Reopening preserves chosen zone");
        await Move("workstreams", DockZone.Top);
        CheckWorkstreamsParent("TopZonePanelsGrid");
        var top = Named<Grid>("TopZonePanelsGrid");
        var column = Grid.GetColumn(WorkstreamsShell);
        Check(new[] { 5, 7, 11, 13, 15, 17, 19, 21, 23 }.Contains(column) &&
            column < top.ColumnDefinitions.Count, "Top move uses a physical panel slot");
        Click(Named<Button>("WorkstreamsPanelCloseButton"));
        await Arrange();
        Check(top.ColumnDefinitions[column].ActualWidth == 0, "Hide releases the top panel slot");
        Invoke(_window, "BeginWorkstreamInlineRename", Id("B"));
        await Arrange();
        CheckVisibility(true);
        var editor = Descendants<TextBox>(Row(Id("B"))).Single(box => box.IsVisible);
        CheckWorkstreamsParent("TopZonePanelsGrid");
        Check(editor.IsKeyboardFocused, "Inline rename shows docked panel before focusing editor");
        editor.Text = "B docked";
        Enter(editor);
        Check(((IEnumerable)Read(Catalog, "Workstreams")!).Cast<object>()
            .Any(stream => Equals(Read(stream, "DisplayName"), "B docked")), "Docked inline rename commits");
    }

    private async Task NineTopSlots() {
        var registry = (IDictionary)Read(Docking, "_panelRegistry")!;
        Check(registry.Count == 9 && registry.Contains("workstreams"), "Nine registered panels include Workstreams");
        Invoke(Docking, "ApplyLayout", DockLayout.CreateDefault());
        foreach (DictionaryEntry entry in registry) {
            ((FrameworkElement)entry.Value!).Visibility = Visibility.Visible;
            Invoke(Docking, "OnPanelVisibilityChanged", (string)entry.Key, true);
        }
        await Arrange();
        var top = Named<Grid>("TopZonePanelsGrid");
        var panels = registry.Values.Cast<FrameworkElement>().OrderBy(Grid.GetColumn).ToArray();
        Check(panels.Select(Grid.GetColumn).SequenceEqual(new[] { 5, 7, 11, 13, 15, 17, 19, 21, 23 }),
            "Nine registered panels occupy distinct physical top slots");
        Check(top.ColumnDefinitions.Count == 24, "Shell defines all nine panel/splitter pairs");
        foreach (var panel in panels) {
            Check(ReferenceEquals(VisualTreeHelper.GetParent(panel), top) &&
                panel.ActualWidth > 0 && panel.ActualHeight > 0, "Panel has real arranged top parent: " + panel.Name);
            var splitter = top.Children.OfType<GridSplitter>()
                .Single(item => Grid.GetColumn(item) == Grid.GetColumn(panel) - 1);
            Check(splitter.IsVisible && splitter.ActualWidth > 0, "Each slot has its own live splitter");
        }
        for (var i = 1; i < panels.Length; i++)
            Check(panels[i].TranslatePoint(new Point(), top).X >=
                panels[i - 1].TranslatePoint(new Point(), top).X + panels[i - 1].ActualWidth,
                "Arranged panel bounds do not overlap");
    }

    private async Task LegacyDockingLayout() {
        var legacy = DockLayout.CreateDefault();
        legacy.Slots.RemoveAll(slot => slot.PanelId == "workstreams");
        var notes = legacy.Slots.Single(slot => slot.PanelId == "notes");
        legacy.Slots.Remove(notes);
        legacy.Slots.Add(new("notes", DockZone.Right, 0));
        var preserved = legacy.Slots.ToArray();
        Named<Border>("NotesPanelBorder").Visibility = Visibility.Visible;
        Invoke(Docking, "OnPanelVisibilityChanged", "notes", true);
        Invoke(Docking, "ApplyLayout", legacy);
        EnsureNavigationOpen();
        await Arrange();
        CheckWorkstreamsParent("TopZonePanelsGrid");
        foreach (var slot in preserved)
            Check(Layout.Slots.Any(current => current.PanelId == slot.PanelId &&
                current.Zone == slot.Zone && current.Order == slot.Order),
                "Old layout placement retained: " + slot.PanelId);
        Check(ReferenceEquals(Named<Border>("NotesPanelBorder").Parent, Named<Grid>("RightZonePanel")),
            "Old side placement retains actual WPF parent");

        await Move("workstreams", DockZone.Left);
        Invoke(_window, "SaveLayoutPreset", 0);
        Click(Named<Button>("WorkstreamsPanelCloseButton"));
        await Move("workstreams", DockZone.Top);
        Invoke(_window, "RestoreLayoutPreset", 0);
        await Arrange();
        CheckWorkstreamsParent("LeftZonePanel");
        var presets = Read(_window, "_layoutPresetManager")!;
        var preset = (DockLayout)Invoke(presets, "GetPreset", 0)!;
        preset.VisiblePanelIds = null;
        Click(Named<Button>("WorkstreamsPanelCloseButton"));
        Invoke(_window, "RestoreLayoutPreset", 0);
        await Arrange();
        Check(WorkstreamsShell.Visibility == Visibility.Collapsed,
            "Legacy null-visibility preset leaves hidden state unchanged");
        CheckVisibility(false);
        EnsureNavigationOpen();
        Invoke(_window, "RestoreLayoutPreset", 0);
        await Arrange();
        CheckWorkstreamsParent("LeftZonePanel");
        CheckVisibility(true);
    }

    private async Task WorkspaceCatalogLifecycle() {
        EnsureNavigationOpen();
        await Move("workstreams", DockZone.Left);
        var oldPanel = Panel;
        var oldCatalog = Catalog;
        var oldNotifications = 0;
        ((INotifyPropertyChanged)oldPanel).PropertyChanged += (_, _) => oldNotifications++;
        Invoke(_window, "BeginWorkstreamInlineRename", Id("B"));
        Invoke(_window, "ResetWorkstreamUi");
        await Arrange();
        Check(Read(oldPanel, "_disposed") is true && oldPanel.Parent is null &&
            Named<Border>("WorkstreamsPanelContentHost").Child is null &&
            Named<Button>("WorkstreamNavigationButton").DataContext is null,
            "Workspace reset disposes and detaches old content and navigation binding");
        Check(WorkstreamsShell.Visibility == Visibility.Collapsed &&
            Named<ColumnDefinition>("LeftZoneColumn").ActualWidth == 0,
            "Workspace reset releases old panel space");
        CheckVisibility(false);
        var notificationsAfterReset = oldNotifications;
        Invoke(Queue, "NotifyQueueRestored");
        await Arrange();
        Check(oldNotifications == notificationsAfterReset && Read(oldCatalog, "Changed") is null,
            "Old catalog callbacks and deferred editor focus are detached");
        var workspace = (string)Read(Read(_window, "_currentWorkspace")!, "FolderPath")!;
        var restored = (DockLayout)Invoke(Docking, "LoadAndApplyLayout", workspace)!;
        Check(restored.VisiblePanelIds?.Contains("workstreams") == true,
            "Workspace layout captured open Workstreams visibility before reset");
        Invoke(_window, "SetWorkstreamsPanelVisible", true, false);
        Invoke(_window, "ConfigureWorkstreamUi");
        await Ready();
        Check(!ReferenceEquals(Panel, oldPanel) && !ReferenceEquals(Catalog, oldCatalog) &&
            ReferenceEquals(Named<Button>("WorkstreamNavigationButton").DataContext, Panel),
            "Workspace configuration attaches fresh catalog and navigation binding");
        await Arrange();
        CheckWorkstreamsParent("LeftZonePanel");
        CheckVisibility(true);
        await Select("B");
        await Rename("B", "B fresh");
        await CheckLabels("B fresh");
        Check(oldNotifications == notificationsAfterReset, "Fresh catalog never notifies old content");
    }

    private async Task CheckLabels(string name) {
        await CheckNavigationLabels(name);
        var row = Row(Id("B"));
        Check(Equals(row.ToolTip, "Viewed workstream"), "Actual row viewed marker");
        Check(Descendants<Button>(row).Single().FontWeight == FontWeights.Bold, "Actual row selected weight");
    }

    private async Task CheckNavigationLabels(string name) {
        await Until(() => Named<TextBlock>("TranscriptTitleTextBlock").Text.StartsWith("Coordinator - "),
            "viewed coordinator title refresh");
        Check(Named<TextBlock>("TranscriptTitleTextBlock").Text.StartsWith("Coordinator - "),
            "Viewed coordinator title retains its prompt context after navigation/rename");
        CheckTitleTarget(Named<TextBlock>("TranscriptTitleTextBlock"), null);
        Check(Descendants<TextBlock>(Named<Button>("WorkstreamNavigationButton")).Any(text => text.Text == name),
            "Actual navigation chip binding: " + name);
        CheckAgentChips("B");
    }

    private void CheckAgentChips(string name) {
        var chips = Descendants<Button>(Named<ItemsControl>("InactiveAgentItemsControl"))
            .Where(button => button.DataContext?.GetType().FullName == "SquadDash.TranscriptThreadState")
            .ToArray();
        var ids = chips.Select(button => (string)Read(button.DataContext, "ThreadId")!).ToArray();
        Check(ids.Contains($"review-{name}-agent-1") && ids.Contains($"review-{name}-agent-2"),
            "Actual inactive agent-card chips belong to viewed workstream " + name);
        Check(ids.All(id => id.StartsWith($"review-{name}-agent-")),
            "Actual inactive agent-card chips exclude other workstreams");
        foreach (var chip in chips)
            Check(Descendants<TextBlock>(chip).Any(text => Equals(text.Text, Read(chip.DataContext, "ChipLabel"))) &&
                Equals(chip.ToolTip, Read(chip.DataContext, "ChipToolTip")), "Actual chip label/tooltip bindings");
    }

    private async Task UnloadedPaneRestoration() {
        var execution = ExecutionCoordinator;
        var executionDocument = Document(execution);
        var executionText = Text(execution);
        await Select("B");
        Check(Read(View, "IsExecutionOwned") is false, "B is a detached presentation, not execution hydration");
        Check(ReferenceEquals(Read(_window, "_selectedTranscriptThread"), ViewedCoordinator),
            "Unloaded row selects its coordinator in primary");
        Check(Text(ViewedCoordinator).Contains("PanelLifecycle / B"), "B history was really rendered");
        CheckPaneOrderAndWidths();
        await Select("C");
        Check(Text(ViewedCoordinator).Contains("PanelLifecycle / C"), "C history distinct from B");
        await Select("B");
        CheckPaneOrderAndWidths();
        Check(ReferenceEquals(execution, ExecutionCoordinator) &&
            ReferenceEquals(executionDocument, Document(execution)) && executionText == Text(execution),
            "Detached browsing cannot replace or mutate execution coordinator/document");
        Check(Equals(Read(Queue, "ExecutionWorkstreamId"), Id("A")), "Browsing does not change execution identity");
    }

    private async Task UnloadedCoordinatorFocus() {
        await Select("B");
        Check(ReferenceEquals(Read(_window, "_selectedTranscriptThread"), ViewedCoordinator),
            "Unloaded row selects its coordinator in primary");
        var box = (UIElement)Document(ViewedCoordinator).Parent;
        Check(box.IsKeyboardFocused,
            $"Unloaded coordinator gets focus (active={_window.IsActive}, focused={Keyboard.FocusedElement}, visible={box.IsVisible}, enabled={box.IsEnabled}, focusable={box.Focusable}, hitTest={box.IsHitTestVisible})");
        CheckFlash(Named<Border>("MainTranscriptBorder"));
        Check(Grid.GetColumn(Named<Border>("MainTranscriptBorder")) <
            Panes.Min(pane => Grid.GetColumn(Border(pane))), "Unloaded coordinator is far-left");
    }

    private void CheckPaneOrderAndWidths() {
        var panes = Panes.Where(pane => ThreadId(pane).StartsWith("review-B-agent-")).ToArray();
        Check(panes.Select(ThreadId).SequenceEqual(new[] { "review-B-agent-2", "review-B-agent-1" }),
            "Actual secondary pane list follows persisted order");
        var mainColumn = Grid.GetColumn(Named<Border>("MainTranscriptBorder"));
        Check(mainColumn < Grid.GetColumn(Border(panes[0])) &&
            Grid.GetColumn(Border(panes[0])) < Grid.GetColumn(Border(panes[1])), "Coordinator far-left; pane visual order");
        var columns = Named<Grid>("TranscriptPanelsGrid").ColumnDefinitions;
        foreach (var (pane, width) in panes.Zip(new[] { 1.5, 0.75 })) {
            Check(Math.Abs(columns[Grid.GetColumn(Border(pane))].Width.Value /
                columns[mainColumn].Width.Value - width) < 0.01, "Persisted pane width restored");
            Check(ReferenceEquals(Document(Thread(pane)), ((RichTextBox)Read(pane, "TranscriptBox")!).Document),
                "Pane uses the actual viewed agent document");
            Check(Text(Thread(pane)).Contains("PanelLifecycle / B"), "Restored pane renders saved transcript");
        }
        Check(panes.All(pane => ((TextBlock)Read(pane, "TitleBlock")!).Text.Contains("B")),
            "Actual restored pane titles belong to B");
    }

    private async Task SameViewSelection() {
        await Select("B");
        var view = View;
        var coordinator = ViewedCoordinator;
        var document = Document(coordinator);
        var panes = Panes;
        Named<Border>("MainTranscriptBorder").Effect = null;
        await Select("B");
        Check(ReferenceEquals(View, view) && ReferenceEquals(ViewedCoordinator, coordinator) &&
            ReferenceEquals(Document(ViewedCoordinator), document), "Same viewed row must preserve presentation/object/document");
        Check(Panes.SequenceEqual(panes), "Same viewed row must preserve pane objects");
        CheckFlash(Named<Border>("MainTranscriptBorder"));
        Check(((UIElement)document.Parent).IsKeyboardFocused,
            $"Same viewed coordinator refocuses (active={_window.IsActive}, focused={Keyboard.FocusedElement}, visible={((UIElement)document.Parent).IsVisible})");
    }

    private async Task LoadedRunningSelection() {
        await ReviewAction("StartA");
        var execution = ExecutionCoordinator;
        var document = Document(execution);
        await Select("B");
        CheckAgentChips("B");
        var runningPane = Panes.Single(pane => ReferenceEquals(Thread(pane), execution));
        var runningBorder = Border(runningPane);
        var box = (RichTextBox)Read(runningPane, "TranscriptBox")!;
        var before = Text(execution);
        var detached = ViewedCoordinator;
        var detachedText = Text(detached);
        await ReviewAction("EmitOutput");
        Check(Text(execution).Length > before.Length && Text(detached) == detachedText,
            "Production output belongs to execution, not detached viewed coordinator");
        runningBorder.Effect = null;
        await Select("A");
        CheckAgentChips("A");
        Check(ReferenceEquals(ViewedCoordinator, execution) && ReferenceEquals(document, Document(execution)),
            "Selecting loaded running coordinator reuses execution objects");
        Check(ReferenceEquals(Panes.SingleOrDefault(pane => ReferenceEquals(Thread(pane), execution)), runningPane),
            "Selecting loaded running coordinator preserves existing secondary entry/border");
        Check(ReferenceEquals(box.Document, document) && box.IsKeyboardFocused,
            "Loaded secondary document stays attached and gets keyboard focus");
        CheckFlash(runningBorder);
        Check(((TextBlock)Read(runningPane, "TitleBlock")!).Text.StartsWith("Coordinator - "),
            "Running-pane title retains coordinator context");
        CheckTitleTarget((TextBlock)Read(runningPane, "TitleBlock")!, null);
        Check(Descendants<TextBlock>(Named<Button>("WorkstreamNavigationButton")).Any(text => text.Text == "A"),
            "Navigation chip switches to loaded running workstream");
        Check(!Panes.Any(pane => ThreadId(pane).StartsWith("review-B-agent-")),
            "Old detached panes removed on loaded-running selection");
        Check(Panes.Count(pane => ThreadId(pane).StartsWith("review-A-agent-")) == 2,
            "Selected running workstream restores its own two saved panes");
        var view = View;
        await Select("A");
        Check(ReferenceEquals(View, view) && ReferenceEquals(Panes.Single(pane =>
            ReferenceEquals(Thread(pane), execution)), runningPane), "Repeated running row selection is nondestructive");
    }

    private async Task InlineRenameFocus() {
        await Select("B");
        var row = Row(Id("B"));
        Click(row.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Rename")));
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        var editor = Descendants<TextBox>(row).Single(box => box.IsVisible);
        Check(editor.IsKeyboardFocused, "Production inline rename owns focus");
        editor.Text = "B edited";
        await Select("B");
        Invoke(Queue, "NotifyQueueRestored");
        Check(editor.IsKeyboardFocused && editor.Text == "B edited" && Read(Panel, "IsRenaming") is true,
            "Selection/queue refresh does not steal or replace inline rename focus");
        Check(ReferenceEquals(editor, Descendants<TextBox>(row).Single(box => box.IsVisible)),
            "Inline editor is not reconstructed");
        Enter(editor);
        await CheckLabels("B edited");
    }

    private async Task Rename(string name, string replacement) {
        var row = Row(Id(name));
        Click(row.ContextMenu.Items.OfType<MenuItem>().Single(item => Equals(item.Header, "Rename")));
        await Dispatcher.InvokeAsync(() => { }, DispatcherPriority.ApplicationIdle);
        var editor = Descendants<TextBox>(row).Single(box => box.IsVisible);
        editor.Text = replacement;
        Enter(editor);
        await Dispatcher.InvokeAsync(() => _window.UpdateLayout(), DispatcherPriority.ApplicationIdle);
    }

    private static void Enter(TextBox editor) => editor.RaiseEvent(
        new KeyEventArgs(Keyboard.PrimaryDevice, PresentationSource.FromVisual(editor), 0, Key.Enter) {
            RoutedEvent = Keyboard.KeyDownEvent
        });

    private async Task ReviewAction(string action) {
        if (Read(_window, "_reviewControls") is null)
            Invoke(_window, "ShowWorkstreamReviewControls");
        var controls = (Panel)Read(_window, "_reviewControls")!;
        Click(controls.Children.OfType<Button>().Single(button => button.Tag?.ToString() == action));
        await Until(() => Read(_window, "_reviewActionPending") is false, "review action " + action);
        _window.Activate();
        await Dispatcher.InvokeAsync(() => _window.UpdateLayout(), DispatcherPriority.ApplicationIdle);
        if (action.StartsWith("Start"))
            Check(Read(_window, "_reviewCoordinatorActive") is true, "Review action actually started execution");
    }

    private async Task QueuedGlyphNotifications() {
        var rawQueue = Read(Queue, "Queue")!;
        var item = Activator.CreateInstance(Production.GetType("SquadDash.PromptQueueItem", true)!)!;
        Write(item, "Text", "UI notification fixture");
        Write(item, "TargetWorkstreamStableId", Id("A"));
        Invoke(rawQueue, "EnqueueItem", item);
        Invoke(Queue, "NotifyQueueRestored");
        var id = (string)Read(item, "Id")!;
        var tab = Named<Panel>("QueueTabStrip").Children.OfType<Border>().Single(tab => Equals(tab.Tag, id));
        var content = (StackPanel)tab.Child;
        var glyph = content.Children.OfType<FrameworkElement>().Single(child =>
            child.Tag?.GetType().FullName == "SquadDash.WorkstreamTargetPresentation");
        var label = content.Children.OfType<TextBlock>().Single();
        var menu = tab.ContextMenu;
        void CheckCreatedAndRefreshedGlyphsMatch() {
            var createdTab = (Border)Invoke(_window, "CreateQueueTab",
                id, label.Text, null, Invoke(Queue, "GetWorkstreams"))!;
            var createdContent = (StackPanel)createdTab.Child;
            var createdGlyph = createdContent.Children.OfType<FrameworkElement>().Single(child =>
                child.Tag?.GetType().FullName == "SquadDash.WorkstreamTargetPresentation");
            var createdLabel = createdContent.Children.OfType<TextBlock>().Single();
            Check(Equals(createdGlyph.Tag, glyph.Tag) &&
                createdGlyph.Visibility == glyph.Visibility && Equals(createdGlyph.ToolTip, glyph.ToolTip),
                "Creation and refresh use the same presentation, visibility and tooltip");
            Check(Equals(Read(glyph.Tag!, "ShowGlyph"), glyph.Visibility == Visibility.Visible) &&
                Equals(Read(glyph.Tag!, "ToolTip"), glyph.ToolTip),
                "Refresh keeps presentation tag synchronized with the visual");
            Check(createdContent.Children.IndexOf(createdGlyph) < createdContent.Children.IndexOf(createdLabel) &&
                createdGlyph.Margin == new Thickness(0, 0, 5, 0) &&
                createdGlyph.VerticalAlignment == VerticalAlignment.Center,
                "Creation preserves glyph ordering, spacing and alignment");
            createdLabel.FontSize = 20;
            Check(createdGlyph.Width == 20 && createdGlyph.Height == 20,
                "Created glyph retains live label font-size bindings");
        }
        Check(glyph.Visibility == Visibility.Collapsed, "Target A matches initially viewed A");
        CheckCreatedAndRefreshedGlyphsMatch();
        var targets = menu.Items.OfType<MenuItem>().Single(entry => Equals(entry.Header, "Target workstream"));
        Click(targets.Items.OfType<MenuItem>().Single(entry => Equals(entry.Tag, Id("B"))));
        Check(glyph.Visibility == Visibility.Visible, "Real target-menu click refreshes existing queue glyph");
        CheckCreatedAndRefreshedGlyphsMatch();
        Check(ReferenceEquals(tab.ContextMenu, menu) && content.Children.Contains(glyph),
            "Retarget notification preserves native menu and visual");
        await Select("B");
        tab = Named<Panel>("QueueTabStrip").Children.OfType<Border>()
            .Single(candidate => Equals(candidate.Tag, id));
        content = (StackPanel)tab.Child;
        glyph = content.Children.OfType<FrameworkElement>().Single(child =>
            child.Tag?.GetType().FullName == "SquadDash.WorkstreamTargetPresentation");
        label = content.Children.OfType<TextBlock>().Single();
        menu = tab.ContextMenu;
        Check(glyph.Visibility == Visibility.Collapsed, "Viewing target hides the target glyph");
        CheckCreatedAndRefreshedGlyphsMatch();
        await Rename("B", "B renamed");
        Check(Equals(glyph.ToolTip, "This prompt will run in the B renamed workstream."),
            "Production rename subscription refreshes existing tooltip");
        CheckCreatedAndRefreshedGlyphsMatch();
        foreach (var size in new[] { 12d, 18d, 22d }) {
            label.FontSize = size;
            await Dispatcher.InvokeAsync(() => _window.UpdateLayout(), DispatcherPriority.Render);
            Check(Math.Abs(glyph.Width - size) < 0.01 && Math.Abs(glyph.Height - size) < 0.01,
                "Actual tab glyph uses production font-size bindings");
            Check(content.Children.IndexOf(glyph) < content.Children.IndexOf(label), "Actual glyph left of label");
        }
        Func<string, Task> load = async target => {
            Check(glyph.Visibility == Visibility.Collapsed, "Running notification hides glyph before hydration/last-run");
            await (Task)Invoke(Read(_window, "_conversationManager")!, "LoadWorkstreamForExecutionAsync", target)!;
        };
        await (Task)Invoke(Queue, "BeginWorkstreamDispatchAsync", Id("B"), null, load)!;
        Invoke(Queue, "FinishWorkstreamDispatch", true, null);
        tab = Named<Panel>("QueueTabStrip").Children.OfType<Border>()
            .Single(candidate => Equals(candidate.Tag, id));
        content = (StackPanel)tab.Child;
        glyph = content.Children.OfType<FrameworkElement>().Single(child =>
            child.Tag?.GetType().FullName == "SquadDash.WorkstreamTargetPresentation");
        Check(Equals(Read(Queue, "LastRunWorkstreamId"), Id("B")) && glyph.Visibility == Visibility.Collapsed,
            "After running completes, glyph remains relative to viewed B");
        var manager = Read(_window, "_conversationManager")!;
        var store = Read(manager, "ConversationStore")!;
        var workspace = Read(Read(_window, "_currentWorkspace")!, "FolderPath")!;
        var presentationBeforeLastRunChange = glyph.Tag;
        Invoke(store, "SetRunIdentities", workspace, null, Id("A"));
        Invoke(Queue, "ConfigureWorkstreams", store, workspace, (Func<bool>)(() => true));
        Check(glyph.Visibility == Visibility.Collapsed &&
            !ReferenceEquals(glyph.Tag, presentationBeforeLastRunChange),
            "LastRunWorkstreamChanged refreshes the existing viewed-relative glyph");
        Write(item, "TargetWorkstreamStableId", Id("A"));
        Invoke(Queue, "NotifyQueueRestored");
        Check(glyph.Visibility == Visibility.Visible &&
            Equals(glyph.ToolTip, "This prompt will run in the A workstream."),
            "Restoration refreshes existing glyph and tooltip without test subscriptions");
        Check(ReferenceEquals(tab, Named<Panel>("QueueTabStrip").Children.OfType<Border>()
            .Single(candidate => Equals(candidate.Tag, id))), "Notifications preserve production tab object");
    }

    private async Task QueuedReviewDispatch() {
        var queue = Read(Queue, "Queue")!;
        var items = new[] { "B", "C" }.Select(name => {
            var item = Activator.CreateInstance(Production.GetType("SquadDash.PromptQueueItem", true)!)!;
            Write(item, "Text", "Stored target " + name);
            Write(item, "TargetWorkstreamStableId", Id(name));
            Write(item, "IsHeld", true);
            Write(item, "HoldReason", "review-only");
            Invoke(queue, "EnqueueItem", item);
            return item;
        }).ToArray();
        Invoke(Queue, "NotifyQueueRestored");
        await ReviewAction("DispatchFirstWaiting");
        Check(ReferenceEquals(Read(Read(_window, "_reviewDispatcher")!, "ActiveItem"), items[0]) &&
            Read(items[0], "IsClaimed") is true, "Production review button claims the actual first queued item");
        Check(Equals(Read(Queue, "RunningWorkstreamId"), Id("B")) &&
            Equals(Read(Queue, "ViewedWorkstreamId"), Id("A")), "Stored B target executes while A remains viewed");
        await ReviewAction("CompleteCoordinator");
        Check(Read(items[0], "IsClaimed") is true && Read(_window, "_reviewAgentActive") is true,
            "Coordinator completion retains queue claim through child finalization");
        await ReviewAction("CompleteAgent");
        Check(((IEnumerable)Read(queue, "Items")!).Cast<object>().SequenceEqual(new[] { items[1] }) &&
            Read(items[0], "IsClaimed") is false, "Production finalization consumes only the claimed item");
        Check(Read(Queue, "RunningWorkstreamId") is null && Equals(Read(Queue, "LastRunWorkstreamId"), Id("B")),
            "Production completion leaves B last-run and the remaining queue idle");
    }

    private static void Write(object instance, string name, object? value) =>
        instance.GetType().GetProperty(name, Members)!.SetValue(instance, value);

    // Capture the actual border effect during selection; slow layout may outlast the short flash.
    private void CheckFlash(Border border) => Check(_navigationFlashes.GetValueOrDefault(border) is {
        Color: var color, HasAnimatedProperties: true
    } && color == Colors.CornflowerBlue, "Production coordinator flash animation");

    private static IEnumerable<T> Descendants<T>(DependencyObject root) where T : DependencyObject {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(root); i++) {
            var child = VisualTreeHelper.GetChild(root, i);
            if (child is T match) yield return match;
            foreach (var nested in Descendants<T>(child)) yield return nested;
        }
    }
    private static async Task Until(Func<bool> predicate, string operation) {
        var elapsed = Stopwatch.StartNew();
        while (!predicate()) {
            if (elapsed.Elapsed > TimeSpan.FromSeconds(45))
                throw new TimeoutException(operation);
            await Task.Delay(20);
        }
    }

    internal static object? Read(object instance, string name) {
        var type = instance as Type ?? instance.GetType();
        return type.GetProperty(name, Members) is { } property
            ? property.GetValue(instance is Type ? null : instance)
            : (type.GetField(name, Members) ?? throw new MissingMemberException(type.FullName, name))
                .GetValue(instance is Type ? null : instance);
    }

    internal static object? Invoke(object instance, string name, params object?[] args) {
        var type = instance as Type ?? instance.GetType();
        var method = type.GetMethods(Members).Single(candidate => candidate.Name == name &&
            candidate.GetParameters().Length == args.Length &&
            candidate.GetParameters().Zip(args).All(pair => pair.Second is null ||
                pair.First.ParameterType.IsInstanceOfType(pair.Second)));
        return method.Invoke(instance is Type ? null : instance, args);
    }

    private static void Check(bool condition, string message) {
        if (!condition) throw new InvalidOperationException(message);
    }
}
