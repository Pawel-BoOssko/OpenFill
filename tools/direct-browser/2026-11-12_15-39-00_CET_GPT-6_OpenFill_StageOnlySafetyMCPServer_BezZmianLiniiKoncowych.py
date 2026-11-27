# 2026-11-12 15:39 CET | GPT-6. Stage only 3 MCP server safety edits preserving original mixed EOL bytes.
import pathlib, subprocess
root=pathlib.Path(r"C:\Users\pboru\Documents\Projects\OpenFill-SelfChatSteering-Current-20261110")
rel="src/OpenFill.Core/Mcp/McpServer__v0.24__2026-10-28_1648.cs"
def git(*args, payload=None):
    return subprocess.check_output(["git","-C",str(root),*args],input=payload)
src=git("show","HEAD:"+rel).decode("utf-8")
edits=[
('''                    ["start_url"] = Prop("string", "Required only for execution_mode=local_plan_v1_draft: absolute http(s) URL with no credentials or fragment. The browser navigates there before the one-call local plan."),''',
 '''                    ["start_url"] = Prop("string", "Required only for execution_mode=local_plan_v1_draft: absolute http(s) URL with no credentials or fragment. The browser navigates there before the one-call local plan."),
                    ["max_cost_usd"] = Prop("number", "Optional HARD stop per task in USD, 0.001..50. The current in-flight model request can exceed the cap; no new model/browser action runs after reaching it. Other site cost limits still apply."),
                    ["max_duration_seconds"] = Prop("integer", "Optional wall-clock lifetime of this task, 10..36000 seconds, including waiting and setup. On expiry cancel this task only."),
                    ["max_idle_seconds"] = Prop("integer", "Optional no-progress watchdog, 15..3600 seconds; default 180. Count model steps, not repeated polling; human-input waiting is excluded."),'''),
('''"openfill_start_task" => await _tasks.StartAsync(Str(args, "task"), wait, _cts.Token, Str(args, "continue_task_id"), Str(args, "title"), Str(args, "requester"), Str(args, "chat"), Str(args, "idempotency_key"), Str(args, "execution_mode"), Str(args, "start_url")),''',
 '''"openfill_start_task" => await _tasks.StartAsync(Str(args, "task"), wait, _cts.Token, Str(args, "continue_task_id"), Str(args, "title"), Str(args, "requester"), Str(args, "chat"), Str(args, "idempotency_key"), Str(args, "execution_mode"), Str(args, "start_url"),
                    OptionalDouble(args, "max_cost_usd"), OptionalInt(args, "max_duration_seconds"), OptionalInt(args, "max_idle_seconds")),'''),
('''    private static int Int(JsonObject? a, string key, int fallback)''',
 '''    private static double? OptionalDouble(JsonObject? a, string key)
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

    private static int Int(JsonObject? a, string key, int fallback)''')
]
working=(root/rel).read_text(encoding="utf-8-sig").replace("\r\n","\n")
for old,new in edits:
    target=old if src.count(old)==1 else old.replace("\n","\r\n")
    if src.count(target)!=1: raise SystemExit("NO_ONE_MATCH: "+old[:60])
    insertion=new.replace("\n","\r\n") if "\r\n" in target else new
    src=src.replace(target,insertion)
    if new not in working: raise SystemExit("WORKTREE_NOT_MATCHED: "+new[:60])
blob=git("hash-object","-w","--stdin",payload=src.encode("utf-8")).decode().strip()
subprocess.check_call(["git","-C",str(root),"update-index","--cacheinfo",f"100644,{blob},{rel}"])
print("MCPSERVER_STAGED_ONLY",blob,"bytes",len(src.encode("utf-8")))

