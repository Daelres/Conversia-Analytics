using Conversia.Application.Assistant;
using Conversia.Application.DTOs;
using Conversia.Application.DTOs.Conversations;
using Conversia.Application.Exceptions;
using Conversia.Application.Interfaces;
using Conversia.Application.Time;
using Conversia.Domain.Common;
using Conversia.Domain.Entities;
using Conversia.Domain.Enums;
using Conversia.Domain.Exceptions;
using Conversia.Domain.Interfaces;

namespace Conversia.Application.Services;

public class ConversationService : IConversationService
{
    public const string UnknownAdvisorMessage = "El asesor indicado no existe.";
    public const string AdvisorOtherBranchMessage = "El asesor no trabaja en la sucursal de la conversación.";
    public const string AdvisorInactiveMessage = "El asesor indicado está inactivo.";

    private readonly IConversationQueries _queries;
    private readonly IConversationRepository _conversations;
    private readonly IAdvisorRepository _advisors;
    private readonly IContactRepository _contacts;
    private readonly IAssistantRepository _assistant;
    private readonly ICurrentTenantService _currentTenant;
    private readonly TenantTimeZone _timeZone;
    private readonly TimeProvider _timeProvider;

    public ConversationService(
        IConversationQueries queries, IConversationRepository conversations, IAdvisorRepository advisors, IContactRepository contacts,
        IAssistantRepository assistant, ICurrentTenantService currentTenant, TenantTimeZone timeZone, TimeProvider timeProvider)
    {
        _queries = queries;
        _conversations = conversations;
        _advisors = advisors;
        _contacts = contacts;
        _assistant = assistant;
        _currentTenant = currentTenant;
        _timeZone = timeZone;
        _timeProvider = timeProvider;
    }

    public async Task<PagedResponse<ConversationListItem>> ListAsync(ConversationQuery query, CancellationToken cancellationToken = default)
    {
        var filter = new ConversationFilter(
            query.Page,
            query.PageSize,
            query.BranchId,
            query.AdvisorId,
            query.Unassigned == true,
            Parse<OpportunityStage>(query.Stage),
            Parse<ConversationSource>(query.Source),
            Parse<ConversationStatus>(query.Status),
            query.From is { } from ? _timeZone.StartOfDayUtc(from) : null,
            query.To is { } to ? _timeZone.StartOfDayUtc(to) : null,
            query.Unanswered == true,
            query.ClosedUnanswered == true);

        var (items, totalCount) = await _queries.ListAsync(filter, cancellationToken);
        StampWindow(items);
        return new PagedResponse<ConversationListItem>
        {
            Items = items,
            Page = query.Page,
            PageSize = query.PageSize,
            TotalCount = totalCount,
        };
    }

    public Task<ConversationDetailResponse> GetAsync(Guid id, CancellationToken cancellationToken = default)
        => GetPageAsync(id, before: null, cancellationToken);

    public async Task<ConversationDetailResponse> GetPageAsync(Guid id, Guid? before, CancellationToken cancellationToken = default)
    {
        var detail = await _queries.GetDetailAsync(id, before, cancellationToken) ?? throw new ConversationNotFoundException();
        StampWindow([detail]);
        return detail;
    }

    // The window depends on the time of the answer, not only on the stored rows (docs/MESSAGING.md, "Customer service window").
    private void StampWindow(IEnumerable<ConversationListItem> items)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        foreach (var item in items)
        {
            item.WindowOpen = CustomerServiceWindow.IsOpen(item.LastInboundAt, now);
            item.WindowClosingSoon = CustomerServiceWindow.IsClosingSoon(item.LastInboundAt, now);
        }
    }

    public async Task<ConversationListItem> AssignAdvisorAsync(Guid id, AssignAdvisorRequest request, Guid? actingUserId = null, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        // An advisor of another tenant is invisible through the query filter, so it fails exactly like an unknown id. Read before the lock
        // (the advisor is not what the lock protects); judged inside it, so a missing conversation is still a 404 first.
        var advisor = request.AdvisorId is { } advisorId ? await _advisors.GetByIdAsync(advisorId, cancellationToken) : null;

        // The read-check-save runs under the lock of the conversation row (SELECT ... FOR UPDATE in a transaction), the lock every other
        // writer of the conversation takes first (ingestion, the closer, the classifiers), so the branch check sees the row that is saved.
        _ = await _conversations.ChangeOpportunityAsync(
                id,
                (conversation, _) =>
                {
                    if (request.AdvisorId is null)
                    {
                        conversation.UnassignAdvisor(actingUserId, now);
                        return;
                    }

                    if (advisor is null)
                    {
                        throw new DomainException(UnknownAdvisorMessage);
                    }

                    if (advisor.BranchId != conversation.BranchId)
                    {
                        throw new DomainException(AdvisorOtherBranchMessage);
                    }

                    if (!advisor.IsActive)
                    {
                        throw new DomainException(AdvisorInactiveMessage);
                    }

                    conversation.AssignAdvisor(advisor.Id, actingUserId, now);
                },
                cancellationToken)
            ?? throw new ConversationNotFoundException();

        return await _queries.GetSummaryAsync(id, cancellationToken) ?? throw new ConversationNotFoundException();
    }

    public async Task<OpportunityResponse> SetOutcomeAsync(Guid id, SetOpportunityOutcomeRequest request, Guid? actingUserId = null, CancellationToken cancellationToken = default)
    {
        var stage = Parse<OpportunityStage>(request.Stage) ?? throw new DomainException("La etapa es obligatoria.");
        var lossReason = Parse<LossReason>(request.LossReason);
        var now = _timeProvider.GetUtcNow().UtcDateTime;

        var opportunity = await _conversations.ChangeOpportunityAsync(
            id, (_, opportunity) => opportunity.SetManualOutcome(stage, lossReason, request.Detail, now, actingUserId), cancellationToken)
            ?? throw new ConversationNotFoundException();
        return OpportunityResponse.From(opportunity);
    }

    public async Task SetAutomatedSenderAsync(Guid id, bool automated, CancellationToken cancellationToken = default)
    {
        var now = _timeProvider.GetUtcNow().UtcDateTime;
        var found = await _conversations.ChangeSerializedWithIngestionAsync(_currentTenant.TenantId, id, async conversation =>
        {
            var contact = await _contacts.GetByIdForUpdateAsync(conversation.ContactId, cancellationToken);
            if (contact is null)
            {
                return;
            }

            if (automated)
            {
                contact.MarkAutomatedSender(now);
                var state = await _assistant.FindStateForUpdateAsync(conversation.Id, cancellationToken);
                if (state is { State: AssistantState.Waiting })
                {
                    state.Discard();
                    await _assistant.CountAsync(
                        conversation.TenantId,
                        conversation.IsSandbox,
                        AssistantMetrics.DiscardedBecause(AssistantDiscardReasons.AutomatedSender),
                        _timeZone.LocalDate(now),
                        cancellationToken);
                }
            }
            else
            {
                contact.DismissAutomatedSender(now);
            }

            AssistantSignals.Touch(conversation, now);
        }, cancellationToken);

        if (!found)
        {
            throw new ConversationNotFoundException();
        }
    }

    // The DTO attribute already refused anything that is not a member name; blank means "not given".
    private static T? Parse<T>(string? name)
        where T : struct, Enum
        => string.IsNullOrWhiteSpace(name) ? null : Enum.Parse<T>(name.Trim(), ignoreCase: true);
}
