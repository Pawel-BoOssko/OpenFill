// OpenFill - Metadata: wersja 1.0, data 2026-11-27 23:00
// Etap 5: orphan cleanup at start (5.1), hard step limit (5.3), honest result_kind (5.4), model outage reason (5.5).
using System.Text.Json;
using System.Text.Json.Nodes;
using OpenFill.Core;
using OpenFill.Core.Agent;
using OpenFill.Core.Browser;
using OpenFill.Core.Cdp;
using OpenFill.Core.Config;
using OpenFill.Core.Hosting;
using OpenFill.Core.Logging;
using OpenFill.Core.Mcp;
using OpenFill.Core.Model;

namespace OpenFill.Tests;

public static class Etap5Tests
{
    private static string S(JsonObject o, string key) => o[key]?.GetValue<string>() ?? "";

    private static McpTaskRecord Rec(string id, string status, string? outcome, string? stop, string? summary = null, int steps = 0) => new()
    {
        Id = id, TaskText = "ETAP5_FIXTURE " + id, Status = status, Outcome = outcome, StopReason = stop, Summary = summary, Steps = steps,
        Requester = "Claude Bishop · Etap5", CreatedUtc = DateTime.UtcNow.AddMinutes(-5), UpdatedUtc = DateTime.UtcNow.AddMinutes(-4)
    };

    private static void Save(string dir, McpTaskRecord r) =>
        File.WriteAllText(Path.Combine(dir, r.Id + ".json"), JsonSerializer.Serialize(r));

    public static async Task RunAsync()
    {
        await T.Section("Etap 5.1: orphans (running/needs_input, no live run) are recovered at start and their domain locks freed", async () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "of5_orphans_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            try
            {
                Save(dir, Rec("OF-20261127-0001-aaaa", "running", null, null));
                Save(dir, Rec("OF-20261127-0002-bbbb", "needs_input", null, null));
                Save(dir, Rec("OF-20261127-0003-cccc", "done", "success", "model_finish"));
                var host = new FakeRunHost();
                host.Locks.TryAcquire("OF-20261127-0001-aaaa", "mcp", "ghost", new[] { "example.com" });
                host.Locks.TryAcquire("OF-20261127-0002-bbbb", "mcp", "ghost", new[] { "example.org" });
                host.Locks.TryAcquire("OF-20261127-0003-cccc", "mcp", "other", new[] { "example.net" });
                var manager = new McpTaskManager(host, dir, TimeSpan.FromSeconds(2));
                T.Eq("two orphans recovered", 2, manager.RecoverOrphansAtStartup());
                var a = JsonSerializer.Deserialize<McpTaskRecord>(File.ReadAllText(Path.Combine(dir, "OF-20261127-0001-aaaa.json")))!;
                T.Eq("running -> interrupted", "interrupted", a.Status);
                T.Eq("outcome partial", "partial", a.Outcome ?? "");
                T.Eq("crash_interrupted", "crash_interrupted", a.StopReason ?? "");
                T.Eq("needs_input -> interrupted", "interrupted",
                    JsonSerializer.Deserialize<McpTaskRecord>(File.ReadAllText(Path.Combine(dir, "OF-20261127-0002-bbbb.json")))!.Status);
                T.Eq("finished task untouched", "done",
                    JsonSerializer.Deserialize<McpTaskRecord>(File.ReadAllText(Path.Combine(dir, "OF-20261127-0003-cccc.json")))!.Status);
                T.Check("domain of orphan 1 free", host.Locks.HolderOf("example.com") is null);
                T.Check("domain of orphan 2 free", host.Locks.HolderOf("example.org") is null);
                T.Check("lock of a task that is not an orphan kept", host.Locks.HolderOf("example.net") is not null);
                T.Eq("second start recovers nothing", 0, manager.RecoverOrphansAtStartup());
                var st = await manager.StatusAsync("OF-20261127-0001-aaaa", 0, default);
                T.Eq("status interrupted", "interrupted", S(st, "status"));
                T.Eq("result_kind uncertain for a crashed task", "uncertain", S(st, "result_kind"));
                T.Eq("no host started", 0, host.Started);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        });

        await T.Section("Etap 5.4/5.5: result_kind done / not_done / uncertain / done_partial, model outage as its own reason", async () =>
        {
            var dir = Path.Combine(Path.GetTempPath(), "of5_kind_" + Guid.NewGuid().ToString("N")[..8]);
            Directory.CreateDirectory(dir);
            try
            {
                Save(dir, Rec("OF-20261127-1001-aaaa", "done", "success", "model_finish", "all good"));
                Save(dir, Rec("OF-20261127-1002-bbbb", "done", "partial", "model_partial", "stopped early", 12));
                var batch = Rec("OF-20261127-1003-cccc", "done", "partial", "model_partial", "10 of 25", 40);
                batch.VerifiedBatchTotal = 25;
                batch.VerifiedActions = Enumerable.Range(1, 10).Select(i => new VerifiedAction("person" + i, 25, "ok", "https://example.com/", DateTime.UtcNow)).ToList();
                Save(dir, batch);
                Save(dir, Rec("OF-20261127-1004-dddd", "failed", "failed", "model_api_error", "HTTP 429 insufficient_quota", 0));
                Save(dir, Rec("OF-20261127-1005-eeee", "failed", "failed", "model_network_error", "connection reset", 7));
                Save(dir, Rec("OF-20261127-1006-ffff", "failed", "failed", "model_or_runtime_error", "something broke", 3));
                var manager = new McpTaskManager(new FakeRunHost(), dir, TimeSpan.FromSeconds(2));
                var done = await manager.StatusAsync("OF-20261127-1001-aaaa", 0, default);
                T.Eq("success -> done", "done", S(done, "result_kind"));
                T.Eq("outcome field still there", "success", S(done, "outcome"));
                var nd = await manager.StatusAsync("OF-20261127-1002-bbbb", 0, default);
                T.Eq("partial without effect -> not_done", "not_done", S(nd, "result_kind"));
                T.Eq("outcome field unchanged (partial)", "partial", S(nd, "outcome"));
                T.Contains("not_done has a reason", S(nd, "result_reason"), "model_partial");
                var dp = await manager.StatusAsync("OF-20261127-1003-cccc", 0, default);
                T.Eq("batch 10 of N -> done_partial", "done_partial", S(dp, "result_kind"));
                T.Eq("done_partial lists the items", 10, dp["result_items"]!.AsArray().Count);
                T.Contains("done_partial reason counts", S(dp, "result_reason"), "10 z 25");
                var api = await manager.StatusAsync("OF-20261127-1004-dddd", 0, default);
                T.Eq("API outage with no steps -> not_done", "not_done", S(api, "result_kind"));
                T.Contains("reason names the model outage", S(api, "result_reason"), "awaria modelu: model_api_error");
                T.Check("model_failure flag", api["model_failure"]?.GetValue<bool>() == true);
                T.Check("owner notification field present", api["owner_notification_needed"]?.GetValue<bool>() == true);
                var net = await manager.StatusAsync("OF-20261127-1005-eeee", 0, default);
                T.Eq("network outage after steps -> uncertain", "uncertain", S(net, "result_kind"));
                T.Contains("network reason", S(net, "result_reason"), "awaria modelu: model_network_error");
                var other = await manager.StatusAsync("OF-20261127-1006-ffff", 0, default);
                T.Eq("ordinary failure -> not_done", "not_done", S(other, "result_kind"));
                T.Check("ordinary failure is not flagged as model outage", other["model_failure"] is null);
            }
            finally { try { Directory.Delete(dir, true); } catch { } }
        });

        await T.Section("Etap 5.3: hard step limit 150 ends the task partial with 'limit kroków'", async () =>
        {
            T.Eq("default hard limit", 150, new AppConfig().HardMaxSteps);
            var root = Path.Combine(Path.GetTempPath(), "openfill_test_hardlimit_" + Guid.NewGuid().ToString("N")[..6]);
            var paths = new AppPaths("test", root);
            paths.EnsureCreated();
            using var log = new EventLog(paths.Logs, paths.Runs);
            var browser = new BrowserController(new CdpSession(new NullCdpConnection()), log);
            // Old effective ceiling was 90 + 5 extensions = 540 steps; now 150.
            var config = new AppConfig { Model = "gpt-6.1-sol", ReasoningEffort = "low", MaxSteps = 90, MaxStepExtensions = 5 };
            var registry = new ToolRegistry(browser, log, config, new OutputLimiter(paths.Overflow, 1000), new SiteNotesStore(paths.Notes, log), new HeadlessInteraction(), new GapRecorder(paths.GapsFile, log));
            var looping = new ScriptedModel(JsonNode.Parse("""
              {"id":"r","output":[{"type":"function_call","id":"f","call_id":"c","name":"get_console","arguments":"{}"}]}
            """)!.AsObject());
            var r = await new AgentRunner(looping, registry, config, log).RunAsync("never ends");
            T.Eq("limit -> partial", "partial", r.Status);
            T.Contains("reason says limit kroków", r.Summary ?? "", "Limit kroków");
            T.Eq("exactly 150 model requests", 150, looping.Requests.Count);
        });
    }
}
