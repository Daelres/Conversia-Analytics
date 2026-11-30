using Conversia.Application.Interfaces;
using Conversia.Domain.Entities;
using Conversia.Domain.Enums;
using Conversia.Domain.Interfaces;
using Conversia.Infrastructure.Persistence;
using System.Net.Http.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Conversia.IntegrationTests.TestHelpers;

namespace Conversia.IntegrationTests;

[Collection(nameof(IntegrationTestCollection))]
public class UserPermissionRepositoryTests
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public UserPermissionRepositoryTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    [Fact]
    public async Task AssignAsync_OfAnAlreadyHeldPermission_InsideAnExplicitTransaction_LeavesTransactionUsable()
    {
        var owner = await RegisterTenantSessionAsync(_client);
        var member = await SeedMemberAsync(_factory, _client, owner.TenantId);

        using (var seedScope = _factory.Services.CreateScope())
        {
            seedScope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(owner.TenantId);
            await seedScope.ServiceProvider.GetRequiredService<IUserPermissionRepository>()
                .AssignAsync(UserPermission.Create(member.UserId, Permission.BillingManage));
        }

        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(owner.TenantId);
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var repo = scope.ServiceProvider.GetRequiredService<IUserPermissionRepository>();

        await using var tx = await db.Database.BeginTransactionAsync();
        Assert.False(await repo.AssignAsync(UserPermission.Create(member.UserId, Permission.BillingManage)));
        Assert.True(await repo.AssignAsync(UserPermission.Create(member.UserId, Permission.MetricsView)));
        await tx.CommitAsync();

        var held = await PersistedPermissionsAsync(_factory, member.UserId);
        Assert.Contains(Permission.BillingManage, held);
        Assert.Contains(Permission.MetricsView, held);
    }

    [Fact]
    public async Task RemoveAsync_ReturnsFalseWhenNotHeld_AndTrueWhenRemoved()
    {
        var owner = await RegisterTenantSessionAsync(_client);
        var member = await SeedMemberAsync(_factory, _client, owner.TenantId);

        using var scope = _factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(owner.TenantId);
        var repo = scope.ServiceProvider.GetRequiredService<IUserPermissionRepository>();

        Assert.False(await repo.RemoveAsync(member.UserId, Permission.BillingManage));

        Assert.True(await repo.AssignAsync(UserPermission.Create(member.UserId, Permission.BillingManage)));
        Assert.True(await repo.RemoveAsync(member.UserId, Permission.BillingManage));
        Assert.False(await repo.RemoveAsync(member.UserId, Permission.BillingManage));
    }

    [Fact]
    public async Task AGrantThroughTheApi_StillRecordsWhoGrantedIt()
    {
        var owner = await RegisterTenantSessionAsync(_client);
        var member = await SeedMemberAsync(_factory, _client, owner.TenantId);
        using var ownerClient = _factory.CreateClient();
        ownerClient.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", owner.OwnerToken);

        using var response = await ownerClient.PostAsJsonAsync($"/api/users/{member.UserId}/permissions", new { permission = (int)Permission.UsersView });

        Assert.True(response.IsSuccessStatusCode, response.StatusCode.ToString());
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var row = await db.UserPermissions.IgnoreQueryFilters().SingleAsync(up => up.UserId == member.UserId && up.Permission == Permission.UsersView);
        Assert.Equal(owner.OwnerId, row.CreatedBy);
    }
}
