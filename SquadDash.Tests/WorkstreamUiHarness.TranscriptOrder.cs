using System.Windows.Controls;

namespace SquadDash.Tests;

internal sealed partial class WorkstreamUiHarness {
    private async Task TranscriptOrderRoundtrip() {
        await ReviewAction("StartA");
        var coordinator = ExecutionCoordinator;
        var document = Document(coordinator);
        var agent = Read(_window, "_reviewAgent")!;
        var livePane = Panes.Single(pane => ReferenceEquals(Thread(pane), agent));
        var agentOrder = Panes.Select(ThreadId).ToArray();
        Check(agentOrder.Length >= 3, "Fixture mixes saved and running agent panes");
        var columns = Named<Grid>("TranscriptPanelsGrid").ColumnDefinitions;
        columns[Grid.GetColumn(Border(livePane))].Width = new System.Windows.GridLength(2.25,
            System.Windows.GridUnitType.Star);

        object? coordinatorPane = null;
        foreach (var destination in new[] { "B", "C", "B" }) {
            await Select(destination);
            var retained = Panes.Single(pane => ReferenceEquals(Thread(pane), coordinator));
            coordinatorPane ??= retained;
            Check(ReferenceEquals(retained, coordinatorPane), "Foreign browsing retains the coordinator host");
            Check(Grid.GetColumn(Border(retained)) < Grid.GetColumn(Border(livePane)),
                "Retained coordinator stays left of its running agent while viewing another workstream");
            Check(Grid.GetColumn(Named<Border>("MainTranscriptBorder")) == 0,
                "Viewed coordinator remains first while foreign transcripts are visible");
            if (destination == "B")
                CheckPaneOrderAndWidths();

            await Select("A");
            Check(ReferenceEquals(Panes.Single(pane => ReferenceEquals(Thread(pane), coordinator)), coordinatorPane),
                "Returning retains the coordinator entry rather than moving its document");
            Check(Grid.GetColumn(Border(coordinatorPane)) == 0, "Returning coordinator is the leftmost transcript");
            Check(Panes.Where(pane => !ReferenceEquals(Thread(pane), coordinator)).Select(ThreadId)
                .SequenceEqual(agentOrder), "Running and inactive agents retain their original opened order");
            Check(Panes.Where(pane => !ReferenceEquals(Thread(pane), coordinator))
                .OrderBy(pane => Grid.GetColumn(Border(pane))).Select(ThreadId).SequenceEqual(agentOrder),
                "Actual grid columns retain the agent order");
            Check(ReferenceEquals(Panes.Single(pane => ReferenceEquals(Thread(pane), agent)), livePane),
                "Running agent pane is never recreated");
            Check(ReferenceEquals(Document(coordinator), document), "Coordinator document is unchanged");
            Check(Math.Abs(columns[Grid.GetColumn(Border(livePane))].Width.Value - 2.25) < 0.01,
                "Running agent retains its resized width");
            var panes = Panes;
            await Select("A");
            Check(Panes.SequenceEqual(panes), "Repeated selection does not reposition pane objects");
        }

        await ReviewAction("CompleteCoordinator");
        await ReviewAction("CompleteAgent");
        await Select("B");
        await Select("A");
        Check(Grid.GetColumn(Named<Border>("MainTranscriptBorder")) == 0,
            "Completed coordinator returns in the first position");
        Check(Panes.Select(ThreadId).SequenceEqual(agentOrder),
            "Completion does not discard the formerly running agent's saved position");
    }

    private async Task TranscriptOrderPrimaryAgent() {
        await ReviewAction("StartA");
        var agent = Read(_window, "_reviewAgent")!;
        await Select("B");
        var coordinatorPane = Panes.Single(pane => ReferenceEquals(Thread(pane), ExecutionCoordinator));
        Invoke(_window, "SelectTranscriptThreadCore", agent, false, false, null);
        await Arrange();
        await Select("A");
        Check(ReferenceEquals(Read(_window, "_selectedTranscriptThread"), agent),
            "Navigation preserves the active primary agent host");
        Check(Grid.GetColumn(Border(coordinatorPane)) == 0 &&
            Grid.GetColumn(Named<Border>("MainTranscriptBorder")) > 0,
            "Coordinator remains leftmost even when the primary host displays an agent");

        await Select("B");
        var detachedAgent = Thread(Panes.First(pane => ThreadId(pane).StartsWith("review-B-agent-")));
        Invoke(_window, "SelectTranscriptThreadCore", detachedAgent, false, false, null);
        await Arrange();
        Check(Grid.GetColumn(Border(coordinatorPane)) == 0,
            "Retained coordinator precedes the primary detached agent");
        await Select("B");
        Check(Grid.GetColumn(Named<Border>("MainTranscriptBorder")) == 0,
            "Reselecting the viewed coordinator updates the existing primary host's position");
        Check(((System.Windows.UIElement)Document(ViewedCoordinator).Parent).IsKeyboardFocused,
            "Coordinator activation restores focus after the owner-dependent layout rebuild");
    }
}
