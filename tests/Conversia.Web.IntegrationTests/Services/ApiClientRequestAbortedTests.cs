using System.Net;
using System.Text;
using Conversia.Application.DTOs.Conversations;
using Conversia.Web.Services;
using Microsoft.AspNetCore.Http;

namespace Conversia.Web.IntegrationTests.Services;

/// <summary>
/// A page's reads stop when the browser goes away (docs/MESSAGING.md, "Inbox"): the client links every read to the current request's
/// <see cref="HttpContext.RequestAborted"/>, so no page passes the token itself. Writes are never cut short that way: a message the API is
/// already sending must not be abandoned halfway because the person closed the tab.
/// </summary>
public class ApiClientRequestAbortedTests
{
    private static readonly Uri ApiBase = new("http://api.test/");

    /// <summary>Answers only once the call is cancelled, or after a long time; records whether it was cancelled.</summary>
    private sealed class HangingHandler : HttpMessageHandler
    {
        public bool Cancelled { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            try
            {
                await Task.Delay(TimeSpan.FromMilliseconds(400), cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }

            return new HttpResponseMessage(HttpStatusCode.Created)
            {
                Content = new StringContent("""{"id":"5b0d0b5e-39a5-4d88-8a2f-3d9b2f0d7e11","direction":"Outbound","type":"text","text":"hola"}""", Encoding.UTF8, "application/json"),
            };
        }
    }

    private static (ApiClient Client, HangingHandler Handler, CancellationTokenSource Aborted) Create()
    {
        var handler = new HangingHandler();
        var aborted = new CancellationTokenSource();
        var accessor = new HttpContextAccessor { HttpContext = new DefaultHttpContext { RequestAborted = aborted.Token } };
        var client = new ApiClient(new HttpClient(handler) { BaseAddress = ApiBase }, httpContextAccessor: accessor);
        return (client, handler, aborted);
    }

    [Fact]
    public async Task A_read_stops_when_the_page_request_is_aborted_without_reporting_an_error()
    {
        var (client, handler, aborted) = Create();
        aborted.CancelAfter(TimeSpan.FromMilliseconds(50));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetConversationAsync("tok", Guid.NewGuid()));

        Assert.True(handler.Cancelled);
    }

    [Fact]
    public async Task A_send_is_not_cut_short_by_an_aborted_page_request()
    {
        var (client, handler, aborted) = Create();
        aborted.Cancel();

        var result = await client.SendMessageAsync("tok", Guid.NewGuid(), new SendMessageRequest { Text = "hola" });

        Assert.False(handler.Cancelled);
        Assert.Equal(ApiResultStatus.Success, result.Status);
    }

    [Fact]
    public async Task Without_a_current_request_a_read_runs_as_before()
    {
        var handler = new HangingHandler();
        var client = new ApiClient(new HttpClient(handler) { BaseAddress = ApiBase }, httpContextAccessor: new HttpContextAccessor());

        await client.GetConversationAsync("tok", Guid.NewGuid()); // what the answer means does not matter here: only that it was awaited

        Assert.False(handler.Cancelled);
    }
}
