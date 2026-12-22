using System;

namespace SquadDash;

internal static class ExceptionTraceFormatter {
    public static string Format(Exception exception) {
        ArgumentNullException.ThrowIfNull(exception);

        // Keep the complete exception chain and stack trace in one physical trace entry.
        // Multi-line exception text otherwise produces untagged continuation lines that are
        // difficult to filter in the Trace window and in workspace trace.log files.
        var detail = exception.ToString()
            .Replace("\r\n", " | ", StringComparison.Ordinal)
            .Replace("\n", " | ", StringComparison.Ordinal)
            .Replace("\r", " | ", StringComparison.Ordinal);

        return $"type={exception.GetType().FullName} hresult=0x{exception.HResult:X8} detail={detail}";
    }
}
