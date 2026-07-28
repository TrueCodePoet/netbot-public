using Cronos;
using netbot.Core.Channels;
using netbot.Core.Ipc;
using netbot.Core.Observability;
using netbot.Core.Storage;

namespace netbot.Infrastructure.Ipc;

public sealed class IpcProcessor : IIpcProcessor
{
    private readonly INetbotStore store;
    private readonly Func<string, string, CancellationToken, Task> sendMessage;
    private readonly Func<string, RegisteredGroup, CancellationToken, Task>? onRegisterGroup;
    // rootPath lets spawn_agent create group folders on disk.
    private readonly string? rootPath;
    // Callback to wake the group queue after a sub-agent is spawned or a result arrives.
    private readonly Action<string>? onGroupFolderReady;

    public IpcProcessor(
        INetbotStore store,
        Func<string, string, CancellationToken, Task> sendMessage,
        Func<string, RegisteredGroup, CancellationToken, Task>? onRegisterGroup = null,
        string? rootPath = null,
        Action<string>? onGroupFolderReady = null)
    {
        this.store = store;
        this.sendMessage = sendMessage;
        this.onRegisterGroup = onRegisterGroup;
        this.rootPath = rootPath;
        this.onGroupFolderReady = onGroupFolderReady;
    }

    public async Task ProcessMessageAsync(IpcMessageRequest request, string sourceGroup, bool isMain, CancellationToken cancellationToken = default)
    {
        if (!string.Equals(request.Type, "message", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(request.ChatJid) || string.IsNullOrWhiteSpace(request.Text))
        {
            return;
        }

        var groups = await store.GetAllRegisteredGroupsAsync(cancellationToken);
        if (!isMain)
        {
            if (!groups.TryGetValue(request.ChatJid, out var targetGroup) || !string.Equals(targetGroup.Folder, sourceGroup, StringComparison.Ordinal))
            {
                return;
            }
        }

        await sendMessage(request.ChatJid, request.Text, cancellationToken);
    }

    public async Task ProcessTaskAsync(IpcTaskRequest request, string sourceGroup, bool isMain, CancellationToken cancellationToken = default)
    {
        switch (request.Type)
        {
            case "schedule_task":
                await ProcessScheduleTaskAsync(request, sourceGroup, isMain, cancellationToken);
                return;

            case "pause_task":
                await ProcessUpdateTaskStatusAsync(request.TaskId, "paused", sourceGroup, isMain, cancellationToken);
                return;

            case "resume_task":
                await ProcessUpdateTaskStatusAsync(request.TaskId, "active", sourceGroup, isMain, cancellationToken);
                return;

            case "cancel_task":
                await ProcessCancelTaskAsync(request.TaskId, sourceGroup, isMain, cancellationToken);
                return;

            case "register_group":
                await ProcessRegisterGroupAsync(request, isMain, cancellationToken);
                return;

            case "spawn_agent":
                await ProcessSpawnAgentAsync(request, sourceGroup, cancellationToken);
                return;

            case "report_result":
                await ProcessReportResultAsync(request, sourceGroup, cancellationToken);
                return;

            case "notify_parent":
                await ProcessNotifyParentAsync(request, sourceGroup, cancellationToken);
                return;

            case "send_to_agent":
                await ProcessSendToAgentAsync(request, sourceGroup, cancellationToken);
                return;

            default:
                return;
        }
    }

    private async Task ProcessScheduleTaskAsync(IpcTaskRequest request, string sourceGroup, bool isMain, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.Prompt)
            || string.IsNullOrWhiteSpace(request.ScheduleType)
            || string.IsNullOrWhiteSpace(request.ScheduleValue)
            || string.IsNullOrWhiteSpace(request.TargetJid))
        {
            NetbotLog.Info("ipc.schedule_task.rejected", new Dictionary<string, object?>
            {
                ["sourceGroup"] = sourceGroup,
                ["reason"] = "missing_required_fields",
                ["hasPrompt"] = !string.IsNullOrWhiteSpace(request.Prompt),
                ["hasScheduleType"] = !string.IsNullOrWhiteSpace(request.ScheduleType),
                ["hasScheduleValue"] = !string.IsNullOrWhiteSpace(request.ScheduleValue),
                ["hasTargetJid"] = !string.IsNullOrWhiteSpace(request.TargetJid)
            });
            return;
        }

        var groups = await store.GetAllRegisteredGroupsAsync(cancellationToken);
        if (!groups.TryGetValue(request.TargetJid, out var targetGroup))
        {
            NetbotLog.Info("ipc.schedule_task.rejected", new Dictionary<string, object?>
            {
                ["sourceGroup"] = sourceGroup,
                ["reason"] = "target_jid_not_registered",
                ["targetJid"] = request.TargetJid
            });
            return;
        }

        if (!isMain && !string.Equals(targetGroup.Folder, sourceGroup, StringComparison.Ordinal))
        {
            NetbotLog.Info("ipc.schedule_task.rejected", new Dictionary<string, object?>
            {
                ["sourceGroup"] = sourceGroup,
                ["reason"] = "cross_group_schedule_not_allowed",
                ["targetJid"] = request.TargetJid,
                ["targetFolder"] = targetGroup.Folder
            });
            return;
        }

        if (!TryComputeNextRun(request.ScheduleType, request.ScheduleValue, out var nextRun))
        {
            NetbotLog.Info("ipc.schedule_task.rejected", new Dictionary<string, object?>
            {
                ["sourceGroup"] = sourceGroup,
                ["reason"] = "invalid_schedule",
                ["scheduleType"] = request.ScheduleType,
                ["scheduleValue"] = request.ScheduleValue
            });
            return;
        }

        var scheduleType = request.ScheduleType;
        var contextMode = string.Equals(request.ContextMode, "group", StringComparison.Ordinal)
            ? "group"
            : "isolated";

        var task = new ScheduledTask(
            Id: $"task-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}"[..30],
            GroupFolder: targetGroup.Folder,
            ChatJid: request.TargetJid,
            Prompt: request.Prompt,
            ScheduleType: scheduleType,
            ScheduleValue: request.ScheduleValue,
            ContextMode: contextMode,
            NextRun: nextRun,
            LastRun: null,
            LastResult: null,
            Status: "active",
            CreatedAt: DateTimeOffset.UtcNow);

        await store.CreateTaskAsync(task, cancellationToken);

        NetbotLog.Info("ipc.schedule_task.created", new Dictionary<string, object?>
        {
            ["sourceGroup"] = sourceGroup,
            ["taskId"] = task.Id,
            ["targetJid"] = task.ChatJid,
            ["targetFolder"] = task.GroupFolder,
            ["scheduleType"] = task.ScheduleType,
            ["scheduleValue"] = task.ScheduleValue,
            ["contextMode"] = task.ContextMode,
            ["isMain"] = isMain
        });
    }

    private static bool TryComputeNextRun(string scheduleType, string scheduleValue, out DateTimeOffset? nextRun)
    {
        nextRun = null;

        if (string.Equals(scheduleType, "cron", StringComparison.Ordinal))
        {
            try
            {
                var cron = CronExpression.Parse(scheduleValue);
                var utcNow = DateTime.UtcNow;
                var occurrence = cron.GetNextOccurrence(utcNow, TimeZoneInfo.Utc, false);
                if (occurrence is null)
                {
                    return false;
                }

                nextRun = new DateTimeOffset(DateTime.SpecifyKind(occurrence.Value, DateTimeKind.Utc));
                return true;
            }
            catch
            {
                return false;
            }
        }

        if (string.Equals(scheduleType, "interval", StringComparison.Ordinal))
        {
            if (!long.TryParse(scheduleValue, out var millis) || millis <= 0)
            {
                return false;
            }

            nextRun = DateTimeOffset.UtcNow.AddMilliseconds(millis);
            return true;
        }

        if (string.Equals(scheduleType, "once", StringComparison.Ordinal))
        {
            if (!DateTimeOffset.TryParse(scheduleValue, out var when))
            {
                return false;
            }

            nextRun = when.ToUniversalTime();
            return true;
        }

        return false;
    }

    private async Task ProcessUpdateTaskStatusAsync(string? taskId, string status, string sourceGroup, bool isMain, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return;
        }

        var task = await store.GetTaskByIdAsync(taskId, cancellationToken);
        if (task is null)
        {
            return;
        }

        if (!isMain && !string.Equals(task.GroupFolder, sourceGroup, StringComparison.Ordinal))
        {
            return;
        }

        await store.UpdateTaskAsync(taskId, new TaskUpdate(Status: status), cancellationToken);
    }

    private async Task ProcessCancelTaskAsync(string? taskId, string sourceGroup, bool isMain, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(taskId))
        {
            return;
        }

        var task = await store.GetTaskByIdAsync(taskId, cancellationToken);
        if (task is null)
        {
            return;
        }

        if (!isMain && !string.Equals(task.GroupFolder, sourceGroup, StringComparison.Ordinal))
        {
            return;
        }

        await store.DeleteTaskAsync(taskId, cancellationToken);
    }

    private async Task ProcessRegisterGroupAsync(IpcTaskRequest request, bool isMain, CancellationToken cancellationToken)
    {
        if (!isMain
            || string.IsNullOrWhiteSpace(request.Jid)
            || string.IsNullOrWhiteSpace(request.Name)
            || string.IsNullOrWhiteSpace(request.Folder)
            || string.IsNullOrWhiteSpace(request.Trigger))
        {
            return;
        }

        var group = new RegisteredGroup(
            Name: request.Name,
            Folder: request.Folder,
            TriggerPattern: request.Trigger,
            AddedAt: DateTimeOffset.UtcNow,
            RequiresTrigger: request.RequiresTrigger ?? true,
            ContainerConfigJson: request.ContainerConfigJson);

        await store.SetRegisteredGroupAsync(request.Jid, group, cancellationToken);

        if (onRegisterGroup is not null)
        {
            await onRegisterGroup(request.Jid, group, cancellationToken);
        }
    }

    private async Task ProcessSpawnAgentAsync(IpcTaskRequest request, string sourceGroup, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.SpawnName) || string.IsNullOrWhiteSpace(request.SpawnPrompt))
        {
            return;
        }

        var sessionId = !string.IsNullOrWhiteSpace(request.SpawnSessionId)
            ? request.SpawnSessionId
            : $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds():x}";

        // Stable, collision-resistant folder name scoped to the parent group.
        var subFolder = $"sub-{sourceGroup}-{request.SpawnName}";
        var syntheticJid = $"{sessionId}-{request.SpawnName}@sub-agent";

        // Create the group folder on disk and optionally inherit parent CLAUDE.md.
        if (rootPath is not null)
        {
            var folderPath = Path.Combine(rootPath, "groups", subFolder);
            Directory.CreateDirectory(folderPath);

            var parentClaude = Path.Combine(rootPath, "groups", sourceGroup, "CLAUDE.md");
            var subClaude = Path.Combine(folderPath, "CLAUDE.md");
            if (File.Exists(parentClaude) && !File.Exists(subClaude))
            {
                File.Copy(parentClaude, subClaude);
            }
        }

        // Session-scoped image pinning: capture the current guard + skills images so a rolling
        // deploy mid-task cannot swap the image out from under an in-flight sub-agent.
        var pinnedContainerConfigJson = BuildPinnedContainerConfigJson();

        var group = new RegisteredGroup(
            Name: request.SpawnName,
            Folder: subFolder,
            TriggerPattern: ".*",
            AddedAt: DateTimeOffset.UtcNow,
            RequiresTrigger: false,
            ContainerConfigJson: pinnedContainerConfigJson,
            AllowFrom: null,
            ParentFolder: sourceGroup,
            IsEphemeral: true,
            AgentSessionId: sessionId,
            AgentId: $"sub-{sessionId}-{request.SpawnName.Trim().ToLowerInvariant()}");

        await store.SetRegisteredGroupAsync(syntheticJid, group, cancellationToken);

        // Store a synthetic inbound message so the orchestrator has something to pick up.
        var message = new NewMessage(
            Id: $"spawn-{sessionId}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
            ChatJid: syntheticJid,
            Sender: $"host@{sourceGroup}",
            SenderName: sourceGroup,
            Content: request.SpawnPrompt,
            Timestamp: DateTimeOffset.UtcNow);

        await store.StoreMessageAsync(message, cancellationToken);

        NetbotLog.Info("ipc.spawn_agent.registered", new Dictionary<string, object?>
        {
            ["sourceGroup"] = sourceGroup,
            ["subFolder"] = subFolder,
            ["syntheticJid"] = syntheticJid,
            ["sessionId"] = sessionId
        });

        // Wake the group queue so the sub-agent runs on the next orchestrator tick.
        onGroupFolderReady?.Invoke(subFolder);
    }

    private async Task ProcessSendToAgentAsync(IpcTaskRequest request, string sourceGroup, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.TargetAgentId) && string.IsNullOrWhiteSpace(request.SpawnName))
        {
            return;
        }

        if (string.IsNullOrWhiteSpace(request.SpawnPrompt))
        {
            return;
        }

        var groups = await store.GetAllRegisteredGroupsAsync(cancellationToken);
        var sourceEntry = groups.Values.FirstOrDefault(group => string.Equals(group.Folder, sourceGroup, StringComparison.Ordinal));
        var sourceAgentId = sourceEntry?.AgentId ?? sourceGroup;

        var targetGroup = !string.IsNullOrWhiteSpace(request.TargetAgentId)
            ? groups.Values.FirstOrDefault(group => string.Equals(group.AgentId ?? group.Folder, request.TargetAgentId, StringComparison.Ordinal))
            : groups.Values.FirstOrDefault(group => string.Equals(group.Folder, request.SpawnName, StringComparison.Ordinal));

        if (targetGroup is null)
        {
            NetbotLog.Info("ipc.send_to_agent.target_not_found", new Dictionary<string, object?>
            {
                ["sourceGroup"] = sourceGroup,
                ["targetAgentId"] = request.TargetAgentId,
                ["targetFolder"] = request.SpawnName
            });
            return;
        }

        var targetJid = groups
            .Where(pair => string.Equals(pair.Value.Folder, targetGroup.Folder, StringComparison.Ordinal))
            .Select(pair => pair.Key)
            .FirstOrDefault();

        if (targetJid is null)
        {
            NetbotLog.Info("ipc.send_to_agent.target_jid_missing", new Dictionary<string, object?>
            {
                ["sourceGroup"] = sourceGroup,
                ["targetAgentId"] = targetGroup.AgentId ?? targetGroup.Folder,
                ["targetFolder"] = targetGroup.Folder
            });
            return;
        }

        var policy = await store.GetAgentLinkPolicyAsync(sourceAgentId, targetGroup.AgentId ?? targetGroup.Folder, cancellationToken);
        if (policy is not null && !policy.AllowMessages)
        {
            NetbotLog.Info("ipc.send_to_agent.blocked", new Dictionary<string, object?>
            {
                ["sourceGroup"] = sourceGroup,
                ["sourceAgentId"] = sourceAgentId,
                ["targetAgentId"] = targetGroup.AgentId ?? targetGroup.Folder,
                ["reason"] = "link_policy_denied"
            });
            return;
        }

        var message = new NewMessage(
            Id: $"ipc-{sourceGroup}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
            ChatJid: targetJid,
            Sender: $"agent:{sourceAgentId}",
            SenderName: sourceAgentId,
            Content: request.SpawnPrompt,
            Timestamp: DateTimeOffset.UtcNow);

        await store.StoreMessageAsync(message, cancellationToken);

        NetbotLog.Info("ipc.send_to_agent.delivered", new Dictionary<string, object?>
        {
            ["sourceGroup"] = sourceGroup,
            ["sourceAgentId"] = sourceAgentId,
            ["targetAgentId"] = targetGroup.AgentId ?? targetGroup.Folder,
            ["targetFolder"] = targetGroup.Folder,
            ["targetJid"] = targetJid
        });

        onGroupFolderReady?.Invoke(targetGroup.Folder);
    }

    private async Task ProcessReportResultAsync(IpcTaskRequest request, string sourceGroup, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.ResultText))
        {
            return;
        }

        var groups = await store.GetAllRegisteredGroupsAsync(cancellationToken);

        // Find the sub-agent's registration to locate the parent.
        var sourceEntry = groups.Values.FirstOrDefault(g =>
            string.Equals(g.Folder, sourceGroup, StringComparison.Ordinal));

        if (sourceEntry?.ParentFolder is null)
        {
            return; // Not a sub-agent or parent already cleaned up.
        }

        var parentFolder = sourceEntry.ParentFolder;
        var parentJid = groups
            .Where(pair => string.Equals(pair.Value.Folder, parentFolder, StringComparison.Ordinal))
            .Select(pair => pair.Key)
            .FirstOrDefault();

        if (parentJid is null)
        {
            return;
        }

        // Inject the result as an inbound message to the parent group.
        var resultMessage = new NewMessage(
            Id: $"result-{sourceGroup}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
            ChatJid: parentJid,
            Sender: $"sub-agent@{sourceGroup}",
            SenderName: sourceGroup,
            Content: $"[Sub-agent '{sourceGroup}' result]\n{request.ResultText}",
            Timestamp: DateTimeOffset.UtcNow);

        await store.StoreMessageAsync(resultMessage, cancellationToken);

        NetbotLog.Info("ipc.report_result.delivered", new Dictionary<string, object?>
        {
            ["sourceGroup"] = sourceGroup,
            ["parentFolder"] = parentFolder,
            ["parentJid"] = parentJid
        });

        // Wake the parent so it processes the result.
        onGroupFolderReady?.Invoke(parentFolder);

        // Clean up the ephemeral sub-agent registration once the result is delivered.
        if (sourceEntry.IsEphemeral)
        {
            var subJid = groups
                .Where(pair => string.Equals(pair.Value.Folder, sourceGroup, StringComparison.Ordinal))
                .Select(pair => pair.Key)
                .FirstOrDefault();

            if (subJid is not null)
            {
                await store.DeleteRegisteredGroupAsync(subJid, cancellationToken);

                NetbotLog.Info("ipc.report_result.cleanup", new Dictionary<string, object?>
                {
                    ["sourceGroup"] = sourceGroup,
                    ["subJid"] = subJid
                });
            }
        }
    }

    /// <summary>
    /// Captures the current NETBOT_CONTAINER_IMAGE and NETBOT_SKILL_CONTAINER_IMAGE values into
    /// a ContainerConfigJson override blob so the sub-agent continues to use the same images for
    /// its entire lifetime even if a deploy changes the global env vars mid-task.
    /// Returns null when neither variable is set (avoids storing a no-op blob).
    /// </summary>
    private static string? BuildPinnedContainerConfigJson()
    {
        var guardImage = System.Environment.GetEnvironmentVariable("NETBOT_CONTAINER_IMAGE");
        var skillImage = System.Environment.GetEnvironmentVariable("NETBOT_SKILL_CONTAINER_IMAGE");
        var botRuntimeImage = System.Environment.GetEnvironmentVariable("NETBOT_BOT_CONTAINER_IMAGE");
        var runtimeEngine = System.Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ENGINE")
            ?? System.Environment.GetEnvironmentVariable("NETBOT_AGENT_RUNTIME_ENGINE");
        var runtimeModel = System.Environment.GetEnvironmentVariable("COPILOT_MODEL")
            ?? System.Environment.GetEnvironmentVariable("OPENAI_MODEL")
            ?? System.Environment.GetEnvironmentVariable("AZURE_OPENAI_MODEL")
            ?? System.Environment.GetEnvironmentVariable("ANTHROPIC_MODEL");
        var runtimePermissions = new Dictionary<string, object?>(StringComparer.Ordinal)
        {
            ["allowRead"] = ReadOptionalBooleanEnvironment("NETBOT_RUNTIME_ALLOW_READ"),
            ["allowWrite"] = ReadOptionalBooleanEnvironment("NETBOT_RUNTIME_ALLOW_WRITE"),
            ["allowShell"] = ReadOptionalBooleanEnvironment("NETBOT_RUNTIME_ALLOW_SHELL"),
            ["allowUrl"] = ReadOptionalBooleanEnvironment("NETBOT_RUNTIME_ALLOW_URL"),
            ["allowMcp"] = ReadOptionalBooleanEnvironment("NETBOT_RUNTIME_ALLOW_MCP"),
            ["allowCustomTools"] = ReadOptionalBooleanEnvironment("NETBOT_RUNTIME_ALLOW_CUSTOM_TOOLS"),
        };
        var hasRuntimePermissionOverrides = runtimePermissions.Values.Any(value => value is not null);

        if (string.IsNullOrWhiteSpace(guardImage)
            && string.IsNullOrWhiteSpace(skillImage)
            && string.IsNullOrWhiteSpace(botRuntimeImage)
            && string.IsNullOrWhiteSpace(runtimeEngine)
            && string.IsNullOrWhiteSpace(runtimeModel)
            && !hasRuntimePermissionOverrides)
        {
            return null;
        }

        var payload = new Dictionary<string, object?>(StringComparer.Ordinal);
        if (!string.IsNullOrWhiteSpace(guardImage))
        {
            payload["containerGuard"] = new Dictionary<string, object?>
            {
                ["image"] = guardImage
            };
        }

        if (!string.IsNullOrWhiteSpace(skillImage))
        {
            payload["skillExecution"] = new Dictionary<string, object?>
            {
                ["image"] = skillImage
            };
        }

        if (!string.IsNullOrWhiteSpace(botRuntimeImage)
            || !string.IsNullOrWhiteSpace(runtimeEngine)
            || !string.IsNullOrWhiteSpace(runtimeModel)
            || hasRuntimePermissionOverrides)
        {
            var runtimePayload = new Dictionary<string, object?>
            {
                ["botRuntimeImage"] = botRuntimeImage,
                ["engine"] = runtimeEngine,
                ["model"] = runtimeModel
            };

            if (hasRuntimePermissionOverrides)
            {
                runtimePayload["permissions"] = runtimePermissions;
            }

            payload["runtime"] = runtimePayload;
        }

        return System.Text.Json.JsonSerializer.Serialize(payload, new System.Text.Json.JsonSerializerOptions
        {
            PropertyNamingPolicy = System.Text.Json.JsonNamingPolicy.CamelCase,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        });
    }

    private static bool? ReadOptionalBooleanEnvironment(string name)
    {
        var value = System.Environment.GetEnvironmentVariable(name);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Trim().ToLowerInvariant() switch
        {
            "true" or "1" or "yes" or "on" => true,
            "false" or "0" or "no" or "off" => false,
            _ => null,
        };
    }

    /// <summary>
    /// Delivers a notification from this agent to its parent group without cleaning up the agent.
    /// Mirrors <see cref="ProcessReportResultAsync"/> but skips the ephemeral sub-agent deletion,
    /// making it safe for persistent named agents to report progress or partial results.
    /// </summary>
    private async Task ProcessNotifyParentAsync(IpcTaskRequest request, string sourceGroup, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(request.ResultText))
        {
            return;
        }

        var groups = await store.GetAllRegisteredGroupsAsync(cancellationToken);

        var sourceEntry = groups.Values.FirstOrDefault(g =>
            string.Equals(g.Folder, sourceGroup, StringComparison.Ordinal));

        if (sourceEntry?.ParentFolder is null)
        {
            return; // Not a sub-agent — no parent to notify.
        }

        var parentFolder = sourceEntry.ParentFolder;
        var parentJid = groups
            .Where(pair => string.Equals(pair.Value.Folder, parentFolder, StringComparison.Ordinal))
            .Select(pair => pair.Key)
            .FirstOrDefault();

        if (parentJid is null)
        {
            return;
        }

        var resultMessage = new NewMessage(
            Id: $"notify-{sourceGroup}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
            ChatJid: parentJid,
            Sender: $"agent@{sourceGroup}",
            SenderName: sourceGroup,
            Content: $"[Agent '{sourceGroup}' notification]\n{request.ResultText}",
            Timestamp: DateTimeOffset.UtcNow);

        await store.StoreMessageAsync(resultMessage, cancellationToken);

        NetbotLog.Info("ipc.notify_parent.delivered", new Dictionary<string, object?>
        {
            ["sourceGroup"] = sourceGroup,
            ["parentFolder"] = parentFolder,
            ["parentJid"] = parentJid
        });

        // Wake the parent queue — do NOT clean up the agent registration.
        onGroupFolderReady?.Invoke(parentFolder);
    }
}
