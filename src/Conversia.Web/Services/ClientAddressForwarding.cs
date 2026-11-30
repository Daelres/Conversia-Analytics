using System.Net;
using Microsoft.Extensions.Options;

namespace Conversia.Web.Services;

/// <summary>
/// <c>Api:ClientAddressKey</c>: the key the Web shares with the API (<c>RateLimiting:WebClientAddressKey</c> there) to tell it the address of
/// the browser behind a sign-in call. Unset: nothing is forwarded and every sign-in counts against the Web's own address.
/// </summary>
public sealed class ClientAddressForwardingOptions
{
    public const int MinimumKeyLength = 32;

    public string? ClientAddressKey { get; set; }

    public bool IsEnabled => !string.IsNullOrEmpty(ClientAddressKey);

    public static bool IsValid(ClientAddressForwardingOptions options)
        => !options.IsEnabled || options.ClientAddressKey!.Length >= MinimumKeyLength;

    // Never the key itself.
    public override string ToString() => $"ClientAddressForwardingOptions {{ ClientAddressKey = {(IsEnabled ? "(set)" : "(none)")} }}";
}

/// <summary>
/// Adds the browser's address and the shared key to the Web's sign-in and registration calls (company login, registration, platform
/// administrator login), so the API's per-address limits count each browser rather than the Web server (docs/USERS_TENANTS_PERMISSIONS.md,
/// "Login rate limiting"). No other call carries them. The browser's address is the one the Web resolved, after its forwarded headers.
/// </summary>
public sealed class ClientAddressForwardingHandler : DelegatingHandler
{
    public const string AddressHeader = "X-Conversia-Client-Address";
    public const string KeyHeader = "X-Conversia-Web-Key";

    private static readonly string[] SignInPaths = ["/api/auth/login", "/api/auth/register-tenant", "/api/admin/auth/login"];

    private readonly IHttpContextAccessor _httpContextAccessor;
    private readonly ClientAddressForwardingOptions _options;

    public ClientAddressForwardingHandler(IHttpContextAccessor httpContextAccessor, IOptions<ClientAddressForwardingOptions> options)
    {
        _httpContextAccessor = httpContextAccessor;
        _options = options.Value;
    }

    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        request.Headers.Remove(AddressHeader);
        request.Headers.Remove(KeyHeader);

        if (_options.IsEnabled
            && request.RequestUri is { } uri
            && SignInPaths.Any(path => uri.AbsolutePath.EndsWith(path, StringComparison.Ordinal))
            && _httpContextAccessor.HttpContext?.Connection.RemoteIpAddress is { } address)
        {
            request.Headers.TryAddWithoutValidation(AddressHeader, (address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address).ToString());
            request.Headers.TryAddWithoutValidation(KeyHeader, _options.ClientAddressKey);
        }

        return base.SendAsync(request, cancellationToken);
    }
}
