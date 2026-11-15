extern alias ProductionApp;

using System.Globalization;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shell;
using System.Xml.Linq;

namespace SquadDash.Tests;

[TestFixture]
[Apartment(ApartmentState.STA)]
internal sealed class MainWindowVerticalLayoutTests
{
    private static readonly XNamespace XamlNamespace = "http://schemas.microsoft.com/winfx/2006/xaml";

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

    [TestCase(750, 250)]
    [TestCase(650, 150)]
    [TestCase(1000, 500)]
    public void XamlRows_ProtectLowerPanelsAndAllocateRemainderToAgents(double height, double agentsHeight)
    {
        var grid = CreateGrid();
        Arrange(grid, height);
        AssertRows(grid, agentsHeight, 250, 250);
    }

    [Test]
    public void WindowMargins_ComeOutOfAgentsAllocation()
    {
        var xaml = ReadXaml();
        var main = xaml.Descendants().Single(e => (string?)e.Attribute(XamlNamespace + "Name") == "MainGrid");
        var margin = (Thickness)new ThicknessConverter().ConvertFromInvariantString(main.Attribute("Margin")!.Value)!;
        var grid = CreateGrid();
        Arrange(grid, 750 - margin.Top - margin.Bottom);
        AssertRows(grid, 250 - margin.Top - margin.Bottom, 250, 250);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ViewTransitions_RestoreMinimaAndFlexibleRegion(bool promptOnTop)
    {
        var grid = CreateGrid();
        var agents = new Border();
        var transcript = new Border();
        var prompt = new Border();
        Grid.SetRow(agents, 2);
        Grid.SetRow(transcript, promptOnTop ? 5 : 4);
        Grid.SetRow(prompt, promptOnTop ? 4 : 5);
        grid.Children.Add(agents);
        grid.Children.Add(transcript);
        grid.Children.Add(prompt);

        void Apply(bool fullscreen = false)
        {
            typeof(ProductionApp::SquadDash.MainWindow)
                .GetMethod("ApplyVerticalPanelLayout", BindingFlags.NonPublic | BindingFlags.Static)!
                .Invoke(null, new object[] { grid, agents, transcript, prompt, fullscreen });
            Arrange(grid, 750);
        }

        void AssertPanel(FrameworkElement panel, double height, double minimum)
        {
            var row = grid.RowDefinitions[Grid.GetRow(panel)];
            Assert.That(row.ActualHeight, Is.EqualTo(height).Within(0.01));
            Assert.That(row.MinHeight, Is.EqualTo(minimum));
        }

        Apply();
        AssertPanel(agents, 250, 0);
        AssertPanel(transcript, 250, 250);
        AssertPanel(prompt, 250, 250);

        agents.Visibility = Visibility.Collapsed;
        prompt.Visibility = Visibility.Collapsed;
        Apply();
        AssertPanel(agents, 0, 0);
        AssertPanel(transcript, 750, 250);
        AssertPanel(prompt, 0, 0);

        prompt.Visibility = Visibility.Visible;
        Apply();
        AssertPanel(transcript, 500, 250);
        AssertPanel(prompt, 250, 250);

        transcript.Visibility = Visibility.Collapsed;
        Apply(fullscreen: true);
        AssertPanel(transcript, 0, 0);
        AssertPanel(prompt, 750, 250);

        agents.Visibility = Visibility.Visible;
        transcript.Visibility = Visibility.Visible;
        Apply();
        AssertPanel(agents, 250, 0);
        AssertPanel(transcript, 250, 250);
        AssertPanel(prompt, 250, 250);
        Arrange(grid, 1000);
        AssertPanel(agents, 500, 0);
        AssertPanel(transcript, 250, 250);
        AssertPanel(prompt, 250, 250);
    }

    private static void Arrange(Grid grid, double height)
    {
        grid.Measure(new Size(800, height));
        grid.Arrange(new Rect(0, 0, 800, height));
    }

    private static void AssertRows(Grid grid, double agents, double transcript, double prompt)
    {
        Assert.Multiple(() =>
        {
            Assert.That(grid.RowDefinitions[2].Height.IsStar, Is.True);
            Assert.That(grid.RowDefinitions[2].ActualHeight, Is.EqualTo(agents).Within(0.01));
            Assert.That(grid.RowDefinitions[4].MinHeight, Is.EqualTo(250));
            Assert.That(grid.RowDefinitions[4].ActualHeight, Is.EqualTo(transcript).Within(0.01));
            Assert.That(grid.RowDefinitions[5].MinHeight, Is.EqualTo(250));
            Assert.That(grid.RowDefinitions[5].ActualHeight, Is.EqualTo(prompt).Within(0.01));
        });
    }

    private static Grid CreateGrid()
    {
        var xaml = ReadXaml();
        var main = xaml.Descendants().Single(e => (string?)e.Attribute(XamlNamespace + "Name") == "MainGrid");
        var rows = main.Element(main.Name.Namespace + "Grid.RowDefinitions")!;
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
