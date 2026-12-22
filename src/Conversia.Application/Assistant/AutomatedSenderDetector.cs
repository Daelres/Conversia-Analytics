using System.Text.RegularExpressions;
using Conversia.Domain.Entities;

namespace Conversia.Application.Assistant;

/// <summary>A message snapshot ordered oldest to newest for deterministic automated-sender detection.</summary>
public sealed record DetectorMessage(bool Inbound, string? Type, string? Text, DateTime SentAt);

/// <summary>Reason codes produced by <see cref="AutomatedSenderDetector"/> or advisor action.</summary>
public static class AutomatedSenderReasons
{
    public const string AutoReplyPhrase = "auto_reply_phrase";
    public const string CompanyPhrase = "company_phrase";
    public const string FastReplies = "fast_replies";
    public const string RepeatedText = "repeated_text";
    public const string MarkedByUser = Contact.MarkedByUserReason;
}

/// <summary>Deterministic, zero-LLM detection of chatbots, auto-replies, and promotional senders.</summary>
public static partial class AutomatedSenderDetector
{
    public const int FastReplyWindowCount = 10;
    public const int FastReplyMaxSeconds = 3;
    public const int FastReplyThreshold = 2;
    public const int RepeatedTextWindowCount = 20;
    public const int RepeatedTextMinLength = 15;
    public const int RepeatedTextThreshold = 3;

    /// <summary>A text reply must be this long to count as a fast reply: a person can answer "Ok" or "Sí" within seconds, not a paragraph.</summary>
    public const int FastReplyMinLength = 20;

    /// <summary>Phrases only an automated sender writes; matched as whole words on the folded text.</summary>
    public static readonly IReadOnlyList<string> SenderPhrases =
    [
        "mensaje generado automaticamente",
        "no respondas a este mensaje",
        "no responda a este mensaje",
        "este numero no recibe mensajes",
        "este chat no recibe respuestas",
        "gracias por comunicarte con",
        "gracias por contactarnos",
        "en este momento no podemos atenderte",
        "te responderemos a la brevedad",
        "un asesor te atendera en breve",
        "selecciona una opcion",
        "elige una opcion",
        "escribe menu",
        "para darte de baja",
        "darse de baja",
        "cancelar suscripcion",
        "responde stop",
    ];

    /// <summary>
    /// Phrases a sender uses to describe itself. A customer uses the same words to ask ("¿es una respuesta automática?") or to deny
    /// ("no soy un bot"), so they count only in a statement: never in a text with a question mark, never after "no".
    /// </summary>
    public static readonly IReadOnlyList<string> SelfDescriptionPhrases =
    [
        "mensaje automatico",
        "respuesta automatica",
        "soy un asistente virtual",
        "soy un bot",
    ];

    public static readonly IReadOnlyList<string> BuiltInPhrases = [.. SenderPhrases, .. SelfDescriptionPhrases];

    private static readonly Regex[] SenderPatterns = [.. SenderPhrases.Select(p => Whole(p))];

    private static readonly (Regex Phrase, Regex Denied)[] SelfDescriptionPatterns =
        [.. SelfDescriptionPhrases.Select(p => (Whole(p), Whole(@"no\s+(?:\w+\s+){0,2}" + Regex.Escape(p).Replace("\\ ", "\\s+"), escape: false)))];

    private static Regex Whole(string phrase, bool escape = true)
        => new(@"\b" + (escape ? Regex.Escape(phrase).Replace("\\ ", "\\s+") : phrase) + @"\b",
            RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(100));

    /// <summary>Returns the first matching automated-sender reason code, or null if none match.</summary>
    public static string? Detect(IReadOnlyList<DetectorMessage> recent, IReadOnlyList<string> companyPhrases)
    {
        ArgumentNullException.ThrowIfNull(recent);
        ArgumentNullException.ThrowIfNull(companyPhrases);

        if (recent.Count == 0)
        {
            return null;
        }

        var latestInbound = LatestDeliveryInbound(recent);

        if (MatchesBuiltIn(latestInbound))
        {
            return AutomatedSenderReasons.AutoReplyPhrase;
        }

        if (companyPhrases.Count > 0 && MatchesCompanyPhrases(latestInbound, companyPhrases))
        {
            return AutomatedSenderReasons.CompanyPhrase;
        }

        if (HasFastReplies(recent))
        {
            return AutomatedSenderReasons.FastReplies;
        }

        if (HasRepeatedText(recent))
        {
            return AutomatedSenderReasons.RepeatedText;
        }

        return null;
    }

    private static List<string> LatestDeliveryInbound(IReadOnlyList<DetectorMessage> recent)
    {
        var lastOutboundIndex = -1;
        for (var i = recent.Count - 1; i >= 0; i--)
        {
            if (!recent[i].Inbound)
            {
                lastOutboundIndex = i;
                break;
            }
        }

        var texts = new List<string>();
        for (var i = lastOutboundIndex + 1; i < recent.Count; i++)
        {
            if (recent[i].Inbound && !string.IsNullOrWhiteSpace(recent[i].Text))
            {
                texts.Add(recent[i].Text!);
            }
        }

        return texts;
    }

    private static bool MatchesBuiltIn(IReadOnlyList<string> latestInbound)
    {
        foreach (var raw in latestInbound)
        {
            var normalized = AssistantRules.Fold(raw);
            if (normalized.Length == 0)
            {
                continue;
            }

            if (SenderPatterns.Any(p => p.IsMatch(normalized)))
            {
                return true;
            }

            var question = raw.Contains('?') || raw.Contains('¿');
            if (!question && SelfDescriptionPatterns.Any(p => p.Phrase.IsMatch(normalized) && !p.Denied.IsMatch(normalized)))
            {
                return true;
            }

            if (MenuPromptPattern().IsMatch(normalized))
            {
                return true;
            }
        }

        return false;
    }

    private static bool MatchesCompanyPhrases(IReadOnlyList<string> latestInbound, IReadOnlyList<string> companyPhrases)
    {
        foreach (var raw in latestInbound)
        {
            var normalized = AssistantRules.Fold(raw);
            if (normalized.Length == 0)
            {
                continue;
            }

            foreach (var entry in companyPhrases)
            {
                if (string.IsNullOrWhiteSpace(entry))
                {
                    continue;
                }

                if (entry.StartsWith(AssistantSettings.PatternPrefix, StringComparison.OrdinalIgnoreCase))
                {
                    try
                    {
                        var pattern = AssistantSettings.CompilePattern(entry[AssistantSettings.PatternPrefix.Length..]);
                        if (pattern.IsMatch(raw) || pattern.IsMatch(normalized))
                        {
                            return true;
                        }
                    }
                    catch (Exception ex) when (ex is RegexMatchTimeoutException or ArgumentException)
                    {
                        // Ignore invalid or timed-out company patterns in automated-sender detection.
                    }
                }
                else
                {
                    var phrase = AssistantRules.Fold(entry);
                    if (phrase.Length > 0 && normalized.Contains(phrase, StringComparison.Ordinal))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static bool HasFastReplies(IReadOnlyList<DetectorMessage> recent)
    {
        var start = Math.Max(0, recent.Count - FastReplyWindowCount);
        var count = 0;
        for (var i = Math.Max(1, start + 1); i < recent.Count; i++)
        {
            var current = recent[i];
            var previous = recent[i - 1];
            if (!current.Inbound || previous.Inbound)
            {
                continue;
            }

            if (!string.Equals(current.Type, "text", StringComparison.OrdinalIgnoreCase)
                || (current.Text?.Trim().Length ?? 0) < FastReplyMinLength)
            {
                continue;
            }

            var deltaSeconds = (current.SentAt - previous.SentAt).TotalSeconds;
            if (deltaSeconds is >= 0 and <= FastReplyMaxSeconds)
            {
                count++;
                if (count >= FastReplyThreshold)
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool HasRepeatedText(IReadOnlyList<DetectorMessage> recent)
    {
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var inboundSeen = 0;
        for (var i = recent.Count - 1; i >= 0 && inboundSeen < RepeatedTextWindowCount; i--)
        {
            if (!recent[i].Inbound)
            {
                continue;
            }

            inboundSeen++;
            if (string.IsNullOrWhiteSpace(recent[i].Text))
            {
                continue;
            }

            var normalized = AssistantRules.Fold(recent[i].Text!);
            if (normalized.Length < RepeatedTextMinLength)
            {
                continue;
            }

            var next = counts.GetValueOrDefault(normalized) + 1;
            if (next >= RepeatedTextThreshold)
            {
                return true;
            }

            counts[normalized] = next;
        }

        return false;
    }

    [GeneratedRegex(@"\b(responde|escribe|envia|digita|marca)\s+(el\s+)?(numero\s+)?[0-9]\s+(para|si)\b", RegexOptions.NonBacktracking | RegexOptions.CultureInvariant)]
    private static partial Regex MenuPromptPattern();
}
