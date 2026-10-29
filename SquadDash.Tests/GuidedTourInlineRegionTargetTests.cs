using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Interop;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Rendering;
using SquadDash.GuidedTours;

namespace SquadDash.Tests;

[TestFixture]
[Apartment(ApartmentState.STA)]
internal sealed class GuidedTourInlineRegionTargetTests
{
    [TestCase("PromptTextBox:FirstInlineRegion")]
    [TestCase("PromptTextBox:firstinlineregion")]
    [TestCase("PromptTextBox: FirstInlineRegion ")]
    public void Parser_ResolvesBaseEditor(string expression)
    {
        Assert.That(GuidedTourInlineRegionTarget.TryParse(expression, out var name), Is.True);
        Assert.That(name, Is.EqualTo("PromptTextBox"));
        Assert.That(GuidedTourSelectionTarget.TryParse(expression, out _, out _), Is.False);
    }

    [TestCase("PromptTextBox")]
    [TestCase("PromptTextBox:Selection+12")]
    [TestCase("PromptTextBox:FirstInlineRegionExtra")]
    [TestCase("PromptTextBox:FirstInlineRegion+12")]
    [TestCase(":FirstInlineRegion")]
    public void Parser_DoesNotConsumeOtherTargets(string expression)
    {
        Assert.That(GuidedTourInlineRegionTarget.TryParse(expression, out var name), Is.False);
        Assert.That(name, Is.EqualTo(expression));
    }

    [TestCase("short")]
    [TestCase("")]
    [TestCase("x\tz   ")]
    public void SingleLine_UsesRegionEdgesAndRenderedTextEnd(string text)
    {
        using var prompt = new HostedPrompt(text);
        var code = prompt.Code;
        var view = code.TextArea.TextView;
        var line = view.GetOrConstructVisualLine(code.Document.GetLineByNumber(1));
        double endX = line.GetVisualPosition(line.VisualLength, VisualYPosition.LineTop).X;
        Point end = view.TranslatePoint(new Point(endX, 0), prompt.Editor);
        Rect region = prompt.RegionBounds;

        Rect actual = GuidedTourInlineRegionTarget.ComputeLocalRect(prompt.Editor);

        AssertRect(actual, new Rect(region.Left, region.Top, end.X - region.Left, region.Height));
        Assert.That(actual.Right, Is.LessThan(region.Right));
    }

    [Test]
    public void MultipleLines_RightEdgeIsLongestInteriorLine_NotFirstLastOrCharacterCount()
    {
        using var prompt = new HostedPrompt("xx\nWWWWWWWWWW\niiiiiiiiiiiiiiii\nx");
        prompt.Code.FontFamily = new FontFamily("Arial");
        prompt.Editor.UpdateLayout();
        var view = prompt.Code.TextArea.TextView;
        var longest = view.GetOrConstructVisualLine(prompt.Code.Document.GetLineByNumber(2));
        var moreCharacters = view.GetOrConstructVisualLine(prompt.Code.Document.GetLineByNumber(3));
        double expectedX = longest.GetVisualPosition(longest.VisualLength, VisualYPosition.LineTop).X;
        double narrowX = moreCharacters.GetVisualPosition(moreCharacters.VisualLength, VisualYPosition.LineTop).X;
        Assert.That(expectedX, Is.GreaterThan(narrowX), "Rendered width, not character count, selects the longest line.");
        double expectedRight = view.TranslatePoint(new Point(expectedX, 0), prompt.Editor).X;

        Rect actual = GuidedTourInlineRegionTarget.ComputeLocalRect(prompt.Editor);

        Assert.That(actual.Right, Is.EqualTo(expectedRight).Within(0.01));
        AssertRegionEdges(prompt, actual);
    }

    [Test]
    public void FirstRegion_IsSelectedInDocumentOrder_WithoutChangingSelection()
    {
        using var prompt = new HostedPrompt("first");
        var second = EmbeddedCodeRegionBlock.Build("the second region is much longer", "text");
        try
        {
            prompt.Editor.Document.Blocks.Add(new BlockUIContainer(second));
            prompt.Editor.UpdateLayout();
            prompt.Editor.SelectAll();
            TextPointer start = prompt.Editor.Selection.Start;
            TextPointer end = prompt.Editor.Selection.End;
            Rect expected = GuidedTourInlineRegionTarget.ComputeLocalRect(prompt.Editor);
            prompt.Code.Select(1, 2);

            Rect actual = GuidedTourInlineRegionTarget.ComputeLocalRect(prompt.Editor);

            AssertRect(actual, expected);
            AssertRegionEdges(prompt, actual);
            Assert.That(actual.Bottom, Is.LessThan(second.TranslatePoint(new Point(), prompt.Editor).Y));
            Assert.That(prompt.Editor.Selection.Start.CompareTo(start), Is.Zero);
            Assert.That(prompt.Editor.Selection.End.CompareTo(end), Is.Zero);
            Assert.That(prompt.Code.SelectionStart, Is.EqualTo(1));
            Assert.That(prompt.Code.SelectionLength, Is.EqualTo(2));
        }
        finally
        {
            second.DisposeRegionResources();
        }
    }

    [Test]
    public void NoRegion_ReturnsEmptyForBaseElementFallback_EvenWithSelectedText()
    {
        using var prompt = new HostedPrompt(null);
        prompt.Editor.SelectAll();

        Assert.That(GuidedTourInlineRegionTarget.TryParse("PromptTextBox:FirstInlineRegion", out var baseName), Is.True);
        Assert.That(baseName, Is.EqualTo("PromptTextBox"));
        Assert.That(GuidedTourInlineRegionTarget.ComputeLocalRect(prompt.Editor), Is.EqualTo(Rect.Empty));
        Assert.That(GuidedTourInlineRegionTarget.ComputeScreenRect(prompt.Editor), Is.EqualTo(Rect.Empty));
    }

    [Test]
    public void UnrenderedRegion_ReturnsEmptyForBaseElementFallback()
    {
        var region = EmbeddedCodeRegionBlock.Build("not laid out", "text");
        try
        {
            var editor = new RichTextBox(new FlowDocument(new BlockUIContainer(region)));
            Assert.That(GuidedTourInlineRegionTarget.ComputeScreenRect(editor), Is.EqualTo(Rect.Empty));
        }
        finally
        {
            region.DisposeRegionResources();
        }
    }

    [Test]
    public void WrappedLine_UsesLongestRenderedSegment_NotUnwrappedDocumentLine()
    {
        using var prompt = new HostedPrompt(string.Join(" ", Enumerable.Repeat("wrapped", 40)), width: 260);
        prompt.Code.WordWrap = true;
        prompt.Code.MaxHeight = 600;
        prompt.Editor.UpdateLayout();
        var view = prompt.Code.TextArea.TextView;
        var line = view.GetOrConstructVisualLine(prompt.Code.Document.GetLineByNumber(1));
        Assert.That(line.TextLines.Count, Is.GreaterThan(2));
        double right = 0;
        int column = 0;
        foreach (var segment in line.TextLines)
        {
            // Native text bounds include trailing spaces without the wrap-boundary caret affinity.
            foreach (var bounds in segment.GetTextBounds(column, segment.Length))
                right = Math.Max(right, bounds.Rectangle.Right);
            column += segment.Length;
        }
        double expectedRight = view.TranslatePoint(new Point(right, 0), prompt.Editor).X;

        Rect actual = GuidedTourInlineRegionTarget.ComputeLocalRect(prompt.Editor);

        Assert.That(actual.Right, Is.EqualTo(expectedRight).Within(0.01));
        Assert.That(actual.Width, Is.LessThan(prompt.Editor.ActualWidth));
        AssertRegionEdges(prompt, actual);
    }

    [TestCase(1.0)]
    [TestCase(1.5)]
    [TestCase(2.0)]
    public void ScreenBounds_ApplyHostScrollingAndScaleExactlyOnce(double scale)
    {
        using var prompt = new HostedPrompt("short\nlongest rendered line\nend", scale: scale, prefixLines: 12);
        Rect local = GuidedTourInlineRegionTarget.ComputeLocalRect(prompt.Editor);
        Matrix fromDevice = prompt.Source.CompositionTarget.TransformFromDevice;
        Rect expected = new(
            fromDevice.Transform(prompt.Editor.PointToScreen(local.TopLeft)),
            fromDevice.Transform(prompt.Editor.PointToScreen(local.BottomRight)));
        Rect before = GuidedTourInlineRegionTarget.ComputeScreenRect(prompt.Editor);
        AssertRect(before, expected);
        Assert.That(before.Width, Is.EqualTo(local.Width * scale).Within(fromDevice.M11),
            "PointToScreen rounds to physical pixels.");
        double oldOffset = prompt.Editor.VerticalOffset;

        prompt.Editor.ScrollToVerticalOffset(60);
        prompt.Editor.UpdateLayout();
        double scrolled = prompt.Editor.VerticalOffset - oldOffset;
        Rect after = GuidedTourInlineRegionTarget.ComputeScreenRect(prompt.Editor);

        Assert.That(scrolled, Is.GreaterThan(0));
        AssertRect(after, new Rect(before.X, before.Y - scrolled * scale, before.Width, before.Height));
    }

    [Test]
    public void InnerVerticalScrolling_StillUsesOffViewportLongestLine()
    {
        using var prompt = new HostedPrompt(new string('W', 100) + "\n" +
            string.Join("\n", Enumerable.Repeat("short", 25)), width: 260);
        Rect before = GuidedTourInlineRegionTarget.ComputeLocalRect(prompt.Editor);
        prompt.Code.ScrollToVerticalOffset(100);
        prompt.Editor.UpdateLayout();
        var view = prompt.Code.TextArea.TextView;
        Assert.That(view.ScrollOffset.Y, Is.GreaterThan(0));
        Assert.That(view.VisualLines[0].FirstDocumentLine.LineNumber, Is.GreaterThan(1));

        Rect after = GuidedTourInlineRegionTarget.ComputeLocalRect(prompt.Editor);

        AssertRegionEdges(prompt, after);
        Assert.That(after.Right, Is.EqualTo(before.Right - view.ScrollOffset.X).Within(0.01));
        Assert.That(after.Right, Is.GreaterThan(prompt.RegionBounds.Right),
            "The contract uses the line edge, not the viewport or region's stretched right edge.");
    }

    [Test]
    public void InnerHorizontalScrolling_SubtractsOffsetOnlyFromTextRightEdge()
    {
        using var prompt = new HostedPrompt(new string('W', 100), width: 260);
        Rect before = GuidedTourInlineRegionTarget.ComputeLocalRect(prompt.Editor);
        prompt.Code.ScrollToHorizontalOffset(40);
        prompt.Editor.UpdateLayout();
        double offset = prompt.Code.TextArea.TextView.ScrollOffset.X;
        Assert.That(offset, Is.GreaterThan(0));

        Rect after = GuidedTourInlineRegionTarget.ComputeLocalRect(prompt.Editor);

        AssertRegionEdges(prompt, after);
        Assert.That(after.Right, Is.EqualTo(before.Right - offset).Within(0.01));
    }

    private static void AssertRegionEdges(HostedPrompt prompt, Rect actual)
    {
        Rect region = prompt.RegionBounds;
        Assert.Multiple(() =>
        {
            Assert.That(actual.Left, Is.EqualTo(region.Left).Within(0.01));
            Assert.That(actual.Top, Is.EqualTo(region.Top).Within(0.01));
            Assert.That(actual.Bottom, Is.EqualTo(region.Bottom).Within(0.01));
        });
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

    private sealed class HostedPrompt : IDisposable
    {
        private readonly EmbeddedCodeRegionBlock? _region;
        internal EmbeddedCodeRegionBlock Region => _region!;
        internal RichTextBox Editor { get; }
        internal HwndSource Source { get; }
        internal TextEditor Code => VisualTreeSearch.FindChild<TextEditor>(Region)!;
        internal Rect RegionBounds => Region.TransformToAncestor(Editor)
            .TransformBounds(new Rect(Region.RenderSize));

        internal HostedPrompt(string? content, double width = 600, double scale = 1, int prefixLines = 1)
        {
            var document = new FlowDocument { PagePadding = new Thickness(0) };
            for (int i = 0; i < prefixLines; i++)
                document.Blocks.Add(new Paragraph(new Run("ordinary prompt text")) { Margin = new Thickness(0) });
            if (content is not null)
            {
                _region = EmbeddedCodeRegionBlock.Build(content, "text");
                document.Blocks.Add(new BlockUIContainer(_region) { Margin = new Thickness(0) });
            }
            for (int i = 0; i < 12; i++)
                document.Blocks.Add(new Paragraph(new Run("after")) { Margin = new Thickness(0) });
            Editor = new RichTextBox(document)
            {
                Width = width,
                Height = 240,
                Padding = new Thickness(10),
                FontSize = 18,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                LayoutTransform = new ScaleTransform(scale, scale),
                HorizontalAlignment = HorizontalAlignment.Left,
                VerticalAlignment = VerticalAlignment.Top
            };
            Source = new HwndSource(new HwndSourceParameters("GuidedTourInlineRegionTargetTests")
            {
                Width = 1400,
                Height = 800,
                PositionX = 120,
                PositionY = 80,
                WindowStyle = unchecked((int)0x80000000)
            });
            var root = new Border { Padding = new Thickness(23, 17, 0, 0), Child = Editor };
            Source.RootVisual = root;
            root.Measure(new Size(1400, 800));
            root.Arrange(new Rect(0, 0, 1400, 800));
            root.UpdateLayout();
        }

        public void Dispose()
        {
            _region?.DisposeRegionResources();
            Source.Dispose();
        }
    }
}
