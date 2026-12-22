namespace Conversia.Domain.Enums;

/// <summary>Whether a contact was detected or marked as an automated sender (chatbot, auto-reply, or broadcast).</summary>
public enum AutomatedSenderVerdict
{
    None = 0,
    Detected = 1,
    Confirmed = 2,
    Dismissed = 3,
}
