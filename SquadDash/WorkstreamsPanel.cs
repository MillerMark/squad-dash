using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Threading;

namespace SquadDash;

internal sealed class WorkstreamsPanel : DockPanel, INotifyPropertyChanged, IDisposable {
    private readonly WorkstreamCatalogController _catalog;
    private readonly Action<Exception> _report;
    private readonly Func<string, bool> _confirm;
    private readonly Action<string> _deleted;
    private readonly StackPanel _rows = new();
    private readonly Dictionary<string, (Border Row, Button Select, TextBox Editor, ActivitySpinner Spinner)> _controls = new();
    private string? _editingId;
    private string? _runningId;
    private ISpinnerActivitySource? _activity;
    private bool _disposed;
    public event PropertyChangedEventHandler? PropertyChanged;
    public string ViewedName => _catalog.Workstreams.FirstOrDefault(stream => stream.StableId == _catalog.ViewedId)?.DisplayName ?? "";
    internal bool IsRenaming => _editingId is not null;

    internal WorkstreamsPanel(WorkstreamCatalogController catalog, Action<Exception> report,
        Func<string, bool> confirm, Action<string> deleted) {
        _catalog = catalog;
        _report = report;
        _confirm = confirm;
        _deleted = deleted;
        LastChildFill = true;
        var create = new Button { Name = "NewWorkstreamButton", Content = "New workstream…", Margin = new Thickness(0, 6, 0, 8) };
        create.SetResourceReference(StyleProperty, "ThemedButtonStyle");
        create.SetResourceReference(Control.FontSizeProperty, "FontSizeBody");
        create.Click += (_, _) => CreateWorkstream();
        SetDock(create, Dock.Top);
        Children.Add(create);
        Children.Add(new ScrollViewer { Content = _rows, VerticalScrollBarVisibility = ScrollBarVisibility.Auto });
        _catalog.Changed += Refresh;
        Refresh();
    }

    internal void SetActivity(string? runningId, ISpinnerActivitySource activity) {
        _runningId = runningId;
        _activity = activity;
        foreach (var (id, controls) in _controls)
            controls.Spinner.DataContext = id == runningId ? activity : null;
    }

    private void Refresh() {
        if (_disposed) return;
        var streams = _catalog.Workstreams;
        foreach (var id in _controls.Keys.Except(streams.Select(stream => stream.StableId)).ToArray()) {
            _rows.Children.Remove(_controls[id].Row);
            _controls.Remove(id);
            if (_editingId == id) _editingId = null;
        }
        for (var index = 0; index < streams.Count; index++) {
            var stream = streams[index];
            if (!_controls.TryGetValue(stream.StableId, out var controls)) {
                var id = stream.StableId;
                var select = new Button { HorizontalContentAlignment = HorizontalAlignment.Left };
                select.SetResourceReference(StyleProperty, "ThemedButtonStyle");
                select.SetResourceReference(Control.FontSizeProperty, "FontSizeBody");
                select.Click += (_, _) => SelectWorkstream(id);
                var editor = new TextBox { Name = "WorkstreamNameEditor", Visibility = Visibility.Collapsed, MinWidth = 150 };
                editor.SetResourceReference(Control.ForegroundProperty, "LabelText");
                editor.SetResourceReference(Control.BackgroundProperty, "InputSurface");
                editor.SetResourceReference(Control.FontSizeProperty, "FontSizeBody");
                editor.KeyDown += (_, e) => {
                    if (e.Key == Key.Enter) { CommitRename(id); e.Handled = true; }
                    if (e.Key == Key.Escape) { EndRename(); e.Handled = true; }
                };
                editor.LostKeyboardFocus += (_, _) => {
                    if (_editingId == id) CommitRename(id);
                };
                var spinner = new ActivitySpinner();
                spinner.SetResourceReference(ActivitySpinner.FontSizeProperty, "FontSizeSmall");
                var line = new DockPanel();
                SetDock(spinner, Dock.Left);
                line.Children.Add(spinner);
                var content = new Grid();
                content.Children.Add(select);
                content.Children.Add(editor);
                line.Children.Add(content);
                var row = new Border { Child = line, Margin = new Thickness(0, 2, 0, 2), Tag = id };
                var menu = new ContextMenu();
                menu.SetResourceReference(StyleProperty, "ThemedContextMenuStyle");
                var rename = new MenuItem { Header = "Rename" };
                rename.SetResourceReference(StyleProperty, "ThemedMenuItemStyle");
                rename.Click += (_, _) => BeginRename(id, isNew: false);
                var delete = new MenuItem { Header = "Delete workstream…" };
                delete.SetResourceReference(StyleProperty, "ThemedMenuItemStyle");
                delete.Click += (_, _) => Execute(() => {
                    if (_catalog.Delete(id, _confirm)) _deleted(id);
                });
                menu.Items.Add(rename);
                menu.Items.Add(delete);
                row.ContextMenu = menu;
                controls = (row, select, editor, spinner);
                _controls.Add(id, controls);
                _rows.Children.Insert(index, row);
            }
            // Do not detach an active editor when a running/queue/rename notification arrives.
            if (_editingId is null && _rows.Children.IndexOf(controls.Row) != index) {
                _rows.Children.Remove(controls.Row);
                _rows.Children.Insert(index, controls.Row);
            }
            controls.Select.Content = new TextBlock {
                Text = stream.StableId == _catalog.ViewedId ? $"✓ {stream.DisplayName}" : stream.DisplayName
            };
            controls.Select.FontWeight = stream.StableId == _catalog.ViewedId ? FontWeights.Bold : FontWeights.Normal;
            controls.Row.ToolTip = stream.StableId == _catalog.ViewedId ? "Viewed workstream" : "View workstream";
        }
        // Always reapply current activity state to all spinners after refresh, ensuring
        // any newly created spinners get the correct DataContext binding (fixes spinner
        // visibility inconsistency in single-workstream scenarios due to timing races).
        foreach (var (id, controls) in _controls)
            controls.Spinner.DataContext = id == _runningId ? _activity : null;
        PropertyChanged?.Invoke(this, new(nameof(ViewedName)));
    }

    internal void SelectWorkstream(string id) => Execute(() => _catalog.Select(id));

    internal void CreateWorkstream() => Execute(() => {
        var stream = _catalog.CreateForTarget(null);
        BeginRename(stream.StableId, isNew: true);
    });

    internal void BeginRename(string id, bool isNew) {
        if (_disposed) return;
        EndRename();
        Refresh();
        if (!_controls.TryGetValue(id, out var controls)) return;
        _editingId = id;
        controls.Editor.Text = isNew ? WorkstreamCatalogController.NewNamePlaceholder :
            _catalog.Workstreams.Single(stream => stream.StableId == id).DisplayName;
        controls.Select.Visibility = Visibility.Collapsed;
        controls.Editor.Visibility = Visibility.Visible;
        Dispatcher.BeginInvoke(DispatcherPriority.Background, () => {
            if (_disposed || _editingId != id) return;
            controls.Editor.BringIntoView();
            controls.Editor.Focus();
            Keyboard.Focus(controls.Editor);
            controls.Editor.SelectAll();
        });
    }

    private void CommitRename(string id) {
        if (_editingId != id) return;
        // Clear editing identity before raising catalog notifications or opening an error dialog.
        _editingId = null;
        if (Execute(() => _catalog.Rename(id, _controls[id].Editor.Text))) {
            _controls[id].Editor.Visibility = Visibility.Collapsed;
            _controls[id].Select.Visibility = Visibility.Visible;
            Refresh();
        }
        else {
            _editingId = id;
            Dispatcher.BeginInvoke(DispatcherPriority.Background, () => {
                if (!_disposed && _editingId == id) _controls[id].Editor.Focus();
            });
        }
    }

    private void EndRename() {
        var id = _editingId;
        _editingId = null;
        if (id is not null && _controls.TryGetValue(id, out var controls)) {
            controls.Editor.Visibility = Visibility.Collapsed;
            controls.Select.Visibility = Visibility.Visible;
        }
    }

    private bool Execute(Action action) {
        try { action(); return true; }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.IO.IOException or UnauthorizedAccessException) {
            _report(ex);
            return false;
        }
    }

    public void Dispose() {
        _disposed = true;
        _catalog.Changed -= Refresh;
        EndRename();
        foreach (var controls in _controls.Values) controls.Spinner.DataContext = null;
    }
}
