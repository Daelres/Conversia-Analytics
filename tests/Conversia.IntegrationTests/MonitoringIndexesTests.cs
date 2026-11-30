using System.Net;
using static Conversia.IntegrationTests.TestHelpers;

namespace Conversia.IntegrationTests;

/// <summary>
/// The counts the administrator's monitoring and the messages summary run on every load have an index to serve them, so neither scans every
/// message or every webhook delivery: the failed media of the last 24 hours (platform-wide and for one company) and the last delivery per line.
/// The plans are asked with sequential scans discouraged (<see cref="InboxHost.CommandRecorder.ExplainAsync"/>): they prove an index can serve
/// the query on a large table, not what the test's small tables get.
/// </summary>
[Collection(nameof(IntegrationTestCollection))]
public class MonitoringIndexesTests(CustomWebApplicationFactory factory)
{
    private readonly HttpClient _client = factory.CreateClient();

    private InboxHost Host => InboxHost.Of(factory);

    [Fact]
    public async Task TheFailedMediaCount_UsesTheFailedMediaIndex_ForThePlatformAndForOneCompany()
    {
        using var admin = await StartAdminAsync(factory, _client);
        using var f = await StartChannelAsync(factory, _client);
        using var client = Host.ClientWith(admin.Token);

        Host.Recorder.Clear();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/admin/monitoring")).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync($"/api/admin/tenants/{f.TenantId}/monitoring")).StatusCode);

        var plans = await Host.Recorder.ExplainAsync(
            factory.Services, t => t.Contains("FROM \"Messages\"", StringComparison.Ordinal) && t.Contains("'Failed'", StringComparison.Ordinal));
        var all = string.Join("\n---\n", plans);
        Assert.Equal(2, plans.Count); // the platform's count and the company's count
        Assert.All(plans, p => Assert.True(p.Contains("IX_Messages_MediaFailed", StringComparison.Ordinal), p));
        Assert.DoesNotContain("Seq Scan on \"Messages\"", all);
    }

    [Fact]
    public async Task TheLastDeliveryPerLine_UsesTheChannelDeliveriesIndex()
    {
        using var f = await StartChannelAsync(factory, _client);
        using var client = Host.ClientWith(f.Tenant.Owner.Token);

        Host.Recorder.Clear();
        Assert.Equal(HttpStatusCode.OK, (await client.GetAsync("/api/messages/summary")).StatusCode);

        var plans = await Host.Recorder.ExplainAsync(
            factory.Services, t => t.Contains("\"WhatsAppChannels\"", StringComparison.Ordinal) && t.Contains("\"WebhookEvents\"", StringComparison.Ordinal));
        var plan = Assert.Single(plans);
        Assert.True(plan.Contains("IX_WebhookEvents_ChannelId_TenantId_ReceivedAt", StringComparison.Ordinal), plan);
        Assert.DoesNotContain("Seq Scan on \"WebhookEvents\"", plan);
    }
}
