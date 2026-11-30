using System.Collections.Concurrent;
using System.Net;
using Conversia.Web.IntegrationTests.Infrastructure;
using Conversia.Web.Services;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Conversia.Web.IntegrationTests.Pages;

/// <summary>
/// With <c>Api:ClientAddressKey</c> the Web tells the API the browser's address on its sign-in calls (and only on them), proving it with the
/// shared key; without the key it sends nothing.
/// </summary>
[Collection(nameof(WebIntegrationCollection))]
public class LoginClientAddressForwardingTests(TestApiFactory api)
{
    private const string Key = "web-test-client-address-key-0123456789";
    private const string Browser = "203.0.113.7";

    /// <summary>The browser's address as the Web resolves it (in production after its forwarded headers).</summary>
    internal sealed class FromBrowser : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(Browser);
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    private static (WebTestHost Host, ConcurrentQueue<(string Path, string? Address, string? Key)> Seen) CreateHost(TestApiFactory api, string? key)
    {
        var seen = new ConcurrentQueue<(string, string?, string?)>();
        var host = WebTestHost.Create(api, settings: WebSettings.With(("Api:ClientAddressKey", key)),
            configureServices: services => services.AddSingleton<IStartupFilter, FromBrowser>());
        host.Api.Intercept = request =>
        {
            seen.Enqueue((request.RequestUri!.AbsolutePath, Header(request, ClientAddressForwardingHandler.AddressHeader), Header(request, ClientAddressForwardingHandler.KeyHeader)));
            return Task.FromResult<HttpResponseMessage?>(null);
        };
        return (host, seen);
    }

    private static string? Header(HttpRequestMessage request, string name)
        => request.Headers.TryGetValues(name, out var values) ? values.Single() : null;

    [Fact]
    public async Task WithTheKey_TheLoginCallCarriesTheBrowsersAddressAndTheKey_AndOtherCallsCarryNeither()
    {
        var owner = await ApiSeed.RegisterOwnerAsync(api);
        var (host, seen) = CreateHost(api, Key);
        using (host)
        {
            using var session = await WebFlows.SignedInAsync(host, owner.Email);
            await WebFlows.UsersAsync(session);

            var login = Assert.Single(seen, s => s.Path == "/api/auth/login");
            Assert.Equal(Browser, login.Address);
            Assert.Equal(Key, login.Key);
            Assert.All(seen.Where(s => s.Path != "/api/auth/login"), s =>
            {
                Assert.Null(s.Address);
                Assert.Null(s.Key);
            });
            Assert.Contains(seen, s => s.Path == "/api/users");
            Assert.Empty(host.Logs.Mentioning(Key));
        }
    }

    [Fact]
    public async Task WithoutTheKey_TheLoginCallCarriesNothing_AndSignInStillWorks()
    {
        var owner = await ApiSeed.RegisterOwnerAsync(api);
        var (host, seen) = CreateHost(api, key: null);
        using (host)
        {
            using var session = await WebFlows.SignedInAsync(host, owner.Email);

            var login = Assert.Single(seen, s => s.Path == "/api/auth/login");
            Assert.Null(login.Address);
            Assert.Null(login.Key);
        }
    }

    [Fact]
    public void AKeyShorterThan32Characters_StopsTheWebAtStartup()
    {
        using var host = WebTestHost.CreateWithoutApi(WebSettings.With(("Api:ClientAddressKey", "too-short")));

        var error = Assert.ThrowsAny<Exception>(() => host.Services.GetRequiredService<IApiClient>());

        Assert.Contains("Api:ClientAddressKey", error.ToString());
        Assert.DoesNotContain("too-short", error.ToString());
    }
}
