using Conversia.Application.DTOs.Messages;
using Conversia.Application.Interfaces;
using Conversia.Infrastructure.Messages;
using Conversia.Infrastructure.Persistence;
using Microsoft.Extensions.DependencyInjection;
using static Conversia.IntegrationTests.TestHelpers;

namespace Conversia.IntegrationTests;

/// <summary>
/// The total of the messages feed is counted up to a limit (<see cref="RecentMessagesQuery.MaxCountedMessages"/>), so a page never counts every
/// message of the company: below the limit the total is exact; at the limit it stops there, and the pages beyond it are empty.
/// </summary>
[Collection(nameof(IntegrationTestCollection))]
public class MessageFeedCountLimitTests(CustomWebApplicationFactory factory)
{
    private static readonly DateTime D0 = new(2026, 3, 10, 15, 0, 0, DateTimeKind.Utc);

    private readonly HttpClient _client = factory.CreateClient();

    [Fact]
    public void TheFeedCountsUpToTenThousandMessages_ByDefault()
    {
        Assert.Equal(10_000, RecentMessagesQuery.MaxCountedMessages);
        Assert.Equal(RecentMessagesQuery.MaxCountedMessages, new RecentMessagesFilter(1, 50).CountLimit);
    }

    [Fact]
    public async Task AtTheLimit_TheTotalStopsThere_AndThePagesStillComeNewestFirst()
    {
        using var f = await StartChannelAsync(factory, _client);
        await SeedConversationAsync(factory.Services, f, D0, [In(0, "uno"), In(10, "dos"), In(20, "tres")]);
        using var scope = TenantScope(f.TenantId);
        var queries = new MessageFeedQueries(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());

        var first = await queries.RecentAsync(new RecentMessagesFilter(1, 2, CountLimit: 2));
        var beyond = await queries.RecentAsync(new RecentMessagesFilter(2, 2, CountLimit: 2));

        Assert.Equal(2, first.TotalCount);
        Assert.Equal(["tres", "dos"], first.Items.Select(i => i.Text));
        Assert.Equal((2, 0), (beyond.TotalCount, beyond.Items.Count));
    }

    [Fact]
    public async Task BelowTheLimit_TheTotalIsExact_WithTheFilters()
    {
        using var f = await StartChannelAsync(factory, _client);
        await SeedConversationAsync(factory.Services, f, D0, [In(0, "uno"), Out(10, "dos"), In(20, "tres")]);
        using var scope = TenantScope(f.TenantId);
        var queries = new MessageFeedQueries(scope.ServiceProvider.GetRequiredService<ApplicationDbContext>());

        var all = await queries.RecentAsync(new RecentMessagesFilter(1, 50, CountLimit: 5));
        var inbound = await queries.RecentAsync(new RecentMessagesFilter(1, 50, Direction: Domain.Enums.MessageDirection.Inbound, CountLimit: 5));

        Assert.Equal(3, all.TotalCount);
        Assert.Equal(2, inbound.TotalCount);
        Assert.Equal(["tres", "uno"], inbound.Items.Select(i => i.Text));
    }

    private IServiceScope TenantScope(Guid tenantId)
    {
        var scope = factory.Services.CreateScope();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(tenantId);
        return scope;
    }
}
