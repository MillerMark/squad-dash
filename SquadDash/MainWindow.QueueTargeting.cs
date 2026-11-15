using System.Windows;
using System.Windows.Controls;

namespace SquadDash;

public partial class MainWindow
{
    private WorkstreamTargetPresentation GetQueuedWorkstreamPresentation(
        PromptQueueItem item, IReadOnlyList<WorkstreamDescriptor> workstreams) =>
        WorkstreamTargetPresentation.For(item, _promptQueueCoordinator.ViewedWorkstreamId, workstreams);

    private FrameworkElement CreateQueuedWorkstreamGlyph(
        PromptQueueItem item, IReadOnlyList<WorkstreamDescriptor> workstreams, TextBlock label) =>
        GetQueuedWorkstreamPresentation(item, workstreams)
            .CreateGlyph(() => (FrameworkElement)FindResource("TargetIcon"), label);

    private void RefreshQueuedWorkstreamIndicators()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(new Action(RefreshQueuedWorkstreamIndicators));
            return;
        }
        if (!_promptQueueCoordinator.IsConfigured)
            return;

        var tabs = QueueTabStrip.Children.OfType<Border>().Where(tab => tab.Tag is string).ToArray();
        if (!tabs.Select(tab => (string)tab.Tag).SequenceEqual(_promptQueue.Items.Reverse().Select(item => item.Id)) ||
            tabs.Any(tab => tab.Child is not StackPanel panel ||
                !panel.Children.OfType<FrameworkElement>().Any(child => child.Tag is WorkstreamTargetPresentation)))
        {
            // Dispatch completion can remove an item. Preserve structural queue refreshes,
            // but do not replace a live native menu just because its target changed.
            SyncQueuePanel();
            return;
        }

        var workstreams = _promptQueueCoordinator.GetWorkstreams();
        var items = _promptQueue.Items.ToDictionary(item => item.Id);
        foreach (var tab in tabs)
        {
            if (tab.Tag is not string id || !items.TryGetValue(id, out var item) ||
                tab.Child is not StackPanel panel)
                continue;
            var glyph = panel.Children.OfType<FrameworkElement>()
                .FirstOrDefault(child => child.Tag is WorkstreamTargetPresentation);
            if (glyph is null)
                continue;
            GetQueuedWorkstreamPresentation(item, workstreams).ApplyTo(glyph);
        }
    }
}
