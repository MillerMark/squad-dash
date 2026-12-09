using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class TranscriptScrollControllerTests
{
    [TestCase(RoutedInputKind.MouseWheel)]
    [TestCase(RoutedInputKind.KeyboardPageUp)]
    [TestCase(RoutedInputKind.ScrollViewerLeftPointer)]
    public void PreserveViewportThroughLayout_RoutedInputBeforeContextIdle_CancelsPendingRestoration(
        RoutedInputKind inputKind)
    {
        WpfTestContext.Run(() =>
        {
            using var host = BuildHostWithTranscript();
            var rtb = host.RichTextBox;
            var sv = host.ScrollViewer;
            var controller = new TranscriptScrollController(rtb, Dispatcher.CurrentDispatcher);

            controller.ScrollToBottom();
            PumpDispatcher();

            controller.PreserveViewportThroughLayout(() => { }, "test");
            RaiseRoutedInput(inputKind, rtb, sv);
            sv.PageUp();
            PumpDispatcherThroughBackground();

            var offsetAfterInputScroll = sv.VerticalOffset;
            Assert.That(offsetAfterInputScroll, Is.LessThan(sv.ScrollableHeight - 1.0),
                "Setup failed: routed input should lead to a non-bottom reading position.");
            PumpDispatcher();

            Assert.That(controller.IsUserScrolledAway, Is.True,
                "Routed scroll input should lock the viewport away from tail-follow mode.");
            Assert.That(sv.VerticalOffset, Is.EqualTo(offsetAfterInputScroll).Within(2.0),
                "Deferred restoration must not override the reading position established by real input.");
        });
    }

    [Test]
    public void NearTopScroll_CoalescesPrependRequestsUntilContextIdle()
    {
        WpfTestContext.Run(() =>
        {
            using var host = BuildHostWithTranscript();
            var sv = host.ScrollViewer;
            var controller = new TranscriptScrollController(host.RichTextBox, Dispatcher.CurrentDispatcher);
            var requestCount = 0;
            controller.RequestPrependOlderTurns = () => requestCount++;

            controller.ScrollToBottom();
            PumpDispatcher();

            sv.ScrollToVerticalOffset(120);
            PumpDispatcherThroughBackground();
            sv.ScrollToVerticalOffset(80);
            PumpDispatcherThroughBackground();
            sv.ScrollToVerticalOffset(40);
            PumpDispatcherThroughBackground();

            Assert.That(requestCount, Is.Zero,
                "Prepend should wait until input/layout has had a chance to settle.");

            PumpDispatcher();

            Assert.That(requestCount, Is.EqualTo(1),
                "Multiple near-top scroll events in one dispatcher burst should coalesce to one prepend.");
        });
    }

    [Test]
    public void RevealDirectSubmission_OverridesReadingLock_WithoutChangingOrdinaryTailFollow()
    {
        WpfTestContext.Run(() =>
        {
            using var host = BuildHostWithTranscript();
            var sv = host.ScrollViewer;
            var controller = new TranscriptScrollController(host.RichTextBox, Dispatcher.CurrentDispatcher);

            controller.ScrollToBottom();
            PumpDispatcher();
            controller.ScrollToOffset(Math.Max(50, sv.ScrollableHeight * 0.35));
            PumpDispatcher();
            var readingOffset = sv.VerticalOffset;

            controller.RequestScrollToEnd();
            PumpDispatcher();
            Assert.That(sv.VerticalOffset, Is.EqualTo(readingOffset).Within(2.0),
                "Ordinary streaming and queue dispatch must preserve a scrolled-away viewport.");

            controller.RevealDirectSubmission();
            Dispatcher.CurrentDispatcher.Invoke(() => { }, DispatcherPriority.Render);
            PumpDispatcherThroughBackground();

            Assert.Multiple(() =>
            {
                Assert.That(sv.VerticalOffset, Is.EqualTo(sv.ScrollableHeight).Within(2.0));
                Assert.That(controller.IsUserScrolledAway, Is.False);
            });
        });
    }

    [Test]
    public void ThrottledScrollRichTextBox_DisablesInputMethodForReadOnlyTranscriptViewer()
    {
        WpfTestContext.Run(() =>
        {
            var richTextBox = new ThrottledScrollRichTextBox();

            Assert.Multiple(() =>
            {
                Assert.That(InputMethod.GetIsInputMethodEnabled(richTextBox), Is.False);
                Assert.That(InputMethod.GetPreferredImeState(richTextBox), Is.EqualTo(InputMethodState.Off));
            });
        });
    }

    [Test]
    public void PreserveViewportThroughLayout_BottomAnchor_StillRestoresBottom()
    {
        WpfTestContext.Run(() =>
        {
            using var host = BuildHostWithTranscript();
            var rtb = host.RichTextBox;
            var sv = host.ScrollViewer;
            var controller = new TranscriptScrollController(rtb, Dispatcher.CurrentDispatcher);

            controller.ScrollToBottom();
            PumpDispatcher();

            controller.PreserveViewportThroughLayout(() => { sv.ScrollToVerticalOffset(0); }, "bottom restore");
            PumpDispatcher();

            Assert.That(sv.VerticalOffset, Is.EqualTo(sv.ScrollableHeight).Within(2.0),
                "Bottom-anchored preservation should restore to bottom after deferred layout.");
            Assert.That(controller.IsUserScrolledAway, Is.False,
                "Bottom restoration should keep tail-follow enabled.");
        });
    }

    [Test]
    public void PreserveViewportThroughLayout_NestedRequests_StillRestoreCapturedAnchor()
    {
        WpfTestContext.Run(() =>
        {
            using var host = BuildHostWithTranscript();
            var rtb = host.RichTextBox;
            var sv = host.ScrollViewer;
            var controller = new TranscriptScrollController(rtb, Dispatcher.CurrentDispatcher);

            controller.ScrollToBottom();
            PumpDispatcher();

            var anchorOffset = Math.Max(50, sv.ScrollableHeight * 0.35);
            controller.ScrollToOffset(anchorOffset);
            PumpDispatcher();

            var capturedOffset = sv.VerticalOffset;

            controller.PreserveViewportThroughLayout(() =>
            {
                controller.PreserveViewportThroughLayout(() => { sv.ScrollToVerticalOffset(0); }, "inner");
            }, "outer");
            PumpDispatcher();

            Assert.That(sv.VerticalOffset, Is.EqualTo(capturedOffset).Within(2.0),
                "Nested preservation should still restore the outer captured anchor.");
            Assert.That(controller.IsUserScrolledAway, Is.True,
                "Restoring a non-bottom anchor should keep the user-away lock state.");
        });
    }

    [Test]
    public void PreserveViewportThroughLayout_ScrollViewerRightClick_DoesNotCancelPendingRestoration()
    {
        WpfTestContext.Run(() =>
        {
            using var host = BuildHostWithTranscript();
            var rtb = host.RichTextBox;
            var sv = host.ScrollViewer;
            var controller = new TranscriptScrollController(rtb, Dispatcher.CurrentDispatcher);

            controller.ScrollToBottom();
            PumpDispatcher();

            var anchorOffset = Math.Max(50, sv.ScrollableHeight * 0.35);
            controller.ScrollToOffset(anchorOffset);
            PumpDispatcher();
            var capturedOffset = sv.VerticalOffset;

            controller.PreserveViewportThroughLayout(() => { sv.ScrollToVerticalOffset(0); }, "right click");
            RaiseScrollViewerPreviewMouseDown(sv, MouseButton.Right);
            PumpDispatcher();

            Assert.That(sv.VerticalOffset, Is.EqualTo(capturedOffset).Within(2.0),
                "Non-navigation right-click should not cancel viewport restoration.");
            Assert.That(controller.IsUserScrolledAway, Is.True,
                "Restoring a non-bottom anchor must keep the user-away lock.");
        });
    }

    [Test]
    public void MaterializationViewportPreservation_IgnoresDeferredCorrectionsUntilIdle()
    {
        WpfTestContext.Run(() =>
        {
            using var host = BuildHostWithTranscript();
            var sv = host.ScrollViewer;
            var controller = new TranscriptScrollController(host.RichTextBox, Dispatcher.CurrentDispatcher);
            var viewportRequests = 0;
            controller.RequestMaterializeViewport = (_, _, _) => viewportRequests++;

            controller.ScrollToOffset(sv.ScrollableHeight * 0.35);
            PumpDispatcher();
            var capturedOffset = sv.VerticalOffset;
            Assert.That(controller.IsUserScrolledAway, Is.True, "Test setup must establish a reading lock.");
            viewportRequests = 0;

            var version = controller.BeginMaterializationViewportPreservation();
            sv.ScrollToVerticalOffset(0); // simulate WPF's deferred clamp during block replacement
            controller.ScrollToAbsoluteOffset(capturedOffset);
            controller.EndMaterializationViewportPreservation(version);
            PumpDispatcher();

            Assert.Multiple(() =>
            {
                Assert.That(sv.VerticalOffset, Is.EqualTo(capturedOffset).Within(2.0));
                Assert.That(controller.IsUserScrolledAway, Is.True,
                    "Layout-driven movement must not change the user's reading mode.");
                Assert.That(viewportRequests, Is.Zero,
                    "Layout corrections must not be mistaken for user scrolling and trigger more materialization.");
            });
        });
    }

    [Test]
    public void ViewportMaterialization_AtAbsoluteTop_RequestsForwardFill()
    {
        WpfTestContext.Run(() =>
        {
            using var host = BuildHostWithTranscript();
            var sv = host.ScrollViewer;
            var controller = new TranscriptScrollController(host.RichTextBox, Dispatcher.CurrentDispatcher);
            var requested = false;
            var fillForwardAtTop = false;

            controller.ScrollToBottom();
            PumpDispatcher();
            controller.RequestMaterializeViewport = (_, _, topFill) =>
            {
                requested = true;
                fillForwardAtTop |= topFill;
            };
            sv.ScrollToVerticalOffset(120);
            PumpDispatcherThroughBackground();
            requested = false;
            fillForwardAtTop = false;
            sv.ScrollToVerticalOffset(0);
            PumpDispatcherThroughBackground();

            Assert.Multiple(() =>
            {
                Assert.That(requested, Is.True);
                Assert.That(fillForwardAtTop, Is.True);
            });
        });
    }

    [Test]
    public void MaterializationViewportPreservation_UserInputCancelsGuardImmediately()
    {
        WpfTestContext.Run(() =>
        {
            using var host = BuildHostWithTranscript();
            var sv = host.ScrollViewer;
            var controller = new TranscriptScrollController(host.RichTextBox, Dispatcher.CurrentDispatcher);

            controller.ScrollToBottom();
            PumpDispatcher();
            var version = controller.BeginMaterializationViewportPreservation();
            RaisePreviewMouseWheel(host.RichTextBox, delta: 120);
            sv.PageUp();
            PumpDispatcherThroughBackground();
            controller.EndMaterializationViewportPreservation(version);
            PumpDispatcher();

            Assert.Multiple(() =>
            {
                Assert.That(controller.IsUserScrolledAway, Is.True);
                Assert.That(sv.VerticalOffset, Is.LessThan(sv.ScrollableHeight - 1.0),
                    "A real gesture must take ownership instead of being overwritten by idle loading.");
            });
        });
    }

    private static HostHandle BuildHostWithTranscript()
    {
        var rtb = new RichTextBox
        {
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
            Width = 640,
            Height = 320,
            Document = BuildDocument(),
        };

        rtb.ApplyTemplate();
        rtb.Measure(new Size(640, 320));
        rtb.Arrange(new Rect(0, 0, 640, 320));
        rtb.UpdateLayout();
        PumpDispatcher();

        var scrollViewer = rtb.Template?.FindName("PART_ContentHost", rtb) as ScrollViewer
            ?? FindScrollViewer(rtb)
            ?? throw new AssertionException("Failed to resolve transcript ScrollViewer.");

        return new HostHandle(rtb, scrollViewer);
    }

    private static FlowDocument BuildDocument()
    {
        var document = new FlowDocument();
        for (var i = 0; i < 800; i++)
            document.Blocks.Add(new Paragraph(new Run($"Line {i:D4}")));
        return document;
    }

    private static ScrollViewer? FindScrollViewer(DependencyObject parent)
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is ScrollViewer sv)
                return sv;

            var nested = FindScrollViewer(child);
            if (nested is not null)
                return nested;
        }

        return null;
    }

    private static void PumpDispatcher()
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        dispatcher.Invoke(() => { }, DispatcherPriority.Background);
        dispatcher.Invoke(() => { }, DispatcherPriority.ContextIdle);
        dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
    }

    private static void PumpDispatcherThroughBackground()
    {
        var dispatcher = Dispatcher.CurrentDispatcher;
        dispatcher.Invoke(() => { }, DispatcherPriority.Background);
    }

    private static void RaiseRoutedInput(RoutedInputKind inputKind, RichTextBox richTextBox, ScrollViewer scrollViewer)
    {
        switch (inputKind)
        {
            case RoutedInputKind.MouseWheel:
                RaisePreviewMouseWheel(richTextBox, delta: -120);
                break;
            case RoutedInputKind.KeyboardPageUp:
                RaisePreviewKeyDown(richTextBox, Key.PageUp);
                break;
            case RoutedInputKind.ScrollViewerLeftPointer:
                RaiseScrollViewerPreviewMouseDown(scrollViewer, MouseButton.Left);
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(inputKind), inputKind, "Unknown routed input kind.");
        }
    }

    private static void RaisePreviewMouseWheel(RichTextBox richTextBox, int delta)
    {
        var args = new MouseWheelEventArgs(Mouse.PrimaryDevice, Environment.TickCount, delta)
        {
            RoutedEvent = UIElement.PreviewMouseWheelEvent,
        };
        richTextBox.RaiseEvent(args);
    }

    private static void RaisePreviewKeyDown(RichTextBox richTextBox, Key key)
    {
        var source = PresentationSource.FromVisual(richTextBox) ?? new TestPresentationSource(richTextBox);
        var args = new KeyEventArgs(Keyboard.PrimaryDevice, source, Environment.TickCount, key)
        {
            RoutedEvent = Keyboard.PreviewKeyDownEvent,
        };
        richTextBox.RaiseEvent(args);
    }

    private static void RaiseScrollViewerPreviewMouseDown(ScrollViewer scrollViewer, MouseButton button)
    {
        var args = new MouseButtonEventArgs(Mouse.PrimaryDevice, Environment.TickCount, button)
        {
            RoutedEvent = UIElement.PreviewMouseDownEvent,
        };
        scrollViewer.RaiseEvent(args);
    }

    public enum RoutedInputKind
    {
        MouseWheel,
        KeyboardPageUp,
        ScrollViewerLeftPointer,
    }

    private sealed class TestPresentationSource : PresentationSource
    {
        private Visual? _rootVisual;

        public TestPresentationSource(Visual rootVisual)
        {
            _rootVisual = rootVisual;
        }

        public override Visual? RootVisual
        {
            get => _rootVisual;
            set => _rootVisual = value;
        }

        public override bool IsDisposed => false;

        protected override CompositionTarget? GetCompositionTargetCore() => null;
    }

    private sealed class HostHandle : IDisposable
    {
        public HostHandle(RichTextBox richTextBox, ScrollViewer scrollViewer)
        {
            RichTextBox = richTextBox;
            ScrollViewer = scrollViewer;
        }

        public RichTextBox RichTextBox { get; }

        public ScrollViewer ScrollViewer { get; }

        public void Dispose()
        {
        }
    }
}
