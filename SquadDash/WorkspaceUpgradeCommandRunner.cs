using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace SquadDash;

internal interface IWorkspaceUpgradeJournalCommandRunner : ISquadCommandRunner
{
    Task<SquadCommandResult> RunJournaledAsync(
        ResolvedCliCandidate candidate, string activeDirectory, string displayName,
        IReadOnlyList<string> commandArguments, string journalDirectory);
}

internal sealed class WorkspaceUpgradeCommandRunner : IWorkspaceUpgradeJournalCommandRunner
{
    private const string JobPrefix = @"Local\SquadDash.WorkspaceUpgrade.";
    private static readonly TimeSpan StopTimeout = TimeSpan.FromSeconds(30);
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private readonly TimeSpan _timeout;

    internal WorkspaceUpgradeCommandRunner(TimeSpan? timeout = null)
    {
        _timeout = timeout ?? TimeSpan.FromMinutes(3);
        if (_timeout <= TimeSpan.Zero)
            throw new ArgumentOutOfRangeException(nameof(timeout));
    }

    public Task<SquadCommandResult> RunAsync(SquadCliCommandDefinition command, string activeDirectory) =>
        throw new NotSupportedException("Workspace upgrades require an explicitly resolved CLI candidate.");

    public Task<SquadCommandResult> RunAsync(
        ResolvedCliCandidate candidate, string activeDirectory, string displayName,
        IReadOnlyList<string> commandArguments) =>
        RunCoreAsync(candidate, activeDirectory, displayName, commandArguments, null);

    public Task<SquadCommandResult> RunJournaledAsync(
        ResolvedCliCandidate candidate, string activeDirectory, string displayName,
        IReadOnlyList<string> commandArguments, string journalDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(journalDirectory);
        return RunCoreAsync(candidate, activeDirectory, displayName, commandArguments,
            Path.GetFullPath(journalDirectory));
    }

    // The service must hold its journal operation lock across this barrier AND recovery.
    // Metadata is retained even on failure; neither a PID lookup nor PID-based killing is used.
    internal static void EnsurePreviousCommandStopped(string journalDirectory)
    {
        RequireWindows();
        ArgumentException.ThrowIfNullOrWhiteSpace(journalDirectory);
        journalDirectory = Path.GetFullPath(journalDirectory);
        WorkspaceUpgradeSnapshot.AssertSafePath(journalDirectory);
        if (!Directory.Exists(journalDirectory))
            return;
        foreach (var path in Directory.EnumerateFiles(journalDirectory, "command-*.json"))
        {
            var metadata = JsonSerializer.Deserialize<CommandMetadata>(WorkspaceUpgradeSnapshot.ReadFileBytes(path))
                ?? throw new InvalidDataException("Upgrade command containment metadata is empty.");
            var id = Path.GetFileNameWithoutExtension(path)["command-".Length..];
            if (!Guid.TryParseExact(id, "N", out _) || metadata.Version is not (1 or 2) ||
                metadata.JobName != JobPrefix + id || metadata.Containment != "JobListKillOnClose" ||
                metadata.RecoveryObservedBootIdentifier == Guid.Empty ||
                metadata.Version == 2 && (metadata.BootIdentifier is null ||
                    metadata.BootIdentifier == Guid.Empty || metadata.SessionId is null or < 0))
                throw new InvalidDataException("Upgrade command containment metadata is invalid; recovery is blocked.");
            // Local job names are session-scoped, and the name can disappear at
            // last-handle close BEFORE the associated processes finish terminating.
            // Only a different kernel boot identity proves absent old processes.
            var currentBoot = WorkspaceUpgradeCommandNative.GetBootIdentifier();
            var knownPriorBoot = metadata.Version == 2
                ? metadata.BootIdentifier : metadata.RecoveryObservedBootIdentifier;
            if (knownPriorBoot is not null && knownPriorBoot != currentBoot)
            {
                metadata.Stopped = true;
                SaveMetadata(journalDirectory, id, metadata);
                continue;
            }
            if (metadata.Stopped)
                continue;
            if (metadata.Version == 2 && metadata.SessionId != Process.GetCurrentProcess().SessionId)
                throw new InvalidOperationException(
                    "The previous upgrade belongs to another Windows session. Reboot before recovery.");
            using var job = WorkspaceUpgradeCommandNative.OpenJob(metadata.JobName);
            if (job is not null)
            {
                WorkspaceUpgradeCommandNative.StopAndWait(job, StopTimeout);
                metadata.Stopped = true;
                SaveMetadata(journalDirectory, id, metadata);
            }
            else if (!metadata.Stopped)
            {
                if (metadata.Version == 1 && metadata.RecoveryObservedBootIdentifier is null)
                {
                    // The old command predates this observation. A subsequent
                    // kernel reboot therefore proves it cannot still be running,
                    // even though its original launch boot was not recorded.
                    metadata.RecoveryObservedBootIdentifier = currentBoot;
                    SaveMetadata(journalDirectory, id, metadata);
                }
                throw new InvalidOperationException(
                    "The previous upgrade job is no longer discoverable, but has no durable stopped receipt. " +
                    "Same-boot child-tree quiescence cannot be established. " +
                    "Reboot Windows, then retry recovery; the persisted kernel boot identity will prove the old tree is gone.");
            }
        }
    }

    private async Task<SquadCommandResult> RunCoreAsync(
        ResolvedCliCandidate candidate, string activeDirectory, string displayName,
        IReadOnlyList<string> commandArguments, string? journalDirectory)
    {
        RequireWindows();
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(commandArguments);
        if (!candidate.IsAvailable)
            return new(false, null, "", candidate.ProbeError ?? "",
                candidate.UpdateInstruction.DisplayMessage ?? "Selected Squad CLI is unavailable.");
        var startInfo = BuildStartInfo(candidate, activeDirectory, commandArguments);
        return await RunContainedAsync(startInfo, displayName, candidate.EntryScriptPath, journalDirectory).ConfigureAwait(false);
    }

    // Low-level containment primitive, also used by disposable process fixtures.
    // Upgrade entry points above MUST qualify source/workspace before calling it.
    internal async Task<SquadCommandResult> RunContainedAsync(
        ProcessStartInfo startInfo, string displayName, string? entryScriptPath, string? journalDirectory)
    {
        RequireWindows();
        var id = Guid.NewGuid().ToString("N");
        var metadata = new CommandMetadata
        {
            Version = 2,
            BootIdentifier = WorkspaceUpgradeCommandNative.GetBootIdentifier(),
            SessionId = Process.GetCurrentProcess().SessionId,
            JobName = JobPrefix + id,
            DisplayName = displayName,
            ExecutablePath = startInfo.FileName,
            EntryScriptPath = entryScriptPath,
            StandardOutputFile = $"command-{id}.stdout.log",
            StandardErrorFile = $"command-{id}.stderr.log",
            CreatedUtc = DateTimeOffset.UtcNow
        };
        if (journalDirectory is not null)
        {
            WorkspaceUpgradeSnapshot.AssertSafePath(journalDirectory);
            Directory.CreateDirectory(journalDirectory);
        }
        using var stdoutLog = OpenLog(journalDirectory, metadata.StandardOutputFile);
        using var stderrLog = OpenLog(journalDirectory, metadata.StandardErrorFile);
        using var job = WorkspaceUpgradeCommandNative.CreateJob(metadata.JobName);
        using var stdoutPipe = new WorkspaceUpgradeCommandNative.OutputPipe();
        using var stderrPipe = new WorkspaceUpgradeCommandNative.OutputPipe();
        if (journalDirectory is not null)
        {
            EnsurePreviousCommandStopped(journalDirectory);
            SaveMetadata(journalDirectory, id, metadata);
        }

        Task<string> stdout = Task.FromResult("");
        Task<string> stderr = Task.FromResult("");
        using var drainCancellation = new CancellationTokenSource();
        try
        {
            using var child = WorkspaceUpgradeCommandNative.StartSuspended(startInfo, job, stdoutPipe, stderrPipe);
            stdoutPipe.WriteHandle.Dispose();
            stderrPipe.WriteHandle.Dispose();
            metadata.ProcessId = child.ProcessId; // Diagnostic only, never used as recovery authority.
            if (journalDirectory is not null)
                SaveMetadata(journalDirectory, id, metadata);
            stdout = DrainAsync(stdoutPipe.Reader, stdoutLog, drainCancellation.Token);
            stderr = DrainAsync(stderrPipe.Reader, stderrLog, drainCancellation.Token);
            child.Resume();
            var elapsed = Stopwatch.StartNew();
            while (!child.HasExited && elapsed.Elapsed < _timeout)
            {
                if (stdout.IsFaulted)
                    await stdout.ConfigureAwait(false);
                if (stderr.IsFaulted)
                    await stderr.ConfigureAwait(false);
                await Task.Delay(20).ConfigureAwait(false);
            }
            var timedOut = !child.HasExited;
            var exitCode = timedOut ? (int?)null : child.ExitCode;
            // A CLI that exits while descendants still run is not a completed upgrade.
            var descendantsRemain = !timedOut && WorkspaceUpgradeCommandNative.ActiveProcesses(job) != 0;
            WorkspaceUpgradeCommandNative.StopAndWait(job, StopTimeout);
            metadata.Stopped = true;
            if (journalDirectory is not null)
                SaveMetadata(journalDirectory, id, metadata);
            drainCancellation.CancelAfter(TimeSpan.FromSeconds(5));
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            var success = !timedOut && !descendantsRemain && exitCode == 0;
            var message = timedOut ? $"{displayName} timed out; the contained child tree was stopped."
                : descendantsRemain ? $"{displayName} left child processes running; the tree was stopped."
                : exitCode == 126 ? $"{displayName} blocked: subprocess helpers are unqualified; no helper was executed."
                : success ? $"{displayName} completed."
                : $"{displayName} failed with exit code {exitCode}.";
            return new(success, exitCode, await stdout.ConfigureAwait(false),
                await stderr.ConfigureAwait(false), message);
        }
        finally
        {
            // Includes failures in metadata persistence, pipe draining and ResumeThread.
            stdoutPipe.WriteHandle.Dispose();
            stderrPipe.WriteHandle.Dispose();
            try
            {
                WorkspaceUpgradeCommandNative.StopAndWait(job, StopTimeout);
                metadata.Stopped = true;
                if (journalDirectory is not null)
                    SaveMetadata(journalDirectory, id, metadata);
            }
            finally
            {
                drainCancellation.CancelAfter(TimeSpan.FromSeconds(5));
                await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            }
        }
    }

    internal static ProcessStartInfo BuildStartInfo(
        ResolvedCliCandidate candidate, string activeDirectory, IReadOnlyList<string> commandArguments)
    {
        RequireCandidateFiles(candidate);
        if (!commandArguments.SequenceEqual(new[] { "--version" }) &&
            !commandArguments.SequenceEqual(new[] { "doctor" }) &&
            !commandArguments.SequenceEqual(new[] { "upgrade" }) &&
            !commandArguments.SequenceEqual(new[] { "upgrade", "--dry-run" }))
            throw new NotSupportedException("Only exact version, ordinary upgrade, dry-run and doctor commands are qualified.");
        WorkspaceUpgradeSourceEvidence.Qualify(candidate);
        activeDirectory = Path.GetFullPath(activeDirectory);
        WorkspaceUpgradeHelperPolicy.Origin? origin = null;
        if (commandArguments[0] != "--version")
        {
            WorkspaceUpgradeSourceEvidence.ValidateWorkspace(activeDirectory);
            if (commandArguments[0] == "upgrade" && !WorkspaceUpgradeSourceEvidence.IsExplicitAzureWorkspace(activeDirectory))
                origin = WorkspaceUpgradeHelperPolicy.ReadOrigin(activeDirectory);
        }
        return BuildContainedStartInfo(candidate, activeDirectory, commandArguments,
            WorkspaceUpgradeHelperPolicy.CreateGuard(activeDirectory, origin, commandArguments[0] == "doctor"));
    }

    private static void RequireCandidateFiles(ResolvedCliCandidate candidate)
    {
        if (candidate.RuntimeType != CliRuntimeType.NodeScript)
            throw new NotSupportedException(
                "Upgrade helper isolation requires the source-qualified Node/script candidate and its mandatory helper guard; native executables and shell shims are blocked.");
        RequireAbsoluteExistingFile(candidate.ExecutablePath);
        RequireAbsoluteExistingFile(candidate.EntryScriptPath);
    }

    internal static ProcessStartInfo BuildContainedStartInfo(
        ResolvedCliCandidate candidate, string activeDirectory, IReadOnlyList<string> commandArguments, string guard)
    {
        RequireCandidateFiles(candidate);
        var startInfo = SquadCliCommands.BuildCommandStartInfo(candidate, activeDirectory, commandArguments);
        startInfo.UseShellExecute = false;
        startInfo.WorkingDirectory = Path.GetFullPath(activeDirectory);
        startInfo.Environment["PATH"] = "";
        startInfo.Environment["NoDefaultCurrentDirectoryInExePath"] = "1";
        startInfo.Environment["ComSpec"] = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.System), "cmd.exe");
        foreach (var name in new[] { "NODE_OPTIONS", "NODE_PATH" })
        {
            if (startInfo.Environment.TryGetValue(name, out var value) && !string.IsNullOrEmpty(value))
                throw new InvalidOperationException($"Upgrade execution cannot qualify ambient {name}; clear that override.");
            startInfo.Environment.Remove(name);
        }
        WorkspaceUpgradeHelperPolicy.SetGitEnvironment(startInfo);
        // SourceEvidence pins the imports and helper call sites: this guard is a
        // policy for that trusted source, not isolation for arbitrary JavaScript.
        var arguments = startInfo.ArgumentList.ToArray();
        startInfo.ArgumentList.Clear();
        startInfo.ArgumentList.Add("--import");
        startInfo.ArgumentList.Add("data:text/javascript;base64," + Convert.ToBase64String(Utf8.GetBytes(guard)));
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        return startInfo;
    }

    private static async Task<string> DrainAsync(Stream pipe, FileStream? log, CancellationToken cancellationToken)
    {
        using var output = new MemoryStream();
        var buffer = new byte[4096];
        try
        {
            int count;
            while ((count = await pipe.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) != 0)
            {
                if (log is not null)
                {
                    await log.WriteAsync(buffer.AsMemory(0, count), cancellationToken).ConfigureAwait(false);
                    log.Flush(flushToDisk: true);
                }
                output.Write(buffer, 0, count);
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw new IOException("Upgrade output pipes did not close after child-tree termination; durable diagnostics may be incomplete.");
        }
        return Utf8.GetString(output.GetBuffer(), 0, checked((int)output.Length));
    }

    private static FileStream? OpenLog(string? directory, string name)
    {
        if (directory is null)
            return null;
        var path = WorkspaceUpgradeSnapshot.Resolve(directory, name);
        return new FileStream(path, FileMode.CreateNew, FileAccess.Write,
            FileShare.Read, 4096, FileOptions.WriteThrough);
    }

    private static void SaveMetadata(string directory, string id, CommandMetadata metadata)
    {
        var path = WorkspaceUpgradeSnapshot.Resolve(directory, $"command-{id}.json");
        var temporary = WorkspaceUpgradeSnapshot.Resolve(directory, $"command-{id}.json.tmp");
        using (var file = new FileStream(temporary, FileMode.Create, FileAccess.Write, FileShare.None,
                   4096, FileOptions.WriteThrough))
        {
            JsonSerializer.Serialize(file, metadata);
            file.Flush(flushToDisk: true);
        }
        File.Move(temporary, path, overwrite: true);
    }

    private static void RequireAbsoluteExistingFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path) || !Path.IsPathFullyQualified(path) || !File.Exists(path))
            throw new FileNotFoundException("The exact selected upgrade executable/script must exist at an absolute path.", path);
    }

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("Workspace upgrade containment requires Windows Job Objects.");
    }

    internal sealed class CommandMetadata
    {
        public int Version { get; set; } = 1;
        public string Containment { get; set; } = "JobListKillOnClose";
        public string JobName { get; set; } = "";
        public bool Stopped { get; set; }
        public Guid? BootIdentifier { get; set; }
        public Guid? RecoveryObservedBootIdentifier { get; set; }
        public int? SessionId { get; set; }
        public uint? ProcessId { get; set; }
        public string DisplayName { get; set; } = "";
        public string ExecutablePath { get; set; } = "";
        public string? EntryScriptPath { get; set; }
        public string StandardOutputFile { get; set; } = "";
        public string StandardErrorFile { get; set; } = "";
        public DateTimeOffset CreatedUtc { get; set; }
    }
}

internal static class WorkspaceUpgradeHelperPolicy
{
    // This is a deliberately hermetic Git configuration view, not an emulation
    // of whichever git.exe (and installation-specific system config) PATH finds.
    internal const string ContractVersion = "local-origin-only-v3;global=off;system=off;copilot=unavailable;patcher=in-process";
    private const string Guard = """
        import cp from 'node:child_process';
        import { syncBuiltinESMExports } from 'node:module';
        import { readFileSync, writeSync, lstatSync } from 'node:fs';
        import { createHash } from 'node:crypto';
        import { dirname, join } from 'node:path';
        function blocked() {
          try {
            writeSync(2, 'Workspace upgrade blocked: subprocess helpers are not qualified for this exact call; no helper was executed.\n');
          } finally {
            process.exit(126);
          }
        }
        const same = (a, b) => Array.isArray(a) && a.length === b.length && a.every((v, i) => v === b[i]);
        const keys = (o, k) => o !== null && typeof o === 'object' && same(Object.keys(o).sort(), k);
        const unchanged = (file, hash) => {
          try { return createHash('sha256').update(readFileSync(file)).digest('hex').toUpperCase() === hash; }
          catch { return false; }
        };
        const repositoryQualified = () => {
          try {
            const git = dirname(policy.configPath);
            for (const path of [git, join(git, 'objects'), join(git, 'refs')])
              if (!lstatSync(path).isDirectory()) return false;
            for (const name of ['commondir', 'config.worktree'])
              if (lstatSync(join(git, name), { throwIfNoEntry: false })) return false;
            for (const path of [policy.configPath, policy.headPath]) {
              const stat = lstatSync(path);
              if (!stat.isFile() || stat.nlink !== 1) return false;
            }
            return true;
          } catch { return false; }
        };
        for (const name of ['spawn', 'spawnSync', 'exec', 'execSync', 'execFile', 'execFileSync', 'fork'])
          cp[name] = blocked;
        cp.ChildProcess.prototype.spawn = blocked;
        cp.execFileSync = function(file, args, options) {
          if (arguments.length !== 3 || policy.origin === null || file !== 'git' ||
              !same(args, ['remote', 'get-url', 'origin']) ||
              !keys(options, ['cwd', 'encoding', 'stdio']) ||
              options.cwd !== policy.cwd || process.cwd() !== policy.cwd ||
              options.encoding !== 'utf-8' || !same(options.stdio, ['pipe', 'pipe', 'pipe']) ||
              !repositoryQualified() ||
              !unchanged(policy.configPath, policy.configHash) || !unchanged(policy.headPath, policy.headHash))
            return blocked();
          return policy.origin + '\n';
        };
        cp.execFile = function(file, args, options, callback) {
          if (arguments.length !== 4 || !policy.doctor || file !== 'copilot' ||
              !same(args, ['--version']) || !keys(options, ['shell', 'timeout']) ||
              options.shell !== true || options.timeout !== 5000 || typeof callback !== 'function')
            return blocked();
          // The pinned doctor ignores the return value and reports warn on err.
          queueMicrotask(() => callback(Object.assign(
            new Error('Copilot CLI probe unavailable: helper execution is disabled by workspace upgrade policy.'),
            { code: 'ENOENT' }), '', ''));
        };
        syncBuiltinESMExports();
        """;

    // Include the compiled policy identity so parser/environment changes cannot
    // accidentally reuse approvals just because the JavaScript stayed identical.
    internal static string Fingerprint => ContractVersion + ":" +
        typeof(WorkspaceUpgradeHelperPolicy).Module.ModuleVersionId.ToString("N") + ":" +
        WorkspaceUpgradeSnapshot.Hash(Encoding.UTF8.GetBytes(Guard));

    internal sealed record Origin(string Url, string ConfigPath, string ConfigHash, string HeadPath, string HeadHash);

    internal static void SetGitEnvironment(ProcessStartInfo start)
    {
        // These overrides define the bridge's exact git remote get-url semantics.
        // No global/system/includes or command-line environment config is consulted.
        start.Environment["GIT_CONFIG_NOSYSTEM"] = "1";
        start.Environment["GIT_CONFIG_SYSTEM"] = "NUL";
        start.Environment["GIT_CONFIG_GLOBAL"] = "NUL";
    }

    internal static string CreateGuard(string workspace, Origin? origin = null, bool doctor = false) =>
        "const policy = " + JsonSerializer.Serialize(new
        {
            cwd = Path.GetFullPath(workspace),
            origin = origin?.Url,
            configPath = origin?.ConfigPath,
            configHash = origin?.ConfigHash,
            headPath = origin?.HeadPath,
            headHash = origin?.HeadHash,
            doctor
        }) + ";\n" + Guard;

    internal static Origin ReadOrigin(string workspace)
    {
        var git = Path.Combine(Path.GetFullPath(workspace), ".git");
        WorkspaceUpgradeSnapshot.AssertSafePath(git);
        if (!Directory.Exists(git))
            throw Unqualified("a local .git directory with a proven origin is required");
        foreach (var name in new[] { "commondir", "config.worktree" })
        {
            var path = Path.Combine(git, name);
            WorkspaceUpgradeSnapshot.AssertSafePath(path);
            if (File.Exists(path) || Directory.Exists(path))
                throw Unqualified("worktree/shared configuration is unsupported");
        }
        foreach (var name in new[] { "objects", "refs" })
        {
            var path = Path.Combine(git, name);
            WorkspaceUpgradeSnapshot.AssertSafePath(path);
            if (!Directory.Exists(path))
                throw Unqualified("the local Git directory is incomplete");
        }
        var configPath = Path.Combine(git, "config");
        var headPath = Path.Combine(git, "HEAD");
        var config = WorkspaceUpgradeSnapshot.ReadFileBytes(configPath);
        var head = WorkspaceUpgradeSnapshot.ReadFileBytes(headPath);
        var headText = Decode(head).TrimEnd('\r', '\n');
        if (!Regex.IsMatch(headText, @"\A(?:ref: refs/(?!.*(?:\.\.|//|@\{|\\))[A-Za-z0-9_./-]+|[0-9a-f]{40})\z",
                RegexOptions.CultureInvariant) || headText.EndsWith('/') || headText.EndsWith('.'))
            throw Unqualified("HEAD is outside the qualified repository grammar");
        return new(ParseOriginConfig(Decode(config)), configPath, WorkspaceUpgradeSnapshot.Hash(config),
            headPath, WorkspaceUpgradeSnapshot.Hash(head));
    }

    // Accept a strict subset rather than guessing Git's escaping, includes,
    // URL rewriting, deprecated section syntax, multi-valued or extension rules.
    internal static string ParseOriginConfig(string text)
    {
        string? section = null;
        string? subsection = null;
        string? origin = null;
        var keys = new HashSet<string>(StringComparer.Ordinal);
        foreach (var raw in text.Split('\n'))
        {
            var line = raw.Trim(' ', '\t', '\r');
            if (line.Length == 0 || line[0] is '#' or ';')
                continue;
            if (line[0] == '[')
            {
                var header = Regex.Match(line, "\\A\\[([A-Za-z][A-Za-z0-9-]*)(?: \"([A-Za-z0-9_./-]+)\")?\\]\\z",
                    RegexOptions.CultureInvariant);
                if (!header.Success)
                    throw Unqualified("unsupported Git section syntax");
                section = header.Groups[1].Value.ToLowerInvariant();
                subsection = header.Groups[2].Success ? header.Groups[2].Value : null;
                if (section is not ("core" or "remote" or "branch" or "user") ||
                    (section is "remote" or "branch") != (subsection is not null))
                    throw Unqualified("only core, remote, branch and user sections are qualified; includes, rewrites and extensions are rejected");
                continue;
            }
            var assignment = Regex.Match(line, "\\A([A-Za-z][A-Za-z0-9-]*)[ \\t]*=[ \\t]*([^\"\\\\#;\\x00-\\x1F]+)\\z",
                RegexOptions.CultureInvariant);
            if (section is null || !assignment.Success)
                throw Unqualified("unsupported Git value syntax");
            var key = assignment.Groups[1].Value.ToLowerInvariant();
            var value = assignment.Groups[2].Value.TrimEnd(' ', '\t');
            if (!keys.Add(section + "\0" + subsection + "\0" + key))
                throw Unqualified("duplicate Git keys or multiple remote URLs");
            if (section == "core")
            {
                var valid = key switch
                {
                    "repositoryformatversion" => value == "0",
                    "bare" => value == "false",
                    "filemode" or "logallrefupdates" or "ignorecase" or "precomposeunicode" or
                        "symlinks" or "longpaths" => value is "true" or "false",
                    "autocrlf" => value is "true" or "false" or "input",
                    "safecrlf" => value is "true" or "false" or "warn",
                    _ => false
                };
                if (!valid)
                    throw Unqualified("unsupported core configuration");
            }
            else if (section == "remote")
            {
                if (key is not ("url" or "fetch" or "pushurl"))
                    throw Unqualified("unsupported remote configuration");
                // Git parses fetch refspecs while loading remotes, even for get-url.
                // Only canonical clone refspecs are qualified, on every remote.
                if (key == "fetch" &&
                    (!Regex.IsMatch(subsection!, @"\A[A-Za-z0-9][A-Za-z0-9_-]*\z", RegexOptions.CultureInvariant) ||
                     value != $"+refs/heads/*:refs/remotes/{subsection}/*" &&
                     value != $"refs/heads/*:refs/remotes/{subsection}/*"))
                    throw Unqualified("only canonical clone fetch refspecs are qualified");
                if (subsection == "origin" && key == "url")
                {
                    if (value.Length == 0 || value.Any(char.IsWhiteSpace))
                        throw Unqualified("origin URL must be a single unescaped value");
                    origin = value;
                }
            }
            else if (section == "branch" && key is not ("remote" or "merge" or "rebase") ||
                     section == "user" && key is not ("name" or "email"))
                throw Unqualified("unsupported Git configuration key");
        }
        return origin ?? throw Unqualified("exactly one explicit remote.origin.url is required; no GitHub fallback is manufactured");
    }

    private static string Decode(byte[] bytes)
    {
        try { return new UTF8Encoding(false, true).GetString(bytes); }
        catch (DecoderFallbackException ex)
        {
            throw new InvalidOperationException("Git metadata is not qualified UTF-8.", ex);
        }
    }

    private static InvalidOperationException Unqualified(string reason) =>
        new("Upgrade Git metadata is unqualified: " + reason + ".");
}
