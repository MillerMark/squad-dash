using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace SquadDash;

/// <summary>
/// Durable, workspace-scoped store for canonical <see cref="Plan"/> objects.
/// Plans are persisted under <c>.squad/plans/{PlanId}.json</c> with atomic writes.
/// Thread-safe; all file I/O is guarded by an instance lock.
/// Does not depend on any UI classes.
/// </summary>
internal sealed class PlanStore
{
    private const string PlansSubfolder = "plans";

    private static readonly ConcurrentDictionary<string, object> StoreLocks =
        new(StringComparer.OrdinalIgnoreCase);

    private readonly string _plansFolder;
    private readonly object _sync;

    private static readonly JsonSerializerOptions ReadOptions = new()
    {
        PropertyNameCaseInsensitive = true,
    };

    private static readonly JsonSerializerOptions WriteOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    internal PlanStore(string squadFolderPath)
    {
        _plansFolder = Path.GetFullPath(Path.Combine(squadFolderPath, PlansSubfolder));
        _sync = StoreLocks.GetOrAdd(_plansFolder, static _ => new object());
    }

    /// <summary>
    /// Atomically persists <paramref name="plan"/> and returns it unchanged.
    /// Creates the plans folder on first use.
    /// </summary>
    internal Plan Save(Plan plan)
    {
        plan = PlanAggregateInvariantValidator.ReconcileLoadedPlan(plan, DateTimeOffset.UtcNow);
        PlanAggregateInvariantValidator.EnsureValid(plan);
        lock (_sync)
        {
            EnsureDirectory();
            var path = GetPlanPath(plan.PlanId);
            JsonFileStorage.AtomicWrite(path, plan, WriteOptions);
            return plan;
        }
    }

    /// <summary>
    /// Atomically applies a recovery transition when the durable execution state still matches
    /// <paramref name="expected"/>. A presentation-only rename is preserved and does not interrupt
    /// execution; structural or lifecycle changes reject the stale transition.
    /// </summary>
    internal Plan SaveRecoveryTransition(Plan expected, Plan plan)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(plan);
        if (!string.Equals(expected.PlanId, plan.PlanId, StringComparison.Ordinal))
            throw new InvalidOperationException("The expected and updated plans do not have the same identity.");
        PlanAggregateInvariantValidator.EnsureValid(plan);

        lock (_sync)
        {
            var current = LoadInternal(expected.PlanId)
                ?? throw new InvalidOperationException(
                    $"Plan '{expected.PlanId}' no longer exists or could not be loaded.");
            var comparableCurrent = current with { DisplayTitle = expected.DisplayTitle };
            if (!PlansAreEquivalent(comparableCurrent, expected))
                throw new InvalidOperationException(
                    "The durable plan changed before recovery could be saved. SquadDash left the newer plan unchanged.");

            var merged = plan with { DisplayTitle = current.DisplayTitle };
            EnsureDirectory();
            JsonFileStorage.AtomicWrite(GetPlanPath(merged.PlanId), merged, WriteOptions);
            return merged;
        }
    }

    /// <summary>
    /// Compare-and-swap persistence for authoritative runtime transitions. The whole execution
    /// aggregate must still match the state used by the state machine; a concurrent display-only
    /// rename is merged, while every lifecycle or runtime change forces the caller to reload.
    /// </summary>
    internal Plan SaveRuntimeTransition(Plan expected, Plan plan)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(plan);
        if (!string.Equals(expected.PlanId, plan.PlanId, StringComparison.Ordinal))
            throw new InvalidOperationException("The expected and updated plans do not have the same identity.");
        PlanAggregateInvariantValidator.EnsureValid(plan);

        var expectedVersion = expected.RuntimeState?.Version ?? 0;
        var updatedVersion = plan.RuntimeState?.Version
            ?? throw new InvalidOperationException("A runtime transition must include durable runtime state.");
        if (updatedVersion != expectedVersion + 1)
            throw new InvalidOperationException(
                $"Runtime version must advance exactly once ({expectedVersion} -> {expectedVersion + 1}).");

        lock (_sync)
        {
            var current = LoadInternal(expected.PlanId)
                ?? throw new InvalidOperationException(
                    $"Plan '{expected.PlanId}' no longer exists or could not be loaded.");
            var comparableCurrent = current with { DisplayTitle = expected.DisplayTitle };
            if (!PlansAreEquivalent(comparableCurrent, expected))
                throw new PlanRuntimeConcurrencyException(
                    "The durable plan changed before the runtime transition could be saved. " +
                    "SquadDash left the newer plan unchanged.");

            var merged = plan with { DisplayTitle = current.DisplayTitle };
            EnsureDirectory();
            JsonFileStorage.AtomicWrite(GetPlanPath(merged.PlanId), merged, WriteOptions);
            return merged;
        }
    }

    /// <summary>
    /// Renames only the plan's user-facing alias. The latest durable plan is loaded and updated
    /// while holding the workspace store lock, so a stale panel row cannot overwrite execution
    /// progress, approval state, validation state, or interruption evidence.
    /// </summary>
    internal Plan RenameDisplayTitle(string planId, string displayTitle)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(planId);
        ArgumentException.ThrowIfNullOrWhiteSpace(displayTitle);

        var normalizedTitle = displayTitle.Trim();
        lock (_sync)
        {
            var current = LoadInternal(planId)
                ?? throw new InvalidOperationException($"Plan '{planId}' no longer exists or could not be loaded.");
            var storedAlias = string.Equals(normalizedTitle, current.Title, StringComparison.Ordinal)
                ? null
                : normalizedTitle;
            var updated = current with { DisplayTitle = storedAlias };
            EnsureDirectory();
            JsonFileStorage.AtomicWrite(GetPlanPath(planId), updated, WriteOptions);
            return updated;
        }
    }

    /// <summary>
    /// Loads and validates the plan with the given <paramref name="planId"/>.
    /// Returns <see langword="null"/> when absent, corrupt, or identity-mismatched.
    /// </summary>
    internal Plan? Load(string planId)
    {
        lock (_sync)
        {
            return LoadInternal(planId);
        }
    }

    /// <summary>
    /// Resolves a transcript reference that may name either a plan or one of its tasks.
    /// Exact plan identity wins when both identities exist. Returns <see langword="null"/>
    /// when the reference is absent or matches tasks in more than one plan.
    /// </summary>
    internal Plan? LoadByPlanOrTaskReference(string referenceId)
    {
        lock (_sync)
        {
            var exactPlan = LoadInternal(referenceId);
            if (exactPlan is not null) return exactPlan;
            if (!Directory.Exists(_plansFolder)) return null;

            Plan? containingPlan = null;
            foreach (var path in Directory.EnumerateFiles(_plansFolder, "*.json"))
            {
                var planId = Path.GetFileNameWithoutExtension(path);
                var plan = LoadInternal(planId);
                if (plan is null || !plan.Tasks.Any(task =>
                        string.Equals(task.TaskId, referenceId, StringComparison.Ordinal)))
                    continue;

                if (containingPlan is not null)
                {
                    SquadDashTrace.Write(TraceCategory.General,
                        $"Plan/task reference '{referenceId}' is ambiguous across plans " +
                        $"'{containingPlan.PlanId}' and '{plan.PlanId}'.");
                    return null;
                }

                containingPlan = plan;
            }

            return containingPlan;
        }
    }

    /// <summary>
    /// Loads all plans found in the plans folder.
    /// Silently skips any file that fails to parse or fails identity validation.
    /// </summary>
    internal IReadOnlyList<Plan> LoadAll()
    {
        lock (_sync)
        {
            if (!Directory.Exists(_plansFolder)) return [];
            var plans = new List<Plan>();
            foreach (var path in Directory.EnumerateFiles(_plansFolder, "*.json"))
            {
                var planId = Path.GetFileNameWithoutExtension(path);
                var plan = LoadInternal(planId);
                if (plan is not null) plans.Add(plan);
            }
            return plans;
        }
    }

    /// <summary>
    /// Permanently removes the plan file for <paramref name="planId"/>.
    /// Safe to call when the file does not exist.
    /// </summary>
    internal void Delete(string planId)
    {
        lock (_sync)
        {
            var path = GetPlanPath(planId);
            if (File.Exists(path)) File.Delete(path);
        }
    }

    /// <summary>
    /// Returns <see langword="true"/> when a persisted plan with
    /// <paramref name="planId"/> exists on disk.
    /// </summary>
    internal bool Exists(string planId)
    {
        lock (_sync)
        {
            return File.Exists(GetPlanPath(planId));
        }
    }

    // ─── Internal helpers ────────────────────────────────────────────────────

    private Plan? LoadInternal(string planId)
    {
        var path = GetPlanPath(planId);
        if (!File.Exists(path)) return null;

        try
        {
            var json = File.ReadAllText(path);
            var plan = JsonSerializer.Deserialize<Plan>(json, ReadOptions);
            if (plan is null ||
                !string.Equals(plan.PlanId, planId, StringComparison.Ordinal))
            {
                SquadDashTrace.Write(TraceCategory.General,
                    $"Plan '{planId}' failed identity validation.");
                return null;
            }
            if (!PlanLifecycleStatus.All.Contains(plan.LifecycleStatus))
            {
                SquadDashTrace.Write(TraceCategory.General,
                    $"Plan '{planId}' contains unknown lifecycle status '{plan.LifecycleStatus}'.");
                return null;
            }
            var reconciled = PlanAggregateInvariantValidator.ReconcileLoadedPlan(
                plan,
                DateTimeOffset.UtcNow);
            if (!ReferenceEquals(reconciled, plan) && reconciled != plan)
            {
                JsonFileStorage.AtomicWrite(path, reconciled, WriteOptions);
                SquadDashTrace.Write(
                    "PlanRuntime",
                    $"Reconciled contradictory durable runtime state for plan '{planId}' while loading.");
            }
            return reconciled;
        }
        catch (JsonException ex)
        {
            SquadDashTrace.Write(TraceCategory.General,
                $"Plan '{planId}' contains invalid JSON: {ex.Message}");
            return null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            SquadDashTrace.Write(TraceCategory.General,
                $"Plan '{planId}' could not be read: {ex.Message}");
            return null;
        }
    }

    private void EnsureDirectory() => Directory.CreateDirectory(_plansFolder);

    private static bool PlansAreEquivalent(Plan first, Plan second) =>
        string.Equals(
            JsonSerializer.Serialize(first, WriteOptions),
            JsonSerializer.Serialize(second, WriteOptions),
            StringComparison.Ordinal);

    private string GetPlanPath(string planId) =>
        Path.Combine(_plansFolder, planId + ".json");
}

internal sealed class PlanRuntimeConcurrencyException : InvalidOperationException
{
    internal PlanRuntimeConcurrencyException(string message) : base(message) { }
}
