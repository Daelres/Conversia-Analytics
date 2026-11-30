using Conversia.Application.Exceptions;
using Conversia.Application.Services;
using Conversia.Domain.Entities;
using Conversia.Domain.Enums;
using Conversia.Domain.Exceptions;
using Conversia.Domain.Interfaces;
using Moq;

namespace Conversia.Application.UnitTests.Services;

/// <summary>
/// Who may grant or revoke what (S7): the owner any permission for any other user; anyone else only the permissions they hold; nobody grants
/// to themselves.
/// </summary>
public class PermissionServiceGrantRulesTests
{
    private readonly Mock<IUserRepository> _users = new();
    private readonly Mock<IUserPermissionRepository> _permissions = new();
    private readonly Guid _tenantId = Guid.NewGuid();

    private PermissionService CreateSut() => new(_users.Object, _permissions.Object, Mock.Of<ITenantRepository>());

    private User Stored(bool isOwner, params Permission[] held)
    {
        var user = User.Create(_tenantId, $"{Guid.NewGuid():N}@acme.test", "hash", isOwner);
        _users.Setup(r => r.GetByIdAsync(user.Id, It.IsAny<CancellationToken>())).ReturnsAsync(user);
        _permissions.Setup(r => r.ListByUserAsync(user.Id, It.IsAny<CancellationToken>())).ReturnsAsync(held);
        foreach (var permission in Enum.GetValues<Permission>())
        {
            _permissions.Setup(r => r.HasPermissionAsync(user.Id, permission, It.IsAny<CancellationToken>())).ReturnsAsync(held.Contains(permission));
        }

        return user;
    }

    private void VerifyNoChange()
    {
        _permissions.Verify(r => r.AssignAsync(It.IsAny<UserPermission>(), It.IsAny<CancellationToken>()), Times.Never);
        _permissions.Verify(r => r.RemoveAsync(It.IsAny<Guid>(), It.IsAny<Permission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task TheOwner_GrantsAndRevokesAnyPermission_ForAnotherUser()
    {
        var owner = Stored(isOwner: true);
        var member = Stored(isOwner: false);

        await CreateSut().AssignPermissionAsync(_tenantId, owner.Id, member.Id, Permission.BillingManage);
        await CreateSut().RevokePermissionAsync(_tenantId, owner.Id, member.Id, Permission.BillingManage);

        _permissions.Verify(r => r.AssignAsync(It.Is<UserPermission>(p => p.UserId == member.Id && p.Permission == Permission.BillingManage), It.IsAny<CancellationToken>()), Times.Once);
        _permissions.Verify(r => r.RemoveAsync(member.Id, Permission.BillingManage, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ANonOwner_GrantsAndRevokesAPermissionTheyHold()
    {
        var manager = Stored(isOwner: false, Permission.UsersManage, Permission.UsersView);
        var member = Stored(isOwner: false);

        await CreateSut().AssignPermissionAsync(_tenantId, manager.Id, member.Id, Permission.UsersView);
        await CreateSut().RevokePermissionAsync(_tenantId, manager.Id, member.Id, Permission.UsersView);

        _permissions.Verify(r => r.AssignAsync(It.Is<UserPermission>(p => p.UserId == member.Id && p.Permission == Permission.UsersView), It.IsAny<CancellationToken>()), Times.Once);
        _permissions.Verify(r => r.RemoveAsync(member.Id, Permission.UsersView, It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task ANonOwner_CannotGrantOrRevokeAPermissionTheyDoNotHold()
    {
        var manager = Stored(isOwner: false, Permission.UsersManage);
        var member = Stored(isOwner: false, Permission.BillingManage);

        var grant = await Assert.ThrowsAsync<PermissionChangeForbiddenException>(
            () => CreateSut().AssignPermissionAsync(_tenantId, manager.Id, member.Id, Permission.BillingManage));
        var revoke = await Assert.ThrowsAsync<PermissionChangeForbiddenException>(
            () => CreateSut().RevokePermissionAsync(_tenantId, manager.Id, member.Id, Permission.BillingManage));

        Assert.Equal(PermissionChangeForbiddenException.NotHeldCode, grant.Code);
        Assert.Equal(PermissionChangeForbiddenException.NotHeldCode, revoke.Code);
        VerifyNoChange();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Nobody_GrantsAPermissionToThemselves(bool isOwner)
    {
        var caller = Stored(isOwner, Permission.UsersManage);

        var refused = await Assert.ThrowsAsync<PermissionChangeForbiddenException>(
            () => CreateSut().AssignPermissionAsync(_tenantId, caller.Id, caller.Id, Permission.BillingManage));

        Assert.Equal(PermissionChangeForbiddenException.SelfGrantCode, refused.Code);
        VerifyNoChange();
    }

    [Fact]
    public async Task ATargetOutsideTheTenant_IsStillNotFound_BeforeAnyRuleIsLookedAt()
    {
        var manager = Stored(isOwner: false, Permission.UsersManage);
        var foreign = User.Create(Guid.NewGuid(), "foreign@acme.test", "hash", isOwner: false);
        _users.Setup(r => r.GetByIdAsync(foreign.Id, It.IsAny<CancellationToken>())).ReturnsAsync(foreign);

        await Assert.ThrowsAsync<UserNotFoundException>(
            () => CreateSut().AssignPermissionAsync(_tenantId, manager.Id, foreign.Id, Permission.BillingManage));
        VerifyNoChange();
    }
}
