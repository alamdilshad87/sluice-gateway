using Sluice.RateLimiting;

namespace Sluice.Tests.Stores;

/// <summary>A stand-in for Redis that can be told to succeed, throw, or hang.</summary>
public sealed class ControllableStore : IRateLimitStore
{
    public enum Behaviour { Succeed, Throw, Hang }

    public Behaviour Mode { get; set; } = Behaviour.Succeed;
    public int Calls { get; private set; }

    public async ValueTask<RateLimitDecision> AcquireAsync(string key, RateLimitRule rule, CancellationToken cancellationToken = default)
    {
        Calls++;
        switch (Mode)
        {
            case Behaviour.Throw:
                throw new InvalidOperationException("simulated Redis outage");
            case Behaviour.Hang:
                await Task.Delay(Timeout.Infinite, cancellationToken);
                throw new UnreachableException();
            default:
                return new RateLimitDecision(true, rule.Limit, rule.Limit - 1, rule.Window, TimeSpan.Zero);
        }
    }

    private sealed class UnreachableException : Exception;
}
