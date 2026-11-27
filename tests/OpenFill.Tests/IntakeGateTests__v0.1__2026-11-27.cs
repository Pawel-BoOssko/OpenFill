// OpenFill - Metadata: wersja 0.1, data 2026-11-27 19:00
// Etap 2: intake gate (B1 completeness, B2 ScriptDock, JEV vague_task, refusal log). Fixture: real TaskText from the task history.
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenFill.Core.Mcp;

namespace OpenFill.Tests;

public static class IntakeGateTests
{
    private const string Chat1 = "https://chatgpt.com/c/6af23085-51f8-83eb-a321-145f0c9e265f";
    private const string Chat2 = "https://chatgpt.com/c/6af21ec4-a9c0-83ed-a996-10af68622c60";
    private const string Chat3 = "https://chatgpt.com/c/6b0611f4-6910-83ed-bbe3-1b54092900ed";
    private const string ChatAccount = "ChatGPT, konto pboosko (Paweł Boruta-Ośko)";

    private static Dictionary<string, string> Fixture()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "fixtures", "intake_set__v1.0__2026-11-27.json");
        var o = JsonNode.Parse(File.ReadAllText(path))!.AsObject();
        return o.Where(kv => kv.Key.StartsWith("OF-")).ToDictionary(kv => kv.Key, kv => kv.Value!.GetValue<string>());
    }

    private sealed class Rig
    {
        public readonly List<(string Rule, string Excerpt, string Who)> Log = new();
        public readonly FakeRunHost Host = new();
        public readonly ScriptedJevScorer Scorer = new() { Scores = new Dictionary<string, double> { ["client_meddling"] = 0.0, [JevGate.VagueKey] = 0.0 } };
        public readonly IntakeGate Gate;
        public readonly McpTaskManager Manager;
        public Rig(bool withAreas = true)
        {
            var areas = withAreas ? ScriptDockAreas.LoadEmbedded() : new ScriptDockAreas(new List<ScriptDockArea>(), "test:none");
            Gate = new IntakeGate(areas, (r, e, w) => Log.Add((r, e, w)));
            Dir = Path.Combine(Path.GetTempPath(), "intake_" + Guid.NewGuid().ToString("N")[..8]);
            Manager = new McpTaskManager(Host, Dir, TimeSpan.FromSeconds(2), new JevGate(Scorer), Gate);
        }
        public readonly string Dir;
        public Task<JsonObject> Send(string task, string? pageUrl = null, string? account = null, string? expected = null,
            string? reason = null, string? key = null) =>
            Manager.StartAsync(task, 0, default, requester: "Claude Bishop", chat: "Intake test", idempotencyKey: key,
                pageUrl: pageUrl, account: account, expectedResult: expected, scriptDockUnavailableReason: reason);
        public static string St(JsonObject r) => r["status"]?.GetValue<string>() ?? "";
    }

    public static async Task RunAsync()
    {
        var fx = Fixture();

        await T.Section("Etap 2.1/2.2 PASS: ChatGPT rename tasks (e997, 7b17) with the new fields", async () =>
        {
            var rig = new Rig();
            var a = await rig.Send(fx["OF-20261109-2243-e997"], Chat1, ChatAccount, "nazwa czatu po zmianie");
            T.Check("e997 accepted (status " + Rig.St(a) + ")", a["task_id"] is not null && Rig.St(a) is "running" or "done");
            T.Eq("e997 host started", 1, rig.Host.Started);
            var rig2 = new Rig();
            var b = await rig2.Send(fx["OF-20261109-2309-7b17"], Chat2, ChatAccount, "aktualny tytuł czatu");
            T.Check("7b17 accepted (status " + Rig.St(b) + ")", b["task_id"] is not null && Rig.St(b) is "running" or "done");
            T.Eq("7b17 host started", 1, rig2.Host.Started);
            T.Eq("no refusals logged", 0, rig.Log.Count + rig2.Log.Count);
        });

        await T.Section("Etap 2.2: Pawel's 25.11 pattern (button names, order, waits) passes completeness and vagueness", async () =>
        {
            var task = fx["OF-20261125-0856-e1b8"];
            T.Contains("fixture is the 25.11 pattern", task, "odczekaj 10 s");
            // Without ScriptDock areas the 25.11 pattern goes through the intake gate and the JEV gate (vague score 0) untouched.
            var rig = new Rig(withAreas: false);
            var r = await rig.Send(task, Chat3, ChatAccount, "kliknięto wyślij: tak/nie");
            T.Check("25.11 pattern accepted (status " + Rig.St(r) + ")", r["task_id"] is not null && Rig.St(r) is "running" or "done");
            T.Eq("host started", 1, rig.Host.Started);
            // Details are not a defect for the local rules either.
            var gate = new IntakeGate(new ScriptDockAreas(new List<ScriptDockArea>(), "test:none"));
            T.Eq("intake allow", "allow", gate.Review(new IntakeRequest(task, Chat3, ChatAccount, "kliknięto wyślij", null, null, "x")).Status);
        });

        await T.Section("Etap 2.3: the 25.11 send-to-ChatGPT pattern is a ScriptDock area: first B2, then accepted with a reason", async () =>
        {
            var task = fx["OF-20261125-0856-e1b8"];
            var rig = new Rig();
            var first = await rig.Send(task, Chat3, ChatAccount, "kliknięto wyślij: tak/nie");
            T.Eq("first refused", IntakeGate.StatusScriptDock, Rig.St(first));
            T.Eq("nothing started", 0, rig.Host.Started);
            T.Contains("B2 text", first["message"]!.GetValue<string>(), "ZLECENIE NIEPRZYJĘTE. Wysyłka wiadomości do czatu ChatGPT robi się w ScriptDocku");
            var again = await rig.Send(task, Chat3, ChatAccount, "kliknięto wyślij: tak/nie",
                reason: "ScriptDock nie ma skryptu do tego czatu projektowego");
            T.Check("second accepted with a reason (status " + Rig.St(again) + ")", again["task_id"] is not null && Rig.St(again) is "running" or "done");
            T.Eq("host started once", 1, rig.Host.Started);
        });

        await T.Section("Etap 2.1 REJECT: 1422-5209 (+35%), 233f, 83ef, 5fa9 get B1 with the list of missing items", async () =>
        {
            foreach (var id in new[] { "OF-20261030-1422-5209", "OF-20261117-2056-233f", "OF-20261030-1523-83ef", "OF-20261104-1602-5fa9" })
            {
                var rig = new Rig();
                var r = await rig.Send(fx[id]);
                T.Eq(id + " rejected", IntakeGate.StatusIncomplete, Rig.St(r));
                T.Eq(id + " nothing started", 0, rig.Host.Started);
                var msg = r["message"]!.GetValue<string>();
                T.Check(id + " B1 prefix", msg.StartsWith("ZLECENIE NIEPRZYJĘTE. Brakuje: "));
                T.Contains(id + " lists page address", msg, "adres strony");
                T.Contains(id + " lists expected result", msg, "oczekiwany wynik");
                T.Contains(id + " gives a correct example", msg, "Poprawny przykład");
                T.Check(id + " missing array", r["missing"] is JsonArray { Count: >= 2 });
                T.Check(id + " logged as B1", rig.Log.Any(l => l.Rule == IntakeGate.RuleCompleteness && l.Excerpt.Length > 10));
            }
            var r1 = await new Rig().Send(fx["OF-20261030-1422-5209"]);
            T.Contains("+35% is called out as no concrete value", r1["message"]!.GetValue<string>(), "konkretne wartości");
            var r2 = await new Rig().Send(fx["OF-20261117-2056-233f"]);
            T.Contains("233f lists the account (logged-in ChatGPT)", r2["message"]!.GetValue<string>(), "konto (pole account)");
        });

        await T.Section("Etap 2.1: the rejected tasks pass once they carry concrete data (rules are about data, not about words)", async () =>
        {
            var rig = new Rig();
            var ok = await rig.Send("Wejdź na https://xyz.com/ogloszenie123 (konto: xyz.com, Paweł, login p@x.pl). Zmień cenę z 666 zł na 667 zł w polu \"Cena\" i naciśnij \"Zapisz\".",
                null, "xyz.com, Paweł Boruta-Ośko, login p@x.pl", "cena widoczna po zapisie");
            T.Check("good example accepted (status " + Rig.St(ok) + ")", ok["task_id"] is not null);
            T.Eq("host started", 1, rig.Host.Started);
            var gate = rig.Gate;
            T.Eq("no login needed -> no account required", "allow",
                gate.Review(new IntakeRequest("Otwórz https://example.com i podaj tytuł strony.", null, null, "tytuł strony", null, null, "x")).Status);
            T.Eq("login needed -> account required", IntakeGate.StatusIncomplete,
                gate.Review(new IntakeRequest("Otwórz https://example.com i zaloguj się, potem podaj imię z profilu.", null, null, "imię", null, null, "x")).Status);
            T.Eq("missing expected_result alone", IntakeGate.StatusIncomplete,
                gate.Review(new IntakeRequest("Otwórz https://example.com i podaj tytuł strony.", null, null, null, null, null, "x")).Status);
            T.Eq("page_url field replaces the address in the text", "allow",
                gate.Review(new IntakeRequest("Podaj tytuł strony.", "https://example.com", null, "tytuł", null, null, "x")).Status);
        });

        await T.Section("Etap 2.3: LinkedIn invitation - first send B2, second with reason accepted, repeat without reason refused again", async () =>
        {
            var task = fx["OF-20261127-1350-46b5"];
            var rig = new Rig();
            var url = "https://www.linkedin.com/in/jcvekris";
            var acct = "LinkedIn, Paweł Boruta-Ośko";
            var first = await rig.Send(task, url, acct, "kliknięto Send tak/nie");
            T.Eq("first -> rejected_scriptdock", IntakeGate.StatusScriptDock, Rig.St(first));
            T.Contains("names LinkedIn", first["message"]!.GetValue<string>(), "LinkedIn robi się w ScriptDocku");
            T.Eq("nothing started", 0, rig.Host.Started);
            var noReason = await rig.Send(task, url, acct, "kliknięto Send tak/nie");
            T.Eq("same task without a reason is refused again", IntakeGate.StatusScriptDock, Rig.St(noReason));
            var viaField = await rig.Send(task, url, acct, "kliknięto Send tak/nie", reason: "ScriptDock nie ma skryptu na zaproszenie z notatką");
            T.Check("second with reason accepted (status " + Rig.St(viaField) + ")", viaField["task_id"] is not null);
            T.Eq("host started once", 1, rig.Host.Started);
            // The reason may also be a sentence in the text; matching is by content.
            var rig2 = new Rig();
            await rig2.Send(task, url, acct, "wynik ok");
            var viaText = await rig2.Send(task + " ScriptDock nie może: skrypt zaproszeń jest zepsuty od wczoraj.", url, acct, "wynik ok");
            T.Check("reason as a sentence in the text accepted (status " + Rig.St(viaText) + ")", viaText["task_id"] is not null);
            // A reason sent the very first time does not skip the first refusal.
            var rig3 = new Rig();
            var early = await rig3.Send(task, url, acct, "wynik ok", reason: "ScriptDock nie ma skryptu");
            T.Eq("reason on the first send still refused", IntakeGate.StatusScriptDock, Rig.St(early));
            // idempotency_key recognises the repeat even when the text changed.
            var rig4 = new Rig();
            await rig4.Send(task, url, acct, "wynik ok", key: "inv-1");
            var byKey = await rig4.Send("Wejdź na https://www.linkedin.com/in/jcvekris i wyślij zaproszenie z notatką Hello.", url, acct, "wynik ok", reason: "ScriptDock nie ma skryptu", key: "inv-1");
            T.Check("repeat recognised by idempotency_key (status " + Rig.St(byKey) + ")", byKey["task_id"] is not null);
        });

        await T.Section("Etap 2.3: areas come from the configuration file, not from code", async () =>
        {
            var emb = ScriptDockAreas.LoadEmbedded();
            foreach (var n in new[] { "LinkedIn", "WhatsApp", "Airbnb", "Wysyłka wiadomości do czatu ChatGPT" })
                T.Check("embedded area " + n, emb.Areas.Any(a => a.Name == n));
            T.Check("web.whatsapp.com listed", emb.Areas.Any(a => a.Domains.Contains("web.whatsapp.com")));
            var dir = Path.Combine(Path.GetTempPath(), "areas_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            File.WriteAllText(Path.Combine(dir, ScriptDockAreas.FileName), "{\"areas\":[{\"name\":\"Testowy\",\"domains\":[\"example.org\"]}]}");
            var over = ScriptDockAreas.Load(dir);
            T.Eq("override file replaces the list", 1, over.Areas.Count);
            var gate = new IntakeGate(over);
            T.Eq("override area refuses", IntakeGate.StatusScriptDock,
                gate.Review(new IntakeRequest("Wejdź na https://example.org/x i podaj tytuł.", null, null, "tytuł", null, null, "x")).Status);
            T.Eq("LinkedIn no longer an area with this override", "allow",
                gate.Review(new IntakeRequest("Wejdź na https://www.linkedin.com/in/x i podaj nagłówek profilu.", null, "LinkedIn, Paweł", "nagłówek", null, null, "x")).Status);
            File.WriteAllText(Path.Combine(dir, ScriptDockAreas.FileName), "{broken");
            T.Eq("broken override falls back to the embedded list", emb.Areas.Count, ScriptDockAreas.Load(dir).Areas.Count);
            T.Eq("chat rename is not the send area", "allow",
                new IntakeGate(emb).Review(new IntakeRequest(fx["OF-20261109-2243-e997"], Chat1, ChatAccount, "nazwa", null, null, "x")).Status);
        });

        await T.Section("Etap 2.1: JEV second question vague_task (advisory/reject_vague), fail-open", async () =>
        {
            var rig = new Rig();
            var okTask = "Wejdź na https://xyz.com/a (konto: xyz.com, Paweł, login p@x.pl). Zmień cenę z 1 zł na 2 zł.";
            rig.Scorer.Scores = new Dictionary<string, double> { ["client_meddling"] = 0.1, [JevGate.VagueKey] = 0.97 };
            var v = await rig.Send(okTask, null, "xyz.com, Paweł, p@x.pl", "cena po zapisie");
            T.Eq("vague -> rejected_vague", JevGate.VagueStatus, Rig.St(v));
            T.Eq("vague: nothing started", 0, rig.Host.Started);
            T.Eq("vague: exact message", JevGate.VagueMessage, v["message"]!.GetValue<string>());
            T.Check("vague logged", rig.Log.Any(l => l.Rule == "JEV_reject_vague"));
            rig.Scorer.Scores = new Dictionary<string, double> { ["client_meddling"] = 0.1, [JevGate.VagueKey] = 0.84 };
            var below = await rig.Send(okTask, null, "xyz.com, Paweł, p@x.pl", "cena po zapisie");
            T.Check("vague below threshold accepted (status " + Rig.St(below) + ")", below["task_id"] is not null);
            var rigM = new Rig();
            rigM.Scorer.Scores = new Dictionary<string, double> { ["client_meddling"] = 0.95, [JevGate.VagueKey] = 0.95 };
            var both = await rigM.Send(okTask, null, "xyz.com, Paweł, p@x.pl", "cena po zapisie");
            T.Eq("meddling is judged first", "rejected_rewrite_needed", Rig.St(both));
            T.Check("meddling logged", rigM.Log.Any(l => l.Rule == "JEV_rejected_rewrite_needed"));
            // Fail-open: no vague score, invalid vague score, scorer exception.
            var rigF = new Rig();
            rigF.Scorer.Scores = new Dictionary<string, double> { ["client_meddling"] = 0.1 };
            T.Check("no vague score -> allow", (await rigF.Send(okTask, null, "xyz.com, Paweł, p@x.pl", "x y z"))["task_id"] is not null);
            var gate = new JevGate(new ScriptedJevScorer { Scores = new Dictionary<string, double> { ["client_meddling"] = 0.1, [JevGate.VagueKey] = double.NaN } });
            T.Eq("invalid vague score -> allow", "allow", (await gate.ReviewAsync("t", default)).Status);
            var gateThrow = new JevGate(new ScriptedJevScorer { Throw = true });
            T.Eq("scorer exception -> allow", "allow", (await gateThrow.ReviewAsync("t", default)).Status);
            var onlyVague = new JevGate(new ScriptedJevScorer { Scores = new Dictionary<string, double> { [JevGate.VagueKey] = 0.9 } });
            T.Eq("vague alone is judged", JevGate.VagueStatus, (await onlyVague.ReviewAsync("t", default)).Status);
        });

        await T.Section("Etap 2.4: every refusal is written to the log with rule, shortened text and requester", async () =>
        {
            var rig = new Rig();
            await rig.Send(fx["OF-20261030-1422-5209"]);
            await rig.Send(fx["OF-20261127-1350-46b5"], "https://www.linkedin.com/in/jcvekris", "LinkedIn, Paweł", "wynik ok");
            T.Check("B1 logged", rig.Log.Any(l => l.Rule == IntakeGate.RuleCompleteness));
            T.Check("B2 logged with the area name", rig.Log.Any(l => l.Rule == IntakeGate.RuleScriptDock + ":LinkedIn"));
            T.Check("excerpt shortened to 200 chars + ellipsis", rig.Log.All(l => l.Excerpt.Length <= 201));
            T.Check("excerpt is one line", rig.Log.All(l => !l.Excerpt.Contains('\n')));
            T.Check("requester recorded", rig.Log.All(l => l.Who.StartsWith("Claude Bishop")));
        });

        await T.Section("Etap 2: compatibility (old callers, old records, internal tasks, B3, account object)", async () =>
        {
            // A manager built without a gate behaves as before: no new field is required.
            var plain = new McpTaskManager(new FakeRunHost(), Path.Combine(Path.GetTempPath(), "plain_" + Guid.NewGuid().ToString("N")[..8]), TimeSpan.FromSeconds(2));
            var r = await plain.StartAsync("Open the page and read the title", 0, default, requester: "ChatGPT", chat: "old caller");
            T.Check("no gate: old-style task accepted", r["task_id"] is not null);
            // Old task files (without the new fields) still deserialize.
            var rec = JsonSerializer.Deserialize<McpTaskRecord>("{\"Id\":\"OF-1\",\"TaskText\":\"x\",\"Status\":\"done\"}")!;
            T.Check("old record parses", rec.Id == "OF-1" && rec.PageUrl is null && rec.Account is null && rec.ExpectedResult is null);
            // New fields are stored on the record and handed to Luna with the text.
            var rig = new Rig();
            var a = await rig.Send("Otwórz stronę i podaj tytuł.", "https://example.com", null, "tytuł strony");
            T.Check("fields accepted", a["task_id"] is not null);
            var saved = JsonSerializer.Deserialize<McpTaskRecord>(File.ReadAllText(Path.Combine(rig.Dir, a["task_id"]!.GetValue<string>() + ".json")))!;
            T.Eq("page_url stored", "https://example.com", saved.PageUrl);
            T.Eq("expected_result stored", "tytuł strony", saved.ExpectedResult);
            T.Contains("Luna gets the address", saved.TaskText, "Adres strony: https://example.com");
            T.Contains("Luna gets the expected result", saved.TaskText, "Oczekiwany wynik: tytuł strony");
            T.Eq("already in the text: not duplicated", "Wejdź na https://example.com i podaj tytuł.",
                McpTaskManager.ComposeTask("Wejdź na https://example.com i podaj tytuł.", "https://example.com", null, null));
            // Internal tasks (self chat steering) and continuations skip the gate.
            var rigI = new Rig();
            var internalTask = await rigI.Manager.StartAsync("Otwórz stronę czatu.", 0, default, requester: "OpenFill Self Chat Steering", chat: "x", skipIntake: true);
            T.Check("skipIntake accepted without fields", internalTask["task_id"] is not null);
            // Account as a JSON object.
            var acc = new JsonObject { ["account"] = new JsonObject { ["service"] = "xyz.com", ["owner"] = "Paweł", ["login"] = "p@x.pl" } };
            T.Eq("account object -> text", "xyz.com, Paweł, login p@x.pl", McpServer.AccountText(acc));
            T.Eq("account text kept", "xyz.com, Paweł", McpServer.AccountText(new JsonObject { ["account"] = "xyz.com, Paweł" }));
            T.Check("no account -> null", McpServer.AccountText(new JsonObject()) is null);
            // B3: the sentence appended to every start_task answer.
            T.Eq("B3 text", "LinkedIn, WhatsApp, Airbnb i wysyłkę do czatu ChatGPT robi się w ScriptDocku; inne powtarzalne czynności też najpierw tam sprawdź.", IntakeGate.ScriptDockReminder);
        });
    }
}
