// CAPTURE_TASK_OUTCOME_20261030
// OpenFill - Metadata: wersja 0.1, data 2026-10-07 17:32
using OpenFill.Core.Agent;
using OpenFill.Core.Browser;
using OpenFill.Core.Logging;
using OpenFill.Core.Model;
using OpenFill.Core.Mcp;

namespace OpenFill.Core.Hosting;

/// <summary>
/// One task: its log (run id, run files), its browser connection, its meter, its tools and model loop.
/// Created by <see cref="OpenFillSession.CreateRun"/>. Runs side by side with other TaskRuns.
/// </summary>
public sealed class TaskRun
{
    private readonly OpenFillSession _s;
    private readonly IUserInteraction _ui;
    private readonly IDomainGate? _gate;
    private readonly IModelClient _model;

    public EventLog Log { get; }
    public BrowserController Browser { get; }
    public RunMeter Meter { get; } = new();

    // A18: connect usage metrics to the real cross-task conversation chain.
    // The task ID and parent ID are stable; chronological proximity is not.
    private string? _usageTaskKey;
    private string? _usageParentTaskKey;
    private string? _usageWho;
    private string? _businessGoalId;
    private string? _businessGoalText;
    private Func<string?>? _stopReasonAccessor;
    public void SetStopReasonAccessor(Func<string?> accessor) => _stopReasonAccessor = accessor;
    public void SetUsageScope(string taskKey, string? parentTaskKey, string? who,
        string? businessGoalId = null, string? businessGoalText = null)
    {
        _usageTaskKey = taskKey;
        _usageParentTaskKey = parentTaskKey;
        _usageWho = who;
        _businessGoalId = businessGoalId;
        _businessGoalText = businessGoalText;
    }

    /// <summary>The run id of this task's log files (known from <see cref="Begin"/> on).</summary>
    public string? RunId => Log.CurrentRunId;

    internal TaskRun(OpenFillSession s, EventLog log, BrowserController browser, IUserInteraction ui, IDomainGate? gate, IModelClient model)
    {
        _s = s; Log = log; Browser = browser; _ui = ui; _gate = gate; _model = model;
    }

    /// <summary>Opens the run files now (so events from the preparation of the tab already belong to this task) and returns the run id.</summary>
    public string Begin() => Log.CurrentRunId ?? Log.BeginRun(taskKey: _usageTaskKey);

    /// <summary>Stops listening to the browser tab (the task is over; the tab stays open for the person or for a continued task).</summary>
    public void Detach() => Browser.Detach();

    /// <summary>Runs the task: the model loop until it finishes, is stopped or hits a limit.</summary>
    public async Task<RunConclusion> FillAsync(string task, CancellationToken ct = default, Func<VerifiedAction, int>? verified = null, string? executionMode = null,
        TaskSafetyLimits? safety = null, Func<bool>? isWaitingForHuman = null, bool allowPasswordReset = false)
    {
        using var controlled = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var watchdogStop = new CancellationTokenSource();
        var watchdog = new TaskSafetyWatchdog();
        var monitor = safety is null ? Task.CompletedTask : watchdog.MonitorAsync(
            safety, Meter, isWaitingForHuman ?? (() => false), controlled,
            reason => Log.Write("session", "safety_limit", "Task guard cancelled task: " + reason,
                new { taskKey = _usageTaskKey, reason, costUsd = Meter.CostUsd, steps = Meter.Steps },
                status: "error"), watchdogStop.Token);
        var runId = Begin();
        Log.Write("session", "start", "New task", new { runId, preview = OutputLimiter.Head(task, 200) });
        BusinessGoalMeter? goalMeter = null;
        try
        {
            goalMeter = new BusinessGoalMeter(Log, _businessGoalId ?? _usageTaskKey ?? runId,
                _usageTaskKey ?? runId, _usageParentTaskKey, _businessGoalText ?? task);
            goalMeter.Start(runId, _businessGoalText ?? task);
        }
        catch (Exception ex)
        {
            Log.Write("business_goal", "meter_error", ex.GetType().Name, status: "warn");
        }
        AgentRunner? runner = null;
        // E03: attach the actual task verdict to its final usage record.
        // Tool errors alone never imply an externally verified failed effect.
        string finalOutcome = "failed";
        string? finalStopReason = null;
        var config = _s.Config;
        var paths = _s.Paths;
        try
        {
            var notes = new SiteNotesStore(paths.Notes, Log);
            var gaps = new GapRecorder(paths.GapsFile, Log);
            var limiter = new OutputLimiter(paths.Overflow, config.ToolOutputLimitChars);
            Func<VerifiedAction, int>? trackedVerification = verified is null ? null : action =>
            {
                var total = verified(action);
                try { goalMeter?.RecordVerified(action); }
                catch (Exception ex) { Log.Write("business_goal", "effect_error", ex.GetType().Name, status: "warn"); }
                return total;
            };
            var registry = new ToolRegistry(Browser, Log, config, limiter, notes, _ui, gaps, _s.Costs,
                new SharedFiles(paths.SharedFor(config.SharedFolder), paths.Downloads), _gate, trackedVerification);
            // Etap 3.4: reset / recovery of a password only on an explicit order; the code chokepoint is in ToolRegistry.
            registry.AllowPasswordReset = allowPasswordReset;
            registry.ServiceHint = ResetHints.ServiceOf(task);
            registry.LoginHint = ResetHints.LoginOf(task);
            runner = new AgentRunner(_model, registry, config, Log, _s.Costs, Meter, _gate);
            runner.MaxTaskCostUsd = safety?.MaxCostUsd;
            runner.ToolResultObserver = (name, ok, output) => goalMeter?.RecordToolResult(name, ok, output);
            var conclusion = executionMode == "local_plan_v1_draft"
                ? await runner.RunPlannedDraftAsync(task,
                    new LocalPlanCdpBrowser(Browser.LocalPlanSession),
                    _usageTaskKey ?? runId, runId, controlled.Token)
                : await runner.RunAsync(task, controlled.Token);
            finalOutcome = conclusion.Status;
            finalStopReason = conclusion.FinishReason
                ?? (conclusion.Status == "success" ? "model_finish"
                    : conclusion.Status == "partial" ? "model_partial"
                    : conclusion.Status == "blocked" ? "model_blocked" : "model_non_success");
            try { goalMeter?.ReportAgentConclusion(conclusion.Summary, conclusion.Status); }
            catch (Exception ex) { Log.Write("business_goal", "summary_error", ex.GetType().Name, status: "warn"); }
            registry.RecordCaptureTaskOutcome(conclusion.Status);

            string host = "";
            try { host = new Uri(await Browser.CurrentUrlAsync(ct)).Host; } catch { }
            if (!string.IsNullOrEmpty(host))
                notes.RecordOutcome(host, conclusion.Status == "success", conclusion.SiteKnowledge);

            Log.Write("session", "end", $"Finished: {conclusion.Status}",
                new { conclusion.Status, conclusion.Summary, stopReason = finalStopReason },
                status: conclusion.Status == "success" ? "ok" : conclusion.Status == "failed" ? "error" : "warn");
            return conclusion;
        }
        catch (OperationCanceledException)
        {
            finalStopReason = watchdog.StopReason ?? _stopReasonAccessor?.Invoke()
                ?? (ct.IsCancellationRequested ? "external_cancel_unknown" : "timeout");
            finalOutcome = finalStopReason switch
            {
                "user_stop" => "stopped",
                "requester_cancel" => "cancelled",
                "upgrade_interrupted" => "interrupted",
                "max_cost_usd" => "blocked",
                _ => "failed"
            };
            Log.Write("session", "cancel", "Task cancelled or timed out",
                new { stopReason = finalStopReason, taskKey = _usageTaskKey },
                status: finalStopReason == "timeout" ? "error" : "warn");
            return new RunConclusion(finalOutcome, "Task ended: " + finalStopReason + ".", null,
                FinishReason: finalStopReason);
        }
        catch (Exception ex)
        {
            // Distinguish a model transport exception from an application exception.
            // Do not change propagation: AppHost remains responsible for the user result.
            finalOutcome = "failed";
            finalStopReason = ex is ModelException ? "model_exception" : "runtime_exception";
            Log.Write("session", "exception", "Task failed with an exception",
                new { taskKey = _usageTaskKey, stopReason = finalStopReason,
                      exceptionType = ex.GetType().Name, error = ex.Message },
                status: "error");
            throw;
        }
        finally
        {
            // Always emit a task verdict, including 0-call results and early failures.
            if (runner is not null)
            {
                var u = runner.Usage;
                var cost = u.CostUsd is { } c ? $", ~${c:0.####}" : "";
                try { goalMeter?.Finish(runId, finalOutcome, finalStopReason, u); }
                catch (Exception ex) { Log.Write("business_goal", "finish_error", ex.GetType().Name, status: "warn"); }
                Log.WriteUsage(new
                {
                    ts = DateTime.UtcNow,
                    runId,
                    taskKey = _usageTaskKey,
                    continuedFrom = _usageParentTaskKey,
                    requesterChat = _usageWho,
                    kind = "task",
                    businessGoalId = goalMeter?.GoalId,
                    goalType = goalMeter?.Spec.Category,
                    requestedUnits = goalMeter?.Spec.RequestedUnits,
                    outcome = finalOutcome,
                    stopReason = finalStopReason,
                    toolCalls = runner.ToolCalls,
                    toolErrors = runner.ToolErrors,
                    toolElapsedMs = runner.ToolElapsedMs,
                    pageReadRequests = runner.PageReadRequests,
                    repeatedPageReadRequests = runner.RepeatedPageReadRequests,
                    maxReadStreak = runner.MaxReadStreak,
                    planDomReads = runner.PlanDomReads,
                    planActionAttempts = runner.PlanActionAttempts,
                    executionMode,
                    cdpReadCalls = runner.CdpReadCalls,
                    model = config.Model,
                    effort = config.ReasoningEffort,
                    calls = u.Calls,
                    inputTokens = u.InputTokens,
                    cachedTokens = u.CachedTokens,
                    outputTokens = u.OutputTokens,
                    reasoningTokens = u.ReasoningTokens,
                    modelMs = u.ModelMs,
                    costUsd = u.CostUsd,
                    task = OutputLimiter.Head(task.ReplaceLineEndings(" "), 120)
                });
                Log.Write("session", "usage",
                    $"Model usage: {u.Calls} calls, {u.InputTokens} in ({u.CachedTokens} cached) / {u.OutputTokens} out, {u.ModelMs / 1000.0:0.0} s{cost}",
                    new { outcome = finalOutcome, stopReason = finalStopReason, toolCalls = runner.ToolCalls,
                        toolErrors = runner.ToolErrors, toolElapsedMs = runner.ToolElapsedMs,
                        pageReadRequests = runner.PageReadRequests,
                        repeatedPageReadRequests = runner.RepeatedPageReadRequests,
                        maxReadStreak = runner.MaxReadStreak,
                        planDomReads = runner.PlanDomReads,
                        planActionAttempts = runner.PlanActionAttempts,
                        executionMode,
                        cdpReadCalls = runner.CdpReadCalls,
                        totals = u }, status: "info");

                // One structured review event per finished run: no automatic stop/retry.
                // High call count is a triage candidate, never proof of waste.
                // A deliberate stop is not automatically an unsuccessful model run.
                var intentionalStop = finalStopReason is "user_stop" or "requester_cancel" or "upgrade_interrupted";
                var nonSuccess = finalOutcome != "success" && !intentionalStop;
                var highCalls = u.Calls >= 60;
                var readLoopCandidate = runner.MaxReadStreak >= 12;
                if (nonSuccess || highCalls || readLoopCandidate)
                {
                    Log.Write("session", "task-review",
                        $"Review candidate: outcome={finalOutcome}, modelCalls={u.Calls}, maxReadStreak={runner.MaxReadStreak}",
                        new { taskKey = _usageTaskKey, outcome = finalOutcome,
                            modelCalls = u.Calls, toolCalls = runner.ToolCalls,
                            toolErrors = runner.ToolErrors, pageReadRequests = runner.PageReadRequests,
                            repeatedPageReadRequests = runner.RepeatedPageReadRequests,
                            maxReadStreak = runner.MaxReadStreak,
                            costUsd = u.CostUsd, nonSuccess, highCalls, readLoopCandidate,
                            intentionalStop, stopReason = finalStopReason, executionMode,
                            planDomReads = runner.PlanDomReads,
                            planActionAttempts = runner.PlanActionAttempts,
                            classification = "review_candidate" },
                        status: finalOutcome == "failed" ? "error" : "warn");
                }
            }
            else
            {
                // A setup/cancellation failure before creating AgentRunner previously left
                // no kind=task usage row. Preserve the factual 0 calls and cause if known.
                var earlyReason = finalStopReason ?? "pre_runner_termination";
                try { goalMeter?.Finish(runId, finalOutcome, earlyReason, new UsageTotals()); }
                catch (Exception ex) { Log.Write("business_goal", "finish_error", ex.GetType().Name, status: "warn"); }
                Log.WriteUsage(new
                {
                    ts = DateTime.UtcNow,
                    runId,
                    taskKey = _usageTaskKey,
                    continuedFrom = _usageParentTaskKey,
                    requesterChat = _usageWho,
                    kind = "task",
                    businessGoalId = goalMeter?.GoalId,
                    goalType = goalMeter?.Spec.Category,
                    requestedUnits = goalMeter?.Spec.RequestedUnits,
                    outcome = finalOutcome,
                    stopReason = earlyReason,
                    executionMode,
                    stage = "before_agent_runner",
                    model = config.Model,
                    effort = config.ReasoningEffort,
                    calls = 0,
                    inputTokens = 0,
                    cachedTokens = 0,
                    outputTokens = 0,
                    reasoningTokens = 0,
                    modelMs = 0,
                    costUsd = (double?)null,
                    task = OutputLimiter.Head(task.ReplaceLineEndings(" "), 120)
                });
                Log.Write("session", "early-termination",
                    "Task terminated before AgentRunner initialization",
                    new { taskKey = _usageTaskKey, outcome = finalOutcome,
                          stopReason = earlyReason, modelCalls = 0, executionMode },
                    status: finalOutcome == "failed" ? "error" : "warn");
            }
            watchdogStop.Cancel();
            try { await monitor; } catch (OperationCanceledException) { }
            Log.EndRun();
        }
    }
}
