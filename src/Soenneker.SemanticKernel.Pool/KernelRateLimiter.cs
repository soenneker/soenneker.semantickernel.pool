using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.Asyncs.Locks;
using Soenneker.Extensions.ValueTask;
using Soenneker.SemanticKernel.Dtos.Options;
using Soenneker.SemanticKernel.Pool.Abstract;

namespace Soenneker.SemanticKernel.Pool;

/// <inheritdoc cref="IKernelRateLimiter"/>
public sealed class KernelRateLimiter : IKernelRateLimiter
{
    private readonly Queue<long>? _secondWindow;
    private readonly Queue<long>? _minuteWindow;
    private readonly Queue<long>? _dayWindow;
    private readonly Queue<(long Timestamp, int Tokens)>? _tokenDayWindow;

    private readonly int? _requestsPerSecond;
    private readonly int? _requestsPerMinute;
    private readonly int? _requestsPerDay;
    private readonly int? _tokensPerDay;

    private readonly AsyncLock? _lock;
    private int _tokenSum;

    public KernelRateLimiter(SemanticKernelOptions options)
    {
        _requestsPerSecond = options.RequestsPerSecond;
        _requestsPerMinute = options.RequestsPerMinute;
        _requestsPerDay = options.RequestsPerDay;
        _tokensPerDay = options.TokensPerDay;

        if (_requestsPerSecond is not null)
            _secondWindow = new Queue<long>();
        if (_requestsPerMinute is not null)
            _minuteWindow = new Queue<long>();
        if (_tokensPerDay is not null)
            _tokenDayWindow = new Queue<(long, int)>();
        if (_requestsPerDay is not null)
            _dayWindow = new Queue<long>();

        if (_secondWindow is not null || _minuteWindow is not null || _dayWindow is not null || _tokenDayWindow is not null)
            _lock = new AsyncLock();
    }

    public ValueTask<bool> TryConsume(CancellationToken cancellationToken = default) => TryConsume(1, cancellationToken);

    /// <summary>
    /// Attempts to consume.
    /// </summary>
    /// <param name="tokens">Tokens for the try consume operation.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>true if the requested update was applied; otherwise, false.</returns>
    public ValueTask<bool> TryConsume(int tokens, CancellationToken cancellationToken = default)
    {
        if (tokens < 0 || cancellationToken.IsCancellationRequested)
            return ConsumeSlow(tokens, cancellationToken);

        if (_lock is null)
            return ValueTask.FromResult(true);

        if (!_lock.TryLock(out Releaser lease))
            return ConsumeSlow(tokens, cancellationToken);

        using (lease)
            return ValueTask.FromResult(ConsumeUnderLock(tokens));
    }

    private async ValueTask<bool> ConsumeSlow(int tokens, CancellationToken cancellationToken)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tokens);
        cancellationToken.ThrowIfCancellationRequested();
        using (await _lock!.Lock(cancellationToken).NoSync())
            return ConsumeUnderLock(tokens);
    }

    private bool ConsumeUnderLock(int tokens)
    {
        long ts = DateTime.UtcNow.Ticks;

        CleanupWindows(ts);

        if (_requestsPerSecond is int rps && _secondWindow!.Count >= rps)
            return false;

        if (_requestsPerMinute is int rpm && _minuteWindow!.Count >= rpm)
            return false;

        if (_requestsPerDay is int rpd && DailyCount >= rpd)
            return false;

        if (_tokensPerDay is int tpd && (long)_tokenSum + tokens > tpd)
            return false;

        _secondWindow?.Enqueue(ts);
        _minuteWindow?.Enqueue(ts);

        // Count each daily request once. Only token-bearing requests need a token entry.
        if (_tokenDayWindow is not null && tokens != 0)
        {
            _tokenDayWindow.Enqueue((ts, tokens));
            _tokenSum += tokens;
        }
        else
            _dayWindow?.Enqueue(ts);

        return true;
    }

    public ValueTask<(int Second, int Minute, int Day)> GetRemaining(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
            return RemainingSlow(cancellationToken);

        if (_lock is null)
            return ValueTask.FromResult((int.MaxValue, int.MaxValue, int.MaxValue));

        if (!_lock.TryLock(out Releaser lease))
            return RemainingSlow(cancellationToken);

        using (lease)
            return ValueTask.FromResult(RemainingUnderLock());
    }

    private async ValueTask<(int Second, int Minute, int Day)> RemainingSlow(CancellationToken cancellationToken)
    {
        if (_lock is null)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return (int.MaxValue, int.MaxValue, int.MaxValue);
        }

        using (await _lock.Lock(cancellationToken).NoSync())
            return RemainingUnderLock();
    }

    private (int Second, int Minute, int Day) RemainingUnderLock()
    {
        long nowTicks = DateTime.UtcNow.Ticks;

        CleanupWindows(nowTicks);

        int secondRemaining = _requestsPerSecond.HasValue ? Math.Max(0, _requestsPerSecond.Value - _secondWindow!.Count) : int.MaxValue;
        int minuteRemaining = _requestsPerMinute.HasValue ? Math.Max(0, _requestsPerMinute.Value - _minuteWindow!.Count) : int.MaxValue;
        int dayRemaining = _requestsPerDay.HasValue ? Math.Max(0, _requestsPerDay.Value - DailyCount) : int.MaxValue;

        return (secondRemaining, minuteRemaining, dayRemaining);
    }

    /// <summary>
    /// Gets remaining tokens.
    /// </summary>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>A task whose result is the requested value.</returns>
    public ValueTask<int> GetRemainingTokens(CancellationToken cancellationToken = default)
    {
        if (_tokensPerDay is not int limit || _lock is null)
            return ValueTask.FromResult(int.MaxValue);

        if (cancellationToken.IsCancellationRequested || !_lock.TryLock(out Releaser lease))
            return RemainingTokensSlow(limit, cancellationToken);

        using (lease)
            return ValueTask.FromResult(RemainingTokensUnderLock(limit));
    }

    private async ValueTask<int> RemainingTokensSlow(int limit, CancellationToken cancellationToken)
    {
        using (await _lock!.Lock(cancellationToken).NoSync())
            return RemainingTokensUnderLock(limit);
    }

    private int RemainingTokensUnderLock(int limit)
    {
        CleanupTokenWindow(_tokenDayWindow!, DateTime.UtcNow.Ticks - TimeSpan.TicksPerDay);
        return Math.Max(0, limit - _tokenSum);
    }

    private int DailyCount => _dayWindow!.Count + (_tokenDayWindow?.Count ?? 0);

    private void CleanupWindows(long ticks)
    {
        if (_secondWindow is not null)
            CleanupWindow(_secondWindow, ticks - TimeSpan.TicksPerSecond);
        if (_minuteWindow is not null)
            CleanupWindow(_minuteWindow, ticks - TimeSpan.TicksPerMinute);
        if (_dayWindow is not null)
            CleanupWindow(_dayWindow, ticks - TimeSpan.TicksPerDay);
        if (_tokenDayWindow is not null)
            CleanupTokenWindow(_tokenDayWindow, ticks - TimeSpan.TicksPerDay);
    }

    private static void CleanupWindow(Queue<long> window, long cutoffTicks)
    {
        while (window.TryPeek(out long ts) && ts <= cutoffTicks)
            window.TryDequeue(out _);
    }

    private void CleanupTokenWindow(Queue<(long Timestamp, int Tokens)> window, long cutoffTicks)
    {
        while (window.TryPeek(out (long Timestamp, int Tokens) item) && item.Timestamp <= cutoffTicks)
        {
            window.Dequeue();
            _tokenSum -= item.Tokens;
        }
    }
}
