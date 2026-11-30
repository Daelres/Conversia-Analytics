using Conversia.Application.Interfaces;

namespace Conversia.Application.Services;

/// <summary>The platform administrator's per-account brake (<see cref="IAdminLoginThrottle"/>). Registered as a singleton.</summary>
public sealed class AdminLoginThrottle : LoginThrottle, IAdminLoginThrottle
{
    public AdminLoginThrottle(TimeProvider time)
        : base(time)
    {
    }
}
