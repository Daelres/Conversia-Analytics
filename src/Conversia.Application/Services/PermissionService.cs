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

    public PermissionService(IUserRepository userRepository, IUserPermissionRepository userPermissionRepository, ITenantRepository tenantRepository)
    {
        _tenantRepository = tenantRepository;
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
