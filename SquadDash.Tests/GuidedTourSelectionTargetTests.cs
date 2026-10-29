using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using SquadDash.GuidedTours;

namespace SquadDash.Tests;

[TestFixture]
[Apartment(ApartmentState.STA)]
internal sealed class GuidedTourSelectionTargetTests
{
    [TestCase("PromptTextBox:Selection+12", "PromptTextBox", 12)]
    [TestCase("PromptTextBox:selection+36", "PromptTextBox", 36)]
    [TestCase("PromptTextBox:Selection", "PromptTextBox", 0)]
    [TestCase("PromptTextBox:Selection +0 ", "PromptTextBox", 0)]
    [TestCase("PromptTextBox:Selection+-12", "PromptTextBox", 0)]
    public void Parser_PreservesSelectionPadding(string expression, string name, int padding)
    {
        Assert.That(GuidedTourSelectionTarget.TryParse(expression, out var actualName, out var actualPadding), Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(actualName, Is.EqualTo(name));
            Assert.That(actualPadding, Is.EqualTo(padding));
        });
    }

    [TestCase("PromptTextBox")]
    [TestCase(":Selection+12")]
    public void Parser_DoesNotTreatOrdinaryTargetsAsSelections(string expression)
    {
        Assert.That(GuidedTourSelectionTarget.TryParse(expression, out _, out _), Is.False);
    }

    [TestCase(0)]
    [TestCase(5)]
    [TestCase(26)]
    public void RichTextBox_CollapsedCaret_HasUsableBoundsWithoutPadding(int offset)
    {
        var run = new Run("abcdefghijklmnopqrstuvwxyz");
        var editor = CreateEditor(new Paragraph(run));
        using var host = Host(editor);
        editor.CaretPosition = run.ContentStart.GetPositionAtOffset(offset)!;
        Rect native = editor.CaretPosition.GetCharacterRect(editor.CaretPosition.LogicalDirection);

        Rect actual = GuidedTourSelectionTarget.ComputeLocalRect(editor);

        Assert.Multiple(() =>
        {
            Assert.That(actual.IsEmpty, Is.False);
            Assert.That(actual.Left, Is.EqualTo(native.Left).Within(0.01));
            Assert.That(actual.Top, Is.EqualTo(native.Top).Within(0.01));
            Assert.That(actual.Width, Is.GreaterThanOrEqualTo(1));
            Assert.That(actual.Height, Is.EqualTo(native.Height).Within(0.01));
            Assert.That(GuidedTourSelectionTarget.ComputeScreenRect(editor, 0).Width, Is.GreaterThan(0));
        });
    }

    [Test]
    public void RichTextBox_EmptyDocument_CaretStillResolves()
    {
        var editor = CreateEditor(new Paragraph());
        using var host = Host(editor);

        Rect actual = GuidedTourSelectionTarget.ComputeScreenRect(editor, 12);

        Assert.That(actual.IsEmpty, Is.False);
        Assert.That(actual.Width, Is.GreaterThanOrEqualTo(24));
        Assert.That(actual.Height, Is.GreaterThan(24));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RichTextBox_FormattedSelection_UsesNativeEndpointsInEitherDirection(bool reverse)
    {
        var prefix = new Run("prefix ");
        var selected = new Run("selected text");
        var paragraph = new Paragraph(prefix);
        paragraph.Inlines.Add(new Bold(selected));
        paragraph.Inlines.Add(new Run(" suffix"));
        var editor = CreateEditor(paragraph);
        using var host = Host(editor);
        editor.Selection.Select(reverse ? selected.ContentEnd : selected.ContentStart,
                                reverse ? selected.ContentStart : selected.ContentEnd);

        Rect expected = Rect.Union(selected.ContentStart.GetCharacterRect(LogicalDirection.Forward),
                                   selected.ContentEnd.GetCharacterRect(LogicalDirection.Backward));
        Rect actual = GuidedTourSelectionTarget.ComputeLocalRect(editor);

        AssertRect(actual, expected);
        Assert.That(actual.Width, Is.LessThan(editor.ActualWidth / 2));
    }

    [Test]
    public void RichTextBox_MultipleParagraphs_IncludesWidestInteriorLine()
    {
        var first = new Run("first");
        var middle = new Run("this interior line is much wider than either endpoint");
        var last = new Run("last");
        var editor = CreateEditor(new Paragraph(first));
        editor.Document.Blocks.Add(new Paragraph(middle));
        editor.Document.Blocks.Add(new Paragraph(last));
        using var host = Host(editor);
        editor.Selection.Select(first.ContentStart, last.ContentEnd);

        Rect actual = GuidedTourSelectionTarget.ComputeLocalRect(editor);
        Rect middleEnd = middle.ContentEnd.GetCharacterRect(LogicalDirection.Backward);

        Assert.That(actual.Right, Is.GreaterThanOrEqualTo(middleEnd.Right - 0.01));
        Assert.That(actual.Height, Is.GreaterThan(middleEnd.Height * 2));
    }

    [Test]
    public void RichTextBox_WrappedSelection_IncludesInteriorLineEdges()
    {
        var run = new Run(string.Join(" ", Enumerable.Repeat("word", 30)));
        var editor = CreateEditor(new Paragraph(run));
        editor.Width = 180;
        editor.HorizontalAlignment = HorizontalAlignment.Left;
        using var host = Host(editor);
        editor.Selection.Select(run.ContentStart, run.ContentEnd);

        Rect actual = GuidedTourSelectionTarget.ComputeLocalRect(editor);
        Rect first = run.ContentStart.GetCharacterRect(LogicalDirection.Forward);
        Rect last = run.ContentEnd.GetCharacterRect(LogicalDirection.Backward);

        Assert.That(actual.Left, Is.EqualTo(first.Left).Within(0.01));
        Assert.That(actual.Bottom, Is.EqualTo(last.Bottom).Within(0.01));
        Assert.That(actual.Width, Is.GreaterThan(120));
        Assert.That(actual.Height, Is.GreaterThan(first.Height * 2));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RichTextBox_ScrolledSelection_UsesViewportCoordinates(bool collapsed)
    {
        var run = new Run("target selection");
        var editor = CreateEditor(new Paragraph(new Run("before")));
        for (int i = 0; i < 10; i++)
            editor.Document.Blocks.Add(new Paragraph(new Run("another line")));
        editor.Document.Blocks.Add(new Paragraph(run));
        for (int i = 0; i < 10; i++)
            editor.Document.Blocks.Add(new Paragraph(new Run("after")));
        editor.Height = 120;
        editor.VerticalAlignment = VerticalAlignment.Top;
        using var host = Host(editor);
        editor.Selection.Select(run.ContentStart, collapsed ? run.ContentStart : run.ContentEnd);
        editor.ScrollToVerticalOffset(0);
        editor.UpdateLayout();
        Rect before = GuidedTourSelectionTarget.ComputeScreenRect(editor, 12);
        double offsetBefore = editor.VerticalOffset;

        editor.ScrollToVerticalOffset(80);
        editor.UpdateLayout();
        Rect after = GuidedTourSelectionTarget.ComputeScreenRect(editor, 12);
        double scrolled = editor.VerticalOffset - offsetBefore;

        Assert.That(scrolled, Is.GreaterThan(0));
        AssertRect(after, new Rect(before.X, before.Y - scrolled, before.Width, before.Height));
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(12)]
    public void TextBox_CaretAndSelection_IncludeTrailingEdge(int length)
    {
        var editor = new TextBox { Text = "abcdefghijklmnopqrstuvwxyz", FontSize = 18 };
        using var host = Host(editor);
        editor.Select(3, length);
        Rect expected = editor.GetRectFromCharacterIndex(3);
        if (length == 0)
            expected.Width = Math.Max(1, expected.Width);
        else
            expected.Union(editor.GetRectFromCharacterIndex(3 + length - 1, trailingEdge: true));

        AssertRect(GuidedTourSelectionTarget.ComputeLocalRect(editor), expected);
    }

    [TestCase(false, 1.0)]
    [TestCase(true, 1.0)]
    [TestCase(false, 1.5)]
    [TestCase(true, 1.5)]
    [TestCase(false, 2.0)]
    [TestCase(true, 2.0)]
    public void SelectionPlus12_PadsSelectionNotEditor_AndConvertsToScreenOnce(bool collapsed, double scale)
    {
        var run = new Run("a short selection near the left");
        var editor = CreateEditor(new Paragraph(run));
        editor.LayoutTransform = new ScaleTransform(scale, scale);
        using var host = Host(editor);
        var start = run.ContentStart.GetPositionAtOffset(2)!;
        var end = collapsed ? start : run.ContentStart.GetPositionAtOffset(7)!;
        editor.Selection.Select(start, end);

        Assert.That(GuidedTourSelectionTarget.TryParse("PromptTextBox:Selection+12", out _, out int padding), Is.True);
        Rect local = GuidedTourSelectionTarget.ComputeLocalRect(editor);
        Rect unpadded = GuidedTourSelectionTarget.ComputeScreenRect(editor, 0);
        Rect actual = GuidedTourSelectionTarget.ComputeScreenRect(editor, padding);
        Matrix fromDevice = host.CompositionTarget.TransformFromDevice;
        Rect expected = new(
            fromDevice.Transform(editor.PointToScreen(new Point(local.Left - 12, local.Top - 12))),
            fromDevice.Transform(editor.PointToScreen(new Point(local.Right + 12, local.Bottom + 12))));

        AssertRect(actual, expected);
        Assert.Multiple(() =>
        {
            Assert.That(actual.Left, Is.EqualTo(unpadded.Left - 12 * scale).Within(0.01));
            Assert.That(actual.Width, Is.EqualTo(unpadded.Width + 24 * scale).Within(0.01));
            Assert.That(actual.Height, Is.EqualTo(unpadded.Height + 24 * scale).Within(0.01));
            Assert.That(actual.Left + actual.Width / 2,
                Is.EqualTo(unpadded.Left + unpadded.Width / 2).Within(0.01));
            Assert.That(actual.Width, Is.LessThan(editor.ActualWidth * scale / 2),
                "The target must not fall back to the full prompt control.");
        });
    }

    private static RichTextBox CreateEditor(Paragraph paragraph) => new()
    {
        Document = new FlowDocument(paragraph) { PagePadding = new Thickness(0) },
        FontSize = 18,
        Padding = new Thickness(10),
        VerticalScrollBarVisibility = ScrollBarVisibility.Auto
    };

    private static HwndSource Host(TextBoxBase editor)
    {
        var source = new HwndSource(new HwndSourceParameters("GuidedTourSelectionTargetTests")
        {
            Width = 1000,
            Height = 500,
            PositionX = 120,
            PositionY = 80,
            WindowStyle = unchecked((int)0x80000000)
        });
        var root = new Border { Padding = new Thickness(23, 17, 0, 0), Child = editor };
        source.RootVisual = root;
        root.Measure(new Size(1000, 500));
        root.Arrange(new Rect(0, 0, 1000, 500));
        root.UpdateLayout();
        return source;
    }

    private static void AssertRect(Rect actual, Rect expected)
    {
        Assert.That(actual.IsEmpty, Is.False);
        Assert.Multiple(() =>
        {
            Assert.That(actual.X, Is.EqualTo(expected.X).Within(0.01));
            Assert.That(actual.Y, Is.EqualTo(expected.Y).Within(0.01));
            Assert.That(actual.Width, Is.EqualTo(expected.Width).Within(0.01));
            Assert.That(actual.Height, Is.EqualTo(expected.Height).Within(0.01));
        });
    }
}
