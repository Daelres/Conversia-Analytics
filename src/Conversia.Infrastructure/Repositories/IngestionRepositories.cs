using Conversia.Application.Exceptions;
using Conversia.Application.Assistant;
using Conversia.Application.Interfaces;
using Conversia.Domain.Entities;
using Conversia.Domain.Enums;
using Conversia.Domain.Interfaces;
using Conversia.Infrastructure.Configuration;
using Conversia.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Conversia.Infrastructure.Repositories;

// Every query is scoped to the current tenant by the global query filter of each entity; none repeats a TenantId predicate.

public class WebhookEventRepository(ApplicationDbContext dbContext, TimeProvider timeProvider) : IWebhookEventRepository
{
    public async Task<bool> AddIfNewAsync(WebhookEvent webhookEvent, CancellationToken cancellationToken = default)
    {
        // INSERT ... ON CONFLICT DO NOTHING: the provider re-sending the same body is routine, so it must not be an exception (and with it an
        // error log line that can quote the payload). The unique (ChannelId, BodyHash) index is still the arbiter of concurrent deliveries.
        // The audit date is stamped here because this path does not go through SaveChanges.
        var createdAt = DatabaseTime.Truncate(timeProvider.GetUtcNow().UtcDateTime);
        var status = webhookEvent.Status.ToString();

        try
        {
            var inserted = await dbContext.Database.ExecuteSqlAsync($"""
                INSERT INTO "WebhookEvents"
                    ("Id", "TenantId", "ChannelId", "BodyHash", "RawPayload", "ReceivedAt", "Status", "Attempts", "NextAttemptAt", "CreatedAt", "IsSandbox")
                VALUES
                    ({webhookEvent.Id}, {webhookEvent.TenantId}, {webhookEvent.ChannelId}, {webhookEvent.BodyHash}, {webhookEvent.RawPayload}::jsonb,
                     {webhookEvent.ReceivedAt}, {status}, {webhookEvent.Attempts}, {webhookEvent.NextAttemptAt}, {createdAt}, {webhookEvent.IsSandbox})
                ON CONFLICT ("ChannelId", "BodyHash") DO NOTHING
                """, cancellationToken);
            return inserted > 0;
        }
        catch (PostgresException ex) when (ex.SqlState.StartsWith("22", StringComparison.Ordinal))
        {
            // SQLSTATE class 22 (data exception): JSON that jsonb cannot hold. The service already refuses what it can recognize, so this is the backstop.
            throw new InvalidWebhookPayloadException();
        }
    }
}

public class ContactRepository(ApplicationDbContext dbContext) : IContactRepository
{
    public Task<Contact?> GetByWaIdAsync(string waId, CancellationToken cancellationToken = default)
        => dbContext.Contacts.FirstOrDefaultAsync(c => c.WaId == waId, cancellationToken);

    public Task<Contact?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
        => dbContext.Contacts.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

    public Task<Contact?> GetByIdForUpdateAsync(Guid id, CancellationToken cancellationToken = default)
        => dbContext.Contacts.FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

    public async Task AddAsync(Contact contact, CancellationToken cancellationToken = default)
    {
        await dbContext.Contacts.AddAsync(contact, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public Task UpdateAsync(Contact contact, CancellationToken cancellationToken = default)
        => dbContext.SaveChangesAsync(cancellationToken);
}

public class ConversationRepository(ApplicationDbContext dbContext, MessageSendingOptions sendingOptions) : IConversationRepository
{
    public async Task<Conversation?> FindOpenAsync(Guid contactId, Guid channelId, CancellationToken cancellationToken = default)
    {
        // FOR UPDATE: held until the caller's transaction ends (the worker processes a delivery in one). The close-by-inactivity job takes the
        // same lock (SKIP LOCKED), so a conversation that receives a message is never closed underneath it. If the job got there first, the
        // locked row no longer satisfies Status = 'Open' once this waits for it, and the caller opens a new conversation.
        var found = await dbContext.Conversations
            .FromSql($"""
                SELECT * FROM "Conversations"
                WHERE "ContactId" = {contactId} AND "ChannelId" = {channelId} AND "Status" = 'Open'
                FOR UPDATE
                """)
            .ToListAsync(cancellationToken);
        return found.FirstOrDefault();
    }

    public async Task<Conversation?> FindImportedAsync(Guid contactId, Guid channelId, CancellationToken cancellationToken = default)
    {
        var found = await dbContext.Conversations
            .FromSql($"""
                SELECT * FROM "Conversations"
                WHERE "ContactId" = {contactId} AND "ChannelId" = {channelId} AND "IsImported"
                ORDER BY "StartedAt" DESC
                LIMIT 1
                FOR UPDATE
                """)
            .ToListAsync(cancellationToken);
        return found.FirstOrDefault();
    }

    public async Task AddAsync(Conversation conversation, Opportunity opportunity, CancellationToken cancellationToken = default)
    {
        await dbContext.Conversations.AddAsync(conversation, cancellationToken);
        await dbContext.Opportunities.AddAsync(opportunity, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public Task UpdateAsync(Conversation conversation, CancellationToken cancellationToken = default)
        => dbContext.SaveChangesAsync(cancellationToken);

    public Task<Conversation?> GetByIdAsync(Guid id, CancellationToken cancellationToken = default)
        => dbContext.Conversations.AsNoTracking().FirstOrDefaultAsync(c => c.Id == id, cancellationToken);

    public async Task<bool> ChangeSerializedWithIngestionAsync(
        Guid tenantId, Guid conversationId, Func<Conversation, Task> change, CancellationToken cancellationToken = default)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // The caller usually cannot be cancelled (the message it records has already been sent), so the database bounds the work: every
        // statement, every lock wait and the idle time. A limit that is hit throws, and nothing of the transaction is kept.
        await TransactionTimeouts.SetLocalAsync(dbContext, sendingOptions.RecordTimeout, sendingOptions.RecordTimeout, cancellationToken);

        // Tenant lock first, conversation row second: the order ingestion uses, so this queues behind a delivery of the tenant (or the
        // delivery defers to it) and the two never hold one lock while waiting for the other.
        await TenantIngestionLock.AcquireAsync(dbContext, tenantId, cancellationToken);

        var locked = await dbContext.Conversations
            .FromSql($"""SELECT * FROM "Conversations" WHERE "Id" = {conversationId} FOR UPDATE""")
            .ToListAsync(cancellationToken);
        if (locked.Count == 0)
        {
            return false;
        }

        await change(locked[0]);

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return true;
    }

    public async Task<Opportunity?> ChangeOpportunityAsync(
        Guid conversationId, Action<Conversation, Opportunity> change, CancellationToken cancellationToken = default)
    {
        await using var transaction = await dbContext.Database.BeginTransactionAsync(cancellationToken);

        // The conversation row is the lock of "the conversation and its opportunity": the classifier and the inactivity job take it first too.
        var locked = await dbContext.Conversations
            .FromSql($"""SELECT * FROM "Conversations" WHERE "Id" = {conversationId} FOR UPDATE""")
            .ToListAsync(cancellationToken);
        if (locked.Count == 0)
        {
            return null;
        }

        var opportunity = await dbContext.Opportunities.SingleAsync(o => o.ConversationId == conversationId, cancellationToken);
        change(locked[0], opportunity);

        await dbContext.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return opportunity;
    }
}

public class MessageRepository(ApplicationDbContext dbContext) : IMessageRepository, IRecentMessageReader
{
    public Task<bool> ExistsAsync(Guid channelId, string providerMessageId, CancellationToken cancellationToken = default)
        => dbContext.Messages.AnyAsync(m => m.ChannelId == channelId && m.ProviderMessageId == providerMessageId, cancellationToken);

    public Task<Message?> FindAsync(Guid channelId, string providerMessageId, CancellationToken cancellationToken = default)
        => dbContext.Messages.AsNoTracking()
            .FirstOrDefaultAsync(m => m.ChannelId == channelId && m.ProviderMessageId == providerMessageId, cancellationToken);

    public Task<Message?> GetInConversationAsync(Guid conversationId, Guid messageId, CancellationToken cancellationToken = default)
        => dbContext.Messages.AsNoTracking().FirstOrDefaultAsync(m => m.Id == messageId && m.ConversationId == conversationId, cancellationToken);

    public async Task AddAsync(Message message, CancellationToken cancellationToken = default)
    {
        await dbContext.Messages.AddAsync(message, cancellationToken);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task UpdateAsync(Message message, CancellationToken cancellationToken = default)
    {
        dbContext.Messages.Update(message);
        await dbContext.SaveChangesAsync(cancellationToken);
    }

    public async Task<IReadOnlyList<(MessageDirection Direction, DateTime SentAt)>> ListTimesAsync(
        Guid conversationId, CancellationToken cancellationToken = default)
    {
        var rows = await dbContext.Messages.AsNoTracking()
            .Where(m => m.ConversationId == conversationId)
            .Select(m => new { m.Direction, m.SentAt })
            .ToListAsync(cancellationToken);

        return rows.Select(r => (r.Direction, r.SentAt)).ToList();
    }

    public async Task<(string ProviderMessageId, DateTime SentAt)?> GetLastInboundAsync(Guid conversationId, CancellationToken cancellationToken = default)
    {
        var row = await dbContext.Messages.AsNoTracking()
            .Where(m => m.ConversationId == conversationId && m.Direction == MessageDirection.Inbound)
            .OrderByDescending(m => m.SentAt).ThenByDescending(m => m.CreatedAt)
            .Select(m => new { m.ProviderMessageId, m.SentAt })
            .FirstOrDefaultAsync(cancellationToken);

        return row is null ? null : (row.ProviderMessageId, row.SentAt);
    }

    public async Task<IReadOnlyList<DetectorMessage>> ListRecentAsync(Guid conversationId, int take, CancellationToken cancellationToken = default)
    {
        var rows = await dbContext.Messages.AsNoTracking()
            .Where(m => m.ConversationId == conversationId)
            .OrderByDescending(m => m.SentAt).ThenByDescending(m => m.CreatedAt)
            .Take(take)
            .Select(m => new { m.Direction, m.Type, m.Text, m.SentAt })
            .ToListAsync(cancellationToken);

        rows.Reverse();
        return rows.Select(r => new DetectorMessage(r.Direction == MessageDirection.Inbound, r.Type, r.Text, r.SentAt)).ToList();
    }
}
