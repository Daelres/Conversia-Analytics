using System.Net;
using System.Net.Http.Json;
using System.Text;
using Microsoft.AspNetCore.Mvc.Testing;
using static Conversia.IntegrationTests.RateLimitTestSupport;
using static Conversia.IntegrationTests.TestHelpers;

namespace Conversia.IntegrationTests;

/// <summary><c>POST /api/auth/register-tenant</c> is limited per client address with the login's limit and a budget of its own.</summary>
[Collection(nameof(IntegrationTestCollection))]
public class RegisterTenantRateLimitTests
{
    private const int PermitLimit = 3;

    private readonly WebApplicationFactory<Program> _limited;

    public RegisterTenantRateLimitTests(CustomWebApplicationFactory factory)
    {
        _limited = factory.WithLoginRateLimit(PermitLimit, 600);
    }

    private static Task<HttpResponseMessage> MalformedRegistration(HttpClient client)
        => client.PostAsync("/api/auth/register-tenant", new StringContent("{not json", Encoding.UTF8, "application/json"));

    [Fact]
    public async Task PastTheLimit_RegistrationsFromOneAddress_Are429_WhileAnotherAddressStillRegisters()
    {
        using var flooder = NewClient(_limited);
        for (var i = 0; i < PermitLimit; i++)
        {
            using var response = await MalformedRegistration(flooder);
            Assert.Equal(HttpStatusCode.BadRequest, response.StatusCode);
        }

        using var throttled = await MalformedRegistration(flooder);
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
        Assert.True(throttled.Headers.Contains("Retry-After"));
        Assert.Equal("application/problem+json", throttled.Content.Headers.ContentType?.MediaType);

        using var someoneElse = NewClient(_limited);
        using var created = await someoneElse.PostAsJsonAsync("/api/auth/register-tenant",
            new { tenantName = UniqueTenantName("limited"), email = UniqueEmail("limited"), password = StrongPassword });
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
    }

    [Fact]
    public async Task TheRegistrationBudget_IsNotTheLoginBudget()
    {
        using var client = NewClient(_limited);
        for (var i = 0; i < PermitLimit; i++)
        {
            using var response = await MalformedRegistration(client);
        }

        using var login = await MalformedLogin(client);
        Assert.Equal(HttpStatusCode.BadRequest, login.StatusCode);
    }
}
