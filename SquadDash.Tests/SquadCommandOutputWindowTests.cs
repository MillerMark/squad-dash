using System.Diagnostics;
using System.Reflection;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace SquadDash.Tests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[NonParallelizable]
internal sealed class SquadCommandOutputWindowTests {
    [Test]
    public void ProgressBar_RendersThemeTroughAndAnimatedAccentAcrossThemeChanges() {
        var window = CreateWindow();
        try {
            window.Show();
            var bar = Descendants<ProgressBar>(window).Single();
            Color? previousTrough = null;
            foreach (var theme in new[] { "Dark", "Light", "Dark" }) {
                window.Resources.MergedDictionaries.Clear();
                window.Resources.MergedDictionaries.Add(LoadTheme(theme));
                window.UpdateLayout();
                Pump(TimeSpan.FromMilliseconds(350));

                var trough = ((SolidColorBrush)window.FindResource("TrackSurface")).Color;
                var accent = ((SolidColorBrush)window.FindResource("ActionLinkText")).Color;
                var movingIndicator = (Border)bar.Template.FindName("MovingIndicator", bar);
                var transform = (TranslateTransform)movingIndicator.RenderTransform;
                var pixels = RenderPixels(bar);
                Assert.Multiple(() => {
                    Assert.That(trough, Is.Not.EqualTo(previousTrough), "Switching themes must recolor the rendered trough.");
                    Assert.That(CountColor(pixels, trough), Is.GreaterThan(600), "The actual pixels, not just Background, must use the theme trough.");
                    Assert.That(CountColor(pixels, accent), Is.GreaterThan(50), "The moving bar must render the theme accent.");
                    Assert.That(transform.HasAnimatedProperties, Is.True);
                });
                var position = transform.X;
                Pump(TimeSpan.FromMilliseconds(100));
                Assert.That(transform.X, Is.Not.EqualTo(position), "The indeterminate bar must keep moving.");
                previousTrough = trough;
            }
        }
        finally {
            window.Close();
        }
    }

    [Test]
    public void LiveOutput_ReplacesPlaceholderAndCompleteOutputAppendsSummaryWithoutRebuild() {
        var window = CreateWindow();
        try {
            window.Show();
            var progress = (IProgress<string>)window;
            progress.Report("first");
            for (var i = 0; i < 100; i++)
                progress.Report($"line {i}");
            window.UpdateLayout();
            var output = Descendants<RichTextBox>(window).Single();
            PumpUntil(() => GetText(output).Contains("line 99" + Environment.NewLine));
            var liveDocument = output.Document;

            Assert.Multiple(() => {
                Assert.That(GetText(output), Does.StartWith("first" + Environment.NewLine));
                Assert.That(GetText(output), Does.Not.Contain("Executing command"));
                Assert.That(GetText(output), Does.EndWith("line 99" + Environment.NewLine));
                Assert.That(output.VerticalOffset, Is.GreaterThan(0));
                Assert.That(output.VerticalOffset + output.ViewportHeight,
                    Is.GreaterThanOrEqualTo(output.ExtentHeight - 1));
            });

            window.CompleteOutput("Exit code: 7" + Environment.NewLine + "Execution error: failed", "fallback text");
            var completedText = GetText(output);
            Assert.Multiple(() => {
                Assert.That(ReferenceEquals(liveDocument, output.Document), Is.True);
                Assert.That(completedText, Does.EndWith("Execution error: failed" + Environment.NewLine));
                Assert.That(completedText, Does.Contain("line 99" + Environment.NewLine + "Exit code: 7"));
            });

            progress.Report("late notification");
            window.AppendOutputLine("late notification 2");
            Pump(TimeSpan.FromMilliseconds(50));
            Assert.That(GetText(output), Is.EqualTo(completedText));
        }
        finally {
            window.Close();
        }
    }

    [Test]
    public void CompleteOutput_UsesFallbackWhenNoLiveOutput() {
        var window = CreateWindow();
        try {
            window.Show();
            window.CompleteOutput("Exit code: 0", "fallback output" + Environment.NewLine + "with details");
            Assert.That(GetText(Descendants<RichTextBox>(window).Single()),
                Is.EqualTo("fallback output" + Environment.NewLine + "with details"));
        }
        finally {
            window.Close();
        }
    }

    [Test]
    public void BusyLabel_UpdatesElapsedTimeAndStopsOnCompletionAndClose() {
        var window = CreateWindow();
        try {
            window.Show();
            var label = Descendants<TextBlock>(window).Single(text => text.Text.StartsWith("Executing command"));
            var timer = (DispatcherTimer)typeof(SquadCommandOutputWindow)
                .GetField("_elapsedTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            var outputTimer = (DispatcherTimer)typeof(SquadCommandOutputWindow)
                .GetField("_outputFlushTimer", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(window)!;
            Assert.That(label.Text, Is.EqualTo("Executing command\u2026 0:00"));
            PumpUntil(() => label.Text != "Executing command\u2026 0:00");
            Assert.That(label.Text, Does.StartWith("Executing command\u2026 0:"));

            window.SetBusy(false);
            Assert.Multiple(() => {
                Assert.That(timer.IsEnabled, Is.False);
                Assert.That(outputTimer.IsEnabled, Is.False);
                Assert.That(label.Text, Is.Empty);
                Assert.That(label.Visibility, Is.EqualTo(Visibility.Collapsed));
            });
            window.SetBusy(true);
            Assert.Multiple(() => {
                Assert.That(timer.IsEnabled, Is.True);
                Assert.That(outputTimer.IsEnabled, Is.True);
            });
            window.Close();
            window.SetBusy(true);
            Assert.Multiple(() => {
                Assert.That(timer.IsEnabled, Is.False);
                Assert.That(outputTimer.IsEnabled, Is.False);
                Assert.That(label.Text, Is.Empty);
            });
        }
        finally {
            window.Close();
        }
    }

    [Test]
    public void Report_FromWorkerThreadPreservesOrderAndBlankLines() {
        var window = CreateWindow();
        try {
            window.Show();
            var progress = (IProgress<string>)window;
            Task.Run(() => {
                progress.Report("line 1");
                progress.Report("");
                progress.Report("line 3");
            }).GetAwaiter().GetResult();
            var output = Descendants<RichTextBox>(window).Single();
            PumpUntil(() => GetText(output).Contains("line 3"));
            Assert.That(GetText(output), Is.EqualTo("line 1" + Environment.NewLine + Environment.NewLine + "line 3" + Environment.NewLine));
        }
        finally {
            window.Close();
        }
    }

    [Test]
    public void FlushBatch_ProcessesAtMostMaxBatchPerTick() {
        var window = CreateWindow();
        try {
            window.Show();
            var batchSize = (int)typeof(SquadCommandOutputWindow)
                .GetField("MaxLinesPerRenderBatch", BindingFlags.Static | BindingFlags.NonPublic)!
                .GetRawConstantValue()!;
            var flushBatch = typeof(SquadCommandOutputWindow)
                .GetMethod("FlushPendingOutputBatch", BindingFlags.Instance | BindingFlags.NonPublic)!;
            var progress = (IProgress<string>)window;

            for (var i = 0; i < batchSize + 5; i++)
                progress.Report($"line {i}");

            var firstBatch = (int)flushBatch.Invoke(window, new object[] { batchSize })!;
            var textAfterFirstBatch = GetText(Descendants<RichTextBox>(window).Single());
            Assert.Multiple(() => {
                Assert.That(firstBatch, Is.EqualTo(batchSize));
                Assert.That(textAfterFirstBatch, Does.Contain($"line {batchSize - 1}" + Environment.NewLine));
                Assert.That(textAfterFirstBatch, Does.Not.Contain($"line {batchSize}" + Environment.NewLine));
            });

            var secondBatch = (int)flushBatch.Invoke(window, new object[] { batchSize })!;
            Assert.That(secondBatch, Is.EqualTo(5));
        }
        finally {
            window.Close();
        }
    }

    [Test]
    public void LiveOutput_PreservesAnsiStyleAcrossBatchBoundaryIncludingStyleOnlyLine() {
        var window = CreateWindow();
        try {
            window.Show();
            var batchSize = (int)typeof(SquadCommandOutputWindow)
                .GetField("MaxLinesPerRenderBatch", BindingFlags.Static | BindingFlags.NonPublic)!
                .GetRawConstantValue()!;
            var progress = (IProgress<string>)window;

            for (var i = 0; i < batchSize - 1; i++)
                progress.Report($"plain {i}");
            progress.Report("\u001b[32;1m");
            progress.Report("styled across batch");
            progress.Report("\u001b[0m");
            progress.Report("plain tail");

            var output = Descendants<RichTextBox>(window).Single();
            PumpUntil(() => GetText(output).Contains("plain tail" + Environment.NewLine));

            var styledRun = FindRunContaining(output, "styled across batch");
            var tailRun = FindRunContaining(output, "plain tail");

            Assert.Multiple(() => {
                Assert.That(((SolidColorBrush)styledRun.Foreground!).Color, Is.EqualTo(Color.FromRgb(0x0D, 0xBC, 0x79)));
                Assert.That(styledRun.FontWeight, Is.EqualTo(FontWeights.Bold));
                Assert.That(tailRun.ReadLocalValue(TextElement.ForegroundProperty), Is.EqualTo(DependencyProperty.UnsetValue));
                Assert.That(tailRun.Foreground, Is.EqualTo(output.Foreground));
                Assert.That(tailRun.FontWeight, Is.EqualTo(FontWeights.Normal));
            });
        }
        finally {
            window.Close();
        }
    }

    [Test]
    public void CompleteOutput_SummaryUsesDefaultStyleAfterColoredLiveOutput() {
        var window = CreateWindow();
        try {
            window.Show();
            var progress = (IProgress<string>)window;
            progress.Report("\u001b[31mred line");
            var output = Descendants<RichTextBox>(window).Single();
            PumpUntil(() => GetText(output).Contains("red line" + Environment.NewLine));

            window.CompleteOutput("summary line", "fallback text");
            var summaryRun = FindRunContaining(output, "summary line");

            Assert.That(summaryRun.ReadLocalValue(TextElement.ForegroundProperty), Is.EqualTo(DependencyProperty.UnsetValue));
            Assert.That(summaryRun.Foreground, Is.EqualTo(output.Foreground));
        }
        finally {
            window.Close();
        }
    }

    [Test]
    public void CompleteOutput_FlushesQueuedLinesBeforeAppendingSummary() {
        var window = CreateWindow();
        try {
            window.Show();
            var progress = (IProgress<string>)window;
            progress.Report("queued line");

            window.CompleteOutput("summary line", "fallback text");
            var text = GetText(Descendants<RichTextBox>(window).Single());

            Assert.That(text, Is.EqualTo("queued line" + Environment.NewLine + "summary line" + Environment.NewLine));
        }
        finally {
            window.Close();
        }
    }

    [Test]
    public void Close_ClearsQueuedOutputAndStopsFlushTimer() {
        var window = CreateWindow();
        try {
            window.Show();
            var progress = (IProgress<string>)window;
            for (var i = 0; i < 500; i++)
                progress.Report($"line {i}");

            window.Close();

            var queue = (Queue<string>)typeof(SquadCommandOutputWindow)
                .GetField("_pendingOutputLines", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(window)!;
            var gate = typeof(SquadCommandOutputWindow)
                .GetField("_pendingOutputGate", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(window)!;
            var timer = (DispatcherTimer)typeof(SquadCommandOutputWindow)
                .GetField("_outputFlushTimer", BindingFlags.Instance | BindingFlags.NonPublic)!
                .GetValue(window)!;

            lock (gate) {
                Assert.That(queue.Count, Is.EqualTo(0));
            }
            Assert.That(timer.IsEnabled, Is.False);
        }
        finally {
            window.Close();
        }
    }

    private static SquadCommandOutputWindow CreateWindow() {
        var window = new SquadCommandOutputWindow("Command feedback", "Executing command\u2026", isBusy: true) {
            ShowActivated = false,
            ShowInTaskbar = false
        };
        window.Resources.MergedDictionaries.Add(LoadTheme("Dark"));
        window.Resources["MonoFont"] = new FontFamily("Consolas");
        window.Resources["FontSizeNormal"] = 14.0;
        return window;
    }

    private static ResourceDictionary LoadTheme(string theme) {
        var directory = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
        while (directory != null && !Directory.Exists(Path.Combine(directory.FullName, "SquadDash")))
            directory = directory.Parent;
        var source = directory?.FullName ?? throw new DirectoryNotFoundException("SquadDash source not found.");
        using var stream = File.OpenRead(Path.Combine(source, "SquadDash", "Themes", theme + ".xaml"));
        return (ResourceDictionary)XamlReader.Load(stream);
    }

    // TextRange always serializes a trailing "\r\n" for the implicit paragraph/document end,
    // regardless of what was actually appended; strip exactly that one so assertions can compare
    // against the text that was actually written (mirroring the old TextBox.Text semantics).
    private static string GetText(RichTextBox box) {
        var text = new TextRange(box.Document.ContentStart, box.Document.ContentEnd).Text;
        return text.EndsWith("\r\n", StringComparison.Ordinal) ? text[..^2] : text;
    }

    private static IEnumerable<T> Descendants<T>(DependencyObject parent) where T : DependencyObject {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++) {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match) yield return match;
            foreach (var descendant in Descendants<T>(child)) yield return descendant;
        }
    }

    private static byte[] RenderPixels(FrameworkElement element) {
        var width = (int)element.ActualWidth;
        var height = (int)element.ActualHeight;
        var bitmap = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(element);
        var pixels = new byte[width * height * 4];
        bitmap.CopyPixels(pixels, width * 4, 0);
        return pixels;
    }

    private static int CountColor(byte[] pixels, Color color) {
        var count = 0;
        for (var i = 0; i < pixels.Length; i += 4)
            if (pixels[i] == color.B && pixels[i + 1] == color.G && pixels[i + 2] == color.R && pixels[i + 3] == color.A)
                count++;
        return count;
    }

    private static void Pump(TimeSpan duration) {
        var frame = new DispatcherFrame();
        var timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = duration };
        timer.Tick += (_, _) => {
            timer.Stop();
            frame.Continue = false;
        };
        timer.Start();
        Dispatcher.PushFrame(frame);
    }

    private static void PumpUntil(Func<bool> condition) {
        var elapsed = Stopwatch.StartNew();
        while (!condition() && elapsed.Elapsed < TimeSpan.FromSeconds(5))
            Pump(TimeSpan.FromMilliseconds(20));
        Assert.That(condition(), Is.True, "The dispatcher did not deliver the expected update.");
    }

    private static Run FindRunContaining(RichTextBox box, string expectedText) {
        foreach (var block in box.Document.Blocks.OfType<Paragraph>())
            foreach (var inline in block.Inlines)
                if (inline is Run run && run.Text.Contains(expectedText, StringComparison.Ordinal))
                    return run;
        throw new AssertionException($"Expected to find a run containing '{expectedText}'.");
    }
}
