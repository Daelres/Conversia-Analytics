using System.Net;
using System.Text.Json;
using Conversia.Web.IntegrationTests.Infrastructure;

namespace Conversia.Web.IntegrationTests.Conversations;

/// <summary>
/// The version an open conversation page polls (docs/MESSAGING.md, "Inbox") is the API's own, passed through unchanged: it moves with
/// anything the API records on the conversation (an advisor assigned, the assistant taking over), not only with the message count, the
/// status and the window.
/// </summary>
public class ConversationVersionPassthroughTests
{
    private static readonly Guid Open = ConversationsStub.Manual;

    private static string Url(Guid id) => $"/conversaciones/{id}";

    private static async Task<string?> VersionAsync(WebSession session)
    {
        var answer = await session.GetAsync($"/conversaciones/{Open}/version");
        Assert.Equal(HttpStatusCode.OK, answer.StatusCode);
        using var json = JsonDocument.Parse(answer.Body);
        return json.RootElement.GetProperty("version").GetString();
    }

    [Fact]
    public async Task The_page_draws_the_apis_version_and_the_endpoint_answers_it_unchanged()
    {
        using var harness = ConversationsHarness.Create();
        var session = await harness.SignInAsync();

        var drawn = (await session.GetAsync(Url(Open))).Document.QuerySelector("[data-testid=chat-card]")!.GetAttribute("data-version");

        Assert.Equal("v0-0-w", drawn);
        Assert.Equal("v0-0-w", await VersionAsync(session));
    }

    [Fact]
    public async Task A_change_that_only_the_api_version_shows_makes_the_page_refresh()
    {
        using var harness = ConversationsHarness.Create();
        var session = await harness.SignInAsync();
        var drawn = (await session.GetAsync(Url(Open))).Document.QuerySelector("[data-testid=chat-card]")!.GetAttribute("data-version");

        harness.Stub.Revision++; // an advisor assigned: same messages, same status, same window

        Assert.NotEqual(drawn, await VersionAsync(session));
    }

    [Fact]
    public async Task The_page_reads_the_version_before_the_detail_so_a_change_in_between_is_never_missed()
    {
        using var harness = ConversationsHarness.Create();

        await harness.OpenAsync(Url(Open));

        var calls = harness.ConversationCalls.Select(c => c.Path).ToList();
        var version = calls.IndexOf($"/api/conversations/{Open}/version");
        var detail = calls.IndexOf($"/api/conversations/{Open}");
        Assert.True(version >= 0 && detail > version, string.Join(", ", calls));
    }
}
