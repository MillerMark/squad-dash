using System;
using System.Diagnostics;

namespace SquadDash;

internal static class ApplicationRelaunchService {
    // The caller must supply the current review state, including in detached launchers.
    // Neither --app-root nor unverified review arguments prove child-process isolation.
    public static void ThrowIfReviewRelaunchForbidden(bool isReviewActive) {
        if (isReviewActive)
            throw new InvalidOperationException(
                "Application relaunch and new-window launches are disabled during workstream review " +
                "because child-process review isolation cannot be guaranteed.");
    }

    public static Process Start(ProcessStartInfo startInfo, bool isReviewActive) =>
        Start(startInfo, isReviewActive, Process.Start);

    internal static Process Start(
        ProcessStartInfo startInfo,
        bool isReviewActive,
        Func<ProcessStartInfo, Process?> startProcess) {
        ThrowIfReviewRelaunchForbidden(isReviewActive);
        ArgumentNullException.ThrowIfNull(startInfo);
        ArgumentNullException.ThrowIfNull(startProcess);

        return startProcess(startInfo)
            ?? throw new InvalidOperationException("Failed to launch the application process.");
    }
}
