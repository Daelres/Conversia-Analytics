using System.Net;
using Microsoft.AspNetCore.HttpOverrides;

namespace Conversia.Web.Authentication;

/// <summary>
/// <c>X-Forwarded-For</c> and <c>X-Forwarded-Proto</c> from the TLS proxy in front of the Web, <b>off unless proxies are named</b>, with the
/// API's configuration shape: <c>ForwardedHeaders:KnownProxies</c> (addresses) and/or <c>ForwardedHeaders:KnownNetworks</c> (CIDR ranges), as
/// indexed lists. With them the Web sees the browser's address (forwarded to the API on sign-in) and the https scheme (so HSTS is sent and
/// https redirection does not loop). The headers are honored only when the immediate sender is one of them, once (<c>ForwardLimit = 1</c>);
/// invalid entries stop the Web at startup.
/// </summary>
public static class ProxyHeadersExtensions
{
    public const string KnownProxiesKey = "ForwardedHeaders:KnownProxies";
    public const string KnownNetworksKey = "ForwardedHeaders:KnownNetworks";

    private sealed class Enabled;

    public static IServiceCollection AddTrustedProxyHeaders(this IServiceCollection services, IConfiguration configuration)
    {
        var proxies = Entries(configuration, KnownProxiesKey)
            .Select(text => IPAddress.TryParse(text, out var address) ? address : throw new InvalidOperationException($"{KnownProxiesKey} holds an entry that is not an IP address."))
            .ToList();
        var networks = Entries(configuration, KnownNetworksKey)
            .Select(text => System.Net.IPNetwork.TryParse(text, out var network) ? network : throw new InvalidOperationException($"{KnownNetworksKey} holds an entry that is not a CIDR range (for example 10.0.0.0/8)."))
            .ToList();

        if (proxies.Count == 0 && networks.Count == 0)
        {
            return services;
        }

        services.AddSingleton<Enabled>();
        services.Configure<ForwardedHeadersOptions>(options =>
        {
            options.ForwardedHeaders = ForwardedHeaders.XForwardedFor | ForwardedHeaders.XForwardedProto;
            options.ForwardLimit = 1;
            options.KnownProxies.Clear(); // the defaults trust loopback; only what is configured is trusted
            options.KnownIPNetworks.Clear();
            foreach (var proxy in proxies)
            {
                options.KnownProxies.Add(proxy);
            }

            foreach (var network in networks)
            {
                options.KnownIPNetworks.Add(network);
            }
        });
        return services;
    }

    /// <summary>First in the pipeline: everything after it (HSTS, https redirection, cookies, the sign-in calls) sees the browser's request.</summary>
    public static WebApplication UseTrustedProxyHeaders(this WebApplication app)
    {
        if (app.Services.GetService<Enabled>() is not null)
        {
            app.UseForwardedHeaders();
        }

        return app;
    }

    private static IEnumerable<string> Entries(IConfiguration configuration, string key)
        => configuration.GetSection(key).GetChildren().Select(c => c.Value).Where(v => !string.IsNullOrWhiteSpace(v)).Select(v => v!.Trim());
}
