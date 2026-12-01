using System.Net;
using Conversia.Application.DTOs.Conversations;
using Conversia.Web.IntegrationTests.Infrastructure;

namespace Conversia.Web.IntegrationTests.Conversations;

/// <summary>
/// Paging back through a long chat (docs/MESSAGING.md, "Inbox"): <c>/conversaciones/{id}?antes={messageId}</c> shows the messages before that
/// one. The newest page links to the older one only when the API says older messages exist; an older page links back and is not polled.
/// </summary>
public class ConversationPagingWebTests
{
    private static readonly Guid Conversation = ConversationsStub.Won;

    private static MessageResponse Message(string text, int minutes)
        => new() { Id = Guid.NewGuid(), Direction = "Inbound", Type = "text", Text = text, SentAt = new DateTime(2026, 10, 18, 14, 0, 0, DateTimeKind.Utc).AddMinutes(minutes) };

    [Fact]
    public async Task The_newest_page_links_to_the_older_messages_when_there_are_some()
    {
        var first = Message("primero", 0);
        using var harness = ConversationsHarness.Create(configure: stub => { stub.Messages = [first, Message("segundo", 1)]; stub.HasOlderMessages = true; });

        var page = (await harness.OpenAsync($"/conversaciones/{Conversation}")).ShouldBe(HttpStatusCode.OK);

        var older = page.Document.QuerySelector("[data-testid=chat-older]")!;
        Assert.Equal($"/conversaciones/{Conversation}?antes={first.Id}", older.GetAttribute("href"));
        Assert.Contains("Ver mensajes anteriores", older.TextContent);
        Assert.Null(page.Document.QuerySelector("[data-testid=chat-newest]"));
        var detailCall = Assert.Single(harness.ConversationCalls, c => c.Path == $"/api/conversations/{Conversation}");
        Assert.DoesNotContain("before", detailCall.Uri.Query);
    }

    [Fact]
    public async Task Without_older_messages_there_is_no_link()
    {
        using var harness = ConversationsHarness.Create(configure: stub => stub.Messages = [Message("único", 0)]);

        var page = await harness.OpenAsync($"/conversaciones/{Conversation}");

        Assert.Null(page.Document.QuerySelector("[data-testid=chat-older]"));
        Assert.Null(page.Document.QuerySelector("[data-testid=chat-newest]"));
        Assert.NotNull(page.Document.QuerySelector("[data-testid=chat-card]")!.GetAttribute("data-version-url"));
    }

    [Fact]
    public async Task An_older_page_asks_the_api_for_the_messages_before_and_links_back_without_polling()
    {
        var cursor = Guid.NewGuid();
        var first = Message("antiguo", 0);
        using var harness = ConversationsHarness.Create(configure: stub =>
        {
            stub.Messages = [first];
            stub.HasOlderMessages = true;
            stub.ReadReceipts = true;
        });

        var page = (await harness.OpenAsync($"/conversaciones/{Conversation}?antes={cursor}")).ShouldBe(HttpStatusCode.OK);

        var detailCall = Assert.Single(harness.ConversationCalls, c => c.Path == $"/api/conversations/{Conversation}");
        Assert.Equal($"?before={cursor}", detailCall.Uri.Query);
        var back = page.Document.QuerySelector("[data-testid=chat-newest]")!;
        Assert.Equal($"/conversaciones/{Conversation}", back.GetAttribute("href"));
        Assert.Contains("Volver a los mensajes recientes", back.TextContent);
        Assert.Equal($"/conversaciones/{Conversation}?antes={first.Id}", page.Document.QuerySelector("[data-testid=chat-older]")!.GetAttribute("href"));

        // The script polls only cards with data-version-url: an older page is never swapped for the newest one, and sends no read receipt.
        var card = page.Document.QuerySelector("[data-testid=chat-card]")!;
        Assert.Null(card.GetAttribute("data-version-url"));
        Assert.Null(card.GetAttribute("data-read-url"));
    }
}
