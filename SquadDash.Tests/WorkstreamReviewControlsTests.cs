using System.Threading;
using System.Windows;
using System.Windows.Controls;
using NUnit.Framework;

namespace SquadDash.Tests;

[TestFixture]
[Apartment(ApartmentState.STA)]
internal sealed class WorkstreamReviewControlsTests {
    [Test]
    public void EveryControlDispatchesItsOwnActionWithoutRunningAnythingDuringConstruction() {
        var controls = new WorkstreamReviewControls("Navigation");
        var commands = new List<WorkstreamReviewAction>();
        controls.CommandRequested += commands.Add;
        Assert.That(commands, Is.Empty);
        foreach (var button in controls.Children.OfType<Button>())
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.That(commands, Is.EqualTo(WorkstreamReviewControls.Commands.Select(command => command.Action)));
    }

    [Test]
    public void ContextControlsDispatchEveryContextAndGeneralActionExactlyOnce() {
        var controls = new WorkstreamReviewControls("ContextBoundary");
        var commands = new List<WorkstreamReviewAction>();
        controls.CommandRequested += commands.Add;
        Assert.That(commands, Is.Empty);
        foreach (var button in controls.Children.OfType<Button>())
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        var expected = WorkstreamReviewControls.ContextCommands.Concat(WorkstreamReviewControls.Commands)
            .Select(command => command.Action).ToArray();
        Assert.That(commands, Is.EqualTo(expected));
        Assert.That(commands.Distinct().Count(), Is.EqualTo(Enum.GetValues<WorkstreamReviewAction>().Length));
    }

    [Test]
    public void ReviewControlsExposeResetReopenCompletionQueueAndExitExplicitly() {
        Assert.That(WorkstreamReviewControls.Commands.Select(command => command.Label),
            Is.SupersetOf(new[] {
                "Reset scenario", "Save and reopen", "Complete coordinator",
                "Complete agent and finalization", "Queue active draft (held)", "Exit simulation",
                "Dispatch first waiting queued item",
                "Enqueue and dispatch synthetic A", "Enqueue and dispatch synthetic B"
            }));
    }

    [Test]
    public void ExistingQueueDispatchIsDistinctFromDedicatedSyntheticDispatch() {
        var controls = new WorkstreamReviewControls("QueuedTargets");
        var commands = new List<WorkstreamReviewAction>();
        controls.CommandRequested += commands.Add;
        var button = controls.Children.OfType<Button>().Single(button =>
            Equals(button.Content, "Dispatch first waiting queued item"));
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Assert.That(commands, Is.EqualTo(new[] { WorkstreamReviewAction.DispatchFirstWaiting }));
        Assert.That(controls.Children.OfType<TextBlock>().Select(block => block.Text),
            Has.Some.Contains("stored target, not the viewed workstream"));
    }
}
