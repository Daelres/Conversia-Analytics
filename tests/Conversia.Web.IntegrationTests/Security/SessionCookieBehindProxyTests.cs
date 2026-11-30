using System.Net;
using Conversia.Web.IntegrationTests.Infrastructure;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Conversia.Web.IntegrationTests.Security;

/// <summary>
/// Behind the TLS proxy the Web sees plain http: outside Development its session cookie is still <c>Secure</c>, and with the proxy configured
/// (<c>ForwardedHeaders:KnownProxies</c>) it sees the browser's https scheme, so HSTS is sent.
/// </summary>
[Collection(nameof(WebIntegrationCollection))]
public class SessionCookieBehindProxyTests(TestApiFactory api)
{
    private const string Proxy = "10.99.0.1";
    private const string PublicUrl = "http://conversia.example";

    /// <summary>Gives every request the proxy's socket address, as the container behind the proxy sees it.</summary>
    internal sealed class FromProxy : IStartupFilter
    {
        public Action<IApplicationBuilder> Configure(Action<IApplicationBuilder> next) => app =>
        {
            app.Use((context, nextMiddleware) =>
            {
                context.Connection.RemoteIpAddress = IPAddress.Parse(Proxy);
                return nextMiddleware(context);
            });
            next(app);
        };
    }

    private static async Task<PageResponse> LoginOverHttpAsync(WebSession session, string email)
    {
        var page = (await session.GetAsync(PublicUrl + "/login")).ShouldBe(HttpStatusCode.OK);
        var form = FormModel.From(page, page.FindPasswordForm()).Set("email", email).Set("password", ApiSeed.StrongPassword);
        return await session.SubmitAsync(form);
    }

    [Fact]
    public async Task OutsideDevelopment_TheSessionCookieIsSecure_EvenWhenTheWebSeesPlainHttp()
    {
        var owner = await ApiSeed.RegisterOwnerAsync(api);
        using var host = WebTestHost.Create(api);
        using var session = host.NewSession();

        var response = await LoginOverHttpAsync(session, owner.Email);

        Assert.True(response.IsRedirect, $"Login should redirect, got {response.Status}.");
        var cookies = WebFlows.IssuedCookies(response);
        Assert.NotEmpty(cookies);
        Assert.All(cookies, cookie => Assert.Contains("secure", cookie.ToLowerInvariant()));
    }

    [Fact]
    public async Task WithTheLocalOptOut_TheSessionCookieFollowsThePlainHttpRequest()
    {
        var owner = await ApiSeed.RegisterOwnerAsync(api);
        using var host = WebTestHost.Create(api, settings: WebSettings.With(("Auth:AllowInsecureCookies", "true")));
        using var session = host.NewSession();

        var response = await LoginOverHttpAsync(session, owner.Email);

        Assert.True(response.IsRedirect, $"Login should redirect, got {response.Status}.");
        var cookies = WebFlows.IssuedCookies(response);
        Assert.NotEmpty(cookies);
        Assert.All(cookies, cookie => Assert.DoesNotContain("secure", cookie.ToLowerInvariant()));
    }

    [Fact]
    public async Task WithTheProxyConfigured_AForwardedHttpsRequest_GetsHsts()
    {
        using var host = WebTestHost.Create(api, settings: WebSettings.With(("ForwardedHeaders:KnownProxies:0", Proxy)),
            configureServices: services => services.AddSingleton<IStartupFilter, FromProxy>());
        using var session = host.NewSession();

        var page = await session.GetAsync(PublicUrl + "/login", ("X-Forwarded-Proto", "https"));

        page.ShouldBe(HttpStatusCode.OK);
        Assert.NotNull(page.Header("Strict-Transport-Security"));
    }

    [Fact]
    public async Task WithoutTheProxyConfigured_TheForwardedSchemeIsIgnored()
    {
        using var host = WebTestHost.Create(api, configureServices: services => services.AddSingleton<IStartupFilter, FromProxy>());
        using var session = host.NewSession();

        var page = await session.GetAsync(PublicUrl + "/login", ("X-Forwarded-Proto", "https"));

        page.ShouldBe(HttpStatusCode.OK);
        Assert.Null(page.Header("Strict-Transport-Security"));
    }
}
