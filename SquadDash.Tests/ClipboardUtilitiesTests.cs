using System.Runtime.InteropServices;
using System.Threading;

namespace SquadDash.Tests;

[TestFixture]
internal sealed class ClipboardUtilitiesTests
{
    [Test]
    public async Task SuccessfulWrite_IsExplicitAndPerformedOnce()
    {
        var writes = 0;
        var writer = new ClipboardWriteCoordinator(action => { action(); return Task.CompletedTask; });
        var result = await writer.WriteAsync(() => writes++);
        Assert.Multiple(() =>
        {
            Assert.That(result.Succeeded, Is.True);
            Assert.That(result.Error, Is.Null);
            Assert.That(writes, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task Contention_RetriesAreBounded_AndReasonIsReturned()
    {
        var attempts = 0;
        var writer = new ClipboardWriteCoordinator(action => { action(); return Task.CompletedTask; });
        var operation = writer.WriteAsync(() =>
        {
            attempts++;
            throw new ExternalException("Clipboard locked.");
        });
        Assert.That(operation.IsCompleted, Is.False, "Backoff must yield rather than blocking its caller.");
        var result = await operation;
        Assert.Multiple(() =>
        {
            Assert.That(result.Succeeded, Is.False);
            Assert.That(result.Error, Does.Contain("Clipboard locked."));
            Assert.That(attempts, Is.EqualTo(ClipboardWriteCoordinator.MaxAttempts));
        });
    }

    [Test]
    public async Task TransientContention_CanSucceedOnRetry()
    {
        var attempts = 0;
        var writer = new ClipboardWriteCoordinator(action => { action(); return Task.CompletedTask; });
        var result = await writer.WriteAsync(() =>
        {
            if (++attempts < 2) throw new ExternalException("Busy.");
        });
        Assert.That(result.Succeeded, Is.True);
        Assert.That(attempts, Is.EqualTo(2));
    }

    [Test]
    public async Task OverlappingAsyncAndSyncWrites_DoNotQueueOrOverwriteActiveCopy()
    {
        var started = new TaskCompletionSource();
        var release = new TaskCompletionSource();
        var writes = 0;
        var writer = new ClipboardWriteCoordinator(async action =>
        {
            started.SetResult();
            await release.Task;
            action();
        });
        var first = writer.WriteAsync(() => writes++);
        await started.Task;
        var second = await writer.WriteAsync(() => writes++);
        var synchronous = writer.TryWrite(() => writes++);
        release.SetResult();
        Assert.That((await first).Succeeded, Is.True);
        Assert.Multiple(() =>
        {
            Assert.That(second.Succeeded, Is.False);
            Assert.That(second.Error, Does.Contain("in progress"));
            Assert.That(synchronous.Succeeded, Is.False);
            Assert.That(writes, Is.EqualTo(1));
        });
    }

    [Test]
    public async Task PermanentFailure_IsNotRetried_AndReleasesGate()
    {
        var attempts = 0;
        var writer = new ClipboardWriteCoordinator(action => { action(); return Task.CompletedTask; });
        var result = await writer.WriteAsync(() =>
        {
            attempts++;
            throw new InvalidOperationException("Unsupported clipboard data.");
        });
        Assert.That(result.Succeeded, Is.False);
        Assert.That(attempts, Is.EqualTo(1));
        Assert.That((await writer.WriteAsync(() => { })).Succeeded, Is.True);
    }

    [Test]
    public async Task EmptyInputs_FailWithoutTouchingClipboard()
    {
        Assert.That((await ClipboardUtilities.SetTextAsync("")).Succeeded, Is.False);
        Assert.That((await ClipboardUtilities.SetTextAsync(null)).Error, Does.Contain("no text"));
        Assert.That((await ClipboardUtilities.SetImageAsync(null)).Succeeded, Is.False);
        Assert.That(ClipboardUtilities.TrySetText("").Succeeded, Is.False);
    }

    [Test]
    public async Task AsyncWriter_UsesDedicatedSTA_WithDispatcherPump()
    {
        var caller = Environment.CurrentManagedThreadId;
        var apartment = ApartmentState.Unknown;
        var worker = caller;
        await ClipboardUtilities.RunOnStaAsync(() =>
        {
            apartment = Thread.CurrentThread.GetApartmentState();
            worker = Environment.CurrentManagedThreadId;
            Assert.That(System.Windows.Threading.Dispatcher.FromThread(Thread.CurrentThread), Is.Not.Null);
        });
        Assert.That(apartment, Is.EqualTo(ApartmentState.STA));
        Assert.That(worker, Is.Not.EqualTo(caller));
    }
}
