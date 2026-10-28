using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;

namespace SquadDash.Tests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[NonParallelizable]
internal sealed class MarkdownAttachmentFontTests
{
    private const string Markdown = "# Heading\nProse with `inline code`.\n\n```cs\nConsole.WriteLine(1);\n```\n\n| A | B |\n|---|---|\n| one | two |";

    [TestCase(false)]
    [TestCase(true)]
    public void InboxPreview_BrowserTracksAppDictionarySwapsWithoutReloading(bool dark)
    {
        var app = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var resources = app.Resources;
        var oldBody = resources.Contains("FontSizeBody") ? resources["FontSizeBody"] : null;
        var hadLocalBody = resources.Keys.Cast<object>().Contains("FontSizeBody");
        var fonts = new ResourceDictionary { ["FontSizeBody"] = 20.8 };
        resources.Remove("FontSizeBody");
        resources.MergedDictionaries.Add(fonts);
        var state = MarkdownDocumentTabState.FromContent("Inbox attachment", Markdown);
        var window = new Window
        {
            Content = state.PreviewHost, Width = 600, Height = 450,
            ShowActivated = false, ShowInTaskbar = false
        };
        var loads = 0;
        state.WebBrowser.LoadCompleted += (_, _) => loads++;
        try
        {
            state.RebuildFallbackDocument();
            state.FallbackViewer.Visibility = Visibility.Collapsed;
            window.Show();
            state.NavigatePreview(dark);
            fonts["FontSizeBody"] = 18.2;
            WaitFor(() => loads == 1);
            Assert.That(CssSize(state, "document.body"), Is.EqualTo(18.2).Within(0.1),
                "LoadCompleted must use the latest font, not the size captured before navigation.");
            state.WebBrowser.Navigating += (_, e) => e.Cancel = true;
            state.WebBrowser.Navigate("about:blank");
            Eval(state, "window.fontTestMarker = 'same document'; var r = document.createRange(); var n = document.getElementsByTagName('p')[0].firstChild; r.setStart(n, 0); r.setEnd(n, 5); window.getSelection().removeAllRanges(); window.getSelection().addRange(r);");
            foreach (var size in new[] { 20.8, 9.75, 18.2 })
            {
                var next = new ResourceDictionary { ["FontSizeBody"] = size };
                resources.MergedDictionaries[resources.MergedDictionaries.IndexOf(fonts)] = next;
                fonts = next;
                Pump();
                Assert.Multiple(() =>
                {
                    Assert.That(CssSize(state, "document.body"), Is.EqualTo(size).Within(0.1));
                    Assert.That(CssSize(state, "document.getElementsByTagName('pre')[0]"),
                        Is.EqualTo(size * 13 / 15).Within(0.1));
                    Assert.That(CssSize(state, "document.getElementsByTagName('h1')[0]"),
                        Is.EqualTo(size * 16 / 15 * 1.75).Within(0.1));
                    Assert.That(CssSize(state, "document.getElementsByTagName('td')[0]"), Is.EqualTo(size).Within(0.1));
                    Assert.That(Eval(state, "window.getSelection().toString()"), Is.EqualTo("Prose"));
                    Assert.That(Eval(state, "window.fontTestMarker"), Is.EqualTo("same document"));
                    Assert.That(Eval(state, "document.body.currentStyle.paddingTop"), Is.EqualTo("26px"));
                    Assert.That(Eval(state, "document.getElementsByTagName('pre')[0].currentStyle.overflow"), Is.EqualTo("auto"));
                    Assert.That(state.WebBrowser.Visibility, Is.EqualTo(Visibility.Visible));
                    Assert.That(loads, Is.EqualTo(1));
                });
            }
        }
        finally
        {
            window.Close();
            state.WebBrowser.Dispose();
            resources.MergedDictionaries.Remove(fonts);
            if (hadLocalBody)
                resources["FontSizeBody"] = oldBody!;
        }
    }

    [Test]
    public void FallbackAndSource_TrackResourcesWithoutChangingContentSelectionOrSpacing()
    {
        _ = Application.Current ?? new Application { ShutdownMode = ShutdownMode.OnExplicitShutdown };
        var state = MarkdownDocumentTabState.FromContent("Attachment",
            Markdown + "\n\n:::detail More\n## Nested heading\nNested prose.\n:::");
        state.PreviewHost.Resources["FontSizeBody"] = 13.0;
        state.EditorTextBox.Resources["FontSizeMedium"] = 15.0;
        state.RebuildFallbackDocument();
        var document = state.FallbackViewer.Document;
        var heading = ((Paragraph)document.Blocks.FirstBlock).Inlines.OfType<Run>().Single();
        var cell = Descendants(document).OfType<TextBlock>().Single(t => t.Text == "A");
        var detail = document.Blocks.OfType<BlockUIContainer>().Select(b => b.Tag).OfType<MarkdownDetailView>().Single();
        var nestedHeading = Descendants(detail.Viewer.Document).OfType<Run>().Single(r => r.Text == "Nested heading");
        state.EditorTextBox.Selection.Select(state.EditorTextBox.Document.ContentStart.GetPositionAtOffset(2)!,
            state.EditorTextBox.Document.ContentStart.GetPositionAtOffset(7)!);
        var selected = state.EditorTextBox.Selection.Text;
        var sourceDocument = state.EditorTextBox.Document;
        var pagePadding = document.PagePadding;
        foreach (var size in new[] { 20.8, 9.75, 13.0 })
        {
            state.PreviewHost.Resources["FontSizeBody"] = size;
            state.EditorTextBox.Resources["FontSizeMedium"] = size * 15 / 13;
            Pump();
            Assert.Multiple(() =>
            {
                Assert.That(state.FallbackViewer.Document, Is.SameAs(document));
                Assert.That(document.FontSize, Is.EqualTo(size));
                Assert.That(heading.FontSize, Is.EqualTo(size * 24 / 14).Within(0.001));
                Assert.That(cell.FontSize, Is.EqualTo(size));
                Assert.That(detail.Expander.FontSize, Is.EqualTo(size));
                Assert.That(detail.Viewer.Document.FontSize, Is.EqualTo(size));
                Assert.That(nestedHeading.FontSize, Is.EqualTo(size * 20 / 14).Within(0.001));
                Assert.That(document.PagePadding, Is.EqualTo(pagePadding));
                Assert.That(new TextRange(document.ContentStart, document.ContentEnd).Text,
                    Does.Contain("Console.WriteLine(1);").And.Contain("Prose"));
                Assert.That(cell.Text, Is.EqualTo("A"));
                Assert.That(state.EditorTextBox.FontSize, Is.EqualTo(size * 15 / 13));
                Assert.That(sourceDocument.FontSize, Is.EqualTo(size * 15 / 13));
                Assert.That(state.EditorTextBox.Document, Is.SameAs(sourceDocument));
                Assert.That(state.EditorTextBox.Selection.Text, Is.EqualTo(selected));
                Assert.That(state.EditorTextBox.FontFamily.Source, Does.Contain("Consolas"));
            });
        }
        detail.Dispose();
        state.WebBrowser.Dispose();
    }

    [Test]
    public void InboxAttachmentRoutes_UseScaledMarkdownPreviewAndWindowChrome()
    {
        var panel = ReadSource("InboxPanelController.cs");
        var inbox = ReadSource("InboxMessageWindow.cs");
        var window = ReadSource("MarkdownDocumentWindow.cs");
        var main = ReadSource("MainWindow.xaml.cs");
        Assert.Multiple(() =>
        {
            Assert.That(panel, Does.Contain("MarkdownDocumentWindow.ShowContent(owner, att.Label, att.Content ?? \"\")"));
            Assert.That(inbox, Does.Contain("MarkdownDocumentWindow.ShowContent(owner, att.Label, excerptText"));
            Assert.That(panel, Does.Contain("MarkdownDocumentWindow.Show(owner, att.Label, resolved)"));
            Assert.That(main, Does.Contain("PromptAttachmentViewerWindow.ShowForAnnotation(")
                .And.Contain("AttachmentStripRow.Populate("));
            Assert.That(window, Does.Contain("SetResourceReference(FontSizeProperty, \"FontSizeBody\")")
                .And.Contain("document.NavigatePreview(AgentStatusCard.IsDarkTheme)")
                .And.Contain("document.RebuildFallbackDocument()"));
            Assert.That(window, Does.Not.Contain("MarkdownHtmlBuilder.Build("));
            Assert.That(window.Split("new ContextMenu();").Skip(1).All(section =>
                section[..section.IndexOf(';')].Contains("SetResourceReference(Control.FontSizeProperty, \"FontSizeBody\")")),
                Is.True, "Every detached context menu must use app fonts, including image/screenshot menus.");
        });
    }

    private static double CssSize(MarkdownDocumentTabState state, string element) =>
        double.Parse(Convert.ToString(Eval(state, $"parseFloat(window.getComputedStyle({element}).fontSize)"),
            CultureInfo.InvariantCulture)!, CultureInfo.InvariantCulture);

    private static IEnumerable<DependencyObject> Descendants(DependencyObject element)
    {
        foreach (var child in LogicalTreeHelper.GetChildren(element))
            if (child is DependencyObject dependencyObject)
            {
                yield return dependencyObject;
                foreach (var descendant in Descendants(dependencyObject))
                    yield return descendant;
            }
    }

    private static object Eval(MarkdownDocumentTabState state, string script) =>
        state.WebBrowser.InvokeScript("eval", new object[] { script });

    private static void Pump() =>
        Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);

    private static void WaitFor(Func<bool> condition)
    {
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!condition() && DateTime.UtcNow < deadline)
        {
            Pump();
            Thread.Sleep(10);
        }
        Assert.That(condition(), Is.True, "The real attachment HTML preview did not finish loading.");
    }

    private static string ReadSource(string name)
    {
        for (var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
             directory is not null; directory = directory.Parent)
        {
            var path = Path.Combine(directory.FullName, "SquadDash", name);
            if (File.Exists(path))
                return File.ReadAllText(path);
        }
        throw new FileNotFoundException(name);
    }
}
