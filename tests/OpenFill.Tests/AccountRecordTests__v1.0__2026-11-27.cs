// OpenFill - Metadata: wersja 1.0, data 2026-11-27 21:30
// Etap 3: account record store, account_record in the task result, openfill_credentials, reset guard (code).
using System.Text.Json.Nodes;
using OpenFill.Core.Agent;
using OpenFill.Core.Mcp;

namespace OpenFill.Tests;

public static class AccountRecordTests
{
    private static string S(JsonObject o, string key) => o[key]?.GetValue<string>() ?? "";

    public static async Task RunAsync()
    {
        await T.Section("Etap 3.1: one store, full record, old entries still work", () =>
        {
            var service = "of3-store-test.example";
            var login = "store.user@example.com";
            try
            {
                var saved = AccountRecordStore.Save(new AccountRecord(service, "Anna Test, kontekst", login, "Pw-One-1", "reset", ""));
                T.Check("record saved", saved.Saved);
                T.NotContains("save message hides password", saved.Message, "Pw-One-1");
                var found = AccountRecordStore.Lookup(service, null);
                T.Eq("record found by service", 1, found.Count);
                T.Eq("owner kept", "Anna Test, kontekst", found[0].Owner);
                T.Eq("source kept", "reset", found[0].Source);
                T.Eq("password kept", "Pw-One-1", found[0].Password);
                T.Check("created_utc filled", found[0].CreatedUtc.Length > 10);
                T.Eq("owner filter hit", 1, AccountRecordStore.Lookup(service, "anna").Count);
                T.Eq("owner filter miss", 0, AccountRecordStore.Lookup(service, "nobody-here").Count);
                T.Check("bad source rejected", !AccountRecordStore.Save(new AccountRecord(service, "", login, "x", "bogus", "")).Saved);
                T.Check("login tools see the same entry", ImportedCredentialVault.ListForDomain(service).Any(a => a.Login == login));
                // Overwrite keeps one entry.
                AccountRecordStore.Save(new AccountRecord(service, "Anna Test, kontekst", login, "Pw-Two-2", "reset", ""));
                var again = AccountRecordStore.Lookup(service, null);
                T.Eq("overwrite keeps one record", 1, again.Count);
                T.Eq("overwrite updates password", "Pw-Two-2", again[0].Password);
                // An old-style entry (no record metadata, e.g. Firefox import) is still readable and has the default source.
                var oldLogin = "old.style@example.com";
                ImportedCredentialVault.Save("https://" + service, oldLogin, "Old-Pw-3");
                var old = AccountRecordStore.Lookup(service, oldLogin);
                T.Eq("old-style entry readable", 1, old.Count);
                T.Eq("old-style password", "Old-Pw-3", old.Count > 0 ? old[0].Password : "");
                ImportedCredentialVault.Delete("https://" + service, oldLogin);
            }
            finally { AccountRecordStore.Delete(service, login); }
            return Task.CompletedTask;
        });

        await T.Section("Etap 3.2/3.3: account_record in the result, task_text save, openfill_credentials", async () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "of3_rec_" + Guid.NewGuid().ToString("N")[..8]);
            var host = new FakeRunHost();
            var saved = new List<AccountRecord>();
            var manager = new McpTaskManager(host, dir, TimeSpan.FromSeconds(5))
            {
                AccountSaver = r => { saved.Add(r); return (true, "ok"); },
                RecordLookup = (svc, own) => saved.Where(r => r.Service.Contains(svc ?? "")).ToList()
            };
            var r1 = await manager.StartAsync("ACCOUNT_RECORD_TEST create the account", 5, default, requester: "Claude Bishop", chat: "Of3 test");
            var snap = r1;
            for (var i = 0; i < 20 && S(snap, "status") == "running"; i++)
                snap = await manager.StatusAsync(S(r1, "task_id"), 2, default);
            T.Contains("summary names the record", snap.ToJsonString(), "Rekord konta");
            var rec = snap["account_record"] as JsonObject;
            T.Check("account_record present", rec is not null);
            T.Eq("account_record service", "pracuj.pl", rec is null ? "" : S(rec, "service"));
            T.Eq("account_record owner", "Hanna Test, job applications", rec is null ? "" : S(rec, "owner"));
            T.Eq("account_record login", "hanna.test@example.com", rec is null ? "" : S(rec, "login"));
            T.Eq("account_record password", "Rec-Pass-77", rec is null ? "" : S(rec, "password"));
            T.Eq("account_record source", "created", rec is null ? "" : S(rec, "source"));

            // 3.2c: password given in the order, task succeeded -> saved as task_text.
            saved.Clear();
            var r2 = await manager.StartAsync("Zaloguj sie na https://www.pracuj.pl/konto. login: jan.kowalski@example.com hasło: Sekret-123 i sprawdz wiadomosci", 5, default,
                requester: "Claude Bishop", chat: "Of3 test 2", account: "pracuj.pl, Jan Kowalski");
            for (var i = 0; i < 20 && S(r2, "status") == "running"; i++) r2 = await manager.StatusAsync(S(r2, "task_id"), 2, default);
            T.Eq("task_text record saved once", 1, saved.Count);
            if (saved.Count > 0)
            {
                T.Eq("task_text source", "task_text", saved[0].Source);
                T.Eq("task_text login", "jan.kowalski@example.com", saved[0].Login);
                T.Eq("task_text password", "Sekret-123", saved[0].Password);
                T.Eq("task_text service", "pracuj.pl", saved[0].Service);
                T.Contains("task_text owner", saved[0].Owner, "Jan Kowalski");
            }
            T.Contains("snapshot has account_record for task_text", r2.ToJsonString(), "account_record");

            // 3.3: lookup tool.
            T.Contains("openfill_credentials advertised", McpServer.ToolList().ToJsonString(), "openfill_credentials");
            var found = manager.Credentials("pracuj.pl", null, "Claude Bishop", "Of3 test 2");
            T.Eq("lookup ok", "ok", S(found, "status"));
            T.Contains("lookup returns password", found.ToJsonString(), "Sekret-123");
            var none = manager.Credentials("nothing-here.example", null, "Claude Bishop", "Of3 test 2");
            T.Eq("lookup not_found", "not_found", S(none, "status"));
            T.Eq("lookup needs a service", "error", S(manager.Credentials("", null, "Claude Bishop", "Of3 test 2"), "status"));
        });

        await T.Section("Etap 3.4: allow_password_reset reaches the run; ResetGuard detection", async () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "of3_rst_" + Guid.NewGuid().ToString("N")[..8]);
            var host = new FakeRunHost();
            var manager = new McpTaskManager(host, dir, TimeSpan.FromSeconds(5));
            await manager.StartAsync("plain task A", 3, default, requester: "Claude Bishop", chat: "Of3 reset A");
            T.Check("default allow_password_reset is false", host.LastRunOptions is { AllowPasswordReset: false });
            await manager.StartAsync("plain task B", 3, default, requester: "Claude Bishop", chat: "Of3 reset B", allowPasswordReset: true);
            T.Check("explicit allow_password_reset=true reaches RunOptions", host.LastRunOptions is { AllowPasswordReset: true });

            foreach (var url in new[] { "https://x.pl/forgot-password", "https://x.pl/auth/reset", "https://x.pl/recovery", "https://x.pl/Account/ForgotPassword",
                "https://x.pl/zapomnialem-hasla", "https://x.pl/login?action=lostpassword", "https://x.pl/#/forgot", "https://x.pl/magic-link" })
                T.Check("reset url detected: " + url, ResetGuard.CheckUrl(url) is not null);
            foreach (var url in new[] { "https://x.pl/login", "https://x.pl/reset-filters", "https://x.pl/recovery-room-booking", "https://x.pl/offers?query=reset", "https://x.pl/" })
                T.Check("normal url not blocked: " + url, ResetGuard.CheckUrl(url) is null);
            foreach (var text in new[] { "Nie pamiętam hasła", "Zapomniałem hasła?", "Forgot your password?", "Forgot password", "Przypomnij hasło", "Send me a magic link" })
                T.Check("reset text detected: " + text, ResetGuard.CheckText(text) is not null);
            foreach (var text in new[] { "Zaloguj się", "Sign in", "Hasło", "Password", "Pokaż hasło" })
                T.Check("normal text not blocked: " + text, ResetGuard.CheckText(text) is null);
            T.Contains("B5 summary format", ResetGuard.Summary("pracuj.pl", "a@b.pl"), "Resetu nie wykonano");
            await Task.CompletedTask;
        });
    }
}
