using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Threading;
using System.Text.Json;
using System.Text.Json.Serialization;
using netbot.Core.Channels;
using netbot.Core.Observability;
using netbot.Core.Storage;

namespace netbot.Infrastructure.Channels;

/// <summary>
/// Implements IChannel and IInboundMessageChannel over the IPC file bus.
/// Reads inbound message files from data/ipc/channels/{id}/inbound/ for all active
/// channel manifests and routes outbound send/typing calls to the correct channel's
/// outbound/ folder by matching the chatJid against ownsJidPatterns.
/// </summary>
public sealed class ChannelIpcBridge : IIdempotentOutboundChannel, IInboundMessageChannel, IProgressAwareChannel, ILiveActivityAwareChannel, IAssetAwareChannel, IRouteScopedChannel
{
    private const string AssetDispatchMarkerDirectory = ".pending";
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string rootPath;
    private readonly IChannelServiceManager serviceManager;
    private readonly INetbotStore store;

    // Tracks chatJid → channelId for outbound routing disambiguation
    // (used when multiple channels have overlapping ownsJidPatterns)
    private readonly ConcurrentDictionary<string, string> jidToChannelId = new(StringComparer.OrdinalIgnoreCase);
    private readonly AsyncLocal<IReadOnlyDictionary<string, string>?> scopedOutboundRoutes = new();

    public ChannelIpcBridge(string rootPath, IChannelServiceManager serviceManager, INetbotStore store)
    {
        this.rootPath = rootPath;
        this.serviceManager = serviceManager;
        this.store = store;
    }

    // ─── IChannel ──────────────────────────────────────────────────────────

    public string Name => "channel-ipc-bridge";

    public bool IsConnected => serviceManager.GetStatuses().Any(s =>
        s.State == ChannelServiceState.Running || s.State == ChannelServiceState.Starting);

    public Task ConnectAsync(CancellationToken cancellationToken = default)
        => serviceManager.StartAllAsync(cancellationToken);

    public Task DisconnectAsync(CancellationToken cancellationToken = default)
        => serviceManager.StopAllAsync(cancellationToken);

    public IDisposable BeginOutboundRouteScope(string jid, string runtimeKey)
    {
        if (string.IsNullOrWhiteSpace(jid) || string.IsNullOrWhiteSpace(runtimeKey))
        {
            return NoopDisposable.Instance;
        }

        var previous = scopedOutboundRoutes.Value;
        var next = previous is null
            ? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            : new Dictionary<string, string>(previous, StringComparer.OrdinalIgnoreCase);
        next[jid] = runtimeKey;
        scopedOutboundRoutes.Value = next;
        return new ScopedOutboundRoute(() => scopedOutboundRoutes.Value = previous);
    }

    public bool OwnsJid(string jid)
    {
        // First check the in-memory routing cache (exact previously seen jid)
        if (jidToChannelId.ContainsKey(jid))
        {
            return true;
        }

        // Fall back to pattern matching across all manifests
        return serviceManager.Manifests.Any(m =>
            m.OwnsJidPatterns.Any(p => jid.EndsWith(p, StringComparison.OrdinalIgnoreCase)));
    }

    public async Task SendMessageAsync(string jid, string text, CancellationToken cancellationToken = default)
        => await SendMessageAsync(jid, text, dedupeKey: null, cancellationToken);

    public async Task SendMessageAsync(string jid, string text, string? dedupeKey, CancellationToken cancellationToken = default)
    {
        var runtime = ResolveRuntimeForJid(jid);
        if (runtime is null)
        {
            NetbotLog.Info("channel.ipc.send.no_channel", new Dictionary<string, object?> { ["jid"] = jid });
            return;
        }

        if (UsesProtocolV2(runtime.Manifest))
        {
            var outbound = ChannelV2Envelope.MessageCreate(runtime.Manifest.Id, jid, text, dedupeKey, runtime.RuntimeKey);
            await WriteOutboundFileAsync(runtime.RuntimeKey, outbound, cancellationToken);
        }
        else
        {
            var outbound = ChannelOutboundMessage.Send(jid, text, dedupeKey);
            await WriteOutboundFileAsync(runtime.RuntimeKey, outbound, cancellationToken);
        }

        NetbotLog.Info("channel.ipc.send", new Dictionary<string, object?>
        {
            ["channelId"] = runtime.RuntimeKey,
            ["jid"] = jid,
            ["dedupeKey"] = dedupeKey
        });
    }

    public async Task SetTypingAsync(string jid, bool isTyping, CancellationToken cancellationToken = default)
    {
        var runtime = ResolveRuntimeForJid(jid);
        if (runtime is null)
        {
            return;
        }

        if (UsesProtocolV2(runtime.Manifest))
        {
            await WriteOutboundFileAsync(runtime.RuntimeKey, ChannelV2Envelope.TypingSet(runtime.Manifest.Id, jid, isTyping, runtime.RuntimeKey), cancellationToken);
            return;
        }

        var outbound = ChannelOutboundMessage.Typing(jid, isTyping);
        await WriteOutboundFileAsync(runtime.RuntimeKey, outbound, cancellationToken);
    }

    public async Task SendReactionAsync(string jid, string targetMessageId, string emoji, CancellationToken cancellationToken = default)
    {
        var runtime = ResolveRuntimeForJid(jid);
        if (runtime is null)
        {
            return;
        }

        if (UsesProtocolV2(runtime.Manifest))
        {
            await WriteOutboundFileAsync(runtime.RuntimeKey, ChannelV2Envelope.MessageReact(runtime.Manifest.Id, jid, targetMessageId, emoji, runtime.RuntimeKey), cancellationToken);
            return;
        }

        var outbound = ChannelOutboundMessage.Reaction(jid, targetMessageId, emoji);
        await WriteOutboundFileAsync(runtime.RuntimeKey, outbound, cancellationToken);
    }

    public async Task SendProgressAsync(
        string jid,
        string progressKey,
        string? text,
        bool isCompleted,
        CancellationToken cancellationToken = default)
    {
        var runtime = ResolveRuntimeForJid(jid);
        if (runtime is null)
        {
            return;
        }

        if (UsesProtocolV2(runtime.Manifest))
        {
            var live = new ChannelLiveActivity(
                LiveId: progressKey,
                Surface: "progress",
                Mode: SupportsCapability(runtime.Manifest, ChannelCapability.OutboundLiveReplace) ? "replace" : "append",
                State: isCompleted ? "completed" : "running",
                Text: text,
                IconHint: isCompleted ? "success" : "thinking",
                Progress: null,
                FallbackText: text);
            await WriteOutboundFileAsync(runtime.RuntimeKey, ChannelV2Envelope.LiveUpdate(runtime.Manifest.Id, jid, live, runtime.RuntimeKey), cancellationToken);
            return;
        }

        var outbound = ChannelOutboundMessage.Progress(jid, progressKey, text, isCompleted);
        await WriteOutboundFileAsync(runtime.RuntimeKey, outbound, cancellationToken);
    }

    public async Task PublishLiveAsync(string jid, ChannelLiveActivity live, CancellationToken cancellationToken = default)
    {
        var runtime = ResolveRuntimeForJid(jid);
        if (runtime is null)
        {
            return;
        }

        if (UsesProtocolV2(runtime.Manifest))
        {
            await WriteOutboundFileAsync(runtime.RuntimeKey, ChannelV2Envelope.LiveUpdate(runtime.Manifest.Id, jid, live, runtime.RuntimeKey), cancellationToken);
            return;
        }

        await SendProgressAsync(
            jid,
            live.LiveId,
            live.Text ?? live.FallbackText,
            string.Equals(live.State, "completed", StringComparison.OrdinalIgnoreCase),
            cancellationToken);
    }

    public async Task PublishAssetAsync(
        string jid,
        ChannelOutboundAsset asset,
        string? caption,
        ChannelFallbackPolicy fallback,
        CancellationToken cancellationToken = default)
    {
        var runtime = ResolveRuntimeForJid(jid);
        if (runtime is null)
        {
            return;
        }

        if (!UsesProtocolV2(runtime.Manifest))
        {
            var fallbackText = BuildAssetFallbackText(asset, caption, fallback);
            if (!string.IsNullOrWhiteSpace(fallbackText))
            {
                await SendMessageAsync(jid, fallbackText, dedupeKey: null, cancellationToken);
            }

            return;
        }

        var descriptor = await StageOutboundAssetAsync(runtime.RuntimeKey, asset, cancellationToken);
        var envelope = ChannelV2Envelope.AssetPublish(runtime.Manifest.Id, jid, descriptor, caption, fallback, runtime.RuntimeKey);
        await WriteAssetDispatchMarkerAsync(runtime.RuntimeKey, envelope.Id, descriptor.AssetId, cancellationToken);
        await WriteOutboundFileAsync(
            runtime.RuntimeKey,
            envelope,
            cancellationToken);

        await CleanupExpiredOutboundAssetsAsync(cancellationToken);
    }

    // ─── IInboundMessageChannel ────────────────────────────────────────────

    public async Task<IReadOnlyList<NewMessage>> PullMessagesAsync(DateTimeOffset? since, CancellationToken cancellationToken = default)
    {
        var results = new List<NewMessage>();

        await ProcessReceiptsAsync(cancellationToken);
        await CleanupExpiredOutboundAssetsAsync(cancellationToken);

        // Load registered groups once per pull to evaluate allowFrom lists
        var registeredGroups = await store.GetAllRegisteredGroupsAsync(cancellationToken);

        foreach (var runtime in EnumerateRuntimeInstances())
        {
            var inboundDir = GetInboundDir(runtime.RuntimeKey);
            if (!Directory.Exists(inboundDir))
            {
                continue;
            }

            // Process files in timestamp order (file names are {ts}-{uuid}.json)
            foreach (var filePath in Directory.EnumerateFiles(inboundDir, "*.json").OrderBy(f => f))
            {
                cancellationToken.ThrowIfCancellationRequested();
                try
                {
                    var json = await File.ReadAllTextAsync(filePath, cancellationToken);
                    using var document = JsonDocument.Parse(json);
                    var protocol = document.RootElement.TryGetProperty("protocol", out var protocolElement)
                        ? protocolElement.GetString()
                        : null;

                    ParsedInboundMessage? parsed = protocol switch
                    {
                        "1" => ParseV1Inbound(document, runtime.Manifest.Id),
                        "2" => ParseV2Inbound(document, runtime.Manifest.Id),
                        _ => null
                    };

                    if (parsed is null)
                    {
                        Quarantine(filePath, runtime.RuntimeKey, $"unknown_protocol_{protocol ?? "missing"}");
                        continue;
                    }

                    var effectiveChannelId = parsed.InstanceId ?? parsed.ChannelId ?? runtime.Manifest.Id;
                    jidToChannelId[parsed.ChatJid] = effectiveChannelId;

                    // Enforce per-group allowFrom allowlist (if configured)
                    if (registeredGroups.TryGetValue(parsed.ChatJid, out var registeredGroup)
                        && registeredGroup.AllowFrom is { } allowFrom)
                    {
                        var sender = parsed.Sender ?? string.Empty;
                        var permitted = allowFrom.Count == 0
                            ? false  // empty list = block all
                            : allowFrom.Contains("*", StringComparer.OrdinalIgnoreCase)
                              || allowFrom.Contains(sender, StringComparer.OrdinalIgnoreCase);

                        if (!permitted)
                        {
                            File.Delete(filePath);
                            NetbotLog.Info("channel.ipc.inbound.blocked", new Dictionary<string, object?>
                            {
                                ["channelId"] = runtime.RuntimeKey,
                                ["messageId"] = parsed.Id,
                                ["chatJid"] = parsed.ChatJid,
                                ["sender"] = sender
                            });
                            continue;
                        }
                    }

                    var inboundSender = string.IsNullOrWhiteSpace(parsed.Sender) ? "unknown" : parsed.Sender;
                    var inboundSenderName = string.IsNullOrWhiteSpace(parsed.SenderName) ? inboundSender : parsed.SenderName;

                    results.Add(new NewMessage(
                        Id: parsed.Id,
                        ChatJid: parsed.ChatJid,
                        Sender: inboundSender,
                        SenderName: inboundSenderName,
                        Content: parsed.Body ?? string.Empty,
                        Timestamp: parsed.Timestamp,
                        IsFromMe: false,
                        IsBotMessage: false,
                        Route: new MessageRouteMetadata(
                            ChannelId: parsed.ChannelId,
                            InstanceId: effectiveChannelId,
                            ExternalChatId: parsed.ChatJid,
                            ExternalThreadId: null,
                            EndpointId: ChannelRuntimeInstanceId.Parse(effectiveChannelId).EndpointId)));

                    File.Delete(filePath);

                    NetbotLog.Info("channel.ipc.inbound", new Dictionary<string, object?>
                    {
                        ["channelId"] = runtime.RuntimeKey,
                        ["messageId"] = parsed.Id,
                        ["chatJid"] = parsed.ChatJid
                    });
                }
                catch (Exception ex)
                {
                    NetbotLog.Info("channel.ipc.inbound.error", new Dictionary<string, object?>
                    {
                        ["channelId"] = runtime.RuntimeKey,
                        ["file"] = Path.GetFileName(filePath),
                        ["error"] = ex.Message
                    });
                    Quarantine(filePath, runtime.RuntimeKey, "read_error");
                }
            }
        }

        return results;
    }

    // ─── Helpers ───────────────────────────────────────────────────────────

    private string? ResolveRuntimeKeyForJid(string jid)
    {
        if (scopedOutboundRoutes.Value is { } scopedRoutes
            && scopedRoutes.TryGetValue(jid, out var scopedRuntimeKey)
            && !string.IsNullOrWhiteSpace(scopedRuntimeKey))
        {
            return scopedRuntimeKey;
        }

        if (jidToChannelId.TryGetValue(jid, out var knownChannelId))
        {
            return knownChannelId;
        }

        var match = serviceManager.Manifests.FirstOrDefault(m =>
            m.OwnsJidPatterns.Any(p => jid.EndsWith(p, StringComparison.OrdinalIgnoreCase)));

        return match?.Id;
    }

    private RuntimeDispatchTarget? ResolveRuntimeForJid(string jid)
    {
        var runtimeKey = ResolveRuntimeKeyForJid(jid);
        if (runtimeKey is null)
        {
            return null;
        }

        var parsed = ChannelRuntimeInstanceId.Parse(runtimeKey);
        var manifest = serviceManager.Manifests.FirstOrDefault(m => string.Equals(m.Id, parsed.ChannelId, StringComparison.OrdinalIgnoreCase));
        return manifest is null ? null : new RuntimeDispatchTarget(runtimeKey, manifest);
    }

    private static bool SupportsCapability(ChannelManifest manifest, string capability)
        => manifest.Capabilities.Contains(capability, StringComparer.OrdinalIgnoreCase);

    private static bool UsesProtocolV2(ChannelManifest manifest)
        => string.Equals(manifest.IpcProtocolVersion, "2", StringComparison.Ordinal);

    private async Task<ChannelAssetDescriptor> StageOutboundAssetAsync(string channelId, ChannelOutboundAsset asset, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(asset.SourcePath) || !File.Exists(asset.SourcePath))
        {
            throw new FileNotFoundException($"Asset source file not found: {asset.SourcePath}", asset.SourcePath);
        }

        var assetId = $"asset-out-{Guid.NewGuid():N}";
        var assetRoot = Path.Combine(GetOutboundAssetDir(channelId), assetId);
        Directory.CreateDirectory(assetRoot);

        var destinationPath = Path.Combine(assetRoot, "original.bin");
        await using (var source = File.OpenRead(asset.SourcePath))
        await using (var destination = File.Create(destinationPath))
        {
            await source.CopyToAsync(destination, cancellationToken);
        }

        var fileInfo = new FileInfo(destinationPath);
        string? sha256;
        await using (var stream = File.OpenRead(destinationPath))
        {
            var hash = await SHA256.HashDataAsync(stream, cancellationToken);
            sha256 = Convert.ToHexString(hash).ToLowerInvariant();
        }

        return new ChannelAssetDescriptor(
            AssetId: assetId,
            Kind: asset.Kind,
            Name: asset.FileName ?? Path.GetFileName(asset.SourcePath),
            ContentType: asset.ContentType,
            SizeBytes: fileInfo.Length,
            StagedPath: $"assets/outbound/{assetId}/original.bin",
            PreviewText: asset.PreviewText,
            Sha256: sha256);
    }

    private async Task WriteAssetDispatchMarkerAsync(string channelId, string actionId, string assetId, CancellationToken cancellationToken)
    {
        var markerDir = GetOutboundAssetPendingDir(channelId);
        Directory.CreateDirectory(markerDir);

        var marker = new OutboundAssetDispatchMarker(actionId, assetId, DateTimeOffset.UtcNow);
        var markerPath = Path.Combine(markerDir, $"{actionId}.json");
        var tempPath = markerPath + ".tmp";
        var json = JsonSerializer.Serialize(marker, JsonOptions);

        await File.WriteAllTextAsync(tempPath, json, cancellationToken);
        File.Move(tempPath, markerPath, overwrite: true);
    }

    private static string? BuildAssetFallbackText(ChannelOutboundAsset asset, string? caption, ChannelFallbackPolicy fallback)
    {
        if (!fallback.AllowTextOnly)
        {
            return caption;
        }

        var template = fallback.TextTemplate;
        if (string.IsNullOrWhiteSpace(template))
        {
            return caption;
        }

        return template.Replace("{name}", asset.FileName ?? Path.GetFileName(asset.SourcePath), StringComparison.Ordinal);
    }

    private async Task WriteOutboundFileAsync(string channelId, object message, CancellationToken cancellationToken)
    {
        var outboundDir = GetOutboundDir(channelId);
        Directory.CreateDirectory(outboundDir);

        var fileName = $"{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}.json";
        var filePath = Path.Combine(outboundDir, fileName);
        var tempPath = filePath + ".tmp";

        var json = JsonSerializer.Serialize(message, JsonOptions);
        await File.WriteAllTextAsync(tempPath, json, cancellationToken);
        File.Move(tempPath, filePath, overwrite: false);
    }

    private async Task ProcessReceiptsAsync(CancellationToken cancellationToken)
    {
        foreach (var runtime in EnumerateRuntimeInstances().Where(item => UsesProtocolV2(item.Manifest)))
        {
            var receiptsDir = GetReceiptsDir(runtime.RuntimeKey);
            if (!Directory.Exists(receiptsDir))
            {
                continue;
            }

            foreach (var filePath in Directory.EnumerateFiles(receiptsDir, "*.json").OrderBy(f => f))
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    var json = await File.ReadAllTextAsync(filePath, cancellationToken);
                    var receipt = JsonSerializer.Deserialize<ChannelDeliveryReceipt>(json, JsonOptions);
                    if (receipt is null || !string.Equals(receipt.Protocol, "2", StringComparison.Ordinal))
                    {
                        Quarantine(filePath, runtime.RuntimeKey, "invalid_receipt", "receipts");
                        continue;
                    }

                    jidToChannelId[receipt.ChatJid] = receipt.InstanceId ?? receipt.ChannelId;

                    NetbotLog.Info("channel.ipc.receipt", new Dictionary<string, object?>
                    {
                        ["channelId"] = receipt.ChannelId,
                        ["actionId"] = receipt.ActionId,
                        ["result"] = receipt.Result,
                        ["chatJid"] = receipt.ChatJid,
                        ["channelMessageId"] = receipt.ChannelMessageId,
                        ["fallbackMode"] = receipt.FallbackMode
                    });

                    await CleanupDeliveredOutboundAssetAsync(runtime.RuntimeKey, receipt.ActionId, cancellationToken);

                    File.Delete(filePath);
                }
                catch (Exception ex)
                {
                    NetbotLog.Info("channel.ipc.receipt.error", new Dictionary<string, object?>
                    {
                        ["channelId"] = runtime.RuntimeKey,
                        ["file"] = Path.GetFileName(filePath),
                        ["error"] = ex.Message
                    });
                    Quarantine(filePath, runtime.RuntimeKey, "receipt_error", "receipts");
                }
            }
        }
    }

    private async Task CleanupDeliveredOutboundAssetAsync(string channelId, string actionId, CancellationToken cancellationToken)
    {
        var markerPath = Path.Combine(GetOutboundAssetPendingDir(channelId), $"{actionId}.json");
        if (!File.Exists(markerPath))
        {
            return;
        }

        try
        {
            var json = await File.ReadAllTextAsync(markerPath, cancellationToken);
            var marker = JsonSerializer.Deserialize<OutboundAssetDispatchMarker>(json, JsonOptions);
            if (marker is not null)
            {
                DeleteStagedOutboundAsset(channelId, marker.AssetId);
            }

            File.Delete(markerPath);
        }
        catch
        {
            try { File.Delete(markerPath); } catch { }
        }
    }

    private async Task CleanupExpiredOutboundAssetsAsync(CancellationToken cancellationToken)
    {
        var retention = ResolveAssetRetention();
        var cutoff = DateTimeOffset.UtcNow - retention;

        foreach (var runtime in EnumerateRuntimeInstances().Where(item => UsesProtocolV2(item.Manifest)))
        {
            cancellationToken.ThrowIfCancellationRequested();

            var pendingDir = GetOutboundAssetPendingDir(runtime.RuntimeKey);
            if (!Directory.Exists(pendingDir))
            {
                continue;
            }

            foreach (var markerPath in Directory.EnumerateFiles(pendingDir, "*.json"))
            {
                cancellationToken.ThrowIfCancellationRequested();

                try
                {
                    var info = new FileInfo(markerPath);
                    if (info.LastWriteTimeUtc > cutoff.UtcDateTime)
                    {
                        continue;
                    }

                    var json = await File.ReadAllTextAsync(markerPath, cancellationToken);
                    var marker = JsonSerializer.Deserialize<OutboundAssetDispatchMarker>(json, JsonOptions);
                    if (marker is not null)
                    {
                        DeleteStagedOutboundAsset(runtime.RuntimeKey, marker.AssetId);
                    }

                    File.Delete(markerPath);
                }
                catch (Exception ex)
                {
                    NetbotLog.Info("channel.ipc.asset.cleanup.failed", new Dictionary<string, object?>
                    {
                        ["channelId"] = runtime.RuntimeKey,
                        ["file"] = Path.GetFileName(markerPath),
                        ["error"] = ex.Message
                    });
                }
            }
        }
    }

    private void DeleteStagedOutboundAsset(string channelId, string assetId)
    {
        var assetPath = Path.Combine(GetOutboundAssetDir(channelId), assetId);
        if (Directory.Exists(assetPath))
        {
            Directory.Delete(assetPath, recursive: true);
        }
    }

    private static TimeSpan ResolveAssetRetention()
    {
        var configuredMinutes = Environment.GetEnvironmentVariable("NETBOT_CHANNEL_ASSET_RETENTION_MINUTES");
        return int.TryParse(configuredMinutes, out var minutes) && minutes > 0
            ? TimeSpan.FromMinutes(minutes)
            : TimeSpan.FromHours(1);
    }

    private static ParsedInboundMessage? ParseV1Inbound(JsonDocument document, string fallbackChannelId)
    {
        var message = document.Deserialize<ChannelInboundMessage>(JsonOptions);
        if (message is null || !string.Equals(message.Type, "message", StringComparison.Ordinal))
        {
            return null;
        }

        return new ParsedInboundMessage(
            message.Id,
            message.ChannelId ?? fallbackChannelId,
            message.InstanceId,
            message.ChatJid,
            message.Sender,
            message.SenderName,
            message.Body,
            message.Timestamp);
    }

    private static ParsedInboundMessage? ParseV2Inbound(JsonDocument document, string fallbackChannelId)
    {
        var message = document.Deserialize<ChannelV2InboundMessage>(JsonOptions);
        if (message is null || !string.Equals(message.Kind, "message", StringComparison.Ordinal) || !string.Equals(message.Type, "message.create", StringComparison.Ordinal))
        {
            return null;
        }

        var body = message.Body?.Text;
        if (string.IsNullOrWhiteSpace(body) && message.Assets.Count > 0)
        {
            body = message.Assets[0].PreviewText ?? message.Assets[0].Name;
        }

        return new ParsedInboundMessage(
            message.Id,
            message.ChannelId ?? fallbackChannelId,
            message.InstanceId,
            message.ChatJid,
            message.Sender,
            message.SenderName,
            body,
            message.Timestamp);
    }

    private void Quarantine(string filePath, string channelId, string reason, string queueName = "inbound")
    {
        try
        {
            var queueDir = queueName switch
            {
                "receipts" => GetReceiptsDir(channelId),
                _ => GetInboundDir(channelId)
            };
            var quarantineDir = Path.Combine(queueDir, ".quarantine");
            Directory.CreateDirectory(quarantineDir);
            var dest = Path.Combine(quarantineDir, $"{Path.GetFileNameWithoutExtension(filePath)}.{reason}.json");
            File.Move(filePath, dest, overwrite: true);
        }
        catch
        {
            // Last resort: just delete to avoid infinite processing
            try { File.Delete(filePath); } catch { /* ignore */ }
        }
    }

    private string GetInboundDir(string channelId)
        => Path.Combine(rootPath, "data", "ipc", "channels", channelId, "inbound");

    private string GetOutboundDir(string channelId)
        => Path.Combine(rootPath, "data", "ipc", "channels", channelId, "outbound");

    private string GetReceiptsDir(string channelId)
        => Path.Combine(rootPath, "data", "ipc", "channels", channelId, "receipts");

    private string GetOutboundAssetDir(string channelId)
        => Path.Combine(rootPath, "data", "ipc", "channels", channelId, "assets", "outbound");

    private string GetOutboundAssetPendingDir(string channelId)
        => Path.Combine(GetOutboundAssetDir(channelId), AssetDispatchMarkerDirectory);

    private sealed record ParsedInboundMessage(
        string Id,
        string ChannelId,
        string? InstanceId,
        string ChatJid,
        string Sender,
        string SenderName,
        string? Body,
        DateTimeOffset Timestamp);

    private sealed class ScopedOutboundRoute(Action onDispose) : IDisposable
    {
        private Action? onDispose = onDispose;

        public void Dispose()
        {
            Interlocked.Exchange(ref onDispose, null)?.Invoke();
        }
    }

    private sealed class NoopDisposable : IDisposable
    {
        public static readonly NoopDisposable Instance = new();

        public void Dispose()
        {
        }
    }

    private IEnumerable<RuntimeDispatchTarget> EnumerateRuntimeInstances()
    {
        var channelsRoot = Path.Combine(rootPath, "data", "ipc", "channels");
        if (!Directory.Exists(channelsRoot))
        {
            yield break;
        }

        foreach (var directory in Directory.EnumerateDirectories(channelsRoot).OrderBy(static path => path, StringComparer.OrdinalIgnoreCase))
        {
            var runtimeKey = Path.GetFileName(directory);
            if (string.IsNullOrWhiteSpace(runtimeKey))
            {
                continue;
            }

            var parsed = ChannelRuntimeInstanceId.Parse(runtimeKey);
            var manifest = serviceManager.Manifests.FirstOrDefault(item => string.Equals(item.Id, parsed.ChannelId, StringComparison.OrdinalIgnoreCase));
            if (manifest is null)
            {
                continue;
            }

            yield return new RuntimeDispatchTarget(runtimeKey, manifest);
        }
    }

    private sealed record RuntimeDispatchTarget(string RuntimeKey, ChannelManifest Manifest);

    private sealed record OutboundAssetDispatchMarker(string ActionId, string AssetId, DateTimeOffset CreatedAt);
}
