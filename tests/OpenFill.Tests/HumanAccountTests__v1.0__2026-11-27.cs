// OpenFill - Metadata: wersja 1.0, data 2026-11-27 22:20
// Etap 4: Google authuser in code (4.1), Google account check (4.2), waiting-for-human fields and Appendix B4 text (4.3).
using System.Text.Json.Nodes;
using OpenFill.Core.Agent;
using OpenFill.Core.Browser;
using OpenFill.Core.Mcp;

namespace OpenFill.Tests;

public static class HumanAccountTests
{
    private static string S(JsonObject o, string key) => o[key]?.GetValue<string>() ?? "";

    public static async Task RunAsync()
    {
        await T.Section("Etap 4.1: authuser added by code to Google addresses", () =>
        {
            const string who = "ktos@gmail.com";
            var u = GoogleAccount.ApplyAuthUser("https://mail.google.com/mail/u/0/", who);
            T.Eq("gmail address gets authuser", "https://mail.google.com/mail/u/0/?authuser=ktos@gmail.com", u);
            T.Contains("fragment kept after the query", GoogleAccount.ApplyAuthUser("https://mail.google.com/mail/u/0/#inbox", who), "?authuser=ktos@gmail.com#inbox");
            var other = GoogleAccount.ApplyAuthUser("https://mail.google.com/mail/u/0/?authuser=old@x.com&a=1", who);
            T.Contains("other authuser replaced", other, "authuser=ktos@gmail.com");
            T.NotContains("old authuser gone", other, "old@x.com");
            T.Contains("other parameters kept", other, "a=1");
            var same = "https://mail.google.com/mail/u/0/?authuser=KTOS@gmail.com";
            T.Eq("same authuser left alone", same, GoogleAccount.ApplyAuthUser(same, who));
            T.Eq("non-Google address untouched", "https://example.com/a", GoogleAccount.ApplyAuthUser("https://example.com/a", who));
            T.Eq("login that is not an e-mail: untouched", "https://mail.google.com/", GoogleAccount.ApplyAuthUser("https://mail.google.com/", "ktos"));
            T.Contains("existing query gets &authuser", GoogleAccount.ApplyAuthUser("https://studio.youtube.com/channel/UC1?foo=1", who), "?foo=1&authuser=ktos@gmail.com");
            foreach (var host in new[] { "https://business.google.com/x", "https://search.google.com/search-console", "https://analytics.google.com/analytics/web/", "https://accounts.google.com/", "https://www.youtube.com/studio", "https://drive.google.com/" })
                T.Contains("authuser on " + host, GoogleAccount.ApplyAuthUser(host, who), "authuser=ktos@gmail.com");
            var navArgs = new JsonObject { ["url"] = "https://mail.google.com/mail/u/0/" };
            T.Check("navigate arguments rewritten", GoogleAccount.RewriteArgs("navigate", navArgs, who));
            T.Contains("navigate url has authuser", S(navArgs, "url"), "authuser=ktos@gmail.com");
            var manyArgs = new JsonObject { ["steps"] = new JsonArray(new JsonObject { ["action"] = "navigate", ["url"] = "https://mail.google.com/mail/u/1/" }, new JsonObject { ["action"] = "click", ["id"] = "x" }) };
            T.Check("act_many navigate step rewritten", GoogleAccount.RewriteArgs("act_many", manyArgs, who));
            T.Contains("act_many step has authuser", manyArgs["steps"]![0]!["url"]!.ToString(), "authuser=ktos@gmail.com");
            T.Eq("OrderedEmail from the account field", "ktos@gmail.com", GoogleAccount.OrderedEmail("gmail, Jan Kowalski, login ktos@gmail.com", null) ?? "");
            return Task.CompletedTask;
        });

        await T.Section("Etap 4.1: start_url of a local plan task gets authuser", async () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "of4_url_" + Guid.NewGuid().ToString("N")[..8]);
            var host = new FakeRunHost();
            var manager = new McpTaskManager(host, dir, TimeSpan.FromSeconds(5));
            await manager.StartAsync("open the inbox", 3, default, requester: "Claude Bishop", chat: "Of4 url",
                executionMode: "local_plan_v1_draft", startUrl: "https://mail.google.com/mail/u/0/", account: "gmail, Jan, login ktos@gmail.com");
            T.Contains("RunOptions.StartUrl has authuser", host.LastRunOptions?.StartUrl ?? "", "authuser=ktos@gmail.com");
        });

        await T.Section("Etap 4.2: active Google account read from an explicit label", () =>
        {
            var en = JsonNode.Parse("""{"url":"https://mail.google.com/","buttons":[{"id":"b1","text":"Google Account: Jan Kowalski  \n(jan@gmail.com)"}]}""");
            T.Eq("English label", "jan@gmail.com", GoogleAccount.ActiveEmailOf(en) ?? "");
            var pl = JsonNode.Parse("""{"buttons":[{"id":"b1","text":"Konto Google: Pawel Boruta-Osko (pawel@firma.pl)"}]}""");
            T.Eq("Polish label", "pawel@firma.pl", GoogleAccount.ActiveEmailOf(pl) ?? "");
            T.Check("no label: unknown", GoogleAccount.ActiveEmailOf(JsonNode.Parse("""{"buttons":[{"id":"b1","text":"Send (3)"}]}""")) is null);
            T.Check("a plain e-mail in the page is not an account label", GoogleAccount.ActiveEmailOf(JsonNode.Parse("""{"headings":["Contact: info@firma.pl (office)"]}""")) is null);
            T.Check("same account, any case", GoogleAccount.SameAccount("Jan@Gmail.com", "jan@gmail.com"));
            T.Check("changing action detected", GoogleAccount.IsChangingCall("act", new JsonObject { ["action"] = "click" }));
            T.Check("scroll is not a change", !GoogleAccount.IsChangingCall("act", new JsonObject { ["action"] = "scroll" }));
            T.Check("navigate is not a change", !GoogleAccount.IsChangingCall("navigate", new JsonObject { ["url"] = "https://x" }));
            T.Check("run_js is a change", GoogleAccount.IsChangingCall("run_js", new JsonObject()));
            return Task.CompletedTask;
        });

        await T.Section("Etap 4.3: waiting_for_user returns service/account/needed/computer and the B4 text", async () =>
        {
            foreach (var (q, expected) in new[] { ("Verification code from the e-mail?", "code"), ("Podaj kod z SMS", "code"), ("Potwierdz logowanie w aplikacji na telefonie", "phone_confirmation"),
                ("Wpisz haslo do konta", "password"), ("Which date?", "other") })
                T.Eq("needed for: " + q, expected, HumanWait.ClassifyNeeded(q));

            var dir = Path.Combine(Path.GetTempPath(), "of4_wait_" + Guid.NewGuid().ToString("N")[..8]);
            var host = new FakeRunHost();
            var m = new McpTaskManager(host, dir, TimeSpan.FromSeconds(5));
            var h1 = await m.StartAsync("NEEDCODE log in and read the inbox", 5, default, requester: "Claude Bishop", chat: "Of4 wait",
                pageUrl: "https://mail.google.com/mail/u/0/", account: "gmail, Jan Kowalski, login ktos@gmail.com");
            T.Eq("status waiting_for_user", "waiting_for_user", S(h1, "status"));
            var w = h1["waiting_for_human"] as JsonObject;
            T.Check("waiting_for_human present", w is not null);
            var computer = Environment.MachineName.ToUpperInvariant();
            T.Eq("service", "mail.google.com", w is null ? "" : S(w, "service"));
            T.Eq("account", "ktos@gmail.com", w is null ? "" : S(w, "account"));
            T.Eq("needed", "code", w is null ? "" : S(w, "needed"));
            T.Eq("computer", computer, w is null ? "" : S(w, "computer"));
            var b4 = "CZEKA NA CZŁOWIEKA. Serwis: mail.google.com. Konto: ktos@gmail.com. Potrzebne: kod. Okno OpenFill na komputerze " + computer + ". Napisz to użytkownikowi teraz i pilnuj zadania.";
            T.Eq("B4 text in waiting_for_human", b4, w is null ? "" : S(w, "message_for_chat"));
            T.Contains("B4 text leads next_step", S(h1, "next_step"), b4);
            var done = await m.StatusAsync(S(h1, "task_id"), 10, default);
            for (var i = 0; i < 5 && S(done, "status") != "done"; i++) done = await m.StatusAsync(S(h1, "task_id"), 10, default);
            T.Eq("finishes after the person acts", "done", S(done, "status"));
            T.Check("no waiting_for_human after it ended", done["waiting_for_human"] is null);
        });
    }

    /// <summary>Registry-level checks (need a ToolRegistry; the caller builds one on the shared test browser).</summary>
    public static async Task RunRegistryAsync(Func<ToolRegistry> make)
    {
        await T.Section("Etap 4.1/4.2: ToolRegistry chokepoints for Google (authuser + ACCOUNT_MISMATCH)", async () =>
        {
            var g = make();
            g.LoginHint = "ktos@gmail.com";
            var nav = new JsonObject { ["url"] = "https://mail.google.com/mail/u/0/#inbox" };
            T.Check("navigate: address rewritten", g.ApplyGoogleAddress("navigate", nav));
            T.Contains("navigate: authuser from the account", S(nav, "url"), "authuser=ktos@gmail.com");
            var plain = new JsonObject { ["url"] = "https://example.com/" };
            T.Check("navigate: other site untouched", !g.ApplyGoogleAddress("navigate", plain));
            var noEmail = make(); noEmail.LoginHint = "ktos";
            T.Check("login that is not an e-mail: no rewrite", !noEmail.ApplyGoogleAddress("navigate", new JsonObject { ["url"] = "https://mail.google.com/" }));

            string Page(string url, string label) => "{\"url\":\"" + url + "\",\"title\":\"t\",\"buttons\":[{\"id\":\"b1\",\"text\":\"" + label + "\"},{\"id\":\"b2\",\"text\":\"Send\"}]}";
            g.LastPage = PageModel.From(JsonNode.Parse(Page("https://mail.google.com/mail/u/0/", "Google Account: Inny Ktos (inny@gmail.com)")));
            T.Eq("mismatch detected", "inny@gmail.com", g.GoogleAccountMismatch() ?? "");
            var tools = g.Build().ToDictionary(t => t.Name);
            var blocked = await tools["act"].Handler(new JsonObject { ["id"] = "b2", ["action"] = "click" }, CancellationToken.None);
            T.Check("changing action blocked", !blocked.Ok);
            T.Contains("ACCOUNT_MISMATCH reported", blocked.Output ?? "", "ACCOUNT_MISMATCH");
            T.Eq("conclusion finish reason", GoogleAccount.FinishReason, g.Conclusion?.FinishReason ?? "");
            T.Eq("conclusion failed", "failed", g.Conclusion?.Status ?? "");
            T.Contains("summary names the active account", g.Conclusion?.Summary ?? "", "inny@gmail.com");
            T.Contains("summary names the ordered account", g.Conclusion?.Summary ?? "", "ktos@gmail.com");

            var ok = make(); ok.LoginHint = "ktos@gmail.com";
            ok.LastPage = PageModel.From(JsonNode.Parse(Page("https://mail.google.com/mail/u/0/", "Google Account: Ktos (KTOS@gmail.com)")));
            T.Check("same account: no mismatch", ok.GoogleAccountMismatch() is null);
            var none = make(); none.LoginHint = "ktos@gmail.com";
            none.LastPage = PageModel.From(JsonNode.Parse(Page("https://mail.google.com/mail/u/0/", "Menu")));
            T.Check("no label: nothing enforced by code", none.GoogleAccountMismatch() is null);
            var elsewhere = make(); elsewhere.LoginHint = "ktos@gmail.com";
            elsewhere.LastPage = PageModel.From(JsonNode.Parse(Page("https://example.com/", "Google Account: Inny (inny@gmail.com)")));
            T.Check("non-Google page: not checked", elsewhere.GoogleAccountMismatch() is null);
        });
    }
}
