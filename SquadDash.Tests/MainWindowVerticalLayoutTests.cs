extern alias ProductionApp;

using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Xml.Linq;

namespace SquadDash.Tests;

[TestFixture]
[Apartment(ApartmentState.STA)]
internal sealed class MainWindowVerticalLayoutTests
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

    [Test]
    public void StatusPanel_ClipsBothAgentListsAtItsHeightBoundary()
    {
        var xaml = ReadXaml();
        var status = NamedElement(xaml, "StatusPanelBorder");
        Assert.That((string?)status.Attribute("ClipToBounds"), Is.EqualTo("True"));
        foreach (var name in new[] { "AgentCardGlowOverlay", "InactiveAgentCardGlowOverlay" })
        {
            var overlay = NamedElement(xaml, name);
            Assert.That(overlay.Ancestors(), Does.Contain(status));
            Assert.That((string?)overlay.Attribute("ClipToBounds"), Is.EqualTo("False"),
                "Clip at the viewport/panel edges, not at the card's own edges.");
        }
    }

    [TestCase(0, -100, 150)]
    [TestCase(75, 75, 225)]
    [TestCase(150, 150, 400)]
    public void ScrolledTallCard_ClipsTopBottomOrBoth(double offset, double top, double bottom)
    {
        var clip = GlowClip(new Rect(20, 100 - offset, 100, 300), new Rect(0, 100, 200, 150));
        Assert.That(clip, Is.EqualTo(new Rect(-100, top, 300, bottom - top)));
    }

    [TestCase(-20, 20, 200)]
    [TestCase(150, -100, 50)]
    public void HorizontalClipping_PreservesUncroppedVerticalGlow(double x, double left, double right)
    {
        var clip = GlowClip(new Rect(x, 120, 100, 100), new Rect(0, 100, 200, 150));
        Assert.That(clip, Is.EqualTo(new Rect(left, -100, right - left, 300)));
    }

    [Test]
    public void CardCroppedOnEveryEdge_ClipsToViewport()
    {
        Assert.That(GlowClip(new Rect(-20, 25, 300, 400), new Rect(0, 100, 200, 150)),
            Is.EqualTo(new Rect(20, 75, 200, 150)));
    }

    [TestCase(0, 0)]
    [TestCase(0, 250)]
    [TestCase(-100, 100)]
    [TestCase(200, 100)]
    public void FullyScrolledOutCard_HasEmptyClip(double x, double y)
    {
        Assert.That(GlowClip(new Rect(x, y, 100, 100), new Rect(0, 100, 200, 150)),
            Is.EqualTo(Rect.Empty));
    }

    [Test]
    public void LargerViewport_RestoresUnrestrictedGlow()
    {
        var card = new Rect(20, 100, 100, 300);
        Assert.That(GlowClip(card, new Rect(0, 100, 200, 150)), Is.Not.Null);
        Assert.That(GlowClip(card, new Rect(0, 100, 200, 400)), Is.Null);
        Assert.That(GlowClip(card, new Rect(0, 100, 0, 0)), Is.EqualTo(Rect.Empty));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void RenderedOverlay_DoesNotBleedAboveOrBelowCroppedViewport(bool hover)
    {
        var card = new Rect(100, 30, 100, 140);
        var viewport = new Rect(0, 60, 300, 80);
        var overlay = new Border
        {
            Width = card.Width,
            Height = card.Height,
            Background = Brushes.White,
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            RenderTransform = new TranslateTransform(card.X, card.Y),
            Clip = new RectangleGeometry(GlowClip(card, viewport)!.Value),
            Effect = hover ? new DropShadowEffect { Color = Colors.White, BlurRadius = 28, ShadowDepth = 0 } : null
        };
        var root = new Grid();
        root.Children.Add(overlay);
        root.Measure(new Size(300, 220));
        root.Arrange(new Rect(0, 0, 300, 220));
        root.UpdateLayout();
        var bitmap = new RenderTargetBitmap(300, 220, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var pixels = new byte[300 * 220 * 4];
        bitmap.CopyPixels(pixels, 300 * 4, 0);
        Assert.That(pixels[(100 * 300 + 150) * 4 + 3], Is.GreaterThan(0));
        for (var y = 0; y < 220; y++)
        {
            if (y >= viewport.Top && y < viewport.Bottom)
                continue;
            for (var x = 0; x < 300; x++)
                Assert.That(pixels[(y * 300 + x) * 4 + 3], Is.Zero, $"Glow escaped at ({x}, {y}).");
        }
    }

    private static Rect? GlowClip(Rect card, Rect viewport) =>
        (Rect?)typeof(ProductionApp::SquadDash.MainWindow)
            .GetMethod("CalculateAgentCardGlowClip", BindingFlags.NonPublic | BindingFlags.Static)!
            .Invoke(null, new object[] { card, viewport });

    [Test]
    public void Window_RejectsHeightBelowXamlMinimum()
    {
        var root = ReadXaml().Root!;
        var window = new Window
        {
            MinHeight = double.Parse(root.Attribute("MinHeight")!.Value, CultureInfo.InvariantCulture),
            Width = 800,
            Height = 750,
            WindowStyle = WindowStyle.None,
            ShowActivated = false,
            ShowInTaskbar = false
        };
        WindowChrome.SetWindowChrome(window, new WindowChrome());
        window.SourceInitialized += (_, _) =>
            HwndSource.FromHwnd(new WindowInteropHelper(window).Handle).AddHook(NativeMethods.MaximizeWorkAreaHook);
        try
        {
            window.Show();
            var buffer = Marshal.AllocHGlobal(Marshal.SizeOf<MinMaxInfo>());
            try
            {
                Marshal.StructureToPtr(new MinMaxInfo(), buffer, false);
                var handled = false;
                NativeMethods.MaximizeWorkAreaHook(
                    new WindowInteropHelper(window).Handle, 0x0024, nint.Zero, buffer, ref handled);
                var limits = Marshal.PtrToStructure<MinMaxInfo>(buffer);
                Assert.That(handled, Is.True);
                Assert.That(limits.MinTrackSize.Y,
                    Is.EqualTo(Math.Ceiling(750 * VisualTreeHelper.GetDpi(window).DpiScaleY)),
                    "The native resize grip must receive the DPI-scaled minimum height.");
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
            window.Height = 500;
            window.UpdateLayout();
            Assert.That(window.MinHeight, Is.EqualTo(750));
            Assert.That(window.ActualHeight, Is.EqualTo(750).Within(1));
        }
        finally
        {
            window.Close();
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MinMaxInfo
    {
        public System.Drawing.Point Reserved;
        public System.Drawing.Point MaxSize;
        public System.Drawing.Point MaxPosition;
        public System.Drawing.Point MinTrackSize;
        public System.Drawing.Point MaxTrackSize;
    }

    [Test]
    public void XamlRows_RestoreNaturalAgentsAndPromptWithFlexibleTranscript()
    {
        var grid = CreateGrid();
        Assert.Multiple(() =>
        {
            Assert.That(grid.RowDefinitions[2].Height.IsAuto, Is.True);
            Assert.That(grid.RowDefinitions[4].Height.IsStar, Is.True);
            Assert.That(grid.RowDefinitions[5].Height.IsAuto, Is.True);
            Assert.That(grid.RowDefinitions.All(row => row.MinHeight == 0), Is.True);
            Assert.That((string?)NamedElement(ReadXaml(), "MainGrid").Attribute("LayoutUpdated"),
                Is.EqualTo("MainGrid_LayoutUpdated"));
        });
    }

    [TestCase(750)]
    [TestCase(1440)]
    [TestCase(650)]
    public void AvailableHeight_CapsAgentsAndKeepsLowerPanelsUsable(double height)
    {
        using var layout = new LayoutFixture();
        layout.Arrange(height);
        Assert.Multiple(() =>
        {
            Assert.That(layout.Agents.MaxHeight, Is.EqualTo(height / 3).Within(0.01));
            Assert.That(layout.Agents.ActualHeight, Is.EqualTo(height / 3).Within(0.01));
            Assert.That(layout.Prompt.ActualHeight, Is.EqualTo(LayoutFixture.PromptHeight));
            Assert.That(layout.Transcript.ActualHeight, Is.GreaterThan(200));
            Assert.That(layout.Grid.RowDefinitions.Sum(row => row.ActualHeight), Is.EqualTo(height).Within(0.01));
        });
    }

    [TestCase(750)]
    [TestCase(1440)]
    public void WindowMargins_AreExcludedFromAvailableHeight(double windowHeight)
    {
        var main = NamedElement(ReadXaml(), "MainGrid");
        var margin = (Thickness)new ThicknessConverter().ConvertFromInvariantString(main.Attribute("Margin")!.Value)!;
        using var layout = new LayoutFixture();
        var availableHeight = windowHeight - margin.Top - margin.Bottom;
        layout.Arrange(availableHeight);
        Assert.That(layout.Agents.MaxHeight, Is.EqualTo(availableHeight / 3).Within(0.01));
        Assert.That(layout.Transcript.ActualHeight, Is.GreaterThan(200));
    }

    [Test]
    public void ShortAgentContent_UsesNaturalHeightInsteadOfFillingCap()
    {
        using var layout = new LayoutFixture(contentHeight: 40);
        layout.Arrange(1440);
        Assert.That(layout.Agents.ActualHeight, Is.LessThan(200));
        Assert.That(layout.Agents.ActualHeight, Is.LessThan(layout.Agents.MaxHeight));
        Assert.That(layout.ScrollViewers.All(viewer => viewer.ScrollableHeight == 0), Is.True);
    }

    [Test]
    public void ShrinkingAgentContent_WithHeightBoundTopPanel_ReleasesSpace()
    {
        using var layout = new LayoutFixture();
        layout.Arrange(1440);
        var previousTranscriptHeight = layout.Transcript.ActualHeight;
        foreach (var viewer in layout.ScrollViewers)
            ((Border)viewer.Content).Height = 40;
        layout.Arrange(1440);
        Assert.That(layout.Agents.ActualHeight, Is.LessThan(200));
        Assert.That(layout.Transcript.ActualHeight, Is.GreaterThan(previousTranscriptHeight));
    }

    [Test]
    public void Resize_RecalculatesCapAndScrollsBothAgentPanelsWithoutReapplyingMode()
    {
        using var layout = new LayoutFixture();
        foreach (var height in new[] { 1440.0, 750.0, 650.0, 1440.0 })
        {
            layout.Arrange(height);
            Assert.That(layout.Agents.ActualHeight, Is.EqualTo(height / 3).Within(0.01));
            Assert.That(layout.Prompt.ActualHeight, Is.EqualTo(LayoutFixture.PromptHeight));
            foreach (var viewer in layout.ScrollViewers)
            {
                Assert.That(viewer.ViewportHeight, Is.GreaterThan(0));
                Assert.That(viewer.ScrollableHeight, Is.GreaterThan(0));
                viewer.ScrollToBottom();
            }
            layout.Arrange(height);
            foreach (var viewer in layout.ScrollViewers)
                Assert.That(viewer.VerticalOffset, Is.EqualTo(viewer.ScrollableHeight).Within(0.01));
        }
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(3)]
    public void BannerVisibility_RecalculatesAvailableSpaceWithoutWindowResize(int row)
    {
        using var layout = new LayoutFixture();
        var banner = new Border { Height = 90, Visibility = Visibility.Collapsed };
        Grid.SetRow(banner, row);
        layout.Grid.Children.Add(banner);
        layout.Arrange(750);
        Assert.That(layout.Agents.MaxHeight, Is.EqualTo(250));
        banner.Visibility = Visibility.Visible;
        layout.Arrange(750);
        Assert.That(layout.Agents.MaxHeight, Is.EqualTo(220));
        banner.Visibility = Visibility.Collapsed;
        layout.Arrange(750);
        Assert.That(layout.Agents.MaxHeight, Is.EqualTo(250));
    }

    [TestCase(false, Visibility.Collapsed)]
    [TestCase(true, Visibility.Collapsed)]
    [TestCase(false, Visibility.Hidden)]
    [TestCase(true, Visibility.Hidden)]
    public void ViewTransitions_RestoreNaturalRowsAndCap(bool promptOnTop, Visibility hidden)
    {
        using var layout = new LayoutFixture();
        Grid.SetRow(layout.Transcript, promptOnTop ? 5 : 4);
        Grid.SetRow(layout.Prompt, promptOnTop ? 4 : 5);

        void Apply(bool fullscreen = false)
        {
            layout.Apply(fullscreen);
            layout.Arrange(750);
        }

        void AssertPanel(FrameworkElement panel, double height)
        {
            var row = layout.Grid.RowDefinitions[Grid.GetRow(panel)];
            Assert.That(row.ActualHeight, Is.EqualTo(height).Within(0.01));
            Assert.That(row.MinHeight, Is.Zero);
        }

        Apply();
        Assert.That(layout.Grid.RowDefinitions[Grid.GetRow(layout.Transcript)].Height.IsStar, Is.True);
        Assert.That(layout.Grid.RowDefinitions[Grid.GetRow(layout.Prompt)].Height.IsAuto, Is.True);
        Assert.That(layout.Agents.MaxHeight, Is.EqualTo(250));

        layout.Agents.Visibility = hidden;
        layout.Prompt.Visibility = hidden;
        Apply();
        AssertPanel(layout.Agents, 0);
        AssertPanel(layout.Transcript, 750);
        AssertPanel(layout.Prompt, 0);
        Assert.That(layout.Agents.MaxHeight, Is.Zero);

        layout.Prompt.Visibility = Visibility.Visible;
        Apply();
        AssertPanel(layout.Transcript, 750 - LayoutFixture.PromptHeight);
        AssertPanel(layout.Prompt, LayoutFixture.PromptHeight);

        layout.Transcript.Visibility = hidden;
        Apply(fullscreen: true);
        AssertPanel(layout.Transcript, 0);
        AssertPanel(layout.Prompt, 750);

        layout.Agents.Visibility = Visibility.Visible;
        layout.Transcript.Visibility = Visibility.Visible;
        Apply();
        Assert.That(layout.Agents.ActualHeight, Is.EqualTo(250).Within(0.01));
        AssertPanel(layout.Prompt, LayoutFixture.PromptHeight);
        Assert.That(layout.Grid.RowDefinitions[Grid.GetRow(layout.Prompt)].Height.IsAuto, Is.True);
    }

    private sealed class LayoutFixture : IDisposable
    {
        public const double PromptHeight = 220;
        public Grid Grid { get; } = CreateGrid();
        public Border Agents { get; } = new();
        public Border Transcript { get; } = new();
        public Border Prompt { get; } = new() { Child = new Border { Height = PromptHeight } };
        public List<ScrollViewer> ScrollViewers { get; } = new();

        public LayoutFixture(double contentHeight = 1000)
        {
            var xaml = ReadXaml();
            Agents.Margin = (Thickness)new ThicknessConverter().ConvertFromInvariantString(
                NamedElement(xaml, "StatusPanelBorder").Attribute("Margin")!.Value)!;
            var statusGrid = GridFromRows(NamedElement(xaml, "StatusAgentPanelsGrid"));
            var topGrid = GridFromRows(NamedElement(xaml, "TopZonePanelsGrid"));
            topGrid.ColumnDefinitions.Add(new ColumnDefinition());
            topGrid.ColumnDefinitions.Add(new ColumnDefinition());
            topGrid.ColumnDefinitions.Add(new ColumnDefinition());
            Agents.Child = statusGrid;
            statusGrid.Children.Add(topGrid);
            foreach (var name in new[] { "ActiveAgentsScrollViewer", "InactiveAgentsScrollViewer" })
            {
                var viewerSource = NamedElement(xaml, name);
                var innerGridSource = viewerSource.Parent!;
                var borderSource = innerGridSource.Parent!;
                var innerGrid = GridFromRows(innerGridSource);
                var header = new Border { Height = 40 };
                innerGrid.Children.Add(header);
                var viewer = new ScrollViewer
                {
                    VerticalScrollBarVisibility = Enum.Parse<ScrollBarVisibility>(
                        viewerSource.Attribute("VerticalScrollBarVisibility")!.Value),
                    HorizontalScrollBarVisibility = Enum.Parse<ScrollBarVisibility>(
                        viewerSource.Attribute("HorizontalScrollBarVisibility")!.Value),
                    CanContentScroll = bool.Parse(viewerSource.Attribute("CanContentScroll")!.Value),
                    Content = new Border { Height = contentHeight }
                };
                Grid.SetRow(viewer, int.Parse(viewerSource.Attribute("Grid.Row")!.Value));
                innerGrid.Children.Add(viewer);
                var border = new Border
                {
                    Padding = (Thickness)new ThicknessConverter().ConvertFromInvariantString(
                        borderSource.Attribute("Padding")!.Value)!,
                    VerticalAlignment = Enum.Parse<VerticalAlignment>(borderSource.Attribute("VerticalAlignment")!.Value),
                    Child = innerGrid
                };
                Grid.SetColumn(border, ScrollViewers.Count);
                topGrid.Children.Add(border);
                ScrollViewers.Add(viewer);
            }
            // Top tools panels bind their height to the arranged agent borders.
            var heightBoundPanel = new Border();
            var heightBinding = new MultiBinding { Converter = new ProductionApp::SquadDash.MaxValueConverter() };
            heightBinding.Bindings.Add(new Binding(nameof(FrameworkElement.ActualHeight)) { Source = topGrid.Children[0] });
            heightBinding.Bindings.Add(new Binding(nameof(FrameworkElement.ActualHeight)) { Source = topGrid.Children[1] });
            heightBoundPanel.SetBinding(FrameworkElement.HeightProperty, heightBinding);
            Grid.SetColumn(heightBoundPanel, 2);
            topGrid.Children.Add(heightBoundPanel);
            Grid.SetRow(Agents, 2);
            Grid.SetRow(Transcript, 4);
            Grid.SetRow(Prompt, 5);
            Grid.Children.Add(Agents);
            Grid.Children.Add(Transcript);
            Grid.Children.Add(Prompt);
            Grid.LayoutUpdated += UpdateCap;
            Apply();
        }

        public void Apply(bool fullscreen = false) =>
            Invoke("ApplyVerticalPanelLayout", Grid, Agents, Transcript, Prompt, fullscreen);

        private void UpdateCap(object? sender, EventArgs e) =>
            Invoke("UpdateAgentsPanelHeightCap", Grid, Agents, Transcript, Prompt);

        public void Arrange(double height)
        {
            for (var pass = 0; pass < 6; pass++)
            {
                Grid.Measure(new Size(800, height));
                Grid.Arrange(new Rect(0, 0, 800, height));
                Grid.UpdateLayout();
                if (Grid.IsMeasureValid && Grid.IsArrangeValid)
                    return;
            }
            Assert.Fail("Vertical layout did not converge.");
        }

        public void Dispose() => Grid.LayoutUpdated -= UpdateCap;

        private static void Invoke(string method, params object[] args) =>
            typeof(ProductionApp::SquadDash.MainWindow)
                .GetMethod(method, BindingFlags.NonPublic | BindingFlags.Static)!.Invoke(null, args);
    }

    private static Grid CreateGrid()
    {
        return GridFromRows(NamedElement(ReadXaml(), "MainGrid"));
    }

    private static XElement NamedElement(XDocument xaml, string name) =>
        xaml.Descendants().Single(e => (string?)e.Attribute(XamlNamespace + "Name") == name);

    private static Grid GridFromRows(XElement source)
    {
        var rows = source.Element(source.Name.Namespace + "Grid.RowDefinitions")!;
        var grid = new Grid();
        foreach (var row in rows.Elements())
        {
            grid.RowDefinitions.Add(new RowDefinition
            {
                Height = (GridLength)new GridLengthConverter().ConvertFromInvariantString(row.Attribute("Height")!.Value)!,
                MinHeight = double.Parse((string?)row.Attribute("MinHeight") ?? "0", CultureInfo.InvariantCulture)
            });
        }
        return grid;
    }

    private static XDocument ReadXaml()
    {
        var directory = TestContext.CurrentContext.TestDirectory;
        while (!string.IsNullOrEmpty(directory))
        {
            var path = Path.Combine(directory, "SquadDash", "MainWindow.xaml");
            if (File.Exists(path))
                return XDocument.Load(path);
            directory = Path.GetDirectoryName(directory);
        }
        throw new FileNotFoundException("Could not locate MainWindow.xaml.");
    }
}
