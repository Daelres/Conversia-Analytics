using System.Net;
using static Conversia.IntegrationTests.RateLimitTestSupport;
using static Conversia.IntegrationTests.TestHelpers;

namespace Conversia.IntegrationTests;

/// <summary>
/// The per-account brake of <c>POST /api/auth/login</c>: after <see cref="Conversia.Application.Services.LoginThrottle.Threshold"/> failures
/// on one account the account waits, whichever addresses the guesses come from; other accounts are unaffected.
/// </summary>
[Collection(nameof(IntegrationTestCollection))]
public class TenantLoginThrottleTests
{
    private readonly CustomWebApplicationFactory _factory;

    public TenantLoginThrottleTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
    }

    [Fact]
    public async Task TooManyWrongPasswordsOnOneAccount_FromChangingAddresses_ThrottleThatAccount_EvenWithTheRightPassword()
    {
        var email = await RegisterUserAsync(_factory);

        for (var i = 0; i < Conversia.Application.Services.LoginThrottle.Threshold; i++)
        {
            using var client = NewClient(_factory);
            using var wrong = await LoginAs(client, email, "Wrong-Password-123");
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        using var another = NewClient(_factory);
        using var throttled = await LoginAs(another, email);

        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
        Assert.True(int.Parse(Assert.Single(throttled.Headers.GetValues("Retry-After"))) >= 1);
        var problem = await ReadProblemJsonAsync(throttled);
        Assert.Equal(ApiMessages.RateLimited, problem.Detail);
        Assert.DoesNotContain(email, await throttled.Content.ReadAsStringAsync(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task AnUnknownEmail_IsThrottledTheSameWay_SoTheAnswerDoesNotTellWhichEmailsExist()
    {
        var email = UniqueEmail("nobody");

        for (var i = 0; i < Conversia.Application.Services.LoginThrottle.Threshold; i++)
        {
            using var client = NewClient(_factory);
            using var wrong = await LoginAs(client, email, "Wrong-Password-123");
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        using var last = NewClient(_factory);
        using var throttled = await LoginAs(last, email, "Wrong-Password-123");
        Assert.Equal(HttpStatusCode.TooManyRequests, throttled.StatusCode);
    }

    [Fact]
    public async Task AnotherAccount_StillSignsIn_WhileOneIsThrottled()
    {
        var victim = await RegisterUserAsync(_factory);
        var bystander = await RegisterUserAsync(_factory);
        using var client = NewClient(_factory);
        for (var i = 0; i < Conversia.Application.Services.LoginThrottle.Threshold; i++)
        {
            using var wrong = await LoginAs(client, victim, "Wrong-Password-123");
        }

        using var ok = await LoginAs(client, bystander);

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }

    [Fact]
    public async Task AFewWrongPasswords_ThenTheRightOne_SignIn()
    {
        var email = await RegisterUserAsync(_factory);
        using var client = NewClient(_factory);
        for (var i = 0; i < Conversia.Application.Services.LoginThrottle.Threshold - 1; i++)
        {
            using var wrong = await LoginAs(client, email, "Wrong-Password-123");
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        using var ok = await LoginAs(client, email);

        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
    }
}
