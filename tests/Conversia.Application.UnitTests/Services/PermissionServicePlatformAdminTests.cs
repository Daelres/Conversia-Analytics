using Conversia.Application.Exceptions;
using Conversia.Application.Interfaces;
using Conversia.Application.Services;
using Conversia.Domain.Entities;
using Conversia.Domain.Enums;
using Conversia.Domain.Interfaces;
using Moq;

namespace Conversia.Application.UnitTests.Services;

/// <summary>
/// The platform administrator's entry points (S7): any permission for any user of the named company, whatever the administrator holds
/// (it holds none); the target must still belong to that company, and the change says whether it changed anything.
/// </summary>
public class PermissionServicePlatformAdminTests
{
    private readonly Mock<IUserRepository> _users = new();
    private readonly Mock<IUserPermissionRepository> _permissions = new();
    private readonly Mock<ITenantContext> _tenantContext = new();
    private readonly Guid _tenantId = Guid.NewGuid();

    private PermissionService CreateSut() => new(_users.Object, _permissions.Object, Mock.Of<ITenantRepository>(), _tenantContext.Object);

    private User Stored(Guid tenantId, bool isOwner = false, params Permission[] held)
    {
        var user = User.Create(tenantId, $"{Guid.NewGuid():N}@acme.test", "hash", isOwner);
        _users.Setup(r => r.GetByIdAsync(user.Id, It.IsAny<CancellationToken>())).ReturnsAsync(user);
        _permissions.Setup(r => r.ListByUserAsync(user.Id, It.IsAny<CancellationToken>())).ReturnsAsync(held);
        foreach (var permission in Enum.GetValues<Permission>())
        {
            _permissions.Setup(r => r.HasPermissionAsync(user.Id, permission, It.IsAny<CancellationToken>())).ReturnsAsync(held.Contains(permission));
        }

        return user;
    }

    [Fact]
    public async Task Grant_GivesAPermissionTheTargetLacks_ScopedToTheNamedCompany()
    {
        var member = Stored(_tenantId);
        _permissions.Setup(r => r.AssignAsync(It.IsAny<UserPermission>(), It.IsAny<CancellationToken>())).ReturnsAsync(true);

        var changed = await CreateSut().GrantAsPlatformAdminAsync(_tenantId, member.Id, Permission.BillingManage);

        Assert.True(changed);
        _tenantContext.Verify(c => c.SetTenant(_tenantId), Times.Once);
        _permissions.Verify(r => r.AssignAsync(It.Is<UserPermission>(p => p.UserId == member.Id && p.Permission == Permission.BillingManage), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task Grant_WhenRepositoryReportsNoInsert_ReturnsFalse()
    {
        var member = Stored(_tenantId);
        _permissions.Setup(r => r.AssignAsync(It.IsAny<UserPermission>(), It.IsAny<CancellationToken>())).ReturnsAsync(false);

        var changed = await CreateSut().GrantAsPlatformAdminAsync(_tenantId, member.Id, Permission.BillingManage);

        Assert.False(changed);
    }

    [Fact]
    public async Task Grant_OfAPermissionAlreadyHeld_ChangesNothing()
    {
        var member = Stored(_tenantId, held: Permission.BillingManage);

        var changed = await CreateSut().GrantAsPlatformAdminAsync(_tenantId, member.Id, Permission.BillingManage);

        Assert.False(changed);
        _permissions.Verify(r => r.AssignAsync(It.IsAny<UserPermission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task Revoke_RemovesAHeldPermission_AndAMissingOneChangesNothing()
    {
        var member = Stored(_tenantId, held: Permission.UsersManage);
        _permissions.Setup(r => r.RemoveAsync(member.Id, Permission.UsersManage, It.IsAny<CancellationToken>())).ReturnsAsync(true);

        Assert.True(await CreateSut().RevokeAsPlatformAdminAsync(_tenantId, member.Id, Permission.UsersManage));
        Assert.False(await CreateSut().RevokeAsPlatformAdminAsync(_tenantId, member.Id, Permission.BillingManage));

        _permissions.Verify(r => r.RemoveAsync(member.Id, Permission.UsersManage, It.IsAny<CancellationToken>()), Times.Once);
        _permissions.Verify(r => r.RemoveAsync(member.Id, Permission.BillingManage, It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AUserOfAnotherCompany_IsNotFound_AndNothingChanges()
    {
        var foreign = Stored(Guid.NewGuid());

        await Assert.ThrowsAsync<UserNotFoundException>(() => CreateSut().GrantAsPlatformAdminAsync(_tenantId, foreign.Id, Permission.UsersView));
        await Assert.ThrowsAsync<UserNotFoundException>(() => CreateSut().RevokeAsPlatformAdminAsync(_tenantId, foreign.Id, Permission.UsersView));

        _permissions.Verify(r => r.AssignAsync(It.IsAny<UserPermission>(), It.IsAny<CancellationToken>()), Times.Never);
        _permissions.Verify(r => r.RemoveAsync(It.IsAny<Guid>(), It.IsAny<Permission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ListUsers_ReturnsEachUserWithTheirPermissionsAndOwnerFlag()
    {
        var owner = Stored(_tenantId, isOwner: true);
        var member = Stored(_tenantId, held: [Permission.UsersView, Permission.MetricsView]);
        _users.Setup(r => r.ListByTenantAsync(_tenantId, It.IsAny<CancellationToken>())).ReturnsAsync([owner, member]);
        _permissions.Setup(r => r.ListByUsersAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<Permission>>
            {
                [member.Id] = [Permission.UsersView, Permission.MetricsView],
            });

        var users = await CreateSut().ListUsersForPlatformAdminAsync(_tenantId);

        _tenantContext.Verify(c => c.SetTenant(_tenantId), Times.Once);
        Assert.Collection(
            users,
            u => Assert.Equal((owner.Id, owner.Email, true, 0), (u.UserId, u.Email, u.IsOwner, u.Permissions.Count)),
            u =>
            {
                Assert.Equal((member.Id, false), (u.UserId, u.IsOwner));
                Assert.Equal(["UsersView", "MetricsView"], u.Permissions);
            });
    }

    [Fact]
    public async Task ListUsers_DoesNotCallPerUserMethod()
    {
        var owner = Stored(_tenantId, isOwner: true);
        var member = Stored(_tenantId, held: [Permission.UsersView, Permission.MetricsView]);
        _users.Setup(r => r.ListByTenantAsync(_tenantId, It.IsAny<CancellationToken>())).ReturnsAsync([owner, member]);
        _permissions.Setup(r => r.ListByUsersAsync(It.IsAny<IReadOnlyCollection<Guid>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new Dictionary<Guid, IReadOnlyList<Permission>>
            {
                [member.Id] = [Permission.UsersView, Permission.MetricsView],
            });

        await CreateSut().ListUsersForPlatformAdminAsync(_tenantId);

        _permissions.Verify(r => r.ListByUserAsync(It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }
}
