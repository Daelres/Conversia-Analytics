using Conversia.Application.Interfaces;

namespace Conversia.Application.Services;

/// <summary>The companies' per-account brake (<see cref="ITenantLoginThrottle"/>). Registered as a singleton.</summary>
public sealed class TenantLoginThrottle : LoginThrottle, ITenantLoginThrottle
{
    public TenantLoginThrottle(TimeProvider time)
        : base(time)
    {
    }
}
