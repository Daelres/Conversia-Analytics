using System.Net;
using Conversia.API.RateLimiting;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.Extensions.DependencyInjection;
using static Conversia.IntegrationTests.RateLimitTestSupport;

namespace Conversia.IntegrationTests;

/// <summary>
/// The Web signs its users in from its own server; it tells the API the browser's address with the shared key
/// (<c>RateLimiting:WebClientAddressKey</c>), and only then the per-address login limit counts that address instead of the Web's.
/// </summary>
[Collection(nameof(IntegrationTestCollection))]
public class LoginClientAddressTests
{
    private const int PermitLimit = 2;
    private const string Key = "test-web-client-address-key-0123456789";

    private readonly CustomWebApplicationFactory _shared;
    private readonly WebApplicationFactory<Program> _withKey;
    private readonly WebApplicationFactory<Program> _withoutKey;

    public LoginClientAddressTests(CustomWebApplicationFactory factory)
    {
        _shared = factory;
        _withKey = factory.GetOrAddHost("login-client-address-key", () => factory.WithWebHostBuilder(builder =>
        {
            builder.UseSetting("RateLimiting:Login:PermitLimit", PermitLimit.ToString());
            builder.UseSetting("RateLimiting:Login:WindowSeconds", "600");
            builder.UseSetting(WebClientAddress.KeyConfigKey, Key);
        }));
        _withoutKey = factory.WithLoginRateLimit(PermitLimit, 600);
    }

    /// <summary>A client that looks like the Web server (one fixed socket address) speaking for <paramref name="browser"/>.</summary>
    private static HttpClient WebServerClient(WebApplicationFactory<Program> host, string webServerIp, string? browser, string? key)
    {
        var client = ClientFrom(host, webServerIp);
        if (browser is not null)
        {
            client.DefaultRequestHeaders.Add(WebClientAddress.AddressHeader, browser);
        }

        if (key is not null)
        {
            client.DefaultRequestHeaders.Add(WebClientAddress.KeyHeader, key);
        }

        return client;
    }

    private static async Task SpendAsync(HttpClient client, int times)
    {
        for (var i = 0; i < times; i++)
        {
            using var response = await MalformedLogin(client);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }
    }

    [Fact]
    public async Task WithTheKey_EachBrowserAddressHasItsOwnBudget_ThroughTheSameWebServer()
    {
        var webServer = TestClientIp.Next();
        using var first = WebServerClient(_withKey, webServer, TestClientIp.Next(), Key);
        using var second = WebServerClient(_withKey, webServer, TestClientIp.Next(), Key);

        await SpendAsync(first, PermitLimit);
        using (var throttled = await MalformedLogin(first))
        {
            Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
        }

        var email = await RegisterUserAsync(_shared);
        using var ok = await LoginAs(second, email);
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task WithAWrongKey_TheAddressHeaderIsIgnored_AndTheWebServersBudgetIsShared()
    {
        var webServer = TestClientIp.Next();
        using var first = WebServerClient(_withKey, webServer, TestClientIp.Next(), "wrong-" + Key);
        using var second = WebServerClient(_withKey, webServer, TestClientIp.Next(), "wrong-" + Key);

        await SpendAsync(first, PermitLimit);

        using var throttled = await MalformedLogin(second);
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
    }

    [Fact]
    public async Task WithoutAConfiguredKey_TheAddressHeaderIsIgnored()
    {
        var webServer = TestClientIp.Next();
        using var first = WebServerClient(_withoutKey, webServer, TestClientIp.Next(), Key);
        using var second = WebServerClient(_withoutKey, webServer, TestClientIp.Next(), Key);

        await SpendAsync(first, PermitLimit);

        using var throttled = await MalformedLogin(second);
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
    }

    [Fact]
    public void AKeyShorterThan32Characters_StopsTheApiAtStartup()
    {
        using var host = _shared.WithWebHostBuilder(builder => builder.UseSetting(WebClientAddress.KeyConfigKey, "too-short"));

        var error = Assert.ThrowsAny<Exception>(() => host.Services.GetRequiredService<WebClientAddress>());

        Assert.Contains(WebClientAddress.KeyConfigKey, error.ToString());
        Assert.DoesNotContain("too-short", error.ToString());
    }
}
