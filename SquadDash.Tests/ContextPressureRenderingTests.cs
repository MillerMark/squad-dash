extern alias ProductionApp;

using System.IO;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using P = ProductionApp::SquadDash;

namespace SquadDash.Tests;

[TestFixture, Apartment(ApartmentState.STA), NonParallelizable]
internal sealed class ContextPressureRenderingTests {
    [TestCase("Dark", 0)]
    [TestCase("Dark", 25)]
    [TestCase("Dark", 50)]
    [TestCase("Dark", 75)]
    [TestCase("Dark", 100)]
    [TestCase("Light", 0)]
    [TestCase("Light", 25)]
    [TestCase("Light", 50)]
    [TestCase("Light", 75)]
    [TestCase("Light", 100)]
    public void LoadedIndicator_RendersTrackAndProportionalFill(string theme, double score) {
        var indicator = new P.ContextPressureIndicator {
            Margin = new Thickness(0, 0, 20, 0),
            VerticalAlignment = VerticalAlignment.Center
        };
        var row = new StackPanel {
            Orientation = Orientation.Horizontal, Height = 40, VerticalAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 0, 114, 0)
        };
        row.Children.Add(indicator);
        var title = new TextBlock { Text = "SquadDash 1.0", VerticalAlignment = VerticalAlignment.Center };
        title.SetResourceReference(TextBlock.FontSizeProperty, "FontSizeBody");
        title.SetResourceReference(TextBlock.ForegroundProperty, "BodyText");
        row.Children.Add(title);
        var host = new Grid();
        host.Children.Add(row);
        var window = new Window {
            Content = host, Width = 640, Height = 100,
            ShowActivated = false, ShowInTaskbar = false, Left = -10000, Top = -10000
        };
        window.Resources.MergedDictionaries.Add(new ResourceDictionary {
            Source = new Uri($"pack://application:,,,/SquadDash.App;component/Themes/{theme}.xaml")
        });
        window.Resources["FontSizeBody"] = 20.8;
        row.SetResourceReference(Panel.BackgroundProperty, "AppSurface");
        var now = DateTimeOffset.UtcNow;
        var state = P.WorkspaceConversationState.Empty with {
            WorkstreamStableId = "render", WorkstreamDisplayName = "Render",
            ContextBoundaryOriginAt = now
        };
        indicator.Update(state, new P.ContextPressureResult(score, score, P.ContextPressureBand.Green, null), now);
        try {
            window.Show();
            Drain(window);
            var track = (Grid)indicator.Fill.Parent;
            void AssertRendering(double expectedScore) {
                Drain(window);
                var origin = track.TranslatePoint(new Point(), row);
                Assert.Multiple(() => {
                    Assert.That(indicator.IsAncestorOf(indicator.Fill), Is.True, "Fill must be in the rendered visual tree.");
                    Assert.That(indicator.Padding, Is.EqualTo(new Thickness(0, 0, 10, 0)),
                        "The Ctx label supplies the left gap; the indicator retains only its right gap.");
                    Assert.That(track.ActualWidth, Is.EqualTo(122 * title.FontSize / 20.8).Within(0.01));
                    Assert.That(indicator.ActualWidth,
                        Is.EqualTo(track.ActualWidth + indicator.Padding.Left + indicator.Padding.Right).Within(0.01));
                    Assert.That(track.ActualHeight, Is.EqualTo(title.FontSize * .35).Within(0.01));
                    Assert.That(row.TranslatePoint(new Point(row.ActualWidth, 0), host).X,
                        Is.EqualTo(host.ActualWidth - 114).Within(0.01));
                    Assert.That(origin.X + track.ActualWidth,
                        Is.EqualTo(title.TranslatePoint(new Point(), row).X - 30).Within(0.01));
                    Assert.That(track.Background, Is.SameAs(window.FindResource("SubtleBorder")));
                    Assert.That(indicator.Fill.Width, Is.EqualTo(track.ActualWidth * expectedScore / 100).Within(0.01));
                    Assert.That(indicator.Fill.ActualWidth, Is.EqualTo(indicator.Fill.Width).Within(0.01));
                    Assert.That(indicator.Fill.ActualHeight, Is.EqualTo(track.ActualHeight).Within(0.01));
                    Assert.That(origin.Y + track.ActualHeight,
                        Is.EqualTo(title.TranslatePoint(new Point(0, title.BaselineOffset), row).Y).Within(0.01));
                    Assert.That(track.TranslatePoint(new Point(), indicator).X,
                        Is.EqualTo(indicator.Padding.Left).Within(0.01));
                    Assert.That(origin.Y, Is.GreaterThanOrEqualTo(0));
                    Assert.That(origin.Y + track.ActualHeight, Is.LessThanOrEqualTo(row.ActualHeight));
                });
                var renderOrigin = track.TranslatePoint(new Point(), host);
                foreach (var dpi in new[] { 96.0, 144.0, 192.0 }) {
                    var bitmap = Render(host, dpi);
                    Save(bitmap, $"{theme}-{expectedScore}-font{title.FontSize}-width{indicator.ActualWidth}-dpi{dpi}");
                    var scale = dpi / 96;
                    var y = (int)((renderOrigin.Y + track.ActualHeight / 2) * scale);
                    if (expectedScore < 100)
                        AssertPixel(bitmap, (int)((renderOrigin.X + track.ActualWidth * (1 + expectedScore / 100) / 2) * scale), y,
                            ((SolidColorBrush)track.Background).Color);
                    if (expectedScore > 0)
                        AssertPixel(bitmap, (int)((renderOrigin.X + indicator.Fill.ActualWidth / 2) * scale), y,
                            ((SolidColorBrush)indicator.Fill.Background).Color);
                }
            }

            AssertRendering(score);
            foreach (var nextScore in new[] { 100.0, 25.0, 0.0, score }) {
                indicator.Update(state, new P.ContextPressureResult(nextScore, nextScore, P.ContextPressureBand.Green, null), now);
                AssertRendering(nextScore);
            }
            foreach (var width in new[] { 640.0, 800.0 }) {
                window.Width = width;
                foreach (var scale in new[] { .75, .875, 1.0, 1.125, 1.25, 1.4, 1.6 }) {
                    window.Resources["FontSizeBody"] = 13 * scale;
                    AssertRendering(score);
                }
            }
            indicator.Visibility = Visibility.Collapsed;
            Drain(window);
            indicator.Visibility = Visibility.Visible;
            AssertRendering(score);

            // Drive WPF's hover property without moving the user's physical pointer.
            var hoverKey = (DependencyPropertyKey)typeof(UIElement)
                .GetField("IsMouseOverPropertyKey", BindingFlags.Static | BindingFlags.NonPublic)!.GetValue(null)!;
            var beforeHover = Pixels(Render(host, 96));
            indicator.SetValue(hoverKey, true);
            Drain(window);
            Assert.That(indicator.GetValue(UIElement.IsMouseOverProperty), Is.True);
            Assert.That(Pixels(Render(host, 96)), Is.EqualTo(beforeHover), "Hover must not recolor the gauge.");
            indicator.SetValue(hoverKey, false);
            Dump(indicator);
        }
        finally {
            window.Close();
        }
    }

    private static void Drain(Window window) {
        window.Dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
        window.UpdateLayout();
    }

    internal static RenderTargetBitmap Render(FrameworkElement element, double dpi) {
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(element.ActualWidth * dpi / 96),
            (int)Math.Ceiling(element.ActualHeight * dpi / 96), dpi, dpi, PixelFormats.Pbgra32);
        var bounds = new Rect(0, 0, element.ActualWidth, element.ActualHeight);
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
            dc.DrawRectangle(new VisualBrush(element) { ViewboxUnits = BrushMappingMode.Absolute, Viewbox = bounds }, null, bounds);
        bitmap.Render(visual);
        return bitmap;
    }

    private static byte[] Pixels(BitmapSource bitmap) {
        var pixels = new byte[bitmap.PixelWidth * bitmap.PixelHeight * 4];
        bitmap.CopyPixels(pixels, bitmap.PixelWidth * 4, 0);
        return pixels;
    }

    internal static void AssertPixel(BitmapSource bitmap, int x, int y, Color color) {
        var pixel = new byte[4];
        bitmap.CopyPixels(new Int32Rect(x, y, 1, 1), pixel, 4, 0);
        Assert.That(pixel, Is.EqualTo(new[] { color.B, color.G, color.R, color.A }),
            $"Rendered pixel at ({x}, {y})");
    }

    internal static void Save(BitmapSource bitmap, string name) {
        var directory = Environment.GetEnvironmentVariable("SQUADDASH_CONTEXT_RENDER_ARTIFACTS");
        if (string.IsNullOrEmpty(directory)) return;
        Directory.CreateDirectory(directory);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using var stream = File.Create(Path.Combine(directory, $"context-{name}.png"));
        encoder.Save(stream);
    }

    private static void Dump(DependencyObject node, string indent = "") {
        var detail = node is FrameworkElement element
            ? $" actual={element.ActualWidth:F2}x{element.ActualHeight:F2} desired={element.DesiredSize} bounds={VisualTreeHelper.GetDescendantBounds(element)}"
            : "";
        TestContext.Out.WriteLine($"{indent}{node.GetType().Name}{detail}");
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
            Dump(VisualTreeHelper.GetChild(node, i), indent + "  ");
    }
}
