using Conversia.Application.Classification.Llm;
using Conversia.Application.DTOs.Admin;
using Conversia.Application.Exceptions;
using Conversia.Application.Interfaces;
using Conversia.Application.Services;
using Conversia.Domain.Entities;
using Conversia.Domain.Enums;
using Conversia.Domain.Interfaces;
using Conversia.Domain.ReadModels;
using Conversia.Tests.Shared;
using Moq;

namespace Conversia.Application.UnitTests.Services;

/// <summary>
/// The administrator grants and revokes a company user's permissions (S7): every change is one audit row (administrator, company, user,
/// permission) committed with it under the company's lock; a change that changes nothing writes nothing.
/// </summary>
public class PlatformAdminUserPermissionsTests
{
    private static readonly DateTime Now = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    private readonly Mock<IPlatformAdminQueries> _queries = new();
    private readonly Mock<ITenantUnitOfWork> _unitOfWork = new();
    private readonly Mock<ITenantChange> _change = new();
    private readonly Mock<IPermissionService> _permissions = new();
    private readonly List<PlatformAuditLog> _audit = [];
    private readonly Tenant _tenant = Tenant.Create("Acme");
    private readonly Guid _admin = Guid.NewGuid();
    private readonly Guid _user = Guid.NewGuid();

    public PlatformAdminUserPermissionsTests()
    {
        _change.SetupGet(c => c.Tenant).Returns(_tenant);
        _change.Setup(c => c.Record(It.IsAny<PlatformAuditLog>())).Callback<PlatformAuditLog>(_audit.Add);
        _unitOfWork.Setup(u => u.BeginAsync(_tenant.Id, It.IsAny<CancellationToken>())).ReturnsAsync(_change.Object);
    }

    private PlatformAdminService CreateSut()
        => new(_queries.Object, _unitOfWork.Object, new FixedTimeProvider(Now), new PlatformLimitDefaults(120, AiQuotaSettings.Default, 1200), permissions: _permissions.Object);

    [Theory]
    [InlineData(true, PlatformAuditLog.Actions.UserPermissionGranted)]
    [InlineData(false, PlatformAuditLog.Actions.UserPermissionRevoked)]
    public async Task AChange_IsAuditedWithAdminCompanyUserAndPermission_AndCommittedOnce(bool grant, string action)
    {
        SetupChange(grant, changed: true);

        await CreateSut().SetUserPermissionAsync(_admin, _tenant.Id, _user, Permission.BillingManage, grant);

        var entry = Assert.Single(_audit);
        Assert.Equal((_admin, action, (Guid?)_tenant.Id), (entry.AdminId, entry.Action, entry.TenantId));
        Assert.Contains($"\"userId\":\"{_user}\"", entry.Details);
        Assert.Contains("\"permission\":\"BillingManage\"", entry.Details);
        _change.Verify(c => c.CommitAsync(It.IsAny<CancellationToken>()), Times.Once);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AChangeThatChangesNothing_WritesNoAudit_AndCommitsNothing(bool grant)
    {
        SetupChange(grant, changed: false);

        await CreateSut().SetUserPermissionAsync(_admin, _tenant.Id, _user, Permission.BillingManage, grant);

        Assert.Empty(_audit);
        _change.Verify(c => c.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AUserOutsideTheCompany_IsNotFound_AndNothingIsAudited()
    {
        _permissions.Setup(p => p.GrantAsPlatformAdminAsync(_tenant.Id, _user, Permission.UsersView, It.IsAny<CancellationToken>())).ThrowsAsync(new UserNotFoundException());

        await Assert.ThrowsAsync<UserNotFoundException>(() => CreateSut().SetUserPermissionAsync(_admin, _tenant.Id, _user, Permission.UsersView, grant: true));

        Assert.Empty(_audit);
        _change.Verify(c => c.CommitAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AnUnknownCompany_IsNotFound_ForTheListAndForAChange()
    {
        var unknown = Guid.NewGuid();

        await Assert.ThrowsAsync<TenantNotFoundException>(() => CreateSut().ListTenantUsersAsync(unknown));
        await Assert.ThrowsAsync<TenantNotFoundException>(() => CreateSut().SetUserPermissionAsync(_admin, unknown, _user, Permission.UsersView, grant: true));
        _permissions.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task TheList_IsTheCompanysUsersWithTheirPermissions()
    {
        _queries.Setup(q => q.GetTenantAsync(_tenant.Id, It.IsAny<CancellationToken>())).ReturnsAsync(new TenantAdminDetail(
            new TenantAdminSummary(_tenant.Id, _tenant.Name, _tenant.Status, 0, 0, 0, "o@x.test", Now, null, null, null, false), []));
        IReadOnlyList<TenantUserResponse> users = [new() { UserId = _user, Email = "m@x.test", Permissions = ["UsersView"] }];
        _permissions.Setup(p => p.ListUsersForPlatformAdminAsync(_tenant.Id, It.IsAny<CancellationToken>())).ReturnsAsync(users);

        Assert.Same(users, await CreateSut().ListTenantUsersAsync(_tenant.Id));
    }

    private void SetupChange(bool grant, bool changed)
    {
        if (grant)
        {
            _permissions.Setup(p => p.GrantAsPlatformAdminAsync(_tenant.Id, _user, Permission.BillingManage, It.IsAny<CancellationToken>())).ReturnsAsync(changed);
        }
        else
        {
            _permissions.Setup(p => p.RevokeAsPlatformAdminAsync(_tenant.Id, _user, Permission.BillingManage, It.IsAny<CancellationToken>())).ReturnsAsync(changed);
        }
    }
}
