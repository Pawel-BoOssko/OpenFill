using System.Text.Json.Nodes;
using OpenFill.Core.Browser;

namespace OpenFill.Core.Agent;

// Z-31: success is the requested UI operation, not a claim of message delivery.
// Evidence is collected from actual tool results; model text/comments are never proof.
public sealed class Z31SendEvidence
{
    private readonly string _url, _payload;
    private bool _navigated, _filled, _sent, _invalid, _stopped, _stopSeen;
    private int _before, _afterStop, _afterFill, _afterSend;

    public Z31SendEvidence(string url, string payload) { _url = url; _payload = payload; }
    public bool Complete => !_invalid && _navigated && _filled && _sent && _afterSend >= 20000;

    private static string S(JsonNode? n, string key) => n?[key]?.ToString() ?? "";
    private static IEnumerable<JsonObject> Objects(JsonNode? node)
    {
        if (node is JsonObject o)
        {
            yield return o;
            foreach (var kv in o)
                foreach (var child in Objects(kv.Value)) yield return child;
        }
        else if (node is JsonArray a)
            foreach (var item in a)
                foreach (var child in Objects(item)) yield return child;
    }
    private bool SamePage(PageModel? page) => page is not null &&
        string.Equals(page.Url.TrimEnd('/'), _url.TrimEnd('/'), StringComparison.Ordinal);
    private static IEnumerable<JsonObject> Buttons(PageModel? page)
    {
        if (page is null) yield break;
        if (page.Raw["buttons"] is JsonArray b)
            foreach (var x in b.OfType<JsonObject>()) yield return x;
        if (page.Raw["forms"] is JsonArray fs)
            foreach (var f in fs.OfType<JsonObject>())
                if (f["buttons"] is JsonArray bs)
                    foreach (var x in bs.OfType<JsonObject>()) yield return x;
    }
    private static bool IsStop(JsonObject b) =>
        S(b, "text").StartsWith("Stop", StringComparison.OrdinalIgnoreCase) ||
        S(b, "text").StartsWith("Zatrzymaj", StringComparison.OrdinalIgnoreCase);
    private static bool IsSend(JsonObject b) =>
        S(b, "text").Trim().Equals("Send", StringComparison.OrdinalIgnoreCase) ||
        S(b, "text").Trim().Equals("Send message", StringComparison.OrdinalIgnoreCase) ||
        S(b, "text").Trim().Equals("Wy\u015Blij", StringComparison.OrdinalIgnoreCase) ||
        S(b, "text").Trim().Equals("Wy\u015Blij wiadomo\u015B\u0107", StringComparison.OrdinalIgnoreCase);
    private static bool Enabled(JsonObject b) => S(b, "disabled") != "true";
    private static bool ActOk(ToolResult result, string id)
    {
        if (!result.Ok) return false;
        try
        {
            var j = JsonNode.Parse(result.Output);
            var actual = j?["action_result"] ?? j;
            return S(actual, "id") == id && S(actual, "ok") == "true";
        }
        catch { return false; }
    }

    public void Observe(string name, JsonObject args, ToolResult result, PageModel? beforePage, PageModel? afterPage)
    {
        if (_invalid || name == "finish") return;
        if (name == "navigate")
        {
            if (_navigated || !result.Ok || S(args, "url") != _url) { _invalid = true; return; }
            _navigated = true;
            // Fixed prefixes produced by navigation code, never by page content.
            var wait = System.Text.RegularExpressions.Regex.Match(result.Output,
                @"\AOpened\.\nLOCAL NAVIGATION WAIT MS: (\d+)\n|\AOpened\. COMPACT CURRENT VIEW \(only rendered data, not exhaustive\):\nEXPECTED VIEW: [^\r\n]*; LOCAL WAIT MS: (\d+)\n");
            if (wait.Success && int.TryParse(wait.Groups[1].Success ? wait.Groups[1].Value : wait.Groups[2].Value, out var waited))
                _before = Math.Clamp(waited, 0, 12000);
            return;
        }
        if (!_navigated) return;
        if (_sent && name != "wait") { _invalid = true; return; }
        if (name == "wait")
        {
            if (!result.Ok || S(args, "text").Length != 0) return;
            var m = System.Text.RegularExpressions.Regex.Match(result.Output, @"\AWaited (\d+) ms\.\z");
            if (!m.Success || !int.TryParse(m.Groups[1].Value, out var ms) || ms < 100 || ms > 15000) return;
            if (_sent) _afterSend += ms;
            else if (_filled) _afterFill += ms;
            else if (_stopped) _afterStop += ms;
            else _before += ms;
            return;
        }
        if (name == "get_page" && result.Ok && !_filled && SamePage(afterPage))
        {
            if (Buttons(afterPage).Any(b => Enabled(b) && IsStop(b))) _stopSeen = true;
            return;
        }
        if (name is "act_many" or "act_locator") { _invalid = true; return; }
        if (name != "act") return;
        if (!SamePage(beforePage) || !result.Ok || _sent) { _invalid = true; return; }
        var id = S(args, "id");
        var action = S(args, "action");
        if (!ActOk(result, id)) { _invalid = true; return; }
        var button = Buttons(beforePage).FirstOrDefault(b => S(b,"id") == id && Enabled(b));
        if (action is "click" or "realClick")
        {
            if (!_filled && !_stopped && _before >= 10000 && button is not null && IsStop(button))
            { _stopSeen = _stopped = true; return; }
            if (_filled && _afterFill >= 10000 && button is not null && IsSend(button) &&
                Objects(beforePage!.Raw).Any(o => S(o,"type") != "" && S(o,"value") == _payload))
            { _sent = true; return; }
            _invalid = true; return;
        }
        if (action is "set" or "type" or "realType")
        {
            if (_filled || S(args,"value") != _payload || _before < 10000 ||
                ((_stopSeen || Buttons(beforePage).Any(b => Enabled(b) && IsStop(b))) && (!_stopped || _afterStop < 30000)) ||
                !Objects(beforePage!.Raw).Any(o => S(o,"id") == id && S(o,"type") != ""))
            { _invalid = true; return; }
            _filled = true; return;
        }
        _invalid = true;
    }

    public RunConclusion Classify(RunConclusion c)
    {
        if (!Complete || c.Status is not ("partial" or "success") || c.FinishReason is not null) return c;
        return c with {
            Status = "success",
            Summary = "Z-31: wykonano operacje interfejsu we wskazanym czacie: wpisano dokladna tresc, kliknieto Wyslij jeden raz (akcja OK) i odczekano 20 s. Dostarczenia ani odpowiedzi nie sprawdzano, zgodnie ze zleceniem.",
            FinishReason = "z31_ui_send_verified"
        };
    }
}
