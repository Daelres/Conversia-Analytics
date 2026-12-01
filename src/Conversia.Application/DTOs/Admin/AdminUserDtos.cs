namespace Conversia.Application.DTOs.Admin;

/// <summary>
/// One user of a company as the platform administrator sees it to manage their permissions (<c>GET /api/admin/tenants/{id}/users</c>):
/// the email that identifies them, whether they own the company, and the permissions granted to them. Nothing else about the person.
/// </summary>
public class TenantUserResponse
{
    public Guid UserId { get; set; }

    public string Email { get; set; } = string.Empty;

    /// <summary>The owner may do everything in the company whatever rows they hold; the list still shows the rows.</summary>
    public bool IsOwner { get; set; }

    /// <summary>The names of the granted permissions (the <c>Permission</c> catalog), in catalog order. Names, not numbers: the admin answers hold scalars only.</summary>
    public IReadOnlyList<string> Permissions { get; set; } = [];
}
