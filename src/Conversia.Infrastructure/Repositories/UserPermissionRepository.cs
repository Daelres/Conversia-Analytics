using Conversia.Domain.Entities;
using Conversia.Domain.Enums;
using Conversia.Domain.Interfaces;
using Conversia.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Conversia.Infrastructure.Repositories;

public class UserPermissionRepository : IUserPermissionRepository
{
    private readonly ApplicationDbContext _dbContext;

    public UserPermissionRepository(ApplicationDbContext dbContext)
    {
        _dbContext = dbContext;
    }

    // Tenant scoping is enforced by ApplicationDbContext's own global query
    // filter on UserPermissions — no explicit tenant check needed here.
    public Task<bool> HasPermissionAsync(Guid userId, Permission permission, CancellationToken cancellationToken = default)
        => _dbContext.UserPermissions.AnyAsync(up => up.UserId == userId && up.Permission == permission, cancellationToken);

    public async Task<IReadOnlyList<Permission>> ListByUserAsync(Guid userId, CancellationToken cancellationToken = default)
        => await _dbContext.UserPermissions
            .Where(up => up.UserId == userId)
            .Select(up => up.Permission)
            .ToListAsync(cancellationToken);

    public async Task<IReadOnlyDictionary<Guid, IReadOnlyList<Permission>>> ListByUsersAsync(
        IReadOnlyCollection<Guid> userIds, CancellationToken cancellationToken = default)
    {
        if (userIds.Count == 0)
        {
            return new Dictionary<Guid, IReadOnlyList<Permission>>();
        }

        var rows = await _dbContext.UserPermissions
            .Where(up => userIds.Contains(up.UserId))
            .Select(up => new { up.UserId, up.Permission })
            .ToListAsync(cancellationToken);

        return rows
            .GroupBy(r => r.UserId)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Permission>)[.. g.Select(r => r.Permission)]);
    }

    // One statement that never raises the unique violation: inside a caller's transaction (the platform administrator's grant and its audit
    // row) a raised violation would abort the whole transaction. The audit columns are written as SaveChanges would write them.
    public async Task<bool> AssignAsync(UserPermission userPermission, CancellationToken cancellationToken = default)
    {
        var createdAt = DatabaseTime.Truncate(DateTime.UtcNow);
        var affected = await _dbContext.Database.ExecuteSqlAsync(
            $"""
            INSERT INTO "UserPermissions" ("Id", "UserId", "Permission", "CreatedAt", "CreatedBy")
            VALUES ({userPermission.Id}, {userPermission.UserId}, {(int)userPermission.Permission}, {createdAt}, {_dbContext.GetCurrentUserId()})
            ON CONFLICT ("UserId", "Permission") DO NOTHING
            """,
            cancellationToken);
        return affected == 1;
    }

    // Single set-based DELETE; bypasses the change tracker, so no entity is
    // loaded. The UserPermissions query filter still applies as a subquery.
    public async Task<bool> RemoveAsync(Guid userId, Permission permission, CancellationToken cancellationToken = default)
    {
        var deleted = await _dbContext.UserPermissions
            .Where(up => up.UserId == userId && up.Permission == permission)
            .ExecuteDeleteAsync(cancellationToken);
        return deleted > 0;
    }
}
