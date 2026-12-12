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
    private readonly Queue<long> _secondWindow = new();
    private readonly Queue<long> _minuteWindow = new();
    private readonly Queue<long> _dayWindow = new();
    private readonly Queue<(long Timestamp, int Tokens)> _tokenDayWindow = new();

    private readonly int? _requestsPerSecond;
    private readonly int? _requestsPerMinute;
    private readonly int? _requestsPerDay;
    private readonly int? _tokensPerDay;

    private readonly AsyncLock _lock = new();
    private int _tokenSum;

    public KernelRateLimiter(SemanticKernelOptions options)
    {
        _requestsPerSecond = options.RequestsPerSecond;
        _requestsPerMinute = options.RequestsPerMinute;
        _requestsPerDay = options.RequestsPerDay;
        _tokensPerDay = options.TokensPerDay;
    }

    public ValueTask<bool> TryConsume(CancellationToken cancellationToken = default) => TryConsume(1, cancellationToken);

    /// <summary>
    /// Attempts to consume.
    /// </summary>
    /// <param name="tokens">Tokens for the try consume operation.</param>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>true if the requested update was applied; otherwise, false.</returns>
    public async ValueTask<bool> TryConsume(int tokens, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(tokens);
        cancellationToken.ThrowIfCancellationRequested();
        if (_requestsPerSecond is null && _requestsPerMinute is null && _requestsPerDay is null && _tokensPerDay is null)
        {
            return true;
        }

        using (await _lock.Lock(cancellationToken).NoSync())
        {
            DateTimeOffset now = DateTimeOffset.UtcNow;

            CleanupWindow(_secondWindow, now.Ticks - TimeSpan.TicksPerSecond);
            CleanupWindow(_minuteWindow, now.Ticks - TimeSpan.TicksPerMinute);
            CleanupWindow(_dayWindow, now.Ticks - TimeSpan.TicksPerDay);
            CleanupTokenWindow(_tokenDayWindow, now.Ticks - TimeSpan.TicksPerDay);

            if (_requestsPerSecond is int rps && _secondWindow.Count >= rps)
                return false;

            if (_requestsPerMinute is int rpm && _minuteWindow.Count >= rpm)
                return false;

            if (_requestsPerDay is int rpd && _dayWindow.Count >= rpd)
                return false;

            if (_tokensPerDay is int tpd && (long)_tokenSum + tokens > tpd)
                return false;

            long ts = now.Ticks;

            if (_requestsPerSecond is not null)
                _secondWindow.Enqueue(ts);
            if (_requestsPerMinute is not null)
                _minuteWindow.Enqueue(ts);
            if (_requestsPerDay is not null)
                _dayWindow.Enqueue(ts);

            if (_tokensPerDay is not null && tokens != 0)
            {
                _tokenDayWindow.Enqueue((ts, tokens));
                _tokenSum += tokens;
            }

            return true;
        }
    }

    public async ValueTask<(int Second, int Minute, int Day)> GetRemaining(CancellationToken cancellationToken = default)
    {
        using (await _lock.Lock(cancellationToken).NoSync())
        {
            long nowTicks = DateTimeOffset.UtcNow.Ticks;

            CleanupWindow(_secondWindow, nowTicks - TimeSpan.TicksPerSecond);
            CleanupWindow(_minuteWindow, nowTicks - TimeSpan.TicksPerMinute);
            CleanupWindow(_dayWindow, nowTicks - TimeSpan.TicksPerDay);
            CleanupTokenWindow(_tokenDayWindow, nowTicks - TimeSpan.TicksPerDay);

            int secondRemaining = _requestsPerSecond.HasValue ? Math.Max(0, _requestsPerSecond.Value - _secondWindow.Count) : int.MaxValue;
            int minuteRemaining = _requestsPerMinute.HasValue ? Math.Max(0, _requestsPerMinute.Value - _minuteWindow.Count) : int.MaxValue;
            int dayRemaining = _requestsPerDay.HasValue ? Math.Max(0, _requestsPerDay.Value - _dayWindow.Count) : int.MaxValue;

            return (secondRemaining, minuteRemaining, dayRemaining);
        }
    }

    /// <summary>
    /// Gets remaining tokens.
    /// </summary>
    /// <param name="cancellationToken">Token used to cancel the operation.</param>
    /// <returns>A task whose result is the requested value.</returns>
    public async ValueTask<int> GetRemainingTokens(CancellationToken cancellationToken = default)
    {
        if (_tokensPerDay is null)
            return int.MaxValue;

        using (await _lock.Lock(cancellationToken).NoSync())
        {
            CleanupTokenWindow(_tokenDayWindow, DateTimeOffset.UtcNow.Ticks - TimeSpan.TicksPerDay);
            return Math.Max(0, _tokensPerDay.Value - _tokenSum);
        }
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
