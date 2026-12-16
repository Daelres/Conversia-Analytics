using System.Net;
using System.Net.Http.Headers;
using Conversia.Application.DTOs.Conversations;
using Conversia.Web.IntegrationTests.Infrastructure;

namespace Conversia.Web.IntegrationTests.Conversations;

/// <summary>
/// Media in the conversation page (docs/MESSAGING.md, "Media"): images inline, audio and video players, document links, the state of a file
/// that is not stored, the Web's pass-through of the file (the browser never talks to the API or the store) and the attachment composer.
/// Against a stand-in API; the bytes are synthetic.
/// </summary>
public class ConversationMediaWebTests
{
    private static readonly Guid Conversation = ConversationsStub.Won;

    /// <summary>An open conversation of the stub (the composers are offered).</summary>
    private static readonly Guid Open = ConversationsStub.Manual;
    private static readonly byte[] Pdf = "%PDF-1.4\nsintetico\n%%EOF\n"u8.ToArray();

    private static MessageResponse Media(string type, string status, string? contentType = null, string direction = "Inbound", string? text = null)
        => new()
        {
            Id = Guid.NewGuid(), Direction = direction, Type = type, Text = text, SentAt = DateTime.UtcNow.AddMinutes(-5),
            Attachment = new MessageAttachmentResponse { Status = status, Kind = type, ContentType = contentType, SizeBytes = contentType is null ? null : 1234 },
        };

    private static ConversationsHarness With(params MessageResponse[] messages) => ConversationsHarness.Create(configure: stub => stub.Messages = messages);

    private static string FileUrl(Guid messageId) => $"/conversaciones/{Conversation}/adjuntos/{messageId}";

    [Fact]
    public async Task AStoredImage_IsShownInline_ThroughTheWeb_WithBoundedSize()
    {
        var image = Media("image", "stored", "image/jpeg", text: "Así quedó");
        using var harness = With(image);

        var page = (await harness.OpenAsync($"/conversaciones/{Conversation}")).ShouldBe(HttpStatusCode.OK);

        var img = Assert.Single(page.Select("[data-testid=chat-media] img"));
        Assert.Equal(FileUrl(image.Id), img.GetAttribute("src"));
        Assert.Equal("lazy", img.GetAttribute("loading"));
        Assert.Contains("chat__image", img.ClassName);
        Assert.False(string.IsNullOrEmpty(img.GetAttribute("alt")));
        Assert.Contains("Así quedó", page.Text);
    }

    [Theory]
    [InlineData("audio", "audio/ogg", "audio")]
    [InlineData("video", "video/mp4", "video")]
    public async Task AudioAndVideo_GetAPlayer_ThatLoadsNothingUntilPlayed(string type, string contentType, string element)
    {
        var media = Media(type, "stored", contentType);
        using var harness = With(media);

        var page = await harness.OpenAsync($"/conversaciones/{Conversation}");

        var player = Assert.Single(page.Select($"[data-testid=chat-media] {element}"));
        Assert.True(player.HasAttribute("controls"));
        Assert.Equal("none", player.GetAttribute("preload"));
        Assert.Equal(FileUrl(media.Id), player.QuerySelector("source")!.GetAttribute("src"));
    }

    [Fact]
    public async Task ADocument_IsALinkToDownload_NotShown()
    {
        var document = Media("document", "stored", "application/pdf");
        using var harness = With(document);

        var page = await harness.OpenAsync($"/conversaciones/{Conversation}");

        var link = Assert.Single(page.Select("[data-testid=chat-media] a"));
        Assert.Equal(FileUrl(document.Id), link.GetAttribute("href"));
        Assert.True(link.HasAttribute("download"));
        Assert.Contains("PDF", link.TextContent);
        Assert.Empty(page.Select("[data-testid=chat-media] img, [data-testid=chat-media] iframe, [data-testid=chat-media] object"));
    }

    [Theory]
    [InlineData("pending", "Descargando")]
    [InlineData("too_large", "demasiado grande")]
    [InlineData("blocked", "no está permitido")]
    [InlineData("expired", "ya no está disponible")]
    [InlineData("failed", "No se pudo descargar")]
    [InlineData("purged", "se eliminó")]
    public async Task AFileThatIsNotStored_SaysWhy_AndLinksToNothing(string status, string words)
    {
        using var harness = With(Media("image", status));

        var page = await harness.OpenAsync($"/conversaciones/{Conversation}");

        var media = Assert.Single(page.Select("[data-testid=chat-media]"));
        Assert.Equal(status, media.GetAttribute("data-status"));
        Assert.Contains(words, media.TextContent, StringComparison.OrdinalIgnoreCase);
        Assert.Empty(media.QuerySelectorAll("a, img, audio, video"));
    }

    [Fact]
    public async Task TheFile_IsPassedThrough_WithTheApisSafeHeaders_AndTheRange()
    {
        var document = Media("document", "stored", "application/pdf");
        using var harness = With(document);
        harness.Stub.Overrides[$"GET /api/conversations/{Conversation}/messages/{document.Id}/media"] = request =>
        {
            var response = new HttpResponseMessage(request.Header("Range") is null ? HttpStatusCode.OK : HttpStatusCode.PartialContent) { Content = new ByteArrayContent(Pdf) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            response.Content.Headers.ContentDisposition = new ContentDispositionHeaderValue("attachment") { FileName = "documento.pdf" };
            response.Headers.AcceptRanges.Add("bytes");
            return response;
        };
        using var session = await harness.SignInAsync();

        var (file, bytes) = await session.GetFileAsync(FileUrl(document.Id));

        Assert.Equal(HttpStatusCode.OK, file.StatusCode);
        Assert.Equal(Pdf, bytes);
        Assert.StartsWith("application/pdf", file.Header("Content-Type"));
        Assert.StartsWith("attachment", file.Header("Content-Disposition"));
        Assert.Equal("nosniff", file.Header("X-Content-Type-Options"));
        Assert.Contains("sandbox", file.Header("Content-Security-Policy"));
        Assert.DoesNotContain("public", file.Header("Cache-Control") ?? string.Empty);
        var call = Assert.Single(harness.Backend.DataRequests, r => r.Path.EndsWith("/media", StringComparison.Ordinal));
        Assert.StartsWith("Bearer ", call.Header("Authorization"));
    }

    /// <summary>A body that sends its first bytes and then never another one (nor ends), until it is cancelled.</summary>
    private sealed class StallingStream(byte[] first) : Stream
    {
        private bool _sent;

        public bool Cancelled { get; private set; }

        public override async ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (!_sent)
            {
                _sent = true;
                first.CopyTo(buffer);
                return first.Length;
            }

            try
            {
                await Task.Delay(Timeout.Infinite, cancellationToken);
            }
            catch (OperationCanceledException)
            {
                Cancelled = true;
                throw;
            }

            return 0;
        }

        public override Task<int> ReadAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken)
            => ReadAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => throw new NotSupportedException(); set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public async Task AFileWhoseBodyStalls_IsCutOff_AfterTheIdleLimit_InsteadOfHangingForever()
    {
        var document = Media("document", "stored", "application/pdf");
        var stalled = new StallingStream(Pdf[..4]);
        using var harness = ConversationsHarness.Create(configure: stub => stub.Messages = [document], settings: [("Api:TimeoutSeconds", "1")]);
        harness.Stub.Overrides[$"GET /api/conversations/{Conversation}/messages/{document.Id}/media"] = _ =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK) { Content = new StreamContent(stalled) };
            response.Content.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
            response.Content.Headers.ContentLength = Pdf.Length;
            return response;
        };
        using var session = await harness.SignInAsync();

        var download = Task.Run(async () =>
        {
            try
            {
                await session.GetFileAsync(FileUrl(document.Id));
            }
            catch (Exception)
            {
                // A body cut short is an error for the browser too: what matters is that it ends.
            }
        });

        var finished = await Task.WhenAny(download, Task.Delay(TimeSpan.FromSeconds(15)));
        Assert.Same(download, finished);
        Assert.True(stalled.Cancelled);
    }

    [Fact]
    public async Task AFileTheApiDoesNotHave_IsA404()
    {
        using var harness = With();
        var unknown = Guid.NewGuid();
        harness.Stub.Overrides[$"GET /api/conversations/{Conversation}/messages/{unknown}/media"] = _ => FakeBackend.Raw(HttpStatusCode.NotFound, null);
        using var session = await harness.SignInAsync();

        var (file, _) = await session.GetFileAsync(FileUrl(unknown));

        Assert.Equal(HttpStatusCode.NotFound, file.StatusCode);
    }

    [Fact]
    public async Task WithoutASession_TheFileIsNotServed()
    {
        using var harness = With();
        using var anonymous = harness.Host.NewSession();

        var (file, _) = await anonymous.GetFileAsync(FileUrl(Guid.NewGuid()));

        Assert.NotEqual(HttpStatusCode.OK, file.StatusCode);
        Assert.DoesNotContain(harness.Backend.DataRequests, r => r.Path.EndsWith("/media", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TheAttachmentComposer_IsAMultipartForm_ForImagesAndDocuments()
    {
        using var harness = With();

        var page = await harness.OpenAsync($"/conversaciones/{Open}");

        var form = page.FindForm(f => f.GetAttribute("data-testid") == "attachment-form", "attachment form");
        Assert.Equal("multipart/form-data", form.GetAttribute("enctype"));
        Assert.EndsWith($"/conversaciones/{Open}/adjuntar", form.GetAttribute("action"));
        var input = page.Document.QuerySelector("input[type=file][form=attachment-form]")!;
        Assert.NotNull(input);
        Assert.Contains("image/jpeg", input.GetAttribute("accept"));
        Assert.Contains("application/pdf", input.GetAttribute("accept"));
        Assert.NotNull(form.QuerySelector("input[name=__RequestVerificationToken]"));
        Assert.Empty(page.Select("[data-testid=attachment-composer] script")); // no inline script: the CSP of the pages stays as it is
    }

    [Fact]
    public async Task TheConversationPage_HasOneComposerCard_WithMessageFormAndFileInput_AndSiblingAttachmentForm()
    {
        using var harness = With();

        var page = await harness.OpenAsync($"/conversaciones/{Open}");

        Assert.Null(page.Document.GetElementById("adjuntar"));
        var composer = Assert.Single(page.Select("[data-testid=composer]"));
        var messageForm = Assert.Single(composer.QuerySelectorAll("[data-testid=composer-form]"));
        var fileInput = Assert.Single(composer.QuerySelectorAll("input[type=file]"));
        Assert.Equal("attachment-form", fileInput.GetAttribute("form"));
        var attachmentForm = Assert.Single(composer.QuerySelectorAll("[data-testid=attachment-form]"));
        Assert.Null(messageForm.QuerySelector("[data-testid=attachment-form]"));
        Assert.Null(attachmentForm.QuerySelector("[data-testid=composer-form]"));
    }

    [Fact]
    public async Task WithoutJavaScript_TheFileHasItsOwnCaptionField_AndTheMessageButtonSaysItSendsOnlyText()
    {
        using var harness = With();

        var page = await harness.OpenAsync($"/conversaciones/{Open}");

        var composer = Assert.Single(page.Select("[data-testid=composer]"));
        var captions = composer.QuerySelectorAll("input[name=caption]");
        var caption = Assert.Single(captions);
        Assert.Equal("attachment-form", caption.GetAttribute("form"));
        Assert.Equal("1024", caption.GetAttribute("maxlength"));
        Assert.Equal("attachment-form", composer.QuerySelector("[data-testid=attachment-submit]")!.GetAttribute("form"));
        Assert.Contains("solo el texto", composer.TextContent);
    }

    [Fact]
    public async Task InAClosed24HourWindow_TheFileInputIsNotRendered()
    {
        using var harness = ConversationsHarness.Create(configure: stub => stub.WindowOpen = false);

        var page = await harness.OpenAsync($"/conversaciones/{Open}");

        Assert.Empty(page.Select("input[type=file]"));
        Assert.Empty(page.Select("[data-testid=attachment-submit]"));
    }

    [Fact]
    public async Task ASandboxConversation_ShowsTheCustomerAttachmentForm_InsideTheCustomerComposerCard()
    {
        using var harness = With();
        harness.Stub.Overrides["GET /api/users/me"] = _ => FakeBackend.Answer(HttpStatusCode.OK, new Conversia.Application.DTOs.Users.UserProfileResponse
        {
            UserId = Guid.NewGuid(), TenantId = Guid.NewGuid(), IsOwner = true,
            Permissions = Enum.GetValues<Conversia.Domain.Enums.Permission>(),
            TenantSandboxMode = true,
        });
        harness.Stub.Overrides[$"GET /api/conversations/{Open}"] = _ => FakeBackend.Answer(HttpStatusCode.OK, new ConversationDetailResponse
        {
            Id = Open, Contact = new() { Id = Guid.NewGuid(), WaId = "573009990005" },
            BranchId = ConversationsStub.Centro, BranchName = "Centro", Source = "Ads", Status = "Open",
            StartedAt = DateTime.UtcNow.AddHours(-2), LastMessageAt = DateTime.UtcNow.AddMinutes(-10),
            LastInboundAt = DateTime.UtcNow.AddMinutes(-10), WindowOpen = true, IsSandbox = true,
            Channel = new ConversationChannelState { IsActive = true, HasProviderApiKey = false, ProviderEnvironment = "Production" },
            Opportunity = new() { Stage = "InFollowUp", StageSource = "Auto" },
            Messages = [],
        });

        var page = await harness.OpenAsync($"/conversaciones/{Open}");

        var customerComposer = Assert.Single(page.Select("[data-testid=customer-composer]"));
        var customerMessageForm = Assert.Single(customerComposer.QuerySelectorAll("[data-testid=customer-composer-form]"));
        var customerAttachmentForm = Assert.Single(customerComposer.QuerySelectorAll("[data-testid=customer-attachment-form]"));
        Assert.NotNull(customerAttachmentForm.QuerySelector("[data-testid=customer-attachment-submit]"));
        Assert.Null(customerMessageForm.QuerySelector("[data-testid=customer-attachment-form]"));
        Assert.Null(customerAttachmentForm.QuerySelector("[data-testid=customer-composer-form]"));
    }

    [Fact]
    public async Task SendingAnAttachment_PostsItToTheApi_WithoutTheFileName_AndSaysItWasSent()
    {
        using var harness = With();
        harness.Stub.Overrides[$"POST /api/conversations/{Open}/media-messages"] = _ => FakeBackend.Answer(HttpStatusCode.Created, Media("document", "stored", "application/pdf", "Outbound"));
        using var session = await harness.SignInAsync();
        var page = await session.GetAsync($"/conversaciones/{Open}");
        var token = page.FindForm(f => f.GetAttribute("data-testid") == "attachment-form", "attachment form")
            .QuerySelector("input[name=__RequestVerificationToken]")!.GetAttribute("value")!;

        using var form = new MultipartFormDataContent
        {
            { new StringContent(token), "__RequestVerificationToken" },
            { new StringContent("Tu cotización"), "caption" },
        };
        var file = new ByteArrayContent(Pdf);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/pdf");
        form.Add(file, "file", "cotizacion-laura-3005550101.pdf");
        var answer = await session.PostRawAsync($"/conversaciones/{Open}/adjuntar", form);

        Assert.True(answer.IsRedirect, answer.Status.ToString());
        var call = Assert.Single(harness.Backend.DataRequests, r => r.Path.EndsWith("/media-messages", StringComparison.Ordinal));
        Assert.Contains("Tu cotización", call.Body);
        Assert.DoesNotContain("cotizacion-laura", call.Body);
        var after = await session.FollowAsync(answer);
        Assert.Contains("El archivo se envió", after.Text);
    }

    [Fact]
    public async Task ARefusedAttachment_HasItsOwnWording()
    {
        using var harness = With();
        harness.Stub.Overrides[$"POST /api/conversations/{Open}/media-messages"] = _ => FakeBackend.Raw(HttpStatusCode.UnsupportedMediaType, """{"title":"x","status":415,"detail":"x","code":"media_type_not_allowed"}""");
        using var session = await harness.SignInAsync();
        var page = await session.GetAsync($"/conversaciones/{Open}");
        var token = page.FindForm(f => f.GetAttribute("data-testid") == "attachment-form", "attachment form")
            .QuerySelector("input[name=__RequestVerificationToken]")!.GetAttribute("value")!;
        using var form = new MultipartFormDataContent { { new StringContent(token), "__RequestVerificationToken" }, { new ByteArrayContent([1, 2, 3]), "file", "x.bin" } };

        var after = await session.FollowAsync(await session.PostRawAsync($"/conversaciones/{Open}/adjuntar", form));

        Assert.Contains("solo se admiten imágenes JPEG o PNG", after.Text);
    }
}
