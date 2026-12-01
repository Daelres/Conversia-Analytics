using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Conversia.API.Configuration;
using Conversia.Domain.Enums;
using Microsoft.Extensions.Configuration;
using Conversia.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Conversia.Tests.Shared;
using static Conversia.IntegrationTests.TestHelpers;

namespace Conversia.IntegrationTests;

/// <summary>
/// <c>POST /api/webhooks/360dialog/{channelKey}</c>: anonymous, authenticated by the channel's secret, stores the delivery and answers
/// at once. It never parses or processes anything (the processing tests cover that).
/// </summary>
[Collection(nameof(IntegrationTestCollection))]
public class WebhookEndpointTests
{
    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _client;

    public WebhookEndpointTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _client = factory.CreateClient();
    }

    private Task<ChannelFixture> NewChannelAsync() => StartChannelAsync(_factory, _client);

    private Task<Snapshot> SnapshotOfAsync(ChannelFixture f) => SnapshotAsync(_factory.Services, f.TenantId);

    // ---- A valid delivery ------------------------------------------------------------------------

    [Fact]
    public async Task AValidDelivery_IsAnswered200_AndStoredAsAPendingEventOfTheChannelsTenant_WithoutBeingProcessed()
    {
        using var f = await NewChannelAsync();
        var body = Dialog360Samples.InboundText();

        using var response = await PostWebhookAsync(_client, f.Path, f.Secret, body);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var snapshot = await SnapshotOfAsync(f);
        var stored = Assert.Single(snapshot.Events);
        Assert.Equal(WebhookEventStatus.Pending, stored.Status);
        Assert.Equal(f.Channel.Id, stored.ChannelId);
        Assert.Equal(f.TenantId, stored.TenantId);
        Assert.Equal(SHA256.HashData(Encoding.UTF8.GetBytes(body)), stored.BodyHash);
        Assert.Equal(0, stored.Attempts);
        Assert.Null(stored.ProcessedAt);
        Assert.True(stored.ReceivedAt > DateTime.UtcNow.AddMinutes(-1));
        // jsonb normalizes key order and spacing, so the payload is compared by content, not by text.
        var message = JsonDocument.Parse(stored.RawPayload).RootElement.GetProperty("entry")[0].GetProperty("changes")[0].GetProperty("value").GetProperty("messages")[0];
        Assert.Equal("wamid.HBgM-IN-1", message.GetProperty("id").GetString());

        // Nothing but the event: the request path does no business work.
        Assert.Empty(snapshot.Contacts);
        Assert.Empty(snapshot.Conversations);
        Assert.Empty(snapshot.Messages);
    }

    [Fact]
    public async Task TheSameBodyDeliveredAgain_IsStillAnswered200_AndStoresNothingNew()
    {
        using var f = await NewChannelAsync();
        var body = Dialog360Samples.InboundText();

        await DeliverAsync(_client, f, body);
        await DeliverAsync(_client, f, body);
        await DeliverAsync(_client, f, body);

        Assert.Single((await SnapshotOfAsync(f)).Events);
    }

    [Fact]
    public async Task AnotherBodyOfTheSameMessage_IsAnotherEvent_BecauseIdempotencyOfBodiesIsByHash()
    {
        using var f = await NewChannelAsync();

        await DeliverAsync(_client, f, Dialog360Samples.InboundText());
        await DeliverAsync(_client, f, Dialog360Samples.InboundText() + "\n");

        Assert.Equal(2, (await SnapshotOfAsync(f)).Events.Count);
    }

    [Fact]
    public async Task ConcurrentDeliveriesOfTheSameBody_StoreExactlyOneEvent_AndAreAll200()
    {
        using var f = await NewChannelAsync();
        var body = Dialog360Samples.InboundText();

        var statuses = await RunInParallelAsync(Enumerable.Range(0, 10).Select<int, Func<Task<HttpResponseMessage>>>(_ => () => PostWebhookAsync(_client, f.Path, f.Secret, body)));

        Assert.All(statuses, s => Assert.Equal(HttpStatusCode.OK, s));
        Assert.Single((await SnapshotOfAsync(f)).Events);
    }

    [Fact]
    public async Task TheSameBodyOnTwoChannels_IsTwoEvents()
    {
        using var a = await NewChannelAsync();
        using var b = await NewChannelAsync();
        var body = Dialog360Samples.InboundText();

        await DeliverAsync(_client, a, body);
        await DeliverAsync(_client, b, body);

        Assert.Single((await SnapshotOfAsync(a)).Events);
        Assert.Single((await SnapshotOfAsync(b)).Events);
    }

    // ---- Authentication: every failure is the same 401 ---------------------------------------------

    [Fact]
    public async Task EveryAuthenticationFailure_IsTheSame401_AndStoresNothing()
    {
        using var f = await NewChannelAsync();
        using var other = await NewChannelAsync();
        using var inactive = await NewChannelAsync();
        await DeactivateAsync(inactive.Channel.Id);
        var body = Dialog360Samples.InboundText();
        var unknownKey = $"/api/webhooks/360dialog/{new string('A', 43)}";

        var attempts = new (string Name, string Path, string? Secret)[]
        {
            ("no secret header", f.Path, null),
            ("empty secret", f.Path, ""),
            ("wrong secret", f.Path, f.Secret + "x"),
            ("the secret of another channel", f.Path, other.Secret),
            ("unknown channel key", unknownKey, f.Secret),
            ("malformed channel key", "/api/webhooks/360dialog/short", f.Secret),
            ("inactive channel with its right secret", inactive.Path, inactive.Secret),
        };

        var answers = new List<(HttpStatusCode Status, string? Title, string? Detail, string? Type)>();
        foreach (var attempt in attempts)
        {
            using var response = await PostWebhookAsync(_client, attempt.Path, attempt.Secret, body);
            Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
            var problem = await ReadProblemJsonAsync(response);
            answers.Add((response.StatusCode, problem.Title, problem.Detail, problem.Type));
            Assert.True(response.StatusCode == HttpStatusCode.Unauthorized, attempt.Name);
        }

        Assert.Single(answers.Distinct()); // nothing tells the cases apart
        Assert.Empty((await SnapshotOfAsync(f)).Events);
        Assert.Empty((await SnapshotOfAsync(other)).Events);
        Assert.Empty((await SnapshotOfAsync(inactive)).Events);
    }

    [Fact]
    public async Task AValidJwtIsNeitherNeededNorEnough()
    {
        using var f = await NewChannelAsync();

        // The owner's bearer token does not replace the channel secret...
        using var ownerClient = AuthorizedClient(_factory, f.Tenant.Session.OwnerToken);
        using var withJwtOnly = await PostWebhookAsync(ownerClient, f.Path, null, Dialog360Samples.InboundText());

        Assert.Equal(HttpStatusCode.Unauthorized, withJwtOnly.StatusCode);
        // ...and an anonymous call with the secret needs no token at all.
        await DeliverAsync(_client, f, Dialog360Samples.InboundText());
    }

    [Fact]
    public async Task ASecretIsOnlyGoodForItsOwnChannel_AndNeverWritesToAnotherTenant()
    {
        using var a = await NewChannelAsync();
        using var b = await NewChannelAsync();

        using var response = await PostWebhookAsync(_client, a.Path, b.Secret, Dialog360Samples.InboundText());

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        Assert.Empty((await SnapshotOfAsync(a)).Events);
        Assert.Empty((await SnapshotOfAsync(b)).Events);
    }

    // ---- Bad bodies ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("\"text\"")]
    [InlineData("{")]
    [InlineData("{\"a\": 1} {\"b\": 2}")]
    public async Task ABodyThatIsNotOneJsonObject_Is400_NeverA500_AndStoresNothing(string body)
    {
        using var f = await NewChannelAsync();

        using var response = await PostWebhookAsync(_client, f.Path, f.Secret, body);

        Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        Assert.Equal("application/problem+json", response.Content.Headers.ContentType?.MediaType);
        Assert.Empty((await SnapshotOfAsync(f)).Events);
    }

    [Fact]
    public async Task JsonThatPostgresJsonbCannotHold_Is400_NeverA500()
    {
        using var f = await NewChannelAsync();

        foreach (var body in new[] { "{\"text\": \"a\\u0000b\"}", "{\"text\": \"\\ud800\"}" })
        {
            using var response = await PostWebhookAsync(_client, f.Path, f.Secret, body);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        Assert.Empty((await SnapshotOfAsync(f)).Events);

        // The control: a customer typing the characters "\u0000" is perfectly storable (the backslash is escaped in the JSON).
        await DeliverAsync(_client, f, "{\"text\": \"\\\\u0000\"}");
        Assert.Single((await SnapshotOfAsync(f)).Events);
    }

    [Fact]
    public async Task ABodyWithoutAContentType_IsAcceptedLikeAnyOther()
    {
        using var f = await NewChannelAsync();
        var content = new ByteArrayContent(Encoding.UTF8.GetBytes(Dialog360Samples.InboundText()));

        using var response = await PostWebhookAsync(_client, f.Path, f.Secret, content);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task AGetIsNotAllowed()
    {
        using var f = await NewChannelAsync();

        using var response = await _client.GetAsync(f.Path);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, response.StatusCode);
    }

    // ---- Size and rate limits (hosts with their own settings) ------------------------------------------

    [Fact]
    public async Task ABodyOverTheLimit_Is413_WhetherOrNotItAnnouncesItsLength_AndOneAtTheLimitIsStored()
    {
        using var host = WebhookHost(_factory, new() { ["Webhooks:MaxBodyBytes"] = "1024" });
        using var client = host.CreateClient();
        using var f = await StartChannelAsync(_factory, _client);
        string Json(int size) => "{\"pad\":\"" + new string('x', size - 10) + "\"}";

        using var announced = await PostWebhookAsync(client, f.Path, f.Secret, Json(2000));
        using var chunked = await PostWebhookAsync(client, f.Path, f.Secret, new UnknownLengthContent(Encoding.UTF8.GetBytes(Json(2000))));
        using var atTheLimit = await PostWebhookAsync(client, f.Path, f.Secret, Json(1024));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, announced.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, chunked.StatusCode);
        Assert.Equal(HttpStatusCode.OK, atTheLimit.StatusCode);
        Assert.Single((await SnapshotOfAsync(f)).Events);
    }

    [Fact]
    public async Task AChannelThatImportsItsHistory_AcceptsBodiesUpToTheHistoryLimit_WhileARegularChannelStill413s()
    {
        // A coexistence history chunk can be far over the regular limit, and a refused one is refused on every retry (never imported).
        using var host = WebhookHost(_factory, new() { ["Webhooks:MaxBodyBytes"] = "1024", ["Webhooks:HistoryImportMaxBodyBytes"] = "4096" });
        using var client = host.CreateClient();
        using var importing = await StartChannelAsync(_factory, _client);
        using var regular = await StartChannelAsync(_factory, _client);
        await using (var scope = _factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            var channel = await db.WhatsAppChannels.IgnoreQueryFilters().SingleAsync(c => c.Id == importing.Channel.Id);
            channel.EnableHistoryImport(importing.Tenant.Owner.UserId, DateTime.UtcNow, analyzeWithAi: false);
            await db.SaveChangesAsync();
        }

        string Json(int size) => "{\"pad\":\"" + new string('x', size - 10) + "\"}";

        using var history = await PostWebhookAsync(client, importing.Path, importing.Secret, Json(2000));
        using var historyChunked = await PostWebhookAsync(client, importing.Path, importing.Secret, new UnknownLengthContent(Encoding.UTF8.GetBytes(Json(3000))));
        using var overTheHistoryLimit = await PostWebhookAsync(client, importing.Path, importing.Secret, Json(5000));
        using var regularBody = await PostWebhookAsync(client, regular.Path, regular.Secret, Json(2000));

        Assert.Equal(HttpStatusCode.OK, history.StatusCode);
        Assert.Equal(HttpStatusCode.OK, historyChunked.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, overTheHistoryLimit.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, regularBody.StatusCode);
        Assert.Equal(2, (await SnapshotOfAsync(importing)).Events.Count);
        Assert.Empty((await SnapshotOfAsync(regular)).Events);
    }

    [Theory]
    [InlineData("16777217")] // over the 16 MiB cap
    [InlineData("2000")] // under the regular limit
    [InlineData("lots")]
    public void AnInvalidHistoryBodyLimit_FailsAtStartup_NamingTheKey(string value)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Webhooks:MaxBodyBytes"] = "4096",
            ["Webhooks:HistoryImportMaxBodyBytes"] = value,
        }).Build();

        var error = Assert.Throws<InvalidOperationException>(() => WebhookOptionsValidator.GetValidatedEndpointOptions(configuration));
        Assert.Contains("Webhooks:HistoryImportMaxBodyBytes", error.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void TheShippedSettings_WithOnlyARaisedRegularLimit_StillStart_AndHistoryChunksGetAtLeastThatLimit()
    {
        // An existing deployment that raised only Webhooks:MaxBodyBytes (allowed up to 16 MiB) must keep starting after the upgrade.
        var configuration = new ConfigurationBuilder()
            .AddJsonFile(Path.Combine(AppContext.BaseDirectory, "appsettings.json"), optional: false)
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Webhooks:MaxBodyBytes"] = "16777216" })
            .Build();

        var options = WebhookOptionsValidator.GetValidatedEndpointOptions(configuration);

        Assert.Equal((16_777_216, 16_777_216), (options.MaxBodyBytesFor(historyImportEnabled: false), options.MaxBodyBytesFor(historyImportEnabled: true)));
    }

    [Fact]
    public void ByDefault_RegularDeliveriesKeep1MiB_AndHistoryChunksGet8MiB()
    {
        var options = WebhookOptionsValidator.GetValidatedEndpointOptions(new ConfigurationBuilder().Build());

        Assert.Equal((1_048_576, 8_388_608), (options.MaxBodyBytesFor(historyImportEnabled: false), options.MaxBodyBytesFor(historyImportEnabled: true)));
    }

    [Fact]
    public async Task AnOversizedBodyWithoutTheSecret_Is401_NotEvenRead()
    {
        using var host = WebhookHost(_factory, new() { ["Webhooks:MaxBodyBytes"] = "1024" });
        using var client = host.CreateClient();
        using var f = await StartChannelAsync(_factory, _client);

        using var response = await PostWebhookAsync(client, f.Path, "wrong", new string('x', 5000));

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task AnAddressThatFailsToAuthenticateTooOften_IsThrottledWith429AndRetryAfter_ButItsAuthenticatedDeliveriesAreNot()
    {
        using var host = WebhookHost(_factory, new() { ["Webhooks:FailedAuthRateLimitPerMinute"] = "3" });
        using var client = host.CreateClient();
        using var f = await StartChannelAsync(_factory, _client);
        var junkAddress = TestClientIp.Next();

        var statuses = new List<HttpStatusCode>();
        HttpResponseMessage? throttled = null;
        for (var i = 0; i < 5; i++)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, f.Path) { Content = new StringContent(Dialog360Samples.InboundText(), Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Webhook-Secret", "wrong");
            request.Headers.Add(TestClientIp.HeaderName, junkAddress);
            var response = await client.SendAsync(request);
            statuses.Add(response.StatusCode);
            if (response.StatusCode == HttpStatusCode.TooManyRequests)
            {
                throttled ??= response;
            }
        }

        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests], statuses);
        Assert.NotNull(throttled!.Headers.RetryAfter);
        Assert.Contains("webhook", (await ReadProblemJsonAsync(throttled)).Detail, StringComparison.OrdinalIgnoreCase);

        // The blocked address still delivers with the right secret: the block only ever refuses requests that fail to authenticate...
        var blockedRight = new HttpRequestMessage(HttpMethod.Post, f.Path) { Content = new StringContent(Dialog360Samples.InboundText(), Encoding.UTF8, "application/json") };
        blockedRight.Headers.Add("X-Webhook-Secret", f.Secret);
        blockedRight.Headers.Add(TestClientIp.HeaderName, junkAddress);
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(blockedRight)).StatusCode);

        // ...a request that presents no secret at all is refused at once...
        var bare = new HttpRequestMessage(HttpMethod.Post, f.Path) { Content = new StringContent(Dialog360Samples.InboundText(), Encoding.UTF8, "application/json") };
        bare.Headers.Add(TestClientIp.HeaderName, junkAddress);
        Assert.Equal(HttpStatusCode.TooManyRequests, (await client.SendAsync(bare)).StatusCode);

        // ...and another address delivers normally.
        var other = new HttpRequestMessage(HttpMethod.Post, f.Path) { Content = new StringContent(Dialog360Samples.InboundText(), Encoding.UTF8, "application/json") };
        other.Headers.Add("X-Webhook-Secret", f.Secret);
        other.Headers.Add(TestClientIp.HeaderName, TestClientIp.Next());
        Assert.Equal(HttpStatusCode.OK, (await client.SendAsync(other)).StatusCode);
    }

    [Fact]
    public async Task AuthenticatedDeliveries_DoNotSpendTheJunkBudgetOfTheirAddress_ButAreLimitedPerChannel()
    {
        using var host = WebhookHost(_factory, new() { ["Webhooks:FailedAuthRateLimitPerMinute"] = "2", ["Webhooks:ChannelRateLimitPerMinute"] = "4" });
        using var client = host.CreateClient();
        using var busy = await StartChannelAsync(_factory, _client);
        using var quiet = await StartChannelAsync(_factory, _client);
        var sharedAddress = TestClientIp.Next(); // the provider's address, the same for every channel

        async Task<HttpStatusCode> DeliverFromSharedAddress(ChannelFixture f, int n)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, f.Path) { Content = new StringContent(Dialog360Samples.InboundText($"wamid.RL-{n}-{Guid.NewGuid():N}"), Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Webhook-Secret", f.Secret);
            request.Headers.Add(TestClientIp.HeaderName, sharedAddress);
            return (await client.SendAsync(request)).StatusCode;
        }

        var busyStatuses = new List<HttpStatusCode>();
        for (var i = 0; i < 6; i++)
        {
            busyStatuses.Add(await DeliverFromSharedAddress(busy, i));
        }

        // More successful deliveries than the junk budget (2) were fine; the channel's own budget (4) is what ends them.
        Assert.Equal([HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.OK, HttpStatusCode.TooManyRequests, HttpStatusCode.TooManyRequests], busyStatuses);
        Assert.Equal(HttpStatusCode.OK, await DeliverFromSharedAddress(quiet, 0)); // another channel behind the same address is not starved
    }

    [Fact]
    public async Task OneChannelWithAWrongSecret_BehindTheProvidersSharedAddress_DoesNotBlockTheOtherChannelsDeliveries()
    {
        using var host = WebhookHost(_factory, new() { ["Webhooks:FailedAuthRateLimitPerMinute"] = "2" });
        using var client = host.CreateClient();
        using var misconfigured = await StartChannelAsync(_factory, _client);
        using var healthy = await StartChannelAsync(_factory, _client);
        var providerAddress = TestClientIp.Next(); // 360dialog sends every customer's webhooks from the same addresses

        async Task<HttpStatusCode> SendFromProviderAsync(ChannelFixture f, string secret)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, f.Path) { Content = new StringContent(Dialog360Samples.InboundText($"wamid.SH-{Guid.NewGuid():N}"), Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Webhook-Secret", secret);
            request.Headers.Add(TestClientIp.HeaderName, providerAddress);
            return (await client.SendAsync(request)).StatusCode;
        }

        var failing = new List<HttpStatusCode>();
        for (var i = 0; i < 3; i++)
        {
            failing.Add(await SendFromProviderAsync(misconfigured, "wrong"));
        }

        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests], failing);
        Assert.Equal(HttpStatusCode.OK, await SendFromProviderAsync(healthy, healthy.Secret));
        Assert.Equal(HttpStatusCode.OK, await SendFromProviderAsync(misconfigured, misconfigured.Secret)); // its secret fixed, it delivers at once
        Assert.Equal(HttpStatusCode.TooManyRequests, await SendFromProviderAsync(misconfigured, "wrong")); // the junk is still throttled
        Assert.Single((await SnapshotAsync(_factory.Services, healthy.TenantId)).Events);
    }

    // ---- Delivery receipts ---------------------------------------------------------------------------------------

    [Fact]
    public async Task AStatusOnlyDelivery_IsStoredReducedToItsCount_WithoutTheCustomersNumber_AndDeduplicatedByItsOriginalBody()
    {
        using var f = await NewChannelAsync();
        var body = Dialog360Samples.StatusesOnly();
        var anotherReceipt = body.Replace("\"read\"", "\"failed\"", StringComparison.Ordinal); // reduces to the same counts

        await DeliverAsync(_client, f, body);
        await DeliverAsync(_client, f, body); // the provider retries the same delivery
        await DeliverAsync(_client, f, anotherReceipt);

        var events = (await SnapshotOfAsync(f)).Events;
        Assert.Equal(2, events.Count);
        Assert.Contains(events, e => e.BodyHash.SequenceEqual(SHA256.HashData(Encoding.UTF8.GetBytes(body))));
        Assert.Contains(events, e => e.BodyHash.SequenceEqual(SHA256.HashData(Encoding.UTF8.GetBytes(anotherReceipt))));
        Assert.All(events, e =>
        {
            Assert.DoesNotContain(Dialog360Samples.CustomerWaId, e.RawPayload, StringComparison.Ordinal);
            Assert.DoesNotContain("wamid", e.RawPayload, StringComparison.Ordinal);
        });
    }

    // ---- Forwarded headers: off unless proxies are named --------------------------------------------------------

    private async Task<List<HttpStatusCode>> FailFromBehindProxyAsync(HttpClient client, string path, string proxy, params string[] forwardedFor)
    {
        var statuses = new List<HttpStatusCode>();
        foreach (var address in forwardedFor)
        {
            var request = new HttpRequestMessage(HttpMethod.Post, path) { Content = new StringContent("{}", Encoding.UTF8, "application/json") };
            request.Headers.Add("X-Webhook-Secret", "wrong");
            request.Headers.Add(TestClientIp.HeaderName, proxy);
            request.Headers.Add("X-Forwarded-For", address);
            statuses.Add((await client.SendAsync(request)).StatusCode);
        }

        return statuses;
    }

    [Fact]
    public async Task ByDefaultTheForwardedForHeaderIsIgnored_SoCallersBehindOneProxyShareTheBudget()
    {
        using var host = WebhookHost(_factory, new() { ["Webhooks:FailedAuthRateLimitPerMinute"] = "2" });
        using var client = host.CreateClient();
        using var f = await StartChannelAsync(_factory, _client);

        var statuses = await FailFromBehindProxyAsync(client, f.Path, TestClientIp.Next(), "203.0.113.1", "203.0.113.2", "203.0.113.3");

        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests], statuses); // a spoofed header buys nothing
    }

    [Fact]
    public async Task WithTheProxyNamed_EachClientBehindItGetsItsOwnBudget()
    {
        var proxy = TestClientIp.Next();
        using var host = WebhookHost(_factory, new() { ["Webhooks:FailedAuthRateLimitPerMinute"] = "2", ["ForwardedHeaders:KnownProxies:0"] = proxy });
        using var client = host.CreateClient();
        using var f = await StartChannelAsync(_factory, _client);

        var statuses = await FailFromBehindProxyAsync(client, f.Path, proxy, "203.0.113.1", "203.0.113.1", "203.0.113.1", "203.0.113.2");

        Assert.Equal([HttpStatusCode.Unauthorized, HttpStatusCode.Unauthorized, HttpStatusCode.TooManyRequests, HttpStatusCode.Unauthorized], statuses);
    }

    [Fact]
    public async Task AForwardedForHeaderFromANetworkThatIsNotTrusted_IsStillIgnored()
    {
        using var host = WebhookHost(_factory, new() { ["Webhooks:FailedAuthRateLimitPerMinute"] = "2", ["ForwardedHeaders:KnownNetworks:0"] = "192.168.77.0/24" });
        using var client = host.CreateClient();
        using var f = await StartChannelAsync(_factory, _client);

        var statuses = await FailFromBehindProxyAsync(client, f.Path, TestClientIp.Next(), "203.0.113.1", "203.0.113.2", "203.0.113.3");

        Assert.Equal(HttpStatusCode.TooManyRequests, statuses[2]);
    }

    [Theory]
    [InlineData("ForwardedHeaders:KnownProxies:0", "not-an-ip")]
    [InlineData("ForwardedHeaders:KnownNetworks:0", "10.0.0.0/99")]
    [InlineData("ForwardedHeaders:KnownNetworks:0", "10.0.0.1")]
    public void InvalidForwardedHeaderSettings_StopTheApiAtStartup_NamingTheKey(string key, string value)
    {
        using var host = WebhookHost(_factory, new() { [key] = value });

        var ex = Assert.ThrowsAny<Exception>(() => host.CreateClient());

        Assert.Contains(key[..key.LastIndexOf(':')], ex.ToString());
    }

    private async Task DeactivateAsync(Guid channelId)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await db.Database.ExecuteSqlAsync($"UPDATE \"WhatsAppChannels\" SET \"IsActive\" = false WHERE \"Id\" = {channelId}");
    }
}

/// <summary>A body that does not announce its length (sent chunked), like a client that streams.</summary>
internal sealed class UnknownLengthContent(byte[] bytes) : HttpContent
{
    protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => stream.WriteAsync(bytes).AsTask();

    protected override bool TryComputeLength(out long length)
    {
        length = 0;
        return false;
    }
}
