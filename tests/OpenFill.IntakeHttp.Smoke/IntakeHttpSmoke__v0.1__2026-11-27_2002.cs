// OpenFill - Metadata: wersja 0.1, data 2026-11-27 20:02, autor: Claude (agent inzynier C#/.NET dla Pawla)
// Smoke po prawdziwym HTTP (JSON-RPC): zachowania Etapow 1-3 (bramka przyjecia B1/B2/B3, openfill_credentials, serverInfo)
// w uruchomionym McpServer, na losowym porcie, w katalogu tymczasowym, ze stubem hosta (bez Luny i bez przegladarki).
// Wiring jak w McpService.StartAsync (IntakeGate + McpTaskManager + McpServer), bez tunelu i bez produkcyjnych sciezek.
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using OpenFill.Core.Agent;
using OpenFill.Core.Mcp;

var failures = new List<string>();
var passed = 0;
void Check(string id, bool ok, string name, Func<string>? actual = null)
{
    if (ok) { passed++; Console.WriteLine("PASS " + id + " " + name); return; }
    var a = actual is null ? "" : " | actual: " + actual();
    failures.Add(id + " " + name);
    Console.WriteLine("FAIL " + id + " " + name + a);
}
string Cut(JsonNode? n, int max = 600) { var s = n?.ToJsonString() ?? "null"; return s.Length > max ? s[..max] + "..." : s; }

var dir = Path.Combine(Path.GetTempPath(), "openfill_intake_smoke_" + Guid.NewGuid().ToString("N"));
Directory.CreateDirectory(dir);
var host = new SmokeHost();
var refusalLog = new List<string>();
var areas = ScriptDockAreas.LoadEmbedded();
var gate = new IntakeGate(areas, (rule, excerpt, who) => { lock (refusalLog) refusalLog.Add(rule); });
var manager = new McpTaskManager(host, Path.Combine(dir, "tasks"), TimeSpan.FromSeconds(3), new JevGate(new ZeroJevScorer()), gate);
// Isolation: the account store is a stub (never the production store).
manager.RecordLookup = (service, owner) => Array.Empty<AccountRecord>();
var secret = "intake-smoke-" + Guid.NewGuid().ToString("N");
int exit;
try
{
    await using var server = new McpServer(manager, secret, 0, null, null, null, null, Path.Combine(dir, "operational.db"));
    server.Start();
    Console.WriteLine("Server on ephemeral port " + server.Port + " (areas: " + areas.Areas.Count + ", source " + areas.Source + ")");
    using var handler = new HttpClientHandler { UseProxy = false };
    using var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(20) };
    var uri = new Uri($"http://127.0.0.1:{server.Port}/mcp/{secret}");
    long id = 0;

    async Task<JsonObject> Rpc(string method, JsonObject? parameters = null)
    {
        var rpc = new JsonObject { ["jsonrpc"] = "2.0", ["id"] = ++id, ["method"] = method, ["params"] = parameters ?? new JsonObject() };
        using var content = new StringContent(rpc.ToJsonString(), Encoding.UTF8, "application/json");
        using var response = await client.PostAsync(uri, content);
        var text = await response.Content.ReadAsStringAsync();
        if (!response.IsSuccessStatusCode) throw new Exception("HTTP status " + response.StatusCode + " " + text);
        return JsonNode.Parse(text) as JsonObject ?? throw new Exception("Invalid JSON-RPC");
    }
    async Task<JsonObject> Tool(string name, JsonObject args)
    {
        var rpc = await Rpc("tools/call", new JsonObject { ["name"] = name, ["arguments"] = args });
        var inner = rpc["result"]?["content"]?[0]?["text"]?.GetValue<string>() ?? throw new Exception("No MCP text content: " + Cut(rpc));
        return JsonNode.Parse(inner) as JsonObject ?? throw new Exception("No tool JSON");
    }
    JsonObject Start(string task, string? pageUrl, string? account, string? expected, string? reason = null)
    {
        var a = new JsonObject { ["task"] = task, ["requester"] = "Claude Bishop", ["chat"] = "Smoke", ["wait_seconds"] = 5 };
        if (pageUrl is not null) a["page_url"] = pageUrl;
        if (account is not null) a["account"] = account;
        if (expected is not null) a["expected_result"] = expected;
        if (reason is not null) a["scriptdock_unavailable_reason"] = reason;
        return a;
    }
    string St(JsonObject r) => r["status"]?.GetValue<string>() ?? "";
    bool Accepted(JsonObject r) => r["task_id"] is not null && St(r) is "running" or "done";
    bool B3(JsonObject r) => r["scriptdock_reminder"]?.GetValue<string>() == IntakeGate.ScriptDockReminder
                             && r.Last().Key == "scriptdock_reminder";

    // a. initialize
    var init = await Rpc("initialize", new JsonObject { ["protocolVersion"] = "2025-06-18" });
    var si = init["result"]?["serverInfo"];
    var ver = si?["version"]?.GetValue<string>();
    var build = si?["build"]?.GetValue<string>();
    Check("a1", ver == OpenFill.Core.BuildInfo.Version, "serverInfo.version matches compiled version " + OpenFill.Core.BuildInfo.Version, () => "version=" + ver);
    Check("a2", !string.IsNullOrWhiteSpace(build) && System.Text.RegularExpressions.Regex.IsMatch(build!, @"20\d\d"),
        "serverInfo.build present (compile date)", () => "build=" + build);
    Console.WriteLine("   serverInfo: " + Cut(si));

    // b. tools/list
    var list = await Rpc("tools/list");
    var tools = (list["result"]?["tools"] as JsonArray)!.OfType<JsonObject>().ToList();
    var start = tools.FirstOrDefault(t => t["name"]?.ToString() == "openfill_start_task");
    var cred = tools.FirstOrDefault(t => t["name"]?.ToString() == "openfill_credentials");
    Check("b1", start is not null, "tools/list has openfill_start_task");
    Check("b2", cred is not null, "tools/list has openfill_credentials");
    var desc = start?["description"]?.GetValue<string>() ?? "";
    Check("b3", desc.Contains("rejected_incomplete") && desc.Contains("nothing was started") && desc.Contains("rejected_scriptdock"),
        "start_task description states incomplete/ScriptDock tasks are rejected", () => desc.Length > 300 ? desc[..300] : desc);
    var instructions = init["result"]?["instructions"]?.GetValue<string>() ?? "";
    var template = instructions.Split('\n').SingleOrDefault(line => line.Contains("<ADRES_CZATU>"))?.Trim();
    Check("Z31", !string.IsNullOrEmpty(template) && desc.Contains(template, StringComparison.Ordinal),
        "exact server chat-send template also appears in start_task description");
    var props = start?["inputSchema"]?["properties"] as JsonObject;
    Check("b4", props is not null && props.ContainsKey("page_url") && props.ContainsKey("expected_result") && props.ContainsKey("scriptdock_unavailable_reason"),
        "start_task schema has page_url, expected_result, scriptdock_unavailable_reason", () => Cut(props));

    // c. incomplete -> B1
    var before = host.Started;
    var c = await Tool("openfill_start_task", Start("Zmien cene w ogloszeniu i zapisz.", null, null, null));
    var cmsg = c["message"]?.GetValue<string>() ?? "";
    Check("c1", St(c) == "rejected_incomplete" && c["rule"]?.GetValue<string>() == "B1_completeness", "no page_url/expected_result -> rejected_incomplete (B1)", () => Cut(c));
    Check("c2", cmsg.StartsWith("ZLECENIE NIEPRZYJ") && cmsg.Contains("adres strony") && cmsg.Contains("oczekiwany wynik"),
        "B1 message lists the missing items", () => cmsg);
    Check("c3", c["missing"] is JsonArray { Count: >= 2 }, "missing[] has >= 2 items", () => Cut(c["missing"]));
    Check("c4", host.Started == before && c["task_id"] is null, "task NOT started (host.Started unchanged, no task_id)", () => "Started=" + host.Started);
    Check("g-c", B3(c), "B3 reminder is the last field of the B1 answer");

    // d. ScriptDock area
    var liTask = "Wejdz na https://www.linkedin.com/in/ktos i kliknij przycisk \"Polacz\", potem \"Wyslij\" bez notatki.";
    var acct = "LinkedIn, Pawel Boruta-Osko";
    var d1 = await Tool("openfill_start_task", Start(liTask, "https://www.linkedin.com/in/ktos", acct, "przycisk Wyslij kliknieto: tak/nie"));
    Check("d1", St(d1) == "rejected_scriptdock" && d1["rule"]?.GetValue<string>() == "B2_scriptdock", "LinkedIn first send -> rejected_scriptdock (B2)", () => Cut(d1));
    Check("d2", host.Started == before, "B2: task NOT started", () => "Started=" + host.Started);
    Check("g-d1", B3(d1), "B3 reminder is the last field of the B2 answer");
    var d2 = await Tool("openfill_start_task", Start(liTask, "https://www.linkedin.com/in/ktos", acct, "przycisk Wyslij kliknieto: tak/nie",
        "ScriptDock nie moze: skrypt pada"));
    Check("d3", Accepted(d2), "same task + scriptdock_unavailable_reason -> accepted", () => Cut(d2));
    Check("d4", host.Started == before + 1, "B2 re-send reached the host", () => "Started=" + host.Started);
    Check("g-d2", B3(d2), "B3 reminder is the last field of the accepted answer");

    // e. correct, outside ScriptDock areas
    var e = await Tool("openfill_start_task", Start(
        "Wejdz na https://example.com/test-form i wpisz w polu \"Cena\" wartosc 667 zamiast 666, potem nacisnij \"Zapisz\".",
        "https://example.com/test-form", null, "wartosc w polu Cena widoczna po zapisie: 667"));
    Check("e1", Accepted(e), "correct task outside ScriptDock areas -> accepted", () => Cut(e));
    Check("e2", host.Started == before + 2 && host.LastTask.Contains("example.com/test-form"), "host received the task", () => "Started=" + host.Started);
    Check("g-e", B3(e), "B3 reminder is the last field of the accepted answer");

    // f. credentials not found (stub store, never production)
    var f = await Tool("openfill_credentials", new JsonObject { ["service"] = "nie-ma-takiego-serwisu.example", ["owner"] = "nikt",
        ["requester"] = "Claude Bishop", ["chat"] = "Smoke" });
    Check("f1", St(f) == "not_found", "openfill_credentials unknown service/owner -> not_found, no error", () => Cut(f));
    var fi = await Tool("openfill_credentials", new JsonObject { ["service"] = "x.example" });
    Check("f2", St(fi) == "needs_identity", "credentials without requester/chat -> needs_identity", () => Cut(fi));

    // refusal log sanity
    Check("h1", refusalLog.Contains("B1_completeness") && refusalLog.Any(r => r.StartsWith("B2_scriptdock")), "refusals written to the refusal log", () => string.Join(",", refusalLog));

    exit = failures.Count == 0 ? 0 : 1;
    Console.WriteLine(failures.Count == 0 ? $"ALL_INTAKE_HTTP_PASSED ({passed} checks)" : $"INTAKE_HTTP_FAILED ({failures.Count} failed, {passed} passed): " + string.Join("; ", failures));
}
catch (Exception ex)
{
    Console.WriteLine("INTAKE_HTTP_ERROR " + ex.GetType().Name + ": " + ex.Message);
    exit = 2;
}
finally
{
    try { Directory.Delete(dir, true); } catch { }
}
return exit;

internal sealed class ZeroJevScorer : IJevScorer
{
    public Task<IReadOnlyDictionary<string, double>> ScoreAsync(string taskText, CancellationToken cancellationToken) =>
        Task.FromResult<IReadOnlyDictionary<string, double>>(new Dictionary<string, double> { ["client_meddling"] = 0.0, [JevGate.VagueKey] = 0.0 });
}

internal sealed class SmokeHost : IRunHost
{
    public int Started;
    public string LastTask = "";
    public Task<RunConclusion>? StartRun(string task) => StartRun(task, null);
    public Task<RunConclusion>? StartRun(string task, RunOptions? options)
    {
        Started++;
        LastTask = task;
        return Task.Run(async () => { await Task.Delay(100); return new RunConclusion("success", "done: " + task, null); });
    }
    public void Stop(string? taskKey) { }
    public Task<string?> CaptureScreenshotAsync(string? taskKey, CancellationToken ct) => Task.FromResult<string?>(null);
    public Task<JsonObject> CapturePageAsync(string taskKey, string? expectedUrl, string mode, string selector, string regex, string? directory, int maxMatches, CancellationToken ct) =>
        Task.FromResult(new JsonObject { ["status"] = "error" });
}
