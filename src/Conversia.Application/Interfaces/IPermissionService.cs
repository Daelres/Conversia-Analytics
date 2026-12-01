using Conversia.Application.DTOs.Admin;
using Conversia.Application.DTOs.Users;
using Conversia.Domain.Enums;

namespace Conversia.Application.Interfaces;

public interface IPermissionService
{
    /// <summary>
    /// Returns the caller's own profile plus their currently assigned
    /// permissions. Backs <c>GET /api/users/me</c>.
    /// </summary>
    Task<UserProfileResponse> GetMyProfileAsync(Guid userId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Lists the users belonging to the given tenant only. Backs
    /// <c>GET /api/users</c>.
    /// </summary>
    Task<IReadOnlyList<UserSummaryResponse>> ListUsersInTenantAsync(Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// Assigns a permission to a user. Throws
    /// <see cref="Exceptions.UserNotFoundException"/> if the target user does
    /// not exist or belongs to a different tenant than <paramref name="callerTenantId"/> —
    /// this is a tenant-isolation boundary, not a convenience filter — and then
    /// <see cref="Domain.Exceptions.PermissionChangeForbiddenException"/> when the target is the caller
    /// (nobody grants to themselves) or the caller is not the owner and does not hold <paramref name="permission"/>.
    /// </summary>
    Task AssignPermissionAsync(Guid callerTenantId, Guid callerUserId, Guid targetUserId, Permission permission, CancellationToken cancellationToken = default);

    /// <summary>
    /// Revokes a permission from a user. Idempotent: revoking a permission the
    /// target does not hold succeeds. Throws
    /// <see cref="Exceptions.UserNotFoundException"/> under the same
    /// tenant-isolation rule as <see cref="AssignPermissionAsync"/>, then
    /// <see cref="Domain.Exceptions.PermissionChangeForbiddenException"/> when the caller is not the owner
    /// and does not hold <paramref name="permission"/>.
    /// </summary>
    Task RevokePermissionAsync(Guid callerTenantId, Guid callerUserId, Guid targetUserId, Permission permission, CancellationToken cancellationToken = default);

    /// <summary>
    /// The users of <paramref name="tenantId"/> with their permissions, owner first, for the platform administrator (no company claim in its
    /// token: the scope is set to that company).
    /// </summary>
    Task<IReadOnlyList<TenantUserResponse>> ListUsersForPlatformAdminAsync(Guid tenantId, CancellationToken cancellationToken = default);

    /// <summary>
    /// The platform administrator grants <paramref name="permission"/> to a user of <paramref name="tenantId"/>, whatever anyone holds
    /// (the holder and self rules are the company's, not the administrator's). Throws <see cref="Exceptions.UserNotFoundException"/> when
    /// the user does not exist or belongs to another company. False when the user already held it (nothing changed).
    /// </summary>
    Task<bool> GrantAsPlatformAdminAsync(Guid tenantId, Guid targetUserId, Permission permission, CancellationToken cancellationToken = default);

    /// <summary>The revoke of <see cref="GrantAsPlatformAdminAsync"/>: false when the user did not hold it.</summary>
    Task<bool> RevokeAsPlatformAdminAsync(Guid tenantId, Guid targetUserId, Permission permission, CancellationToken cancellationToken = default);
}
