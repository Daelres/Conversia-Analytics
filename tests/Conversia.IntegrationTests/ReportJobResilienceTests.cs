using System.Text.Json.Nodes;
using Conversia.Application.Classification.Llm;
using Conversia.Application.Reports;
using Conversia.Domain.Entities;
using Conversia.Domain.Enums;
using Conversia.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static Conversia.IntegrationTests.TestHelpers;

namespace Conversia.IntegrationTests;

/// <summary>
/// The manager reports job under database failures and several instances (docs/REPORTS.md, "Delivery" and "Schedule"): a sent report is never
/// sent again because its outcome could not be stored, one delivery never stalls the batch, the model is paid once per period, and the due
/// periods are checked in one query.
/// </summary>
[Collection(nameof(IntegrationTestCollection))]
public class ReportJobResilienceTests
{
    private static readonly ReportPeriod LastWeek = new(new DateOnly(2026, 11, 2), new DateOnly(2026, 11, 9));

    private readonly CustomWebApplicationFactory _factory;
    private readonly HttpClient _anonymous;
    private readonly ReportsHost _host;

    public ReportJobResilienceTests(CustomWebApplicationFactory factory)
    {
        _factory = factory;
        _anonymous = factory.CreateClient();
        _host = ReportsHostOf(factory, name: "reports-resilience", withFaults: true);
    }

    private async Task<(ChannelFixture Fixture, HttpClient Owner, string OwnerEmail)> StartAsync(ReportsHost host)
    {
        var f = await StartChannelAsync(_factory, _anonymous, phone: $"+57 302 {Random.Shared.Next(100, 999)} {Random.Shared.Next(1000, 9999)}");
        return (f, host.ClientOf(f.Tenant.Owner), f.Tenant.Session.OwnerEmail);
    }

    private async Task<List<ReportDelivery>> DeliveriesAsync(Guid reportId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ReportDeliveries.IgnoreQueryFilters().AsNoTracking()
            .Where(d => d.ReportId == reportId).ToListAsync();
    }

    // What the claim does for one delivery (as in ManagerReportsTests). Returns the attempt claimed.
    private async Task<int> ClaimAsync(Guid deliveryId, DateTime at)
    {
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        var delivery = await db.ReportDeliveries.IgnoreQueryFilters().SingleAsync(d => d.Id == deliveryId);
        delivery.BeginAttempt(at, at.AddMinutes(10));
        await db.SaveChangesAsync();
        return delivery.Attempts;
    }

    private async Task<string> EmailOfAsync(Guid userId)
    {
        using var scope = _factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Users.IgnoreQueryFilters().Where(u => u.Id == userId).Select(u => u.Email).SingleAsync();
    }

    private static Func<IEnumerable<Microsoft.EntityFrameworkCore.ChangeTracking.EntityEntry>, bool> SavingSent(Guid deliveryId)
        => entries => entries.Any(e => e.Entity is ReportDelivery d && d.Id == deliveryId && d.Status == ReportDeliveryStatus.Sent);

    [Fact]
    public async Task A_sent_report_whose_outcome_fails_to_save_once_is_recorded_on_a_retry_and_sent_once()
    {
        var (f, owner, ownerEmail) = await StartAsync(_host);
        using var _ = f;
        var definition = await CreateDefinitionAsync(owner, DefinitionBody(f.Tenant.Owner.UserId));
        var reportId = (await _host.Runner.GenerateAsync(f.TenantId, definition.Id, LastWeek, DateTime.UtcNow))!.Value;
        var delivery = Assert.Single(await DeliveriesAsync(reportId));
        _host.Faults!.FailWhen(SavingSent(delivery.Id), times: 1);
        try
        {
            await _host.Runner.DeliverAsync(delivery.Id, await ClaimAsync(delivery.Id, DateTime.UtcNow));
        }
        finally
        {
            _host.Faults.Clear();
        }

        Assert.Equal(1, _host.Faults.Thrown);
        Assert.Single(_host.Email.SentTo(ownerEmail));
        var stored = Assert.Single(await DeliveriesAsync(reportId));
        Assert.Equal((ReportDeliveryStatus.Sent, 1), (stored.Status, stored.Attempts));
    }

    [Fact]
    public async Task A_sent_report_whose_outcome_cannot_be_saved_is_not_sent_again_when_claimed_after_its_lease()
    {
        var (f, owner, ownerEmail) = await StartAsync(_host);
        using var _ = f;
        var definition = await CreateDefinitionAsync(owner, DefinitionBody(f.Tenant.Owner.UserId));
        var reportId = (await _host.Runner.GenerateAsync(f.TenantId, definition.Id, LastWeek, DateTime.UtcNow))!.Value;
        var delivery = Assert.Single(await DeliveriesAsync(reportId));
        _host.Faults!.FailWhen(SavingSent(delivery.Id));
        try
        {
            await _host.Runner.DeliverAsync(delivery.Id, await ClaimAsync(delivery.Id, DateTime.UtcNow)); // never throws out of the job
        }
        finally
        {
            _host.Faults.Clear();
        }

        Assert.Equal(ReportDeliveryStatus.Pending, Assert.Single(await DeliveriesAsync(reportId)).Status);

        // The lease expired and the job claims it again, with the database back: the send is recorded, not repeated.
        await _host.Runner.DeliverAsync(delivery.Id, await ClaimAsync(delivery.Id, DateTime.UtcNow.AddMinutes(11)));

        Assert.Single(_host.Email.SentTo(ownerEmail));
        Assert.Equal(ReportDeliveryStatus.Sent, Assert.Single(await DeliveriesAsync(reportId)).Status);
    }

    [Fact]
    public async Task A_sent_report_whose_outcome_cannot_be_saved_is_not_sent_again_when_a_new_instance_claims_it_after_its_lease()
    {
        var (f, owner, ownerEmail) = await StartAsync(_host);
        using var _ = f;
        var definition = await CreateDefinitionAsync(owner, DefinitionBody(f.Tenant.Owner.UserId));
        var reportId = (await _host.Runner.GenerateAsync(f.TenantId, definition.Id, LastWeek, DateTime.UtcNow))!.Value;
        var delivery = Assert.Single(await DeliveriesAsync(reportId));
        _host.Faults!.FailWhen(SavingSent(delivery.Id));
        try
        {
            await _host.Runner.DeliverAsync(delivery.Id, await ClaimAsync(delivery.Id, DateTime.UtcNow));
        }
        finally
        {
            _host.Faults.Clear();
        }

        Assert.Equal(ReportDeliveryStatus.Pending, Assert.Single(await DeliveriesAsync(reportId)).Status);

        // Simulate a restart or another instance: fresh ReportJobRunner with empty in-memory state.
        var restartedRunner = ActivatorUtilities.CreateInstance<Infrastructure.Reports.ReportJobRunner>(_host.Host.Services);
        await restartedRunner.DeliverAsync(delivery.Id, await ClaimAsync(delivery.Id, DateTime.UtcNow.AddMinutes(11)));

        Assert.Single(_host.Email.SentTo(ownerEmail));
        var stored = Assert.Single(await DeliveriesAsync(reportId));
        Assert.Equal(ReportDeliveryStatus.Failed, stored.Status);
        Assert.Equal("outcome_unknown", stored.ErrorCode);
    }

    [Fact]
    public async Task A_delivery_whose_attempt_ends_normally_clears_SendingAttempt_and_a_retried_delivery_is_sent_on_next_attempt()
    {
        var (f, owner, ownerEmail) = await StartAsync(_host);
        using var _ = f;
        var calls = 0;
        _host.Email.Answer(ownerEmail, () => ++calls == 1
            ? new Application.Reports.EmailSendResult(Application.Reports.EmailSendStatus.TransientFailure, ErrorCode: "smtp_temporary")
            : Application.Reports.EmailSendResult.Sent($"<{Guid.NewGuid():N}@test>"));

        var definition = await CreateDefinitionAsync(owner, DefinitionBody(f.Tenant.Owner.UserId));
        var reportId = (await _host.Runner.GenerateAsync(f.TenantId, definition.Id, LastWeek, DateTime.UtcNow))!.Value;
        var delivery = Assert.Single(await DeliveriesAsync(reportId));

        await _host.Runner.DeliverAsync(delivery.Id, await ClaimAsync(delivery.Id, DateTime.UtcNow));

        var afterRetry = Assert.Single(await DeliveriesAsync(reportId));
        Assert.Equal(ReportDeliveryStatus.Pending, afterRetry.Status);
        Assert.Null(afterRetry.SendingAttempt);

        await _host.Runner.DeliverAsync(delivery.Id, await ClaimAsync(delivery.Id, DateTime.UtcNow.AddMinutes(5)));

        var afterSent = Assert.Single(await DeliveriesAsync(reportId));
        Assert.Equal(ReportDeliveryStatus.Sent, afterSent.Status);
        Assert.Null(afterSent.SendingAttempt);
        Assert.Single(_host.Email.SentTo(ownerEmail));
    }

    [Fact]
    public async Task One_delivery_whose_outcome_cannot_be_saved_does_not_stall_the_rest_of_the_batch()
    {
        var (f, owner, ownerEmail) = await StartAsync(_host);
        using var _ = f;
        using var member = await f.Tenant.AddMemberAsync("lote");
        var memberEmail = await EmailOfAsync(member.UserId);
        var definition = await CreateDefinitionAsync(owner, DefinitionBody(f.Tenant.Owner.UserId, more: member.UserId));
        var reportId = (await _host.Runner.GenerateAsync(f.TenantId, definition.Id, LastWeek, DateTime.UtcNow))!.Value;
        var deliveries = await DeliveriesAsync(reportId);
        var owners = deliveries.Single(d => d.UserId == f.Tenant.Owner.UserId);
        var members = deliveries.Single(d => d.UserId == member.UserId);
        using (var scope = _factory.Services.CreateScope())
        {
            // The owner's delivery is first in the claimed batch.
            await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().Database
                .ExecuteSqlAsync($"""UPDATE "ReportDeliveries" SET "NextAttemptAt" = TIMESTAMPTZ '2020-01-01 00:00:00+00' WHERE "Id" = {owners.Id}""");
        }

        _host.Faults!.FailWhen(SavingSent(owners.Id));
        try
        {
            await _host.Runner.DeliverDueAsync(DateTime.UtcNow);
        }
        finally
        {
            _host.Faults.Clear();
        }

        Assert.Single(_host.Email.SentTo(memberEmail));
        Assert.Equal(ReportDeliveryStatus.Sent, (await DeliveriesAsync(reportId)).Single(d => d.Id == members.Id).Status);
        Assert.Single(_host.Email.SentTo(ownerEmail));
    }

    [Fact]
    public async Task Two_instances_generating_the_same_period_at_once_pay_the_model_once_and_store_one_report()
    {
        var host = ReportsHostOf(_factory, withModel: true, name: "reports-concurrency");
        var (f, owner, _) = await StartAsync(host);
        using var _ = f;
        await SetTenantFlagsAsync(_factory.Services, f.TenantId, aiEnabled: true);
        var definition = await CreateDefinitionAsync(owner, DefinitionBody(f.Tenant.Owner.UserId));
        var before = host.Llm!.Requests.Count;
        host.Llm.Default = () =>
        {
            Thread.Sleep(1500); // the model takes its time: the other instance arrives meanwhile
            return Grounded();
        };

        var results = await Task.WhenAll(
            Task.Run(() => host.Runner.GenerateAsync(f.TenantId, definition.Id, LastWeek, DateTime.UtcNow)),
            Task.Run(() => host.Runner.GenerateAsync(f.TenantId, definition.Id, LastWeek, DateTime.UtcNow)));

        Assert.Single(results, r => r is not null);
        Assert.Equal(1, host.Llm.Requests.Count - before);
        using var scope = _factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<ApplicationDbContext>();
        Assert.Equal(1, await db.ManagerReports.IgnoreQueryFilters().CountAsync(r => r.DefinitionId == definition.Id));
        Assert.Equal(1, await db.ReportLedgerEntries.IgnoreQueryFilters().CountAsync(r => r.DefinitionId == definition.Id));
    }

    [Fact]
    public async Task A_run_checks_which_due_periods_already_have_a_report_in_one_query()
    {
        var (f, owner, _) = await StartAsync(_host);
        using var _ = f;
        var (period, runAt) = CurrentWeeklyOccurrence();
        var ids = new List<Guid>();
        for (var i = 0; i < 3; i++)
        {
            var definition = await CreateDefinitionAsync(owner, DefinitionBody(f.Tenant.Owner.UserId, name: $"Resumen {i}"));
            await BackdateDefinitionAsync(_factory.Services, definition.Id);
            ids.Add(definition.Id);
        }

        await _host.Runner.GenerateDueAsync(runAt);
        _host.Commands!.Start();
        await _host.Runner.GenerateDueAsync(runAt.AddMinutes(5)); // every due period is already reported
        var commands = _host.Commands.Stop();

        Assert.Single(commands, c => c.Contains("\"ManagerReports\"", StringComparison.Ordinal));
        using var scope = _factory.Services.CreateScope();
        Assert.Equal(3, await scope.ServiceProvider.GetRequiredService<ApplicationDbContext>().ManagerReports.IgnoreQueryFilters()
            .CountAsync(r => ids.Contains(r.DefinitionId) && r.PeriodFrom == period.From));
    }

    private static LlmCompletion Grounded() => new(LlmStopReason.EndTurn, new JsonObject
    {
        ["title"] = "Resumen semanal",
        ["indicators"] = new JsonArray(new JsonObject { ["label"] = "Ritmo", ["value"] = "Estable", ["note"] = "El equipo mantuvo la atención." }),
        ["diagnosis"] = "La semana fue tranquila y sin alertas.",
        ["actions"] = new JsonArray("Revisar las conversaciones abiertas cada mañana."),
        ["coverage_note"] = null,
        ["mentioned_names"] = new JsonArray(),
    }.ToJsonString(), new LlmUsage(3000, 600, 0, 0), "claude-haiku-5-5");
}
