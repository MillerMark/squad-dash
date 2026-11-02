namespace SquadDash.Tests;

[TestFixture]
internal sealed class KeyedAsyncInstanceRegistryTests
{
    [Test]
    public async Task ConcurrentRequests_ShareCreationUntilReleased()
    {
        var registry = new KeyedAsyncInstanceRegistry<object>();
        var completion = new TaskCompletionSource<object>(
            TaskCreationOptions.RunContinuationsAsynchronously);
        var creationCount = 0;

        Task<object> Create()
        {
            creationCount++;
            return completion.Task;
        }

        var first = registry.GetOrCreateAsync("plan-review", Create);
        var second = registry.GetOrCreateAsync("plan-review", Create);
        var instance = new object();
        completion.SetResult(instance);

        Assert.Multiple(() =>
        {
            Assert.That(first, Is.SameAs(second));
            Assert.That(first.Result, Is.SameAs(instance));
            Assert.That(creationCount, Is.EqualTo(1));
        });

        registry.Release("plan-review", instance);
        var replacement = new object();
        var reopened = await registry.GetOrCreateAsync(
            "plan-review",
            () =>
            {
                creationCount++;
                return Task.FromResult(replacement);
            });

        Assert.That(reopened, Is.SameAs(replacement));
        Assert.That(creationCount, Is.EqualTo(2));
    }

    [Test]
    public async Task FailedCreation_IsEvictedSoNextRequestCanRetry()
    {
        var registry = new KeyedAsyncInstanceRegistry<object>();
        var creationCount = 0;

        Assert.ThrowsAsync<InvalidOperationException>(async () =>
            await registry.GetOrCreateAsync(
                "plan-review",
                () =>
                {
                    creationCount++;
                    return Task.FromException<object>(new InvalidOperationException("Git failed."));
                }));

        await Task.Yield();
        var recovered = new object();
        var result = await registry.GetOrCreateAsync(
            "plan-review",
            () =>
            {
                creationCount++;
                return Task.FromResult(recovered);
            });

        Assert.Multiple(() =>
        {
            Assert.That(result, Is.SameAs(recovered));
            Assert.That(creationCount, Is.EqualTo(2));
        });
    }
}
