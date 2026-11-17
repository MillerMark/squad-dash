using System;
using System.Diagnostics;
using System.IO;
using System.Text;

namespace SquadDash;

// Only this fixed local responder may pass the review barrier. It never loads
// the SDK, credentials, tools, or a network client.
internal static class ContextReviewProvider {
    internal static void Validate(WorkstreamReviewSession owner) {
        if (!ReferenceEquals(WorkstreamReviewSession.Current, owner) || !owner.HasLiveLease ||
            !owner.Scenario.StartsWith("Context", StringComparison.Ordinal))
            throw new InvalidOperationException("A live isolated Context V1 profile is required.");
        WorkstreamReviewSession.ThrowIfWorkspaceForbidden(owner.WorkspacePath);
    }

    internal static ProcessStartInfo CreateStartInfo(WorkstreamReviewSession owner) {
        Validate(owner);
        var root = owner.StateRoot.Replace("'", "''");
        var script = $$"""
            $ErrorActionPreference = 'Stop'
            $root = '{{root}}'
            while ($null -ne ($line = [Console]::In.ReadLine())) {
                $r = $line | ConvertFrom-Json
                if ($r.type -notin @('prepare_session', 'prompt')) { throw 'Unsupported controlled review request.' }
                $failure = Join-Path $root 'provider-failure'
                if (Test-Path -LiteralPath $failure) {
                    Remove-Item -LiteralPath $failure
                    @{ type='error'; message='Controlled provider replacement failure'; requestId=$r.requestId } | ConvertTo-Json -Compress
                    @{ type='done'; requestId=$r.requestId } | ConvertTo-Json -Compress
                    continue
                }
                $sessionsPath = Join-Path $root 'provider-sessions.json'
                $sessions = @()
                if (Test-Path -LiteralPath $sessionsPath) {
                    $sessions = [string[]](ConvertFrom-Json -InputObject ([IO.File]::ReadAllText($sessionsPath)))
                }
                $id = $r.sessionId
                if ($id -and $id -notin $sessions) { throw 'The controlled provider cannot resume an unknown session.' }
                if (-not $id) {
                    $id = 'context-review-' + [Guid]::NewGuid().ToString('N')
                    $sessions += $id
                    [IO.File]::WriteAllText($sessionsPath, (ConvertTo-Json -InputObject $sessions -Compress))
                }
                $record = @{ type=$r.type; sessionId=$id; prompt=$r.prompt } | ConvertTo-Json -Compress
                [IO.File]::AppendAllText((Join-Path $root 'context-requests.jsonl'), $record + [Environment]::NewLine)
                @{ type='session_ready'; sessionId=$id; requestId=$r.requestId } | ConvertTo-Json -Compress
                if ($r.type -eq 'prompt') {
                    @{ type='assistant_delta'; delta='Controlled provider response. No external AI was contacted.'; requestId=$r.requestId } | ConvertTo-Json -Compress
                }
                @{ type='done'; requestId=$r.requestId } | ConvertTo-Json -Compress
            }
            """;
        return new ProcessStartInfo {
            FileName = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System),
                "WindowsPowerShell", "v1.0", "powershell.exe"),
            Arguments = "-NoProfile -NonInteractive -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script)),
            WorkingDirectory = owner.WorkspacePath,
            UseShellExecute = false, RedirectStandardInput = true, RedirectStandardOutput = true,
            RedirectStandardError = true, CreateNoWindow = true
        };
    }
}
