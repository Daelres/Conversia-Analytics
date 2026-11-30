using Microsoft.Extensions.Options;

namespace Conversia.Web.Services;

public static class ApiClientExtensions
{
    public static IServiceCollection AddApiClient(this IServiceCollection services)
    {
        services.AddOptions<ApiOptions>()
            .BindConfiguration(ApiOptions.SectionName)
            .Validate(ApiOptions.IsValid, "Api:BaseUrl must be an absolute http(s) URL, Api:TimeoutSeconds between 1 and 300 and Api:SendTimeoutSeconds between 1 and 600.")
            .ValidateOnStart();
        services.AddOptions<ClientAddressForwardingOptions>()
            .BindConfiguration(ApiOptions.SectionName)
            .Validate(ClientAddressForwardingOptions.IsValid, $"Api:ClientAddressKey must be at least {ClientAddressForwardingOptions.MinimumKeyLength} characters long when it is set.")
            .ValidateOnStart();
        services.AddHttpContextAccessor();
        services.AddTransient<ClientAddressForwardingHandler>();

        // The handler pipeline's own logging is removed so request headers (the bearer token) can never reach a log.
        services.AddHttpClient<IApiClient, ApiClient>((provider, client) =>
            {
                var options = provider.GetRequiredService<IOptions<ApiOptions>>().Value;
                client.BaseAddress = options.BaseAddress;
                // The client enforces the limit of each call itself (a send waits longer than a read); this one is only the backstop behind both.
                client.Timeout = TimeSpan.FromSeconds(Math.Max(options.TimeoutSeconds, options.SendTimeoutSeconds) + 5);
            })
            // The browser's address on the sign-in calls, for the API's per-address limits (only with Api:ClientAddressKey).
            .AddHttpMessageHandler<ClientAddressForwardingHandler>()
            .RemoveAllLoggers();

        return services;
    }
}
