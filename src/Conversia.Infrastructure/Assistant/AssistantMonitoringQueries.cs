using Conversia.Application.Assistant;
using Conversia.Domain.Enums;
using Conversia.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace Conversia.Infrastructure.Assistant;

/// <summary>The administrator's counts of the assistant (docs/PLATFORM_ADMIN.md, "Assistant"): across companies, or for one. Counts only.</summary>
public sealed class AssistantMonitoringQueries(ApplicationDbContext db) : IAssistantMonitoringQueries
{
    private const int CommandTimeoutSeconds = 10;

    public Task<IReadOnlyList<AssistantCountRow>> CountsAsync(Guid? tenantId, DateOnly fromDay, CancellationToken cancellationToken = default)
        => WithShortTimeoutAsync(() => ReadCountsAsync(tenantId, fromDay, cancellationToken));

    public Task<(int Waiting, int Generating, int PendingReview)> BacklogAsync(Guid? tenantId, DateTime now, CancellationToken cancellationToken = default)
        => WithShortTimeoutAsync(() => ReadBacklogAsync(tenantId, now, cancellationToken));

    public Task<(int CompaniesEnabled, bool CompanyEnabled, int Lines)> AdoptionAsync(Guid? tenantId, CancellationToken cancellationToken = default)
        => WithShortTimeoutAsync(() => ReadAdoptionAsync(tenantId, cancellationToken));

    // The scope's context is shared with the rest of the request: its own timeout is put back afterwards (as PlatformMonitoringQueries does).
    private async Task<T> WithShortTimeoutAsync<T>(Func<Task<T>> read)
    {
        var previous = db.Database.GetCommandTimeout();
        db.Database.SetCommandTimeout(CommandTimeoutSeconds);
        try
        {
            return await read();
        }
        finally
        {
            db.Database.SetCommandTimeout(previous);
        }
    }

    private async Task<IReadOnlyList<AssistantCountRow>> ReadCountsAsync(Guid? tenantId, DateOnly fromDay, CancellationToken cancellationToken)
    {
        var rows = await db.AssistantActivityCounts.IgnoreQueryFilters().AsNoTracking()
            .Where(c => c.Day >= fromDay && (tenantId == null || c.TenantId == tenantId))
            .GroupBy(c => c.Metric)
            .Select(g => new { Metric = g.Key, Real = g.Where(c => !c.IsSandbox).Sum(c => c.Count), Sandbox = g.Where(c => c.IsSandbox).Sum(c => c.Count) })
            .ToListAsync(cancellationToken);
        return [.. rows.OrderBy(r => r.Metric, StringComparer.Ordinal).Select(r => new AssistantCountRow(r.Metric, r.Real, r.Sandbox))];
    }

    private async Task<(int Waiting, int Generating, int PendingReview)> ReadBacklogAsync(Guid? tenantId, DateTime now, CancellationToken cancellationToken)
    {
        var counts = await db.ConversationAssistants.IgnoreQueryFilters().AsNoTracking()
            .Where(a => tenantId == null || a.TenantId == tenantId)
            .GroupBy(_ => 1)
            .Select(g => new
            {
                Waiting = g.Count(a => a.State == AssistantState.Waiting),
                Generating = g.Count(a => a.State == AssistantState.Waiting && a.ClaimedUntil > now),
                PendingReview = g.Count(a => a.State == AssistantState.HandedOff),
            })
            .FirstOrDefaultAsync(cancellationToken);
        return counts is null ? (0, 0, 0) : (counts.Waiting, counts.Generating, counts.PendingReview);
    }

    private async Task<(int CompaniesEnabled, bool CompanyEnabled, int Lines)> ReadAdoptionAsync(Guid? tenantId, CancellationToken cancellationToken)
    {
        var enabled = db.AssistantSettings.IgnoreQueryFilters().AsNoTracking().Where(s => s.Enabled);
        if (tenantId is null)
        {
            return (await enabled.CountAsync(cancellationToken), false, 0);
        }

        var companyEnabled = await enabled.AnyAsync(s => s.TenantId == tenantId, cancellationToken);
        var lines = await db.WhatsAppChannels.IgnoreQueryFilters().AsNoTracking().CountAsync(c => c.TenantId == tenantId && c.AssistantEnabled, cancellationToken);
        return (0, companyEnabled, lines);
    }
}
