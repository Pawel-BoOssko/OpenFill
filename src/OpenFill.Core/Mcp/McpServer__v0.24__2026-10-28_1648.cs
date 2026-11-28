// AUTH_BEFORE_CAPTURE_20261030
// SOURCE_MCP_CAPTURE_20261030
// OpenFill - Metadata: wersja 0.24, data 2026-10-28 16:48
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using OpenFill.Core.Agent;
using OpenFill.Core.Config;

namespace OpenFill.Core.Mcp;

/// <summary>
/// Minimal MCP server over Streamable HTTP (stateless, JSON responses). Hand-written on purpose: the tool
/// definitions are exact JSON Schema objects (no "$schema" key, additionalProperties=false, annotations),
/// which is the shape ChatGPT in Chat mode accepts. The endpoint is /mcp/{secret}; any other path is 404.
/// </summary>
public sealed class McpServer : IAsyncDisposable
{
    private static readonly string[] KnownProtocols = { "2025-11-25", "2025-06-18", "2025-03-26", "2024-11-05" };

    private readonly McpTaskManager _tasks;
    private readonly IJevMessageInspector? _jevInspector;
    private readonly string _secret;
    private readonly Action<string>? _log;
    private readonly HttpListener _listener = new();
    private readonly CancellationTokenSource _cts = new();

    public int Port { get; }

    private readonly string? _shotsDir;
    private readonly FileTransfer? _files;
    private readonly string? _sharedFolder;
    private readonly string? _operationalDatabasePath;
    private readonly SelfChatBindingStore _selfChatBindings;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, SelfChatSteering.Context>
        _pendingSelfChats = new(StringComparer.Ordinal);

    // A06 OF-000026: MCP capture lookup must use the SAME configured shared
    // directory as PageCaptureService and the file-transfer endpoint.
    // Never reconstruct a separate path from UserProfile.
    private string SharedCaptureDirectory => Path.Combine(
        _sharedFolder ?? throw new InvalidOperationException("mcp_shared_folder_unavailable"),
        "captures");
    private string SharedFilterDirectory => Path.Combine(
        _sharedFolder ?? throw new InvalidOperationException("mcp_shared_folder_unavailable"),
        "filters");

    /// <summary>Address of the MCP endpoint as the caller sees it (public when there is one). Screenshot links are built from it.</summary>
    public string? LinkBase { get; set; }

    public McpServer(McpTaskManager tasks, string secret, int port = 0, Action<string>? log = null, string? screenshotsDir = null, string? sharedFolder = null, IJevMessageInspector? jevInspector = null, string? operationalDatabasePath = null)
    {
        _shotsDir = screenshotsDir;
        _sharedFolder = string.IsNullOrWhiteSpace(sharedFolder)
            ? null : Path.GetFullPath(sharedFolder);
        _files = _sharedFolder is null ? null : new FileTransfer(_sharedFolder);
        _operationalDatabasePath = operationalDatabasePath;
        _selfChatBindings = new SelfChatBindingStore(operationalDatabasePath);
        _tasks = tasks;
        _jevInspector = jevInspector;
        _secret = secret;
        _log = log;
        Port = port > 0 ? port : FreePort();
    }

    private static int FreePort()
    {
        var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        var p = ((IPEndPoint)l.LocalEndpoint).Port;
        l.Stop();
        return p;
    }

    public void Start()
    {
        _listener.Prefixes.Add($"http://127.0.0.1:{Port}/");
        _listener.Prefixes.Add($"http://localhost:{Port}/");
        _listener.Start();
        _ = Task.Run(LoopAsync);
    }

    private async Task LoopAsync()
    {
        while (!_cts.IsCancellationRequested)
        {
            HttpListenerContext ctx;
            try { ctx = await _listener.GetContextAsync(); }
            catch { break; }
            _ = Task.Run(() => HandleAsync(ctx));
        }
    }

    private async Task HandleAsync(HttpListenerContext ctx)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        try
        {
            var path = (req.Url?.AbsolutePath ?? "/").TrimEnd('/');
            var expected = Encoding.UTF8.GetBytes("/mcp/" + _secret);

            // Scoped 192-bit file tokens stand on their own; resource links do not expose the MCP master secret.
            const string filesSegment = "/files/";
            if (_files is not null && (req.HttpMethod == "GET" || req.HttpMethod == "PUT") &&
                path.StartsWith(filesSegment, StringComparison.Ordinal))
            {
                await _files.ServeAsync(ctx, path[filesSegment.Length..]);
                return;
            }

            // GET /mcp/<secret>/shots/<file>.jpg - a screenshot taken through openfill_screenshot (the secret in the path is the credential).
            const string shotsSegment = "/shots/";
            if (req.HttpMethod == "GET" && path.Length > expected.Length + shotsSegment.Length)
            {
                var head = Encoding.UTF8.GetBytes(path[..expected.Length]);
                if (head.Length == expected.Length && CryptographicOperations.FixedTimeEquals(expected, head)
                    && path.Substring(expected.Length).StartsWith(shotsSegment, StringComparison.Ordinal))
                {
                    await ServeScreenshotAsync(res, path[(expected.Length + shotsSegment.Length)..]);
                    return;
                }
            }

            var actual = Encoding.UTF8.GetBytes(path);
            if (expected.Length != actual.Length || !CryptographicOperations.FixedTimeEquals(expected, actual))
            {
                await WriteAsync(res, 404, "text/plain", "Not found");
                return;
            }
            switch (req.HttpMethod)
            {
                case "POST": break;
                case "OPTIONS": res.StatusCode = 204; res.Close(); return;
                default:
                    res.AddHeader("Allow", "POST");
                    await WriteAsync(res, 405, "text/plain", "Method not allowed");
                    return;
            }

            string body;
            using (var sr = new StreamReader(req.InputStream, Encoding.UTF8)) body = await sr.ReadToEndAsync();
            JsonNode? parsed;
            try { parsed = JsonNode.Parse(body); }
            catch { await WriteAsync(res, 400, "application/json", Rpc.Error(null, -32700, "Parse error").ToJsonString()); return; }

            if (parsed is JsonArray batch)
            {
                var replies = new JsonArray();
                foreach (var item in batch)
                    if (item is JsonObject o && await HandleMessageAsync(o, req) is { } r) replies.Add(r);
                if (replies.Count == 0) { res.StatusCode = 202; res.Close(); return; }
                await WriteAsync(res, 200, "application/json", replies.ToJsonString());
                return;
            }
            if (parsed is JsonObject single)
            {
                var reply = await HandleMessageAsync(single, req);
                if (reply is null) { res.StatusCode = 202; res.Close(); return; }
                await WriteAsync(res, 200, "application/json", reply.ToJsonString());
                return;
            }
            await WriteAsync(res, 400, "application/json", Rpc.Error(null, -32600, "Invalid request").ToJsonString());
        }
        catch (Exception ex)
        {
            _log?.Invoke("MCP request failed: " + ex.Message);
            try { await WriteAsync(res, 500, "text/plain", "Internal error"); } catch { }
        }
    }

    private async Task ServeScreenshotAsync(HttpListenerResponse res, string name)
    {
        // Only names produced by CaptureScreenshotAsync: letters, digits and dashes, ending in .jpg - no path tricks.
        if (_shotsDir is null || !System.Text.RegularExpressions.Regex.IsMatch(name, @"^[A-Za-z0-9\-]{1,80}\.jpg$"))
        {
            await WriteAsync(res, 404, "text/plain", "Not found");
            return;
        }
        var file = Path.Combine(_shotsDir, name);
        if (!File.Exists(file)) { await WriteAsync(res, 404, "text/plain", "Not found"); return; }
        var bytes = await File.ReadAllBytesAsync(file);
        res.StatusCode = 200;
        res.ContentType = "image/jpeg";
        res.AddHeader("Cache-Control", "private, no-store");
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    private static async Task WriteAsync(HttpListenerResponse res, int status, string contentType, string text)
    {
        var bytes = Encoding.UTF8.GetBytes(text);
        res.StatusCode = status;
        res.ContentType = contentType + "; charset=utf-8";
        res.ContentLength64 = bytes.Length;
        await res.OutputStream.WriteAsync(bytes);
        res.Close();
    }

    // ------------------------------------------------------------------ JSON-RPC

    private async Task<JsonObject?> HandleMessageAsync(JsonObject msg, HttpListenerRequest req)
    {
        var method = msg["method"]?.GetValue<string>();
        var id = msg["id"];
        if (method is null || id is null) return null; // client response or notification: nothing to answer
        switch (method)
        {
            case "initialize":
                return Rpc.Result(id, Initialize(msg["params"] as JsonObject));
            case "ping":
                return Rpc.Result(id, new JsonObject());
            case "tools/list":
                return Rpc.Result(id, new JsonObject { ["tools"] = ToolList() });
            case "tools/call":
                return Rpc.Result(id, await CallToolAsync(msg["params"] as JsonObject, req));
            default:
                return Rpc.Error(id, -32601, "Method not found: " + method);
        }
    }

    private static JsonObject Initialize(JsonObject? p)
    {
        var wanted = p?["protocolVersion"]?.GetValue<string>();
        var version = wanted is not null && KnownProtocols.Contains(wanted) ? wanted : "2025-06-18";
        return new JsonObject
        {
            ["protocolVersion"] = version,
            ["capabilities"] = new JsonObject { ["tools"] = new JsonObject { ["listChanged"] = false } },
            ["serverInfo"] = new JsonObject { ["name"] = "openfill-mcp", ["version"] = BuildInfo.Version, ["build"] = BuildInfo.Describe() },
            ["instructions"] = ServerInstructions
        };
    }

    // Instrukcja serwera MCP dla czatow: tekst zatwierdzony przez Pawla (Zalacznik A planu 27.11.2026).
    private const string ServerInstructions = """
OpenFill: jak zlecać

OpenFill to narzędzie, nie agent. Wykonuje w przeglądarce na komputerze SATANAMD dokładnie to, co dostanie. Nie zna Twojej rozmowy ani projektu.

Zanim zlecisz:
- LinkedIn, WhatsApp, Airbnb i wysyłkę wiadomości do czatu ChatGPT robi się w ScriptDocku. Każdą inną powtarzalną czynność też najpierw sprawdź na liście skryptów ScriptDocka. OpenFill jest do rzeczy nowych i jednorazowych.
- Pocztę, kalendarz i pliki obsłuż konektorem, nie przeglądarką.

Zlecenie to jedna operacja i zawiera:
- pełny adres strony,
- konto: serwis, czyje, login,
- co zrobić, z wartościami: „zmień cenę z 666 zł na 667 zł", nie „podnieś o 10%",
- nazwy przycisków i menu, jeśli je znasz,
- co ma wrócić i po czym poznać, że zrobione.
Zlecenie bez tych danych nie zostanie przyjęte; dostaniesz listę braków. Kilka pozycji to kilka zleceń.

Konta i hasła:
- Zanim poprosisz kogokolwiek o hasło, zapytaj OpenFill o rekord konta (serwis, czyje).
- Hasło, którego OpenFill nie ma, podaj w zleceniu; zostanie zapisane.
- OpenFill nie resetuje haseł sam. Reset jest tylko wtedy, gdy napiszesz to wprost.
- Po założeniu konta dostajesz rekord: serwis, czyje, login, hasło. Zapisz go w dokumentacji projektu.

Gdy potrzebny jest człowiek:
- Status „czeka na człowieka" podaje serwis, konto i czego brakuje. Od razu napisz użytkownikowi jedno zdanie: „Poproszę o: <czynność> w oknie OpenFill na SATANAMD, serwis X, konto Y". Pilnuj zadania do końca i sam kontynuuj.
- Nie odsyłaj użytkownika do logowania poza OpenFillem.

Po wyniku:
- Wynik to „zrobione", „nie zrobione: powód" albo „niepewne". Przy „niepewne" i po przerwaniu nie ponawiaj zapisu ani wysyłki, najpierw sprawdź skutek.

Wiadomość do czatu, jeśli idzie przez OpenFill, zlecaj wyłącznie tym wzorem:
„Wejdź na stronę czatu: <ADRES_CZATU> i odczekaj 10 s. Jeśli widać przycisk zatrzymaj, naciśnij go i odczekaj 30 s. W okienku wysyłania wklej wiadomość o treści: "<TREŚĆ>". Odczekaj 10 s. Naciśnij przycisk wyślij i odczekaj 20 s. Nie czytaj potwierdzenia, nie czekaj na odpowiedź."
""";

    // ------------------------------------------------------------------ tools

    private static JsonObject Prop(string type, string description) => new() { ["type"] = type, ["description"] = description };

    private static JsonObject ToolDef(string name, string description, JsonObject props, string[] required, bool idempotent, bool readOnly = false) => new()
    {
        ["name"] = name,
        ["description"] = description,
        ["inputSchema"] = new JsonObject
        {
            ["type"] = "object",
            ["properties"] = props,
            ["required"] = new JsonArray(required.Select(r => (JsonNode)r).ToArray()),
            ["additionalProperties"] = false
        },
        ["annotations"] = new JsonObject
        {
            ["readOnlyHint"] = readOnly,
            ["destructiveHint"] = false,
            ["idempotentHint"] = idempotent,
            ["openWorldHint"] = true
        }
    };

    public static JsonArray ToolList()
    {
        JsonObject wait() => Prop("integer", "Seconds to wait for progress before returning (0-30, default 25).");
        JsonObject taskId() => Prop("string", "Task id returned by openfill_start_task. Optional while only one task is open; required when several are open.");
        return new JsonArray
        {
            ToolDef("openfill_self_chat_identity",
                "This tool may work only with ChatGPT. Claude support is unverified. Return calling chat's stable session identity when OpenAI MCP metadata exists. Native ChatGPT/Claude URL ID requires unique browser verification; never confuse MCP transport session ID with native conversation ID.",
                new JsonObject {
                    ["platform"] = Prop("string", "Optional chatgpt or claude; may be obtained from metadata"),
                    ["fallback_id"] = Prop("string", "OPTIONAL. 20-32 random alphanumeric ASCII characters. MUST be visibly printed in THIS chat before passing to MCP; use to find exact native URL if session ID cannot be converted."),
                    ["wait_seconds"] = wait()
                }, Array.Empty<string>(), idempotent:true, readOnly:true),
            ToolDef("openfill_self_chat_name",
                "This tool may work only with ChatGPT. Claude support is unverified. Read the title of THIS chat only. First publish a random 20-32 alphanumeric fallback_id visibly in the calling conversation, then pass the same token. One-token search only if no direct URL.",
                new JsonObject {
                    ["platform"] = Prop("string", "Optional chatgpt or claude; automatically detected for ChatGPT when session metadata exists"),
                    ["fallback_id"] = Prop("string", "REQUIRED: first generate one random 20-32 character ASCII letters/digits token and WRITE IT as a visible message in THIS chat, not only in tool arguments or a file; pass the exact token. Browser searches this token once."),
                    ["wait_seconds"] = wait()
                }, new[] {"fallback_id"}, idempotent:true, readOnly:true),
            ToolDef("openfill_self_chat_rename",
                "This tool may work only with ChatGPT. Claude support is unverified. Rename only THIS calling chat. First publish a random 20-32 alphanumeric fallback_id visibly in this conversation, then pass it unchanged. No preceding ID lookup. When native URL known, open direct; otherwise one exact-token search.",
                new JsonObject {
                    ["new_name"] = Prop("string", "Exact new title, 1-120 printable characters"),
                    ["platform"] = Prop("string", "Optional chatgpt or claude"),
                    ["fallback_id"] = Prop("string", "Generate random 20-32 alphanumeric ASCII token. Publish the EXACT token visibly in THIS conversation before calling. Pass the token in fallback_id; OpenFill searches it once if direct URL is unavailable."),
                    ["wait_seconds"] = wait()
                }, new[] {"new_name", "fallback_id"}, idempotent:false),
            ToolDef("openfill_self_chat_archive",
                "This tool may work only with ChatGPT. Claude support is unverified. Archive only THIS calling chat. First publish a random 20-32 alphanumeric fallback_id visibly in this chat, pass unchanged. Direct URL when known; else one exact-token search.",
                new JsonObject {
                    ["platform"] = Prop("string", "Optional chatgpt or claude"),
                    ["fallback_id"] = Prop("string", "Generate random 20-32 alphanumeric ASCII token. Publish the EXACT token visibly in THIS conversation before calling. Pass the token in fallback_id; OpenFill searches it once if direct URL is unavailable."),
                    ["wait_seconds"] = wait()
                }, new[] {"fallback_id"}, idempotent:false),
            ToolDef("openfill_self_chat_move_project",
                "This tool may work only with ChatGPT. Claude support is unverified. Move only THIS calling chat to the named project. First publish random 20-32 alphanumeric fallback_id visibly in this chat, pass unchanged. Direct URL when known, otherwise one search by exact token.",
                new JsonObject {
                    ["project_name"] = Prop("string", "Unique exact target project name, 1-150 characters"),
                    ["platform"] = Prop("string", "Optional chatgpt or claude"),
                    ["fallback_id"] = Prop("string", "Generate random 20-32 alphanumeric ASCII token. Publish the EXACT token visibly in THIS conversation before calling. Pass the token in fallback_id; OpenFill searches it once if direct URL is unavailable."),
                    ["wait_seconds"] = wait()
                }, new[] {"project_name", "fallback_id"}, idempotent:false),
            ToolDef("openfill_start_task",
"""
API/MCP FIRST: Check the connected API/MCP tools available to your own client before starting browser automation. Read/search/send Gmail mail, calendar events and Drive files through their connectors, not through a browser. This is a routing preference, not a blanket prohibition; never claim a connector exists without checking. AUTHENTICATION EXCEPTION: Luna within OpenFill may itself read email in its own browser to obtain one-time login codes or sign-in links needed in the current task.

LinkedIn, WhatsApp, Airbnb and sending messages to a ChatGPT chat are done in ScriptDock; check its script list first for any other repeatable task. OpenFill is for new, one-off things.

OpenFill is a tool, not an agent. It performs in a real browser (the user's own logged-in sessions, computer SATANAMD) exactly the operation you describe. It does not know your conversation or project. Luna, the model inside, only decides how to click it through; it does not guess a missing address, account or value and does not explore. If a fact is missing it finishes with the list of what is missing.

### ONE TASK = ONE OPERATION

The task contains: the full page address; the account (service, whose account, login); what to do, with concrete values; names of buttons and menus if you know them; what must come back and how to tell it is done. Several items are several tasks.

Good task: "Go to https://xyz.com/ogloszenie123 (account: xyz.com, Pawel Boruta-Osko, login pawel@example.com). Change the price from 666 PLN to 667 PLN in the field 'Cena' and press 'Zapisz'. Return the price visible after saving."

Bad task: "Log in to xyz.com and raise the prices of my listings by 10%." (no address, no values, several operations, exploration)

### INCOMPLETE TASKS ARE REJECTED, NOTHING STARTS

OpenFill checks every new task before it starts anything. Pass the facts in the fields page_url, account and expected_result (or put the address in the text):
- no page address (page_url or a full address in the text) -> rejected;
- no expected_result (what must come back, how to tell it is done) -> rejected;
- no account when the page needs signing in -> rejected;
- a change given only as a relative amount ("by 35%") or several operations in one task -> rejected.
A rejection (status rejected_incomplete or rejected_vague) lists exactly what is missing and gives one correct example; nothing was started, so just correct the task and send it again. Button names, click order and waiting times in seconds are welcome and never a reason to reject; only "just in case" prohibitions and instructions for obstacles are (rejected_rewrite_needed).
A task in a ScriptDock area (LinkedIn, WhatsApp, Airbnb, sending a message to a ChatGPT chat) is refused the first time (status rejected_scriptdock). If ScriptDock cannot do it, send the same task again with scriptdock_unavailable_reason (or the sentence "ScriptDock nie moze: <reason>" in the text) and it is executed. OpenFill never checks what ScriptDock has.

For sending a message to a chat through OpenFill when ScriptDock cannot do it, use only this exact task template:
„Wejdź na stronę czatu: <ADRES_CZATU> i odczekaj 10 s. Jeśli widać przycisk zatrzymaj, naciśnij go i odczekaj 30 s. W okienku wysyłania wklej wiadomość o treści: "<TREŚĆ>". Odczekaj 10 s. Naciśnij przycisk wyślij i odczekaj 20 s. Nie czytaj potwierdzenia, nie czekaj na odpowiedź."

State whether OpenFill may save and submit or is read-only. State exactly which values must be in the final summary; the task giver does not see intermediate browser results.

### ACCOUNTS AND PASSWORDS

Name the exact account in the task (service, whose, login). The browser can be signed in to several accounts of the same site. Give the password if you have it; OpenFill saves it. OpenFill does not reset or recover passwords unless the task says so explicitly; a rejected password ends the task as not done with the reason. After creating an account or changing a password OpenFill returns the account record (service, whose, login, password); keep it in the project documentation. Account creation explicitly requested does not need extra authorization; OpenFill accepts mandatory terms and declines optional consents.

### WHEN A HUMAN IS NEEDED

If it waits for the person at the computer (waiting_for_user), tell the user at once in one sentence what to do, in which OpenFill window, on which computer, for which service and account. Monitor with openfill_task_status (each call waits up to 30 seconds) and continue yourself. If it asks you a question (needs_input), answer with openfill_reply using available data. Do not restart the task because login or human input is needed.

### PARALLEL TASKS AND DOMAIN LOCKING

Several tasks can run concurrently, each in its own browser tab, which remains open afterwards. A website can be used by only ONE task at a time; if another task works on the same site, OpenFill returns domain_busy and identifies the conflicting task. Run tasks on the same website sequentially.

### TASK CONTINUATION

To resume an earlier task, correct its work or complete unfinished actions, pass its task ID as continue_task_id. OpenFill reopens the previous task's browser tab and gives its agent the earlier task context. After a partial or failed result do not send the same question again under different wording: build on the earlier result and change the method.

### FILES AND SHARED STORAGE

OpenFill runs on the user's own PC (SATANAMD) and sees only files on that PC. For attachments to web forms give the FULL local file path and say which file is for which field. Check shared_folder.exists in openfill_info before relying on shared storage.

### COST AND RESOURCE LIMITS

OpenFill monitors its own execution cost. Expensive tasks may return a warning or be stopped. A website whose budget has been exhausted may return status blocked until the user lifts the restriction.

### RESULT AND STATUS HANDLING

Returns a task_id and a status: running, needs_input, waiting_for_user, done, failed, blocked, busy, domain_busy, needs_identity (requester or chat missing: nothing was started; refresh the tool definitions and call again with both fields), or a rejection with nothing started: rejected_incomplete (list of missing items), rejected_vague (no concrete values or several operations), rejected_scriptdock (ScriptDock area), rejected_rewrite_needed (superfluous "just in case" instructions). Every answer of this tool ends with the field scriptdock_reminder.

While status is running or waiting_for_user, call openfill_task_status with the task_id.

Check the final summary against the success criteria you gave. When the result is uncertain or the task was interrupted, do not repeat a save or send; first check the effect.

For external applications such as Networking Radar, supply a unique idempotency_key for each intended event registration (including the user and event identity). A repeated request with the same key does not start another registration; status idempotency_conflict means the key was reused for a different task. On completion, status=done is NOT evidence of success: check outcome=success and the verified registration details in summary. Request confirmation number, ticket or proof of registration; if not verified, the result must be partial or failed.
""",
                new JsonObject
                {
                    ["task"] = Prop("string", "What OpenFill should do, with all needed data. Be specific."),
                    ["continue_task_id"] = Prop("string", "Optional. Id of an earlier task to continue in its browser tab."),
                    ["requester"] = Prop("string", "REQUIRED. Your own fixed name, the same string in every call and in every tool of this workspace, exactly as written: 'Claude Bishop', 'Claude Papa' or 'ChatGPT' (never 'Bishop', never 'Claude', never varied). OpenFill refuses the task without it. It sets the first colour of the browser tab, cards, events and history."),
                    ["chat"] = Prop("string", "REQUIRED. The fixed name of this chat (for example 'Skakanka', 'Lupus website'): chosen once, then the same string in every call from this chat and in every tool of this workspace. OpenFill refuses the task without it. It sets the second colour, so the person sees at once which chat of which model asked for the task."),
                    ["title"] = Prop("string", "Optional. A short name for the task (2 to 5 words, for example 'Skakanka - Google Business profile'). It is shown on the browser tab and on the cards in the OpenFill window, so the person can tell the tasks apart."),
                    ["idempotency_key"] = Prop("string", "Optional stable caller request ID (1-128 ASCII letters, digits, dot, dash, underscore or colon). Reusing it with the same requester/chat and identical task returns the existing task_id, including after restart. Reusing it for different task text returns idempotency_conflict. Recommended for event registrations; distinct users/events need distinct keys."),
                    ["execution_mode"] = Prop("string", "Optional EXPLICIT opt-in: local_plan_v1_draft. One bounded plan from Luna then local same-origin link navigation and draft textbox editing, verified locally; no save/send/submit, no automatic fallback. Requires start_url. Omit for normal tasks."),
                    ["start_url"] = Prop("string", "Required only for execution_mode=local_plan_v1_draft: absolute http(s) URL with no credentials or fragment. The browser navigates there before the one-call local plan."),
                    ["page_url"] = Prop("string", "The full address of the page to work on (https://...). Optional in the schema, but a task with neither this field nor a full address in the text is rejected (nothing starts)."),
                    ["account"] = Prop("string", "The account to work as: service, whose, login, for example 'xyz.com, Pawel Boruta-Osko, login pawel@example.com' (a JSON object {service, owner, login} is also accepted). Required when the page needs signing in; otherwise the task is rejected (nothing starts)."),
                    ["expected_result"] = Prop("string", "What must come back and how to tell it is done, for example 'the price visible after saving'. A task without it is rejected (nothing starts)."),
                    ["scriptdock_unavailable_reason"] = Prop("string", "Only for re-sending a task that was refused as a ScriptDock area (LinkedIn, WhatsApp, Airbnb, sending to a ChatGPT chat): why ScriptDock cannot do it. With a reason the same task is accepted. OpenFill does not check ScriptDock."),
                    ["max_cost_usd"] = Prop("number", "Optional HARD stop per task in USD, 0.001..50. The current in-flight model request can exceed the cap; no new model/browser action runs after reaching it. Other site cost limits still apply."),
                    ["max_duration_seconds"] = Prop("integer", "Optional wall-clock lifetime of this task, 10..36000 seconds, including waiting and setup. On expiry cancel this task only. Omit it to get the default limit chosen by OpenFill for this kind of task; a limit that is too short (for example 240 s) has repeatedly caused failed tasks, so set it only when you really need a shorter lifetime."),
                    ["max_idle_seconds"] = Prop("integer", "Optional no-progress watchdog, 15..3600 seconds; default 180. Count model steps, not repeated polling; human-input waiting is excluded."),
                    ["allow_password_reset"] = Prop("boolean", "Optional, default false. Set true ONLY when you explicitly order a password reset or account recovery. With false, OpenFill stops in code the moment the task enters a reset/recovery flow (and when a password is rejected) and ends with 'NIE ZROBIONE ... Resetu nie wykonano'."),
                    ["wait_seconds"] = wait()
                },
                new[] { "task", "requester", "chat" }, idempotent: false),
            ToolDef("openfill_task_status",
"""
Waits up to 30 seconds for progress of an OpenFill task and returns its current status, progress, and available results.

Possible statuses:

- running: The autonomous agent is executing the task. Continue monitoring using the same task_id.
- needs_input: OpenFill has asked the task giver one or more questions. Read all questions, use available context to answer them, and send the answers through openfill_reply. Do not start a separate task.
- waiting_for_user: OpenFill needs the person at the computer; it asks in its own window. Keep monitoring the task.
- done: The task has finished. Examine its summary and verify whether the original objective was achieved.
- failed: The task failed. Examine the reported problem before deciding whether continuation is appropriate.
- blocked: The website reached its OpenFill cost limit. Only the user can lift this restriction.
- stopped_by_user: The person at the OpenFill window deliberately stopped the task. Never restart or continue it unless explicitly instructed by the user in this chat.
- cancelled: The task was cancelled.

AUTHENTICATION:

If OpenFill requests credentials, passwords, verification codes, one-time codes, authentication links, or other information through needs_input, provide available authorized information using openfill_reply.

Do not automatically redirect authentication requests to the user when the required information is already available to the task giver.

If OpenFill is waiting_for_user, respect its existing user interaction workflow. Do not attempt to answer a waiting_for_user status using openfill_reply unless the task changes to needs_input.

TASK CONTINUITY:

A temporary interruption, authentication request, missing information, or intermediate error does not automatically justify creating a new task.

Keep the original objective and task_id. Use openfill_reply to answer questions and continue_task_id when resuming unfinished work.

Do not restart completed steps unnecessarily.

The response also includes progress steps, cost_usd, and warnings when execution becomes unusually expensive.

""",
                new JsonObject { ["task_id"] = taskId(), ["wait_seconds"] = wait() },
                Array.Empty<string>(), idempotent: true, readOnly: true),
            ToolDef("openfill_reply",
"""
Answers questions raised by the autonomous OpenFill agent while executing a task (status needs_input).

Treat these questions as requests for missing information needed to complete the original objective, not as reasons to start another task.

Before replying, examine all available information from the user's instructions, conversation context, previous tool results, and relevant accessible sources.

Provide complete, precise answers using information already available to you.

You may provide authorized passwords, authentication codes, verification links, account identifiers, and other credentials required for the task when permitted by your operating environment.

If OpenFill asks several questions simultaneously, answer ALL of them in ONE openfill_reply call. Clearly identify which answer corresponds to each question.

When possible, include relevant additional information that may prevent predictable follow-up questions.

Do not invent unknown facts, credentials, or user preferences.

If required information is genuinely unavailable, ask the user only for the missing information. Resume the same OpenFill task once the information becomes available.

Do not use openfill_reply for tasks with status waiting_for_user unless OpenFill subsequently requests input through needs_input.

After replying, monitor the same task_id using openfill_task_status. Do not assume the question was resolved until OpenFill confirms progress.
""",
                new JsonObject { ["task_id"] = taskId(), ["answer"] = Prop("string", "The answer to OpenFill's question."), ["wait_seconds"] = wait() },
                new[] { "answer" }, idempotent: false),
            ToolDef("openfill_file_transfer",
"""
Creates a short-lived (10 minutes), private HTTP URL to transfer one file up to 25 MiB without putting the file contents into MCP JSON.
Use mode=upload to PUT raw bytes from the calling machine into OpenFill's shared/incoming folder; the returned local_path may then be used in an OpenFill web task.
Use mode=download to GET an existing file by simple name from the root of OpenFill's shared folder.
Use only for user-authorized files. Filename must be a simple basename; never include a directory path. The URL is a credential: do not publish it.
The invoking environment needs an HTTP client capable of GET/PUT; do not paste file bytes or base64 into the task text.
""",
                new JsonObject { ["mode"] = Prop("string", "upload or download"), ["file"] = Prop("string", "Simple file name, not a path") },
                new[] { "mode", "file" }, idempotent: false),
            ToolDef("openfill_credentials",
"""
Returns the account records OpenFill holds (service, owner, login, password, source, created_utc) for a service and, optionally, an owner or login fragment.
Ask here before ordering a password reset and before asking the user for a password. The password is returned in clear text: use it only for the authorized task and never publish it.
No browser access and no model invocation. status not_found means OpenFill has no such record.
""",
                new JsonObject {
                    ["service"] = Prop("string", "Service address or domain fragment, for example pracuj.pl"),
                    ["owner"] = Prop("string", "Optional fragment of the owner (whose account) or of the login"),
                    ["requester"] = Prop("string", "Your own fixed name, exactly as written in every call: 'Claude Bishop', 'Claude Papa' or 'ChatGPT'."),
                    ["chat"] = Prop("string", "The fixed name of this chat, the same as in openfill_start_task.")
                },
                new[] { "service", "requester", "chat" }, idempotent: true, readOnly: true),
            ToolDef("openfill_page_snapshot",
"""
Captures the currently loaded DOM of one existing OpenFill task tab without invoking Luna and without navigating.
Sign in FIRST on a protected page, then verify the authenticated state before capture. Login pages return authentication_required and no files. A copied browser profile is not proof of a live session.
Uses the exact task_id and caller identity (requester + chat) from the original task.
The task tab must still be physically open. Optional url must match the current URL or nothing is read.
The full text/element list/HTML is written directly by C# to files, never through WebView2 downloads.
Returns compact file paths, byte counts, SHA-256, regex-match count and short preview.
Supported modes: text, elements, html, all. Optional CSS selector and case-insensitive regex.
This is a current loaded-DOM snapshot, not a complete remote-site crawl.
""",
                new JsonObject {
                    ["task_id"] = Prop("string","Exact original task id with physically open tab"),
                    ["requester"] = Prop("string","Same requester as original OpenFill task"),
                    ["chat"] = Prop("string","Same chat as original OpenFill task"),
                    ["url"] = Prop("string","Optional current URL assertion; mismatch aborts"),
                    ["mode"] = Prop("string","text, elements, html, all; default all"),
                    ["selector"] = Prop("string","CSS selector; default body"),
                    ["regex"] = Prop("string","Optional line filter for text; source retained"),
                    ["output_folder"] = Prop("string","Optional shared-relative or absolute Windows directory"),
                    ["max_matches"] = Prop("integer","Maximum filtered matches stored; default 50")
                },
                new[] { "task_id","requester","chat" }, idempotent:false, readOnly:true),
            ToolDef("openfill_operation_metrics",
"""
Compact aggregate counts from the current instance's SQLite operational ledger:
batches, items, attempts, verified, uncertain, failed, skipped, planned and evidence counts
grouped by procedure. No browser access and no model invocations.
Filters provider/account_id if supplied; empty means all accounts in this local instance.
""",
                new JsonObject {
                    ["provider"] = Prop("string", "Optional provider, e.g. linkedin"),
                    ["account_id"] = Prop("string", "Optional exact account ID")
                }, Array.Empty<string>(), idempotent:true, readOnly:true),
            ToolDef("openfill_procedures",
"""
Returns the small catalog of supported, versioned procedures and whether they are candidate, verified or suspended.
Only verified procedures are eligible for automatic deterministic execution. The ordinary OpenFill autonomous agent remains available for other tasks.
""",
                new JsonObject(), Array.Empty<string>(), idempotent: true, readOnly: true),
            ToolDef("openfill_prepare_airbnb_price_batch",
"""
Prepare Airbnb price changes for a complete inclusive date range. Requires actual per-date observed prices and evidence references. Computes old/new values, saves one operation per date, produces a file manifest. Does NOT modify the Airbnb website.
""",
                new JsonObject {
                    ["account_id"] = Prop("string", "Exact host account ID"),
                    ["listing_id"] = Prop("string", "Exact Airbnb listing ID"),
                    ["currency"] = Prop("string", "Currency code ISO 4217"),
                    ["rate_plan"] = Prop("string", "Rate plan or empty"),
                    ["request_id"] = Prop("string", "Stable caller request ID"),
                    ["requester"] = Prop("string", "Caller name"),
                    ["chat"] = Prop("string", "Caller conversation"),
                    ["first_date"] = Prop("string", "YYYY-MM-DD inclusive"),
                    ["last_date"] = Prop("string", "YYYY-MM-DD inclusive"),
                    ["percent_change"] = Prop("number", "Percentage change, e.g. 35 for +35%"),
                    ["price_decimals"] = Prop("integer", "0 or 2 decimal places"),
                    ["observations"] = new JsonObject {
                        ["type"] = "array",
                        ["items"] = new JsonObject {
                            ["type"]="object",
                            ["properties"] = new JsonObject {
                                ["date"]=Prop("string", "YYYY-MM-DD"),
                                ["old_price"]=Prop("number", "Observed existing day rate"),
                                ["source_ref"]=Prop("string", "Capture or trustworthy observed source")
                            },
                            ["required"] = new JsonArray("date","old_price","source_ref")
                        }
                    }
                },
                new[] { "account_id", "listing_id", "currency", "rate_plan", "request_id", "requester", "chat",
                         "first_date", "last_date", "percent_change", "price_decimals", "observations" },
                idempotent: true, readOnly: false),
            ToolDef("openfill_prepare_linkedin_batch",
"""
Prepare a persisted LinkedIn message batch with exact sender account, requester, chat, request ID and list of target/message pairs. One SQLite pass resolves cached threads and profile links; returns operation IDs. No navigation or sending occurs.
""",
                new JsonObject {
                    ["account_id"] = Prop("string", "Verified sender account scope"),
                    ["request_id"] = Prop("string", "Stable idempotent request ID"),
                    ["requester"] = Prop("string", "Caller name"),
                    ["chat"] = Prop("string", "Caller conversation"),
                    ["items"] = new JsonObject {
                        ["type"]="array",
                        ["items"] = new JsonObject {
                            ["type"]="object",
                            ["properties"]= new JsonObject {
                                ["target"]=Prop("string", "Exact provider ID, profile or thread URL"),
                                ["message"]=Prop("string", "Exact intended text")
                            },
                            ["required"]=new JsonArray("target","message")
                        }
                    }
                },
                new[] { "account_id", "request_id", "requester", "chat", "items" },
                idempotent: true, readOnly: false),
            ToolDef("openfill_memory_query",
"""
Queries durable OpenFill operational memory on PBOX1, scoped by exact provider and sender account.
Read-only, no WebView2. mode=identities searches provider IDs, profile links and names; mode=messages searches SQLite FTS5; mode=observations finds prior capture files by host and URL substring without a browser read.
""",
                new JsonObject {
                    ["mode"] = Prop("string", "identities, messages or observations"),
                    ["provider"] = Prop("string", "Exact provider name"),
                    ["account_id"] = Prop("string", "Known provider sender account identifier"),
                    ["search"] = Prop("string", "Provider ID, profile URL, contact name or full-text expression"),
                    ["limit"] = Prop("integer", "Maximum 100, default 20")
                },
                new[] { "mode", "provider", "search" }, idempotent: true, readOnly: true),
            ToolDef("openfill_query_capture",
"""
Search an ALREADY SAVED capture by capture_id (preferred) or a local file by source_path, without WebView2 navigation or Luna.
capture_id resolves the immutable manifest and verifies SHA256 before filtering. Historical capture data is not proof of current website state.
Accepted operations: text_literal, text_regex, text_count, json_select, ndjson_select. An empty match is not a tool failure.
""",
                new JsonObject {
                    ["capture_id"] = Prop("string", "Existing capture ID; preferred over source_path"),
                    ["file_kind"] = Prop("string", "text, elements or html; default text"),
                    ["source_path"] = Prop("string", "Legacy absolute path when capture_id is not provided"),
                    ["operation"] = Prop("string", "text_literal, text_regex, text_count, json_select, ndjson_select"),
                    ["query"] = Prop("string", "Literal text, regex or jq expression"),
                    ["max_preview_rows"] = Prop("integer", "At most 30 preview lines, default 10")
                },
                new[] { "operation", "query" }, idempotent: true, readOnly: true),
            ToolDef("openfill_screenshot",
"""
Takes a screenshot of the current OpenFill browser page and returns the JPEG image itself (an image in the tool result) plus a private URL as a fallback.

When task_id is provided, captures that task's browser tab. Without task_id, captures the tab of the newest task.

Use screenshots to inspect the current browser state, diagnose problems, verify visible results, or show the page to the user when useful.

The screenshot can help the task giver understand what OpenFill is doing without interrupting the running task.

Look at the image yourself. When a page looks empty, blocked or broken in OpenFill's report, take a screenshot and look at it before you tell the user so; do not ask the user to open the link. Share the screenshot URL whenever it helps the user inspect the page, verify a result, or continue the authorized task; no explicit request is required. Do not send the private URL to unrelated recipients.

The URL is private and contains an access secret. Do not publish it or forward it to unrelated recipients.
""",
                new JsonObject { ["task_id"] = taskId() },
                Array.Empty<string>(), idempotent: false, readOnly: true),
            ToolDef("openfill_info",
"""
Returns the OpenFill version and build date/time and a short status of active work: who is working and on which website (the "working" list; empty when no tasks are active). Does not return settings, costs or errors; use openfill_task_status for a task's details.

""",
                new JsonObject(),
                Array.Empty<string>(), idempotent: true, readOnly: true),
            ToolDef("openfill_cancel_task",
"""
Cancels an existing OpenFill task. Provide task_id to identify the task, particularly when several tasks are running.

Use cancellation when the user explicitly requests it, the task is no longer relevant, its objective has been superseded, or continuing it would be clearly inappropriate.

Do not cancel a task merely because it takes time, requires authentication, asks questions, encounters a temporary error, or needs additional information.

Prefer resolving difficulties through openfill_reply or continuing the existing task when possible.

Never automatically restart a task that was deliberately stopped by the user.

Cancellation should not be used as a substitute for ordinary task continuation or recovery.
""",
                new JsonObject { ["task_id"] = taskId() },
                Array.Empty<string>(), idempotent: true),
            ToolDef("openfill_maintenance",
"""
Controls the maintenance block of OpenFill, used before restarting or updating it.

With minutes (1-120) OpenFill blocks NEW tasks: openfill_start_task answers with status maintenance. Existing task status and replies remain readable while the application is up. For an upgrade, proceed immediately to controlled shutdown and interrupt all tasks; do NOT wait for them to finish.

With minutes=0 the block ends. Without arguments the tool only reports the state and how many tasks are still running (running_tasks).

Maintenance blocks new tasks; it does NOT itself terminate the application. For an upgrade, the LOCAL operator initiates controlled shutdown immediately regardless of running_tasks. The close flow persists interrupted statuses, presents "Teraz nastąpi aktualizacja. Wróć do nas za kilka minut.", and gives waiting clients task_id and recovery guidance. Reconnecting clients can read task status after restart. No substitute MCP server is used during the update, and no unsolicited push is possible to disconnected models.
""",
                new JsonObject
                {
                    ["minutes"] = Prop("integer", "Minutes without new tasks (1-120). 0 ends the block. Leave out to only read the state."),
                    ["reason"] = Prop("string", "Short reason shown in the OpenFill window and to callers, for example 'update to a new version'."),
                    ["requester"] = Prop("string", "Your own fixed name, exactly as written in every call: 'Claude Bishop', 'Claude Papa' or 'ChatGPT'.")
                },
                Array.Empty<string>(), idempotent: true)
        };
    }

    private static string? Str(JsonObject? a, string key) => a?[key] is JsonValue v && v.TryGetValue<string>(out var s) ? s : null;

    private static bool Bool(JsonObject? a, string key)
    {
        if (a?[key] is not JsonValue v) return false;
        if (v.TryGetValue<bool>(out var b)) return b;
        return v.TryGetValue<string>(out var s) && bool.TryParse(s, out var parsed) && parsed;
    }

    private static double? OptionalDouble(JsonObject? a, string key)
    {
        if (a?[key] is null) return null;
        if (a[key] is JsonValue v && v.TryGetValue<double>(out var number)) return number;
        return double.NaN; // Rejected before any side effects by TaskSafetyLimits.Validate.
    }

    private static int? OptionalInt(JsonObject? a, string key)
    {
        if (a?[key] is null) return null;
        if (a[key] is JsonValue v && v.TryGetValue<int>(out var number)) return number;
        return -1; // Rejected before any side effects by TaskSafetyLimits.Validate.
    }

    private static int Int(JsonObject? a, string key, int fallback)
    {
        if (a?[key] is JsonValue v)
        {
            if (v.TryGetValue<int>(out var i)) return i;
            if (v.TryGetValue<double>(out var d)) return (int)d;
            if (v.TryGetValue<string>(out var s) && int.TryParse(s, out var p)) return p;
        }
        return fallback;
    }

    private JsonObject PrepareLinkedInBatch(JsonObject? args)
    {
        if (string.IsNullOrWhiteSpace(_operationalDatabasePath))
            return new JsonObject { ["status"] = "storage_unconfigured" };
        var items = (args?["items"] as JsonArray)?.OfType<JsonObject>()
            .Select(x => new ProcedureTarget(Str(x,"target") ?? "", Str(x,"message") ?? ""))
            .ToArray() ?? [];
        return new LinkedInBatchPlanner(new OperationalMemoryStore(_operationalDatabasePath)).Prepare(
            Str(args,"account_id") ?? "", Str(args,"request_id") ?? "", items,
            Str(args,"requester") ?? "", Str(args,"chat") ?? "");
    }

    private JsonObject PrepareAirbnbBatch(JsonObject? args)
    {
        if (string.IsNullOrWhiteSpace(_operationalDatabasePath))
            return new JsonObject { ["status"] = "storage_unconfigured" };
        var culture = System.Globalization.CultureInfo.InvariantCulture;
        var observed = (args?["observations"] as JsonArray)?.OfType<JsonObject>()
            .Select(x => new AirbnbPriceObservation(
                DateOnly.ParseExact(Str(x,"date") ?? "", "yyyy-MM-dd", culture),
                decimal.Parse(x["old_price"]?.ToString() ?? "", culture),
                Str(x,"source_ref") ?? "")).ToArray() ?? [];
        return new AirbnbPricePlanner(new OperationalMemoryStore(_operationalDatabasePath)).Prepare(
            Str(args,"account_id") ?? "", Str(args,"listing_id") ?? "",
            Str(args,"currency") ?? "", Str(args,"rate_plan") ?? "",
            Str(args,"request_id") ?? "", Str(args,"requester") ?? "",
            Str(args,"chat") ?? "",
            DateOnly.ParseExact(Str(args,"first_date") ?? "", "yyyy-MM-dd", culture),
            DateOnly.ParseExact(Str(args,"last_date") ?? "", "yyyy-MM-dd", culture),
            decimal.Parse(args?["percent_change"]?.ToString() ?? "", culture),
            Int(args,"price_decimals",0), observed);
    }

    private JsonObject MemoryQuery(JsonObject? args)
    {
        if (string.IsNullOrWhiteSpace(_operationalDatabasePath))
            return new JsonObject { ["status"] = "storage_unconfigured" };
        var provider = Str(args, "provider");
        var accountId = Str(args, "account_id");
        var search = Str(args, "search");
        var mode = Str(args, "mode");
        if (string.IsNullOrWhiteSpace(provider) || string.IsNullOrWhiteSpace(search) ||
            (mode != "observations" && string.IsNullOrWhiteSpace(accountId)))
            return new JsonObject { ["status"] = "invalid_query", ["reason"] = "provider/search required; account_id required for identities and messages" };
        var memory = new OperationalMemoryStore(_operationalDatabasePath);
        var limit = Math.Clamp(Int(args, "limit", 20), 1, 100);
        var results = mode switch {
            "identities" => memory.FindIdentities(provider, accountId, search, limit),
            "messages" => memory.SearchMessages(provider, accountId, search, limit),
            "observations" => memory.RecentObservations(provider, accountId, search, limit),
            _ => null
        };
        return results is null
            ? new JsonObject { ["status"] = "invalid_mode", ["reason"] = "identities, messages or observations" }
            : new JsonObject { ["status"] = "ok", ["results"] = results, ["count"] = results.Count };
    }

    private async Task<JsonObject> RunSelfChatAsync(string action, HttpListenerRequest req, JsonObject? args, JsonObject? requestMeta)
    {
        var ctx = SelfChatSteering.Resolve(req, args, requestMeta);
        if (_selfChatBindings.TryGet(ctx.SelfSessionHash, ctx.Platform, out var nativeId))
            ctx = ctx with { NativeChatId = nativeId, IdentitySource = "server_verified_binding" };
        if (action == "identity" && (!ctx.HasFallbackId || ctx.IdentitySource == "server_verified_binding" || ctx.Platform.Length == 0))
            return SelfChatSteering.IdentityStatus(ctx);
        if (SelfChatSteering.ValidateAction(ctx, action, args) is { } rejected)
            return rejected;
        if (action == "name" && ctx.IdentitySource == "server_verified_binding" &&
            ctx.NativeChatId is not null)
        {
            var direct = await _tasks.ReadSelfChatTitleAsync(ctx.Platform, ctx.NativeChatId, _cts.Token);
            direct["identity_source"] = "server_verified_binding";
            direct["self_chat_operation"] = action;
            return direct;
        }
        var taskText = SelfChatSteering.BuildBrowserTask(ctx, action, args);
        var result = await _tasks.StartAsync(
            taskText, Math.Clamp(Int(args, "wait_seconds", 5), 0, 10), _cts.Token,
            title: "Self chat " + action,
            requester: "OpenFill Self Chat Steering",
            chat: SelfChatSteering.TaskChatLabel(ctx),
            skipIntake: true);
        result["self_chat_operation"] = action;
        result["identity_source"] = ctx.IdentitySource;
        result["verification"] = ctx.IdentitySource == "server_verified_binding" ?
            "Direct URL mode: verify target and account before action." :
            "First binding: exact visible fallback_id search, URL and account verification.";
        if (result["task_id"]?.GetValue<string>() is { } taskId)
            _pendingSelfChats[taskId] = ctx;
        await ObserveSelfChatCompletionAsync(result);
        return result;
    }
    private async Task<JsonObject> SelfChatStatusAsync(string? taskId, int wait)
    {
        if (taskId is not null && _pendingSelfChats.ContainsKey(taskId))
            wait = Math.Clamp(wait, 0, 10);
        var result = await _tasks.StatusAsync(taskId, wait, _cts.Token);
        await ObserveSelfChatCompletionAsync(result);
        return result;
    }

    private async Task<JsonObject> SelfChatReplyAsync(string? taskId, string? answer, int wait)
    {
        if (taskId is not null && _pendingSelfChats.ContainsKey(taskId))
            wait = Math.Clamp(wait, 0, 10);
        var result = await _tasks.ReplyAsync(taskId, answer, wait, _cts.Token);
        await ObserveSelfChatCompletionAsync(result);
        return result;
    }

    private async Task ObserveSelfChatCompletionAsync(JsonObject snapshot)
    {
        var id = snapshot["task_id"]?.GetValue<string>();
        if (id is null || !_pendingSelfChats.TryGetValue(id, out var context)) return;
        var status = snapshot["status"]?.GetValue<string>();
        if (status is "done")
        {
            var summary = snapshot["summary"]?.GetValue<string>();
            var outcome = snapshot["outcome"]?.GetValue<string>();
            var independentProof = false;

            if (context.IdentitySource != "server_verified_binding" &&
                context.FallbackId is not null && outcome == "success" &&
                SelfChatBindingStore.CandidateNativeId(summary) is { } candidateId)
            {
                // An LLM assertion is not enough to permanently bind a caller to a URL.
                // One additional direct CDP visit verifies the exact printed marker in
                // that chat's message pane, without further model calls or searching.
                var check = await _tasks.ReadSelfChatTitleAsync(context.Platform, candidateId,
                    _cts.Token, context.FallbackId);
                var expectedUrl = context.Platform == "chatgpt" ?
                    "https://chatgpt.com/c/" + candidateId :
                    "https://claude.ai/chat/" + candidateId;
                independentProof =
                    check["status"]?.ToString() == "ok" &&
                    check["fallback_visible"]?.ToString() == "true" &&
                    string.Equals(check["native_chat_id"]?.ToString(), candidateId,
                                  StringComparison.OrdinalIgnoreCase) &&
                    string.Equals(check["verified_url"]?.ToString(), expectedUrl,
                                  StringComparison.OrdinalIgnoreCase);
                snapshot["independent_cdp_status"] = check["status"]?.ToString();
                snapshot["independent_cdp_marker_verified"] = independentProof;
            }

            var saved = _selfChatBindings.TryRecord(context, summary, outcome,
                                                     independentlyVerified: independentProof);
            snapshot["native_url_bound"] = saved ||
                context.IdentitySource == "server_verified_binding";
            snapshot["binding_saved_now"] = saved;
            _pendingSelfChats.TryRemove(id, out _);
        }
        else if (status is "failed" or "blocked" or "cancelled" or "interrupted" or "stopped_by_user")
            _pendingSelfChats.TryRemove(id, out _);
    }

    /// <summary>The account field may be text or an object {service, owner|whose, login}; it is passed on as one line of text.</summary>
    public static string? AccountText(JsonObject? args)
    {
        var node = args?["account"];
        if (node is null) return null;
        if (node is JsonObject o)
        {
            string? Pick(params string[] keys) => keys.Select(k => o[k]?.ToString()).FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
            var parts = new List<string>();
            if (Pick("service", "serwis", "site") is { } s) parts.Add(s);
            if (Pick("owner", "whose", "czyje", "name") is { } w) parts.Add(w);
            if (Pick("login", "username", "email") is { } l) parts.Add("login " + l);
            return parts.Count == 0 ? null : string.Join(", ", parts);
        }
        var text = node.ToString();
        return string.IsNullOrWhiteSpace(text) ? null : text;
    }

    private async Task<JsonObject> CallToolAsync(JsonObject? p, HttpListenerRequest req)
    {
        var name = p?["name"]?.GetValue<string>() ?? "";
        var args = p?["arguments"] as JsonObject;
        _log?.Invoke("MCP call: " + name);
        JsonObject result;
        bool isError = false;
        try
        {
            var wait = Int(args, "wait_seconds", 25);
            result = name switch
            {
                "openfill_self_chat_identity" => await RunSelfChatAsync("identity", req, args, p?["_meta"] as JsonObject),
                "openfill_self_chat_name" => await RunSelfChatAsync("name", req, args, p?["_meta"] as JsonObject),
                "openfill_self_chat_rename" => await RunSelfChatAsync("rename", req, args, p?["_meta"] as JsonObject),
                "openfill_self_chat_archive" => await RunSelfChatAsync("archive", req, args, p?["_meta"] as JsonObject),
                "openfill_self_chat_move_project" => await RunSelfChatAsync("move_project", req, args, p?["_meta"] as JsonObject),
                "openfill_start_task" => await _tasks.StartAsync(Str(args, "task"), wait, _cts.Token, Str(args, "continue_task_id"), Str(args, "title"), Str(args, "requester"), Str(args, "chat"), Str(args, "idempotency_key"), Str(args, "execution_mode"), Str(args, "start_url"),
                    OptionalDouble(args, "max_cost_usd"), OptionalInt(args, "max_duration_seconds"), OptionalInt(args, "max_idle_seconds"),
                    Str(args, "page_url"), AccountText(args), Str(args, "expected_result"), Str(args, "scriptdock_unavailable_reason"),
                    allowPasswordReset: Bool(args, "allow_password_reset")),
                "openfill_credentials" => _tasks.Credentials(Str(args, "service"), Str(args, "owner"), Str(args, "requester"), Str(args, "chat")),
                "openfill_task_status" => await SelfChatStatusAsync(Str(args, "task_id"), wait),
                "openfill_reply" => await SelfChatReplyAsync(Str(args, "task_id"), Str(args, "answer"), wait),
                "openfill_cancel_task" => _tasks.Cancel(Str(args, "task_id")),
                "openfill_info" => _tasks.ShortInfo(),
                "openfill_full_status" => InfoResult(),
                "openfill_maintenance" => _tasks.Maintenance(args?["minutes"] is null ? null : Int(args, "minutes", 0), Str(args, "reason"), Str(args, "requester")),
                "openfill_page_snapshot" => await _tasks.PageSnapshotAsync(
                    Str(args, "task_id"), Str(args, "requester"), Str(args, "chat"), Str(args, "url"),
                    Str(args, "mode"), Str(args, "selector"), Str(args, "regex"),
                    Str(args, "output_folder"), Int(args, "max_matches", 50), _cts.Token),
                "openfill_procedures" => new JsonObject { ["status"] = "ok", ["procedures"] = ProcedureCatalog.FromEmbedded(
                    _operationalDatabasePath is null ? null : Path.Combine(
                        Path.GetDirectoryName(_operationalDatabasePath)!, "procedure-learning")).List() },
                "openfill_operation_metrics" => new OperationalMemoryStore(_operationalDatabasePath ?? throw new InvalidOperationException("Operational database unavailable")).Metrics(Str(args, "provider") ?? "", Str(args, "account_id") ?? ""),
                "openfill_prepare_linkedin_batch" => PrepareLinkedInBatch(args),
                "openfill_prepare_airbnb_price_batch" => PrepareAirbnbBatch(args),
                "openfill_memory_query" => MemoryQuery(args),
                "openfill_query_capture" => !string.IsNullOrWhiteSpace(Str(args, "capture_id"))
                    ? await CaptureArtifactQueryService.QueryAsync(
                        SharedCaptureDirectory,
                        Str(args, "capture_id") ?? "", Str(args, "file_kind") ?? "text",
                        Str(args, "operation") ?? "", Str(args, "query") ?? "",
                        SharedFilterDirectory,
                        Int(args, "max_preview_rows", 10), _cts.Token)
                    : !string.IsNullOrWhiteSpace(Str(args, "source_path"))
                        ? await FileFilterService.QueryAsync(
                            Str(args, "source_path"), Str(args, "operation"), Str(args, "query"),
                            SharedFilterDirectory,
                            Int(args, "max_preview_rows", 10), 60, _cts.Token)
                        : new JsonObject { ["status"] = "error", ["reason_code"] = "capture_reference_missing" },
                "openfill_screenshot" => await ScreenshotResultAsync(Str(args, "task_id")),
                "openfill_file_transfer" => _files is null
                    ? new JsonObject { ["status"] = "error", ["message"] = "No shared directory configured" }
                    : _files.Prepare(Str(args, "mode"), Str(args, "file"), LinkBase ?? $"http://127.0.0.1:{Port}/mcp/{_secret}"),
                _ => new JsonObject { ["status"] = "error", ["message"] = "Unknown tool: " + name }
            };
            isError = result["status"]?.GetValue<string>() == "error";
            // Appendix B3: every answer of openfill_start_task ends with this sentence (last field).
            if (name == "openfill_start_task") result["scriptdock_reminder"] = IntakeGate.ScriptDockReminder;
        }
        catch (Exception ex)
        {
            result = new JsonObject { ["status"] = "error", ["message"] = "OpenFill failed: " + ex.Message };
            isError = true;
        }
        // A screenshot travels inside the tool result as an MCP image block, so the model sees it without opening any link.
        string? imageB64 = null;
        if (result.ContainsKey("_image")) { imageB64 = result["_image"]?.GetValue<string>(); result.Remove("_image"); }
        result = await JevOutputGuard.ReviewAsync(name, result, _jevInspector, _log, _cts.Token).ConfigureAwait(false);
        var content = new JsonArray(new JsonObject { ["type"] = "text", ["text"] = result.ToJsonString() });
        if (!string.IsNullOrEmpty(imageB64)) content.Add(new JsonObject { ["type"] = "image", ["data"] = imageB64, ["mimeType"] = "image/jpeg" });
        return new JsonObject
        {
            ["content"] = content,
            ["isError"] = isError
        };
    }

    private JsonObject InfoResult()
    {
        var o = _tasks.Info();
        var mcp = new JsonObject { ["local_port"] = Port };
        try
        {
            if (LinkBase is { } link && Uri.TryCreate(link, UriKind.Absolute, out var u))
            {
                mcp["address"] = u.Scheme == "https" ? "public" : "local only";
                mcp["host"] = u.Host;
            }
        }
        catch { }
        o["mcp"] = mcp;
        return o;
    }

    private async Task<JsonObject> ScreenshotResultAsync(string? taskId)
    {
        var r = await _tasks.ScreenshotAsync(taskId, _cts.Token);
        if (r["status"]?.GetValue<string>() != "ok") return r;
        var file = r["file"]!.GetValue<string>();
        var baseUrl = (LinkBase ?? $"http://127.0.0.1:{Port}/mcp/{_secret}").TrimEnd('/');
        string? image = null;
        try
        {
            if (_shotsDir is not null && System.Text.RegularExpressions.Regex.IsMatch(file, @"^[A-Za-z0-9\-]{1,80}\.jpg$"))
                image = Convert.ToBase64String(await File.ReadAllBytesAsync(Path.Combine(_shotsDir, file), _cts.Token));
        }
        catch { }
        return new JsonObject
        {
            ["status"] = "ok",
            ["_image"] = image,
            ["url"] = _files is not null && _shotsDir is not null
                ? _files.PrepareScreenshot(Path.Combine(_shotsDir, file), baseUrl)
                : baseUrl + "/shots/" + file,
            ["note"] = "Screenshot of the OpenFill browser. Share the private link when useful to the authorized user; do not publish it to unrelated parties."
        };
    }

    public async ValueTask DisposeAsync()
    {
        _cts.Cancel();
        try { _listener.Stop(); _listener.Close(); } catch { }
        await Task.CompletedTask;
    }

    private static class Rpc
    {
        public static JsonObject Result(JsonNode? id, JsonObject result) =>
            new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["result"] = result };

        public static JsonObject Error(JsonNode? id, int code, string message) =>
            new() { ["jsonrpc"] = "2.0", ["id"] = id?.DeepClone(), ["error"] = new JsonObject { ["code"] = code, ["message"] = message } };
    }
}
