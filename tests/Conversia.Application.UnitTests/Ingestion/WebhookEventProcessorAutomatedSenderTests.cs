using Conversia.Application.Assistant;
using Conversia.Application.Ingestion;
using Conversia.Application.Interfaces;
using Conversia.Domain.Entities;
using Conversia.Domain.Enums;
using Conversia.Domain.Interfaces;
using Microsoft.Extensions.Logging.Abstractions;

namespace Conversia.Application.UnitTests.Ingestion;

public class WebhookEventProcessorAutomatedSenderTests
{
    private static readonly DateTime T0 = new(2026, 11, 30, 12, 0, 0, DateTimeKind.Utc);

    [Fact]
    public async Task AutoReplyPhrase_FlagsContact_SkipsCustomerWrote_SetsLlmPendingFalse_AndCountsDiscard()
    {
        var harness = new Harness();
        var result = await harness.ProcessInboundTextAsync("Este es un mensaje automático, no responda a este mensaje");

        Assert.Equal(1, result.MessagesStored);
        Assert.Equal(AutomatedSenderVerdict.Detected, harness.Contact.AutomatedSender);
        Assert.Equal(AutomatedSenderReasons.AutoReplyPhrase, harness.Contact.AutomatedSenderReason);
        Assert.False(harness.Conversation!.LlmPending);
        Assert.Equal(0, harness.Signals.CustomerWroteCalls);
        Assert.Equal(1, harness.Signals.AutomatedSenderDiscardedCalls);
    }

    [Fact]
    public async Task AlreadyAutomatedContact_SkipsCustomerWrote_AndSetsLlmPendingFalse()
    {
        var harness = new Harness();
        harness.Contact.MarkAutomatedSender(T0.AddMinutes(-5));

        await harness.ProcessInboundTextAsync("Hola, quiero información");

        Assert.False(harness.Conversation!.LlmPending);
        Assert.Equal(0, harness.Signals.CustomerWroteCalls);
        Assert.Equal(0, harness.Signals.AutomatedSenderDiscardedCalls);
    }

    [Fact]
    public async Task DismissedContact_WithAutoReplyPhrase_StillArmsAssistant_AndQueuesLlm()
    {
        var harness = new Harness();
        harness.Contact.DismissAutomatedSender(T0.AddMinutes(-5));

        await harness.ProcessInboundTextAsync("Este es un mensaje automático, no responda a este mensaje");

        Assert.Equal(AutomatedSenderVerdict.Dismissed, harness.Contact.AutomatedSender);
        Assert.True(harness.Conversation!.LlmPending);
        Assert.Equal(1, harness.Signals.CustomerWroteCalls);
        Assert.Equal(0, harness.Signals.AutomatedSenderDiscardedCalls);
    }

    [Fact]
    public async Task ImportedHistory_DoesNotFlagContact()
    {
        var harness = new Harness();
        await harness.ProcessInboundTextAsync("Este es un mensaje automático", imported: true);

        Assert.Equal(AutomatedSenderVerdict.None, harness.Contact.AutomatedSender);
        Assert.Equal(0, harness.Signals.AutomatedSenderDiscardedCalls);
    }

    private sealed class Harness
    {
        private readonly Guid _tenantId = Guid.NewGuid();
        private readonly WhatsAppChannel _channel;
        private readonly InMemoryMessageRepository _messages = new();
        private readonly InMemoryConversationRepository _conversations = new();
        private readonly InMemoryContactRepository _contacts;
        public FakeAssistantSignals Signals { get; } = new();
        public Contact Contact { get; }
        public Conversation? Conversation => _conversations.LastAdded;

        public Harness()
        {
            (_channel, _) = WhatsAppChannel.Create(_tenantId, Guid.NewGuid(), "+573001112233", "pn-1");
            _channel.EnableHistoryImport(Guid.NewGuid(), T0, analyzeWithAi: true);
            Contact = Contact.Create(_tenantId, "573009998877", "Bot", T0.AddDays(-1));
            _contacts = new InMemoryContactRepository(Contact);
        }

        public Task<WebhookProcessingResult> ProcessInboundTextAsync(string text, bool imported = false)
        {
            var template = imported
                ? """{"entry":[{"changes":[{"field":"history","value":{"metadata":{"phone_number_id":"pn-1"},"history":[{"threads":[{"id":"573009998877","messages":[{"from":"573009998877","id":"wamid.1","timestamp":"1796040000","type":"text","text":{"body":"__TEXT__"}}]}]}]}}]}]}"""
                : """{"entry":[{"changes":[{"field":"messages","value":{"metadata":{"phone_number_id":"pn-1"},"contacts":[{"wa_id":"573009998877","profile":{"name":"Bot"}}],"messages":[{"from":"573009998877","id":"wamid.1","timestamp":"1796040000","type":"text","text":{"body":"__TEXT__"}}]}}]}]}""";
            var payload = template.Replace("__TEXT__", text);

            var ev = WebhookEvent.Receive(_tenantId, _channel.Id, new byte[32], payload, T0);
            var processor = new WebhookEventProcessor(
                new InMemoryChannelRepository(_channel),
                _contacts,
                _conversations,
                _messages,
                new FakeTimeProvider(T0),
                new WebhookIngestionLimits(100, 100),
                NullLogger<WebhookEventProcessor>.Instance,
                assistant: Signals);
            return processor.ProcessAsync(ev);
        }
    }

    private sealed class FakeTimeProvider(DateTime utcNow) : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(utcNow, TimeSpan.Zero);
    }

    private sealed class FakeAssistantSignals : IAssistantSignals
    {
        public int CustomerWroteCalls { get; private set; }
        public int AutomatedSenderDiscardedCalls { get; private set; }

        public Task CustomerWroteAsync(Conversation conversation, WhatsAppChannel channel, DateTime now, IReadOnlyList<string?> texts, CancellationToken cancellationToken = default)
        {
            CustomerWroteCalls++;
            return Task.CompletedTask;
        }

        public Task HumanWroteAsync(Conversation conversation, DateTime now, IReadOnlyList<string?>? echoTexts = null, CancellationToken cancellationToken = default)
            => Task.CompletedTask;

        public Task<IReadOnlyList<string>> GetAutomatedSenderPhrasesAsync(CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<string>>([]);

        public Task CountAutomatedSenderDiscardedAsync(Conversation conversation, DateTime now, CancellationToken cancellationToken = default)
        {
            AutomatedSenderDiscardedCalls++;
            return Task.CompletedTask;
        }
    }

    private sealed class InMemoryChannelRepository(WhatsAppChannel channel) : IWhatsAppChannelRepository
    {
        public Task<WhatsAppChannel?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<WhatsAppChannel?>(id == channel.Id ? channel : null);
        public Task<WhatsAppChannel?> GetByPhoneNumberIdAsync(string phoneNumberId, CancellationToken cancellationToken = default) => Task.FromResult<WhatsAppChannel?>(channel);
        public Task<WhatsAppChannel?> GetByWebhookTokenAsync(string webhookToken, CancellationToken cancellationToken = default) => Task.FromResult<WhatsAppChannel?>(null);
        public Task<WhatsAppChannel?> GetForUpdateAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<WhatsAppChannel?>(channel);
        public Task<IReadOnlyList<WhatsAppChannel>> ListByTenantAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<WhatsAppChannel>>([channel]);
        public Task<IReadOnlyList<WhatsAppChannel>> ListByBranchAsync(Guid branchId, CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<WhatsAppChannel>>([channel]);
        public Task<IReadOnlyList<WhatsAppChannel>> ListAsync(CancellationToken cancellationToken = default) => Task.FromResult<IReadOnlyList<WhatsAppChannel>>([channel]);
        public Task<(int Registered, int Active)> CountAsync(CancellationToken cancellationToken = default) => Task.FromResult((1, 1));
        public Task<WhatsAppChannel?> GetByChannelKeyAsync(string channelKey, CancellationToken cancellationToken = default) => Task.FromResult<WhatsAppChannel?>(null);
        public Task AddAsync(WhatsAppChannel c, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateAsync(WhatsAppChannel c, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class InMemoryContactRepository(Contact contact) : IContactRepository
    {
        public Task<Contact?> GetByWaIdAsync(string waId, CancellationToken cancellationToken = default) => Task.FromResult<Contact?>(waId == contact.WaId ? contact : null);
        public Task<Contact?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<Contact?>(id == contact.Id ? contact : null);
        public Task<Contact?> GetByIdForUpdateAsync(Guid id, CancellationToken cancellationToken = default) => GetByIdAsync(id, cancellationToken);
        public Task AddAsync(Contact c, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task UpdateAsync(Contact c, CancellationToken cancellationToken = default) => Task.CompletedTask;
    }

    private sealed class InMemoryConversationRepository : IConversationRepository
    {
        public Conversation? LastAdded { get; private set; }
        public Task<Conversation?> FindOpenAsync(Guid contactId, Guid channelId, CancellationToken cancellationToken = default) => Task.FromResult<Conversation?>(null);
        public Task<Conversation?> FindImportedAsync(Guid contactId, Guid channelId, CancellationToken cancellationToken = default) => Task.FromResult<Conversation?>(null);
        public Task AddAsync(Conversation conversation, Opportunity opportunity, CancellationToken cancellationToken = default)
        {
            LastAdded = conversation;
            return Task.CompletedTask;
        }
        public Task UpdateAsync(Conversation conversation, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<Conversation?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default) => Task.FromResult<Conversation?>(null);
        public Task<bool> ChangeSerializedWithIngestionAsync(Guid tenantId, Guid conversationId, Func<Conversation, Task> change, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<Opportunity?> ChangeOpportunityAsync(Guid conversationId, Action<Conversation, Opportunity> change, CancellationToken cancellationToken = default) => Task.FromResult<Opportunity?>(null);
    }

    private sealed class InMemoryMessageRepository : IMessageRepository, IRecentMessageReader
    {
        private readonly List<Message> _items = [];
        public Task<bool> ExistsAsync(Guid channelId, string providerMessageId, CancellationToken cancellationToken = default) => Task.FromResult(false);
        public Task<Message?> FindAsync(Guid channelId, string providerMessageId, CancellationToken cancellationToken = default) => Task.FromResult<Message?>(null);
        public Task<Message?> GetInConversationAsync(Guid conversationId, Guid messageId, CancellationToken cancellationToken = default) => Task.FromResult<Message?>(null);
        public Task AddAsync(Message message, CancellationToken cancellationToken = default)
        {
            _items.Add(message);
            return Task.CompletedTask;
        }
        public Task UpdateAsync(Message message, CancellationToken cancellationToken = default) => Task.CompletedTask;
        public Task<IReadOnlyList<(MessageDirection Direction, DateTime SentAt)>> ListTimesAsync(Guid conversationId, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<(MessageDirection, DateTime)>>(_items.Where(m => m.ConversationId == conversationId).Select(m => (m.Direction, m.SentAt)).ToList());
        public Task<(string ProviderMessageId, DateTime SentAt)?> GetLastInboundAsync(Guid conversationId, CancellationToken cancellationToken = default) => Task.FromResult<(string, DateTime)?>(null);
        public Task<IReadOnlyList<DetectorMessage>> ListRecentAsync(Guid conversationId, int take, CancellationToken cancellationToken = default)
            => Task.FromResult<IReadOnlyList<DetectorMessage>>(_items.Where(m => m.ConversationId == conversationId).OrderBy(m => m.SentAt).TakeLast(take).Select(m => new DetectorMessage(m.Direction == MessageDirection.Inbound, m.Type, m.Text, m.SentAt)).ToList());
    }
}
