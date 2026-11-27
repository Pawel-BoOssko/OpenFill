// OpenFill - Metadata: wersja 1.0, data 2026-11-27 22:00
// Etap 4: Google address with authuser (4.1), active Google account read from the last page (4.2), description of a task that waits for a human (4.3, Appendix B4).
using System.Text;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OpenFill.Core.Agent;

/// <summary>
/// Etap 4.1 / 4.2. For Google services the code adds authuser=&lt;e-mail&gt; to every address the model opens, so Luna never guesses /u/N,
/// and before a changing action it compares the e-mail of the active Google account (read from the last get_page) with the ordered account.
/// Reading the active account is best effort: only an explicit "Google Account: Name (e-mail)" label counts; when there is none nothing is blocked.
/// </summary>
public static class GoogleAccount
{
    public const string FinishReason = "account_mismatch";
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(300);

    private static readonly Regex ActiveRx = new(
        @"(google\s+account|konto\s+google|google-?konto|compte\s+google|cuenta\s+de\s+google)[^()]{0,120}\(\s*([^\s()@]+@[^\s()]+?)\s*\)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit);

    /// <summary>Actions that read or move the view only; they are allowed even when the active account is wrong.</summary>
    private static readonly HashSet<string> ReadOnlyActions = new(StringComparer.OrdinalIgnoreCase)
        { "focus", "scroll", "scrollintoview", "hover", "screenshot", "wait" };

    public static bool IsGoogleHost(string? host)
    {
        if (string.IsNullOrWhiteSpace(host)) return false;
        var h = host.Trim().ToLowerInvariant();
        return h == "google.com" || h.EndsWith(".google.com", StringComparison.Ordinal) || h == "youtube.com" || h.EndsWith(".youtube.com", StringComparison.Ordinal);
    }

    public static bool IsEmail(string? login)
        => !string.IsNullOrWhiteSpace(login) && login.Trim().Length <= 254 && Regex.IsMatch(login.Trim(), @"^[^\s@]+@[^\s@]+\.[^\s@]+$", RegexOptions.CultureInvariant, Limit);

    /// <summary>The ordered account e-mail: the login found in the account field, else in the task text; null when it is not an e-mail.</summary>
    public static string? OrderedEmail(string? account, string? task)
    {
        var login = ResetHints.LoginOf(account) ?? ResetHints.LoginOf(task);
        return IsEmail(login) ? login!.Trim() : null;
    }

    /// <summary>Adds authuser=&lt;login&gt; to a Google address, or replaces another authuser. Other addresses and non-e-mail logins are returned unchanged.</summary>
    public static string ApplyAuthUser(string? url, string? login)
    {
        if (string.IsNullOrWhiteSpace(url)) return url ?? "";
        if (!IsEmail(login)) return url;
        if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https") || !IsGoogleHost(u.Host)) return url;
        var work = url.Trim();
        var fragment = "";
        var hash = work.IndexOf('#');
        if (hash >= 0) { fragment = work[hash..]; work = work[..hash]; }
        var query = "";
        var q = work.IndexOf('?');
        if (q >= 0) { query = work[(q + 1)..]; work = work[..q]; }
        var value = Uri.EscapeDataString(login!.Trim()).Replace("%40", "@", StringComparison.Ordinal);
        var parts = query.Length == 0 ? new List<string>() : query.Split('&', StringSplitOptions.RemoveEmptyEntries).ToList();
        var replaced = false;
        for (var i = 0; i < parts.Count; i++)
        {
            var eq = parts[i].IndexOf('=');
            var name = eq >= 0 ? parts[i][..eq] : parts[i];
            if (!name.Equals("authuser", StringComparison.OrdinalIgnoreCase)) continue;
            var existing = eq >= 0 ? Uri.UnescapeDataString(parts[i][(eq + 1)..]) : "";
            if (existing.Equals(login.Trim(), StringComparison.OrdinalIgnoreCase)) return url;
            parts[i] = "authuser=" + value;
            replaced = true;
        }
        if (!replaced) parts.Add("authuser=" + value);
        return work + "?" + string.Join("&", parts) + fragment;
    }

    /// <summary>Rewrites the address in the arguments of navigate (and of navigate steps of act_many). Returns true when something changed.</summary>
    public static bool RewriteArgs(string toolName, JsonObject args, string? login)
    {
        if (!IsEmail(login)) return false;
        var changed = false;
        void One(JsonObject o)
        {
            var url = o["url"]?.ToString();
            if (string.IsNullOrWhiteSpace(url)) return;
            var fixedUrl = ApplyAuthUser(url, login);
            if (!string.Equals(fixedUrl, url, StringComparison.Ordinal)) { o["url"] = fixedUrl; changed = true; }
        }
        if (toolName == "navigate") One(args);
        else if (toolName == "act_many" && args["steps"] is JsonArray steps)
            foreach (var s in steps.OfType<JsonObject>())
                if ((s["action"]?.ToString() ?? "").Equals("navigate", StringComparison.OrdinalIgnoreCase)) One(s);
        return changed;
    }

    /// <summary>True when the call can change something (everything but navigation and pure reading actions).</summary>
    public static bool IsChangingCall(string toolName, JsonObject args)
    {
        switch (toolName)
        {
            case "run_js": return true;
            case "act":
            case "act_locator":
                return !ReadOnlyActions.Contains(args["action"]?.ToString() ?? "");
            case "act_many":
                return args["steps"] is JsonArray steps && steps.OfType<JsonObject>().Any(s =>
                {
                    var a = s["action"]?.ToString() ?? "";
                    return !a.Equals("navigate", StringComparison.OrdinalIgnoreCase) && !ReadOnlyActions.Contains(a);
                });
            default: return false;
        }
    }

    /// <summary>E-mail of the active Google account from an explicit account label in the page model (aria-label like "Google Account: Name (a@b.com)"), or null.</summary>
    public static string? ActiveEmailOf(JsonNode? raw)
    {
        string? found = null;
        void Walk(JsonNode? n)
        {
            if (found is not null) return;
            if (n is JsonValue v && v.TryGetValue<string>(out var s) && s.Length is > 10 and <= 400)
            {
                try
                {
                    var m = ActiveRx.Match(ResetGuard.Fold(s));
                    if (m.Success) found = m.Groups[2].Value;
                }
                catch (RegexMatchTimeoutException) { }
            }
            else if (n is JsonObject o) foreach (var kv in o) Walk(kv.Value);
            else if (n is JsonArray a) foreach (var x in a) Walk(x);
        }
        Walk(raw);
        return found;
    }

    public static bool SameAccount(string? active, string? ordered)
        => string.Equals((active ?? "").Trim(), (ordered ?? "").Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Result text of a task stopped because another Google account is active (not B5: a different, short message).</summary>
    public static string MismatchSummary(string active, string ordered)
        => "ZATRZYMANE: ACCOUNT_MISMATCH. Aktywne konto Google to " + active + ", a zlecono " + ordered + ". Niczego nie zmieniono. Zaloguj właściwe konto w oknie OpenFill albo popraw zlecenie.";
}

/// <summary>The structured description of a task that waits for the person at the computer (Etap 4.3).</summary>
public sealed record HumanWaitInfo(string Service, string Account, string Needed, string Computer, string Question)
{
    public string NeededPl => Needed switch
    {
        "password" => "hasło",
        "code" => "kod",
        "phone_confirmation" => "potwierdzenie na telefonie",
        _ => "inne: " + Head(Question, 160)
    };

    private static string Head(string? s, int n)
    {
        var one = Regex.Replace(s ?? "", @"\s+", " ").Trim();
        return one.Length <= n ? one : one[..n];
    }

    /// <summary>Appendix B4, the text for the chat.</summary>
    public string ChatText()
        => "CZEKA NA CZŁOWIEKA. Serwis: " + Service + ". Konto: " + Account + ". Potrzebne: " + NeededPl + ". Okno OpenFill na komputerze " + Computer + ". Napisz to użytkownikowi teraz i pilnuj zadania.";

    /// <summary>The same description for the OpenFill window (without the instruction to the chat).</summary>
    public string WindowText()
        => "Serwis: " + Service + ". Konto: " + Account + ". Potrzebne: " + NeededPl + ". Okno OpenFill na komputerze " + Computer + ".";

    public JsonObject ToJson() => new()
    {
        ["service"] = Service, ["account"] = Account, ["needed"] = Needed, ["computer"] = Computer, ["message_for_chat"] = ChatText()
    };
}

public static class HumanWait
{
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(300);
    private static readonly Regex CodeRx = new(@"\b(kod\w*|code|otp|sms|token|2fa|weryfikac\w*|verification|two-?factor|dwuetap\w*|authenticator)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit);
    private static readonly Regex PhoneRx = new(@"\b(telefon\w*|phone|smartfon\w*|aplikacj\w*|app|powiadomien\w*|notification|push|zatwierdz\w*|approve|tap|mobile)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit);
    private static readonly Regex PasswordRx = new(@"\b(hasl\w*|password|passwd|pwd)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit);

    /// <summary>password | code | phone_confirmation | other, from the question the inner model put to the person.</summary>
    public static string ClassifyNeeded(string? question)
    {
        var t = ResetGuard.Fold(question);
        try
        {
            if (CodeRx.IsMatch(t)) return "code";
            if (PhoneRx.IsMatch(t)) return "phone_confirmation";
            if (PasswordRx.IsMatch(t)) return "password";
        }
        catch (RegexMatchTimeoutException) { }
        return "other";
    }

    public static string ComputerName() => Environment.MachineName.ToUpperInvariant();

    public static HumanWaitInfo Describe(string? taskText, string? account, string? pageUrl, string? lastUrl, string? question)
    {
        var service = ResetHints.ServiceOf(pageUrl) ?? ResetHints.ServiceOf(taskText);
        if (string.IsNullOrEmpty(service) && Uri.TryCreate(lastUrl, UriKind.Absolute, out var u)) service = u.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? u.Host[4..] : u.Host;
        var login = ResetHints.LoginOf(account) ?? ResetHints.LoginOf(taskText);
        if (string.IsNullOrWhiteSpace(login)) login = string.IsNullOrWhiteSpace(account) ? null : account.Trim();
        return new HumanWaitInfo(string.IsNullOrWhiteSpace(service) ? "(serwis nie podany)" : service,
            string.IsNullOrWhiteSpace(login) ? "(konto nie podane)" : login, ClassifyNeeded(question), ComputerName(), question ?? "");
    }
}
