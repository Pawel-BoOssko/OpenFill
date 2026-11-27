// OpenFill - Metadata: wersja 0.1, data 2026-11-27 19:00
// Etap 2: bramka przyjecia zlecenia (kompletnosc B1, niechec wobec ScriptDocka B2, log odmow).
// Reguly w kodzie, bez modelu. Ocena "konkretne wartosci / jedna operacja" jest drugim pytaniem istniejacej bramki JEV (JevGate).
// OpenFill niczego nie sprawdza w ScriptDocku: lista obszarow to plik konfiguracji (data\scriptdock-areas.json).
using System.Collections.Concurrent;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace OpenFill.Core.Mcp;

/// <summary>One area that is done in ScriptDock. Matching is by web domain (page_url or any address in the text), optionally also by a text pattern.</summary>
public sealed record ScriptDockArea(string Name, IReadOnlyList<string> Domains, IReadOnlyList<Regex> TextPatterns)
{
    public bool Matches(IReadOnlyCollection<string> hosts, string text)
    {
        var domainHit = hosts.Any(h => Domains.Any(d => h == d || h.EndsWith("." + d, StringComparison.Ordinal)));
        if (!domainHit) return false;
        return TextPatterns.Count == 0 || TextPatterns.Any(p => p.IsMatch(text));
    }
}

/// <summary>The list of ScriptDock areas, read once from a configuration file (override next to config.json, else the embedded default).</summary>
public sealed class ScriptDockAreas
{
    public const string FileName = "scriptdock-areas.json";
    public const string EmbeddedName = "OpenFill.Assets.scriptdock-areas.json";
    public IReadOnlyList<ScriptDockArea> Areas { get; }
    public string Source { get; }

    public ScriptDockAreas(IReadOnlyList<ScriptDockArea> areas, string source) { Areas = areas; Source = source; }

    public static ScriptDockAreas Parse(string json, string source)
    {
        var root = JsonNode.Parse(json) as JsonObject ?? throw new InvalidOperationException("scriptdock-areas.json: root must be an object");
        var list = new List<ScriptDockArea>();
        foreach (var node in root["areas"] as JsonArray ?? new JsonArray())
        {
            if (node is not JsonObject o) continue;
            var name = o["name"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(name)) continue;
            var domains = (o["domains"] as JsonArray ?? new JsonArray())
                .Select(d => d?.GetValue<string>()?.Trim().ToLowerInvariant()).Where(d => !string.IsNullOrEmpty(d)).Select(d => d!).ToList();
            var patterns = (o["textPatterns"] as JsonArray ?? new JsonArray())
                .Select(p => p?.GetValue<string>()).Where(p => !string.IsNullOrWhiteSpace(p))
                .Select(p => new Regex(p!, RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1))).ToList();
            if (domains.Count > 0) list.Add(new ScriptDockArea(name!, domains, patterns));
        }
        return new ScriptDockAreas(list, source);
    }

    /// <summary>Override file in the instance directory (next to config.json) if present; otherwise the embedded default. Errors in the override fall back to the default.</summary>
    public static ScriptDockAreas Load(string? instanceRoot)
    {
        if (!string.IsNullOrWhiteSpace(instanceRoot))
        {
            var file = Path.Combine(instanceRoot, FileName);
            try { if (File.Exists(file)) return Parse(File.ReadAllText(file), file); }
            catch { /* fall back to embedded default */ }
        }
        return LoadEmbedded();
    }

    public static ScriptDockAreas LoadEmbedded()
    {
        using var s = typeof(ScriptDockAreas).Assembly.GetManifestResourceStream(EmbeddedName)
            ?? throw new InvalidOperationException("Missing embedded " + FileName);
        using var r = new StreamReader(s);
        return Parse(r.ReadToEnd(), "embedded:" + FileName);
    }
}

/// <summary>Everything the intake gate looks at. Optional fields are optional in the schema; the gate requires them by rule.</summary>
public sealed record IntakeRequest(string Task, string? PageUrl, string? Account, string? ExpectedResult,
    string? ScriptDockUnavailableReason, string? IdempotencyKey, string Requester);

public sealed record IntakeDecision(string Status, string? Rule, string? Message, IReadOnlyList<string>? Missing = null)
{
    public bool CanStart => Status == "allow";

    public JsonObject ToMcpResult(string requester, string chat)
    {
        var o = new JsonObject
        {
            ["status"] = Status,
            ["rule"] = Rule,
            ["requester"] = requester,
            ["chat"] = chat,
            ["message"] = Message,
            ["next_step"] = Status == IntakeGate.StatusScriptDock
                ? "Sprawdz liste skryptow ScriptDocka. Jesli ScriptDock nie moze tego wykonac, wyslij zlecenie ponownie z polem scriptdock_unavailable_reason."
                : "Popraw zlecenie (uzupelnij brakujace pola) i wyslij je ponownie. Nic nie zostalo uruchomione."
        };
        if (Missing is { Count: > 0 }) o["missing"] = new JsonArray(Missing.Select(m => (JsonNode)m).ToArray());
        return o;
    }
}

public sealed class IntakeGate
{
    public const string StatusIncomplete = "rejected_incomplete";
    public const string StatusScriptDock = "rejected_scriptdock";
    public const string RuleCompleteness = "B1_completeness";
    public const string RuleScriptDock = "B2_scriptdock";
    /// <summary>Appendix B3: ends every answer of openfill_start_task.</summary>
    public const string ScriptDockReminder =
        "LinkedIn, WhatsApp, Airbnb i wysyłkę do czatu ChatGPT robi się w ScriptDocku; inne powtarzalne czynności też najpierw tam sprawdź.";

    private static readonly TimeSpan RedirectMemory = TimeSpan.FromHours(24);
    private static readonly Regex UrlRx = new(@"https?://[^\s""'<>)\]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex BareHostRx = new(
        @"(?<![\w@./-])(?:www\.)?(?:[a-z0-9](?:[a-z0-9-]*[a-z0-9])?\.)+(?:com|pl|org|net|io|eu|de|co|app|dev|ai|me|info|tv|uk|us|ly)(?:/[^\s""'<>)\]]*)?(?![\w@-])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    private static readonly Regex LoginWordsRx = new(
        @"zaloguj|zalogowan|logowani|\bkont(o|a|u|em|ie|ach)\b|\baccount\b|\blogin\b|log\s?in\b|sign\s?in\b|\bhas[łl]o\b|\bpassword\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    /// <summary>Heuristic list of sites that need an account (the account field is then required).</summary>
    private static readonly string[] LoginDomains =
    {
        "linkedin.com", "facebook.com", "instagram.com", "whatsapp.com", "airbnb.com", "airbnb.pl", "google.com", "gmail.com",
        "youtube.com", "chatgpt.com", "openai.com", "claude.ai", "business.facebook.com", "meta.com", "pracuj.pl", "x.com",
        "twitter.com", "booking.com", "allegro.pl", "olx.pl", "apify.com", "github.com", "microsoft.com", "live.com"
    };
    private static readonly Regex ReasonSentenceRx = new(
        @"ScriptDock\s+nie\s+mo[żz]e\s*:\s*(?<why>[^\r\n]*)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));
    /// <summary>A change given only as a relative amount ("raise by 35%") has no concrete value to type in.</summary>
    private static readonly Regex RelativeChangeRx = new(
        @"(podnie[sś]|podwy[żz]sz|obni[żz]|zwi[eę]ksz|zmniejsz|zmie[nń]|podbij|raise|lower|increase|decrease|reduce|change|adjust)\w*[^.\r\n]{0,80}?(\bo\s+|\bby\s+)\d+(?:[.,]\d+)?\s*(%|proc\b|procent)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

    private readonly ScriptDockAreas _areas;
    private readonly Action<string, string, string>? _refusalLog;
    private readonly Func<DateTime> _clock;
    private readonly ConcurrentDictionary<string, List<(string Norm, string? Key, DateTime AtUtc)>> _redirected = new();

    /// <param name="refusalLog">Called for every refusal with (rule, shortened task text, requester).</param>
    public IntakeGate(ScriptDockAreas areas, Action<string, string, string>? refusalLog = null, Func<DateTime>? clock = null)
    {
        _areas = areas ?? throw new ArgumentNullException(nameof(areas));
        _refusalLog = refusalLog;
        _clock = clock ?? (() => DateTime.UtcNow);
    }

    public ScriptDockAreas Areas => _areas;

    /// <summary>Writes a refusal that was decided elsewhere (JEV vague/meddling) into the same refusal log.</summary>
    public void LogRefusal(string rule, string task, string requester) => Log(rule, task, requester);

    public IntakeDecision Review(IntakeRequest req)
    {
        var task = req.Task ?? "";
        var hosts = Hosts(req.PageUrl, task);

        // 1. ScriptDock first: no point in polishing a task that should go elsewhere.
        var area = _areas.Areas.FirstOrDefault(a => a.Matches(hosts, task));
        if (area is not null)
        {
            var reason = ReasonOf(req.ScriptDockUnavailableReason, task);
            var norm = Normalize(task);
            if (reason is not null && WasRedirected(req.Requester, norm, req.IdempotencyKey))
                Forget(req.Requester, norm, req.IdempotencyKey);
            else
            {
                Remember(req.Requester, norm, req.IdempotencyKey);
                var msg = "ZLECENIE NIEPRZYJĘTE. " + area.Name + " robi się w ScriptDocku: sprawdź jego listę skryptów i użyj gotowego. " +
                          "Jeśli ScriptDock nie może tego wykonać, wyślij zlecenie ponownie i napisz, dlaczego; wtedy OpenFill je wykona.";
                Log(RuleScriptDock + ":" + area.Name, task, req.Requester);
                return new IntakeDecision(StatusScriptDock, RuleScriptDock, msg);
            }
        }

        // 2. Completeness (B1).
        var missing = new List<string>();
        if (!HasPageUrl(req.PageUrl, task))
            missing.Add("adres strony (pole page_url albo pełny adres https://… w treści)");
        if (RequiresAccount(task, hosts) && string.IsNullOrWhiteSpace(req.Account))
            missing.Add("konto (pole account): serwis, czyje, login — strona wymaga logowania");
        if (string.IsNullOrWhiteSpace(req.ExpectedResult) || req.ExpectedResult.Trim().Length < 3)
            missing.Add("oczekiwany wynik (pole expected_result): co ma wrócić i po czym poznać, że zrobione");
        if (RelativeChangeRx.IsMatch(task))
            missing.Add("konkretne wartości: zmiana względna („o N%”) nie jest wartością do wpisania — podaj wartość przed i po, np. z 666 zł na 667 zł");
        if (missing.Count > 0)
        {
            Log(RuleCompleteness, task, req.Requester);
            return new IntakeDecision(StatusIncomplete, RuleCompleteness,
                "ZLECENIE NIEPRZYJĘTE. Brakuje: " + string.Join("; ", missing) + ". " +
                "Poprawny przykład: «Wejdź na https://xyz.com/ogloszenie123 (konto: xyz.com, Paweł Boruta-Ośko, login pawel@…). " +
                "Zmień cenę z 666 zł na 667 zł w polu \"Cena\" i naciśnij \"Zapisz\". Zwróć cenę widoczną po zapisie.» " +
                "Popraw zlecenie i wyślij je ponownie.", missing);
        }
        return new IntakeDecision("allow", null, null);
    }

    // ---------------------------------------------------------------- helpers

    private void Log(string rule, string task, string requester)
    {
        var t = (task ?? "").Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (t.Length > 200) t = t[..200] + "…";
        try { _refusalLog?.Invoke(rule, t, requester); } catch { /* logging must never break intake */ }
    }

    public static IReadOnlyCollection<string> Hosts(string? pageUrl, string text)
    {
        var set = new HashSet<string>(StringComparer.Ordinal);
        void Add(string candidate)
        {
            if (!candidate.Contains("://")) candidate = "https://" + candidate;
            if (Uri.TryCreate(candidate.TrimEnd('.', ',', ';'), UriKind.Absolute, out var u) && u.Scheme is "http" or "https")
            {
                var h = u.Host.ToLowerInvariant();
                set.Add(h.StartsWith("www.", StringComparison.Ordinal) ? h[4..] : h);
            }
        }
        try
        {
            if (!string.IsNullOrWhiteSpace(pageUrl)) Add(pageUrl.Trim());
            foreach (Match m in UrlRx.Matches(text ?? "")) Add(m.Value);
            foreach (Match m in BareHostRx.Matches(text ?? "")) Add(m.Value);
        }
        catch (RegexMatchTimeoutException) { }
        return set;
    }

    private static bool HasPageUrl(string? pageUrl, string text)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(pageUrl))
            {
                var p = pageUrl.Trim();
                if (!p.Contains("://")) p = "https://" + p;
                if (Uri.TryCreate(p, UriKind.Absolute, out var u) && u.Scheme is "http" or "https" && u.Host.Contains('.')) return true;
            }
            return UrlRx.IsMatch(text ?? "") || BareHostRx.IsMatch(text ?? "");
        }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static bool RequiresAccount(string text, IReadOnlyCollection<string> hosts)
    {
        if (hosts.Any(h => LoginDomains.Any(d => h == d || h.EndsWith("." + d, StringComparison.Ordinal)))) return true;
        try { return LoginWordsRx.IsMatch(text ?? ""); } catch (RegexMatchTimeoutException) { return false; }
    }

    private static string? ReasonOf(string? field, string task)
    {
        if (!string.IsNullOrWhiteSpace(field) && field.Trim().Length >= 6) return field.Trim();
        try
        {
            var m = ReasonSentenceRx.Match(task ?? "");
            if (m.Success && m.Groups["why"].Value.Trim().Length >= 6) return m.Groups["why"].Value.Trim();
        }
        catch (RegexMatchTimeoutException) { }
        return null;
    }

    /// <summary>Lower-case word set of the task with the "ScriptDock nie może: …" sentence removed, so a re-send with a reason matches the first send.</summary>
    internal static string Normalize(string task)
    {
        var t = task ?? "";
        try { t = ReasonSentenceRx.Replace(t, " "); } catch (RegexMatchTimeoutException) { }
        var words = Regex.Matches(t.ToLowerInvariant(), @"[\p{L}\p{N}]+").Select(m => m.Value).Distinct().OrderBy(w => w, StringComparer.Ordinal);
        return string.Join(' ', words);
    }

    private static double Jaccard(string a, string b)
    {
        var x = new HashSet<string>(a.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        var y = new HashSet<string>(b.Split(' ', StringSplitOptions.RemoveEmptyEntries));
        if (x.Count == 0 || y.Count == 0) return 0;
        var inter = x.Count(w => y.Contains(w));
        return inter / (double)(x.Count + y.Count - inter);
    }

    private bool WasRedirected(string requester, string norm, string? key)
    {
        if (!_redirected.TryGetValue(requester, out var list)) return false;
        lock (list)
        {
            var now = _clock();
            list.RemoveAll(e => now - e.AtUtc > RedirectMemory);
            return list.Any(e => (key is not null && e.Key == key) || Jaccard(e.Norm, norm) >= 0.6);
        }
    }

    private void Remember(string requester, string norm, string? key)
    {
        var list = _redirected.GetOrAdd(requester, _ => new());
        lock (list)
        {
            list.RemoveAll(e => e.Norm == norm || (key is not null && e.Key == key));
            list.Add((norm, key, _clock()));
            if (list.Count > 50) list.RemoveAt(0);
        }
    }

    private void Forget(string requester, string norm, string? key)
    {
        if (!_redirected.TryGetValue(requester, out var list)) return;
        lock (list) list.RemoveAll(e => (key is not null && e.Key == key) || Jaccard(e.Norm, norm) >= 0.6);
    }
}
