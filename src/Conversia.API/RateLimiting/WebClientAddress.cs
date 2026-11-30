using System.Net;
using System.Security.Cryptography;
using System.Text;

namespace Conversia.API.RateLimiting;

/// <summary>
/// The Web signs its users in by calling the API from its own server, so every sign-in would otherwise come from the Web's address and share
/// one per-address budget. The Web may tell the API the address of the browser it is serving in <see cref="AddressHeader"/>, proving it is the
/// Web with the shared key <see cref="KeyConfigKey"/> in <see cref="KeyHeader"/>. Only then the address becomes the request's client address
/// (as forwarded headers would do), before the rate limiters read it. Without a configured key, or with a wrong one, both headers are ignored.
/// The key is compared in constant time (both sides hashed first) and never logged; both headers are removed from every request.
/// </summary>
public sealed class WebClientAddress
{
    public const string KeyConfigKey = "RateLimiting:WebClientAddressKey";
    public const string AddressHeader = "X-Conversia-Client-Address";
    public const string KeyHeader = "X-Conversia-Web-Key";
    public const int MinimumKeyLength = 32;

    private readonly byte[]? _expectedHash;

    public WebClientAddress(string? configuredKey)
    {
        if (string.IsNullOrEmpty(configuredKey))
        {
            return;
        }

        if (configuredKey.Length < MinimumKeyLength)
        {
            throw new InvalidOperationException($"{KeyConfigKey} must be at least {MinimumKeyLength} characters long when it is set.");
        }

        _expectedHash = Hash(configuredKey);
    }

    public bool IsEnabled => _expectedHash is not null;

    /// <summary>The browser's address the Web vouches for, or null when the request does not prove it comes from the Web.</summary>
    public IPAddress? TrustedAddressOf(HttpRequest request)
    {
        if (_expectedHash is null)
        {
            return null;
        }

        var presented = request.Headers[KeyHeader].ToString();
        if (string.IsNullOrEmpty(presented) || !CryptographicOperations.FixedTimeEquals(_expectedHash, Hash(presented)))
        {
            return null;
        }

        return IPAddress.TryParse(request.Headers[AddressHeader].ToString(), out var address) ? address : null;
    }

    private static byte[] Hash(string key) => SHA256.HashData(Encoding.UTF8.GetBytes(key));
}

public static class WebClientAddressExtensions
{
    public static IServiceCollection AddWebClientAddress(this IServiceCollection services, IConfiguration configuration)
        => services.AddSingleton(new WebClientAddress(configuration[WebClientAddress.KeyConfigKey]));

    /// <summary>After the forwarded headers and before anything that reads the client address (the rate limiters).</summary>
    public static WebApplication UseWebClientAddress(this WebApplication app)
    {
        var trust = app.Services.GetRequiredService<WebClientAddress>();
        app.Use((context, next) =>
        {
            if (trust.TrustedAddressOf(context.Request) is { } address)
            {
                context.Connection.RemoteIpAddress = address;
            }

            context.Request.Headers.Remove(WebClientAddress.KeyHeader);
            context.Request.Headers.Remove(WebClientAddress.AddressHeader);
            return next(context);
        });
        return app;
    }
}
