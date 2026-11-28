using System.Text.RegularExpressions;

namespace OpenFill.Core.Agent;

/// <summary>
/// Narrow tool profile for a single, explicit ChatGPT conversation send.
/// A message referencing other projects is payload data, not permission to investigate them.
/// </summary>
public static class LunaTaskGuardProfile
{
    private static readonly HashSet<string> OneShotTools = new(StringComparer.Ordinal)
    {
        "navigate", "read_view", "get_page", "read_text", "view_digest",
        "inspect_view", "observe_query", "screenshot", "wait", "act",
        "act_many", "act_locator", "verify_view", "get_network",
        "finish", "ask_user"
    };

    public static bool IsAllowedOneShotTool(string name) => OneShotTools.Contains(name);

    public static Tool[] SelectOneShotTools(IReadOnlyList<Tool> tools) =>
        tools.Where(t => OneShotTools.Contains(t.Name)).ToArray();

    // The approved 25 Nov send template is a single browser operation. Its quoted message is data.
    public const string ApprovedChatSendTemplate = """Wejdź na stronę czatu: <ADRES_CZATU> i odczekaj 10 s. Jeśli widać przycisk zatrzymaj, naciśnij go i odczekaj 30 s. W okienku wysyłania wklej wiadomość o treści: "<TREŚĆ>". Odczekaj 10 s. Naciśnij przycisk wyślij i odczekaj 20 s. Nie czytaj potwierdzenia, nie czekaj na odpowiedź.""";

    public static bool IsApprovedChatSend(string? task) => MatchApprovedChatSend(task) is not null;

    public static Z31SendEvidence? CreateSendEvidence(string task)
    {
        var m = MatchApprovedChatSend(task);
        return m is null ? null : new Z31SendEvidence(m.Groups["url"].Value, m.Groups["payload"].Value);
    }

    // Review the browser operation and its metadata, not the contents of the quoted message.
    // The original task is still passed to the agent unchanged. All normal JEV thresholds apply.
    public static string ForJevReview(string task)
    {
        var match = MatchApprovedChatSend(task);
        if (match is null) return task;
        var text = task.Trim();
        var payload = match.Groups["payload"];
        return text[..payload.Index] + "[literal message payload]" + text[(payload.Index + payload.Length)..];
    }

    private static Match? MatchApprovedChatSend(string? task)
    {
        if (string.IsNullOrWhiteSpace(task) || task.Length > 12000) return null;
        var text = task.Trim();
        var pattern = @"\A[""\u201e\u201c]?" + Regex.Escape(ApprovedChatSendTemplate)
            .Replace(Regex.Escape("<ADRES_CZATU>"), @"(?<url>https://chatgpt\.com/(?:c/[A-Za-z0-9-]+)?)")
            .Replace(Regex.Escape("<TRE" + "\u015A\u0106" + ">"), @"(?<payload>[\s\S]{1,200})")
            + @"[""\u201d]?(?<metadata>(?:\r?\n){0,3}(?:(?:Adres strony|Konto|Oczekiwany wynik): [^\r\n]+(?:\r?\n|\z))*)\z";
        try
        {
            var match = Regex.Match(text, pattern, RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
            if (!match.Success) return null;
            var url = match.Groups["url"].Value;
            var addresses = Regex.Matches(match.Groups["metadata"].Value, @"(?m)^Adres strony: ([^\r\n]+)$");
            return addresses.All(m => string.Equals(m.Groups[1].Value.Trim(), url, StringComparison.Ordinal)) ? match : null;
        }
        catch (RegexMatchTimeoutException) { return null; }
    }

    public static bool IsOneShotChatGptSend(string? task)
    {
        if (string.IsNullOrWhiteSpace(task) || task.Length > 12000) return false;
        if (IsApprovedChatSend(task)) return true;
        try
        {
            if (!Regex.IsMatch(task, @"\b(wyślij|wyslij|send)\b",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)))
                return false;
            if (!Regex.IsMatch(task,
                    @"\b(dokładnie\s+jeden\s+raz|dokladnie\s+jeden\s+raz|exactly\s+once|jeden\s+raz)\b",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50)))
                return false;

            var matches = Regex.Matches(task, @"https?://[^\s<>'""\]\)]+",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromMilliseconds(50));
            if (matches.Count != 1 ||
                !Uri.TryCreate(matches[0].Value.TrimEnd('.', ',', ';'), UriKind.Absolute, out var url))
                return false;
            return url.Scheme == "https" &&
                   url.Host.Equals("chatgpt.com", StringComparison.OrdinalIgnoreCase) &&
                   url.AbsolutePath.StartsWith("/c/", StringComparison.OrdinalIgnoreCase) &&
                   url.AbsolutePath.Length > 3;
        }
        catch (RegexMatchTimeoutException) { return false; }
    }

    /// <summary>Moderate task defaults. Explicit MCP limits always override these.</summary>
    public static (double CostUsd, int DurationSeconds, int IdleSeconds) Defaults(string task) =>
        IsOneShotChatGptSend(task)
            ? (0.04, 180, 90)
            : (0.15, 900, 150);
}
