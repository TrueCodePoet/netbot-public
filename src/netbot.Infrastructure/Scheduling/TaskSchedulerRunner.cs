using Cronos;
using netbot.Core.Channels;
using netbot.Core.Observability;
using netbot.Core.Errors;
using netbot.Core.Queue;
using netbot.Core.Runtime;
using netbot.Core.Skills;
using netbot.Core.Storage;
using netbot.Core.Workspace;
using netbot.Infrastructure.ControlPlane;
using netbot.Infrastructure.Orchestration;
using netbot.Infrastructure.Prompts;
using netbot.Infrastructure.Runtime;

namespace netbot.Infrastructure.Scheduling;

public sealed class TaskSchedulerRunner
{
    private readonly INetbotStore store;
    private readonly IGroupQueue groupQueue;
    private readonly IAgentRuntime runtime;
    private readonly ISkillPromptAugmentor? skillPromptAugmentor;
    private readonly IWorkspaceContextLoader? workspaceContextLoader;
    private readonly IRuntimeCapabilityProfileResolver? runtimeCapabilityProfileResolver;
    private readonly Func<string, string, CancellationToken, Task>? sendMessage;
    private readonly IChannel? channel;
    private readonly SchedulerOptions options;
    private readonly StreamingStatusOptions streamingStatusOptions;
    private readonly RuntimeSessionArtifactPublisher artifactPublisher;
    private readonly string schedulerClaimOwner = $"scheduler-{Environment.ProcessId}-{Guid.NewGuid():N}";
    private int inFlightTasks;

    public SystemHeartbeatProbe HeartbeatProbe { get; }

    public TaskSchedulerRunner(
        INetbotStore store,
        IGroupQueue groupQueue,
        IAgentRuntime runtime,
        Func<string, string, CancellationToken, Task>? sendMessage,
        SchedulerOptions? options = null,
        IChannel? channel = null,
        StreamingStatusOptions? streamingStatusOptions = null,
        string? rootPath = null)
        : this(store, groupQueue, runtime, null, null, null, sendMessage, options, channel, streamingStatusOptions, rootPath)
    {
    }

    public TaskSchedulerRunner(
        INetbotStore store,
        IGroupQueue groupQueue,
        IAgentRuntime runtime,
        ISkillPromptAugmentor? skillPromptAugmentor = null,
        IWorkspaceContextLoader? workspaceContextLoader = null,
        IRuntimeCapabilityProfileResolver? runtimeCapabilityProfileResolver = null,
        Func<string, string, CancellationToken, Task>? sendMessage = null,
        SchedulerOptions? options = null,
        IChannel? channel = null,
        StreamingStatusOptions? streamingStatusOptions = null,
        string? rootPath = null)
    {
        this.store = store;
        this.groupQueue = groupQueue;
        this.runtime = runtime;
        this.skillPromptAugmentor = skillPromptAugmentor;
        this.workspaceContextLoader = workspaceContextLoader;
        this.runtimeCapabilityProfileResolver = runtimeCapabilityProfileResolver;
        this.sendMessage = sendMessage;
        this.channel = channel;
        this.options = options ?? SchedulerOptions.Default;
        this.streamingStatusOptions = streamingStatusOptions ?? StreamingStatusOptions.Disabled;
        artifactPublisher = new RuntimeSessionArtifactPublisher(rootPath ?? Directory.GetCurrentDirectory());
        HeartbeatProbe = new SystemHeartbeatProbe("scheduler", "scheduler", "Task scheduler");
    }

    public async Task RunLoopAsync(CancellationToken cancellationToken = default)
    {
        HeartbeatProbe.Report(
            "starting",
            "Scheduler loop starting.",
            DateTimeOffset.UtcNow.Add(options.PollInterval),
            new { inFlightTasks });

        while (!cancellationToken.IsCancellationRequested)
        {
            var now = DateTimeOffset.UtcNow;
            var dueTaskCount = await RunDueTasksCoreAsync(now, cancellationToken);
            var nextWake = await store.GetNextTaskWakeAsync(cancellationToken);
            var delay = ComputeLoopDelay(now, nextWake);

            HeartbeatProbe.Report(
                "healthy",
                dueTaskCount > 0 ? $"Dispatched {dueTaskCount} due task(s)." : "Scheduler idle.",
                now.Add(delay),
                new
                {
                    dueTaskCount,
                    nextWake,
                    inFlightTasks,
                    maxConsecutiveFailures = options.MaxConsecutiveFailures,
                    timeoutSeconds = options.EffectiveTaskTimeout.TotalSeconds
                });

            await Task.Delay(delay, cancellationToken);
        }
    }

    public async Task RunDueTasksOnceAsync(DateTimeOffset now, CancellationToken cancellationToken = default)
    {
        await RunDueTasksCoreAsync(now, cancellationToken);
    }

    private async Task<int> RunDueTasksCoreAsync(DateTimeOffset now, CancellationToken cancellationToken)
    {
        var dueTasks = await store.ClaimDueTasksAsync(
            now,
            schedulerClaimOwner,
            options.EffectiveTaskTimeout + TimeSpan.FromSeconds(30),
            cancellationToken);
        NetbotLog.Info("scheduler.poll", new Dictionary<string, object?>
        {
            ["dueTaskCount"] = dueTasks.Count,
            ["pollAt"] = now
        });

        foreach (var task in dueTasks)
        {
            groupQueue.EnqueueTask(
                task.GroupFolder,
                task.Id,
                ct => ExecuteTaskAsync(task, now, ct));
        }

        return dueTasks.Count;
    }

    private async Task ExecuteTaskAsync(ScheduledTask task, DateTimeOffset now, CancellationToken cancellationToken)
    {
        Interlocked.Increment(ref inFlightTasks);
        var correlationId = $"task-{task.Id}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        var startedAt = DateTimeOffset.UtcNow;
        var stopwatch = System.Diagnostics.Stopwatch.StartNew();
        string? resultSummary = null;
        string? errorSummary = null;

        NetbotLog.Info("scheduler.task.start", new Dictionary<string, object?>
        {
            ["correlationId"] = correlationId,
            ["taskId"] = task.Id,
            ["groupFolder"] = task.GroupFolder,
            ["chatJid"] = task.ChatJid
        });

        HeartbeatProbe.Report(
            "running",
            $"Executing task {task.Id}.",
            startedAt.Add(options.EffectiveTaskTimeout),
            new
            {
                taskId = task.Id,
                task.GroupFolder,
                inFlightTasks,
                task.ConsecutiveFailureCount
            });

        try
        {
            var sessionId = await ResolveSessionIdAsync(task, cancellationToken);

            // Load workspace context (AGENTS.md, SOUL.md, HEARTBEAT.md, memory, etc.)
            WorkspaceContextResult? wsContext = null;
            if (workspaceContextLoader is not null)
            {
                wsContext = await workspaceContextLoader.LoadAsync(
                    task.GroupFolder, isScheduledTask: true, cancellationToken: cancellationToken);
                if (!wsContext.IsEmpty)
                {
                    NetbotLog.Info("scheduler.workspace.loaded", new Dictionary<string, object?>
                    {
                        ["correlationId"] = correlationId,
                        ["groupFolder"] = task.GroupFolder,
                        ["fileCount"] = wsContext.Files.Count,
                        ["hasSoul"] = wsContext.HasSoulFile,
                        ["bootstrapConsumed"] = wsContext.BootstrapConsumed
                    });
                }
            }

            // Load skill manifest — always injected so agent knows available skills.
            IReadOnlyList<SkillManifestEntry>? skillManifest = null;
            if (skillPromptAugmentor is not null)
            {
                skillManifest = await skillPromptAugmentor.GetSkillManifestAsync(task.GroupFolder, cancellationToken);
            }

            var capabilityProfile = runtimeCapabilityProfileResolver is null
                ? RuntimeCapabilityProfileFactory.Build("unknown", new RuntimePermissionPolicy())
                : await runtimeCapabilityProfileResolver.ResolveAsync(task.GroupFolder, cancellationToken);

            // Build full system preamble: platform capabilities + skills manifest + workspace files.
            var preamble = WorkspacePromptComposer.BuildWorkspacePreamble(wsContext, task.GroupFolder, task.ChatJid, capabilityProfile, skillManifest);
            var runPrompt = task.Prompt;
            var artifactSnapshot = artifactPublisher.CaptureSnapshot(task.GroupFolder);

            if (skillPromptAugmentor is not null)
            {
                // Augmentor adds [AUTO_SKILL_HINT] for best-match skill on top of full manifest.
                runPrompt = await skillPromptAugmentor.AugmentPromptAsync(runPrompt, task.Prompt ?? string.Empty, task.GroupFolder, cancellationToken);
            }

            using var executionCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            executionCts.CancelAfter(options.EffectiveTaskTimeout);
            using var lifecycleCts = CancellationTokenSource.CreateLinkedTokenSource(executionCts.Token);
            var statusReporter = channel is not null && channel.OwnsJid(task.ChatJid) && streamingStatusOptions.Enabled
                ? new ChannelStreamingStatusReporter(channel, task.ChatJid, streamingStatusOptions, FormatStreamingStatus)
                : null;
            var statusTask = statusReporter?.RunAsync(lifecycleCts.Token) ?? Task.CompletedTask;

            RuntimeTurnExecutionResult runResult;
            try
            {
                runResult = await RuntimeTurnExecutor.ExecuteAsync(
                    runtime,
                    new AgentRunRequest(
                        GroupFolder: task.GroupFolder,
                        ChatJid: task.ChatJid,
                        Prompt: runPrompt,
                        SessionId: sessionId,
                        IsScheduledTask: true,
                        CorrelationId: correlationId,
                        SystemPrompt: preamble),
                    onEvent: statusReporter is null
                        ? null
                        : streamEvent => statusReporter.ObserveAsync(streamEvent),
                    cancellationToken: executionCts.Token);
            }
            finally
            {
                await lifecycleCts.CancelAsync();
                try { await statusTask.ConfigureAwait(false); } catch (OperationCanceledException) { } catch (Exception) { }
            }

            if (UsesGroupContext(task) && !string.IsNullOrWhiteSpace(runResult.NewSessionId))
            {
                await store.SetSessionAsync(task.GroupFolder, runResult.NewSessionId!, cancellationToken);
            }

            if (runResult.Succeeded)
            {
                resultSummary = runResult.Result;

                if (sendMessage is not null && !string.IsNullOrWhiteSpace(runResult.Result))
                {
                    var outbound = runResult.Result.Trim();
                    var artifactPublish = channel is not null && channel.OwnsJid(task.ChatJid)
                        ? await artifactPublisher.PublishNewArtifactsAsync(channel, task.GroupFolder, task.ChatJid, artifactSnapshot, outbound, cancellationToken)
                        : RuntimeSessionArtifactPublisher.RuntimeArtifactPublishResult.None;

                    if (!artifactPublish.ConsumedCaption)
                    {
                        await sendMessage(task.ChatJid, outbound, cancellationToken);
                    }
                }
            }
            else
            {
                errorSummary = runResult.Error ?? "runtime returned failure";
            }
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            errorSummary = $"task exceeded timeout of {options.EffectiveTaskTimeout.TotalSeconds:0} seconds";
        }
        catch (Exception ex)
        {
            errorSummary = ex.Message;
            var errorCode = DeterministicErrorClassifier.Classify(ex);
            NetbotLog.Error("scheduler.task.exception", ex, new Dictionary<string, object?>
            {
                ["correlationId"] = correlationId,
                ["taskId"] = task.Id,
                ["errorCode"] = errorCode.ToString()
            });
        }
        finally
        {
            stopwatch.Stop();
            Interlocked.Decrement(ref inFlightTasks);

            var durationMs = (int)Math.Min(int.MaxValue, stopwatch.ElapsedMilliseconds);
            var runSucceeded = errorSummary is null;
            var lastStatus = runSucceeded ? "success" : "failed";
            var consecutiveFailureCount = runSucceeded ? 0 : task.ConsecutiveFailureCount + 1;
            var nextRun = ComputeNextRun(task, startedAt, consecutiveFailureCount, runSucceeded);
            var taskStatus = DetermineTaskStatus(task, consecutiveFailureCount, runSucceeded, nextRun);
            DateTimeOffset? disabledAt = string.Equals(taskStatus, "disabled", StringComparison.OrdinalIgnoreCase)
                ? startedAt
                : null;

            await store.LogTaskRunAsync(
                new TaskRunLogEntry(
                    TaskId: task.Id,
                    RunAt: startedAt,
                    DurationMs: durationMs,
                    Status: lastStatus,
                    Result: resultSummary,
                    Error: errorSummary),
                cancellationToken);

            await store.ApplyTaskExecutionStateAsync(
                task.Id,
                new TaskExecutionStateUpdate(
                    LastAttemptedAt: startedAt,
                    LastRun: startedAt,
                    NextRun: nextRun,
                    Status: taskStatus,
                    LastStatus: lastStatus,
                    LastResult: resultSummary,
                    LastError: errorSummary,
                    LastDurationMs: durationMs,
                    ConsecutiveFailureCount: consecutiveFailureCount,
                    DisabledAt: disabledAt),
                cancellationToken);

            HeartbeatProbe.Report(
                runSucceeded ? "healthy" : "degraded",
                runSucceeded ? $"Task {task.Id} completed." : $"Task {task.Id} failed.",
                nextRun,
                new
                {
                    taskId = task.Id,
                    taskStatus,
                    lastStatus,
                    nextRun,
                    durationMs,
                    consecutiveFailureCount,
                    inFlightTasks
                });

            NetbotLog.Info("scheduler.task.end", new Dictionary<string, object?>
            {
                ["correlationId"] = correlationId,
                ["taskId"] = task.Id,
                ["status"] = lastStatus,
                ["taskStatus"] = taskStatus,
                ["durationMs"] = stopwatch.ElapsedMilliseconds,
                ["nextRun"] = nextRun
            });
        }
    }

    private TimeSpan ComputeLoopDelay(DateTimeOffset now, DateTimeOffset? nextWake)
    {
        if (nextWake is null)
        {
            return options.PollInterval;
        }

        var delay = nextWake.Value - now;
        if (delay <= TimeSpan.Zero)
        {
            return options.EffectiveMinWakeDelay;
        }

        return delay < options.EffectiveMinWakeDelay
            ? options.EffectiveMinWakeDelay
            : delay > options.PollInterval
                ? options.PollInterval
                : delay;
    }

    private async Task<string?> ResolveSessionIdAsync(ScheduledTask task, CancellationToken cancellationToken)
    {
        if (!UsesGroupContext(task))
        {
            return null;
        }

        var sessions = await store.GetAllSessionsAsync(cancellationToken);
        sessions.TryGetValue(task.GroupFolder, out var sessionId);
        return sessionId;
    }

    private static bool UsesGroupContext(ScheduledTask task)
        => string.Equals(task.ContextMode, "group", StringComparison.OrdinalIgnoreCase);

    private string DetermineTaskStatus(ScheduledTask task, int consecutiveFailureCount, bool runSucceeded, DateTimeOffset? nextRun)
    {
        if (runSucceeded)
        {
            return string.Equals(task.ScheduleType, "once", StringComparison.Ordinal) ? "completed" : "active";
        }

        if (consecutiveFailureCount >= options.MaxConsecutiveFailures)
        {
            return "disabled";
        }

        return nextRun is null ? "disabled" : "active";
    }

    private DateTimeOffset? ComputeNextRun(ScheduledTask task, DateTimeOffset from, int consecutiveFailureCount, bool runSucceeded)
    {
        var baseNext = ComputeScheduledNextRun(task, from);
        if (runSucceeded)
        {
            return baseNext;
        }

        if (consecutiveFailureCount >= options.MaxConsecutiveFailures)
        {
            return null;
        }

        var retryDelay = ComputeFailureBackoff(task, consecutiveFailureCount);
        var retryAt = from.Add(retryDelay);
        if (baseNext is null)
        {
            return retryAt;
        }

        return retryAt > baseNext.Value ? retryAt : baseNext.Value;
    }

    private TimeSpan ComputeFailureBackoff(ScheduledTask task, int consecutiveFailureCount)
    {
        var baseDelay = string.Equals(task.ScheduleType, "interval", StringComparison.Ordinal) && long.TryParse(task.ScheduleValue, out var millis) && millis > 0
            ? TimeSpan.FromMilliseconds(millis)
            : TimeSpan.FromMinutes(1);

        var exponent = Math.Max(0, consecutiveFailureCount - 1);
        var scale = Math.Pow(2, exponent);
        var scaledTicks = (long)Math.Min(baseDelay.Ticks * scale, options.EffectiveFailureBackoffCap.Ticks);
        return TimeSpan.FromTicks(Math.Max(options.EffectiveMinWakeDelay.Ticks, scaledTicks));
    }

    private static DateTimeOffset? ComputeScheduledNextRun(ScheduledTask task, DateTimeOffset from)
    {
        if (string.Equals(task.ScheduleType, "once", StringComparison.Ordinal))
        {
            return null;
        }

        if (string.Equals(task.ScheduleType, "interval", StringComparison.Ordinal))
        {
            if (!long.TryParse(task.ScheduleValue, out var millis) || millis <= 0)
            {
                return null;
            }

            return from.AddMilliseconds(millis);
        }

        if (string.Equals(task.ScheduleType, "cron", StringComparison.Ordinal))
        {
            try
            {
                var expression = CronExpression.Parse(task.ScheduleValue);
                var next = expression.GetNextOccurrence(from.UtcDateTime, TimeZoneInfo.Utc, false);
                if (next is null)
                {
                    return null;
                }

                return new DateTimeOffset(DateTime.SpecifyKind(next.Value, DateTimeKind.Utc));
            }
            catch
            {
                return null;
            }
        }

        return null;
    }

    private string FormatStreamingStatus(StreamStatusPhase phase)
    {
        return phase switch
        {
            StreamStatusPhase.Thinking => $"{options.ResponsePrefix} is thinking...",
            StreamStatusPhase.Tooling => $"{options.ResponsePrefix} is using tools...",
            StreamStatusPhase.Drafting => $"{options.ResponsePrefix} is drafting a reply...",
            _ => $"{options.ResponsePrefix} is working..."
        };
    }
}
