using Conversia.Web.IntegrationTests.Infrastructure;

namespace Conversia.Web.IntegrationTests.Pages;

/// <summary>
/// The contract of <c>wwwroot/js/billing.js</c> for the Nequi approval wait (docs/BILLING.md, "Adding a payment method"). The repository has
/// no JavaScript test runner, so these checks read the script; the behaviour in a browser is checked by hand against Wompi's sandbox.
/// </summary>
public class BillingScriptContractTests
{
    private static readonly string Script = File.ReadAllText(Path.Combine(RepoPaths.WebProject(), "wwwroot", "js", "billing.js"));

    [Theory]
    [InlineData("throw new Error('transient');", "tells a failure on the way (network, 5xx, unreadable answer) from Wompi's refusal")]
    [InlineData("if (e.message === 'transient') { continue; }", "keeps waiting for Nequi's approval when one status check fails on the way")]
    [InlineData("state.status === 'DECLINED' || state.status === 'ERROR'", "stops waiting only on Nequi's own refusal, or the time running out")]
    [InlineData("pendingNequi.get(form)", "resumes the wait on the same Nequi token after a retry instead of creating a second one")]
    public void The_script_keeps_its_contract(string marker, string why)
        => Assert.True(Script.Contains(marker, StringComparison.Ordinal), $"billing.js no longer {why} ({marker}).");
}
