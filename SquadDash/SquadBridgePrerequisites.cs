using System;
using System.Threading.Tasks;

namespace SquadDash;

internal static class SquadBridgePrerequisites {
    // Intersection of the embedded SDK and production parser dependencies in Squad.SDK/package-lock.json.
    internal const string NodeRequirement = SquadNodePrerequisites.BridgeNodeEngine;

    internal static bool SupportsNode(string? versionText) =>
        SquadNodePrerequisites.SatisfiesEngine(versionText, NodeRequirement);

    internal static async Task<SquadPrerequisiteCheckResult> ValidateAsync(
        string nodeExecutable, IProcessRunner runner) {
        var probe = await runner.RunAsync(nodeExecutable, ["--version"], TimeSpan.FromSeconds(5))
            .ConfigureAwait(false);
        if (!probe.TimedOut && probe.ExitCode == 0 && SupportsNode(probe.Stdout?.Trim()))
            return SquadPrerequisiteCheckResult.SuccessResult;

        var detail = probe.TimedOut ? "version probe timed out" :
            $"reported '{probe.Stdout?.Trim()}' (exit {probe.ExitCode}): {probe.Stderr}";
        return new SquadPrerequisiteCheckResult(false,
            $"Embedded Squad SDK bridge requires Node.js {NodeRequirement}. " +
            $"Bridge executable '{nodeExecutable}' {detail}. " +
            "This is independent of the selected Squad CLI; a standalone CLI carries its own Node runtime.",
            ["node"]);
    }
}
