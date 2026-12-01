extern alias ApiHost;

using System.Net;
using Conversia.Domain.Enums;
using Conversia.Web.IntegrationTests.Dashboard;
using Conversia.Web.IntegrationTests.Infrastructure;

namespace Conversia.Web.IntegrationTests.Admin;

/// <summary>
/// The administrator's page of a company's users (S7): every user with their permissions, and a grant or revoke button per permission that
/// posts with the antiforgery token, through the real API, and lands back on the page with a fixed notice.
/// </summary>
[Collection(nameof(WebIntegrationCollection))]
public class AdminCompanyUsersPageTests(TestApiFactory api)
{
    private static string Page(Guid tenantId) => $"/admin/empresas/{tenantId}/usuarios";

    private static string Value(bool grant, Guid userId, Permission permission) => $"{(grant ? "grant" : "revoke")}:{userId}:{permission}";

    private static FormModel Change(PageResponse page, string value)
        => FormModel.From(page, page.FindForm(f => f.GetAttribute("data-testid") == "user-permission-form", "user permission form")).With("Input.Change", value);

    [Fact]
    public async Task The_company_page_links_to_the_users_page_which_lists_every_user_with_their_permissions()
    {
        var admin = await ApiSeed.CreateAdminAsync(api);
        var owner = await ApiSeed.RegisterOwnerAsync(api, "spa");
        var member = await ApiSeed.CreateMemberAsync(api, owner, "member", Permission.MetricsView);
        using var host = WebTestHost.Create(api);
        using var session = await WebFlows.SignedInAdminAsync(host, admin);

        var detail = (await session.GetAsync($"/admin/empresas/{owner.TenantId}")).ShouldBe(HttpStatusCode.OK);
        Assert.Equal(Page(owner.TenantId), detail.Document.QuerySelector("[data-testid=company-users-link]")!.GetAttribute("href"));

        var page = (await session.GetAsync(Page(owner.TenantId))).ShouldBe(HttpStatusCode.OK);

        var rows = page.Select("[data-testid=admin-user-row]").ToList();
        Assert.Equal([owner.UserId.ToString(), member.UserId.ToString()], rows.Select(r => r.GetAttribute("data-user-id")));
        Assert.NotNull(rows[0].QuerySelector("[data-testid=owner-badge]"));
        Assert.Empty(rows[0].QuerySelectorAll("button")); // the owner may do everything already
        var permissions = rows[1].QuerySelectorAll("[data-testid=admin-permission]").ToList();
        Assert.Equal(Enum.GetValues<Permission>().Length, permissions.Count);
        var metrics = Assert.Single(permissions, p => p.GetAttribute("data-permission") == nameof(Permission.MetricsView));
        Assert.Equal("true", metrics.GetAttribute("data-granted"));
        Assert.Equal(Value(false, member.UserId, Permission.MetricsView), metrics.QuerySelector("button[data-action=revoke]")!.GetAttribute("value"));
        var billing = Assert.Single(permissions, p => p.GetAttribute("data-permission") == nameof(Permission.BillingManage));
        Assert.Equal("false", billing.GetAttribute("data-granted"));
        Assert.Equal(Value(true, member.UserId, Permission.BillingManage), billing.QuerySelector("button[data-action=grant]")!.GetAttribute("value"));
        Assert.Contains(member.Email, page.Text);
    }

    [Fact]
    public async Task Granting_and_revoking_post_through_the_api_audit_and_confirm()
    {
        var admin = await ApiSeed.CreateAdminAsync(api);
        var owner = await ApiSeed.RegisterOwnerAsync(api, "barbería");
        var member = await ApiSeed.CreateMemberAsync(api, owner, "member");
        using var host = WebTestHost.Create(api);
        using var session = await WebFlows.SignedInAdminAsync(host, admin);
        var page = (await session.GetAsync(Page(owner.TenantId))).ShouldBe(HttpStatusCode.OK);

        var granted = await session.SubmitAsync(Change(page, Value(true, member.UserId, Permission.BillingManage)));

        granted.ShouldRedirectTo($"{Page(owner.TenantId)}?aviso=concedido");
        Assert.Equal([Permission.BillingManage], await ApiSeed.PersistedPermissionsAsync(api, member.UserId));
        var after = await session.FollowAsync(granted);
        Assert.StartsWith("Permiso concedido.", after.Document.QuerySelector("[data-testid=notice-success]")!.Plain().Trim());

        var revoked = await session.SubmitAsync(Change(after, Value(false, member.UserId, Permission.BillingManage)));

        revoked.ShouldRedirectTo($"{Page(owner.TenantId)}?aviso=revocado");
        Assert.Empty(await ApiSeed.PersistedPermissionsAsync(api, member.UserId));

        var audit = (await session.GetAsync($"/admin/auditoria?empresa={owner.TenantId}")).ShouldBe(HttpStatusCode.OK);
        var actions = audit.Select("[data-testid=audit-entry]").Select(e => e.GetAttribute("data-action")).ToList();
        Assert.Contains("user.permission_granted", actions);
        Assert.Contains("user.permission_revoked", actions);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("garbage")]
    public async Task A_post_without_a_valid_antiforgery_token_is_refused_before_the_api_is_called(string tampering)
    {
        var admin = await ApiSeed.CreateAdminAsync(api);
        var owner = await ApiSeed.RegisterOwnerAsync(api, "óptica");
        var member = await ApiSeed.CreateMemberAsync(api, owner, "member");
        using var host = WebTestHost.Create(api);
        using var session = await WebFlows.SignedInAdminAsync(host, admin);
        var page = (await session.GetAsync(Page(owner.TenantId))).ShouldBe(HttpStatusCode.OK);
        var form = Change(page, Value(true, member.UserId, Permission.UsersManage));
        _ = tampering == "missing" ? form.WithoutAntiforgeryToken() : form.WithAntiforgeryToken("CfDJ8-this-is-not-a-valid-token");
        var callsBefore = host.Api.CallCount;

        var response = await session.SubmitAsync(form);

        response.ShouldBe(HttpStatusCode.BadRequest);
        Assert.Equal(callsBefore, host.Api.CallCount);
        Assert.Empty(await ApiSeed.PersistedPermissionsAsync(api, member.UserId));
    }

    [Fact]
    public async Task A_tampered_value_or_a_user_of_another_company_changes_nothing()
    {
        var admin = await ApiSeed.CreateAdminAsync(api);
        var owner = await ApiSeed.RegisterOwnerAsync(api, "joyería");
        var other = await ApiSeed.RegisterOwnerAsync(api, "relojería");
        var foreign = await ApiSeed.CreateMemberAsync(api, other, "foreign");
        using var host = WebTestHost.Create(api);
        using var session = await WebFlows.SignedInAdminAsync(host, admin);
        var page = (await session.GetAsync(Page(owner.TenantId))).ShouldBe(HttpStatusCode.OK);

        var garbled = await session.SubmitAsync(Change(page, "grant:not-a-guid:UsersManage"));
        var flags = await session.SubmitAsync(Change(page, $"grant:{foreign.UserId}:1,2"));
        var foreignUser = await session.SubmitAsync(Change(page, Value(true, foreign.UserId, Permission.UsersManage)));

        garbled.ShouldBe(HttpStatusCode.BadRequest);
        flags.ShouldBe(HttpStatusCode.BadRequest);
        foreignUser.ShouldBe(HttpStatusCode.OK);
        Assert.Contains("Ese usuario no está entre los de la empresa.", foreignUser.Text);
        Assert.Empty(await ApiSeed.PersistedPermissionsAsync(api, foreign.UserId));
    }
}
