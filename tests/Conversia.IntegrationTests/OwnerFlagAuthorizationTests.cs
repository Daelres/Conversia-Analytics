using System.Net;
using Conversia.Domain.Enums;
using Conversia.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Conversia.IntegrationTests.TestHelpers;

namespace Conversia.IntegrationTests;

/// <summary>
/// The owner flag is read from the user's record on every request, not trusted from the token: an owner whose ownership is taken away loses
/// the owner's powers on the next request with the same token (docs/USERS_TENANTS_PERMISSIONS.md, "Authorization").
/// </summary>
[Collection(nameof(IntegrationTestCollection))]
public class OwnerFlagAuthorizationTests
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public OwnerFlagAuthorizationTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private async Task SetOwnerAsync(Guid userId, bool isOwner)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.ExecuteSqlInterpolatedAsync($"UPDATE \"Users\" SET \"IsOwner\" = {isOwner} WHERE \"Id\" = {userId}");
    }

    [Fact]
    public async Task AnOwnerTokenStillWorks_WhileTheRecordSaysOwner()
    {
        var owner = await RegisterTenantSessionAsync(_client, "owner-flag");

        Assert.Equal(HttpStatusCode.OK, await ProbeUsersViewAsync(_factory, owner.OwnerToken));
    }

    [Fact]
    public async Task AnOwnerWhoseOwnershipIsTakenAway_LosesTheOwnersPowers_WithTheSameToken()
    {
        var owner = await RegisterTenantSessionAsync(_client, "owner-flag");
        var member = await SeedMemberAsync(_factory, _client, owner.TenantId);

        await SetOwnerAsync(owner.OwnerId, isOwner: false);

        // A permission policy: the old token's is_owner=true no longer bypasses it.
        Assert.Equal(HttpStatusCode.Forbidden, await ProbeUsersViewAsync(_factory, owner.OwnerToken));

        // The owner's grant power is gone too.
        using var client = AuthorizedClient(_factory, owner.OwnerToken);
        var grant = await client.PostAsync($"/api/users/{member.UserId}/permissions",
            System.Net.Http.Json.JsonContent.Create(new { permission = (int)Permission.UsersView }));
        Assert.Equal(HttpStatusCode.Forbidden, grant.StatusCode);
        Assert.Empty(await PersistedPermissionsAsync(_factory, member.UserId));
    }
}
