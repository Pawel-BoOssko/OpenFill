# 2026-11-12 15:37 CET | GPT-6 | OpenFill staged surgical AppHost safety patch.
# Construct staged blob from HEAD, not dirty working tree, to preserve concurrent Telegram changes.
import pathlib, subprocess

root = pathlib.Path(r"C:\Users\pboru\Documents\Projects\OpenFill-SelfChatSteering-Current-20261110")
rel = "src/OpenFill.Core/Hosting/AppHost__v0.23__2026-10-29_0807.cs"

def git(*args, payload=None):
    return subprocess.check_output(["git","-C",str(root),*args],input=payload)

original = git("show", "HEAD:" + rel).decode("utf-8")
s = original
replacements = [
("        public CancellationTokenSource Cts { get; } = new();",
 """        public CancellationTokenSource Cts { get; } = new();
        public CancellationTokenSource DeadlineStop { get; } = new();
        public Task? DeadlineTask { get; set; }"""),
("""            _runs[key] = st;
            _numberByKey[key] = st.Number;""",
 """            _runs[key] = st;
            if (options?.Safety?.MaxDurationSeconds is { } maxSeconds)
            {
                st.DeadlineTask = Task.Run(async () =>
                {
                    try
                    {
                        await Task.Delay(TimeSpan.FromSeconds(maxSeconds), st.DeadlineStop.Token);
                        StopWithReason(st.Key, "max_duration_seconds");
                    }
                    catch (OperationCanceledException) when (st.DeadlineStop.IsCancellationRequested) { }
                });
            }
            _numberByKey[key] = st.Number;"""),
("result = await run.FillAsync(prompt, ct, options?.Verified, options?.ExecutionMode);",
 "result = await run.FillAsync(prompt, ct, options?.Verified, options?.ExecutionMode, options?.Safety, () => st.State == \"waiting\");"),
("""                "upgrade_interrupted" => new RunConclusion("interrupted", "The task was interrupted by an OpenFill upgrade.", result.SiteKnowledge),""",
 """                "upgrade_interrupted" => new RunConclusion("interrupted", "The task was interrupted by an OpenFill upgrade.", result.SiteKnowledge),
                "max_duration_seconds" => new RunConclusion("failed", "The task reached its requested maximum duration and was cancelled.", result.SiteKnowledge,
                    FinishReason: "max_duration_seconds"),"""),
("""        st.Cts.Dispose();
        SendState();""",
 """        st.DeadlineStop.Cancel();
        if (st.DeadlineTask is not null)
        {
            try { await st.DeadlineTask; } catch (OperationCanceledException) { }
        }
        st.DeadlineStop.Dispose();
        st.Cts.Dispose();
        SendState();""")
]
for old, new in replacements:
    actual_old = old if s.count(old) == 1 else old.replace("\n","\r\n")
    hits = s.count(actual_old)
    if hits != 1:
        raise SystemExit(f"STAGED_PATCH_REFUSED: expected 1 match, got {hits} for {old[:55]}")
    actual_new = new.replace("\n","\r\n") if "\r\n" in actual_old else new
    s = s.replace(actual_old,actual_new)
working = (root / rel).read_text(encoding="utf-8-sig").replace("\r\n","\n")
for _, new in replacements:
    if new not in working:
        raise SystemExit(f"WORKTREE_NOT_UPDATED: {new[:55]}")
blob = git("hash-object","-w","--stdin",payload=s.encode("utf-8")).decode().strip()
subprocess.check_call(["git","-C",str(root),"update-index","--cacheinfo",f"100644,{blob},{rel}"])
print(f"STAGED_APPHOST_ONLY {blob} bytes={len(s.encode('utf-8'))} replacements={len(replacements)}")

