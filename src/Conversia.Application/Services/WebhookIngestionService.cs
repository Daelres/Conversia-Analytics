using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Conversia.Application.Exceptions;
using Conversia.Application.Interfaces;
using Conversia.Domain.Entities;
using Conversia.Domain.Interfaces;

namespace Conversia.Application.Services;

public class WebhookIngestionService : IWebhookIngestionService
{
    private readonly IWhatsAppChannelRepository _channels;
    private readonly IWebhookEventRepository _events;
    private readonly ITenantContext _tenantContext;
    private readonly TimeProvider _timeProvider;

    public WebhookIngestionService(
        IWhatsAppChannelRepository channels, IWebhookEventRepository events, ITenantContext tenantContext, TimeProvider timeProvider)
    {
        _channels = channels;
        _events = events;
        _tenantContext = tenantContext;
        _timeProvider = timeProvider;
    }

    public async Task<WebhookChannelAccess?> AuthenticateAsync(string channelKey, string? secret, CancellationToken cancellationToken = default)
    {
        if (!WhatsAppChannel.IsWellFormedChannelKey(channelKey))
        {
            return null;
        }

        var channel = await _channels.GetByChannelKeyAsync(channelKey, cancellationToken);
        if (channel is null || !channel.IsActive || !channel.VerifyWebhookSecret(secret))
        {
            return null;
        }

        // The webhook has no JWT: the authenticated channel is what says whose data this request may touch.
        _tenantContext.SetTenant(channel.TenantId);
        return new WebhookChannelAccess(channel.Id, channel.TenantId, HistoryImportEnabled: channel.HistoryImportEnabled);
    }

    public async Task<WebhookStoreResult> StoreAsync(WebhookChannelAccess channel, ReadOnlyMemory<byte> body, CancellationToken cancellationToken = default)
    {
        if (!IsStorableJsonObject(body.Span))
        {
            return WebhookStoreResult.InvalidPayload;
        }

        // What may be kept of the raw body (docs/WEBHOOKS.md, "Coexistence"): the address book and a history the channel does not import are
        // reduced to counts, and an imported history is split into bounded deliveries. Untouched deliveries keep their bytes and hash.
        var text = Encoding.UTF8.GetString(body.Span);
        var importsHistory = text.Contains("\"history\"", StringComparison.Ordinal)
                             && (await _channels.GetByIdAsync(channel.ChannelId, cancellationToken))?.HistoryImportEnabled == true;
        // Delivery receipts alone are only counted (docs/WEBHOOKS.md), so only their count is kept, not the customer's number. Their event keeps
        // the hash of the body as received: a retry is still a duplicate, and two different receipts with the same count are still two events.
        var receiptsOnly = StatusOnlyReduction(text);
        var parts = receiptsOnly is not null
            ? [receiptsOnly]
            : text.Contains("\"smb_app_state_sync\"", StringComparison.Ordinal) || text.Contains("\"history\"", StringComparison.Ordinal)
                ? Ingestion.WebhookPayloadRewriter.Rewrite(text, importsHistory)
                : [text];

        var stored = false;
        try
        {
            foreach (var part in parts)
            {
                var hash = ReferenceEquals(part, text) || ReferenceEquals(part, receiptsOnly)
                    ? SHA256.HashData(body.Span)
                    : SHA256.HashData(Encoding.UTF8.GetBytes(part));
                var webhookEvent = WebhookEvent.Receive(
                    channel.TenantId, channel.ChannelId, hash, part, _timeProvider.GetUtcNow().UtcDateTime, channel.IsSandbox);
                stored |= await _events.AddIfNewAsync(webhookEvent, cancellationToken);
            }

            return stored ? WebhookStoreResult.Stored : WebhookStoreResult.Duplicate;
        }
        catch (InvalidWebhookPayloadException)
        {
            return WebhookStoreResult.InvalidPayload;
        }
    }

    // The keys a value of delivery receipts may carry besides them; anything else (messages, contacts, echoes, ...) keeps the body untouched.
    private static readonly HashSet<string> ReceiptValueKeys = ["statuses", "messaging_product", "metadata"];

    /// <summary>
    /// The reduced body of a delivery that carries nothing but receipts (every change's value has a non-empty <c>statuses</c> and no other
    /// content), or null for any other delivery. The reduction keeps one empty object per receipt, so the parser counts them as before, and
    /// nothing else: no message id, no recipient number, no pricing.
    /// </summary>
    private static string? StatusOnlyReduction(string text)
    {
        if (!text.Contains("\"statuses\"", StringComparison.Ordinal))
        {
            return null;
        }

        JsonNode? root;
        try
        {
            root = JsonNode.Parse(text, documentOptions: new JsonDocumentOptions { MaxDepth = 64 });
        }
        catch (JsonException)
        {
            return null;
        }

        if (root is not JsonObject envelope || envelope["entry"] is not JsonArray { Count: > 0 } entries)
        {
            return null;
        }

        var reducedEntries = new JsonArray();
        foreach (var entry in entries)
        {
            if (entry is not JsonObject { } entryObject || entryObject["changes"] is not JsonArray { Count: > 0 } changes)
            {
                return null;
            }

            var reducedChanges = new JsonArray();
            foreach (var change in changes)
            {
                if (change is not JsonObject { } changeObject || changeObject["value"] is not JsonObject value
                    || value["statuses"] is not JsonArray { Count: > 0 } statuses || value.Any(p => !ReceiptValueKeys.Contains(p.Key)))
                {
                    return null;
                }

                reducedChanges.Add(new JsonObject
                {
                    ["field"] = changeObject["field"]?.DeepClone(),
                    ["value"] = new JsonObject
                    {
                        ["redacted"] = "statuses",
                        ["statuses"] = new JsonArray(statuses.Select(_ => (JsonNode)new JsonObject()).ToArray()),
                    },
                });
            }

            reducedEntries.Add(new JsonObject { ["changes"] = reducedChanges });
        }

        return new JsonObject { ["object"] = envelope["object"]?.DeepClone(), ["entry"] = reducedEntries }.ToJsonString();
    }

    // Validation only: the body is a well-formed JSON object whose strings PostgreSQL jsonb can store. Nothing is read out of it here.
    // Raw (unescaped) characters cannot be a problem; an escape can: \u0000, or a surrogate escape without its pair (\ud800). They are found by
    // reading the escaped strings, so a customer typing the characters "\u0000" (an escaped backslash) is not mistaken for one.
    private static bool IsStorableJsonObject(ReadOnlySpan<byte> body)
    {
        if (body.IsEmpty)
        {
            return false;
        }

        try
        {
            var reader = new Utf8JsonReader(body, new JsonReaderOptions { MaxDepth = 64 });
            if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            {
                return false;
            }

            var depth = 1;
            while (depth > 0 && reader.Read())
            {
                switch (reader.TokenType)
                {
                    case JsonTokenType.StartObject or JsonTokenType.StartArray:
                        depth++;
                        break;
                    case JsonTokenType.EndObject or JsonTokenType.EndArray:
                        depth--;
                        break;
                    case JsonTokenType.String or JsonTokenType.PropertyName when reader.ValueIsEscaped && !IsStorableText(reader):
                        return false;
                }
            }

            return depth == 0 && !reader.Read(); // nothing but whitespace after the object
        }
        catch (JsonException)
        {
            return false;
        }
    }

    private static bool IsStorableText(Utf8JsonReader reader)
    {
        string text;
        try
        {
            text = reader.GetString()!;
        }
        catch (InvalidOperationException)
        {
            return false; // the escapes do not form valid UTF-16
        }

        for (var i = 0; i < text.Length; i++)
        {
            var c = text[i];
            if (c == '\0' || char.IsLowSurrogate(c))
            {
                return false;
            }

            if (char.IsHighSurrogate(c))
            {
                if (i + 1 >= text.Length || !char.IsLowSurrogate(text[i + 1]))
                {
                    return false;
                }

                i++;
            }
        }

        return true;
    }
}
