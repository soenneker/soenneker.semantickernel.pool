using System;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.SemanticKernel.Dtos.Options;
using Soenneker.SemanticKernel.Enums.KernelType;
using Soenneker.SemanticKernel.Pool.Abstract;
using Soenneker.Tests.HostedUnit;

namespace Soenneker.SemanticKernel.Pool.Tests;

[ClassDataSource<Host>(Shared = SharedType.PerTestSession)]
public class SemanticKernelPoolManagerTests : HostedUnitTest
{
    private readonly ISemanticKernelPool _manager;

    public SemanticKernelPoolManagerTests(Host host) : base(host)
    {
        _manager = Resolve<ISemanticKernelPool>(true);
    }

    [Test]
    public async Task Zero_token_requests_still_use_the_daily_request_budget()
    {
        var limiter = new KernelRateLimiter(new SemanticKernelOptions { RequestsPerDay = 2, TokensPerDay = 3 });
        await Assert.That(await limiter.TryConsume(0)).IsTrue();
        await Assert.That(await limiter.TryConsume(4)).IsFalse();
        await Assert.That((await limiter.GetRemaining()).Day).IsEqualTo(1);
        await Assert.That(await limiter.TryConsume(2)).IsTrue();
        await Assert.That(await limiter.TryConsume(0)).IsFalse();
        await Assert.That((await limiter.GetRemaining()).Day).IsEqualTo(0);
        await Assert.That(await limiter.GetRemainingTokens()).IsEqualTo(1);
    }

    [Test]
    public async Task Only_configured_windows_limit_consumption()
    {
        var unlimited = new KernelRateLimiter(new SemanticKernelOptions());
        await Assert.That(await unlimited.TryConsume()).IsTrue();
        await Assert.That(await unlimited.GetRemaining()).IsEqualTo((int.MaxValue, int.MaxValue, int.MaxValue));
        await Assert.That(await unlimited.GetRemainingTokens()).IsEqualTo(int.MaxValue);

        var limiter = new KernelRateLimiter(new SemanticKernelOptions { RequestsPerMinute = 1, TokensPerDay = 10 });
        await Assert.That(await limiter.TryConsume(4)).IsTrue();
        await Assert.That(await limiter.TryConsume(1)).IsFalse();
        await Assert.That(await limiter.GetRemaining()).IsEqualTo((int.MaxValue, 0, int.MaxValue));
        await Assert.That(await limiter.GetRemainingTokens()).IsEqualTo(6);
    }

    [Test]
    public async Task Removed_entry_is_not_returned_when_key_is_reused_during_availability_check()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var entry = new ReplacingEntry(_manager, "replace", "same-key");
        await _manager.Add("replace", entry.Key, entry, timeout.Token);
        var result = await _manager.GetAvailable("replace", cancellationToken: timeout.Token);
        await Assert.That(_manager.TryGet("replace", entry.Key, out var current)).IsTrue();
        await Assert.That(ReferenceEquals(result.entry, current)).IsTrue();
        await Assert.That(ReferenceEquals(result.entry, entry)).IsFalse();
    }

    [Test]
    public async Task Token_budget_rejects_negative_and_overflowing_consumption()
    {
        var limiter = new KernelRateLimiter(new SemanticKernelOptions { TokensPerDay = int.MaxValue });
        await Assert.That(async () => await limiter.TryConsume(-1)).Throws<ArgumentOutOfRangeException>();
        await Assert.That(await limiter.TryConsume(int.MaxValue)).IsTrue();
        await Assert.That(await limiter.TryConsume(1)).IsFalse();
        await Assert.That(await limiter.GetRemainingTokens()).IsEqualTo(0);
    }

    [Test]
    public async Task Canceled_changes_leave_registration_intact()
    {
        var canceled = new CancellationToken(true);
        var options = new SemanticKernelOptions { Type = KernelType.Chat };
        await Assert.That(async () => await _manager.Add("cancel", "one", options, canceled)).Throws<OperationCanceledException>();
        await Assert.That(_manager.TryGet("cancel", "one", out _)).IsFalse();
        await _manager.Add("cancel", "one", options);
        await Assert.That(async () => await _manager.Remove("cancel", "one", canceled)).Throws<OperationCanceledException>();
        await Assert.That(_manager.TryGet("cancel", "one", out _)).IsTrue();
    }

    [Test]
    public async Task Waiting_consumer_follows_recreated_pool()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(6));
        var options = new SemanticKernelOptions { Type = KernelType.Chat };
        await _manager.Add("recreate", "old", new SemanticKernelOptions { Type = KernelType.Chat, RequestsPerDay = 0 });
        var waiting = _manager.GetAvailable("recreate", cancellationToken: timeout.Token);
        await _manager.Clear("recreate");
        await _manager.Add("recreate", "new", options);
        var result = await waiting;
        await Assert.That(result.entry?.Key).IsEqualTo("new");
    }

    [Test]
    public async Task Concurrent_registration_preserves_entries_across_pool_resizes()
    {
        const int poolCount = 12;
        const int entriesPerPool = 32;
        var options = new SemanticKernelOptions { Type = KernelType.Chat };

        await Parallel.ForAsync(0, poolCount * entriesPerPool, async (i, token) =>
        {
            string pool = $"resize-{i % poolCount}";
            string key = $"entry-{i}";
            await _manager.Add(pool, key, options, token);
        });

        for (int i = 0; i < poolCount; i++)
        {
            string pool = $"resize-{i}";
            var quotas = await _manager.GetRemainingQuotas(pool);
            await Assert.That(quotas.Count).IsEqualTo(entriesPerPool);
            for (int j = i; j < poolCount * entriesPerPool; j += poolCount)
                await Assert.That(_manager.TryGet(pool, $"entry-{j}", out _)).IsTrue();
        }
    }
}
