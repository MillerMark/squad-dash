using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using SquadDash;

namespace SquadDash.Tests;

[TestFixture]
[Apartment(ApartmentState.STA)]
[NonParallelizable]
internal sealed class TranscriptInactiveSelectionAdornerTests
{
    [SetUp]
    public void SetUp()
    {
        var application = Application.Current;
        if (application is null)
        {
            application = new Application();
            application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
            return;
        }

        if (application.Dispatcher.CheckAccess())
            application.ShutdownMode = ShutdownMode.OnExplicitShutdown;
    }

    [Test]
    public void VisibilityCycle_DetachesWhileAncestorIsCollapsedAndReattachesOnceWhenVisible()
    {
        var editor = new RichTextBox { Width = 240, Height = 120 };
        var transcriptHost = new Border { Child = editor };
        var decorator = new AdornerDecorator { Child = transcriptHost };
        var window = new Window
        {
            Content = decorator,
            Width = 300,
            Height = 180,
            ShowActivated = false,
            ShowInTaskbar = false,
            WindowStyle = WindowStyle.None,
        };

        try
        {
            window.Show();
            PumpDispatcher(window.Dispatcher);

            var adorner = TranscriptInactiveSelectionAdorner.Attach(editor);
            var layer = AdornerLayer.GetAdornerLayer(editor);
            Assert.That(layer, Is.Not.Null);
            Assert.That(Count(layer!, editor, adorner), Is.EqualTo(1));

            transcriptHost.Visibility = Visibility.Collapsed;
            PumpDispatcher(window.Dispatcher);
            Assert.That(Count(layer!, editor, adorner), Is.Zero);

            transcriptHost.Visibility = Visibility.Visible;
            PumpDispatcher(window.Dispatcher);
            Assert.That(Count(layer!, editor, adorner), Is.EqualTo(1));

            transcriptHost.Visibility = Visibility.Collapsed;
            transcriptHost.Visibility = Visibility.Visible;
            PumpDispatcher(window.Dispatcher);
            Assert.That(Count(layer!, editor, adorner), Is.EqualTo(1));
        }
        finally
        {
            window.Close();
            PumpDispatcher(window.Dispatcher);
        }
    }

    private static int Count(
        AdornerLayer layer,
        UIElement element,
        TranscriptInactiveSelectionAdorner expected) =>
        layer.GetAdorners(element)?.Count(adorner => ReferenceEquals(adorner, expected)) ?? 0;

    private static void PumpDispatcher(Dispatcher dispatcher) =>
        dispatcher.Invoke(() => { }, DispatcherPriority.ApplicationIdle);
}
