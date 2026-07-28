using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using netbot.Core.Channels;
using netbot.Core.Observability;
using netbot.Core.Queue;
using netbot.Core.Runtime;
using netbot.Core.Skills;
using netbot.Core.Storage;
using netbot.Core.Workspace;
using netbot.Infrastructure.Channels;
using netbot.Infrastructure.Prompts;
using netbot.Infrastructure.Runtime;

namespace netbot.Infrastructure.Orchestration;

public sealed class MessageOrchestrator
{
    private static readonly TimeSpan MessageClaimLease = TimeSpan.FromMinutes(5);
    private const string GlobalTimestampKey = "router.lastTimestamp";
    private static readonly JsonSerializerOptions ContainerConfigJsonOptions = new()
    {
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private readonly INetbotStore store;
    private readonly IGroupQueue groupQueue;
    private readonly IAgentRuntime runtime;
    private readonly IChannel channel;
    private readonly ISkillPromptAugmentor? skillPromptAugmentor;
    private readonly IWorkspaceContextLoader? workspaceContextLoader;
    private readonly IRuntimeCapabilityProfileResolver? runtimeCapabilityProfileResolver;
    private readonly Func<string, CancellationToken, Task>? ensureGroupWorkspaceReady;
    private readonly StreamingStatusOptions streamingStatusOptions;
    private readonly ChannelPersistenceBridge persistenceBridge;
    private readonly RuntimeSessionArtifactPublisher artifactPublisher;
    private readonly string botPrefix;

    public MessageOrchestrator(
        INetbotStore store,
        IGroupQueue groupQueue,
        IAgentRuntime runtime,
        IChannel channel,
        ISkillPromptAugmentor? skillPromptAugmentor = null,
        IWorkspaceContextLoader? workspaceContextLoader = null,
        IRuntimeCapabilityProfileResolver? runtimeCapabilityProfileResolver = null,
        Func<string, CancellationToken, Task>? ensureGroupWorkspaceReady = null,
        StreamingStatusOptions? streamingStatusOptions = null,
        string? rootPath = null,
        string botPrefix = "netbot")
    {
        this.store = store;
        this.groupQueue = groupQueue;
        this.runtime = runtime;
        this.channel = channel;
        this.skillPromptAugmentor = skillPromptAugmentor;
        this.workspaceContextLoader = workspaceContextLoader;
        this.runtimeCapabilityProfileResolver = runtimeCapabilityProfileResolver;
        this.ensureGroupWorkspaceReady = ensureGroupWorkspaceReady;
        this.streamingStatusOptions = streamingStatusOptions ?? StreamingStatusOptions.Disabled;
        persistenceBridge = new ChannelPersistenceBridge(channel, store);
        artifactPublisher = new RuntimeSessionArtifactPublisher(rootPath ?? Directory.GetCurrentDirectory());
        this.botPrefix = botPrefix;

        this.groupQueue.SetProcessMessagesHandler(ProcessGroupMessagesAsync);
    }

    public async Task RunOnceAsync(CancellationToken cancellationToken = default)
    {
        NetbotLog.Info("orchestrator.run.start");
        var groups = await store.GetAllRegisteredGroupsAsync(cancellationToken);
        if (groups.Count == 0)
        {
            NetbotLog.Info("orchestrator.run.no_groups");
            return;
        }

        var chats = await store.GetAllChatsAsync(cancellationToken);
        var jids = chats.Select(chat => chat.Jid).Where(channel.OwnsJid).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (jids.Length == 0)
        {
            NetbotLog.Info("orchestrator.run.no_owned_jids");
            return;
        }

        var globalTimestamp = await ReadTimestampStateAsync(GlobalTimestampKey, cancellationToken);
        await persistenceBridge.SyncGroupMetadataAsync(cancellationToken);
        globalTimestamp = await persistenceBridge.IngestInboundMessagesAsync(globalTimestamp, cancellationToken);

        var (messages, _) = await store.GetNewMessagesAsync(jids, globalTimestamp, processingGroupFolder: null, cancellationToken);
        if (messages.Count == 0)
        {
            NetbotLog.Info("orchestrator.run.no_messages");
            return;
        }

        NetbotLog.Info("orchestrator.run.messages_detected", new Dictionary<string, object?>
        {
            ["messageCount"] = messages.Count
        });

        var bindings = await store.GetRouteBindingsAsync(cancellationToken);
        var pendingFolders = messages
            .Select(message => ResolveTargetGroupFolder(message, groups, bindings))
            .Where(folder => !string.IsNullOrWhiteSpace(folder))
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        foreach (var folder in pendingFolders)
        {
            groupQueue.EnqueueMessageCheck(folder!);
        }

        NetbotLog.Info("orchestrator.run.end", new Dictionary<string, object?>
        {
            ["groupCount"] = pendingFolders.Length
        });
    }

    private async Task<bool> ProcessGroupMessagesAsync(string groupFolder, CancellationToken cancellationToken)
    {
        var groups = await store.GetAllRegisteredGroupsAsync(cancellationToken);
        var registeredGroup = groups.Values.FirstOrDefault(group => string.Equals(group.Folder, groupFolder, StringComparison.Ordinal));
        if (registeredGroup is null)
        {
            return true;
        }

        var chats = await store.GetAllChatsAsync(cancellationToken);
        var targetJids = chats
            .Select(chat => chat.Jid)
            .Where(channel.OwnsJid)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();

        if (targetJids.Length == 0)
        {
            return true;
        }

        var groupTimestampKey = $"router.group.{groupFolder}.lastTimestamp";
        var since = await ReadTimestampStateAsync(groupTimestampKey, cancellationToken);
        var (messages, newestTimestamp) = await store.GetNewMessagesAsync(targetJids, since, groupFolder, cancellationToken);
        if (messages.Count == 0)
        {
            return true;
        }

        var bindings = await store.GetRouteBindingsAsync(cancellationToken);
        var routeableMessages = messages
            .Where(message => string.Equals(ResolveTargetGroupFolder(message, groups, bindings), groupFolder, StringComparison.Ordinal))
            .ToArray();
        if (routeableMessages.Length == 0)
        {
            return true;
        }

        var sessionMap = await store.GetAllSessionsAsync(cancellationToken);
        sessionMap.TryGetValue(groupFolder, out var sessionId);

        foreach (var chatBatch in routeableMessages.GroupBy(message => message.ChatJid))
        {
            var correlationId = $"msg-{groupFolder}-{chatBatch.Key}-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
            var filtered = chatBatch
                .Where(message => ShouldProcessMessage(message, registeredGroup))
                .ToArray();

            if (filtered.Length == 0)
            {
                continue;
            }

            await store.ClaimMessageBatchAsync(groupFolder, filtered, MessageClaimLease, cancellationToken);
            NetbotLog.Info("orchestrator.message.claimed", new Dictionary<string, object?>
            {
                ["correlationId"] = correlationId,
                ["groupFolder"] = groupFolder,
                ["chatJid"] = chatBatch.Key,
                ["messageIds"] = filtered.Select(static message => message.Id).ToArray(),
                ["leaseSeconds"] = MessageClaimLease.TotalSeconds
            });

            var completedBatch = false;
            using var routeScope = BeginOutboundRouteScope(chatBatch.Key, filtered);

            try
            {

                if (ensureGroupWorkspaceReady is not null)
                {
                    await ensureGroupWorkspaceReady(groupFolder, cancellationToken);
                }

                // Single-message directive check (/reset, /status).
                if (filtered.Length == 1)
                {
                    var content = filtered[0].Content?.Trim() ?? string.Empty;
                    if (await TryHandleDirectiveAsync(content, chatBatch.Key, groupFolder, registeredGroup, sessionId, correlationId, cancellationToken))
                    {
                        completedBatch = true;
                        continue;
                    }
                }

                NetbotLog.Info("orchestrator.message.start", new Dictionary<string, object?>
                {
                    ["correlationId"] = correlationId,
                    ["groupFolder"] = groupFolder,
                    ["chatJid"] = chatBatch.Key,
                    ["messageCount"] = filtered.Length
                });

                // Load workspace context (AGENTS.md, SOUL.md, USER.md, etc.) for injection.
                // Sub-agents (JID ends with @sub-agent) receive only AGENTS.md + TOOLS.md
                // (OpenClaw SUBAGENT_BOOTSTRAP_ALLOWLIST parity).
                var isSubAgent = chatBatch.Key.EndsWith("@sub-agent", StringComparison.OrdinalIgnoreCase);
                WorkspaceContextResult? wsContext = null;
                if (workspaceContextLoader is not null)
                {
                    wsContext = await workspaceContextLoader.LoadAsync(groupFolder, isScheduledTask: false, isSubAgent: isSubAgent, cancellationToken: cancellationToken);
                    if (!wsContext.IsEmpty)
                    {
                        NetbotLog.Info("orchestrator.workspace.loaded", new Dictionary<string, object?>
                        {
                            ["correlationId"] = correlationId,
                            ["groupFolder"] = groupFolder,
                            ["fileCount"] = wsContext.Files.Count,
                            ["hasSoul"] = wsContext.HasSoulFile,
                            ["bootstrapConsumed"] = wsContext.BootstrapConsumed
                        });
                    }
                }

                // Load skill manifest (always — injected into preamble so agent knows all available skills).
                IReadOnlyList<SkillManifestEntry>? skillManifest = null;
                if (skillPromptAugmentor is not null)
                {
                    skillManifest = await skillPromptAugmentor.GetSkillManifestAsync(groupFolder, cancellationToken);
                }

                var capabilityProfile = runtimeCapabilityProfileResolver is null
                            ? RuntimeCapabilityProfileFactory.Build("unknown", new RuntimePermissionPolicy())
                    : await runtimeCapabilityProfileResolver.ResolveAsync(groupFolder, cancellationToken);

                // Build full system preamble: platform capabilities + skills manifest + workspace files.
                // Always injected — agent must know its capabilities even when workspace files are empty.
                var workspacePreamble = WorkspacePromptComposer.BuildWorkspacePreamble(wsContext, groupFolder, chatBatch.Key, capabilityProfile, skillManifest);

                var prompt = BuildPrompt(filtered);
                if (skillPromptAugmentor is not null)
                {
                    // Augmentor adds a best-match [AUTO_SKILL_HINT] on top of the full manifest.
                    var intentText = string.Join(Environment.NewLine, filtered.Select(message => message.Content ?? string.Empty));
                    prompt = await skillPromptAugmentor.AugmentPromptAsync(prompt, intentText, groupFolder, cancellationToken);
                }

                var artifactSnapshot = artifactPublisher.CaptureSnapshot(groupFolder);

                var turn = await RunTurnWithStreamingAsync(
                    chatBatch.Key,
                    new AgentRunRequest(
                        GroupFolder: groupFolder,
                        ChatJid: chatBatch.Key,
                        Prompt: prompt,
                        SessionId: sessionId,
                        IsScheduledTask: false,
                        CorrelationId: correlationId,
                        SystemPrompt: workspacePreamble),
                    cancellationToken);

                if (!turn.Succeeded)
                {
                    NetbotLog.Info("orchestrator.message.runtime_failed", new Dictionary<string, object?>
                    {
                        ["correlationId"] = correlationId,
                        ["groupFolder"] = groupFolder,
                        ["chatJid"] = chatBatch.Key,
                        ["error"] = turn.Error
                    });
                    return false;
                }

                if (!string.IsNullOrWhiteSpace(turn.NewSessionId))
                {
                    sessionId = turn.NewSessionId;
                    await store.SetSessionAsync(groupFolder, turn.NewSessionId!, cancellationToken);
                }

                if (!string.IsNullOrWhiteSpace(turn.Result))
                {
                    var outbound = FormatOutbound(turn.Result);
                    var artifactPublish = await artifactPublisher.PublishNewArtifactsAsync(
                        channel,
                        groupFolder,
                        chatBatch.Key,
                        artifactSnapshot,
                        outbound,
                        cancellationToken);

                    NetbotLog.Info("orchestrator.message.outbound", new Dictionary<string, object?>
                    {
                        ["correlationId"] = correlationId,
                        ["groupFolder"] = groupFolder,
                        ["chatJid"] = chatBatch.Key,
                        ["assetCount"] = artifactPublish.PublishedCount,
                        ["messageIds"] = filtered.Select(static message => message.Id).ToArray()
                    });

                    if (!artifactPublish.ConsumedCaption)
                    {
                        var outboundDedupeKey = CreateOutboundDedupeKey(groupFolder, chatBatch.Key, filtered, outbound);
                        await SendMessageAsync(chatBatch.Key, outbound, outboundDedupeKey, cancellationToken);
                    }

                    await store.StoreMessageAsync(new NewMessage(
                        Id: Guid.NewGuid().ToString("N"),
                        ChatJid: chatBatch.Key,
                        Sender: "netbot",
                        SenderName: "netbot",
                        Content: outbound,
                        Timestamp: DateTimeOffset.UtcNow,
                        IsFromMe: true,
                        IsBotMessage: true), cancellationToken);
                }

                NetbotLog.Info("orchestrator.message.end", new Dictionary<string, object?>
                {
                    ["correlationId"] = correlationId,
                    ["groupFolder"] = groupFolder,
                    ["chatJid"] = chatBatch.Key,
                    ["sessionUpdated"] = !string.IsNullOrWhiteSpace(turn.NewSessionId),
                    ["hasResponse"] = !string.IsNullOrWhiteSpace(turn.Result)
                });

                completedBatch = true;
            }
            finally
            {
                if (completedBatch)
                {
                    await store.ReleaseMessageBatchAsync(groupFolder, filtered, cancellationToken);
                }
            }
        }

        if (newestTimestamp is not null)
        {
            NetbotLog.Info("orchestrator.cursor.commit", new Dictionary<string, object?>
            {
                ["groupFolder"] = groupFolder,
                ["groupTimestampKey"] = groupTimestampKey,
                ["cursor"] = newestTimestamp.Value.ToString("O")
            });
            await store.SetRouterStateAsync(groupTimestampKey, newestTimestamp.Value.ToString("O"), cancellationToken);
            await store.SetRouterStateAsync(GlobalTimestampKey, newestTimestamp.Value.ToString("O"), cancellationToken);
        }

        return true;
    }

    private async Task<DateTimeOffset?> ReadTimestampStateAsync(string key, CancellationToken cancellationToken)
    {
        var value = await store.GetRouterStateAsync(key, cancellationToken);
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return DateTimeOffset.TryParse(value, out var parsed) ? parsed : null;
    }

    private static bool ShouldProcessMessage(NewMessage message, RegisteredGroup group)
    {
        if (!group.RequiresTrigger)
        {
            return true;
        }

        if (string.Equals(group.Folder, "main", StringComparison.Ordinal))
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(group.TriggerPattern))
        {
            return false;
        }

        return message.Content.Contains(group.TriggerPattern, StringComparison.OrdinalIgnoreCase);
    }

    private static string? ResolveTargetGroupFolder(
        NewMessage message,
        IReadOnlyDictionary<string, RegisteredGroup> groups,
        IReadOnlyList<RouteBinding> bindings)
    {
        foreach (var binding in bindings.Where(static item => item.Enabled).OrderBy(static item => item.Priority))
        {
            if (!BindingMatches(binding, message))
            {
                continue;
            }

            var target = groups.Values.FirstOrDefault(group => string.Equals(group.AgentId ?? group.Folder, binding.AgentId, StringComparison.Ordinal));
            if (target is not null)
            {
                return target.Folder;
            }
        }

        return groups.TryGetValue(message.ChatJid, out var group) ? group.Folder : null;
    }

    private static bool BindingMatches(RouteBinding binding, NewMessage message)
    {
        if (!string.IsNullOrWhiteSpace(binding.ChatJid)
            && !string.Equals(binding.ChatJid, message.ChatJid, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(binding.ChannelId)
            && !string.Equals(binding.ChannelId, message.Route?.ChannelId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!string.IsNullOrWhiteSpace(binding.InstanceId)
            && !string.Equals(binding.InstanceId, message.Route?.InstanceId, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return !string.IsNullOrWhiteSpace(binding.AgentId);
    }

    private static string BuildPrompt(IEnumerable<NewMessage> messages)
    {
        var lines = messages.Select(message =>
        {
            var senderName = string.IsNullOrWhiteSpace(message.SenderName)
                ? (string.IsNullOrWhiteSpace(message.Sender) ? "unknown" : message.Sender)
                : message.SenderName;

            var timestamp = message.Timestamp.ToString("O");
            var content = message.Content ?? string.Empty;

            return $"<message sender=\"{EscapeXml(senderName)}\" time=\"{timestamp}\">{EscapeXml(content)}</message>";
        });

        var messagesBlock = $"<messages>{Environment.NewLine}{string.Join(Environment.NewLine, lines)}{Environment.NewLine}</messages>";
        return messagesBlock;
    }

    private IDisposable? BeginOutboundRouteScope(string chatJid, IReadOnlyCollection<NewMessage> messages)
    {
        if (channel is not IRouteScopedChannel routeScopedChannel)
        {
            return null;
        }

        var runtimeKey = messages
            .Select(message => message.Route?.InstanceId)
            .FirstOrDefault(instanceId => !string.IsNullOrWhiteSpace(instanceId));

        return string.IsNullOrWhiteSpace(runtimeKey)
            ? null
            : routeScopedChannel.BeginOutboundRouteScope(chatJid, runtimeKey);
    }

    private static string FormatOutbound(string result)
    {
        return result.Trim();
    }

    private async Task SendMessageAsync(string chatJid, string text, string? dedupeKey, CancellationToken cancellationToken)
    {
        if (channel is IIdempotentOutboundChannel idempotentChannel)
        {
            await idempotentChannel.SendMessageAsync(chatJid, text, dedupeKey, cancellationToken);
            return;
        }

        await channel.SendMessageAsync(chatJid, text, cancellationToken);
    }

    private static string CreateOutboundDedupeKey(string groupFolder, string chatJid, IReadOnlyCollection<NewMessage> messages, string outbound)
    {
        var material = string.Join(
            "|",
            groupFolder,
            chatJid,
            string.Join(",", messages.OrderBy(static message => message.Timestamp).ThenBy(static message => message.Id, StringComparer.Ordinal).Select(static message => message.Id)),
            outbound.Trim());

        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(material));
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    private string FormatStreamingStatus(StreamStatusPhase phase)
    {
        return phase switch
        {
            StreamStatusPhase.Thinking => $"{botPrefix} is thinking...",
            StreamStatusPhase.Tooling => $"{botPrefix} is using tools...",
            StreamStatusPhase.Drafting => $"{botPrefix} is drafting a reply...",
            _ => $"{botPrefix} is working..."
        };
    }

    private static string EscapeXml(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        return value
            .Replace("&", "&amp;", StringComparison.Ordinal)
            .Replace("<", "&lt;", StringComparison.Ordinal)
            .Replace(">", "&gt;", StringComparison.Ordinal)
            .Replace("\"", "&quot;", StringComparison.Ordinal);
    }

    // ─── Streaming turn ────────────────────────────────────────────────────

    /// <summary>
    /// Runs an agent turn via <see cref="IAgentRuntime.StreamTurnAsync"/>.
    /// Sends a typing indicator before the turn and clears it on completion.
    /// A background heartbeat re-asserts typing every 5 s for platforms that
    /// auto-expire it (WhatsApp, Discord, etc.).
    /// </summary>
    private async Task<RuntimeTurnExecutionResult> RunTurnWithStreamingAsync(
        string chatJid,
        AgentRunRequest request,
        CancellationToken cancellationToken)
    {
        await TrySetTypingAsync(chatJid, true, cancellationToken);

        // Heartbeat: re-assert typing every 5 s while waiting for the model.
        using var lifecycleCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var heartbeatTask = RunTypingHeartbeatAsync(chatJid, lifecycleCts.Token);
        var statusReporter = streamingStatusOptions.Enabled
            ? new ChannelStreamingStatusReporter(channel, chatJid, streamingStatusOptions, FormatStreamingStatus)
            : null;
        var statusTask = statusReporter?.RunAsync(lifecycleCts.Token) ?? Task.CompletedTask;

        try
        {
            return await RuntimeTurnExecutor.ExecuteAsync(
                runtime,
                request,
                onEvent: statusReporter is null
                    ? null
                    : streamEvent => statusReporter.ObserveAsync(streamEvent),
                cancellationToken: cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            await lifecycleCts.CancelAsync();
            try { await heartbeatTask.ConfigureAwait(false); } catch (OperationCanceledException) { } catch (Exception) { }
            try { await statusTask.ConfigureAwait(false); } catch (OperationCanceledException) { } catch (Exception) { }
            await TrySetTypingAsync(chatJid, false, CancellationToken.None);
        }

    }

    private async Task RunTypingHeartbeatAsync(string chatJid, CancellationToken cancellationToken)
    {
        try
        {
            while (!cancellationToken.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(5), cancellationToken).ConfigureAwait(false);
                await TrySetTypingAsync(chatJid, true, CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) { }
    }

    /// <summary>Typing is best-effort; never let it block or fail a message turn.</summary>
    private async Task TrySetTypingAsync(string jid, bool isTyping, CancellationToken cancellationToken)
    {
        try
        {
            await channel.SetTypingAsync(jid, isTyping, cancellationToken);
        }
        catch (Exception ex)
        {
            NetbotLog.Info("orchestrator.typing.failed", new Dictionary<string, object?>
            {
                ["jid"] = jid,
                ["error"] = ex.Message
            });
        }
    }

    // ─── In-chat directives ────────────────────────────────────────────────

    /// <summary>
    /// Handles a single-message directive in-chat.
    /// Returns true if the directive was recognised and handled (caller should skip the runtime call).
    /// Supported: <c>/reset</c>, <c>/status</c>, <c>/models</c>, <c>:model</c>, and <c>:think</c>.
    /// </summary>
    private async Task<bool> TryHandleDirectiveAsync(
        string text,
        string chatJid,
        string groupFolder,
        RegisteredGroup registeredGroup,
        string? sessionId,
        string correlationId,
        CancellationToken cancellationToken)
    {
        var trimmed = text.Trim();
        if (trimmed.Equals("/reset", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("!reset", StringComparison.OrdinalIgnoreCase))
        {
            await store.DeleteSessionAsync(groupFolder, cancellationToken);
            await SendDirectiveReplyAsync(chatJid, "[Session reset. Starting fresh.]", cancellationToken);
            NetbotLog.Info("orchestrator.directive.reset", new Dictionary<string, object?>
            {
                ["correlationId"] = correlationId,
                ["groupFolder"] = groupFolder
            });
            return true;
        }

        if (trimmed.Equals("/status", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("!status", StringComparison.OrdinalIgnoreCase))
        {
            var runtimeSettings = ResolveRuntimeDirectiveSettings(registeredGroup);
            var sessionDisplay = string.IsNullOrWhiteSpace(sessionId) ? "none" : sessionId;
            var trigger = registeredGroup.RequiresTrigger
                ? registeredGroup.TriggerPattern
                : "(any)";
            var statusText = $"Group: {registeredGroup.Name} ({groupFolder})\nSession: {sessionDisplay}\nTrigger: {trigger}\nModel: {runtimeSettings.Model ?? "(default)"}\nThinking: {FormatReasoningDirectiveValue(runtimeSettings.ReasoningEffort)}";
            await SendDirectiveReplyAsync(chatJid, statusText, cancellationToken);
            NetbotLog.Info("orchestrator.directive.status", new Dictionary<string, object?>
            {
                ["correlationId"] = correlationId,
                ["groupFolder"] = groupFolder
            });
            return true;
        }

        if (trimmed.Equals("/models", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("!models", StringComparison.OrdinalIgnoreCase))
        {
            var runtimeSettings = ResolveRuntimeDirectiveSettings(registeredGroup);
            var allowedModels = GetAllowedModels();
            var modelsText = allowedModels.Count == 0
                ? "Allowed models: (not restricted)"
                : $"Allowed models: {string.Join(", ", allowedModels)}";
            await SendDirectiveReplyAsync(
                chatJid,
                $"Current model: {runtimeSettings.Model ?? "(default)"}\nThinking: {FormatReasoningDirectiveValue(runtimeSettings.ReasoningEffort)}\n{modelsText}",
                cancellationToken);
            NetbotLog.Info("orchestrator.directive.models", new Dictionary<string, object?>
            {
                ["correlationId"] = correlationId,
                ["groupFolder"] = groupFolder
            });
            return true;
        }

        if (TryParseDirectiveValue(trimmed, ":model", out var modelValue))
        {
            if (string.IsNullOrWhiteSpace(modelValue))
            {
                await SendDirectiveReplyAsync(chatJid, "Usage: :model <name|default>", cancellationToken);
                return true;
            }

            var normalizedModel = NormalizeModelDirectiveValue(modelValue);
            var allowedModels = GetAllowedModels();
            if (normalizedModel is not null
                && allowedModels.Count > 0
                && !allowedModels.Contains(normalizedModel, StringComparer.OrdinalIgnoreCase))
            {
                await SendDirectiveReplyAsync(
                    chatJid,
                    $"Model '{normalizedModel}' is not allowed here. Allowed models: {string.Join(", ", allowedModels)}",
                    cancellationToken);
                return true;
            }

            var updatedGroup = registeredGroup with
            {
                ContainerConfigJson = UpdateRuntimeDirectiveConfig(
                    registeredGroup.ContainerConfigJson,
                    model: normalizedModel,
                    updateModel: true)
            };
            await store.SetRegisteredGroupAsync(chatJid, updatedGroup, cancellationToken);
            await SendDirectiveReplyAsync(
                chatJid,
                $"Runtime model set to {normalizedModel ?? "(default)"}.",
                cancellationToken);
            NetbotLog.Info("orchestrator.directive.model", new Dictionary<string, object?>
            {
                ["correlationId"] = correlationId,
                ["groupFolder"] = groupFolder,
                ["model"] = normalizedModel ?? "(default)"
            });
            return true;
        }

        if (TryParseDirectiveValue(trimmed, ":think", out var thinkingValue))
        {
            if (string.IsNullOrWhiteSpace(thinkingValue))
            {
                await SendDirectiveReplyAsync(chatJid, "Usage: :think <low|medium|high|off>", cancellationToken);
                return true;
            }

            if (!TryNormalizeReasoningDirectiveValue(thinkingValue, out var normalizedThinking))
            {
                await SendDirectiveReplyAsync(chatJid, "Thinking must be one of: low, medium, high, off.", cancellationToken);
                return true;
            }

            var updatedGroup = registeredGroup with
            {
                ContainerConfigJson = UpdateRuntimeDirectiveConfig(
                    registeredGroup.ContainerConfigJson,
                    reasoningEffort: normalizedThinking,
                    updateReasoningEffort: true)
            };
            await store.SetRegisteredGroupAsync(chatJid, updatedGroup, cancellationToken);
            await SendDirectiveReplyAsync(
                chatJid,
                $"Thinking set to {FormatReasoningDirectiveValue(normalizedThinking)}.",
                cancellationToken);
            NetbotLog.Info("orchestrator.directive.think", new Dictionary<string, object?>
            {
                ["correlationId"] = correlationId,
                ["groupFolder"] = groupFolder,
                ["thinking"] = normalizedThinking ?? "off"
            });
            return true;
        }

        return false;
    }

    private async Task SendDirectiveReplyAsync(string chatJid, string text, CancellationToken cancellationToken)
    {
        var reply = FormatOutbound(text);
        await channel.SendMessageAsync(chatJid, reply, cancellationToken);
        await store.StoreMessageAsync(new NewMessage(
            Id: Guid.NewGuid().ToString("N"),
            ChatJid: chatJid,
            Sender: botPrefix,
            SenderName: botPrefix,
            Content: reply,
            Timestamp: DateTimeOffset.UtcNow,
            IsFromMe: true,
            IsBotMessage: true), cancellationToken);
    }

    private static RuntimeDirectiveSettings ResolveRuntimeDirectiveSettings(RegisteredGroup registeredGroup)
    {
        var root = ParseContainerConfigJson(registeredGroup.ContainerConfigJson);
        var runtime = root?["runtime"] as JsonObject;
        var configuredModel = runtime?["model"]?.GetValue<string>();
        var configuredReasoning = NormalizeReasoningDirectiveValue(runtime?["reasoningEffort"]?.GetValue<string>());

        return new RuntimeDirectiveSettings(
            Model: string.IsNullOrWhiteSpace(configuredModel)
                ? ResolveDefaultRuntimeModel()
                : configuredModel,
            ReasoningEffort: configuredReasoning ?? NormalizeReasoningDirectiveValue(
                Environment.GetEnvironmentVariable("NETBOT_RUNTIME_REASONING_EFFORT")
                ?? Environment.GetEnvironmentVariable("COPILOT_REASONING_EFFORT")));
    }

    private static string? UpdateRuntimeDirectiveConfig(
        string? existingJson,
        string? model = null,
        bool updateModel = false,
        string? reasoningEffort = null,
        bool updateReasoningEffort = false)
    {
        var root = ParseContainerConfigJson(existingJson) ?? new JsonObject();
        var runtime = root["runtime"] as JsonObject;
        if (updateModel || updateReasoningEffort)
        {
            runtime ??= new JsonObject();
            root["runtime"] = runtime;
        }

        if (updateModel)
        {
            if (string.IsNullOrWhiteSpace(model))
            {
                runtime?.Remove("model");
            }
            else
            {
                runtime!["model"] = model;
            }
        }

        if (updateReasoningEffort)
        {
            var normalized = NormalizeReasoningDirectiveValue(reasoningEffort);
            if (normalized is null)
            {
                runtime?.Remove("reasoningEffort");
            }
            else
            {
                runtime!["reasoningEffort"] = normalized;
            }
        }

        if (runtime is not null && runtime.Count == 0)
        {
            root.Remove("runtime");
        }

        return root.Count == 0 ? null : root.ToJsonString(ContainerConfigJsonOptions);
    }

    private static JsonObject? ParseContainerConfigJson(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return null;
        }

        try
        {
            return JsonNode.Parse(json) as JsonObject;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryParseDirectiveValue(string text, string directive, out string? value)
    {
        value = null;
        if (!text.StartsWith(directive, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (text.Length > directive.Length && !char.IsWhiteSpace(text[directive.Length]))
        {
            return false;
        }

        value = text.Length == directive.Length ? string.Empty : text[directive.Length..].Trim();
        return true;
    }

    private static IReadOnlyList<string> GetAllowedModels()
    {
        var configured = Environment.GetEnvironmentVariable("NETBOT_ALLOWED_MODELS");
        if (string.IsNullOrWhiteSpace(configured))
        {
            return Array.Empty<string>();
        }

        return configured
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(model => !string.IsNullOrWhiteSpace(model))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static string? ResolveDefaultRuntimeModel()
    {
        return Environment.GetEnvironmentVariable("COPILOT_MODEL")
            ?? Environment.GetEnvironmentVariable("OPENAI_MODEL")
            ?? Environment.GetEnvironmentVariable("AZURE_OPENAI_MODEL")
            ?? Environment.GetEnvironmentVariable("ANTHROPIC_MODEL");
    }

    private static string? NormalizeModelDirectiveValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim();
        return trimmed.Equals("default", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("auto", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("none", StringComparison.OrdinalIgnoreCase)
            || trimmed.Equals("off", StringComparison.OrdinalIgnoreCase)
            ? null
            : trimmed;
    }

    private static bool TryNormalizeReasoningDirectiveValue(string? value, out string? normalized)
    {
        normalized = NormalizeReasoningDirectiveValue(value);
        if (normalized is not null)
        {
            return true;
        }

        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        var trimmed = value.Trim().ToLowerInvariant();
        return trimmed is "off" or "none" or "default" or "auto";
    }

    private static string? NormalizeReasoningDirectiveValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var trimmed = value.Trim().ToLowerInvariant();
        return trimmed is "low" or "medium" or "high" ? trimmed : null;
    }

    private static string FormatReasoningDirectiveValue(string? value)
    {
        return NormalizeReasoningDirectiveValue(value) ?? "off";
    }

    private sealed record RuntimeDirectiveSettings(string? Model, string? ReasoningEffort);
}

public sealed record StreamingStatusOptions(
    bool Enabled,
    TimeSpan InitialDelay,
    TimeSpan MinInterval,
    int MaxMessages,
    TimeSpan CheckInterval)
{
    public static StreamingStatusOptions Disabled { get; } = new(
        Enabled: false,
        InitialDelay: TimeSpan.Zero,
        MinInterval: TimeSpan.Zero,
        MaxMessages: 0,
        CheckInterval: TimeSpan.Zero);

    public TimeSpan EffectiveInitialDelay => InitialDelay <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1200) : InitialDelay;

    public TimeSpan EffectiveMinInterval => MinInterval <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(1800) : MinInterval;

    public TimeSpan EffectiveCheckInterval => CheckInterval <= TimeSpan.Zero ? TimeSpan.FromMilliseconds(100) : CheckInterval;
}
