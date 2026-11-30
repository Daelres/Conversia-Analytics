namespace Conversia.Application.Interfaces;

/// <summary>
/// A brake on guessing a company user's password, per account: the per-address limit of <c>POST /api/auth/login</c> cannot stop a guesser
/// who changes address. Same rules as <see cref="IAdminLoginThrottle"/> (keyed by the normalized email whether or not a user has it, so the
/// answer never says which emails exist; in memory, per process, gone on restart), with a state of its own.
/// </summary>
public interface ITenantLoginThrottle
{
    /// <summary>How long the account must wait before the next attempt is looked at; null when it may be tried.</summary>
    TimeSpan? RetryAfter(string email);

    /// <summary>One more failed attempt on the account. Past the threshold the wait grows with each failure.</summary>
    void RecordFailure(string email);

    /// <summary>A successful sign-in clears the account's failures.</summary>
    void Reset(string email);
}
