using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace SquadDash.Tests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[NonParallelizable]
internal sealed class NotesOpeningModeTests
{
    [Test]
    public void MainWindow_NewNoteLaunches_OpenWithSourceVisibleForLocalAndShared()
    {
        var source = ReadSource("MainWindow.xaml.cs");
        var localBody = ExtractMethodBody(source, "private void CreateNewNote()");
        var sharedBody = ExtractMethodBody(source, "private void CreateNewSharedNote()");

        Assert.Multiple(() =>
        {
            Assert.That(localBody, Does.Contain("showSource: true"));
            Assert.That(localBody, Does.Contain("autoSave: true"));
            Assert.That(localBody, Does.Contain("noteContext: new NoteEditContext(")
                .And.Contain("InitialTitle: note.Title")
                .And.Contain("OnTitleCommit: newTitle => RenameNote(note, newTitle)"));

            Assert.That(sharedBody, Does.Contain("showSource: true"));
            Assert.That(sharedBody, Does.Contain("autoSave: true"));
            Assert.That(sharedBody, Does.Contain("noteContext: new NoteEditContext(")
                .And.Contain("InitialTitle: note.Title")
                .And.Contain("OnTitleCommit: newTitle => RenameNote(note, newTitle)"));
        });
    }

    [Test]
    public void MainWindow_ExistingNoteLaunches_OpenPreviewOnlyWithAutoSaveAndNoteContext()
    {
        var source = ReadSource("MainWindow.xaml.cs");
        var openBody = ExtractMethodBody(source, "private void OpenNote(NoteItem note)");
        var editBody = ExtractMethodBody(source, "private void EditNote(NoteItem note)");

        Assert.Multiple(() =>
        {
            Assert.That(openBody, Does.Contain("showSource: false"));
            Assert.That(openBody, Does.Contain("autoSave: true"));
            Assert.That(openBody, Does.Contain("noteContext: new NoteEditContext(")
                .And.Contain("InitialTitle: liveNote.Title")
                .And.Contain("OnTitleCommit: newTitle => RenameNote(liveNote, newTitle)"));

            Assert.That(editBody, Does.Contain("showSource: false"));
            Assert.That(editBody, Does.Contain("autoSave: true"));
            Assert.That(editBody, Does.Contain("noteContext: new NoteEditContext(")
                .And.Contain("InitialTitle: liveNote.Title")
                .And.Contain("OnTitleCommit: newTitle => RenameNote(liveNote, newTitle)"));
        });
    }

    [Test]
    public void NotesPanelController_RowClick_RoutesToOpenNote()
    {
        var listPanel = new StackPanel();
        var scrollContainer = new Border();
        var expected = new NoteItem(Guid.NewGuid(), "Row Click Note", 42L);
        NoteItem? opened = null;

        var controller = new NotesPanelController(
            listPanel,
            scrollContainer,
            openNote: note => opened = note,
            editNote: _ => { },
            renameNote: (_, _) => { },
            deleteNote: _ => { },
            newNote: () => { });

        controller.Refresh([expected]);
        var row = controller.FindRowByTitle(expected.Title);
        Assert.That(row, Is.Not.Null);

        var click = new MouseButtonEventArgs(Mouse.PrimaryDevice, 0, MouseButton.Left)
        {
            RoutedEvent = UIElement.MouseLeftButtonUpEvent
        };
        row!.RaiseEvent(click);

        Assert.That(opened, Is.EqualTo(expected));
    }

    [Test]
    public void NotesPanelController_PanelContextMenu_RoutesNewAndSharedCreation()
    {
        var listPanel = new StackPanel();
        var scrollContainer = new Border();
        var newLocalCount = 0;
        var newSharedCount = 0;

        _ = new NotesPanelController(
            listPanel,
            scrollContainer,
            openNote: _ => { },
            editNote: _ => { },
            renameNote: (_, _) => { },
            deleteNote: _ => { },
            newNote: () => newLocalCount++,
            newSharedNote: () => newSharedCount++);

        Assert.That(listPanel.ContextMenu, Is.Not.Null);
        var menu = listPanel.ContextMenu!;
        var newItem = menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "New Note"));
        var newSharedItem = menu.Items.OfType<MenuItem>().Single(i => Equals(i.Header, "Add New Shared Note  \U0001F310"));

        newItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        newSharedItem.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

        Assert.Multiple(() =>
        {
            Assert.That(newLocalCount, Is.EqualTo(1));
            Assert.That(newSharedCount, Is.EqualTo(1));
        });
    }

    [Test]
    public void MarkdownDocumentWindow_SourceToggleAndVisibilityContract_RemainIntact()
    {
        var source = ReadSource("MarkdownDocumentWindow.cs");
        var toggleBody = ExtractMethodBody(source, "private void ShowSourceButton_Click(object sender, RoutedEventArgs e)");
        var visibilityBody = ExtractMethodBody(source, "private void UpdateSourcePaneVisibility()");
        var editorBody = ExtractMethodBody(source, "private void UpdateEditorFromActiveDocument()");
        var previewBody = ExtractMethodBody(source, "private void UpdatePreviewHostVisibility()");
        var showBody = ExtractMethodBody(source,
            "public static void Show(Window? owner, string title, IReadOnlyList<MarkdownDocumentSpec> documents, bool showSource = false,");

        Assert.Multiple(() =>
        {
            Assert.That(showBody, Does.Contain("else if (showSource) {")
                .And.Contain("window._showSource = true;")
                .And.Contain("window.UpdateSourcePaneVisibility();")
                .And.Contain("window.UpdateEditorFromActiveDocument();"));
            Assert.That(previewBody, Does.Contain("_singlePreviewHost.Visibility = _documents.Count == 1 ? Visibility.Visible : Visibility.Collapsed;")
                .And.Not.Contain("_showSource"));
            Assert.That(toggleBody, Does.Contain("_showSource = !_showSource;")
                .And.Contain("UpdateSourcePaneVisibility();")
                .And.Contain("UpdateEditorFromActiveDocument();")
                .And.Contain("if (_showSource && _activeDocument is not null)")
                .And.Contain("TryInjectHoverScript(_activeDocument.WebBrowser);"));

            Assert.That(visibilityBody, Does.Contain("_contentGrid.ColumnDefinitions[1].Width = sourceVisible ? new GridLength(6) : new GridLength(0);")
                .And.Contain("_contentGrid.ColumnDefinitions[2].Width = sourceVisible ? new GridLength(0.95, GridUnitType.Star) : new GridLength(0);")
                .And.Contain("_splitter.Visibility = sourceVisible ? Visibility.Visible : Visibility.Collapsed;")
                .And.Contain("_sourceToolbarBorder.Visibility = sourceVisible ? Visibility.Visible : Visibility.Collapsed;")
                .And.Contain("_showSourceButton.Content = sourceVisible ? \"Hide Source\" : \"Show Source\";"));

            Assert.That(editorBody, Does.Contain("if (_activeDocument is null || !_showSource)")
                .And.Contain("if (!_showSource || _activeDocument is null)")
                .And.Contain("editor.FocusEditor();")
                .And.Contain("_activeDocument.EditorTextBox.Focus();")
                .And.Contain("Keyboard.Focus(_activeDocument.EditorTextBox);"));
        });
    }

    [Test]
    public void MarkdownDocumentWindow_ShowSingleFile_ReusesExistingWindowWithoutResettingSourceState()
    {
        var source = ReadSource("MarkdownDocumentWindow.cs");
        var showBody = ExtractMethodBody(
            source,
            "public static void Show(Window? owner, string title, string filePath, bool showSource = false,");
        var existingBranch = ExtractMethodBody(showBody, "if (existing is not null)");

        Assert.Multiple(() =>
        {
            Assert.That(showBody, Does.Contain("var existing = _openWindows.FirstOrDefault(w =>")
                .And.Contain("Show(owner, title, [new MarkdownDocumentSpec(Path.GetFileNameWithoutExtension(filePath), filePath)], showSource"));
            Assert.That(existingBranch, Does.Contain("existing.Activate();").And.Contain("return;"));
            Assert.That(existingBranch, Does.Not.Contain("_showSource ="));
        });
    }

    private static string ExtractMethodBody(string source, string signaturePrefix)
    {
        var signatureStart = source.IndexOf(signaturePrefix, StringComparison.Ordinal);
        Assert.That(signatureStart, Is.GreaterThanOrEqualTo(0), $"Could not find signature: {signaturePrefix}");

        var bodyStart = source.IndexOf('{', signatureStart);
        Assert.That(bodyStart, Is.GreaterThanOrEqualTo(0), $"Could not find method body start: {signaturePrefix}");

        var depth = 1;
        for (var i = bodyStart + 1; i < source.Length; i++)
        {
            if (source[i] == '{') depth++;
            else if (source[i] == '}') depth--;

            if (depth == 0)
                return source[(bodyStart + 1)..i];
        }

        Assert.Fail($"Could not find method body end: {signaturePrefix}");
        return string.Empty;
    }

    private static string ReadSource(string fileName)
    {
        for (var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
             directory is not null;
             directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "SquadDash", fileName);
            if (File.Exists(path))
                return File.ReadAllText(path);
        }

        Assert.Fail($"Could not find SquadDash\\{fileName} from {TestContext.CurrentContext.TestDirectory}.");
        return string.Empty;
    }
}
