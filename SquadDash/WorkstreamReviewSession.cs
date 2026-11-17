using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading.Tasks;

namespace SquadDash;

/// <summary>A persistent, exclusively leased fixture profile, never a user workspace.</summary>
internal sealed class WorkstreamReviewSession : IDisposable {
    private const string Owner = "SquadDash.WorkstreamReview.v1";
    internal const string ProfileEnvironmentVariable = StartupFolderParser.ReviewProfileEnvironmentVariable;
    internal const string ScenarioEnvironmentVariable = "SQUADDASH_WORKSTREAM_REVIEW_SCENARIO";
    internal const string RootEnvironmentVariable = "SQUADDASH_WORKSTREAM_REVIEW_APP_ROOT";
    public static IReadOnlyList<string> Scenarios => StartupFolderParser.ReviewScenarios;
    public static WorkstreamReviewSession? Current { get; private set; }
    // Disposing the lease must NOT restore production paths while shutdown saves are running.
    public static bool IsActive => Current is not null;
    public string ProfileRoot { get; }
    public string Scenario { get; }
    public string ApplicationRoot { get; }
    public string StateRoot => Path.Combine(ProfileRoot, "state");
    public string WorkspacePath => Path.Combine(StateRoot, "workspace");
    public string AppDataPath => Path.Combine(StateRoot, "appdata");
    public string StorePath => Path.Combine(AppDataPath, "workspaces");
    public WorkspaceConversationStore Store => new(StorePath);
    private string ManifestPath => Path.Combine(ProfileRoot, "review-owner.json");
    private FileStream? _lease;
    internal bool HasLiveLease => _lease is not null;
    internal static DateTimeOffset ContextFixtureClock => FixtureTime.AddHours(1);
    private TaskCompletionSource<string>? _execution;
    public Task<string>? ExecutionTask => _execution?.Task;
    public string? RunningWorkstreamId { get; private set; }
    public event Action<string>? ExecutionStarted;
    public event Action<string>? ExecutionCompleted;

    private sealed record Manifest(string Owner, int Version, string Root, string ApplicationRoot,
        string Scenario, Guid OwnershipId, bool Seeded);

    private WorkstreamReviewSession(string root, string scenario, string applicationRoot, FileStream lease) {
        ProfileRoot = root;
        Scenario = scenario;
        ApplicationRoot = applicationRoot;
        _lease = lease;
    }

    public static string ProfilesDirectory(string applicationRoot) =>
        Path.Combine(FileSystemPaths.Normalize(applicationRoot), "artifacts", "workstream-review-profiles");

    public static string NormalizeScenario(string scenario) => StartupFolderParser.NormalizeReviewScenario(scenario);

    public static StartupArguments ResolveStartupArguments(StartupArguments arguments) {
        var inherited = Environment.GetEnvironmentVariable(ProfileEnvironmentVariable);
        if (!string.IsNullOrEmpty(inherited)) {
            if (arguments.ReviewProfileRoot is not null && !SamePath(arguments.ReviewProfileRoot, inherited))
                throw new InvalidOperationException("A review child process cannot switch profiles.");
            arguments = arguments with {
                ReviewProfileRoot = inherited,
                ReviewScenario = arguments.ReviewScenario ?? Environment.GetEnvironmentVariable(ScenarioEnvironmentVariable),
                ApplicationRoot = arguments.ApplicationRoot ?? Environment.GetEnvironmentVariable(RootEnvironmentVariable)
            };
        }
        if (arguments.ReviewProfileRoot is null) return arguments;
        if (string.IsNullOrWhiteSpace(arguments.ApplicationRoot) || string.IsNullOrWhiteSpace(arguments.ReviewScenario) ||
            arguments.RefreshScreenshots)
            throw new ArgumentException("Review mode requires --app-root and a scenario; screenshot-refresh mode cannot be combined with review.");
        var root = ValidateRoot(arguments.ReviewProfileRoot, arguments.ApplicationRoot);
        var workspace = Path.Combine(root, "state", "workspace");
        if (arguments.StartupFolder is not null && !SamePath(arguments.StartupFolder, workspace))
            throw new InvalidOperationException("Review mode cannot open a supplied user workspace.");
        return arguments with {
            StartupFolder = workspace, NoWorkspaceOnStart = false,
            ReviewProfileRoot = root, ReviewScenario = NormalizeScenario(arguments.ReviewScenario)
        };
    }

    private static string Canonical(string path) => FileSystemPaths.Normalize(path);
    private static bool SamePath(string a, string b) =>
        Canonical(a).Equals(Canonical(b), StringComparison.OrdinalIgnoreCase);

    public static WorkstreamReviewSession Open(string profileRoot, string scenario, string applicationRoot,
        bool reset = false) {
        if (Current is not null)
            throw new InvalidOperationException("A review profile is already active in this process.");
        scenario = NormalizeScenario(scenario);
        var root = ValidateRoot(profileRoot, applicationRoot);
        var existed = Directory.Exists(root);
        if (existed)
            ReadManifest(root, scenario, applicationRoot);
        var lease = AcquireLease(root);
        var session = new WorkstreamReviewSession(root, scenario, Canonical(applicationRoot), lease);
        try {
            if (Directory.Exists(root)) {
                ReadManifest(root, scenario, applicationRoot);
                ValidateTree(root);
            }
            else {
                Directory.CreateDirectory(root);
                using var manifest = new FileStream(session.ManifestPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                JsonSerializer.Serialize(manifest, new Manifest(Owner, 1, root, session.ApplicationRoot,
                    scenario, Guid.NewGuid(), false));
            }
            var ownership = ReadManifest(root, scenario, applicationRoot);
            if (reset) {
                session.WriteManifest(ownership with { Seeded = false });
                DeleteTree(session.StateRoot);
            }
            else if (existed && !ownership.Seeded) {
                throw new InvalidDataException("Review fixture initialization was interrupted. Close the app and reopen with Reset.");
            }
            Current = session;
            SquadDashPaths.ConfigureReviewAppData(session.AppDataPath);
            Environment.SetEnvironmentVariable(ProfileEnvironmentVariable, root);
            Environment.SetEnvironmentVariable(ScenarioEnvironmentVariable, scenario);
            Environment.SetEnvironmentVariable(RootEnvironmentVariable, session.ApplicationRoot);
            SquadDashTrace.SetWorkspace(session.AppDataPath);
            if (!ownership.Seeded || reset) {
                session.Seed();
                session.WriteManifest(ownership with { Seeded = true });
            }
            // Review execution is resumable fixture state, not a claim on a provider process.
            var running = session.Store.LoadWorkstreams(session.WorkspacePath).RunningWorkstreamIdentity;
            if (running is not null) {
                session.RunningWorkstreamId = running;
                session._execution = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            }
            return session;
        }
        catch {
            lease.Dispose();
            throw;
        }
    }

    private void WriteManifest(Manifest manifest) {
        ValidateNoReparsePoints(ManifestPath);
        File.WriteAllText(ManifestPath, JsonSerializer.Serialize(manifest));
    }

    private static string ValidateRoot(string root, string applicationRoot) {
        root = Canonical(root);
        var parent = Path.GetDirectoryName(root);
        if (parent is null || !SamePath(parent, ProfilesDirectory(applicationRoot)) ||
            !System.Text.RegularExpressions.Regex.IsMatch(Path.GetFileName(root), @"\A[a-zA-Z0-9][a-zA-Z0-9_-]{0,79}\z"))
            throw new InvalidOperationException("Review profiles must be direct named children of artifacts\\workstream-review-profiles.");
        ValidateNoReparsePoints(root);
        if (File.Exists(root))
            throw new InvalidOperationException("The review profile path is a file.");
        return root;
    }

    private static Manifest ReadManifest(string root, string scenario, string applicationRoot) {
        var path = Path.Combine(root, "review-owner.json");
        ValidateNoReparsePoints(path);
        if (!File.Exists(path))
            throw new InvalidOperationException("Refusing an existing directory without a review ownership manifest.");
        var manifest = JsonSerializer.Deserialize<Manifest>(File.ReadAllText(path));
        if (manifest is null || manifest.Owner != Owner || manifest.Version != 1 ||
            manifest.OwnershipId == Guid.Empty || !SamePath(manifest.Root, root) ||
            !SamePath(manifest.ApplicationRoot, applicationRoot) || manifest.Scenario != scenario)
            throw new InvalidDataException("Invalid review ownership manifest; no state was reset.");
        return manifest;
    }

    private static FileStream AcquireLease(string root) {
        // Sibling lock survives deleting/resetting the owned tree. Never unlink a lock while leased.
        var lockPath = root + ".lock";
        ValidateNoReparsePoints(lockPath);
        Directory.CreateDirectory(Path.GetDirectoryName(root)!);
        try {
            return new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33) {
            throw new InvalidOperationException("The review profile is in use. Close its window before reopening, resetting or cleaning up.", ex);
        }
    }

    internal static void ValidateNoReparsePoints(string path) {
        for (var current = Canonical(path); !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current)) {
            try {
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                    throw new InvalidOperationException("Review paths cannot traverse reparse points: " + current);
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }
        }
    }

    private static void ValidateTree(string root) {
        ValidateNoReparsePoints(root);
        if (!Directory.Exists(root)) return;
        foreach (var entry in Directory.EnumerateFileSystemEntries(root)) {
            ValidateNoReparsePoints(entry);
            if (Directory.Exists(entry)) ValidateTree(entry);
        }
    }

    private static void DeleteTree(string root) {
        ValidateTree(root);
        if (!Directory.Exists(root)) return;
        // Recheck each entry during deletion rather than letting recursive Delete follow links.
        foreach (var entry in Directory.EnumerateFileSystemEntries(root)) {
            ValidateNoReparsePoints(entry);
            if (Directory.Exists(entry)) DeleteTree(entry);
            else {
                File.SetAttributes(entry, File.GetAttributes(entry) & ~FileAttributes.ReadOnly);
                File.Delete(entry);
            }
        }
        File.SetAttributes(root, File.GetAttributes(root) & ~FileAttributes.ReadOnly);
        Directory.Delete(root);
    }

    public static void Cleanup(string profileRoot, string scenario, string applicationRoot) {
        var root = ValidateRoot(profileRoot, applicationRoot);
        scenario = NormalizeScenario(scenario);
        ReadManifest(root, scenario, applicationRoot);
        using var lease = AcquireLease(root);
        ReadManifest(root, scenario, applicationRoot);
        DeleteTree(root);
    }

    public static void ThrowIfWorkspaceForbidden(string? workspacePath) {
        if (Current is not { } review) return;
        if (string.IsNullOrWhiteSpace(workspacePath) || !SamePath(workspacePath, review.WorkspacePath))
            throw new InvalidOperationException("REVIEW PROFILE can open only its synthetic workspace. Open a normal process to use your workspace.");
        ValidateTree(review.WorkspacePath);
    }

    public static void ThrowIfProviderExecutionForbidden() {
        if (IsActive)
            throw new InvalidOperationException("REVIEW PROFILE: real AI/provider execution is disabled. Use the review Start/Complete controls for simulated execution.");
    }

    public ProcessStartInfo CreateRelaunchStartInfo(string executable, bool reset = false) {
        var info = new ProcessStartInfo(executable) { UseShellExecute = false, WorkingDirectory = ApplicationRoot };
        foreach (var arg in new[] { "--app-root", ApplicationRoot, "--workstream-review-profile", ProfileRoot,
                     "--workstream-review-scenario", Scenario })
            info.ArgumentList.Add(arg);
        if (reset) info.ArgumentList.Add("--workstream-review-reset");
        return info;
    }

    // Parent closes/saves the window before starting this command; a live profile never relinquishes its lease.
    public Task<string> Start(string workstreamId) {
        ObjectDisposedException.ThrowIf(_lease is null, this);
        if (_execution is not null) throw new InvalidOperationException("Complete the current simulated review execution first.");
        Store.LoadWorkstream(WorkspacePath, workstreamId, markViewed: false);
        Store.SetRunIdentities(WorkspacePath, workstreamId, workstreamId);
        RunningWorkstreamId = workstreamId;
        var completion = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        _execution = completion;
        ExecutionStarted?.Invoke(workstreamId);
        return completion.Task;
    }

    public void Complete(string response = "Review simulation completed. No provider was contacted.") {
        if (_execution is not { } completion || RunningWorkstreamId is not { } id)
            throw new InvalidOperationException("There is no simulated review execution to complete.");
        Store.SetRunIdentities(WorkspacePath, null, id);
        _execution = null;
        RunningWorkstreamId = null;
        completion.SetResult(response);
        ExecutionCompleted?.Invoke(id);
    }

    public static string WorkstreamId(string name) =>
        new Guid(SHA256.HashData(Encoding.UTF8.GetBytes("SquadDash.Review." + name))[..16]).ToString("D");

    private void Seed() {
        Directory.CreateDirectory(WorkspacePath);
        Directory.CreateDirectory(Path.Combine(WorkspacePath, ".squad"));
        // A real, empty local Git repository boundary prevents ancestor repository discovery.
        var git = Path.Combine(WorkspacePath, ".git");
        Directory.CreateDirectory(Path.Combine(git, "objects"));
        Directory.CreateDirectory(Path.Combine(git, "refs", "heads"));
        File.WriteAllText(Path.Combine(git, "HEAD"), "ref: refs/heads/review\n");
        File.WriteAllText(Path.Combine(git, "config"), "[core]\n\trepositoryformatversion = 0\n\tbare = false\n");
        File.WriteAllText(Path.Combine(WorkspacePath, "review.txt"), "Synthetic workstream review workspace. Disposable.\n");
        var store = Store;
        if (Scenario == "Migration") {
            var legacyDirectory = store.GetWorkspaceStateDirectory(WorkspacePath);
            Directory.CreateDirectory(legacyDirectory);
            File.Copy(Path.Combine(ApplicationRoot, "docs", "workstreams", "legacy-review.json"),
                Path.Combine(legacyDirectory, "conversation.json"));
        }
        var original = store.Load(WorkspacePath); // Migration must take the production legacy pathway.
        var defaultId = original.WorkstreamStableId!;
        if (Scenario != "Migration")
            store.SaveWorkstream(WorkspacePath, defaultId, FixtureState("Default", 0));
        foreach (var (name, index) in new[] { ("A", 1), ("B", 2), ("C", 3) })
            store.SaveWorkstream(WorkspacePath, WorkstreamId(name), FixtureState(name, index));

        if (Scenario != "Migration") {
            var entries = Scenario.StartsWith("Context", StringComparison.Ordinal) ||
                Scenario is "PanelLifecycle" or "DeletionRecency" ? Array.Empty<QueuedPromptEntry>() :
                new[] { QueueEntry("B", 11), QueueEntry("C", 12) };
            store.SaveWorkspaceQueue(WorkspacePath, new WorkspaceQueueState(entries, RightmostHeld: true,
                LastChangedAt: FixtureTime, DayCounter: 12, CounterDate: "2020-01-02"));
        }
        // Viewed recency is deliberately C < B < A for deletion fallback, distinct from LastRun.
        store.SetViewedWorkstream(WorkspacePath, WorkstreamId("C"));
        store.SetViewedWorkstream(WorkspacePath, WorkstreamId("B"));
        store.SetViewedWorkstream(WorkspacePath, Scenario == "Migration" ? defaultId : WorkstreamId("A"));
        store.SetRunIdentities(WorkspacePath, Scenario == "QueuedTargets" ? WorkstreamId("A") : null, WorkstreamId("A"));
    }

    private static readonly DateTimeOffset FixtureTime = new(2020, 1, 2, 10, 0, 0, TimeSpan.Zero);
    private QueuedPromptEntry QueueEntry(string target, int number) =>
        new($"{Scenario}: queued for {target}", false, IsSimEntry: true,
            SimResponse: $"Synthetic {target} response", QueueNumber: number, SourceTag: "workstream-review",
            TargetWorkstreamStableId: WorkstreamId(target), IsHeld: true, HoldReason: "review-only",
            SourceQueueItemId: WorkstreamId("queue-" + number));

    private WorkspaceConversationState FixtureState(string name, int order) {
        if (Scenario.StartsWith("Context", StringComparison.Ordinal)) {
            var origin = FixtureTime;
            var count = name switch { "A" => 30, "B" => 125, "C" => 150, _ => 0 };
            var turns = Enumerable.Range(0, count).Select(index =>
                new TranscriptTurnRecord(origin.AddSeconds(index * 2), origin.AddSeconds(index * 2 + 1),
                    $"CONTEXT_REVIEW_{name}_{index + 1}", "",
                    $"Retained visible selectable history {name}/{index + 1}.", true, []) {
                    CountsTowardsContextPressure = true
                }).ToArray();
            return WorkspaceConversationState.Empty with {
                WorkstreamDisplayName = name, Turns = turns,
                ContextBoundaryId = WorkstreamId(name + "-origin"), ContextBoundaryOriginAt = origin,
                CompletedCoordinatorTurnCount = count, PromptDraft = ""
            };
        }
        var turn = new TranscriptTurnRecord(FixtureTime.AddMinutes(order), FixtureTime.AddMinutes(order + 1),
            $"{Scenario} / {name}: coordinator prompt", "", $"{Scenario} / {name}: distinct coordinator response.", true, []);
        var threads = Enumerable.Range(1, 2).Select(i => {
            var id = $"review-{name}-agent-{i}";
            return new TranscriptThreadRecord(id, $"{name} inactive agent {i}", id, id + "-launch",
                id, $"{name} agent {i}", "Synthetic review agent", "general-purpose", id + "-card",
                $"Inspect {name}", $"{name} agent {i} finished.", $"{name} agent {i} finished.", null,
                ["Synthetic read"], null, "Completed", "Review fixture", FixtureTime, FixtureTime.AddMinutes(1), [turn]);
        }).ToArray();
        return WorkspaceConversationState.Empty with {
            WorkstreamDisplayName = name, Turns = [turn], Threads = threads,
            ContextBoundaryId = WorkstreamId(name + "-boundary"),
            ContextBoundaryOriginAt = FixtureTime, CompletedCoordinatorTurnCount = 1,
            PromptDraft = Scenario is "PanelLifecycle" or "DeletionRecency" ? "" : $"{Scenario}: unsent {name} draft",
            PromptDraftCaretIndex = 4, PromptDraftSelectionStart = 1, PromptDraftSelectionLength = 3,
            PromptHistory = [$"{name} previous prompt"],
            InactiveSecondaryPanes = threads.Select((thread, i) =>
                new InactiveSecondaryPaneState($"review-{name}-pane-{i}", i, "right", 20 + i * 20,
                    2, 4, thread.ThreadId, 3, i == 0)).ToArray()
        };
    }

    public void Dispose() {
        _execution?.TrySetCanceled();
        _execution = null;
        _lease?.Dispose();
        _lease = null;
    }

    internal static void ResetProcessForTests() {
        Current?.Dispose();
        Current = null;
        SquadDashPaths.ResetReviewAppDataForTests();
        Environment.SetEnvironmentVariable(ProfileEnvironmentVariable, null);
        Environment.SetEnvironmentVariable(ScenarioEnvironmentVariable, null);
        Environment.SetEnvironmentVariable(RootEnvironmentVariable, null);
    }
}
