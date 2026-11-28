// SOURCE_MCP_CAPTURE_20261030
// OpenFill - Metadata: wersja 0.21, data 2026-10-28 22:16
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;
using OpenFill.Core.Agent;
using OpenFill.Core.Logging;
using OpenFill.Core.Hosting;

namespace OpenFill.Core.Mcp;

/// <summary>One task handed to OpenFill through MCP. Persisted as JSON in the tasks folder.</summary>
public sealed class McpTaskRecord
{
    public string Id { get; set; } = "";
    public string TaskText { get; set; } = "";
    public string? ExecutionMode { get; set; }
    public string? StartUrl { get; set; }
    public double? MaxCostUsd { get; set; }
    public int? MaxDurationSeconds { get; set; }
    public int? MaxIdleSeconds { get; set; }
    /// <summary>Optional stable external request identity for de-duplication.</summary>
    public string? IdempotencyKey { get; set; }
    /// <summary>Etap 2: intake fields given by the caller (optional in the schema, required by the intake gate).</summary>
    public string? PageUrl { get; set; }
    public string? Account { get; set; }
    public string? ExpectedResult { get; set; }
    public string? ScriptDockUnavailableReason { get; set; }
    /// <summary>running | needs_input | waiting_for_user | done | failed | blocked | cancelled</summary>
    public string Status { get; set; } = "running";
    /// <summary>Verdict of the inner model: success | partial | failed.</summary>
    public string? Outcome { get; set; }
    /// <summary>Origin of a terminal state; persisted separately from outcome.</summary>
    public string? StopReason { get; set; }
    public string? Summary { get; set; }
    /// <summary>Generated temporary passwords explicitly passed through to the authorized calling model.</summary>
    public List<TemporaryCredential>? TemporaryCredentials { get; set; }
    /// <summary>Etap 3: account records (service, owner, login, password, source, date) created or confirmed by this task; also stored in the one OpenFill account store.</summary>
    public List<AccountRecord>? AccountRecords { get; set; }
    /// <summary>Etap 3.4: the order explicitly allows a password reset / recovery (default false).</summary>
    public bool AllowPasswordReset { get; set; }
    /// <summary>Name the calling chat gave for itself when it handed over the task (for example Bishop, GPT, Papa).</summary>
    public string? Requester { get; set; }
    public string? Question { get; set; }
    /// <summary>Etap 4.3: service, account, what is needed and which computer, while status is waiting_for_user (not saved).</summary>
    [JsonIgnore] public HumanWaitInfo? Waiting { get; set; }
    /// <summary>Id of the earlier task this one continues (same browser tab or the same last address).</summary>
    public string? ContinuedFrom { get; set; }
    /// <summary>Stable end-user business goal across explicitly linked runs and continuations.</summary>
    public string? BusinessGoalId { get; set; }
    /// <summary>Original end-user goal, not a technical continuation prompt.</summary>
    public string? BusinessGoalText { get; set; }
    /// <summary>Model steps and estimated cost of the task (filled in when it ends).</summary>
    public int Steps { get; set; }
    public double? CostUsd { get; set; }
    public List<VerifiedAction>? VerifiedActions { get; set; }
    public int? VerifiedBatchTotal { get; set; }
    /// <summary>OpenFill version that ran the task.</summary>
    public string? AppVersion { get; set; }
    public List<string>? Options { get; set; }
    public List<string> Activity { get; set; } = new();
    public DateTime CreatedUtc { get; set; }
    public DateTime UpdatedUtc { get; set; }
    public DateTime? LastActivityUtc { get; set; }
    /// <summary>Counts changes of this record, so a waiting caller notices that something happened (not saved).</summary>
    [JsonIgnore] public int Ver { get; set; } [JsonIgnore] public int ActivityVer { get; set; }
}

/// <summary>
/// Task life cycle for MCP callers. Several tasks may run at once (as many as the host allows), each on its own web site:
/// the host refuses a task whose site another task is using. A task has an ID that the caller uses to wait for the
/// result, answer the inner model's questions and cancel. Tasks are saved to disk (history only, no resume).
/// </summary>
public sealed class McpTaskManager
{
    public const int MaxWaitSeconds = 30;
    public const string UpgradeNotice = "Teraz nastąpi aktualizacja. Wróć do nas za kilka minut.";

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    /// <summary>A task that is running (or waiting for an answer): its record and the answer the inner model waits for.</summary>
    private sealed class Live
    {
        public required McpTaskRecord Rec { get; init; }
        public TaskCompletionSource<string>? Answer { get; set; }
    }

    private readonly IRunHost _host;
    private readonly JevGate? _jev;
    private readonly IntakeGate? _intake;
    private readonly string _dir;
    private readonly TimeSpan _answerTimeout;
    private readonly object _lock = new();
    private readonly Dictionary<string, Live> _open = new();
    private McpTaskRecord? _last;

    public McpTaskManager(IRunHost host, string tasksDir, TimeSpan answerTimeout, JevGate? jev = null, IntakeGate? intake = null)
    {
        _host = host;
        _jev = jev;
        _intake = intake;
        _dir = tasksDir;
        _answerTimeout = answerTimeout;
    }

    /// <summary>
    /// Etap 5.1: call once when the host starts. Every persisted record still running/needs_input/waiting_for_user has no live run
    /// in this process, so it becomes interrupted/partial (crash_interrupted) and its domain locks are released.
    /// An unreadable or unwritable record is skipped (and counted) so startup never fails. Returns the number of records recovered.
    /// </summary>
    public int RecoverOrphansAtStartup()
    {
        var recovered = 0;
        if (!Directory.Exists(_dir)) return 0;
        string[] files;
        try { files = Directory.GetFiles(_dir, "OF-*.json"); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return 0; }
        foreach (var f in files)
        {
            try
            {
                var r = JsonSerializer.Deserialize<McpTaskRecord>(File.ReadAllText(f));
                if (r is null || !IsOpen(r)) continue;
                lock (_lock) { if (_open.ContainsKey(r.Id)) continue; }
                RecoverPersistedOrphan(r);
                _host.ReleaseTaskLocks(r.Id);
                recovered++;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException) { }
        }
        return recovered;
    }

    private static bool IsOpen(McpTaskRecord r) => r.Status is "running" or "needs_input" or "waiting_for_user";

    private List<McpTaskRecord> OpenRecords()
    {
        lock (_lock) return _open.Values.Select(l => l.Rec).Where(IsOpen).OrderBy(r => r.CreatedUtc).ToList();
    }

    /// <summary>One direct CDP visit and title read, bypassing the browser LLM entirely.</summary>
    public Task<JsonObject> ReadSelfChatTitleAsync(string platform, string nativeChatId, CancellationToken ct, string? expectedFallbackMarker = null)
        => _host.ReadSelfChatTitleAsync(platform, nativeChatId, ct, expectedFallbackMarker);
    // ------------------------------------------------------------------ public operations

    /// <summary>Direct C# snapshot. Reuses a known task card and verifies both caller identity fields.</summary>
    public async Task<JsonObject> PageSnapshotAsync(string? taskId, string? requester, string? chat,
        string? expectedUrl, string? mode, string? selector, string? regex, string? directory, int maxMatches, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(taskId)) return Error("task_id is required for direct page capture.");
        var who = CleanWho(requester);
        var chatName = CleanWho(chat);
        if (who is null || chatName is null) return Error("requester and chat are required.");
        var rec = Find(taskId, out _);
        if (rec is null) return Error("No such task.");
        if (!string.Equals(rec.Requester, who + " · " + chatName, StringComparison.Ordinal))
            return Error("Requester/chat identity does not match the owner of this task.");
        return await _host.CapturePageAsync(rec.Id, expectedUrl, mode ?? "all",
            selector ?? "body", regex ?? "", directory, Math.Clamp(maxMatches, 1, 500), ct);
    }

    /// <summary>Screenshot of the browser tab of one task (the newest task's tab when no id is given). Returns the saved file name in "file".</summary>
    public async Task<JsonObject> ScreenshotAsync(string? taskId, CancellationToken ct)
    {
        var key = string.IsNullOrWhiteSpace(taskId) ? null : taskId.Trim();
        var file = await _host.CaptureScreenshotAsync(key, ct);
        if (file is null) return Error("OpenFill could not take a screenshot (the browser may not be ready, or there is no such task tab).");
        return new JsonObject { ["status"] = "ok", ["file"] = file };
    }

    public Task<JsonObject> ScreenshotAsync(CancellationToken ct) => ScreenshotAsync(null, ct);

    /// <summary>Sets, ends or reports the maintenance block (no new tasks, e.g. before a restart) and adds which MCP tasks are still open.</summary>
    public JsonObject Maintenance(int? minutes, string? reason, string? by)
    {
        var r = _host.Maintenance(minutes, reason, CleanWho(by));
        List<string> open;
        lock (_lock) open = _open.Values.Select(l => l.Rec).Where(IsOpen).Select(x => x.Id).ToList();
        r["open_mcp_tasks"] = new JsonArray(open.Select(x => (JsonNode)x).ToArray());
        var active = r["active"]?.GetValue<bool>() == true;
        var running = r["running_tasks"]?.GetValue<int>() ?? 0;
        r["status"] = "ok";
        r["next_step"] = !active
            ? "OpenFill accepts new tasks."
            : running == 0
                ? "No task is running. OpenFill can be restarted now; a restart ends the block (or end it with minutes=0)."
                : "There are " + running + " active task(s). For an upgrade, the LOCAL operator should proceed with controlled shutdown without waiting for tasks to finish. It marks all active tasks interrupted and notifies currently waiting clients. Disconnected clients can check their task_id after restart.";
        return r;
    }

    /// <summary>Appends the separately given address, account and expected result to the task text (unless the text already contains them).</summary>
    public static string ComposeTask(string task, string? pageUrl, string? account, string? expectedResult)
    {
        var sb = new System.Text.StringBuilder(task);
        void Add(string label, string? value)
        {
            if (string.IsNullOrWhiteSpace(value)) return;
            value = value.Trim();
            if (task.Contains(value, StringComparison.OrdinalIgnoreCase)) return;
            sb.Append("\n").Append(label).Append(": ").Append(value);
        }
        var start = sb.Length;
        Add("Adres strony", pageUrl);
        Add("Konto", account);
        Add("Oczekiwany wynik", expectedResult);
        if (sb.Length > start) sb.Insert(start, "\n");
        return sb.ToString();
    }

    private static string? CleanWho(string? s)
    {
        s = s?.Replace('·', ' ').Trim();
        if (string.IsNullOrEmpty(s)) return null;
        return s.Length > 40 ? s[..40] : s;
    }

    public async Task<JsonObject> StartAsync(string? task, int waitSeconds, CancellationToken ct, string? continueTaskId = null, string? title = null, string? requester = null, string? chat = null, string? idempotencyKey = null,
        string? executionMode = null, string? startUrl = null,
        double? maxCostUsd = null, int? maxDurationSeconds = null, int? maxIdleSeconds = null,
        string? pageUrl = null, string? account = null, string? expectedResult = null, string? scriptDockUnavailableReason = null,
        bool skipIntake = false, bool allowPasswordReset = false)
    {
        task ??= "";
        var defaults = LunaTaskGuardProfile.Defaults(task);
        maxCostUsd ??= defaults.CostUsd;
        maxDurationSeconds ??= defaults.DurationSeconds;
        var effectiveIdleSeconds = maxIdleSeconds ?? defaults.IdleSeconds;
        if (TaskSafetyLimits.Validate(maxCostUsd, maxDurationSeconds, effectiveIdleSeconds) is { } safetyError)
            return Error(safetyError + " Nothing was started.");
        if (string.IsNullOrWhiteSpace(task)) return Error("The task text is empty. Describe what OpenFill should do in the browser, with all the data it needs.");
        // Automatic LocalPlan is only for an exact one-field search/filter draft
        // with a single explicit non-sensitive URL. Any other task remains on
        // the existing general browser agent, especially send/save workflows.
        if (LocalPlanAutoRouting.TrySelect(task, continueTaskId, executionMode,
                startUrl, out var autoStartUrl))
        {
            executionMode = "local_plan_v1_draft";
            startUrl = autoStartUrl;
        }
        executionMode = string.IsNullOrWhiteSpace(executionMode) ? null : executionMode.Trim();
        if (executionMode is not null and not "local_plan_v1_draft")
            return Error("Unsupported execution_mode; use local_plan_v1_draft or omit.");
        if (executionMode == "local_plan_v1_draft")
        {
            if (!string.IsNullOrWhiteSpace(continueTaskId))
                return Error("local_plan_v1_draft cannot continue an earlier task.");
            if (task.Length > 2000)
                return Error("local_plan_v1_draft task must be at most 2000 characters.");
            if (!Uri.TryCreate(startUrl, UriKind.Absolute, out var parsed) ||
                parsed.Scheme is not ("http" or "https") ||
                !string.IsNullOrEmpty(parsed.UserInfo) || !string.IsNullOrEmpty(parsed.Fragment))
                return Error("local_plan_v1_draft requires a full http(s) start_url without credentials or fragment.");
            // Etap 4.1: a Google start address gets authuser=<ordered e-mail> from the code (no /u/N guessing by the model).
            startUrl = GoogleAccount.ApplyAuthUser(parsed.AbsoluteUri, GoogleAccount.OrderedEmail(account, task));
        }
        else if (!string.IsNullOrWhiteSpace(startUrl))
            return Error("start_url is only supported with local_plan_v1_draft.");
        var who = CleanWho(requester);
        var chatName = CleanWho(chat);
        if (who is null || chatName is null)
            return new JsonObject
            {
                ["status"] = "needs_identity",
                ["message"] = "Nothing was started. OpenFill needs two fields with every new task: requester (your own name, for example 'Claude Bishop', 'Claude Papa' or 'ChatGPT') and chat (the name of this chat, for example 'Skakanka'). " + (who is null ? "requester is missing. " : "") + (chatName is null ? "chat is missing. " : "") + "If your openfill_start_task definition has no such fields, refresh the tool definitions of the OpenFill connector (reload its tool list) and call again with both fields filled in.",
                ["next_step"] = "Refresh the tool definitions if requester and chat are not in your openfill_start_task, then call openfill_start_task again with requester and chat."
            };
        who = who + " · " + chatName;
        // Etap 2 intake gate (code rules, no model): ScriptDock areas (B2) and completeness (B1). Before JEV and before any side effect.
        // Tasks started by OpenFill itself (self-chat steering) skip it; a manager built without a gate is unchanged (tests).
        // A continuation (continue_task_id) inherits the address, account and goal of the earlier task, so it is not re-checked for them.
        if (_intake is not null && !skipIntake && string.IsNullOrWhiteSpace(continueTaskId))
        {
            var intake = _intake.Review(new IntakeRequest(task, pageUrl, account, expectedResult, scriptDockUnavailableReason, idempotencyKey?.Trim(), who));
            if (!intake.CanStart) return intake.ToMcpResult(requester ?? "", chat ?? "");
        }
        // Facts given in the separate fields are handed to Luna together with the text.
        task = ComposeTask(task, pageUrl, account, expectedResult);
        // Assess every new chat command before task records, browser activity or side effects.
        // Until a genuine scorer and prompt are configured, _jev is null and LIVE is unchanged.
        if (_jev is not null)
        {
            var decision = await _jev.ReviewAsync(task, ct).ConfigureAwait(false);
            if (!decision.CanStart)
            {
                if (decision.Status == JevGate.VagueStatus) _intake?.LogRefusal("JEV_reject_vague", task, who);
                else _intake?.LogRefusal("JEV_" + decision.Status, task, who);
                return decision.ToMcpResult(requester ?? "", chat ?? "");
            }
        }
        if (idempotencyKey is not null)
        {
            idempotencyKey = idempotencyKey.Trim();
            if (!Regex.IsMatch(idempotencyKey, @"^[A-Za-z0-9][A-Za-z0-9._:-]{0,127}$"))
                return Error("Invalid idempotency_key: use 1-128 letters, digits, dot, dash, underscore or colon.");
            if (!string.IsNullOrWhiteSpace(continueTaskId))
                return Error("idempotency_key and continue_task_id cannot be used together.");
            var previousRequest = FindByIdempotencyKey(who, idempotencyKey, out var previousFromDisk);
            if (previousRequest is not null)
            {
                if (!string.Equals(previousRequest.TaskText, task, StringComparison.Ordinal) ||
                    previousRequest.ExecutionMode != executionMode ||
                    previousRequest.StartUrl != startUrl ||
                    // Etap 5.0: a stored limit of null (old records without budget fields) means "do not compare".
                    (previousRequest.MaxCostUsd is not null && previousRequest.MaxCostUsd != maxCostUsd) ||
                    (previousRequest.MaxDurationSeconds is not null && previousRequest.MaxDurationSeconds != maxDurationSeconds) ||
                    (previousRequest.MaxIdleSeconds is not null && previousRequest.MaxIdleSeconds != effectiveIdleSeconds))
                    return KeyConflict(idempotencyKey, previousRequest.Id);
                return Snapshot(previousRequest, "The request with this idempotency_key already exists; no duplicate was started.", previousFromDisk);
            }
        }
        if (_host.CheckBlocked(executionMode is null ? task : startUrl!) is { } why) return new JsonObject { ["status"] = "blocked", ["message"] = why, ["next_step"] = BlockedStep };

        // The same job again while it is still running: hand back the running one instead of starting a copy.
        McpTaskRecord? same = null;
        if (idempotencyKey is null) lock (_lock) same = _open.Values.Select(l => l.Rec).FirstOrDefault(r => IsOpen(r) && r.Requester == who && r.ExecutionMode == executionMode && r.StartUrl == startUrl &&
            r.MaxCostUsd == maxCostUsd && r.MaxDurationSeconds == maxDurationSeconds &&
            (r.MaxIdleSeconds ?? 180) == effectiveIdleSeconds && Similar(task, r.TaskText));
        if (same is not null)
        {
            int v0; lock (_lock) v0 = same.Ver;
            await WaitAsync(same, v0, waitSeconds, ct);
            return Snapshot(same, "This matches the task that is already open, so no new task was started.");
        }

        // Going back to an earlier session: by id, or - when the new text is about the same thing as a recent finished task - by content.
        McpTaskRecord? prior;
        if (!string.IsNullOrWhiteSpace(continueTaskId))
        {
            var cid = continueTaskId.Trim();
            bool stillRunning;
            lock (_lock) stillRunning = _open.TryGetValue(cid, out var l) && IsOpen(l.Rec);
            if (stillRunning) return Error("Task " + cid + " is still running, so it cannot be continued yet. Wait for it with openfill_task_status.");
            prior = Find(cid, out _);
            if (prior is null) return Error("There is no earlier task with id " + cid + ", so there is nothing to continue. Start the task without continue_task_id.");
        }
        else prior = idempotencyKey is null && executionMode is null ? FindSimilarFinished(task, who) : null;
        // Reusing a similar browser tab is NOT proof of continuing the same end-user goal.
        // Only an explicit continue_task_id inherits business costs and outcome units.
        var goalPrior = !string.IsNullOrWhiteSpace(continueTaskId) ? prior : null;

        var max = Math.Max(1, _host.MaxParallel);
        Live live;
        lock (_lock)
        {
            if (idempotencyKey is not null)
            {
                var racing = _open.Values.Select(l => l.Rec)
                    .FirstOrDefault(r => r.Requester == who && r.IdempotencyKey == idempotencyKey);
                if (racing is not null)
                    return string.Equals(racing.TaskText, task, StringComparison.Ordinal) &&
                        racing.ExecutionMode == executionMode && racing.StartUrl == startUrl &&
                        racing.MaxCostUsd == maxCostUsd && racing.MaxDurationSeconds == maxDurationSeconds &&
                        (racing.MaxIdleSeconds ?? 180) == effectiveIdleSeconds
                        ? Snapshot(racing, "Existing request already running; no duplicate was started.")
                        : KeyConflict(idempotencyKey, racing.Id);
                if (_last?.Requester == who && _last.IdempotencyKey == idempotencyKey)
                    return string.Equals(_last.TaskText, task, StringComparison.Ordinal) && _last.ExecutionMode == executionMode && _last.StartUrl == startUrl &&
                        _last.MaxCostUsd == maxCostUsd && _last.MaxDurationSeconds == maxDurationSeconds &&
                        (_last.MaxIdleSeconds ?? 180) == effectiveIdleSeconds
                        ? Snapshot(_last, "Existing request already completed; no duplicate was started.")
                        : KeyConflict(idempotencyKey, _last.Id);
            }
            var open = _open.Values.Select(l => l.Rec).Where(IsOpen).OrderBy(r => r.CreatedUtc).ToList();
            if (open.Count >= max) return Busy(open, max);
            var now = DateTime.UtcNow;
            var rec = new McpTaskRecord
            {
                Id = $"OF-{DateTime.Now:yyyyMMdd-HHmm}-{Guid.NewGuid().ToString("N")[..4]}",
                TaskText = task,
                ExecutionMode = executionMode,
                StartUrl = startUrl,
                MaxCostUsd = maxCostUsd,
                MaxDurationSeconds = maxDurationSeconds,
                MaxIdleSeconds = effectiveIdleSeconds,
                IdempotencyKey = idempotencyKey,
                PageUrl = string.IsNullOrWhiteSpace(pageUrl) ? null : pageUrl.Trim(),
                Account = string.IsNullOrWhiteSpace(account) ? null : account.Trim(),
                ExpectedResult = string.IsNullOrWhiteSpace(expectedResult) ? null : expectedResult.Trim(),
                ScriptDockUnavailableReason = string.IsNullOrWhiteSpace(scriptDockUnavailableReason) ? null : scriptDockUnavailableReason.Trim(),
                AllowPasswordReset = allowPasswordReset,
                Status = "running",
                ContinuedFrom = prior?.Id,
                BusinessGoalId = goalPrior?.BusinessGoalId ?? goalPrior?.Id,
                BusinessGoalText = goalPrior?.BusinessGoalText ?? goalPrior?.TaskText ?? task,
                VerifiedActions = prior?.Requester == who ? prior.VerifiedActions?.ToList() : null,
                VerifiedBatchTotal = prior?.Requester == who ? prior.VerifiedBatchTotal : null,
                AppVersion = BuildInfo.Describe(),
                Requester = who,
                CreatedUtc = now,
                UpdatedUtc = now
            };
            live = new Live { Rec = rec };
            _open[rec.Id] = live;
        }
        var recNew = live.Rec;
        recNew.BusinessGoalId ??= recNew.Id;

        var options = new RunOptions(recNew.Id, prior?.Id, prior is null ? null : DescribeEarlier(prior, who),
            Ask: (q, o, c) => OnAskAsync(live, q, o, c),
            Activity: m => OnActivity(live, m),
            UserWaiting: q => OnUserWaiting(live, q),
            Title: string.IsNullOrWhiteSpace(title) ? null : title.Trim(),
            Requester: who,
            Verified: item => OnVerifiedAction(live, item),
            AutomaticContinuation: prior is not null && string.IsNullOrWhiteSpace(continueTaskId),
            ExecutionMode: executionMode, StartUrl: startUrl,
            GoalId: recNew.BusinessGoalId, GoalText: recNew.BusinessGoalText,
            Safety: new TaskSafetyLimits(maxCostUsd, maxDurationSeconds, effectiveIdleSeconds),
            AllowPasswordReset: allowPasswordReset);

        StartResult started;
        try { started = _host.TryStart(task, options); }
        catch (Exception ex) { started = new StartResult(null, new RunRefusal("other", "OpenFill could not start the task: " + ex.Message)); }

        if (started.Run is null)
        {
            var refusal = started.Refusal ?? new RunRefusal("other", "OpenFill could not start the task.");
            lock (_lock) _open.Remove(recNew.Id);
            switch (refusal.Kind)
            {
                case "domain_busy":
                    // The task was not started: no record is kept.
                    return new JsonObject { ["status"] = "domain_busy", ["message"] = refusal.Message };
                case "maintenance":
                    return new JsonObject { ["status"] = "maintenance", ["message"] = refusal.Message + " Nothing was started. Do not retry in a loop: try again after the time given, or tell the person." };
                case "limit":
                    return new JsonObject { ["status"] = "busy", ["message"] = refusal.Message + " Wait for one of the open tasks with openfill_task_status, or cancel one with openfill_cancel_task, then start the new task." };
                default:
                    lock (_lock)
                    {
                        recNew.Status = "failed";
                        recNew.Summary = refusal.Kind == "other"
                            ? "OpenFill could not start the task: another task is running in the OpenFill window, or the OpenAI key is missing."
                            : refusal.Message;
                        _last = recNew;
                        Touch(recNew);
                    }
                    return Snapshot(recNew, null);
            }
        }

        lock (_lock) { _last = recNew; Touch(recNew); }

        var run = started.Run;
        _ = Task.Run(async () =>
        {
            RunConclusion c;
            try { c = await run; }
            catch (Exception ex) { c = new RunConclusion("failed", "Unexpected error: " + ex.Message, null); }
            Complete(live, c);
        });

        int ver; lock (_lock) ver = recNew.Ver;
        await WaitAsync(recNew, ver, waitSeconds, ct);
        return Snapshot(recNew, null);
    }

    public async Task<JsonObject> StatusAsync(string? id, int waitSeconds, CancellationToken ct)
    {
        var rec = Resolve(id, out var fromDisk, out var problem);
        if (problem is not null) return problem;
        if (rec is null) return NotFound(id);
        if (!fromDisk)
        {
            int v; lock (_lock) v = rec.Ver;
            await WaitAsync(rec, v, waitSeconds, ct);
        }
        return Snapshot(rec, null, fromDisk);
    }

    public async Task<JsonObject> ReplyAsync(string? id, string? answer, int waitSeconds, CancellationToken ct)
    {
        var rec = Resolve(id, out var fromDisk, out var problem);
        if (problem is not null) return problem;
        if (rec is null) return NotFound(id);
        if (fromDisk) return Snapshot(rec, "This task is not active any more, so nothing is waiting for an answer.", true);
        if (string.IsNullOrWhiteSpace(answer)) return Error("The answer is empty.");

        TaskCompletionSource<string>? tcs;
        int ver;
        lock (_lock)
        {
            tcs = _open.TryGetValue(rec.Id, out var live) ? live.Answer : null;
            if (rec.Status == "waiting_for_user")
                return Snapshot(rec, "This question can only be answered by the user, in the OpenFill window. Do not send an answer here.");
            if (rec.Status != "needs_input" || tcs is null)
                return Snapshot(rec, "No question is waiting for an answer in this task. Use openfill_task_status to see where it stands.");
            rec.Status = "running";
            rec.Question = null;
            rec.Options = null;
            Touch(rec);
            ver = rec.Ver;
        }
        tcs.TrySetResult(answer);
        await WaitAsync(rec, ver, waitSeconds, ct);
        return Snapshot(rec, null);
    }

    public JsonObject Cancel(string? id)
    {
        var rec = Resolve(id, out var fromDisk, out var problem);
        if (problem is not null) return problem;
        if (rec is null) return NotFound(id);
        if (fromDisk || !IsOpen(rec)) return Snapshot(rec, "The task was not running, nothing to cancel.", fromDisk);
        TaskCompletionSource<string>? tcs;
        lock (_lock)
        {
            rec.Status = "cancelled";
            rec.StopReason = "requester_cancel";
            rec.Question = null;
            rec.Options = null;
            tcs = _open.TryGetValue(rec.Id, out var live) ? live.Answer : null;
            Touch(rec);
        }
        tcs?.TrySetCanceled();
        _host.StopFromRequester(rec.Id);
        return Snapshot(rec, "The task was cancelled.");
    }

    /// <summary>Gracefully notify polling clients before the host closes.
    /// MCP Streamable HTTP does not proactively deliver messages to disconnected chats:
    /// clients see interrupted in any pending/new status request, and can continue with continue_task_id.
    /// </summary>
    // Locally initiated controlled upgrade: block new work, persist a notice for every open
    // MCP task, and wake active status polls before transport disposal.
    // This is request/response MCP; disconnected clients must poll after reconnect.
    public int PrepareShutdown(string reason = "OpenFill is closing for maintenance", int estimatedMinutes = 10)
    {
        var minutes = Math.Clamp(estimatedMinutes, 1, 120);
        var notice = UpgradeNotice +
            " Your task was interrupted. After reconnecting, check the previous task status " +
            "and verify which external side effects succeeded before resubmitting anything " +
            "(including registrations, payments or messages). Continue only confirmed missing " +
            "steps with continue_task_id; do not blindly retry.";
        // The maintenance gate must be closed before collecting or stopping tasks.
        _host.Maintenance(minutes, notice, "Local OpenFill operator");
        List<(string Id, TaskCompletionSource<string>? Answer)> affected;
        lock (_lock)
        {
            affected = new List<(string, TaskCompletionSource<string>?)>();
            foreach (var live in _open.Values.Where(l => IsOpen(l.Rec)))
            {
                var rec = live.Rec;
                var oldStatus = rec.Status;
                var oldOutcome = rec.Outcome;
                var oldStopReason = rec.StopReason;
                var oldSummary = rec.Summary;
                var oldQuestion = rec.Question;
                var oldOptions = rec.Options;
                var oldVer = rec.Ver;
                var oldUpdated = rec.UpdatedUtc;
                rec.Status = "interrupted";
                rec.Outcome = "partial";
                rec.StopReason = "upgrade_interrupted";
                rec.Summary = notice + " Task id: " + rec.Id + ". Use continue_task_id=" + rec.Id +
                    " only after checking the previous task's effects.";
                rec.Question = null;
                rec.Options = null;
                rec.Ver++;
                rec.UpdatedUtc = DateTime.UtcNow;
                try { SaveStrict(rec); }
                catch
                {
                    rec.Status = oldStatus;
                    rec.Outcome = oldOutcome;
                    rec.StopReason = oldStopReason;
                    rec.Summary = oldSummary;
                    rec.Question = oldQuestion;
                    rec.Options = oldOptions;
                    rec.Ver = oldVer;
                    rec.UpdatedUtc = oldUpdated;
                    throw;
                }
                affected.Add((rec.Id, live.Answer));
            }
        }
        // Failure to stop one tab must not prevent the shutdown signal reaching
        // other tabs. The process close is the final cancellation boundary.
        foreach (var (id, answer) in affected)
        {
            try { answer?.TrySetCanceled(); } catch { }
            try { _host.StopForMaintenance(id); }
            catch
            {
                lock (_lock)
                {
                    if (_open.TryGetValue(id, out var live))
                    {
                        live.Rec.Summary += " Caution: cancellation of this task could not be confirmed before process exit.";
                        Touch(live.Rec);
                    }
                }
            }
        }
        return affected.Count;
    }    // ------------------------------------------------------------------ inner model hooks (one set per task)

    private async Task<string> OnAskAsync(Live live, string question, IReadOnlyList<string>? options, CancellationToken ct)
    {
        var rec = live.Rec;
        TaskCompletionSource<string> tcs;
        lock (_lock)
        {
            if (!IsOpen(rec))
                return "(nobody is available to answer - carry on on your own if that is safe)";
            tcs = live.Answer = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
            rec.Status = "needs_input";
            rec.Question = question;
            rec.Options = options?.ToList();
            Touch(rec);
        }
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(_answerTimeout);
        using var reg = timeout.Token.Register(() => tcs.TrySetCanceled());
        try { return await tcs.Task; }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return "(the calling model did not answer before the timeout. Do not guess. If human input can resolve this, call ask_user again with user_only=true so the person in the OpenFill window can answer, then continue the original task. Finish as partial only if neither channel can provide the required information.)";
        }
        finally
        {
            lock (_lock)
            {
                if (rec.Status == "needs_input")
                {
                    rec.Status = "running";
                    rec.Question = null;
                    rec.Options = null;
                    Touch(rec);
                }
                live.Answer = null;
            }
        }
    }

    /// <summary>The inner model waits for the person at the computer (e.g. a code from their e-mail): status waiting_for_user.</summary>
    private void OnUserWaiting(Live live, string? question)
    {
        var rec = live.Rec;
        lock (_lock)
        {
            if (!IsOpen(rec)) return;
            if (question is not null)
            {
                rec.Status = "waiting_for_user";
                rec.Question = question;
                rec.Options = null;
                string? lastUrl = null;
                try { lastUrl = _host.LastUrlOf(rec.Id); } catch { }
                rec.Waiting = HumanWait.Describe(rec.TaskText, rec.Account, rec.PageUrl, lastUrl, question);
                Touch(rec);
            }
            else if (rec.Status == "waiting_for_user")
            {
                rec.Status = "running";
                rec.Question = null;
                rec.Waiting = null;
                Touch(rec);
            }
        }
    }

    private int OnVerifiedAction(Live live, VerifiedAction action)
    {
        var rec = live.Rec;
        lock (_lock)
        {
            if (!IsOpen(rec)) throw new InvalidOperationException("This task is no longer running.");
            if (rec.VerifiedBatchTotal.HasValue && rec.VerifiedBatchTotal != action.Total)
                throw new InvalidOperationException("Batch size mismatch.");
            rec.VerifiedActions ??= new List<VerifiedAction>();
            if (rec.VerifiedActions.Any(p => string.Equals(p.Recipient, action.Recipient, StringComparison.OrdinalIgnoreCase))) return rec.VerifiedActions.Count;
            if (rec.VerifiedActions.Count >= action.Total) throw new InvalidOperationException("Batch already complete.");
            rec.VerifiedBatchTotal = action.Total;
            rec.VerifiedActions.Add(action);
            try { SaveStrict(rec); }
            catch
            {
                rec.VerifiedActions.RemoveAt(rec.VerifiedActions.Count - 1);
                if (rec.VerifiedActions.Count == 0) rec.VerifiedBatchTotal = null;
                throw;
            }
            rec.ActivityVer++; // Wake status only; StartAsync must still wait for a state transition.
            return rec.VerifiedActions.Count;
        }
    }
    private void OnActivity(Live live, string message)
    {
        var rec = live.Rec;
        lock (_lock)
        {
            if (!IsOpen(rec)) return;
            rec.Activity.Add(message.Length > 160 ? message[..160] + "..." : message);
            while (rec.Activity.Count > 8) rec.Activity.RemoveAt(0);
            rec.LastActivityUtc = DateTime.UtcNow; rec.ActivityVer++;
        }
    }

    /// <summary>Where account records go (Etap 3.2c). The default is the one OpenFill account store; tests replace it.</summary>
    public Func<AccountRecord, (bool Saved, string Message)> AccountSaver { get; set; } = AccountRecordStore.Save;

    /// <summary>Where account records are read from (Etap 3.3). The default is the one OpenFill account store; tests replace it.</summary>
    public Func<string?, string?, IReadOnlyList<AccountRecord>> RecordLookup { get; set; } = (service, owner) => AccountRecordStore.Lookup(service, owner);

    /// <summary>openfill_credentials: the account records for a service (and optional owner/login fragment). Never logged with the password.</summary>
    public JsonObject Credentials(string? service, string? owner, string? requester, string? chat)
    {
        if (CleanWho(requester) is null || CleanWho(chat) is null)
            return new JsonObject { ["status"] = "needs_identity", ["message"] = "requester and chat are required, exactly as in openfill_start_task." };
        if (string.IsNullOrWhiteSpace(service))
            return Error("service is required (address or domain fragment, for example pracuj.pl).");
        IReadOnlyList<AccountRecord> found;
        try { found = RecordLookup(service, owner); }
        catch (Exception ex) { return Error("The account store could not be read: " + ex.Message); }
        if (found.Count == 0)
            return new JsonObject
            {
                ["status"] = "not_found",
                ["message"] = "OpenFill has no account record for this service" + (string.IsNullOrWhiteSpace(owner) ? "" : " and owner/login") + ".",
                ["next_step"] = "Start an OpenFill task with the account and password if you have them, or ask the user for the missing password."
            };
        return new JsonObject
        {
            ["status"] = "ok",
            ["count"] = found.Count,
            ["records"] = new JsonArray(found.Select(r => (JsonNode)new JsonObject
            {
                ["service"] = r.Service, ["owner"] = r.Owner, ["login"] = r.Login, ["password"] = r.Password,
                ["source"] = r.Source, ["created_utc"] = r.CreatedUtc
            }).ToArray())
        };
    }

    private void Complete(Live live, RunConclusion c)
    {
        var rec = live.Rec;
        // Etap 3.2c: a password given in the order is saved as a record once the task succeeded (the login worked).
        var records = c.AccountRecords?.ToList() ?? new List<AccountRecord>();
        if (c.Status == "success")
        {
            try
            {
                var given = ResetHints.RecordFromTask(rec.TaskText, rec.Account, rec.PageUrl);
                if (given is not null && !records.Any(r => string.Equals(r.Login, given.Login, StringComparison.OrdinalIgnoreCase) &&
                        string.Equals(AccountRecordStore.NormalizeService(r.Service), AccountRecordStore.NormalizeService(given.Service), StringComparison.OrdinalIgnoreCase)))
                {
                    var (saved, _) = AccountSaver(given);
                    if (saved) records.Add(given);
                }
            }
            catch { /* saving a record must never break completion of the task */ }
        }
        var summary = c.Summary;
        if (records.Count > 0)
            summary = (summary ?? "") + (string.IsNullOrWhiteSpace(summary) ? "" : "\n") +
                "Rekord konta: " + string.Join("; ", records.Select(r => r.Service + ", " + (string.IsNullOrWhiteSpace(r.Owner) ? "(bez właściciela)" : r.Owner) + ", login " + r.Login + " [" + r.Source + "]")) +
                " - zapisany w magazynie OpenFill, hasło w polu account_record.";
        lock (_lock)
        {
            if (rec.Status == "interrupted")
            {
                _open.Remove(rec.Id);
                _last = rec;
                Touch(rec);
                return;
            }
            if (rec.Status is not ("cancelled" or "interrupted"))
                rec.Status = c.Status switch
                {
                    "failed" => "failed",
                    "blocked" => "blocked",
                    "stopped" => "stopped_by_user",
                    "cancelled" => "cancelled",
                    "interrupted" => "interrupted",
                    _ => "done"
                };
            rec.StopReason ??= c.FinishReason ?? (c.Status switch
            {
                "success" => "model_finish",
                "partial" => "model_partial",
                "stopped" => "user_stop",
                "cancelled" => "requester_cancel",
                "interrupted" => "upgrade_interrupted",
                "blocked" => "model_blocked",
                "failed" when c.Summary?.StartsWith("Task ended: timeout.", StringComparison.Ordinal) == true => "timeout",
                "failed" => "model_or_runtime_error",
                _ => "model_finish"
            });
            if (_host.ProgressOf(rec.Id) is { } prog) { rec.Steps = prog.Steps; rec.CostUsd = Math.Round(prog.CostUsd, 4); }
            rec.Outcome = c.Status;
            rec.Summary = summary;
            rec.TemporaryCredentials = c.TemporaryCredentials?.ToList();
            rec.AccountRecords = records.Count > 0 ? records : null;
            rec.Question = null;
            rec.Options = null;
            _open.Remove(rec.Id);
            _last = rec;
            Touch(rec);
        }
    }

    // ------------------------------------------------------------------ helpers

    private async Task WaitAsync(McpTaskRecord rec, int startVersion, int seconds, CancellationToken ct)
    {
        var end = DateTime.UtcNow.AddSeconds(Math.Clamp(seconds, 0, MaxWaitSeconds));
        while (DateTime.UtcNow < end)
        {
            // waiting_for_user is a long wait on the person: keep waiting until something changes, do not return at once.
            lock (_lock) { if ((rec.Status != "running" && rec.Status != "waiting_for_user") || rec.Ver != startVersion) return; }
            try { await Task.Delay(250, ct); }
            catch (OperationCanceledException) { return; }
        }
    }

    private void Touch(McpTaskRecord rec)
    {
        rec.Ver++;
        rec.UpdatedUtc = DateTime.UtcNow;
        Save(rec);
        if (_host is AppHost app && !IsOpen(rec) && rec.StopReason is { } reason && ModelFailureReasons.Contains(reason))
            app.MobileCards.Notify("model-" + rec.Id, rec.Id, "SATANAMD: model failure: " + reason);
    }

    private void Save(McpTaskRecord rec)
    {
        try
        {
            Directory.CreateDirectory(_dir);
            var copy = JsonSerializer.Deserialize<McpTaskRecord>(JsonSerializer.Serialize(rec))!;
            File.WriteAllText(Path.Combine(_dir, rec.Id + ".json"), JsonSerializer.Serialize(copy, JsonOpts));
        }
        catch { /* history is best effort */ }
    }

    // Durable maintenance checkpoint. Never silently turn a persistence failure into a successful shutdown.
    private void SaveStrict(McpTaskRecord rec)
    {
        // The task ID may be read from on-disk JSON; never let it become a filesystem path.
        if (!Regex.IsMatch(rec.Id, @"^OF-[0-9]{8}-[0-9]{4}-[0-9a-fA-F]{4}$", RegexOptions.CultureInvariant))
            throw new IOException("Invalid task identifier in OpenFill maintenance history");
        Directory.CreateDirectory(_dir);
        var path = Path.Combine(_dir, rec.Id + ".json");
        var pending = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var snapshot = JsonSerializer.Serialize(rec, JsonOpts);
            using (var file = new FileStream(pending, FileMode.CreateNew, FileAccess.Write,
                       FileShare.None, 4096, FileOptions.WriteThrough))
            using (var writer = new StreamWriter(file, new System.Text.UTF8Encoding(false), 4096, leaveOpen: true))
            {
                writer.Write(snapshot);
                writer.Flush();
                file.Flush(flushToDisk: true);
            }
            File.Move(pending, path, overwrite: true);
            var check = JsonSerializer.Deserialize<McpTaskRecord>(File.ReadAllText(path));
            if (check is null || check.Id != rec.Id || check.Status != rec.Status || check.Outcome != rec.Outcome)
                throw new IOException("Unable to verify persisted OpenFill maintenance record: " + rec.Id);
        }
        finally
        {
            if (File.Exists(pending)) File.Delete(pending);
        }
    }
    /// <summary>Finds a task by id. Without an id: the only open task, or - when none is open - the latest one. Several open tasks and no id is a problem to report.</summary>
    private McpTaskRecord? Resolve(string? id, out bool fromDisk, out JsonObject? problem)
    {
        problem = null;
        if (string.IsNullOrWhiteSpace(id))
        {
            fromDisk = false;
            var open = OpenRecords();
            if (open.Count > 1)
            {
                problem = new JsonObject
                {
                    ["status"] = "error",
                    ["message"] = "Several tasks are open (" + string.Join(", ", open.Select(r => r.Id)) + "). Give the task_id of the one you mean.",
                    ["open_task_ids"] = new JsonArray(open.Select(r => (JsonNode)r.Id).ToArray())
                };
                return null;
            }
            if (open.Count == 1) return open[0];
            lock (_lock) return _last;
        }
        return Find(id, out fromDisk);
    }

    private static JsonObject KeyConflict(string key, string taskId) => new()
    {
        ["status"] = "idempotency_conflict",
        ["idempotency_key"] = key,
        ["task_id"] = taskId,
        ["message"] = "This idempotency_key belongs to a different task. No new task was started."
    };

    // A persisted in-progress task whose Live runtime does not exist in this host is NOT running.
    // After a crash, never invite the caller to wait forever or blindly repeat an external action.
    private McpTaskRecord RecoverPersistedOrphan(McpTaskRecord rec)
    {
        if (!IsOpen(rec)) return rec;
        lock (_lock)
        {
            if (_open.ContainsKey(rec.Id)) return rec;
            var priorStatus = rec.Status;
            rec.Status = "interrupted";
            rec.Outcome = "partial";
            rec.StopReason = "crash_interrupted";
            rec.Question = null;
            rec.Options = null;
            rec.UpdatedUtc = DateTime.UtcNow;
            rec.Summary = "OpenFill restarted or lost its agent session while this task was " + priorStatus +
                ". The outcome of the last external action is UNKNOWN. Task id: " + rec.Id +
                ". After reconnecting, check the target website or service for completed registrations, " +
                "purchases, payments and sent messages. Reuse this task_id and continue_task_id=" + rec.Id +
                " only for steps confirmed missing; never automatically repeat side effects.";
            SaveStrict(rec);
        }
        return rec;
    }
    private McpTaskRecord? FindByIdempotencyKey(string requester, string key, out bool fromDisk)
    {
        fromDisk = false;
        lock (_lock)
        {
            var active = _open.Values.Select(l => l.Rec)
                .FirstOrDefault(r => r.Requester == requester && r.IdempotencyKey == key);
            if (active is not null) return active;
            if (_last?.Requester == requester && _last.IdempotencyKey == key) return _last;
        }
        McpTaskRecord? diskMatch = null;
        try
        {
            if (Directory.Exists(_dir))
                foreach (var f in Directory.EnumerateFiles(_dir, "OF-*.json"))
                {
                    McpTaskRecord? r;
                    try { r = JsonSerializer.Deserialize<McpTaskRecord>(File.ReadAllText(f)); }
                    catch (JsonException) { continue; } // Corrupt independent history is ignored.
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
                    {
                        // Do not interpret an unreadable task record as "no earlier operation".
                        // A retry with the same idempotency key could otherwise submit twice.
                        throw new IOException("Cannot verify previous OpenFill task history; no new task started.", ex);
                    }
                    if (r?.Requester == requester && r.IdempotencyKey == key)
                    {
                        diskMatch = r;
                        break;
                    }
                }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new IOException("Cannot verify previous OpenFill task history; no new task started.", ex);
        }
        if (diskMatch is not null)
        {
            fromDisk = true;
            return RecoverPersistedOrphan(diskMatch);
        }
        return null;
    }
    private McpTaskRecord? Find(string? id, out bool fromDisk)
    {
        fromDisk = false;
        if (string.IsNullOrWhiteSpace(id)) return null;
        lock (_lock)
        {
            if (_open.TryGetValue(id.Trim(), out var live)) return live.Rec;
            if (_last is not null && _last.Id == id.Trim()) return _last;
        }
        var safe = new string(id.Trim().Where(ch => char.IsLetterOrDigit(ch) || ch == '-').ToArray());
        var file = Path.Combine(_dir, safe + ".json");
        if (safe.Length == 0 || !File.Exists(file)) return null;
        McpTaskRecord? rec;
        try { rec = JsonSerializer.Deserialize<McpTaskRecord>(File.ReadAllText(file)); }
        catch { return null; }
        fromDisk = rec is not null;
        return rec is null ? null : RecoverPersistedOrphan(rec);
    }

    /// <summary>Short account of an earlier task for the inner model: what it was and how it ended.</summary>
    internal static string DescribeEarlier(McpTaskRecord prior, string? caller = null)
    {
        var s = $"Earlier task: \"{OutputLimiter.Head(prior.TaskText.ReplaceLineEndings(" "), 300)}\".";
        if (!string.IsNullOrWhiteSpace(prior.Summary))
            s += $" It ended {(prior.Outcome ?? prior.Status)}; its result: {OutputLimiter.Head(prior.Summary.ReplaceLineEndings(" "), 700)}";
        else
            s += $" It was left {prior.Status}.";
        if (caller == prior.Requester && prior.VerifiedActions is { Count: > 0 } proven)
            s += $" Service-page confirmations carried forward: {proven.Count}/{prior.VerifiedBatchTotal} " +
                 string.Join(", ", proven.Select(x => x.Recipient)) + ". Check these before any repeat.";        return s + " (If the new task is clearly about something else, ignore this and start fresh.)";
    }

    /// <summary>The most recent finished task (of the last 30 on disk) whose text is about the same thing as the new one.</summary>
    private McpTaskRecord? FindSimilarFinished(string task, string requester)
    {
        try
        {
            if (!Directory.Exists(_dir)) return null;
            foreach (var f in new DirectoryInfo(_dir).GetFiles("OF-*.json").OrderByDescending(x => x.LastWriteTimeUtc).Take(30))
            {
                McpTaskRecord? r;
                try { r = JsonSerializer.Deserialize<McpTaskRecord>(File.ReadAllText(f.FullName)); } catch { continue; }
                if (r is null || IsOpen(r)) continue;
                // Do not implicitly continue another caller's tab, or any task deliberately
                // stopped/cancelled by a person, requester or maintenance. A new explicit
                // user request can still start from scratch or supply continue_task_id.
                if (!string.Equals(r.Requester, requester, StringComparison.Ordinal)) continue;
                if (r.StopReason is "user_stop" or "requester_cancel" or "upgrade_interrupted" or "crash_interrupted" or "external_cancel_unknown")
                    continue;
                if (r.Status is "stopped_by_user" or "stopped" or "cancelled" or "interrupted")
                    continue;
                if (SameJob(task, r.TaskText)) return r;
            }
        }
        catch { }
        return null;
    }

    /// <summary>
    /// Stricter than Similar: used to pick an earlier session by content, which hands over its browser tab. A repeat or a retry of
    /// the same job qualifies; the same sentence about another site does not (the web addresses must match, the words nearly all).
    /// </summary>
    public static bool SameJob(string a, string b)
    {
        static HashSet<string> Words(string s) =>
            new(Regex.Split(s.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(t => t.Length >= 3));
        static HashSet<string> Hosts(string s) =>
            new(Regex.Matches(s.ToLowerInvariant(), @"https?://([^/\s""'<>]+)").Select(m => m.Groups[1].Value.Replace("www.", "")));
        var x = Words(a);
        var y = Words(b);
        if (x.Count == 0 || y.Count == 0) return false;
        if (!Hosts(a).SetEquals(Hosts(b))) return false;
        return (double)x.Intersect(y).Count() / x.Union(y).Count() >= 0.85;
    }

    internal static bool Similar(string a, string b)
    {
        static HashSet<string> Tok(string s) =>
            new(Regex.Split(s.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(t => t.Length >= 3));
        var x = Tok(a);
        var y = Tok(b);
        if (x.Count == 0 || y.Count == 0) return false;
        var inter = x.Intersect(y).Count();
        var union = x.Union(y).Count();
        if ((double)inter / union >= 0.6) return true;
        return Math.Min(x.Count, y.Count) >= 3 && (double)inter / Math.Min(x.Count, y.Count) >= 0.9;
    }

    private const string BlockedStep = "The site reached its hard cost limit and is blocked. Tell the user what was done so far (summary). The block can be lifted only by the user, in the OpenFill window - you cannot do it. Do not start more tasks on that site.";

    private static string Preview(string s) => s.Length > 200 ? s[..200] + "..." : s;

    /// <summary>Small MCP status: only the caller and current site for each active task.</summary>
    public JsonObject ShortInfo()
    {
        var working = new JsonArray();
        foreach (var rec in OpenRecords())
        {
            JsonObject? tab = null;
            try { tab = _host.TabDetailsOf(rec.Id); } catch { }
            var who = tab?["requester"]?.GetValue<string>()
                ?? rec.Requester?.Replace("\u0007", " · ").Trim()
                ?? "nieznany";
            var site = tab?["domain"]?.GetValue<string>();
            if (string.IsNullOrWhiteSpace(site))
            {
                try
                {
                    if (Uri.TryCreate(_host.LastUrlOf(rec.Id), UriKind.Absolute, out var url))
                        site = url.Host;
                }
                catch { }
            }
            working.Add(new JsonObject
            {
                ["who"] = who,
                ["site"] = string.IsNullOrWhiteSpace(site) ? "nieustalona" : site
            });
        }
        return new JsonObject { ["version"] = BuildInfo.Version, ["build"] = BuildInfo.Describe(), ["working"] = working };
    }

    /// <summary>One answer with everything that helps to find out what is wrong: version, runtime, open and recent tasks, and what the host knows.</summary>
    public JsonObject Info()
    {
        var proc = System.Diagnostics.Process.GetCurrentProcess();
        var o = new JsonObject
        {
            ["status"] = "ok",
            ["app"] = new JsonObject
            {
                ["name"] = "OpenFill",
                ["version"] = BuildInfo.Version,
                ["version_date"] = BuildInfo.Format(BuildInfo.VersionDateLocal),
                ["build"] = BuildInfo.Format(BuildInfo.BuildTimeLocal)
            },
            ["now"] = DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss"),
            ["runtime"] = new JsonObject
            {
                ["os"] = System.Runtime.InteropServices.RuntimeInformation.OSDescription,
                ["dotnet"] = System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription,
                ["started"] = proc.StartTime.ToString("yyyy-MM-dd HH:mm:ss"),
                ["uptime_minutes"] = (int)(DateTime.Now - proc.StartTime).TotalMinutes,
                ["memory_mb"] = (int)(proc.WorkingSet64 / (1024 * 1024)),
                ["processors"] = Environment.ProcessorCount
            },
            ["caller_answer_timeout_minutes"] = _answerTimeout.TotalMinutes,
            ["max_parallel_tasks"] = Math.Max(1, _host.MaxParallel)
        };

        var open = OpenRecords();
        var actives = new JsonArray();
        foreach (var r in open) actives.Add(Snapshot(r, null));
        o["active_tasks"] = actives;
        o["active_task"] = open.Count == 0 ? null : Snapshot(open[^1], null);

        var recent = new JsonArray();
        try
        {
            if (Directory.Exists(_dir))
                foreach (var f in new DirectoryInfo(_dir).GetFiles("OF-*.json").OrderByDescending(x => x.LastWriteTimeUtc).Take(8))
                {
                    McpTaskRecord? r;
                    try { r = JsonSerializer.Deserialize<McpTaskRecord>(File.ReadAllText(f.FullName)); } catch { continue; }
                    if (r is null) continue;
                    r = RecoverPersistedOrphan(r);
                    recent.Add(new JsonObject
                    {
                        ["task_id"] = r.Id,
                        ["status"] = r.Status,
                        ["outcome"] = r.Outcome,
                        ["steps"] = r.Steps,
                        ["cost_usd"] = r.CostUsd,
                        ["started"] = r.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                        ["version"] = r.AppVersion,
                        ["task"] = Preview(r.TaskText),
                        ["summary"] = r.Summary is { Length: > 160 } s ? s[..160] + "..." : r.Summary
                    });
                }
        }
        catch { }
        o["recent_tasks"] = recent;

        try { if (_host.Diagnostics() is { } d) o["openfill"] = d; } catch (Exception ex) { o["openfill_error"] = ex.Message; }
        return o;
    }

    private JsonObject Snapshot(McpTaskRecord rec, string? note, bool fromDisk = false)
    {
        lock (_lock)
        {
            var status = rec.Status;
            string? o0Url = null;
            if (fromDisk && IsOpen(rec))
            {
                status = "interrupted";
                note = "This task was cut off when OpenFill was closed or restarted. It is no longer running.";
                if (_host.LastUrlOf(rec.Id) is { } lastUrl) o0Url = lastUrl;
            }
            if (fromDisk && status == "interrupted" && o0Url is null)
                o0Url = _host.LastUrlOf(rec.Id);
            var o = new JsonObject
            {
                ["task_id"] = rec.Id,
                ["status"] = status,
                ["task"] = Preview(rec.TaskText),
                ["idempotency_key"] = rec.IdempotencyKey,
                ["started"] = rec.CreatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                ["updated"] = rec.UpdatedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss")
            };
            if (rec.ExecutionMode is not null) o["execution_mode"] = rec.ExecutionMode;
            if (status == "interrupted") o["continue_task_id"] = rec.Id;
            if (rec.ContinuedFrom is not null) o["continued_from"] = rec.ContinuedFrom;
            if (o0Url is not null) o["last_url"] = o0Url;
            if (rec.Outcome is not null) o["outcome"] = rec.Outcome;
            // Etap 5.4/5.5: honest three-value result next to (never instead of) status/outcome.
            if (ClassifyResult(rec, status) is { } rk)
            {
                o["result_kind"] = rk.Kind;
                if (rk.Reason is not null) o["result_reason"] = rk.Reason;
                if (rk.Items is not null) o["result_items"] = new JsonArray(rk.Items.Select(x => (JsonNode)x).ToArray());
                if (rk.ModelFailure) { o["model_failure"] = true; o["owner_notification_needed"] = true; }
            }
            if (rec.MaxCostUsd is { } ceiling) o["max_cost_usd"] = ceiling;
            if (rec.MaxDurationSeconds is { } seconds) o["max_duration_seconds"] = seconds;
            if (rec.MaxIdleSeconds is { } idleCap) o["max_idle_seconds"] = idleCap;
            if (rec.StopReason is not null)
            {
                o["stop_reason"] = rec.StopReason;
                o["stop_actor"] = rec.StopReason switch
                {
                    "user_stop" => "user",
                    "requester_cancel" => "requesting_model",
                    "model_finish" or "model_partial" or "model_blocked" => "luna",
                    "password_reset_blocked" or "account_mismatch" => "openfill_code",
                    _ => "system_or_unknown"
                };
            }
            if (_host.TabDetailsOf(rec.Id) is { } tabDetails) o["browser_tab"] = tabDetails.DeepClone();
            if (rec.Summary is not null) o["summary"] = rec.Summary;
            if (rec.AccountRecords is { Count: > 0 })
            {
                JsonNode Rec(AccountRecord r) => new JsonObject
                {
                    ["service"] = r.Service, ["owner"] = r.Owner, ["login"] = r.Login, ["password"] = r.Password,
                    ["source"] = r.Source, ["created_utc"] = r.CreatedUtc
                };
                o["account_record"] = Rec(rec.AccountRecords[^1]);
                if (rec.AccountRecords.Count > 1) o["account_records"] = new JsonArray(rec.AccountRecords.Select(Rec).ToArray());
            }
            if (rec.TemporaryCredentials is { Count: > 0 })
                o["temporary_credentials"] = new JsonArray(rec.TemporaryCredentials.Select(c => (JsonNode)new JsonObject
                {
                    ["service"] = c.Service, ["login"] = c.Login, ["password"] = c.Password,
                    ["temporary"] = true, ["vault_saved"] = c.VaultSaved, ["change_immediately"] = true
                }).ToArray());
            if (rec.Question is not null) o["question"] = rec.Question;
            if (status == "waiting_for_user" && rec.Waiting is { } waiting) o["waiting_for_human"] = waiting.ToJson();
            if (rec.Options is { Count: > 0 }) o["options"] = new JsonArray(rec.Options.Select(x => (JsonNode)x).ToArray());
            if (rec.Activity.Count > 0 && status is "running" or "needs_input" or "waiting_for_user")
                o["recent_activity"] = new JsonArray(rec.Activity.Select(x => (JsonNode)x).ToArray());
            int steps = rec.Steps; double? cost = rec.CostUsd; string? warn = null;
            if (!fromDisk && IsOpen(rec) && _host.ProgressOf(rec.Id) is { } live) { steps = live.Steps; cost = live.CostUsd; warn = live.Warning; }
            if (rec.VerifiedBatchTotal is { } total)
            {
                var items = rec.VerifiedActions ?? new List<VerifiedAction>();
                o["confirmed_progress"] = new JsonObject
                {
                    ["confirmed"] = items.Count,
                    ["total"] = total,
                    ["remaining"] = total - items.Count,
                    ["last_confirmed_at"] = items.Count == 0 ? null : items[^1].ConfirmedUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss"),
                    ["recipients"] = new JsonArray(items.Select(x => (JsonNode)x.Recipient).ToArray()),
                    ["source"] = "service_page_text_verified",
                    ["estimated_completion_seconds"] = null
                };
            }            if (steps > 0) o["steps"] = steps;
            if (cost is { } cu) o["cost_usd"] = Math.Round(cu, 4);
            if (status is "running" or "waiting_for_user" or "needs_input")
            {
                o["poll_wait_max_seconds"] = MaxWaitSeconds;
                o["estimated_completion_seconds"] = null;
            }
            if (rec.LastActivityUtc is { } activityUtc) o["last_tool_activity_at"] = activityUtc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss");
            if (warn is not null) o["warning"] = warn;
            if (note is not null) o["note"] = note;
            o["next_step"] = status switch
            {
                "running" => "Task running (10-30 steps). A 30-second status wait is a transport timeout, not an ETA. " +
                    "Other tasks may run at the same time. Do not restart; do not repeatedly poll every 30 seconds. " +
                    "Check this task_id after meaningful progress." +
                    (warn is null ? "" : " WARNING: " + warn),
                "needs_input" => "OpenFill is asking its calling model for missing information. Use what you already know and answer the question using openfill_reply with this task_id. Authorized credentials, verification codes and login links may be supplied when permitted by your operating environment. If you cannot answer, say so clearly: OpenFill may then ask the person in its own window without restarting the task.",
                "waiting_for_user" => (rec.Waiting is { } w ? w.ChatText() + " " : "") + "OpenFill is waiting for the person at the computer to answer or complete an interactive authentication step in the OpenFill window; see question. " +
                    "This status is not answerable with openfill_reply; use that tool only if the status changes to needs_input. Do not ask the person to report back in chat or restart the task. " +
                    "Inform the person if attention is required, then monitor the existing task with openfill_task_status until its status changes.",
                "done" => "Finished. Tell the user the result from summary; outcome says whether everything was done (success) or only partly (partial).",
                "failed" => "The task failed. Tell the user why (summary). You may start a new task with more detail.",
                "blocked" => BlockedStep,
                "interrupted" => "The task was cut off before it finished. To pick it up, start a new task with continue_task_id=" + rec.Id + " (and the instructions for what is still to do): OpenFill reopens a tab at last_url, if known, and tells its browser agent what the earlier task was. Check what was already saved before repeating anything.",
                "stopped_by_user" or "stopped" => "The person at the OpenFill window stopped this task on purpose. Do NOT start it again, do NOT continue it with continue_task_id and do not repeat its work. Tell the person it was stopped and wait for their instruction in this chat. Only if they explicitly ask in this chat may you continue it. This does not affect other tasks, and a new, different task (also on the same site) may be started.",
                "cancelled" => "The task was cancelled.",
                _ => "Start a new task if the work is still needed."
            };
            return o;
        }
    }

    internal sealed record ResultClass(string Kind, string? Reason, List<string>? Items, bool ModelFailure);

    private static readonly HashSet<string> ModelFailureReasons = new(StringComparer.Ordinal)
        { "model_api_error", "model_network_error", "model_response_timeout", "model_configuration_error" };

    /// <summary>
    /// Etap 5.4/5.5: done | not_done (with reason) | uncertain | done_partial (with the confirmed items). Null while the task is still open.
    /// "partial" with no verified effect is not_done; a model outage is always named as such, never a plain "failed".
    /// </summary>
    internal static ResultClass? ClassifyResult(McpTaskRecord rec, string status)
    {
        if (status is "running" or "needs_input" or "waiting_for_user") return null;
        var confirmed = rec.VerifiedActions?.Select(x => x.Recipient).ToList() ?? new List<string>();
        var summaryHead = OutputLimiter.Head((rec.Summary ?? "").ReplaceLineEndings(" "), 200);
        if (rec.StopReason is { } sr && ModelFailureReasons.Contains(sr))
        {
            var reason = "awaria modelu: " + sr + (summaryHead.Length > 0 ? " - " + summaryHead : "");
            // Effects before the outage are unknown unless something was verified or the task already took steps.
            if (confirmed.Count > 0) return new ResultClass("done_partial", reason, confirmed, true);
            return new ResultClass(rec.Steps > 0 ? "uncertain" : "not_done", reason, null, true);
        }
        if (rec.VerifiedBatchTotal is { } total && total > 0 && confirmed.Count > 0 && confirmed.Count < total)
            return new ResultClass("done_partial", $"{confirmed.Count} z {total} potwierdzone", confirmed, false);
        if (status == "interrupted" || rec.StopReason is "crash_interrupted" or "upgrade_interrupted" or "external_cancel_unknown")
            return new ResultClass("uncertain", "przerwane: skutek ostatniej akcji nieznany (" + (rec.StopReason ?? "interrupted") + ")", confirmed.Count > 0 ? confirmed : null, false);
        if (status is "failed" or "blocked" or "cancelled" or "stopped_by_user" or "stopped")
            return new ResultClass("not_done", (rec.StopReason ?? status) + (summaryHead.Length > 0 ? ": " + summaryHead : ""), null, false);
        if (string.Equals(rec.Outcome, "partial", StringComparison.Ordinal))
        {
            if (confirmed.Count > 0) return new ResultClass("done_partial", "wykonano czesc", confirmed, false);
            return new ResultClass("not_done", (rec.StopReason ?? "partial") + (summaryHead.Length > 0 ? ": " + summaryHead : ""), null, false);
        }
        if (status == "done")
            return new ResultClass("done", null, rec.VerifiedBatchTotal is not null && confirmed.Count > 0 ? confirmed : null, false);
        return new ResultClass("uncertain", status, null, false);
    }

    private static JsonObject Busy(IReadOnlyList<McpTaskRecord> open, int max)
    {
        var list = new JsonArray();
        foreach (var r in open) list.Add(new JsonObject { ["task_id"] = r.Id, ["task"] = Preview(r.TaskText), ["status"] = r.Status });
        return new JsonObject
        {
            ["status"] = "busy",
            ["open_task_id"] = open[0].Id,
            ["open_task"] = Preview(open[0].TaskText),
            ["open_task_status"] = open[0].Status,
            ["open_tasks"] = list,
            ["message"] = (max == 1
                ? "OpenFill runs one task at a time and task " + open[0].Id + " is still open."
                : $"OpenFill is already running {open.Count} tasks, the most it may run at once ({max}).") +
                " Wait for one with openfill_task_status, answer its question with openfill_reply, or cancel one with openfill_cancel_task if it is no longer needed. Then start the new task."
        };
    }

    private JsonObject NotFound(string? id)
    {
        var open = OpenRecords();
        var o = new JsonObject
        {
            ["status"] = "not_found",
            ["message"] = string.IsNullOrWhiteSpace(id) ? "There is no task yet. Start one with openfill_start_task." : "There is no task with id " + id + "."
        };
        if (open.Count > 0)
        {
            o["open_task_id"] = open[0].Id;
            o["open_task_ids"] = new JsonArray(open.Select(r => (JsonNode)r.Id).ToArray());
        }
        return o;
    }

    private static JsonObject Error(string message) => new() { ["status"] = "error", ["message"] = message };
}
