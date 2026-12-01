using Conversia.Domain.Entities;
using Conversia.Domain.Enums;

namespace Conversia.Domain.Interfaces;

public interface IUserPermissionRepository
{
    Task<bool> HasPermissionAsync(Guid userId, Permission permission, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<Permission>> ListByUserAsync(Guid userId, CancellationToken cancellationToken = default);

    Task<IReadOnlyDictionary<Guid, IReadOnlyList<Permission>>> ListByUsersAsync(
        IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken = default);

    Task<bool> AssignAsync(UserPermission userPermission, CancellationToken cancellationToken = default);

    /// <summary>Removes the permission from the user; returns true when a row was removed, false when the user did not hold it.</summary>
    Task<bool> RemoveAsync(Guid userId, Permission permission, CancellationToken cancellationToken = default);
}
