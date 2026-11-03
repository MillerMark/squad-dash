using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;
using System.Windows.Shell;
using System.Windows.Threading;

namespace SquadDash;

/// <summary>Modeless pop-up window that displays a single <see cref="InboxMessage"/>.</summary>
internal sealed class InboxMessageWindow : ChromedWindow
{
    public string MessageId { get; }
    public string? PlanGroupId => _message.ResolvePlanGroupId();
    public bool HasManualTestKitApprovalBinding => ManualTestKitApprovalBinding.Read(_message) is not null;

    private readonly Func<string, TaskItem?>? _lookupTask;
    private readonly Action<string, InboxMessage>? _attachSelectedTextToChat;
    private readonly Action<string, InboxMessage>? _attachSelectedTextToNewChat;
    private InboxMessage _message;
    private readonly FlowDocumentScrollViewer _bodyViewer;
    private FlowDocument? _renderedBody;
    private readonly MarkdownDetailStateStore _detailStateStore;
    private readonly List<FlowDocumentScrollViewer> _detailCopyViewers = [];
    private IDisposable? _selectionScope;
    private int _findIndex = -1;
    private readonly WrapPanel _attachmentsPanel;
    private readonly WrapPanel _navigationActionsPanel;
    private readonly WrapPanel _actionsPanel;
    private readonly Grid _rootGrid;
    private readonly ContentControl _preflightRecoveryHost;
    private DispatcherTimer? _preflightPollTimer;
    private DispatcherTimer? _relativeTimeTimer;
    private readonly Action? _onMarkedRead;
    private readonly Action? _onMarkedUnread;
    private readonly Action? _onRepliedInChat;
    private readonly Action<double>? _onFontSizeChanged;
    private readonly Action<InboxAttachment>? _openDecomposePlan;
    private readonly Action<string>? _openCommit;
    private readonly Action<string>? _openPlanByGroupId;
    private readonly Func<string, DecomposedTaskGroup?>? _resolvePlanGroupForThumbnail;
    private readonly Func<string, Dictionary<string, double>?>? _resolveLayoutNudgesForThumbnail;
    private readonly Func<string, bool>? _isPlanExecuted;
    private readonly string? _workspaceFolder;
    private readonly Func<string, string?>? _resolveMessageFilePath;
    private readonly Action<string>? _openInboxMessage;
    private readonly Func<string, Plan?>? _loadPlan;
    private readonly Action<string, PlanHumanReviewChecklistItem, bool>? _onHumanReviewSelectionChanged;
    private readonly Action<string, PlanHumanReviewChecklistItem, PlanHumanReviewItemResponse>? _onHumanReviewResponseChanged;
    private readonly Dictionary<string, Action<PlanHumanReviewItemResponse>> _humanReviewResponseSetters = new(StringComparer.Ordinal);
    private readonly PttTextBoxAttachment _pttAttachment;
    private double _bodyFontSize;
    private bool _markedRead;
    private readonly string? _planGroupId;
    private readonly Image _planThumbnailImage;
    private readonly TextBlock _planNotFoundLabel;
    private readonly Func<string, (ImageSource? Image, string Initial, Brush Accent)?>? _resolveAgentAvatar;
    private PlanThumbnailRenderer? _planThumbnailRenderer;
    private Action<ImageSource>? _planThumbnailImageUpdatedHandler;
    private bool _isClosed;

    public InboxMessageWindow(
        InboxMessage message,
        Func<InboxAction, InboxMessage, Task<bool>> onActionClicked,
        Func<string, TaskItem?>? lookupTask = null,
        Action<string, InboxMessage>? attachSelectedTextToChat = null,
        Action<string, InboxMessage>? attachSelectedTextToNewChat = null,
        Action? onMarkedRead = null,
        Action? onMarkedUnread = null,
        Action? onRepliedInChat = null,
        double initialFontSize = 14,
        Action<double>? onFontSizeChanged = null,
        Action<InboxAttachment>? openDecomposePlan = null,
        Action<string>? openCommit = null,
        Action<string>? openPlanByGroupId = null,
        Func<string, DecomposedTaskGroup?>? resolvePlanGroupForThumbnail = null,
        Func<string, Dictionary<string, double>?>? resolveLayoutNudgesForThumbnail = null,
        Func<string, bool>? isPlanExecuted = null,
        Func<string, (ImageSource? Image, string Initial, Brush Accent)?>? resolveAgentAvatar = null,
        string? workspaceFolder = null,
        Func<string, Plan?>? loadPlan = null,
        Action<string, PlanHumanReviewChecklistItem, bool>? onHumanReviewSelectionChanged = null,
        Action<string, PlanHumanReviewChecklistItem, PlanHumanReviewItemResponse>? onHumanReviewResponseChanged = null,
        Func<string, string?>? resolveMessageFilePath = null,
        Action<string>? openInboxMessage = null,
        MarkdownDetailStateStore? detailStateStore = null)
        : base(captionHeight: 28, resizeMode: ResizeMode.CanResize)
    {
        _detailStateStore = detailStateStore ?? new MarkdownDetailStateStore();
        _lookupTask             = lookupTask;
        _attachSelectedTextToChat = attachSelectedTextToChat;
        _attachSelectedTextToNewChat = attachSelectedTextToNewChat;
        _message                = message;
        _onMarkedRead           = onMarkedRead;
        _onMarkedUnread         = onMarkedUnread;
        _onRepliedInChat        = onRepliedInChat;
        _onFontSizeChanged      = onFontSizeChanged;
        _openDecomposePlan      = openDecomposePlan;
        _openCommit             = openCommit;
        _openPlanByGroupId      = openPlanByGroupId;
        _resolvePlanGroupForThumbnail = resolvePlanGroupForThumbnail;
        _resolveLayoutNudgesForThumbnail = resolveLayoutNudgesForThumbnail;
        _isPlanExecuted         = isPlanExecuted;
        _resolveAgentAvatar     = resolveAgentAvatar;
        _workspaceFolder        = workspaceFolder;
        _resolveMessageFilePath = resolveMessageFilePath;
        _openInboxMessage       = openInboxMessage;
        _loadPlan               = loadPlan;
        _onHumanReviewSelectionChanged = onHumanReviewSelectionChanged;
        _onHumanReviewResponseChanged = onHumanReviewResponseChanged;
        _pttAttachment = new PttTextBoxAttachment(() => new ApplicationSettingsStore().Load(), this, Dispatcher);
        _bodyFontSize           = initialFontSize > 0 ? initialFontSize : 14;
        MessageId               = message.Id;
        _planGroupId            = message.ResolvePlanGroupId();
        Title                   = message.Subject;
        SizeToContent           = SizeToContent.Manual;
        Width                   = 1312;
        Height                  = 825;
        MinWidth                = 400;
        MinHeight               = 300;
        Topmost                 = false;
        WindowStartupLocation   = WindowStartupLocation.CenterOwner;
        ShowInTaskbar           = true;

        SquadDashTrace.Write(TraceCategory.Inbox, $"InboxMessageWindow.ctor: msgId={message.Id} subject='{message.Subject}' attachments={message.Attachments.Count} actions={message.Actions.Count}");

        // Root grid: header / attachments / actions / thumbnail / body
        var root = new Grid();
        _rootGrid = root;
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });  // 0 header
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });  // 1 attachments
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });  // 2 actions
        root.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });  // 3 thumbnail
        root.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) }); // 4 body
        var outerBorder = ApplyOuterBorder();
        outerBorder.Child = root;

        // ── Header ────────────────────────────────────────────────────────────
        var headerDock = new DockPanel
        {
            Margin          = new Thickness(12, 10, 12, 6),
            LastChildFill   = true,
        };
        Grid.SetRow(headerDock, 0);
        root.Children.Add(headerDock);

        // "Close as Unread" button — docked to the right so subject text fills the rest
        var closeUnreadBtn = new Button
        {
            Content           = "Close as Unread",
            Padding           = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Top,
            Margin            = new Thickness(8, 0, 44, 0),
            ToolTip           = "Mark as unread and close",
        };
        closeUnreadBtn.SetResourceReference(Button.StyleProperty,    "FlatButtonStyle");
        closeUnreadBtn.SetResourceReference(Button.FontSizeProperty, "FontSizeSmall");
        WindowChrome.SetIsHitTestVisibleInChrome(closeUnreadBtn, true);
        closeUnreadBtn.Click += (_, _) => { _onMarkedUnread?.Invoke(); Close(); };
        DockPanel.SetDock(closeUnreadBtn, Dock.Right);
        headerDock.Children.Add(closeUnreadBtn);

        var replyInChatBtn = new Button
        {
            Content           = "Reply in Chat",
            Padding           = new Thickness(6, 2, 6, 2),
            VerticalAlignment = VerticalAlignment.Top,
            Margin            = new Thickness(0, 0, 8, 0),
            ToolTip           = "Attach this message to your next chat prompt",
        };
        replyInChatBtn.SetResourceReference(Button.StyleProperty,    "FlatButtonStyle");
        replyInChatBtn.SetResourceReference(Button.FontSizeProperty, "FontSizeSmall");
        WindowChrome.SetIsHitTestVisibleInChrome(replyInChatBtn, true);
        replyInChatBtn.Click += (_, _) => { _onRepliedInChat?.Invoke(); Close(); };
        DockPanel.SetDock(replyInChatBtn, Dock.Right);
        headerDock.Children.Add(replyInChatBtn);

        var copyMessageBtn = new CopyButton
        {
            CopyTooltip      = "Copy message",
            VerticalAlignment = VerticalAlignment.Top,
            Margin            = new Thickness(0, 0, 8, 0),
        };
        copyMessageBtn.SetResourceReference(CopyButton.FontSizeProperty, "FontSizeSmall");
        System.Windows.Automation.AutomationProperties.SetName(copyMessageBtn, "Copy message");
        WindowChrome.SetIsHitTestVisibleInChrome(copyMessageBtn, true);
        copyMessageBtn.CopyTextProvider = GetRenderedMessageText;
        DockPanel.SetDock(copyMessageBtn, Dock.Right);
        headerDock.Children.Add(copyMessageBtn);

        var headerPanel = new StackPanel
        {
            Orientation = Orientation.Vertical,
        };
        headerDock.Children.Add(headerPanel);

        var subjectLabel = new TextBlock
        {
            Text       = message.Subject,
            FontWeight = FontWeights.Bold,
            TextWrapping = TextWrapping.Wrap,
        };
        subjectLabel.SetResourceReference(TextBlock.FontSizeProperty,  "FontSizeNormal");
        subjectLabel.SetResourceReference(TextBlock.ForegroundProperty, "LabelText");
        var subjectContextMenu = new ContextMenu();
        subjectContextMenu.SetResourceReference(ContextMenu.StyleProperty, "ThemedContextMenuStyle");
        var copyInboxDetailsItem = new MenuItem { Header = "Copy Message Details" };
        copyInboxDetailsItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
        copyInboxDetailsItem.Click += (_, _) =>
        {
            var path = _resolveMessageFilePath?.Invoke(_message.Id);
            if (string.IsNullOrEmpty(path))
                path = string.IsNullOrEmpty(_workspaceFolder)
                    ? _message.Id + ".json"
                    : System.IO.Path.Combine(_workspaceFolder, ".squad", "inbox", _message.Id + ".json");

            var text = BuildInboxDetailsClipboardText(_message.Subject, path);
            try
            {
                Clipboard.SetText(text);
            }
            catch (System.Runtime.InteropServices.COMException ex)
            {
                SquadDashTrace.Write(TraceCategory.Inbox, $"Could not copy inbox details to the clipboard: {ex.Message}");
            }
        };
        subjectContextMenu.Items.Add(copyInboxDetailsItem);
        subjectLabel.ContextMenu = subjectContextMenu;
        // Reuse the native caption right-click hook without changing caption gestures.
        TitleLabel = subjectLabel;
        headerPanel.Children.Add(subjectLabel);

        var ts = StatusTimingPresentation.FormatRelativeTimestamp(message.Timestamp);
        var metaLabel = new TextBlock
        {
            Text   = $"{message.From} · {ts}",
            Margin = new Thickness(0, 2, 0, 0),
        };
        metaLabel.SetResourceReference(TextBlock.FontSizeProperty,   "FontSizeSmall");
        metaLabel.SetResourceReference(TextBlock.ForegroundProperty, "SubtleText");
        headerPanel.Children.Add(metaLabel);

        // Separator
        var sep = new Separator { Margin = new Thickness(0, 4, 0, 0) };
        headerPanel.Children.Add(sep);

        // ── Attachments ───────────────────────────────────────────────────────
        var visibleAttachments = message.Attachments
            .Where(DurableApprovalRequestManager.IsPresentationAttachment)
            .ToArray();
        var filteredAttachmentCount = visibleAttachments.Count(att =>
            !(att.Type == "decompose-plan" && !string.IsNullOrWhiteSpace(_planGroupId)));
        _attachmentsPanel = new WrapPanel
        {
            Margin      = new Thickness(12, 4, 12, 0),
            Orientation = Orientation.Horizontal,
            Visibility  = filteredAttachmentCount > 0 ? Visibility.Visible : Visibility.Collapsed,
        };
        Grid.SetRow(_attachmentsPanel, 1);
        root.Children.Add(_attachmentsPanel);

        foreach (var att in visibleAttachments)
        {
            if (att.Type == "decompose-plan" && !string.IsNullOrWhiteSpace(_planGroupId))
                continue;
            _attachmentsPanel.Children.Add(BuildAttachmentChip(
                att, this, _bodyFontSize, _lookupTask, openDecomposePlan, _openInboxMessage));
        }

        // ── Actions ───────────────────────────────────────────────────────────
        var actionRegion = new StackPanel();
        Grid.SetRow(actionRegion, 2);
        root.Children.Add(actionRegion);
        var planAlreadyExecuted = !string.IsNullOrWhiteSpace(_planGroupId) &&
            (_isPlanExecuted?.Invoke(_planGroupId) ?? false);

        _navigationActionsPanel = new WrapPanel
        {
            Margin      = new Thickness(12, 4, 12, 4),
            Orientation = Orientation.Horizontal,
            Visibility  = message.Actions.Any(IsNavigationAction)
                ? Visibility.Visible
                : Visibility.Collapsed,
        };
        actionRegion.Children.Add(_navigationActionsPanel);

        _actionsPanel = new WrapPanel
        {
            Margin      = new Thickness(12, 4, 12, 0),
            Orientation = Orientation.Horizontal,
            Visibility  = message.Actions.Any(action =>
                !IsNavigationAction(action) &&
                !(planAlreadyExecuted &&
                  string.Equals(action.RouteMode, DecomposePlanInbox.ActionRouteMode, StringComparison.OrdinalIgnoreCase)))
                ? Visibility.Visible
                : Visibility.Collapsed,
        };
        actionRegion.Children.Add(_actionsPanel);

        foreach (var action in message.Actions)
        {
            if (planAlreadyExecuted &&
                string.Equals(action.RouteMode, DecomposePlanInbox.ActionRouteMode, StringComparison.OrdinalIgnoreCase))
                continue;
            (IsNavigationAction(action) ? _navigationActionsPanel : _actionsPanel)
                .Children.Add(BuildActionButton(action, message, _bodyFontSize, onActionClicked));
        }

        _preflightRecoveryHost = new ContentControl
        {
            Visibility = Visibility.Collapsed,
            Margin = new Thickness(12, 2, 12, 4),
        };
        actionRegion.Children.Add(_preflightRecoveryHost);

        // ── Plan thumbnail ─────────────────────────────────────────────────────
        _planThumbnailImage = new Image
        {
            Stretch = Stretch.None,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };

        _planNotFoundLabel = new TextBlock
        {
            Text = "Plan not found",
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(8, 12, 8, 12),
            Visibility = Visibility.Collapsed,
        };
        _planNotFoundLabel.SetResourceReference(TextBlock.ForegroundProperty, "SubtleText");
        _planNotFoundLabel.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeNormal");

        var imageBorder = new Border
        {
            BorderThickness = new Thickness(1),
            Margin = new Thickness(1),
            Opacity = 0.75,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
        };
        imageBorder.SetResourceReference(Border.BorderBrushProperty, "DocumentLinkText");
        imageBorder.Child = _planThumbnailImage;

        var thumbnailContent = new Grid();
        thumbnailContent.Children.Add(imageBorder);
        thumbnailContent.Children.Add(_planNotFoundLabel);

        var thumbnailBorder = new Border
        {
            Margin = new Thickness(8, 2, 8, 2),
            Padding = new Thickness(8),
            BorderThickness = new Thickness(0),
            Child = thumbnailContent,
            Visibility = string.IsNullOrWhiteSpace(_planGroupId) ? Visibility.Collapsed : Visibility.Visible,
            Cursor = Cursors.Arrow,
        };
        thumbnailBorder.SetResourceReference(Border.BackgroundProperty, "WindowBackground");
        Grid.SetRow(thumbnailBorder, 3);
        root.Children.Add(thumbnailBorder);

        if (!string.IsNullOrWhiteSpace(_planGroupId))
        {
            _planThumbnailRenderer = new PlanThumbnailRenderer(Dispatcher, lineThicknessMultiplier: 2.0, resolveAgentAvatar: _resolveAgentAvatar);
            _planThumbnailImage.Source = _planThumbnailRenderer.CurrentImage;
            _planThumbnailImageUpdatedHandler = image =>
            {
                if (Dispatcher.CheckAccess())
                    _planThumbnailImage.Source = image;
                else
                    Dispatcher.BeginInvoke(DispatcherPriority.Render, () => _planThumbnailImage.Source = image);
            };
            _planThumbnailRenderer.ImageUpdated += _planThumbnailImageUpdatedHandler;

            imageBorder.Cursor = Cursors.Hand;
            imageBorder.ToolTip = ToolTipHelper.MakeThemedToolTip("Open plan viewer");
            imageBorder.MouseLeftButtonUp += (_, _) =>
            {
                if (!string.IsNullOrWhiteSpace(_planGroupId))
                {
                    _openPlanByGroupId?.Invoke(_planGroupId);
                    return;
                }

                var attachment = _message.ResolvePlanAttachment();
                if (attachment is not null)
                    _openDecomposePlan?.Invoke(attachment);
            };
            imageBorder.MouseEnter += (_, _) =>
            {
                imageBorder.BorderThickness = new Thickness(2);
                imageBorder.Margin = new Thickness(0);
                imageBorder.Opacity = 1.0;
            };
            imageBorder.MouseLeave += (_, _) =>
            {
                imageBorder.BorderThickness = new Thickness(1);
                imageBorder.Margin = new Thickness(1);
                imageBorder.Opacity = 0.75;
            };
        }

        // ── Body ──────────────────────────────────────────────────────────────
        var doc = BuildBodyDocument(message);
        _relativeTimeTimer = InboxRelativeTimePresenter.Attach(doc);

        _bodyViewer = new FlowDocumentScrollViewer
        {
            Margin                        = new Thickness(0),
            Padding                       = new Thickness(10, 8, 10, 8),
            VerticalAlignment             = VerticalAlignment.Stretch,
            HorizontalAlignment           = HorizontalAlignment.Stretch,
            // Auto shows a horizontal scrollbar only when content (e.g. a wide table)
            // genuinely overflows the viewport. Text paragraphs reflow normally.
            HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            Document                      = doc,
            Focusable                     = true,
        };

        _bodyViewer.PreviewKeyDown += (_, e) =>
        {
            // Allow nested TextBox controls (e.g., approval notes) to handle Home/End keys
            // for text editing rather than scrolling. Let the text box handle its own navigation.
            var focusedElement = Keyboard.FocusedElement;
            if (focusedElement is TextBox)
                return;

            var sv = FindScrollViewer(_bodyViewer);
            if (sv is null) return;
            switch (e.Key)
            {
                case Key.PageDown: sv.PageDown(); e.Handled = true; break;
                case Key.PageUp:   sv.PageUp();   e.Handled = true; break;
                case Key.Home:     sv.ScrollToTop();    e.Handled = true; break;
                case Key.End:      sv.ScrollToBottom(); e.Handled = true; break;
                case Key.Down:     sv.LineDown(); e.Handled = true; break;
                case Key.Up:       sv.LineUp();   e.Handled = true; break;
            }
        };

        // Default serialization cannot traverse nested documents or exclude collapsed bodies.
        DataObject.AddCopyingHandler(_bodyViewer, OnFlowDocumentCopying);
        _selectionScope = MarkdownVisibleContent.TrackSelections(_bodyViewer);

        _bodyViewer.PreviewMouseWheel += OnBodyViewerPreviewMouseWheel;
        Closed += (_, _) => _relativeTimeTimer?.Stop();

        var findBar = new DockPanel { Visibility = Visibility.Collapsed, Margin = new Thickness(8, 2, 8, 2) };
        var closeFind = new Button { Content = "Close", Margin = new Thickness(6, 0, 0, 0) };
        closeFind.Click += (_, _) => { findBar.Visibility = Visibility.Collapsed; _bodyViewer.Focus(); };
        DockPanel.SetDock(closeFind, Dock.Right);
        findBar.Children.Add(closeFind);
        var findInput = new TextBox { ToolTip = "Find visible text (Enter for next match, Escape to close)" };
        findInput.TextChanged += (_, _) => _findIndex = -1;
        findInput.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter)
            {
                var matches = MarkdownVisibleContent.FindAll(_bodyViewer.Document, findInput.Text).ToArray();
                if (matches.Length > 0)
                {
                    _findIndex = (_findIndex + 1) % matches.Length;
                    ClearBodySelections();
                    matches[_findIndex].Select(_bodyViewer);
                    findInput.Focus();
                }
                findInput.ToolTip = matches.Length == 0 ? "No visible matches." : "Enter for next visible match.";
                e.Handled = true;
            }
            else if (e.Key == Key.Escape)
            {
                findBar.Visibility = Visibility.Collapsed;
                _bodyViewer.Focus();
                e.Handled = true;
            }
        };
        findBar.Children.Add(findInput);
        void ShowFind()
        {
            findBar.Visibility = Visibility.Visible;
            findInput.Focus();
            findInput.SelectAll();
        }
        CommandManager.AddPreviewExecutedHandler(this, (_, e) =>
        {
            if (e.Command != ApplicationCommands.Find) return;
            ShowFind();
            e.Handled = true;
        });
        PreviewKeyDown += (_, e) =>
        {
            if (e.Key == Key.F && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
            {
                ShowFind();
                e.Handled = true;
                return;
            }
            if (_pttAttachment.HandlePreviewKeyDown(e, Keyboard.FocusedElement as TextBox))
                e.Handled = true;
        };
        PreviewKeyUp += (_, e) =>
        {
            if (_pttAttachment.HandlePreviewKeyUp(e))
                e.Handled = true;
        };
        var bodyLayout = new DockPanel();
        DockPanel.SetDock(findBar, Dock.Top);
        bodyLayout.Children.Add(findBar);
        bodyLayout.Children.Add(_bodyViewer);
        var bodyBorder = new Border
        {
            Margin = new Thickness(8, 6, 8, 8),
            Child  = bodyLayout,
        };
        bodyBorder.SetResourceReference(Border.BackgroundProperty, "InboxBodySurface");
        Grid.SetRow(bodyBorder, 4);
        root.Children.Add(bodyBorder);

        Loaded += (_, _) =>
        {
            SquadDashTrace.Write(TraceCategory.Inbox, $"InboxMessageWindow.Loaded: msgId={MessageId} ActualWidth={ActualWidth} ActualHeight={ActualHeight} bodyDocBlocks={_bodyViewer.Document?.Blocks.Count ?? -1}");
            RequestInitialPlanThumbnailRender();

            // Deferred mark-as-read: fire after 3 s of viewing OR on any downward scroll.
            if (_onMarkedRead is not null)
            {
                var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
                timer.Tick += (_, _) => { timer.Stop(); FireMarkRead(); };
                timer.Start();

                var sv = FindScrollViewer(_bodyViewer);
                if (sv is not null)
                    sv.ScrollChanged += (_, e) => { if (e.VerticalChange > 0) FireMarkRead(); };
            }

            // Set up the context menu after OnApplyTemplate so our assignment wins
            // over any default ContextMenu the FlowDocumentScrollViewer installs.
            if (_attachSelectedTextToChat is not null || _attachSelectedTextToNewChat is not null)
            {
                var contextMenu = new ContextMenu();
                contextMenu.Style = (Style)Application.Current.Resources["ThemedContextMenuStyle"];

                if (_attachSelectedTextToChat is not null)
                {
                    var attachMenuItem = new MenuItem { Header = "Add to Chat" };
                    attachMenuItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
                    attachMenuItem.Click += (_, _) =>
                    {
                        var text = MarkdownVisibleContent.GetSelectedText(_bodyViewer);
                        if (!string.IsNullOrEmpty(text))
                            _attachSelectedTextToChat(text, _message);
                    };
                    contextMenu.Items.Add(attachMenuItem);
                }

                if (_attachSelectedTextToNewChat is not null)
                {
                    var addToNewChatMenuItem = new MenuItem { Header = "Add to New Chat" };
                    addToNewChatMenuItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
                    addToNewChatMenuItem.Click += (_, _) =>
                    {
                        var text = MarkdownVisibleContent.GetSelectedText(_bodyViewer);
                        if (!string.IsNullOrEmpty(text))
                            _attachSelectedTextToNewChat(text, _message);
                    };
                    contextMenu.Items.Add(addToNewChatMenuItem);
                }

                var copyMenuItem = new MenuItem { Header = "Copy" };
                copyMenuItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
                copyMenuItem.Click += (_, _) =>
                {
                    TryCopyText(MarkdownVisibleContent.GetSelectedText(_bodyViewer));
                };
                contextMenu.Items.Add(copyMenuItem);

                _bodyViewer.ContextMenu = contextMenu;
                _bodyViewer.ContextMenuOpening += (_, e) =>
                {
                    if (string.IsNullOrEmpty(MarkdownVisibleContent.GetSelectedText(_bodyViewer)) &&
                        !IsHyperlinkContextMenuSource(e.OriginalSource))
                        e.Handled = true;
                };
                foreach (var viewer in _detailCopyViewers)
                    viewer.ContextMenu = contextMenu;
            }

            Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () => _bodyViewer.Focus());
        };

        Closed += (_, _) =>
        {
            _isClosed = true;
            DetachBodyDocument();
            DataObject.RemoveCopyingHandler(_bodyViewer, OnFlowDocumentCopying);
            _preflightPollTimer?.Stop();
            _preflightPollTimer = null;
            DisposePlanThumbnailRenderer();
            if (_pttAttachment.IsActive) _ = _pttAttachment.StopAsync();
            _pttAttachment.Dispose();
        };
    }

    private void RequestInitialPlanThumbnailRender()
    {
        RefreshPlanThumbnailForCurrentState();
    }

    private void RefreshPlanThumbnailForCurrentState()
    {
        if (string.IsNullOrWhiteSpace(_planGroupId))
            return;

        if (_isClosed || _planThumbnailRenderer is null)
            return;

        var group = _resolvePlanGroupForThumbnail?.Invoke(_planGroupId);
        if (group is null)
        {
            _planThumbnailImage.Visibility = Visibility.Collapsed;
            _planNotFoundLabel.Visibility = Visibility.Visible;
            return;
        }

        _planThumbnailImage.Visibility = Visibility.Visible;
        _planNotFoundLabel.Visibility = Visibility.Collapsed;
        var nudges = _resolveLayoutNudgesForThumbnail?.Invoke(_planGroupId);
        _ = _planThumbnailRenderer.RequestRenderAsync(group, nudges, CancellationToken.None);
    }

    private void DisposePlanThumbnailRenderer()
    {
        if (_planThumbnailRenderer is null)
            return;

        if (_planThumbnailImageUpdatedHandler is not null)
            _planThumbnailRenderer.ImageUpdated -= _planThumbnailImageUpdatedHandler;
        _planThumbnailImageUpdatedHandler = null;
        _planThumbnailRenderer.Dispose();
        _planThumbnailRenderer = null;
    }

    /// <summary>Shows a persistent, contextual recovery card for a blocked plan action.</summary>
    internal void ShowPlanPreflightRecovery(
        PlanPreflightBlockedException exception,
        Func<Task<bool>> retry,
        Action viewChanges,
        Func<Task<bool>>? isWorkspaceClean = null,
        Func<Task<IReadOnlyList<string>?>>? getDirtyPaths = null)
    {
        _preflightPollTimer?.Stop();
        var content = PlanPreflightRecoveryContent.From(exception);
        _actionsPanel.IsEnabled = false;

        var stack = new StackPanel();
        var title = new TextBlock
        {
            Text = content.Title,
            FontWeight = FontWeights.SemiBold,
        };
        title.SetResourceReference(TextBlock.ForegroundProperty, "PlanPreflightWarningText");
        title.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeNormal");
        stack.Children.Add(title);

        var summary = new TextBlock
        {
            Text = content.Summary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 4, 0, 6),
        };
        summary.SetResourceReference(TextBlock.ForegroundProperty, "PlanPreflightWarningText");
        summary.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeBody");
        stack.Children.Add(summary);

        var files = new TextBlock
        {
            Text = content.ChangedFilesSummary,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6),
        };
        files.SetResourceReference(TextBlock.ForegroundProperty, "PlanPreflightWarningText");
        files.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeBody");
        files.Visibility = string.IsNullOrWhiteSpace(content.ChangedFilesSummary)
            ? Visibility.Collapsed
            : Visibility.Visible;
        stack.Children.Add(files);

        var detailText = new TextBlock
        {
            Text = content.TechnicalDetails,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(8, 4, 0, 6),
        };
        var details = new Expander
        {
            Header = "Technical details",
            Content = detailText,
            Margin = new Thickness(0, 0, 0, 6),
        };
        details.SetResourceReference(Expander.ForegroundProperty, "PlanPreflightWarningText");
        if (TryFindResource("ThemedExpanderStyle") is Style expanderStyle)
            details.Style = expanderStyle;
        stack.Children.Add(details);

        var readiness = new TextBlock
        {
            Text = content.RecoveryGuidance,
            TextWrapping = TextWrapping.Wrap,
            Margin = new Thickness(0, 0, 0, 6),
        };
        readiness.SetResourceReference(TextBlock.ForegroundProperty, "PlanPreflightWarningText");
        readiness.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeSmall");
        stack.Children.Add(readiness);

        var buttons = new WrapPanel { Orientation = Orientation.Horizontal };
        var viewButton = BuildRecoveryButton("View Changes");
        var copyButton = new CopyButton
        {
            CopyTooltip = "Copy details",
            Margin = new Thickness(0, 0, 8, 0),
            Padding = new Thickness(10, 4, 10, 4),
            MinHeight = 28,
            Cursor = Cursors.Hand,
        };
        if (TryFindResource("QuickReplyButtonStyle") is Style copyButtonStyle)
            copyButton.Style = copyButtonStyle;
        copyButton.SetResourceReference(Button.BackgroundProperty, "QuickReplySurface");
        copyButton.SetResourceReference(Button.ForegroundProperty, "QuickReplyText");
        copyButton.SetResourceReference(Button.BorderBrushProperty, "QuickReplyBorder");
        var retryButton = BuildRecoveryButton(exception.RequiresRepositoryInitialization
            ? "Initialize repository and start plan"
            : "Retry");
        var dismissButton = BuildRecoveryButton("Keep Plan Pending");
        if (!exception.RequiresRepositoryInitialization)
            buttons.Children.Add(viewButton);
        buttons.Children.Add(copyButton);
        buttons.Children.Add(retryButton);
        buttons.Children.Add(dismissButton);
        stack.Children.Add(buttons);

        viewButton.Click += (_, _) => viewChanges();
        copyButton.CopyAction = async () =>
        {
            var result = await ClipboardUtilities.SetTextAsync(content.ClipboardText);
            if (result.Succeeded)
                readiness.Text = "Details copied to the clipboard.";
            return result;
        };
        retryButton.Click += async (_, _) =>
        {
            buttons.IsEnabled = false;
            readiness.Text = exception.RequiresRepositoryInitialization
                ? "Initializing the repository…"
                : "Checking the workspace and retrying…";
            try
            {
                if (await retry())
                    return;
                buttons.IsEnabled = true;
                readiness.Text = exception.RequiresRepositoryInitialization
                    ? "The repository was not initialized. Review the transcript and try again."
                    : "The plan did not start. Review the workspace and retry.";
            }
            catch (Exception ex)
            {
                buttons.IsEnabled = true;
                readiness.Text = "Retry failed. Review the error details and try again.";
                SquadDashTrace.Write(TraceCategory.General, $"Inbox plan retry failed: {ex}");
            }
        };
        dismissButton.Click += (_, _) => ClearPlanPreflightRecovery();

        var card = new Border
        {
            Child = stack,
            CornerRadius = new CornerRadius(10),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(12, 10, 12, 10),
        };
        card.SetResourceReference(Border.BackgroundProperty, "PlanPreflightWarningSurface");
        card.SetResourceReference(Border.BorderBrushProperty, "PlanPreflightWarningBorder");
        _preflightRecoveryHost.Content = card;
        _preflightRecoveryHost.Visibility = Visibility.Visible;

        if (isWorkspaceClean is not null && !exception.RequiresRepositoryInitialization)
        {
            var pollInFlight = false;
            _preflightPollTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1.5) };
            _preflightPollTimer.Tick += async (_, _) =>
            {
                if (pollInFlight) return;
                pollInFlight = true;
                try
                {
                    IReadOnlyList<string>? currentDirtyPaths = null;
                    if (getDirtyPaths is not null)
                    {
                        currentDirtyPaths = await getDirtyPaths();
                        if (currentDirtyPaths is not null)
                        {
                            var refreshedContent = PlanPreflightRecoveryContent.TryRefreshFromDirtyPaths(
                                exception,
                                currentDirtyPaths,
                                PlanPreflightRecoveryContent.From);
                            if (refreshedContent is not null)
                            {
                                content = refreshedContent;
                                summary.Text = content.Summary;
                                files.Text = content.ChangedFilesSummary;
                                files.Visibility = string.IsNullOrWhiteSpace(content.ChangedFilesSummary)
                                    ? Visibility.Collapsed
                                    : Visibility.Visible;
                                detailText.Text = content.TechnicalDetails;
                            }
                        }
                    }
                    var clean = currentDirtyPaths is not null
                        ? currentDirtyPaths.Count == 0
                        : await isWorkspaceClean();
                    if (!clean) return;
                    _preflightPollTimer?.Stop();
                    readiness.Text = "Workspace is clean. Retry is ready.";
                    retryButton.FontWeight = FontWeights.SemiBold;
                }
                catch { /* A failed readiness probe leaves the recovery card unchanged. */ }
                finally { pollInFlight = false; }
            };
            _preflightPollTimer.Start();
        }

        Button BuildRecoveryButton(string label)
        {
            var button = new Button
            {
                Content = label,
                Margin = new Thickness(0, 0, 8, 0),
                Padding = new Thickness(10, 4, 10, 4),
                MinHeight = 28,
                Cursor = Cursors.Hand,
            };
            if (TryFindResource("QuickReplyButtonStyle") is Style style)
                button.Style = style;
            button.SetResourceReference(Button.BackgroundProperty, "QuickReplySurface");
            button.SetResourceReference(Button.ForegroundProperty, "QuickReplyText");
            button.SetResourceReference(Button.BorderBrushProperty, "QuickReplyBorder");
            return button;
        }
    }

    private void ClearPlanPreflightRecovery()
    {
        _preflightPollTimer?.Stop();
        _preflightPollTimer = null;
        _preflightRecoveryHost.Content = null;
        _preflightRecoveryHost.Visibility = Visibility.Collapsed;
        _actionsPanel.IsEnabled = true;
    }

    private void FireMarkRead()
    {
        if (_markedRead) return;
        _markedRead = true;
        _onMarkedRead?.Invoke();
    }

    private void OnBodyViewerPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (!Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            // FlowDocumentScrollViewer's default wheel handling scrolls only a small fixed
            // increment (roughly a third of a line per notch), which feels sluggish. Scroll
            // the inner ScrollViewer by a full three lines per notch, matching standard WPF
            // ScrollViewer behavior, scaled to the current body font size.
            var sv = FindScrollViewer(_bodyViewer);
            if (sv is null) return;

            const int linesPerNotch = 3;
            var lineHeight = _bodyFontSize * 1.4;
            var notches    = e.Delta / 120.0;
            var deltaPx    = notches * linesPerNotch * lineHeight;
            sv.ScrollToVerticalOffset(sv.VerticalOffset - deltaPx);
            e.Handled = true;
            return;
        }
        e.Handled = true;

        const double step = 1.0;
        const double min  = 9.0;
        const double max  = 28.0;
        _bodyFontSize = Math.Clamp(_bodyFontSize + (e.Delta > 0 ? step : -step), min, max);

        if (_bodyViewer.Document is not null)
            RebuildDocument();
        ApplyInteractiveFontSize(_actionsPanel, _attachmentsPanel, _bodyFontSize);
        foreach (var linkText in _navigationActionsPanel.Children.OfType<TextBlock>())
            linkText.FontSize = _bodyFontSize;

        _onFontSizeChanged?.Invoke(_bodyFontSize);
    }

    private void RebuildDocument()
    {
        var doc = BuildBodyDocument(_message);
        _relativeTimeTimer?.Stop();
        _relativeTimeTimer = InboxRelativeTimePresenter.Attach(doc);
        _bodyViewer.Document = doc;
        _selectionScope = MarkdownVisibleContent.TrackSelections(_bodyViewer);
    }

    private FlowDocument BuildBodyDocument(InboxMessage message)
    {
        DetachBodyDocument();
        _humanReviewResponseSetters.Clear();
        var document = BuildRenderedBodyDocument(message, _bodyFontSize, _workspaceFolder, _detailStateStore,
            _loadPlan, OpenInlineBodyLink, _openCommit, _openDecomposePlan,
            _onHumanReviewSelectionChanged, _onHumanReviewResponseChanged, _humanReviewResponseSetters);
        _renderedBody = document;
        MarkdownVisibleContent.State(document).VisibilityChanged += OnDetailVisibilityChanged;
        foreach (var (_, viewer) in MarkdownVisibleContent.Documents(document, visibleOnly: false))
        {
            if (viewer is null) continue;
            DataObject.AddCopyingHandler(viewer, OnFlowDocumentCopying);
            if (_bodyViewer?.ContextMenu is { } menu)
                viewer.ContextMenu = menu;
            _detailCopyViewers.Add(viewer);
        }
        AttachBodyLinkCopyMenus(document, _workspaceFolder);
        return document;
    }

    private static FlowDocument BuildRenderedBodyDocument(
        InboxMessage message, double fontSize, string? workspaceFolder, MarkdownDetailStateStore stateStore,
        Func<string, Plan?>? loadPlan, Action<string>? onLinkClicked, Action<string>? openCommit,
        Action<InboxAttachment>? openPlan,
        Action<string, PlanHumanReviewChecklistItem, bool>? onSelectionChanged,
        Action<string, PlanHumanReviewChecklistItem, PlanHumanReviewItemResponse>? onResponseChanged = null,
        IDictionary<string, Action<PlanHumanReviewItemResponse>>? responseSetters = null)
    {
        var body = message.Body ?? string.Empty;
        var binding = ManualTestKitApprovalBinding.Read(message);
        var planId = message.ResolvePlanGroupId();
        var plan = string.IsNullOrWhiteSpace(planId) ? null : loadPlan?.Invoke(planId);
        var gateIds = DurableApprovalRequestManager.ReadState(message)?.ActiveGateIds
            ?? binding?.GateIds
            ?? [];
        var gates = plan?.ApprovalGates
            .Where(gate => gateIds.Contains(gate.GateId, StringComparer.Ordinal))
            .ToArray()
            ?? [];
        IReadOnlyList<PlanHumanReviewChecklistItem> checklist = plan is null
            ? []
            : PlanHumanReviewChecklist.Build(plan, gates);
        body = ManualTestKitChecklistComposer.Compose(body, checklist);

        var document = MarkdownFlowDocumentBuilder.BuildInbox(
            body,
            fontSize,
            onLinkClicked,
            CreateDetailStateContext(message, workspaceFolder, stateStore));
        InboxCommitLinkPresenter.Attach(document, openCommit);
        InboxPlanLinkPresenter.Attach(document, message, openPlan);

        if (plan is not null && (onResponseChanged is not null || onSelectionChanged is not null))
        {
            InboxApprovalChecklistPresenter.Attach(
                document,
                checklist,
                (item, response) =>
                {
                    if (onResponseChanged is not null)
                    {
                        onResponseChanged(plan.PlanId, item, response);
                        return;
                    }
                    onSelectionChanged?.Invoke(plan.PlanId, item, response.IsApproved == true);
                },
                fontSize,
                isEnabled: gates.All(gate => gate.Status == PlanGateStatus.AwaitingApproval),
                responseSetters);
        }

        return document;
    }

    internal void SetHumanReviewChecklistResponse(
        string planId,
        PlanHumanReviewChecklistItem item,
        PlanHumanReviewItemResponse response)
    {
        if (!string.Equals(PlanGroupId, planId, StringComparison.Ordinal))
            return;

        void Apply()
        {
            if (_humanReviewResponseSetters.TryGetValue(
                    InboxApprovalChecklistPresenter.BuildResponseKey(item),
                    out var setter))
                setter(response);
        }

        if (Dispatcher.CheckAccess())
            Apply();
        else
            Dispatcher.BeginInvoke(DispatcherPriority.Background, (Action)Apply);
    }

    internal string GetRenderedMessageText() => BuildMessageClipboardText(_message, _bodyViewer.Document);

    internal int CountVisibleBodyMatches(string query)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(query);
        return FindTextInRange(_bodyViewer.Document, query) is null ? 0 : 1;
    }

    internal static MarkdownDetailStateContext? CreateDetailStateContext(
        InboxMessage message, string? workspaceFolder, MarkdownDetailStateStore store)
    {
        if (string.IsNullOrWhiteSpace(workspaceFolder))
        {
            SquadDashTrace.Write("MarkdownDetail", "Inbox has no workspace identity; detail state is view-local.");
            return null;
        }
        return new(MarkdownDetailIdentity.ForInboxMessage(workspaceFolder, message.Id), store);
    }

    internal static string BuildMessageClipboardText(InboxMessage message, FlowDocument document) =>
        !string.IsNullOrWhiteSpace(message.Body) ? MarkdownVisibleContent.GetText(document) : message.Subject;

    internal static string BuildStoredMessageVisibleText(InboxMessage message, string? workspaceFolder,
        Func<string, Plan?>? loadPlan = null, MarkdownDetailStateStore? detailStateStore = null)
    {
        var document = BuildRenderedBodyDocument(message, 14, workspaceFolder,
            detailStateStore ?? new MarkdownDetailStateStore(), loadPlan, _ => { }, _ => { }, _ => { },
            (_, _, _) => { });
        DispatcherTimer? timer = null;
        try
        {
            timer = InboxRelativeTimePresenter.Attach(document);
            return BuildMessageClipboardText(message, document);
        }
        finally
        {
            timer?.Stop();
            MarkdownVisibleContent.Detach(document);
        }
    }

    private void ClearBodySelections()
    {
        var document = _bodyViewer.Document;
        _bodyViewer.Selection?.Select(document.ContentStart, document.ContentStart);
        MarkdownVisibleContent.ClearSelections(document);
    }

    private void OnDetailVisibilityChanged()
    {
        ClearBodySelections();
        _findIndex = -1;
    }

    private void DetachBodyDocument()
    {
        _selectionScope?.Dispose();
        _selectionScope = null;
        foreach (var viewer in _detailCopyViewers)
        {
            DataObject.RemoveCopyingHandler(viewer, OnFlowDocumentCopying);
            viewer.ContextMenu = null;
        }
        _detailCopyViewers.Clear();
        if (_renderedBody is not null)
            MarkdownVisibleContent.Detach(_renderedBody);
        _renderedBody = null;
        _findIndex = -1;
    }

    internal static string BuildInboxDetailsClipboardText(string subject, string filePath) =>
        $"Subject: {subject}{Environment.NewLine}File: {filePath}";

    internal static void AttachBodyLinkCopyMenus(FlowDocument document, string? workspaceFolder)
    {
        foreach (var hyperlink in EnumerateHyperlinks(document))
        {
            if (hyperlink.Tag is not string target ||
                InboxLinkCopyTargetResolver.Resolve(target, workspaceFolder) is not { } copyTarget)
                continue;

            var contextMenu = new ContextMenu();
            contextMenu.SetResourceReference(ContextMenu.StyleProperty, "ThemedContextMenuStyle");
            var copyItem = new MenuItem { Header = copyTarget.MenuLabel };
            copyItem.SetResourceReference(MenuItem.StyleProperty, "ThemedMenuItemStyle");
            copyItem.Click += (_, _) => TryCopyText(copyTarget.ClipboardText);
            contextMenu.Items.Add(copyItem);
            hyperlink.ContextMenu = contextMenu;
        }
    }

    private static bool IsHyperlinkContextMenuSource(object? source)
    {
        var current = source as DependencyObject;
        while (current is not null)
        {
            if (current is Hyperlink { ContextMenu: not null })
                return true;
            current = LogicalTreeHelper.GetParent(current);
        }
        return false;
    }

    private static IEnumerable<Hyperlink> EnumerateHyperlinks(FlowDocument document)
    {
        foreach (var (child, _) in MarkdownVisibleContent.Documents(document, visibleOnly: false))
        foreach (var block in child.Blocks)
            foreach (var link in EnumerateHyperlinks(block))
                yield return link;
    }

    private static IEnumerable<Hyperlink> EnumerateHyperlinks(Block block)
    {
        switch (block)
        {
            case BlockUIContainer container:
                foreach (var text in MarkdownVisibleContent.TextBlocks(container.Child))
                    foreach (var inline in text.Inlines)
                        foreach (var link in EnumerateHyperlinks(inline))
                            yield return link;
                break;
            case Paragraph paragraph:
                foreach (var inline in paragraph.Inlines)
                    foreach (var link in EnumerateHyperlinks(inline))
                        yield return link;
                break;
            case Section section:
                foreach (var child in section.Blocks)
                    foreach (var link in EnumerateHyperlinks(child))
                        yield return link;
                break;
            case List list:
                foreach (var item in list.ListItems)
                    foreach (var child in item.Blocks)
                        foreach (var link in EnumerateHyperlinks(child))
                            yield return link;
                break;
            case Table table:
                foreach (var group in table.RowGroups)
                    foreach (var row in group.Rows)
                        foreach (var cell in row.Cells)
                            foreach (var child in cell.Blocks)
                                foreach (var link in EnumerateHyperlinks(child))
                                    yield return link;
                break;
        }
    }

    private static IEnumerable<Hyperlink> EnumerateHyperlinks(Inline inline)
    {
        if (inline is Hyperlink hyperlink)
        {
            yield return hyperlink;
            yield break;
        }

        if (inline is AnchoredBlock anchoredBlock)
        {
            foreach (var child in anchoredBlock.Blocks)
                foreach (var link in EnumerateHyperlinks(child))
                    yield return link;
            yield break;
        }

        if (inline is not Span span)
            yield break;
        foreach (var child in span.Inlines)
            foreach (var link in EnumerateHyperlinks(child))
                yield return link;
    }

    internal void OpenInlineBodyLink(string target)
    {
        const string pathPrefix = "app://open-path:";
        try
        {
            if (string.Equals(
                    target,
                    DurableApprovalRequestManager.ApprovalRunbookLink,
                    StringComparison.OrdinalIgnoreCase))
            {
                OpenApprovalRunbook();
                return;
            }

            if (target.StartsWith(pathPrefix, StringComparison.OrdinalIgnoreCase))
            {
                var rawPath = Uri.UnescapeDataString(target[pathPrefix.Length..]).Trim();
                if (string.IsNullOrWhiteSpace(rawPath))
                    return;

                var expanded = Environment.ExpandEnvironmentVariables(rawPath);
                var resolved = System.IO.Path.IsPathRooted(expanded)
                    ? System.IO.Path.GetFullPath(expanded)
                    : System.IO.Path.GetFullPath(System.IO.Path.Combine(
                        _workspaceFolder ?? Environment.CurrentDirectory,
                        expanded));
                if (!File.Exists(resolved) && !Directory.Exists(resolved))
                {
                    UIErrorHelper.ShowWarning("Open Failed", $"The linked file or folder was not found:\n{resolved}");
                    return;
                }

                if (File.Exists(resolved) && resolved.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                    MarkdownDocumentWindow.Show(this, System.IO.Path.GetFileName(resolved), resolved);
                else
                    Process.Start(new ProcessStartInfo(resolved) { UseShellExecute = true });
                return;
            }

            if (target.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
                target.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            SquadDashTrace.Write("Shell", $"Inbox body link open failed: {ex.Message}");
            UIErrorHelper.ShowWarning("Open Failed", $"Could not open the linked target:\n{ex.Message}");
        }
    }

    private void OpenApprovalRunbook()
    {
        var runbook = _message.Attachments.FirstOrDefault(attachment =>
            string.Equals(
                attachment.Type,
                DurableApprovalRequestManager.RunbookAttachmentType,
                StringComparison.OrdinalIgnoreCase));
        if (runbook is null)
        {
            UIErrorHelper.ShowWarning(
                "Validation Instructions",
                "The validation runbook is not available for this approval request.");
            return;
        }

        if (!string.IsNullOrWhiteSpace(runbook.Path))
        {
            var expanded = Environment.ExpandEnvironmentVariables(runbook.Path);
            var resolved = System.IO.Path.IsPathRooted(expanded)
                ? System.IO.Path.GetFullPath(expanded)
                : System.IO.Path.GetFullPath(System.IO.Path.Combine(
                    _workspaceFolder ?? Environment.CurrentDirectory,
                    expanded));
            if (!File.Exists(resolved) && !Directory.Exists(resolved))
            {
                UIErrorHelper.ShowWarning(
                    "Open Failed",
                    $"The validation runbook was not found:\n{resolved}");
                return;
            }

            if (File.Exists(resolved) && resolved.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                MarkdownDocumentWindow.Show(this, System.IO.Path.GetFileName(resolved), resolved);
            else
                Process.Start(new ProcessStartInfo(resolved) { UseShellExecute = true });
            return;
        }

        if (!string.IsNullOrWhiteSpace(runbook.InboxMessageId) && _openInboxMessage is not null)
        {
            _openInboxMessage(runbook.InboxMessageId);
            return;
        }

        if (!string.IsNullOrWhiteSpace(runbook.Content))
        {
            MarkdownDocumentWindow.ShowContent(this, runbook.Label, runbook.Content);
            return;
        }

        UIErrorHelper.ShowWarning(
            "Validation Instructions",
            "The validation runbook reference is incomplete.");
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        for (int i = 0; i < System.Windows.Media.VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = System.Windows.Media.VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer sv) return sv;
            var found = FindScrollViewer(child);
            if (found is not null) return found;
        }
        return null;
    }

    private void OnFlowDocumentCopying(object sender, DataObjectCopyingEventArgs e)
        => CopyVisibleSelection(_bodyViewer, e);

    internal static void CopyVisibleSelection(FlowDocumentScrollViewer viewer, DataObjectCopyingEventArgs e,
        Action<string>? setClipboard = null)
    {
        e.CancelCommand();
        e.Handled = true;
        TryCopyText(MarkdownVisibleContent.GetSelectedText(viewer), setClipboard);
    }

    internal static bool TryCopyText(string text, Action<string>? setClipboard = null)
    {
        if (string.IsNullOrEmpty(text))
            return false;
        try
        {
            (setClipboard ?? Clipboard.SetText)(text);
            return true;
        }
        catch (System.Runtime.InteropServices.ExternalException ex)
        {
            SquadDashTrace.Write(TraceCategory.Inbox, $"Clipboard is busy; copy was cancelled: {ex.Message}");
            System.Media.SystemSounds.Exclamation.Play();
            return false;
        }
    }

    internal static FrameworkElement BuildActionButton(
        InboxAction action,
        InboxMessage msg,
        double fontSize,
        Func<InboxAction, InboxMessage, Task<bool>> onActionClicked)
    {
        if (string.Equals(
                action.RouteMode,
                DecomposePlanInbox.RecoveryEvidenceRouteMode,
                StringComparison.OrdinalIgnoreCase))
        {
            var link = new Hyperlink(new Run(action.Label))
            {
                Cursor = Cursors.Hand,
                ToolTip = ToolTipHelper.MakeThemedToolTip(
                    string.IsNullOrWhiteSpace(action.Hint)
                        ? "Review repository changes"
                        : action.Hint),
            };
            link.SetResourceReference(TextElement.ForegroundProperty, "DocumentLinkText");
            link.Click += async (_, _) => await onActionClicked(action, msg);
            var text = new TextBlock
            {
                Margin = new Thickness(0, 5, 14, 8),
                FontSize = fontSize,
                VerticalAlignment = VerticalAlignment.Center,
            };
            text.Inlines.Add(link);
            return text;
        }

        var isDraft = string.Equals(action.RouteMode, "draft", StringComparison.OrdinalIgnoreCase);
        var btn = new Button
        {
            Content         = isDraft ? $"✏️ {action.Label}" : action.Label,
            Margin          = new Thickness(0, 0, 8, 8),
            Padding         = new Thickness(10, 4, 10, 4),
            BorderThickness = new Thickness(1),
            Cursor          = Cursors.Hand,
            MinHeight       = 28,
            FontSize        = fontSize,
        };
        if (Application.Current.TryFindResource("QuickReplyButtonStyle") is Style qrStyle)
            btn.Style = qrStyle;
        btn.SetResourceReference(Button.BackgroundProperty,   "QuickReplySurface");
        btn.SetResourceReference(Button.ForegroundProperty,   "QuickReplyText");
        btn.SetResourceReference(Button.BorderBrushProperty,  "QuickReplyBorder");

        // Show hint as a tooltip. For routeMode "done" with no hint, use a sensible default.
        var hint = action.Hint;
        if (string.IsNullOrWhiteSpace(hint) &&
            string.Equals(action.RouteMode, InboxAction.HostCommandRouteMode, StringComparison.OrdinalIgnoreCase) &&
            !string.IsNullOrWhiteSpace(action.HostCommand?.Command))
            hint = $"Runs SquadDash host command: {action.HostCommand.Command}";
        if (string.IsNullOrWhiteSpace(hint) &&
            string.Equals(action.RouteMode, "done", StringComparison.OrdinalIgnoreCase))
            hint = "Acknowledge — no action will be taken";
        if (!string.IsNullOrWhiteSpace(hint))
            btn.ToolTip = ToolTipHelper.MakeThemedToolTip(hint);

        bool alreadyUsed = msg.UsedActions.Contains(action.Label);
        if (alreadyUsed)
            btn.IsEnabled = false;

        btn.Click += async (_, _) =>
        {
            if (!btn.IsEnabled)
                return;
            // Host-owned plan actions close/archive the message on success. Keep them enabled
            // when validation or branch setup fails so the user can correct the issue and retry.
            if (!IsNavigationAction(action) &&
                !string.Equals(action.RouteMode, DecomposePlanInbox.ActionRouteMode, StringComparison.OrdinalIgnoreCase))
                btn.IsEnabled = false;
            var succeeded = false;
            try
            {
                succeeded = await onActionClicked(action, msg);
            }
            finally
            {
                if (string.Equals(action.RouteMode, InboxAction.HostCommandRouteMode, StringComparison.OrdinalIgnoreCase))
                    btn.IsEnabled = !succeeded && !msg.UsedActions.Contains(action.Label);
            }
        };

        return btn;
    }

    private static bool IsNavigationAction(InboxAction action) =>
        string.Equals(
            action.RouteMode,
            DecomposePlanInbox.RecoveryEvidenceRouteMode,
            StringComparison.OrdinalIgnoreCase) ||
        string.Equals(
            action.RouteMode,
            DurableApprovalRequestManager.ApprovalReviewRouteMode,
            StringComparison.OrdinalIgnoreCase);

    private static string GetPriorityLabel(string emoji) => emoji switch {
        "🔴" => "High Priority",
        "🟡" => "Mid Priority",
        "🟢" => "Low Priority",
        _    => "Unknown Priority",
    };

    private static UIElement BuildAttachmentChip(
        InboxAttachment att,
        Window? owner,
        double fontSize,
        Func<string, TaskItem?>? lookupTask = null,
        Action<InboxAttachment>? openDecomposePlan = null,
        Action<string>? openInboxMessage = null)
    {
        var icon = att.Type switch
        {
            "url"      => "🔗",
            "file"     => "📄",
            "image"    => "🖼",
            "task-ref" => "✅",
            "text"     => "📝",
            "inbox-message-ref" => "📖",
            "decompose-plan" => "🗺",
            _          => "📎",
        };

        var chip = new Border
        {
            Margin          = new Thickness(0, 0, 4, 4),
            Padding         = new Thickness(6, 2, 6, 2),
            CornerRadius    = new CornerRadius(4),
            BorderThickness = new Thickness(1),
            Cursor          = Cursors.Hand,
        };
        chip.SetResourceReference(Border.BackgroundProperty,  "InputSurface");
        chip.SetResourceReference(Border.BorderBrushProperty, "InputBorder");

        var label = new TextBlock
        {
            Text         = $"{icon} {att.Label}",
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxWidth     = 160,
            FontSize     = fontSize,
        };
        label.SetResourceReference(TextBlock.ForegroundProperty, "LabelText");
        chip.Child = label;

        switch (att.Type)
        {
            case "inbox-message-ref":
                if (openInboxMessage is not null && !string.IsNullOrWhiteSpace(att.InboxMessageId))
                {
                    chip.ToolTip = ToolTipHelper.MakeThemedToolTip("Open the authoritative validation runbook");
                    chip.MouseLeftButtonUp += (_, _) => openInboxMessage(att.InboxMessageId);
                }
                break;

            case "decompose-plan":
                if (openDecomposePlan is not null)
                {
                    chip.ToolTip = ToolTipHelper.MakeThemedToolTip("Open the task dependency graph");
                    chip.MouseLeftButtonUp += (_, _) => openDecomposePlan(att);
                }
                break;

            case "url":
                if (att.Href is not null)
                    chip.MouseLeftButtonUp += (_, _) =>
                    {
                        try { Process.Start(new ProcessStartInfo(att.Href) { UseShellExecute = true }); }
                        catch (Exception ex)
                        {
                            SquadDashTrace.Write("Shell", $"Open failed: {ex.Message}");
                            UIErrorHelper.ShowWarning("Open Failed", $"Could not open:\n{ex.Message}");
                        }
                    };
                break;

            case "file":
            {
                var resolved = System.IO.Path.GetFullPath(att.Path!);
                chip.MouseLeftButtonUp += (_, _) =>
                {
                    try
                    {
                        if (resolved.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
                            MarkdownDocumentWindow.Show(owner, att.Label, resolved);
                        else
                            Process.Start(new ProcessStartInfo(resolved) { UseShellExecute = true });
                    }
                    catch (Exception ex)
                    {
                        SquadDashTrace.Write("Shell", $"Open failed: {ex.Message}");
                        UIErrorHelper.ShowWarning("Open Failed", $"Could not open:\n{ex.Message}");
                    }
                };
                break;
            }

            case "image":
            {
                string? imagePath = att.Path is not null ? System.IO.Path.GetFullPath(att.Path) : null;
                string? imageHref = att.Href;
                chip.MouseLeftButtonUp += (_, _) =>
                {
                    try
                    {
                        Uri? uri = imagePath is not null ? new Uri(imagePath) :
                                   imageHref is not null ? new Uri(imageHref) : null;
                        if (uri is null) return;

                        if (imagePath is not null && !File.Exists(imagePath))
                        {
                            UIErrorHelper.ShowWarning(att.Label, $"Image not found:\n{imagePath}");
                            return;
                        }

                        var bmp = new BitmapImage(uri);
                        var img = new System.Windows.Controls.Image
                        {
                            Source  = bmp,
                            Stretch = System.Windows.Media.Stretch.Uniform,
                            Margin  = new Thickness(8),
                        };
                        var win = new Window
                        {
                            Title         = att.Label,
                            Content       = img,
                            Width         = Math.Min(bmp.PixelWidth  > 0 ? bmp.PixelWidth  + 32 : 800, SystemParameters.PrimaryScreenWidth  * 0.9),
                            Height        = Math.Min(bmp.PixelHeight > 0 ? bmp.PixelHeight + 56 : 600, SystemParameters.PrimaryScreenHeight * 0.9),
                            Owner         = owner,
                            WindowStartupLocation = WindowStartupLocation.CenterOwner,
                        };
                        win.Show();
                    }
                    catch (Exception ex)
                    {
                        UIErrorHelper.ShowError(att.Label, ex.Message);
                    }
                };
                break;
            }

            case "task-ref":
            {
                chip.ToolTip = ToolTipHelper.MakeThemedToolTip($"Task: {att.TaskId}");
                chip.Cursor  = Cursors.Hand;
                if (lookupTask is not null && att.TaskId is not null)
                {
                    chip.MouseLeftButtonUp += (_, _) =>
                    {
                        try
                        {
                            var task = lookupTask(att.TaskId);
                            if (task is null)
                            {
                                MessageBox.Show($"Task not found: {att.TaskId}", att.Label,
                                    MessageBoxButton.OK, MessageBoxImage.Information);
                                return;
                            }

                            var status   = task.IsChecked ? "✅ Done" : "⬜ Open";
                            var priority = $"{task.Emoji} {GetPriorityLabel(task.Emoji)}";
                            var owner    = task.Owner is not null ? $"\nOwner: {task.Owner}" : "";
                            var desc     = task.Description is not null ? $"\n\n{task.Description}" : "";
                            MessageBox.Show(
                                $"{status}  |  {priority}{owner}\n\n{task.Text}{desc}",
                                att.Label,
                                MessageBoxButton.OK,
                                MessageBoxImage.None);
                        }
                        catch (Exception ex)
                        {
                            SquadDashTrace.Write("Shell", $"Open failed: {ex.Message}");
                            UIErrorHelper.ShowWarning("Open Failed", $"Could not open:\n{ex.Message}");
                        }
                    };
                }
                break;
            }

            case "text":
                chip.MouseLeftButtonUp += (_, _) =>
                {
                    var excerptText = att.Content;
                    SquadDashTrace.Write(TraceCategory.Inbox, $"InboxMessageWindow.AttachmentChip.Click: type=text label='{att.Label}' contentLen={excerptText?.Length ?? 0} excerptPreview='{excerptText?[..Math.Min(80, excerptText?.Length ?? 0)]}'");
                    if (!string.IsNullOrWhiteSpace(excerptText) && owner is InboxMessageWindow inboxWin)
                    {
                        SquadDashTrace.Write(TraceCategory.Inbox, "InboxMessageWindow.AttachmentChip.Click: owner is InboxMessageWindow — calling SelectAndScrollToText");
                        try
                        {
                            if (inboxWin.SelectAndScrollToText(excerptText))
                                return;

                            SquadDashTrace.Write(TraceCategory.Inbox, "InboxMessageWindow.AttachmentChip.Click: text not found in body — opening inline content viewer");
                            MarkdownDocumentWindow.ShowContent(owner, att.Label, excerptText);
                        }
                        catch (Exception ex)
                        {
                            SquadDashTrace.Write(TraceCategory.Inbox, $"InboxMessageWindow.AttachmentChip.Click: text attachment open threw: {ex.Message}");
                            UIErrorHelper.ShowWarning("Open Failed", $"Could not open:\n{ex.Message}");
                        }
                    }
                    else
                    {
                        SquadDashTrace.Write(TraceCategory.Inbox, $"InboxMessageWindow.AttachmentChip.Click: fallback — owner is not InboxMessageWindow (type={owner?.GetType().Name ?? "null"}) or excerptText is empty — opening MarkdownDocumentWindow");
                        try { MarkdownDocumentWindow.ShowContent(owner, att.Label, excerptText ?? ""); }
                        catch (Exception ex)
                        {
                            SquadDashTrace.Write("Shell", $"Open failed: {ex.Message}");
                            UIErrorHelper.ShowWarning("Open Failed", $"Could not open:\n{ex.Message}");
                        }
                    }
                };
                break;
        }

        return chip;
    }

    /// <summary>
    /// Selects the specified text in the body viewer and scrolls it into view.
    /// Used when clicking on an inbox-excerpt attachment to highlight the referenced text.
    /// </summary>
    /// <summary>
    /// Rebuilds the FlowDocument body with fresh theme brushes.
    /// Call this whenever the application theme switches.
    /// </summary>
    public void NotifyThemeChanged()
    {
        NotifyAppearanceChanged();
    }

    public void NotifyAppearanceChanged()
    {
        RebuildDocument();
        RefreshPlanThumbnailForCurrentState();
    }

    public void NotifyPlanProgressChanged(string planGroupId)
    {
        if (_isClosed || string.IsNullOrWhiteSpace(_planGroupId))
            return;

        if (!string.Equals(_planGroupId, planGroupId, StringComparison.Ordinal))
            return;

        RefreshPlanThumbnailForCurrentState();
    }

    public bool SelectAndScrollToText(string excerptText)
    {
        SquadDashTrace.Write(TraceCategory.Inbox, $"InboxMessageWindow.SelectAndScrollToText: called for msgId={MessageId} excerptLen={excerptText.Length} excerpt='{excerptText[..Math.Min(80, excerptText.Length)]}'");

        if (string.IsNullOrWhiteSpace(excerptText))
        {
            SquadDashTrace.Write(TraceCategory.Inbox, "InboxMessageWindow.SelectAndScrollToText: EARLY EXIT — excerpt text is null or whitespace");
            return false;
        }

        var doc = _bodyViewer.Document;
        if (doc is null)
        {
            SquadDashTrace.Write(TraceCategory.Inbox, "InboxMessageWindow.SelectAndScrollToText: EARLY EXIT — _bodyViewer.Document is null");
            return false;
        }

        var match = FindTextInRange(doc, excerptText);
        if (match is null)
        {
            SquadDashTrace.Write(TraceCategory.Inbox, $"InboxMessageWindow.SelectAndScrollToText: text NOT found in document via FindTextInRange — excerptText='{excerptText}'");
            return false;
        }
        ClearBodySelections();
        match.Select(_bodyViewer);
        return true;
    }

    internal static MarkdownVisibleContent.Match? FindTextInRange(FlowDocument document, string searchText) =>
        MarkdownVisibleContent.Find(document, searchText);

    // ── Approval update flow ─────────────────────────────────────────────────

    private Border? _approvalUpdatingOverlay;
    private TextBlock? _approvalUpdatingSpinner;

    internal bool IsApprovalUpdateInProgress =>
        _approvalUpdatingOverlay?.Visibility == Visibility.Visible;

    internal bool AreDecisionActionsEnabled => _actionsPanel.IsEnabled;

    internal void SetDecisionActionsEnabled(bool isEnabled) =>
        _actionsPanel.IsEnabled = isEnabled;

    /// <summary>
    /// Shows a compact spinner overlay and disables all action buttons.
    /// Call when the host begins updating the approval message content.
    /// </summary>
    internal void BeginApprovalUpdate()
    {
        foreach (var child in _actionsPanel.Children)
        {
            if (child is Button btn)
                btn.IsEnabled = false;
        }

        if (_approvalUpdatingOverlay is null)
        {
            var panel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 6, 8, 6),
            };
            var spinner = new TextBlock
            {
                Text = "⟳",
                FontSize = _bodyFontSize + 2,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 8, 0),
                RenderTransformOrigin = new Point(0.5, 0.5),
                RenderTransform = new RotateTransform(),
            };
            _approvalUpdatingSpinner = spinner;
            spinner.SetResourceReference(TextBlock.ForegroundProperty, "SubtleText");
            panel.Children.Add(spinner);
            var label = new TextBlock
            {
                Text = "Updating approval request…",
                FontSize = _bodyFontSize,
                VerticalAlignment = VerticalAlignment.Center,
            };
            label.SetResourceReference(TextBlock.ForegroundProperty, "LabelText");
            panel.Children.Add(label);

            _approvalUpdatingOverlay = new Border
            {
                Child = panel,
                CornerRadius = new CornerRadius(6),
                Margin = new Thickness(12, 4, 12, 4),
            };
            _approvalUpdatingOverlay.SetResourceReference(Border.BackgroundProperty, "CardSurface");
        }

        _approvalUpdatingOverlay.Visibility = Visibility.Visible;
        AttachApprovalUpdatingOverlay(_rootGrid, _approvalUpdatingOverlay);
        if (_approvalUpdatingSpinner?.RenderTransform is RotateTransform rotation)
        {
            rotation.BeginAnimation(
                RotateTransform.AngleProperty,
                new DoubleAnimation(0, 360, TimeSpan.FromMilliseconds(850))
                {
                    RepeatBehavior = RepeatBehavior.Forever,
                });
        }
    }

    /// <summary>
    /// Places the approval-update overlay in the message layout's action row. The Window content
    /// is a chrome overlay Grid, so callers must use the retained message-layout root rather than
    /// infer its type by walking or casting <see cref="ContentControl.Content"/>.
    /// </summary>
    internal static void AttachApprovalUpdatingOverlay(Grid messageLayoutRoot, Border overlay)
    {
        ArgumentNullException.ThrowIfNull(messageLayoutRoot);
        ArgumentNullException.ThrowIfNull(overlay);
        if (messageLayoutRoot.Children.Contains(overlay))
            return;

        Grid.SetRow(overlay, 2);
        messageLayoutRoot.Children.Add(overlay);
    }

    /// <summary>Keeps Inbox actions and attachment labels aligned with the message body zoom.</summary>
    internal static void ApplyInteractiveFontSize(
        WrapPanel actionsPanel,
        WrapPanel attachmentsPanel,
        double fontSize)
    {
        foreach (var button in actionsPanel.Children.OfType<Button>())
            button.FontSize = fontSize;
        foreach (var label in attachmentsPanel.Children
                     .OfType<Border>()
                     .Select(border => border.Child)
                     .OfType<TextBlock>())
            label.FontSize = fontSize;
    }

    /// <summary>
    /// Replaces the body content and action buttons after an atomic update.
    /// Hides the spinner overlay and re-enables actions.
    /// </summary>
    internal void CompleteApprovalUpdate(
        InboxMessage updatedMessage,
        Func<InboxAction, InboxMessage, Task<bool>> onActionClicked)
    {
        _message = updatedMessage;
        var bodyScrollViewer = FindScrollViewer(_bodyViewer);
        var verticalOffset = bodyScrollViewer?.VerticalOffset;
        // Replace body document
        var doc = BuildBodyDocument(updatedMessage);
        _relativeTimeTimer?.Stop();
        _relativeTimeTimer = InboxRelativeTimePresenter.Attach(doc);
        _bodyViewer.Document = doc;
        _selectionScope = MarkdownVisibleContent.TrackSelections(_bodyViewer);
        if (verticalOffset is { } offset)
        {
            Dispatcher.BeginInvoke(
                System.Windows.Threading.DispatcherPriority.Loaded,
                () => FindScrollViewer(_bodyViewer)?.ScrollToVerticalOffset(offset));
        }

        // Keep navigation links on their own row above the decision buttons.
        _navigationActionsPanel.Children.Clear();
        _actionsPanel.Children.Clear();
        var planAlreadyExecuted = !string.IsNullOrWhiteSpace(_planGroupId) &&
            (_isPlanExecuted?.Invoke(_planGroupId) ?? false);
        foreach (var action in updatedMessage.Actions)
        {
            if (planAlreadyExecuted &&
                string.Equals(action.RouteMode, DecomposePlanInbox.ActionRouteMode, StringComparison.OrdinalIgnoreCase))
                continue;
            (IsNavigationAction(action) ? _navigationActionsPanel : _actionsPanel)
                .Children.Add(BuildActionButton(action, updatedMessage, _bodyFontSize, onActionClicked));
        }
        _navigationActionsPanel.Visibility = updatedMessage.Actions.Any(IsNavigationAction)
            ? Visibility.Visible
            : Visibility.Collapsed;
        _actionsPanel.Visibility = updatedMessage.Actions.Any(action =>
            !IsNavigationAction(action) &&
            !(planAlreadyExecuted &&
              string.Equals(action.RouteMode, DecomposePlanInbox.ActionRouteMode, StringComparison.OrdinalIgnoreCase)))
            ? Visibility.Visible
            : Visibility.Collapsed;

        // Hide overlay
        if (_approvalUpdatingOverlay is not null)
            _approvalUpdatingOverlay.Visibility = Visibility.Collapsed;
        if (_approvalUpdatingSpinner?.RenderTransform is RotateTransform rotation)
            rotation.BeginAnimation(RotateTransform.AngleProperty, null);

        Title = updatedMessage.Subject;
    }
}
