using Conversia.Application.DTOs.Admin;
using Conversia.Application.DTOs.Users;
using Conversia.Application.Exceptions;
using Conversia.Application.Interfaces;
using Conversia.Domain.Entities;
using Conversia.Domain.Enums;
using Conversia.Domain.Exceptions;
using Conversia.Domain.Interfaces;

namespace Conversia.Application.Services;

public class PermissionService : IPermissionService
{
    private readonly IUserRepository _userRepository;
    private readonly IUserPermissionRepository _userPermissionRepository;
    private readonly ITenantRepository _tenantRepository;
    private readonly ITenantContext? _tenantContext;

    /// <param name="tenantContext">Scopes the queries to the company the platform administrator names; only the administrator entry points need it.</param>
    public PermissionService(
        IUserRepository userRepository, IUserPermissionRepository userPermissionRepository, ITenantRepository tenantRepository, ITenantContext? tenantContext = null)
    {
        _tenantRepository = tenantRepository;
        _tenantContext = tenantContext;
        _userRepository = userRepository;
        _userPermissionRepository = userPermissionRepository;
    }

    public async Task<UserProfileResponse> GetMyProfileAsync(Guid userId, CancellationToken cancellationToken = default)
    {
        var user = await _userRepository.GetByIdAsync(userId, cancellationToken)
            ?? throw new UserNotFoundException();

        var permissions = await _userPermissionRepository.ListByUserAsync(userId, cancellationToken);

        return new UserProfileResponse
        {
            UserId = user.Id,
            TenantId = user.TenantId,
            IsOwner = user.IsOwner,
            Permissions = permissions,
            TenantSandboxMode = await _tenantRepository.GetSandboxModeAsync(user.TenantId, cancellationToken) ?? false,
            TenantReadReceipts = await _tenantRepository.GetReadReceiptsEnabledAsync(user.TenantId, cancellationToken),
        };
    }

    public async Task<IReadOnlyList<UserSummaryResponse>> ListUsersInTenantAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        var users = await _userRepository.ListByTenantAsync(tenantId, cancellationToken);

        return users
            .Select(UserSummaryResponse.From)
            .ToList();
    }

    public async Task AssignPermissionAsync(
        Guid callerTenantId, Guid callerUserId, Guid targetUserId, Permission permission, CancellationToken cancellationToken = default)
    {
        await EnsureTargetInTenantAsync(callerTenantId, targetUserId, cancellationToken);
        if (targetUserId == callerUserId)
        {
            throw PermissionChangeForbiddenException.SelfGrant();
        }

        await EnsureCallerMayChangeAsync(callerUserId, permission, cancellationToken);

        var userPermission = UserPermission.Create(targetUserId, permission);
        await _userPermissionRepository.AssignAsync(userPermission, cancellationToken);
    }

    public async Task RevokePermissionAsync(
        Guid callerTenantId, Guid callerUserId, Guid targetUserId, Permission permission, CancellationToken cancellationToken = default)
    {
        await EnsureTargetInTenantAsync(callerTenantId, targetUserId, cancellationToken);
        await EnsureCallerMayChangeAsync(callerUserId, permission, cancellationToken);
        await _userPermissionRepository.RemoveAsync(targetUserId, permission, cancellationToken);
    }

    public async Task<IReadOnlyList<TenantUserResponse>> ListUsersForPlatformAdminAsync(Guid tenantId, CancellationToken cancellationToken = default)
    {
        ScopeTo(tenantId);
        var users = await _userRepository.ListByTenantAsync(tenantId, cancellationToken);
        var userIds = users.Select(u => u.Id).ToList();
        var permissionsByUser = await _userPermissionRepository.ListByUsersAsync(userIds, cancellationToken);
        var result = new List<TenantUserResponse>(users.Count);
        foreach (var user in users.OrderByDescending(u => u.IsOwner).ThenBy(u => u.Email, StringComparer.OrdinalIgnoreCase))
        {
            var permissions = permissionsByUser.TryGetValue(user.Id, out var list) ? list : [];
            result.Add(new TenantUserResponse
            {
                UserId = user.Id,
                Email = user.Email,
                IsOwner = user.IsOwner,
                Permissions = permissions.Order().Select(p => p.ToString()).ToList(),
            });
        }

        return result;
    }

    // The platform administrator is not a user of the company: the holder and self rules do not apply to it (docs/USERS_TENANTS_PERMISSIONS.md,
    // "Who may grant what"), the tenant boundary does. The same repository writes as the company's own grants.
    public async Task<bool> GrantAsPlatformAdminAsync(Guid tenantId, Guid targetUserId, Permission permission, CancellationToken cancellationToken = default)
    {
        ScopeTo(tenantId);
        await EnsureTargetInTenantAsync(tenantId, targetUserId, cancellationToken);
        if (await _userPermissionRepository.HasPermissionAsync(targetUserId, permission, cancellationToken))
        {
            return false;
        }

        return await _userPermissionRepository.AssignAsync(UserPermission.Create(targetUserId, permission), cancellationToken);
    }

    public async Task<bool> RevokeAsPlatformAdminAsync(Guid tenantId, Guid targetUserId, Permission permission, CancellationToken cancellationToken = default)
    {
        ScopeTo(tenantId);
        await EnsureTargetInTenantAsync(tenantId, targetUserId, cancellationToken);
        if (!await _userPermissionRepository.HasPermissionAsync(targetUserId, permission, cancellationToken))
        {
            return false;
        }

        return await _userPermissionRepository.RemoveAsync(targetUserId, permission, cancellationToken);
    }

    // An administrator request carries no company claim, so every company query of its scope would see nothing: name the company explicitly.
    private void ScopeTo(Guid tenantId)
        => (_tenantContext ?? throw new InvalidOperationException("The platform administrator entry points need the tenant context.")).SetTenant(tenantId);

    // The owner may grant or revoke any permission; anyone else only one they hold themselves (docs/USERS_TENANTS_PERMISSIONS.md,
    // "Who may grant what"). Both read from the database, never from the token, so a change of either takes effect at once.
    private async Task EnsureCallerMayChangeAsync(Guid callerUserId, Permission permission, CancellationToken cancellationToken)
    {
        var caller = await _userRepository.GetByIdAsync(callerUserId, cancellationToken);
        if (caller is { IsOwner: true })
        {
            return;
        }

        if (caller is null || !await _userPermissionRepository.HasPermissionAsync(callerUserId, permission, cancellationToken))
        {
            throw PermissionChangeForbiddenException.NotHeld();
        }
    }

    // A target that does not exist and a target that belongs to another
    // tenant must be indistinguishable to the caller — both throw the
    // same UserNotFoundException, mapped to 404, never 403 — see
    // docs/USERS_TENANTS_PERMISSIONS.md's anti-enumeration contract.
    private async Task EnsureTargetInTenantAsync(Guid callerTenantId, Guid targetUserId, CancellationToken cancellationToken)
    {
        var targetUser = await _userRepository.GetByIdAsync(targetUserId, cancellationToken);

        if (targetUser is null || targetUser.TenantId != callerTenantId)
        {
            throw new UserNotFoundException();
        }
    }
}
