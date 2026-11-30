namespace Conversia.Domain.Exceptions;

/// <summary>
/// A permission change the caller may not make (docs/USERS_TENANTS_PERMISSIONS.md, "Who may grant what"): nobody grants permissions to
/// themselves, and a user who is not the owner grants or revokes only permissions they hold. The API layer maps it to 403 with
/// <see cref="Code"/> in the <c>code</c> extension.
/// </summary>
public class PermissionChangeForbiddenException : Exception
{
    public const string SelfGrantCode = "permission_self_grant";
    public const string NotHeldCode = "permission_not_held";

    public const string SelfGrantMessage = "No puedes concederte permisos a ti mismo.";
    public const string NotHeldMessage = "Solo puedes conceder o quitar permisos que tú mismo tienes.";

    private PermissionChangeForbiddenException(string code, string message)
        : base(message)
    {
        Code = code;
    }

    public string Code { get; }

    public static PermissionChangeForbiddenException SelfGrant() => new(SelfGrantCode, SelfGrantMessage);

    public static PermissionChangeForbiddenException NotHeld() => new(NotHeldCode, NotHeldMessage);
}
