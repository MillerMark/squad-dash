namespace SquadDash.Tests;

[TestFixture]
internal sealed class PlanProtocolHostCommandPolicyTests
{
    [Test]
    public void PlanProtocolTurn_SuppressesGenericHostCommands()
    {
        HostCommandInvocation[] commands =
        [
            new("stop_loop"),
            new("inject_text", new Dictionary<string, string> { ["text"] = "continue" }),
        ];

        var filtered = PlanProtocolHostCommandPolicy.FilterForExecution(
            commands,
            planProtocolTurn: true);

        Assert.That(filtered, Is.Empty);
    }

    [Test]
    public void OrdinaryTurn_PreservesGenericHostCommands()
    {
        HostCommandInvocation[] commands = [new("stop_loop")];

        var filtered = PlanProtocolHostCommandPolicy.FilterForExecution(
            commands,
            planProtocolTurn: false);

        Assert.That(filtered, Is.SameAs(commands));
    }

    [TestCase("stop_loop")]
    [TestCase("start_loop")]
    public void PlanProtocolTurn_SuppressesLegacySquadDashCommands(string command)
    {
        Assert.That(
            PlanProtocolHostCommandPolicy.ShouldExecuteLegacyCommand(
                command,
                planProtocolTurn: true),
            Is.False);
    }

    [Test]
    public void OrdinaryTurn_PreservesLegacySquadDashCommand()
    {
        Assert.That(
            PlanProtocolHostCommandPolicy.ShouldExecuteLegacyCommand(
                "stop_loop",
                planProtocolTurn: false),
            Is.True);
    }

    [Test]
    public void Router_PlanProtocolTurnDoesNotInvokeLegacyCommandCallback()
    {
        var invoked = false;

        var routed = PlanProtocolHostCommandRouter.RouteLegacyCommand(
            "stop_loop",
            planProtocolTurn: true,
            _ => invoked = true);

        Assert.Multiple(() =>
        {
            Assert.That(routed, Is.False);
            Assert.That(invoked, Is.False);
        });
    }

    [Test]
    public void Router_OrdinaryTurnInvokesLegacyCommandCallback()
    {
        string? received = null;

        var routed = PlanProtocolHostCommandRouter.RouteLegacyCommand(
            "stop_loop",
            planProtocolTurn: false,
            command => received = command);

        Assert.Multiple(() =>
        {
            Assert.That(routed, Is.True);
            Assert.That(received, Is.EqualTo("stop_loop"));
        });
    }

    [Test]
    public void Router_PlanProtocolTurnParsesButDoesNotExecuteGenericCommands()
    {
        var executor = new HostCommandExecutor();
        var invoked = false;
        executor.Register(new RecordingCommandHandler("stop_loop", () => invoked = true));
        var response = "HOST_COMMAND_JSON:\n[{\"command\":\"stop_loop\"}]";

        var routed = PlanProtocolHostCommandRouter.Route(
            response,
            planProtocolTurn: true,
            executor,
            new HostCommandRegistry(),
            workspaceFolder: null);

        Assert.Multiple(() =>
        {
            Assert.That(routed.SuppressedCommandCount, Is.EqualTo(1));
            Assert.That(routed.CommandResults, Is.Empty);
            Assert.That(invoked, Is.False);
        });
    }

    [Test]
    public void Router_OrdinaryTurnStillExecutesGenericCommands()
    {
        var executor = new HostCommandExecutor();
        var invoked = false;
        executor.Register(new RecordingCommandHandler("stop_loop", () => invoked = true));
        var response = "HOST_COMMAND_JSON:\n[{\"command\":\"stop_loop\"}]";

        var routed = PlanProtocolHostCommandRouter.Route(
            response,
            planProtocolTurn: false,
            executor,
            new HostCommandRegistry(),
            workspaceFolder: null);

        Assert.Multiple(() =>
        {
            Assert.That(routed.SuppressedCommandCount, Is.Zero);
            Assert.That(routed.CommandResults, Has.Count.EqualTo(1));
            Assert.That(routed.CommandResults![0].Result.Success, Is.True);
            Assert.That(invoked, Is.True);
        });
    }

    private sealed class RecordingCommandHandler : IHostCommandHandler
    {
        private readonly Action _execute;

        internal RecordingCommandHandler(string commandName, Action execute)
        {
            CommandName = commandName;
            _execute = execute;
        }

        public string CommandName { get; }

        public HostCommandResult Execute(IReadOnlyDictionary<string, string> parameters)
        {
            _execute();
            return new HostCommandResult(true);
        }
    }
}
