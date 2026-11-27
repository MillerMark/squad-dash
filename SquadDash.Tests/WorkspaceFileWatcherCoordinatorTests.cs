extern alias ProductionApp;

using System.Collections.Concurrent;
using System.IO;
using System.Text.Json;
using System.Threading.Channels;
using NUnit.Framework;
using Coordinator = ProductionApp::SquadDash.WorkspaceFileWatcherCoordinator;

namespace SquadDash.Tests;

[TestFixture]
[NonParallelizable]
internal sealed class WorkspaceFileWatcherCoordinatorTests
{
    private static readonly TimeSpan EventTimeout = TimeSpan.FromSeconds(5);
    private string _root = null!;
    private readonly Channel<Action> _uiPosts = Channel.CreateUnbounded<Action>();
    private readonly ConcurrentQueue<Exception> _errors = new();
    private Coordinator _coordinator = null!;
    private int _notifications;

    [SetUp]
    public void SetUp()
    {
        _root = Path.GetFullPath(Path.Combine("TestResults", "InboxWatcher-" + Guid.NewGuid().ToString("N")));
        Directory.CreateDirectory(_root);
        while (_uiPosts.Reader.TryRead(out _)) { }
        _errors.Clear();
        _notifications = 0;
        _coordinator = new Coordinator(
            (action, _) => _uiPosts.Writer.TryWrite(action),
            (_, exception, _) => _errors.Enqueue(exception),
            () => _notifications++,
            _ => { }, (_, _) => { }, () => { }, () => { },
            _ => { }, _ => { }, () => { }, () => { });
    }

    [TearDown]
    public async Task TearDown()
    {
        _coordinator.Dispose();
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                Directory.Delete(_root, recursive: true);
                break;
            }
            catch (IOException) when (attempt < 5)
            {
                await Task.Delay(50);
            }
        }
        Assert.That(_errors, Is.Empty);
    }

    [TestCase("local", false)]
    [TestCase("local", true)]
    [TestCase("linked", false)]
    [TestCase("linked", true)]
    [TestCase("external", false)]
    [TestCase("external", true)]
    public async Task MissingInbox_RegistrationIsObservational_AndLaterArrivalIsDetected(
        string layout, bool missingParents)
    {
        var inbox = CreateLayout(layout, missingParents);
        var before = Snapshot();

        _coordinator.ConfigureInboxWatcher(inbox);

        Assert.That(Directory.Exists(inbox), Is.False);
        Assert.That(Snapshot(), Is.EqualTo(before), "Registration must not mutate any workspace or target.");
        await AssertNoNotificationAsync();

        // Create each missing level separately to exercise continued ancestor observation.
        var missing = new Stack<string>();
        for (var path = inbox; !Directory.Exists(path); path = Path.GetDirectoryName(path)!)
            missing.Push(path);
        while (missing.TryPop(out var path))
        {
            Directory.CreateDirectory(path);
            await ExpectNotificationAsync();
            await DrainUntilQuietAsync();
        }

        var message = Path.Combine(inbox, "message.md");
        File.WriteAllText(message, "created");
        await ExpectNotificationAsync();
        await DrainUntilQuietAsync();

        File.AppendAllText(message, "\nchanged");
        await ExpectNotificationAsync();
        await DrainUntilQuietAsync();

        var renamed = Path.Combine(inbox, "renamed.md");
        File.Move(message, renamed);
        await ExpectNotificationAsync();
        await DrainUntilQuietAsync();

        File.Delete(renamed);
        await ExpectNotificationAsync();
    }

    [TestCase("local")]
    [TestCase("linked")]
    [TestCase("external")]
    public async Task ExistingInbox_RegistrationIsObservational_AndNestedMessageChangesAreDetected(string layout)
    {
        var inbox = CreateLayout(layout, missingParents: false);
        var nested = Path.Combine(inbox, "nested");
        Directory.CreateDirectory(nested);
        var message = Path.Combine(nested, "message.md");
        File.WriteAllText(message, "existing");
        var before = Snapshot();

        _coordinator.ConfigureInboxWatcher(inbox + Path.DirectorySeparatorChar);

        Assert.That(Snapshot(), Is.EqualTo(before));
        await AssertNoNotificationAsync();
        File.AppendAllText(message, "\nchanged");
        await ExpectNotificationAsync();
        await DrainUntilQuietAsync();
        File.Move(message, Path.Combine(nested, "renamed.md"));
        await ExpectNotificationAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AncestorWatcher_ExcludesUnrelatedSiblingEvents(bool missingParents)
    {
        var inbox = CreateLayout("external", missingParents);
        var ancestor = Path.GetDirectoryName(inbox)!;
        while (!Directory.Exists(ancestor))
            ancestor = Path.GetDirectoryName(ancestor)!;
        var nextSegment = Path.GetRelativePath(ancestor, inbox).Split(Path.DirectorySeparatorChar)[0];
        var sibling = Path.Combine(ancestor, nextSegment + "-sibling");
        var ancestorSibling = Path.Combine(ancestor, "unrelated");
        Directory.CreateDirectory(sibling);
        Directory.CreateDirectory(ancestorSibling);
        _coordinator.ConfigureInboxWatcher(inbox);

        foreach (var directory in new[] { sibling, ancestorSibling })
        {
            var file = Path.Combine(directory, "message.md");
            var renamed = Path.Combine(directory, "renamed.md");
            File.WriteAllText(file, "unrelated");
            File.AppendAllText(file, "\nchanged");
            File.Move(file, renamed);
            File.Delete(renamed);
            var child = Path.Combine(directory, "child");
            Directory.CreateDirectory(child);
            Directory.Move(child, child + "-renamed");
            Directory.Delete(child + "-renamed");
        }
        await AssertNoNotificationAsync();

        Directory.CreateDirectory(inbox);
        await ExpectNotificationAsync();
    }

    [TestCase("local")]
    [TestCase("linked")]
    [TestCase("external")]
    public async Task MissingParents_RenamedPopulatedAncestorIsDetected_AndRemainsObserved(string layout)
    {
        var inbox = CreateLayout(layout, missingParents: true);
        var target = Path.GetDirectoryName(inbox)!;
        while (!Directory.Exists(Path.GetDirectoryName(target)))
            target = Path.GetDirectoryName(target)!;
        var staging = target + "-staging";
        var stagedInbox = Path.Combine(staging, Path.GetRelativePath(target, inbox));
        Directory.CreateDirectory(stagedInbox);
        File.WriteAllText(Path.Combine(stagedInbox, "message.md"), "arrived with directory");
        _coordinator.ConfigureInboxWatcher(inbox);

        Directory.Move(staging, target);
        await ExpectNotificationAsync();
        await DrainUntilQuietAsync();
        File.AppendAllText(Path.Combine(inbox, "message.md"), "\nchanged");
        await ExpectNotificationAsync();
        await DrainUntilQuietAsync();

        // Only the old rename path intersects the inbox.
        Directory.Move(target, staging);
        await ExpectNotificationAsync();
        await DrainUntilQuietAsync();
        Directory.Move(staging, target);
        await ExpectNotificationAsync();
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task AncestorWatcher_MessageRenamedAcrossInboxBoundaryIsDetected(bool moveOut)
    {
        var inbox = CreateLayout("external", missingParents: false);
        var outside = Path.Combine(Path.GetDirectoryName(inbox)!, "outside.md");
        _coordinator.ConfigureInboxWatcher(inbox);
        Directory.CreateDirectory(inbox);
        await ExpectNotificationAsync();
        var inside = Path.Combine(inbox, "message.md");
        File.WriteAllText(moveOut ? inside : outside, "message");
        await DrainUntilQuietAsync();

        File.Move(moveOut ? inside : outside, moveOut ? outside : inside);
        await ExpectNotificationAsync();
    }

    [Test]
    public async Task ReconfigureAndDispose_StopObservingPreviousInbox()
    {
        var oldInbox = CreateLayout("local", missingParents: false);
        Directory.CreateDirectory(oldInbox);
        var newInbox = Path.Combine(_root, "new-target", "inbox");
        _coordinator.ConfigureInboxWatcher(oldInbox);
        _coordinator.ConfigureInboxWatcher(newInbox);

        File.WriteAllText(Path.Combine(oldInbox, "ignored.md"), "old");
        await AssertNoNotificationAsync();
        Directory.CreateDirectory(newInbox);
        await ExpectNotificationAsync();
        await DrainUntilQuietAsync();

        _coordinator.DisposeInboxWatcher();
        File.WriteAllText(Path.Combine(newInbox, "ignored.md"), "disposed");
        await AssertNoNotificationAsync();
    }

    private string CreateLayout(string layout, bool missingParents)
    {
        var workspace = Path.Combine(_root, "workspace");
        Directory.CreateDirectory(workspace);
        var target = layout switch
        {
            "local" => Path.Combine(workspace, ".squad"),
            "linked" => Path.Combine(_root, "shared-team", ".squad"),
            "external" => Path.Combine(_root, "external-target", "state"),
            _ => throw new ArgumentOutOfRangeException(nameof(layout))
        };
        if (layout != "local")
        {
            var configDirectory = Path.Combine(workspace, ".squad");
            Directory.CreateDirectory(configDirectory);
            File.WriteAllText(Path.Combine(configDirectory, "config.json"),
                JsonSerializer.Serialize(new
                {
                    version = 1,
                    teamRoot = layout == "linked" ? Path.GetRelativePath(workspace, target) : target
                }));
        }
        if (!missingParents)
            Directory.CreateDirectory(target);
        return Path.Combine(target, "inbox");
    }

    private string[] Snapshot() =>
        Directory.EnumerateFileSystemEntries(_root, "*", SearchOption.AllDirectories)
            .Prepend(_root)
            .OrderBy(path => path, StringComparer.Ordinal)
            .Select(path => string.Join("|", Path.GetRelativePath(_root, path),
                File.GetAttributes(path), File.GetCreationTimeUtc(path).Ticks,
                File.GetLastWriteTimeUtc(path).Ticks,
                File.Exists(path) ? Convert.ToBase64String(File.ReadAllBytes(path)) : "directory"))
            .ToArray();

    private async Task ExpectNotificationAsync()
    {
        using var timeout = new CancellationTokenSource(EventTimeout);
        var action = await _uiPosts.Reader.ReadAsync(timeout.Token);
        var before = _notifications;
        action();
        Assert.That(_notifications, Is.EqualTo(before + 1));
    }

    private async Task AssertNoNotificationAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMilliseconds(400));
        try
        {
            await _uiPosts.Reader.ReadAsync(timeout.Token);
            Assert.Fail("An unrelated event posted an inbox notification.");
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested) { }
    }

    private async Task DrainUntilQuietAsync()
    {
        using var deadline = new CancellationTokenSource(EventTimeout);
        while (true)
        {
            using var quiet = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token);
            quiet.CancelAfter(TimeSpan.FromMilliseconds(200));
            try
            {
                var action = await _uiPosts.Reader.ReadAsync(quiet.Token);
                action();
            }
            catch (OperationCanceledException) when (!deadline.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
