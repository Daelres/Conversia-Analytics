using Conversia.Application.DTOs.Diagnostics;
using Conversia.Application.Ingestion;
using Conversia.Application.Interfaces;
using Conversia.Domain.Entities;
using Conversia.Domain.Enums;
using Conversia.Infrastructure.Configuration;
using Conversia.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Conversia.Infrastructure.Webhooks;

/// <summary>
/// Claims and processes one pending webhook event at a time. Safe to run in several workers and several API instances at once.
/// <list type="number">
/// <item><b>Claim</b> (short transaction): <c>SELECT ... FOR UPDATE SKIP LOCKED</c> takes the next due event; a row another worker is claiming is
/// skipped, never waited for. The attempt is counted and the event is <b>leased</b> (<c>NextAttemptAt</c> moves to now plus the lease) in
/// that same committed step, before any work. Nobody else can claim it meanwhile; if the process dies, the event becomes claimable again with
/// the attempt already counted, so a payload that kills the worker ends up Failed instead of looping forever. An event that has used its
/// attempts without ever finishing is marked Failed on the claim.</item>
/// <item><b>Process</b> (second transaction, bounded by <c>statement_timeout</c>, <c>idle_in_transaction_session_timeout</c> and a total
/// budget): the tenant is set, a per-tenant advisory lock is <i>tried</i> (never waited for beyond a short spin): if the tenant is busy the
/// event is deferred a few seconds <b>without consuming the attempt</b> and the worker moves on to other tenants. The delivery is processed
/// and the event marked Processed in one commit; any exception rolls the whole transaction back.</item>
/// <item><b>Failure bookkeeping</b> (fresh transaction on a fresh context, no tenant context needed): whatever went wrong, anywhere after the
/// claim, records the sanitized error and the exponential back-off, or Failed at the attempt limit (also registered in the error registry).
/// It must be able to succeed when the processing transaction is dead, and it never throws out of the worker.</item>
/// </list>
/// Processing of one tenant is serialized by the advisory lock so two workers never race to create the same contact or conversation (the
/// unique indexes remain the backstop); different tenants run in parallel. Every call uses DI scopes (and DbContexts) of its own.
/// </summary>
public sealed class WebhookEventRunner(
    IServiceScopeFactory scopeFactory,
    WebhookProcessingOptions options,
    IErrorRegistry errorRegistry,
    TimeProvider timeProvider,
    ILogger<WebhookEventRunner> logger)
{
    private const int TenantLockPollMilliseconds = 25;

    /// <summary>Returns true when an event was claimed (processed, deferred, or its failure recorded), false when none was due.</summary>
    public async Task<bool> ProcessNextAsync(CancellationToken cancellationToken = default)
    {
        var claimed = await ClaimAsync(cancellationToken);
        if (claimed is null)
        {
            return false;
        }

        if (claimed.AlreadyHandled)
        {
            return true;
        }

        try
        {
            await ProcessClaimedAsync(claimed, cancellationToken);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            // The host is stopping. The lease expires and the event is claimed again, with this attempt counted.
            throw;
        }
        catch (Exception ex)
        {
            await RecordFailureAsync(claimed, ex);
        }

        return true;
    }

    /// <param name="Attempt">The attempt count the claim left on the event: bookkeeping applies only while the event still holds it.</param>
    private sealed record Claimed(Guid EventId, Guid TenantId, int Attempt = 0, bool AlreadyHandled = false, DateTime? LeasedUntil = null);

    private async Task<Claimed?> ClaimAsync(CancellationToken cancellationToken)
    {
        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        await using var transaction = await db.Database.BeginTransactionAsync(cancellationToken);
        await SetTimeoutsAsync(db, cancellationToken);

        var now = UtcNow();

        // Across all tenants on purpose: the queue is shared. LIMIT is inside the locking query, so only the claimed row is locked.
        // Only the events of companies that receive (TenantIngestion: Active, Paused, Suspended for a late payment): those of a pending, a
        // manually suspended or a cancelled one stay pending, untouched (the EXISTS is not in the FROM, so it locks nothing of Tenants).
#pragma warning disable EF1002 // the spliced condition is TenantIngestion's constant, built from enum names; the time is a parameter
        var claimed = await db.WebhookEvents
            .FromSqlRaw($$"""
                SELECT * FROM "WebhookEvents"
                WHERE "Status" = 'Pending' AND "NextAttemptAt" <= {0}
                  AND EXISTS (SELECT 1 FROM "Tenants" WHERE "Tenants"."Id" = "WebhookEvents"."TenantId" AND {{TenantIngestion.AcceptsWebhooksSql}})
                ORDER BY "NextAttemptAt", "ReceivedAt"
                LIMIT 1
                FOR UPDATE SKIP LOCKED
                """, now)
#pragma warning restore EF1002
            .IgnoreQueryFilters()
            .ToListAsync(cancellationToken);

        if (claimed.Count == 0)
        {
            return null;
        }

        var webhookEvent = claimed[0];
        if (webhookEvent.Attempts >= options.MaxAttempts)
        {
            // Its attempts were all started and none finished: the worker died or timed out each time. Stop feeding it to workers.
            webhookEvent.Fail("The event used all its processing attempts without finishing (the worker may have crashed or timed out while processing it).");
            await db.SaveChangesAsync(cancellationToken);
            await transaction.CommitAsync(cancellationToken);
            await ReportFailedAsync(webhookEvent.Id, webhookEvent.TenantId, webhookEvent.Attempts, "WorkerLostEvent", webhookEvent.LastError!);
            return new Claimed(webhookEvent.Id, webhookEvent.TenantId, AlreadyHandled: true);
        }

        webhookEvent.BeginAttempt(now, options.Lease);
        await db.SaveChangesAsync(cancellationToken);
        await transaction.CommitAsync(cancellationToken);
        return new Claimed(webhookEvent.Id, webhookEvent.TenantId, webhookEvent.Attempts, LeasedUntil: webhookEvent.NextAttemptAt);
    }

    private async Task ProcessClaimedAsync(Claimed claimed, CancellationToken cancellationToken)
    {
        // The whole processing, lock wait included, fits well inside the lease.
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        budget.CancelAfter(TimeSpan.FromSeconds(options.ProcessingTimeoutSeconds));

        await using var scope = scopeFactory.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        scope.ServiceProvider.GetRequiredService<ITenantContext>().SetTenant(claimed.TenantId);
        var processor = scope.ServiceProvider.GetRequiredService<IWebhookEventProcessor>();

        await using var transaction = await db.Database.BeginTransactionAsync(budget.Token);
        await SetTimeoutsAsync(db, budget.Token);

        if (!await TryLockTenantAsync(db, claimed.TenantId, budget.Token))
        {
            await transaction.RollbackAsync(CancellationToken.None);
            await DeferAsync(claimed);
            return;
        }

        var webhookEvent = await db.WebhookEvents.SingleOrDefaultAsync(e => e.Id == claimed.EventId, budget.Token);
        if (webhookEvent is null)
        {
            // Deleted between the claim and now: the company removed its sandbox data (docs/SANDBOX.md), which takes this same lock and
            // deletes the sandbox deliveries still in the queue. There is nothing to process and nothing failed.
            logger.LogInformation("Webhook event {EventId} was deleted before it could be processed; nothing to do.", claimed.EventId);
            return;
        }

        if (webhookEvent.Status != WebhookEventStatus.Pending)
        {
            return; // finished meanwhile by another worker whose lease on it had expired
        }

        WebhookProcessingResult result;
        try
        {
            result = await processor.ProcessAsync(webhookEvent, budget.Token);
        }
        catch (WebhookPermanentFailureException ex)
        {
            await transaction.RollbackAsync(CancellationToken.None);
            await FailPermanentlyAsync(claimed, ex);
            return;
        }

        webhookEvent.RecordParseCounts(result.Skipped, result.Statuses, result.MessagesStored, result.MessagesAlreadyStored);
        webhookEvent.MarkProcessed(UtcNow());
        if (result.Suppressed > 0)
        {
            // The raw delivery carries the messages of a suppressed contact (it was queued before the suppression, or re-sent): it goes now,
            // in the same transaction. Whatever else it carried is already stored as messages; only its raw copy is lost.
            db.WebhookEvents.Remove(webhookEvent);
            logger.LogInformation("Webhook event {EventId} carried messages of a suppressed contact and was deleted after processing.", webhookEvent.Id);
        }

        await db.SaveChangesAsync(budget.Token);
        await transaction.CommitAsync(budget.Token);

        logger.LogInformation(
            "Webhook event {EventId} processed: {Stored} messages stored, {AlreadyStored} already stored, {Ignored} ignored.",
            webhookEvent.Id, result.MessagesStored, result.MessagesAlreadyStored, result.Ignored);
        if (result.Skipped > 0)
        {
            // No content here, on purpose: the skipped entries hold phone numbers or ids of customers.
            logger.LogWarning(
                "Webhook event {EventId} of tenant {TenantId} had {Skipped} messages that could not be stored (no usable phone number, id or timestamp, a group, or another number).",
                webhookEvent.Id, webhookEvent.TenantId, result.Skipped);
        }
    }

    // The tenant advisory lock is tried, never waited for in the database: a short spin, then the caller defers the event so that the
    // worker goes on with other tenants instead of sitting on this one.
    //
    // It is also why two ingestion workers cannot deadlock on the conversation rows they lock afterwards (FindOpenAsync, FOR UPDATE): they are
    // taken only while holding this lock, so two transactions of one tenant never run together, and conversations never cross tenants. The jobs
    // that do touch conversation rows meanwhile (closing, classification) use SKIP LOCKED and never wait. A person sending a message takes
    // this same lock (waiting for it) before the conversation row, so it queues behind a delivery instead of crossing it.
    // See docs/WEBHOOKS.md, "Lock order".
    private async Task<bool> TryLockTenantAsync(ApplicationDbContext db, Guid tenantId, CancellationToken cancellationToken)
    {
        var deadline = timeProvider.GetTimestamp();
        while (true)
        {
            if (await TenantIngestionLock.TryAcquireAsync(db, tenantId, cancellationToken))
            {
                return true;
            }

            if (timeProvider.GetElapsedTime(deadline) >= options.TenantLockWait)
            {
                return false;
            }

            await Task.Delay(TenantLockPollMilliseconds, cancellationToken);
        }
    }

    // No lock_timeout here: the worker never waits for the tenant lock (it tries it) and its row locks are bounded by statement_timeout.
    private Task SetTimeoutsAsync(ApplicationDbContext db, CancellationToken cancellationToken)
        => TransactionTimeouts.SetLocalAsync(db, TimeSpan.FromSeconds(options.ProcessingTimeoutSeconds), lockTimeout: null, cancellationToken);

    // ---- Bookkeeping: fresh scope, fresh transaction, no tenant context (the event is addressed by id). Never throws. ----

    private async Task DeferAsync(Claimed claimed)
    {
        // 50% to 150% of the base delay, so deferred events of one busy tenant do not all come back at the same instant.
        var delay = TimeSpan.FromSeconds(options.TenantBusyDelaySeconds * (0.5 + Random.Shared.NextDouble()));
        if (await BookkeepAsync(claimed, "defer", (webhookEvent, now) => webhookEvent.Defer(now, delay)))
        {
            logger.LogInformation("Webhook event {EventId} deferred {Delay:0.#} s: its tenant is being processed by another worker.", claimed.EventId, delay.TotalSeconds);
        }
    }

    private async Task FailPermanentlyAsync(Claimed claimed, Exception exception)
    {
        var error = WebhookErrors.Describe(exception);
        var attempts = 0;
        if (await BookkeepAsync(claimed, "fail", (webhookEvent, _) =>
            {
                webhookEvent.Fail(error);
                attempts = webhookEvent.Attempts;
            }))
        {
            await ReportFailedAsync(claimed.EventId, claimed.TenantId, attempts, exception.GetType().FullName ?? exception.GetType().Name, error);
        }
    }

    private async Task RecordFailureAsync(Claimed claimed, Exception exception)
    {
        var (eventId, tenantId) = (claimed.EventId, claimed.TenantId);
        var error = WebhookErrors.Describe(exception);
        var failedForGood = false;
        var attempts = 0;
        var next = default(DateTime);

        var recorded = await BookkeepAsync(claimed, "record the failure of", (webhookEvent, now) =>
        {
            webhookEvent.RegisterFailure(error, now, options.MaxAttempts, options.RetryBaseDelay);
            failedForGood = webhookEvent.Status == WebhookEventStatus.Failed;
            attempts = webhookEvent.Attempts;
            next = webhookEvent.NextAttemptAt;
        });

        if (!recorded)
        {
            return; // not recorded (or no longer ours): the lease brings the event back, with the attempt it used still counted
        }

        if (failedForGood)
        {
            await ReportFailedAsync(eventId, tenantId, attempts, exception.GetType().FullName ?? exception.GetType().Name, error);
        }
        else
        {
            logger.LogWarning(
                "Webhook event {EventId} failed (attempt {Attempts} of {MaxAttempts}); next attempt at {NextAttemptAt:O}: {Error}",
                eventId, attempts, options.MaxAttempts, next, error);
        }
    }

    private async Task ReportFailedAsync(Guid eventId, Guid tenantId, int attempts, string exceptionType, string error)
    {
        logger.LogError("Webhook event {EventId} failed for good after {Attempts} attempts: {Error}", eventId, attempts, error);
        await errorRegistry.RegisterAsync(new ErrorReport
        {
            OccurredAt = UtcNow(),
            Source = ErrorSource.Api,
            Kind = ErrorKind.Unhandled,
            Path = "webhook-worker",
            TenantId = tenantId,
            ExceptionType = exceptionType,
            ExceptionMessage = error,
            Context = $"WebhookEvent {eventId} failed after {attempts} attempts.",
        });
    }

    // Applied only while the event is still the claimed attempt (Pending, same attempt count and still this claim's lease: another worker that
    // claimed it and gave its attempt back moved the lease), like the media job's record step: a worker that
    // outlived its lease must not move an event another worker finished (or claimed again) toward Failed, nor give back its attempt.
    private async Task<bool> BookkeepAsync(Claimed claimed, string what, Action<WebhookEvent, DateTime> change)
    {
        var eventId = claimed.EventId;
        try
        {
            await using var scope = scopeFactory.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
            await using var transaction = await db.Database.BeginTransactionAsync(CancellationToken.None);
            await SetTimeoutsAsync(db, CancellationToken.None);

            var rows = await db.WebhookEvents
                .FromSql($"""SELECT * FROM "WebhookEvents" WHERE "Id" = {eventId} FOR UPDATE""")
                .IgnoreQueryFilters()
                .ToListAsync(CancellationToken.None);
            var webhookEvent = rows.SingleOrDefault();
            if (webhookEvent is null || webhookEvent.Status != WebhookEventStatus.Pending || webhookEvent.Attempts != claimed.Attempt
                || webhookEvent.NextAttemptAt != claimed.LeasedUntil)
            {
                await transaction.CommitAsync(CancellationToken.None);
                logger.LogInformation("Webhook event {EventId} is no longer this worker's claim (finished, claimed again or deleted); nothing to {What}.", eventId, what);
                return false;
            }

            change(webhookEvent, UtcNow());
            await db.SaveChangesAsync(CancellationToken.None);
            await transaction.CommitAsync(CancellationToken.None);
            return true;
        }
        catch (Exception ex)
        {
            logger.LogError("Could not {What} webhook event {EventId}; its lease will bring it back: {Error}", what, eventId, WebhookErrors.Describe(ex));
            return false;
        }
    }

    private DateTime UtcNow() => DatabaseTime.Truncate(timeProvider.GetUtcNow().UtcDateTime);
}
