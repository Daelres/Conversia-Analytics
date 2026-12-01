using System.Net;
using System.Net.Http.Json;
using Conversia.Application.DTOs;
using Conversia.Application.DTOs.Admin;
using Conversia.Domain.Enums;
using static Conversia.IntegrationTests.TestHelpers;

namespace Conversia.IntegrationTests;

/// <summary>
/// The platform administrator manages any company user's permissions (S7, docs/PLATFORM_ADMIN.md, "Users and permissions"): any permission
/// to any user of any company whatever it holds, each change audited; a user of another company is a 404; a company token is refused.
/// </summary>
[Collection(nameof(IntegrationTestCollection))]
public class PlatformAdminUserPermissionsTests
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public PlatformAdminUserPermissionsTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private static string UsersUrl(Guid tenantId) => $"{AdminTenantsUrl}/{tenantId}/users";

    private static string PermissionUrl(Guid tenantId, Guid userId, object permission) => $"{UsersUrl(tenantId)}/{userId}/permissions/{permission}";

    [Fact]
    public async Task TheAdmin_ListsACompanysUsers_WithTheirPermissionsAndOwnerFlag()
    {
        using var admin = await StartAdminAsync(_factory, _client);
        using var tenant = await StartTenantAsync(_factory, _client, "admin-users");
        using var member = await tenant.AddMemberAsync("member", Permission.MetricsView);

        var users = await admin.Client.GetFromJsonAsync<List<TenantUserResponse>>(UsersUrl(tenant.TenantId));

        Assert.Equal(2, users!.Count);
        var owner = Assert.Single(users, u => u.UserId == tenant.Session.OwnerId);
        Assert.True(owner.IsOwner);
        Assert.Equal(tenant.Session.OwnerEmail, owner.Email);
        var row = Assert.Single(users, u => u.UserId == member.UserId);
        Assert.False(row.IsOwner);
        Assert.Equal(["MetricsView"], row.Permissions);
    }

    [Fact]
    public async Task TheAdmin_GrantsAPermissionNobodyInTheCompanyHolds_AndRevokesIt_EachChangeAudited_RepeatsWriteNothing()
    {
        using var admin = await StartAdminAsync(_factory, _client);
        using var tenant = await StartTenantAsync(_factory, _client, "admin-grant");
        using var member = await tenant.AddMemberAsync("member");

        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.PutAsync(PermissionUrl(tenant.TenantId, member.UserId, "BillingManage"), null)).StatusCode);
        Assert.Contains(Permission.BillingManage, await PersistedPermissionsAsync(_factory, member.UserId));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.PutAsync(PermissionUrl(tenant.TenantId, member.UserId, "BillingManage"), null)).StatusCode); // held: no change

        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.DeleteAsync(PermissionUrl(tenant.TenantId, member.UserId, "BillingManage"))).StatusCode);
        Assert.DoesNotContain(Permission.BillingManage, await PersistedPermissionsAsync(_factory, member.UserId));
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.DeleteAsync(PermissionUrl(tenant.TenantId, member.UserId, "BillingManage"))).StatusCode); // missing: no change

        // The owner holds no row either; the administrator can give one to the owner too (by number as well as by name).
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.PutAsync(PermissionUrl(tenant.TenantId, tenant.Session.OwnerId, (int)Permission.ReportsManage), null)).StatusCode);

        var audit = await admin.Client.GetFromJsonAsync<PagedResponse<AuditEntryResponse>>($"/api/admin/audit?tenantId={tenant.TenantId}");
        var entries = audit!.Items.Where(e => e.Action.StartsWith("user.permission_", StringComparison.Ordinal)).OrderBy(e => e.OccurredAt).ToList();
        Assert.Equal(["user.permission_granted", "user.permission_revoked", "user.permission_granted"], entries.Select(e => e.Action));
        Assert.All(entries, e => Assert.Equal((admin.AdminId, admin.Email, tenant.TenantId), (e.AdminId, e.AdminEmail, e.TenantId)));
        Assert.Equal(member.UserId, entries[0].Details.GetProperty("userId").GetGuid());
        Assert.Equal("BillingManage", entries[0].Details.GetProperty("permission").GetString());
        Assert.Equal(tenant.Session.OwnerId, entries[2].Details.GetProperty("userId").GetGuid());
        Assert.Equal("ReportsManage", entries[2].Details.GetProperty("permission").GetString());
    }

    [Fact]
    public async Task AUserOfAnotherCompany_OrAnUnknownCompany_IsNotFound_AndNothingChanges()
    {
        using var admin = await StartAdminAsync(_factory, _client);
        using var tenant = await StartTenantAsync(_factory, _client, "admin-a");
        using var other = await StartTenantAsync(_factory, _client, "admin-b");
        using var foreign = await other.AddMemberAsync("foreign");

        var grant = await admin.Client.PutAsync(PermissionUrl(tenant.TenantId, foreign.UserId, "UsersManage"), null);
        var revoke = await admin.Client.DeleteAsync(PermissionUrl(tenant.TenantId, foreign.UserId, "UsersManage"));
        var unknownUser = await admin.Client.PutAsync(PermissionUrl(tenant.TenantId, Guid.NewGuid(), "UsersManage"), null);
        var unknownCompany = await admin.Client.GetAsync(UsersUrl(Guid.NewGuid()));

        Assert.Equal(
            [HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.NotFound, HttpStatusCode.NotFound],
            new[] { grant.StatusCode, revoke.StatusCode, unknownUser.StatusCode, unknownCompany.StatusCode });
        Assert.Empty(await PersistedPermissionsAsync(_factory, foreign.UserId));
        var audit = await admin.Client.GetFromJsonAsync<PagedResponse<AuditEntryResponse>>($"/api/admin/audit?tenantId={tenant.TenantId}");
        Assert.DoesNotContain(audit!.Items, e => e.Action.StartsWith("user.permission_", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("NotAPermission")]
    [InlineData("3")]
    [InlineData("1,2")]
    public async Task AnUnknownPermission_IsA400(string permission)
    {
        using var admin = await StartAdminAsync(_factory, _client);
        using var tenant = await StartTenantAsync(_factory, _client, "admin-bad");
        using var member = await tenant.AddMemberAsync("member");

        await AssertValidationErrorUnderAsync(await admin.Client.PutAsync(PermissionUrl(tenant.TenantId, member.UserId, permission), null), "permission");
        await AssertValidationErrorUnderAsync(await admin.Client.DeleteAsync(PermissionUrl(tenant.TenantId, member.UserId, permission)), "permission");
        Assert.Empty(await PersistedPermissionsAsync(_factory, member.UserId));
    }

    [Fact]
    public async Task ACompanyToken_OwnerOrManager_IsRefusedOnTheseRoutes_EvenForItsOwnCompany()
    {
        using var tenant = await StartTenantAsync(_factory, _client, "admin-own");
        using var manager = await tenant.AddMemberAsync("manager", Permission.UsersManage, Permission.UsersView);
        using var member = await tenant.AddMemberAsync("member");

        foreach (var caller in new[] { tenant.Owner.Client, manager.Client, _client })
        {
            Assert.Equal(HttpStatusCode.Unauthorized, (await caller.GetAsync(UsersUrl(tenant.TenantId))).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await caller.PutAsync(PermissionUrl(tenant.TenantId, member.UserId, "BillingManage"), null)).StatusCode);
            Assert.Equal(HttpStatusCode.Unauthorized, (await caller.DeleteAsync(PermissionUrl(tenant.TenantId, manager.UserId, "UsersManage"))).StatusCode);
        }

        Assert.Empty(await PersistedPermissionsAsync(_factory, member.UserId));
        Assert.Contains(Permission.UsersManage, await PersistedPermissionsAsync(_factory, manager.UserId));
    }

    [Fact]
    public async Task TheTenantRulesStillHold_OnTheTenantRoutes_AfterAnAdminGrant()
    {
        using var admin = await StartAdminAsync(_factory, _client);
        using var tenant = await StartTenantAsync(_factory, _client, "admin-rules");
        using var manager = await tenant.AddMemberAsync("manager", Permission.UsersManage);
        using var member = await tenant.AddMemberAsync("member");
        Assert.Equal(HttpStatusCode.NoContent, (await admin.Client.PutAsync(PermissionUrl(tenant.TenantId, manager.UserId, "MetricsView"), null)).StatusCode);

        // The manager may now pass on what the administrator gave, but still nothing they lack, and never to themselves.
        var held = await manager.Client.PostAsJsonAsync($"/api/users/{member.UserId}/permissions", new { permission = (int)Permission.MetricsView });
        var notHeld = await manager.Client.PostAsJsonAsync($"/api/users/{member.UserId}/permissions", new { permission = (int)Permission.BillingManage });
        var self = await manager.Client.PostAsJsonAsync($"/api/users/{manager.UserId}/permissions", new { permission = (int)Permission.MetricsView });

        Assert.Equal(
            [HttpStatusCode.NoContent, HttpStatusCode.Forbidden, HttpStatusCode.Forbidden],
            new[] { held.StatusCode, notHeld.StatusCode, self.StatusCode });
        Assert.Equal([Permission.MetricsView], await PersistedPermissionsAsync(_factory, member.UserId));
    }
}
