using System.Threading.RateLimiting;
using Conversia.API.Configuration;

namespace Conversia.API.RateLimiting;

/// <summary>
/// <c>POST /api/auth/register-tenant</c> gets the limit of the companies' login (<c>RateLimiting:Login</c>) with a budget of its own per
/// client address: it bounds how fast anyone can create companies or probe which emails are taken, and a flood of registrations cannot
/// lock anyone out of signing in.
/// </summary>
public static class RegistrationRateLimitingExtensions
{
    public const string PolicyName = "register-tenant";

    public static IServiceCollection AddRegistrationRateLimiting(this IServiceCollection services, IConfiguration configuration)
    {
        var login = LoginRateLimitOptionsValidator.GetValidatedOptions(configuration);

        return services.AddRateLimiter(options => options.AddPolicy(PolicyName, httpContext => RateLimitPartition.GetFixedWindowLimiter(
            ClientPartition.Of(httpContext),
            _ => new FixedWindowRateLimiterOptions
            {
                PermitLimit = login.PermitLimit,
                Window = login.Window,
                QueueLimit = 0,
            })));
    }
}
