using Microsoft.SemanticKernel;
using Soenneker.Extensions.Task;
using Soenneker.Extensions.ValueTask;
using Soenneker.SemanticKernel.Cache.Abstract;
using Soenneker.SemanticKernel.Dtos.Options;
using Soenneker.SemanticKernel.Pool.Abstract;
using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Soenneker.SemanticKernel.Enums.KernelType;
using Soenneker.Utils.Delay;

namespace Soenneker.SemanticKernel.Pool;

/// <inheritdoc cref="ISemanticKernelPool"/>
public sealed class SemanticKernelPool : ISemanticKernelPool
{
    private readonly ConcurrentDictionary<string, SubPool> _subPools = new(concurrencyLevel: 4, capacity: 7);
    private readonly ISemanticKernelCache _kernelCache;

    public SemanticKernelPool(ISemanticKernelCache kernelCache)
    {
        _kernelCache = kernelCache;
    }

    public async ValueTask<(Kernel? kernel, IKernelPoolEntry? entry)> GetAvailable(string poolId, KernelType? type = null,
        CancellationToken cancellationToken = default)
    {
        if (type == null)
        {
            type = KernelType.Chat;
        }

        while (!cancellationToken.IsCancellationRequested)
        {
            if (!_subPools.TryGetValue(poolId, out SubPool? pool))
            {
                await DelayUtil.Delay(500, cancellationToken: cancellationToken).NoSync();
                continue;
            }

            var candidates = pool.Candidates;
            if (candidates is null)
            {
                using (await pool.QueueLock.Lock(cancellationToken).NoSync())
                {
                    candidates = pool.Candidates;
                    if (candidates is null)
                    {
                        candidates = new (string Key, IKernelPoolEntry Entry)[pool.OrderedKeys.Count];
                        int index = 0;
                        foreach (string key in pool.OrderedKeys)
                            candidates[index++] = (key, pool.Entries[key]);

                        pool.Candidates = candidates;
                    }
                }
            }

            foreach ((string key, IKernelPoolEntry entry) in candidates)
            {
                if (!IsCurrent(key, entry) || !await entry.IsAvailable(cancellationToken).NoSync())
                    continue;

                // Availability checks can run arbitrary caller code, including replacement of this key.
                if (!IsCurrent(key, entry))
                    continue;

                Kernel kernel = await _kernelCache.Get(key, entry.Options, cancellationToken).NoSync();
                if (IsCurrent(key, entry))
                    return (kernel, entry);
            }

            await DelayUtil.Delay(500, cancellationToken: cancellationToken).NoSync();

            bool IsCurrent(string key, IKernelPoolEntry entry) =>
                _subPools.TryGetValue(poolId, out SubPool? active) && ReferenceEquals(pool, active) &&
                pool.Entries.TryGetValue(key, out IKernelPoolEntry? live) && ReferenceEquals(entry, live) && live.Options.Type == type;
        }

        return (null, null);
    }

    public async ValueTask<Dictionary<string, (int Second, int Minute, int Day)>> GetRemainingQuotas(string poolId,
        CancellationToken cancellationToken = default)
    {
        if (!_subPools.TryGetValue(poolId, out SubPool? pool))
            return new Dictionary<string, (int, int, int)>();

        var result = new Dictionary<string, (int, int, int)>(pool.Candidates?.Length ?? 0);

        foreach (KeyValuePair<string, IKernelPoolEntry> kvp in pool.Entries)
        {
            (int Second, int Minute, int Day) quota = await kvp.Value.RemainingQuota(cancellationToken).NoSync();
            result[kvp.Key] = quota;
        }

        return result;
    }

    public async ValueTask Add(string poolId, string entryKey, SemanticKernelOptions options, CancellationToken cancellationToken = default)
    {
        if (options.Type == null)
            throw new ArgumentException("Type must be set on SemanticKernelOptions", nameof(options));

        var entry = new KernelPoolEntry(entryKey, options);
        await Add(poolId, entryKey, entry, cancellationToken);
    }

    public async ValueTask Add(string poolId, string entryKey, IKernelPoolEntry entry, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        while (true)
        {
            SubPool pool = _subPools.GetOrAdd(poolId, static _ => new SubPool());
            using (await pool.QueueLock.Lock(cancellationToken).NoSync())
            {
                if (!_subPools.TryGetValue(poolId, out SubPool? current) || !ReferenceEquals(current, pool))
                    continue;

                if (pool.Entries.TryAdd(entryKey, entry))
                {
                    pool.NodeMap[entryKey] = pool.OrderedKeys.AddLast(entryKey);
                    pool.Candidates = null;
                }

                return;
            }
        }
    }

    public async ValueTask<bool> Remove(string poolId, string entryKey, CancellationToken cancellationToken = default)
    {
        if (!_subPools.TryGetValue(poolId, out SubPool? pool))
            return false;

        cancellationToken.ThrowIfCancellationRequested();
        using (await pool.QueueLock.Lock(cancellationToken).NoSync())
        {
            if (!_subPools.TryGetValue(poolId, out SubPool? current) || !ReferenceEquals(pool, current) ||
                !pool.Entries.TryRemove(entryKey, out _))
                return false;

            pool.Candidates = null;
            if (pool.NodeMap.Remove(entryKey, out LinkedListNode<string>? node))
                pool.OrderedKeys.Remove(node);

            // Finish eviction before the key can be registered again.
            await _kernelCache.Remove(entryKey, CancellationToken.None).NoSync();
        }
        return true;
    }

    public async ValueTask Clear(string poolId, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        if (_subPools.TryRemove(poolId, out _))
            await _kernelCache.Clear(CancellationToken.None).NoSync();
    }

    public async ValueTask ClearAll(CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        _subPools.Clear();
        await _kernelCache.Clear(CancellationToken.None).NoSync();
    }

    public bool TryGet(string poolId, string entryKey, out IKernelPoolEntry? entry)
    {
        entry = null;
        
        if (!_subPools.TryGetValue(poolId, out SubPool? pool))
            return false;

        return pool.Entries.TryGetValue(entryKey, out entry);
    }
}