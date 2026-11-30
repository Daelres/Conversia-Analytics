using System.Globalization;

namespace Conversia.Web.Services;

/// <summary>
/// Fallback version of the conversation page, used only when the API's own version could not be read while drawing it: the number of
/// messages, the status and whether the 24-hour window is open. Normally the page writes the API's version and <c>/conversaciones/{id}/version</c>
/// passes it through unchanged (docs/MESSAGING.md, "Inbox"), so assignment and assistant changes refresh the chat too; a fallback page refreshes once.
/// </summary>
public static class ConversationVersion
{
    /// <param name="windowOpen">Whether free text can be sent: when the window closes (with no new message) the composer must change too.</param>
    public static string Of(int messageCount, string status, bool windowOpen) => string.Create(CultureInfo.InvariantCulture, $"{messageCount}-{status}-{(windowOpen ? "w" : "t")}");
}
