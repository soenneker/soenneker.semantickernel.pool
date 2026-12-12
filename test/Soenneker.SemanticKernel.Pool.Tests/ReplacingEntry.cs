using System.Threading;
using System.Threading.Tasks;
using Soenneker.SemanticKernel.Dtos.Options;
using Soenneker.SemanticKernel.Enums.KernelType;
using Soenneker.SemanticKernel.Pool.Abstract;

namespace Soenneker.SemanticKernel.Pool.Tests;

internal sealed class ReplacingEntry(ISemanticKernelPool pool, string poolId, string key) : IKernelPoolEntry
{
    public SemanticKernelOptions Options { get; } = new() { Type = KernelType.Chat };
    public IKernelRateLimiter RateLimiter { get; } = new KernelRateLimiter(new SemanticKernelOptions());
    public string Key => key;

    public async ValueTask<bool> IsAvailable(CancellationToken cancellationToken = default)
    {
        await pool.Remove(poolId, key, cancellationToken);
        await pool.Add(poolId, key, new SemanticKernelOptions { Type = KernelType.Chat }, cancellationToken);
        return true;
    }

    public ValueTask<(int Second, int Minute, int Day)> RemainingQuota(CancellationToken cancellationToken = default) =>
        RateLimiter.GetRemaining(cancellationToken);
}
