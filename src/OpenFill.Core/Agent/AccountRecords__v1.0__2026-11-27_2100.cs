// OpenFill - Metadata: wersja 1.0, data 2026-11-27 21:00
// Etap 3: rekord konta (jeden magazyn = ImportedCredentialVault), odczyt dla czatow i blokada resetu hasla w kodzie.
using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace OpenFill.Core.Agent;

/// <summary>
/// One account record: where (service), whose (owner), login, password, where it came from and when.
/// source: created | reset | task_text | human_login | firefox_import.
/// </summary>
public sealed record AccountRecord(string Service, string Owner, string Login, string Password, string Source, string CreatedUtc)
{
    public static readonly string[] Sources = { "created", "reset", "task_text", "human_login", "firefox_import" };
    public static string NowUtc() => DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture);
}

/// <summary>The single store of account records. It is the Windows Credential Manager vault of imported logins (prefix OpenFill/imported/).</summary>
public static class AccountRecordStore
{
    /// <summary>Accepts an address or a bare domain ("pracuj.pl") and returns the normalized origin, or null.</summary>
    public static string? NormalizeService(string? service)
    {
        if (string.IsNullOrWhiteSpace(service)) return null;
        var s = service.Trim();
        if (!s.Contains("://", StringComparison.Ordinal)) s = "https://" + s.TrimStart('/');
        return ImportedCredentialVault.NormalizeOrigin(s);
    }

    /// <summary>Writes the full record to the single vault. The message never contains the password.</summary>
    public static (bool Saved, string Message) Save(AccountRecord record)
    {
        if (record is null) return (false, "No record");
        var origin = NormalizeService(record.Service);
        if (origin is null) return (false, "A valid service address or domain is required");
        if (string.IsNullOrWhiteSpace(record.Login)) return (false, "Login is required");
        if (string.IsNullOrEmpty(record.Password)) return (false, "Password is required");
        if (!AccountRecord.Sources.Contains(record.Source, StringComparer.Ordinal))
            return (false, "source must be one of: " + string.Join(", ", AccountRecord.Sources));
        var created = string.IsNullOrWhiteSpace(record.CreatedUtc) ? AccountRecord.NowUtc() : record.CreatedUtc;
        return ImportedCredentialVault.Save(origin, record.Login.Trim(), record.Password,
            meta: new ImportedCredentialVault.RecordMeta((record.Owner ?? "").Trim(), record.Source, created));
    }

    private static string HostOf(string? value)
    {
        var o = NormalizeService(value);
        if (o is null || !Uri.TryCreate(o, UriKind.Absolute, out var u)) return "";
        var h = u.Host.ToLowerInvariant();
        return h.StartsWith("www.", StringComparison.Ordinal) ? h[4..] : h;
    }

    /// <summary>Records that match a service fragment (host contains it, or same site family) and, when given, an owner/login fragment.</summary>
    public static IReadOnlyList<AccountRecord> Lookup(string? service, string? owner, int max = 20)
    {
        var frag = HostOf(service);
        if (frag.Length == 0 && string.IsNullOrWhiteSpace(owner)) return Array.Empty<AccountRecord>();
        var found = new List<AccountRecord>();
        foreach (var a in ImportedCredentialVault.ListAllMetadata())
        {
            if (frag.Length > 0)
            {
                var host = HostOf(a.Origin);
                if (!(host.Contains(frag, StringComparison.Ordinal) || ImportedCredentialVault.SameSiteFamily(a.Origin, "https://" + frag))) continue;
            }
            if (!string.IsNullOrWhiteSpace(owner))
            {
                var o = owner.Trim();
                if (!((a.Owner ?? "").Contains(o, StringComparison.OrdinalIgnoreCase) || a.Login.Contains(o, StringComparison.OrdinalIgnoreCase))) continue;
            }
            var password = ImportedCredentialVault.Read(a);
            if (password is null) continue;
            found.Add(new AccountRecord(a.Origin, a.Owner ?? "", a.Login, password, a.Source ?? "imported", a.CreatedUtc ?? ""));
            if (found.Count >= max) break;
        }
        return found;
    }

    /// <summary>Removes a record (used by tests and cleanups).</summary>
    public static bool Delete(string service, string login)
    {
        var origin = NormalizeService(service);
        return origin is not null && ImportedCredentialVault.Delete(origin, login.Trim());
    }
}

/// <summary>
/// Etap 3.4: detection of entering a password reset / recovery flow, by address and by the text of what is clicked.
/// Used by ToolRegistry as a code chokepoint: with allow_password_reset=false the task ends with the B5 result.
/// </summary>
public static class ResetGuard
{
    public const string FinishReason = "password_reset_blocked";

    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(200);

    // Whole path segments only, so "/reset-filters" or "/recovery-room" do not trigger.
    private static readonly Regex SegmentA = new(
        @"^(reset|recover|recovery|forgot|forgotten)(-?(your|my))?(-?(password|pass|pwd|account|link|login|hasla|haslo))?$",
        RegexOptions.CultureInvariant, Limit);
    private static readonly Regex SegmentB = new(
        @"^(lost|restore|remind|magic)(-?(your|my))?-?(password|pass|pwd|account|link|login)$",
        RegexOptions.CultureInvariant, Limit);
    private static readonly Regex SegmentC = new(
        @"^(password|pass|pwd|account)-?(reset|recovery|recover|remind|restore|forgot)$",
        RegexOptions.CultureInvariant, Limit);
    private static readonly Regex SegmentPl = new(
        @"^(zapomnial(em|am)|zapomniane|przypomnij|przypomnienie|odzyskaj|odzyskiwanie|resetuj|resetowanie|nie-pamietam)(-?(hasla|haslo|konta|konto))?$",
        RegexOptions.CultureInvariant, Limit);
    private static readonly Regex QueryRx = new(
        @"(^|[?&])(action=(lostpassword|rp|resetpass|retrievepassword)|forgot(ten)?(_?password)?=|reset_?password=|password_?reset=)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit);
    private static readonly Regex TextRx = new(
        @"forgot(ten)?\s+(your\s+|my\s+)?(password|pass\b)|forgot\s+pwd|reset\s+(your\s+)?(password|link)|password\s+(reset|recovery)|recover\s+(your\s+)?(account|password)|lost\s+(your\s+)?password|magic\s+link|(email|send)\s+me\s+a\s+(login|sign-?in|magic)\s+link|i\s+forgot\s+my|" +
        @"nie\s+pamietam\s+hasla|zapomnial(em|am)\s+hasla|zapomniane\s+haslo|przypomnij\s+(mi\s+)?haslo|(z)?resetuj\s+haslo|resetowanie\s+hasla|odzyskaj\s+(konto|haslo)|odzyskiwanie\s+(konta|hasla)|" +
        @"passwort\s+vergessen|mot\s+de\s+passe\s+oubli|olvide\s+mi\s+contrasena|contrasena\s+olvidada",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit);

    /// <summary>Lower-case, no diacritics (l-stroke included), for matching Polish and other texts with plain ASCII patterns.</summary>
    public static string Fold(string? s)
    {
        if (string.IsNullOrEmpty(s)) return "";
        var d = s.Replace('ł', 'l').Replace('Ł', 'L').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(d.Length);
        foreach (var ch in d)
            if (CharUnicodeInfo.GetUnicodeCategory(ch) != UnicodeCategory.NonSpacingMark) sb.Append(ch);
        return sb.ToString().ToLowerInvariant();
    }

    private static bool SegmentIsReset(string segment)
    {
        var s = segment.Replace('_', '-').Replace(".html", "").Replace(".php", "").Replace(".aspx", "");
        if (s.Length == 0 || s.Length > 60) return false;
        try { return SegmentA.IsMatch(s) || SegmentB.IsMatch(s) || SegmentC.IsMatch(s) || SegmentPl.IsMatch(s); }
        catch (RegexMatchTimeoutException) { return false; }
    }

    private static bool PathHasReset(string path)
    {
        foreach (var seg in Fold(Uri.UnescapeDataString(path ?? "")).Split('/', StringSplitOptions.RemoveEmptyEntries))
            if (SegmentIsReset(seg)) return true;
        return false;
    }

    /// <summary>Returns a short reason when the address is a password reset / recovery / magic-link page; otherwise null.</summary>
    public static string? CheckUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url) || !Uri.TryCreate(url.Trim(), UriKind.Absolute, out var u) ||
            u.Scheme is not ("http" or "https")) return null;
        var host = u.Host.ToLowerInvariant();
        if (host.Contains("passwordreset", StringComparison.Ordinal) || host.Contains("password-reset", StringComparison.Ordinal))
            return "reset-host:" + host;
        if (PathHasReset(u.AbsolutePath)) return "reset-path:" + u.AbsolutePath;
        var frag = u.Fragment;
        if (frag.Length > 1 && PathHasReset(frag.TrimStart('#'))) return "reset-route:" + frag;
        try { if (QueryRx.IsMatch(u.Query)) return "reset-query"; }
        catch (RegexMatchTimeoutException) { }
        return null;
    }

    /// <summary>Returns a short reason when the visible text of a clicked element (or an expected_text) offers a reset / recovery; otherwise null.</summary>
    public static string? CheckText(string? text)
    {
        if (string.IsNullOrWhiteSpace(text) || text.Length > 400) return null;
        try { return TextRx.IsMatch(Fold(text)) ? "reset-text:" + (text.Length > 60 ? text[..60] : text.Trim()) : null; }
        catch (RegexMatchTimeoutException) { return null; }
    }

    /// <summary>Looks for a reset-like address or text inside a CSS selector or free text (e.g. a[href*="/forgot-password"]).</summary>
    public static string? CheckSelector(string? selector)
    {
        if (string.IsNullOrWhiteSpace(selector) || selector.Length > 500) return null;
        foreach (Match m in Regex.Matches(selector, @"/[A-Za-z0-9_.%-]+", RegexOptions.CultureInvariant, Limit))
            if (SegmentIsReset(Fold(m.Value.TrimStart('/')))) return "reset-selector:" + m.Value;
        return CheckText(selector.Replace('-', ' ').Replace('_', ' '));
    }

    /// <summary>Appendix B5: the result of a task stopped because the password was rejected and no reset was ordered.</summary>
    public static string Summary(string? service, string? login)
        => "NIE ZROBIONE. Hasło do " + (string.IsNullOrWhiteSpace(service) ? "(serwis nieznany)" : service) +
           ", konto " + (string.IsNullOrWhiteSpace(login) ? "(login nie podany)" : login) +
           ", zostało odrzucone. Resetu nie wykonano. Podaj poprawne hasło albo zleć reset wprost.";
}

/// <summary>Facts read from the task text: only for wording the B5 result and for saving a password given in the order (3.2c).</summary>
public static class ResetHints
{
    private static readonly TimeSpan Limit = TimeSpan.FromMilliseconds(200);
    private static readonly Regex UrlRx = new(@"https?://[^\s""'<>)\]]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit);
    private static readonly Regex LoginRx = new(@"\blogin\s*[:=]?\s*[""'«]?([^\s,;""'»]+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit);
    // The password must follow an explicit label with ':' or '=' ("hasło: X", "password = X"), so "hasło do konta" is never read as a password.
    private static readonly Regex PasswordRx = new(
        @"\b(has[łl]o|password|pass|pwd)\s*[:=]\s*(?:""([^""\r\n]{1,200})""|«([^»\r\n]{1,200})»|'([^'\r\n]{1,200})'|([^\s,;]{1,200}))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant, Limit);

    public static string? ServiceOf(string? task)
    {
        try
        {
            foreach (Match m in UrlRx.Matches(task ?? ""))
                if (Uri.TryCreate(m.Value.TrimEnd('.', ',', ';'), UriKind.Absolute, out var u))
                    return u.Host.StartsWith("www.", StringComparison.OrdinalIgnoreCase) ? u.Host[4..] : u.Host;
        }
        catch (RegexMatchTimeoutException) { }
        return null;
    }

    public static string? LoginOf(string? task)
    {
        try { var m = LoginRx.Match(task ?? ""); return m.Success ? m.Groups[1].Value.TrimEnd('.', ',', ';') : null; }
        catch (RegexMatchTimeoutException) { return null; }
    }

    /// <summary>The password given in the order, with the login and service, or null when the order does not contain all three.</summary>
    public static AccountRecord? RecordFromTask(string? task, string? account, string? pageUrl)
    {
        var text = string.Join("\n", new[] { task, account, pageUrl }.Where(s => !string.IsNullOrWhiteSpace(s)));
        try
        {
            var pm = PasswordRx.Match(text);
            if (!pm.Success) return null;
            var password = new[] { 2, 3, 4, 5 }.Select(i => pm.Groups[i].Value).FirstOrDefault(v => v.Length > 0);
            var login = LoginOf(account) ?? LoginOf(text);
            var service = ServiceOf(pageUrl) ?? ServiceOf(text);
            if (string.IsNullOrEmpty(password) || string.IsNullOrEmpty(login) || string.IsNullOrEmpty(service)) return null;
            // Owner: the account text without the login part, e.g. "pracuj.pl, Hanna Kharkovenko".
            var owner = "";
            if (!string.IsNullOrWhiteSpace(account))
            {
                var parts = account.Split(',').Select(p => p.Trim()).Where(p => p.Length > 0 && !p.StartsWith("login", StringComparison.OrdinalIgnoreCase)
                    && !p.StartsWith("has", StringComparison.OrdinalIgnoreCase) && !p.StartsWith("password", StringComparison.OrdinalIgnoreCase)
                    && !p.Equals(service, StringComparison.OrdinalIgnoreCase)).ToList();
                owner = string.Join(", ", parts);
            }
            return new AccountRecord(service, owner, login, password, "task_text", AccountRecord.NowUtc());
        }
        catch (RegexMatchTimeoutException) { return null; }
    }
}
