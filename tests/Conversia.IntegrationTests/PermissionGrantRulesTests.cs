using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Conversia.Domain.Enums;
using static Conversia.IntegrationTests.TestHelpers;

namespace Conversia.IntegrationTests;

/// <summary>
/// Who may grant or revoke what, through the real endpoints (docs/USERS_TENANTS_PERMISSIONS.md, "Who may grant what"): the owner any
/// permission for any other user; anyone else with <c>UsersManage</c> only the permissions they hold; nobody grants to themselves.
/// </summary>
[Collection(nameof(IntegrationTestCollection))]
public class PermissionGrantRulesTests
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public PermissionGrantRulesTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private static Task<HttpResponseMessage> Grant(HttpClient caller, Guid userId, Permission permission)
        => caller.PostAsJsonAsync($"/api/users/{userId}/permissions", new { permission = (int)permission });

    private static async Task AssertForbiddenWithCodeAsync(HttpResponseMessage response, string code)
    {
        Assert.Equal(HttpStatusCode.Forbidden, response.StatusCode);
        var problem = await ReadProblemJsonAsync(response);
        Assert.Equal(403, problem.Status);
        Assert.False(string.IsNullOrWhiteSpace(problem.Title));
        Assert.False(string.IsNullOrWhiteSpace(problem.Detail));
        using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync());
        Assert.Equal(code, body.RootElement.GetProperty("code").GetString());
    }

    private async Task<(TenantSession Owner, HttpClient OwnerClient, MemberSession Manager, HttpClient ManagerClient, MemberSession Member)> ArrangeAsync(
        params Permission[] managerHolds)
    {
        var owner = await RegisterTenantSessionAsync(_client, "grant-rules");
        var ownerClient = AuthorizedClient(_factory, owner.OwnerToken);
        var manager = await SeedMemberAsync(_factory, _client, owner.TenantId, "manager");
        foreach (var permission in managerHolds)
        {
            await GrantAsync(ownerClient, manager.UserId, permission);
        }

        var member = await SeedMemberAsync(_factory, _client, owner.TenantId, "member");
        return (owner, ownerClient, manager, AuthorizedClient(_factory, manager.Token), member);
    }

    [Fact]
    public async Task TheOwner_GrantsAPermissionNobodyElseHolds_ToAnotherUser_AndRevokesIt()
    {
        var (_, ownerClient, _, _, member) = await ArrangeAsync();

        Assert.Equal(HttpStatusCode.NoContent, (await Grant(ownerClient, member.UserId, Permission.BillingManage)).StatusCode);
        Assert.Contains(Permission.BillingManage, await PersistedPermissionsAsync(_factory, member.UserId));

        Assert.Equal(HttpStatusCode.NoContent, (await RevokeAsync(ownerClient, member.UserId, Permission.BillingManage)).StatusCode);
        Assert.DoesNotContain(Permission.BillingManage, await PersistedPermissionsAsync(_factory, member.UserId));
    }

    [Fact]
    public async Task AUserWithUsersManage_CannotGrantAPermissionTheyDoNotHold_AndNothingIsStored()
    {
        var (_, _, _, managerClient, member) = await ArrangeAsync(Permission.UsersManage);

        await AssertForbiddenWithCodeAsync(await Grant(managerClient, member.UserId, Permission.BillingManage), "permission_not_held");

        Assert.Empty(await PersistedPermissionsAsync(_factory, member.UserId));
    }

    [Fact]
    public async Task AUserWithUsersManage_CannotGrantThemselvesAPermission()
    {
        var (_, _, manager, managerClient, _) = await ArrangeAsync(Permission.UsersManage);

        await AssertForbiddenWithCodeAsync(await Grant(managerClient, manager.UserId, Permission.BillingManage), "permission_self_grant");

        Assert.Equal(new[] { Permission.UsersManage }, await PersistedPermissionsAsync(_factory, manager.UserId));
    }

    [Fact]
    public async Task TheOwner_CannotGrantThemselvesAPermission()
    {
        var (owner, ownerClient, _, _, _) = await ArrangeAsync();

        await AssertForbiddenWithCodeAsync(await Grant(ownerClient, owner.OwnerId, Permission.UsersView), "permission_self_grant");

        Assert.Empty(await PersistedPermissionsAsync(_factory, owner.OwnerId));
    }

    [Fact]
    public async Task AUserWithUsersManage_GrantsAndRevokesAPermissionTheyHold_ForAnotherUser()
    {
        var (_, _, _, managerClient, member) = await ArrangeAsync(Permission.UsersManage, Permission.UsersView);

        Assert.Equal(HttpStatusCode.NoContent, (await Grant(managerClient, member.UserId, Permission.UsersView)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, await ProbeUsersViewAsync(_factory, member.Token));

        Assert.Equal(HttpStatusCode.NoContent, (await RevokeAsync(managerClient, member.UserId, Permission.UsersView)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, await ProbeUsersViewAsync(_factory, member.Token));
    }

    [Fact]
    public async Task AUserWithUsersManage_CannotRevokeAPermissionTheyDoNotHold()
    {
        var (_, ownerClient, _, managerClient, member) = await ArrangeAsync(Permission.UsersManage);
        await GrantAsync(ownerClient, member.UserId, Permission.BillingManage);

        await AssertForbiddenWithCodeAsync(await RevokeAsync(managerClient, member.UserId, Permission.BillingManage), "permission_not_held");

        Assert.Contains(Permission.BillingManage, await PersistedPermissionsAsync(_factory, member.UserId));
    }

    [Fact]
    public async Task ACrossTenantTarget_IsStill404_NotTheNewForbidden()
    {
        var (_, _, _, managerClient, _) = await ArrangeAsync(Permission.UsersManage);
        var other = await RegisterTenantSessionAsync(_client, "grant-rules-other");

        Assert.Equal(HttpStatusCode.NotFound, (await Grant(managerClient, other.OwnerId, Permission.BillingManage)).StatusCode);
    }
}
