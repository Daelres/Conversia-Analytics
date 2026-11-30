using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using Conversia.Domain.Interfaces;

namespace Conversia.API.Authorization;

/// <summary>
/// The token's <c>is_owner</c> claim is only what was true at sign-in. A token that says owner is checked against the user's record on every
/// request (a primary-key lookup, the same way permissions are read per request), and the claim is replaced by what the record says: an
/// owner whose ownership was taken away, or whose account is gone, loses the owner's powers on the very next request, in the permission
/// policies and in every owner-only endpoint alike. A token that does not claim ownership costs nothing: it can only be wrong in the safe
/// direction (a new owner signs in again). Runs after authentication, before authorization.
/// </summary>
public sealed class OwnerFlagMiddleware
{
    public const string IsOwnerClaimType = "is_owner";

    private readonly RequestDelegate _next;

    public OwnerFlagMiddleware(RequestDelegate next)
    {
        _next = next;
    }

    public async Task InvokeAsync(HttpContext context, IUserRepository users)
    {
        if (context.User.Identity is ClaimsIdentity { IsAuthenticated: true } identity
            && identity.FindFirst(IsOwnerClaimType) is { Value: "true" } claim
            && Guid.TryParse(identity.FindFirst(JwtRegisteredClaimNames.Sub)?.Value, out var userId))
        {
            // Tenant-scoped lookup (the query filter reads the tenant_id claim): a user of another company is as good as no user.
            var user = await users.GetByIdAsync(userId, context.RequestAborted);
            if (user is not { IsOwner: true })
            {
                identity.RemoveClaim(claim);
                identity.AddClaim(new Claim(IsOwnerClaimType, "false"));
            }
        }

        await _next(context);
    }
}
