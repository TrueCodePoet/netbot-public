using System.Collections.Concurrent;
using System.Diagnostics;
using System.Text.Json;
using System.Text.Json.Serialization;
using netbot.Core.Channels;
using netbot.Core.Observability;
using netbot.Infrastructure.ControlPlane;
using netbot.Infrastructure.Storage;

namespace netbot.Infrastructure.Channels;

/// <summary>
/// Starts and monitors channel skill containers as long-running detached services.
/// Uses docker/podman run -d with well-known container names (netbot-channel-{id}).
/// Checks env var availability to decide which channels are enabled.
/// </summary>
public sealed class ChannelServiceManager : IChannelServiceManager
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private readonly string rootPath;
    private readonly ConcurrentDictionary<string, ChannelRuntimeEntry> entries = new(StringComparer.OrdinalIgnoreCase);
    private IReadOnlyList<ChannelManifest> manifests = [];
    private readonly string containerExecutable;
    private readonly ILocalSecureSecretStore secretStore;

    public ChannelServiceManager(string rootPath, string? containerExecutable = null)
    {
        this.rootPath = rootPath;
        this.containerExecutable = containerExecutable ?? ResolveContainerExecutable();
        secretStore = new LocalSecureSecretStore(rootPath);
    }

    // ─── IChannelServiceManager ────────────────────────────────────────────

    public IReadOnlyList<ChannelManifest> Manifests => manifests;

    public async Task StartAllAsync(CancellationToken cancellationToken = default)
    {
        manifests = await ChannelManifestLoader.LoadAsync(rootPath);

        NetbotLog.Info("channels.start_all", new Dictionary<string, object?>
        {
            ["manifestCount"] = manifests.Count
        });

        foreach (var manifest in manifests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var instances = await ResolveInstancesAsync(manifest, cancellationToken);
            foreach (var instance in instances)
            {
                EnsureIpcDirectories(instance.RuntimeKey);
                await StartChannelAsync(manifest, instance, cancellationToken);
            }
        }
    }

    public async Task MonitorAsync(CancellationToken cancellationToken = default)
    {
        foreach (var manifest in manifests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var instances = await ResolveInstancesAsync(manifest, cancellationToken);
            foreach (var instance in instances)
            {
                if (!entries.TryGetValue(instance.RuntimeKey, out var entry))
                {
                    continue;
                }

                if (entry.State is ChannelServiceState.Disabled or ChannelServiceState.Stopped)
                {
                    continue;
                }

                var containerName = GetContainerName(instance.RuntimeKey);
                var isRunning = await IsContainerRunningAsync(containerName, cancellationToken);

                if (isRunning)
                {
                    if (entry.State != ChannelServiceState.Running)
                    {
                        SetState(instance.RuntimeKey, manifest.Id, instance.DisplayName, ChannelServiceState.Running, null, instance.EndpointId, instance.AccountId);
                    }

                    continue;
                }

                if (string.Equals(manifest.RestartPolicy, "never", StringComparison.OrdinalIgnoreCase))
                {
                    SetState(instance.RuntimeKey, manifest.Id, instance.DisplayName, ChannelServiceState.Stopped, "exited (restart policy: never)", instance.EndpointId, instance.AccountId);
                    continue;
                }

                if (entry.RestartCount >= manifest.MaxRestarts)
                {
                    SetState(instance.RuntimeKey, manifest.Id, instance.DisplayName, ChannelServiceState.Failed, $"max restarts ({manifest.MaxRestarts}) exceeded", instance.EndpointId, instance.AccountId);
                    continue;
                }

                SetState(instance.RuntimeKey, manifest.Id, instance.DisplayName, ChannelServiceState.Restarting, null, instance.EndpointId, instance.AccountId);
                IncrementRestartCount(instance.RuntimeKey, manifest.Id, instance.DisplayName, instance.EndpointId, instance.AccountId);
                await StartChannelAsync(manifest, instance, cancellationToken);
            }
        }
    }

    public async Task StopAllAsync(CancellationToken cancellationToken = default)
    {
        foreach (var entry in entries)
        {
            if (entry.Value.State is ChannelServiceState.Running or ChannelServiceState.Starting or ChannelServiceState.Restarting)
            {
                await StopChannelAsync(entry.Key, cancellationToken);
            }
        }
    }

    public IReadOnlyList<ChannelServiceStatus> GetStatuses()
    {
        return entries
            .OrderBy(static pair => pair.Key, StringComparer.OrdinalIgnoreCase)
            .Select(pair => new ChannelServiceStatus(
                ChannelId: pair.Key,
                ChannelName: pair.Value.ChannelName,
                State: pair.Value.State,
                RestartCount: pair.Value.RestartCount,
                LastError: pair.Value.LastError,
                Detail: null,
                EndpointId: pair.Value.EndpointId,
                AccountId: pair.Value.AccountId,
                BaseChannelId: pair.Value.BaseChannelId))
            .ToArray();
    }

    public async Task<ChannelStatusReport?> ReadChannelStatusReportAsync(string channelId, CancellationToken cancellationToken = default)
    {
        var statusPath = Path.Combine(rootPath, "data", "ipc", "channels", channelId, "status", "current.json");
        if (!File.Exists(statusPath))
        {
            return null;
        }

        try
        {
            var json = await File.ReadAllTextAsync(statusPath, cancellationToken);
            return JsonSerializer.Deserialize<ChannelStatusReport>(json, JsonOptions);
        }
        catch
        {
            return null;
        }
    }

    public async Task RefreshStatusesAsync(CancellationToken cancellationToken = default)
    {
        manifests = await ChannelManifestLoader.LoadAsync(rootPath);

        foreach (var manifest in manifests)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var instances = await ResolveInstancesAsync(manifest, cancellationToken);
            foreach (var instance in instances)
            {
                var containerName = GetContainerName(instance.RuntimeKey);
                var isRunning = await IsContainerRunningAsync(containerName, cancellationToken);

                if (isRunning)
                {
                    if (!entries.TryGetValue(instance.RuntimeKey, out var existing) || existing.State != ChannelServiceState.Running)
                    {
                        SetState(instance.RuntimeKey, manifest.Id, instance.DisplayName, ChannelServiceState.Running, null, instance.EndpointId, instance.AccountId);
                    }

                    continue;
                }

                var missingVars = await GetMissingRequiredEnvVarsAsync(manifest, instance, cancellationToken);
                if (missingVars.Length > 0)
                {
                    var detail = $"missing env vars: {string.Join(", ", missingVars)}";
                    SetState(instance.RuntimeKey, manifest.Id, instance.DisplayName, ChannelServiceState.Disabled, detail, instance.EndpointId, instance.AccountId);
                    continue;
                }

                if (!entries.TryGetValue(instance.RuntimeKey, out var existingEntry) ||
                    existingEntry.State is ChannelServiceState.Running or ChannelServiceState.Starting or ChannelServiceState.Restarting)
                {
                    SetState(instance.RuntimeKey, manifest.Id, instance.DisplayName, ChannelServiceState.Stopped, null, instance.EndpointId, instance.AccountId);
                }
            }
        }
    }

    public async Task StartAsync(string channelId, CancellationToken cancellationToken = default)
    {
        if (manifests.Count == 0)
        {
            manifests = await ChannelManifestLoader.LoadAsync(rootPath);
        }

        var manifest = manifests.FirstOrDefault(m => string.Equals(m.Id, channelId, StringComparison.OrdinalIgnoreCase))
            ?? throw new InvalidOperationException($"Channel '{channelId}' not found. Run 'netbot channels list' to see available channels.");

        var instances = await ResolveInstancesAsync(manifest, cancellationToken);
        foreach (var instance in instances)
        {
            EnsureIpcDirectories(instance.RuntimeKey);
            await StartChannelAsync(manifest, instance, cancellationToken);
        }
    }

    public async Task StopAsync(string channelId, CancellationToken cancellationToken = default)
    {
        if (manifests.Count == 0)
        {
            manifests = await ChannelManifestLoader.LoadAsync(rootPath);
        }

        if (entries.ContainsKey(channelId))
        {
            await StopChannelAsync(channelId, cancellationToken);
            return;
        }

        foreach (var runtimeKey in entries.Keys.Where(key => string.Equals(ChannelRuntimeInstanceId.Parse(key).ChannelId, channelId, StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            await StopChannelAsync(runtimeKey, cancellationToken);
        }
    }

    // ─── Start / Stop ──────────────────────────────────────────────────────

    private async Task StartChannelAsync(ChannelManifest manifest, ChannelRuntimeInstance instance, CancellationToken cancellationToken)
    {
        var missingVars = await GetMissingRequiredEnvVarsAsync(manifest, instance, cancellationToken);

        if (missingVars.Length > 0)
        {
            var detail = $"missing env vars: {string.Join(", ", missingVars)}";
            SetState(instance.RuntimeKey, manifest.Id, instance.DisplayName, ChannelServiceState.Disabled, detail, instance.EndpointId, instance.AccountId);
            NetbotLog.Info("channels.start.disabled", new Dictionary<string, object?>
            {
                ["channelId"] = manifest.Id,
                ["runtimeKey"] = instance.RuntimeKey,
                ["detail"] = detail
            });
            return;
        }

        var containerName = GetContainerName(instance.RuntimeKey);

        if (await IsContainerRunningAsync(containerName, cancellationToken))
        {
            SetState(instance.RuntimeKey, manifest.Id, instance.DisplayName, ChannelServiceState.Running, null, instance.EndpointId, instance.AccountId);
            return;
        }

        await RunDockerCommandAsync(["rm", "-f", containerName], cancellationToken, ignoreErrors: true);

        var image = manifest.Image;
        if (string.IsNullOrWhiteSpace(image))
        {
            SetState(instance.RuntimeKey, manifest.Id, instance.DisplayName, ChannelServiceState.Failed, "no image specified in manifest", instance.EndpointId, instance.AccountId);
            return;
        }

        SetState(instance.RuntimeKey, manifest.Id, instance.DisplayName, ChannelServiceState.Starting, null, instance.EndpointId, instance.AccountId);

        var args = await BuildStartArgumentsAsync(manifest, instance, containerName, image, cancellationToken);
        var (exitCode, _, stdErr) = await RunDockerCommandAsync(args, cancellationToken);

        if (exitCode == 0)
        {
            SetState(instance.RuntimeKey, manifest.Id, instance.DisplayName, ChannelServiceState.Running, null, instance.EndpointId, instance.AccountId);
        }
        else
        {
            SetState(instance.RuntimeKey, manifest.Id, instance.DisplayName, ChannelServiceState.Failed, stdErr.Trim(), instance.EndpointId, instance.AccountId);
            NetbotLog.Info("channels.start.failed", new Dictionary<string, object?>
            {
                ["channelId"] = manifest.Id,
                ["runtimeKey"] = instance.RuntimeKey,
                ["exitCode"] = exitCode,
                ["error"] = stdErr.Trim()
            });
        }
    }

    private async Task StopChannelAsync(string runtimeKey, CancellationToken cancellationToken)
    {
        var containerName = GetContainerName(runtimeKey);
        await RunDockerCommandAsync(["stop", "--time", "10", containerName], cancellationToken, ignoreErrors: true);
        if (entries.TryGetValue(runtimeKey, out var entry))
        {
            SetState(runtimeKey, entry.BaseChannelId, entry.ChannelName, ChannelServiceState.Stopped, null, entry.EndpointId, entry.AccountId);
        }
    }

    private async Task<IReadOnlyList<string>> BuildStartArgumentsAsync(ChannelManifest manifest, ChannelRuntimeInstance instance, string containerName, string image, CancellationToken cancellationToken)
    {
        var args = new List<string> { "run", "-d", "--name", containerName };

        var ipcRoot = Path.Combine(rootPath, "data", "ipc", "channels", instance.RuntimeKey);
        EnsureIpcDirectories(instance.RuntimeKey);

        args.AddRange(["-v", $"{ipcRoot}:/ipc"]);
        args.AddRange(["-e", "NETBOT_IPC_INBOUND=/ipc/inbound"]);
        args.AddRange(["-e", "NETBOT_IPC_OUTBOUND=/ipc/outbound"]);
        args.AddRange(["-e", "NETBOT_IPC_RECEIPTS=/ipc/receipts"]);
        args.AddRange(["-e", "NETBOT_IPC_STATUS=/ipc/status"]);
        args.AddRange(["-e", "NETBOT_IPC_ROOT=/ipc"]);
        args.AddRange(["-e", "NETBOT_IPC_ASSET_INBOUND=/ipc/assets/inbound"]);
        args.AddRange(["-e", "NETBOT_IPC_ASSET_OUTBOUND=/ipc/assets/outbound"]);
        args.AddRange(["-e", $"NETBOT_CHANNEL_ID={manifest.Id}"]);
        args.AddRange(["-e", $"NETBOT_CHANNEL_INSTANCE_ID={instance.RuntimeKey}"]);
        if (!string.IsNullOrWhiteSpace(instance.EndpointId))
        {
            args.AddRange(["-e", $"NETBOT_CHANNEL_ENDPOINT_ID={instance.EndpointId}"]);
        }

        foreach (var envSpec in manifest.Env)
        {
            var value = await ResolveEnvVarAsync(manifest.Id, envSpec.Name, instance, cancellationToken);
            if (!string.IsNullOrWhiteSpace(value))
            {
                args.AddRange(["-e", $"{envSpec.Name}={value}"]);
            }
        }

        foreach (var port in manifest.Ports)
        {
            args.AddRange(["-p", port]);
        }

        foreach (var mount in manifest.Mounts)
        {
            if (string.IsNullOrWhiteSpace(mount.HostPath) || string.IsNullOrWhiteSpace(mount.ContainerPath))
            {
                continue;
            }

            var mode = mount.ReadOnly ? "ro" : "rw";
            args.AddRange(["-v", $"{mount.HostPath}:{mount.ContainerPath}:{mode}"]);
        }

        args.Add(image);
        return args;
    }

    // ─── Docker helpers ────────────────────────────────────────────────────

    private async Task<bool> IsContainerRunningAsync(string containerName, CancellationToken cancellationToken)
    {
        var (exitCode, stdout, _) = await RunDockerCommandAsync(
            ["ps", "-q", "--filter", $"name=^{containerName}$", "--filter", "status=running"],
            cancellationToken);

        return exitCode == 0 && !string.IsNullOrWhiteSpace(stdout);
    }

    private async Task<(int ExitCode, string StdOut, string StdErr)> RunDockerCommandAsync(
        IEnumerable<string> arguments,
        CancellationToken cancellationToken,
        bool ignoreErrors = false)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = containerExecutable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();

        var stdout = await process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stderr = await process.StandardError.ReadToEndAsync(cancellationToken);
        await process.WaitForExitAsync(cancellationToken);

        return (process.ExitCode, stdout, stderr);
    }

    // ─── State management ──────────────────────────────────────────────────

    private void SetState(
        string runtimeKey,
        string baseChannelId,
        string channelName,
        ChannelServiceState state,
        string? lastError,
        string? endpointId,
        string? accountId)
    {
        entries.AddOrUpdate(runtimeKey,
            _ => new ChannelRuntimeEntry
            {
                BaseChannelId = baseChannelId,
                ChannelName = channelName,
                EndpointId = endpointId,
                AccountId = accountId,
                State = state,
                LastError = lastError
            },
            (_, existing) =>
            {
                existing.BaseChannelId = baseChannelId;
                existing.ChannelName = channelName;
                existing.EndpointId = endpointId;
                existing.AccountId = accountId;
                existing.State = state;
                existing.LastError = lastError;
                return existing;
            });
    }

    private void IncrementRestartCount(string runtimeKey, string baseChannelId, string channelName, string? endpointId, string? accountId)
    {
        entries.AddOrUpdate(runtimeKey,
            _ => new ChannelRuntimeEntry
            {
                BaseChannelId = baseChannelId,
                ChannelName = channelName,
                EndpointId = endpointId,
                AccountId = accountId,
                RestartCount = 1
            },
            (_, existing) =>
            {
                existing.BaseChannelId = baseChannelId;
                existing.ChannelName = channelName;
                existing.EndpointId = endpointId;
                existing.AccountId = accountId;
                existing.RestartCount++;
                return existing;
            });
    }

    // ─── Utilities ─────────────────────────────────────────────────────────

    /// <summary>
    /// Resolves an env var for a channel instance by first checking the instance-prefixed
    /// name (e.g. DISCORD_TS_BOT_TOKEN for channel id "discord-ts" and env name "BOT_TOKEN"),
    /// then falling back to the unprefixed name.
    /// </summary>
    private async Task<string?> ResolveEnvVarAsync(string channelId, string varName, ChannelRuntimeInstance instance, CancellationToken cancellationToken)
    {
        if (instance.Settings.TryGetValue(varName, out var configured) && !string.IsNullOrWhiteSpace(configured))
        {
            return configured;
        }

        if (instance.SecretRefs.TryGetValue(varName, out var secretRef) && !string.IsNullOrWhiteSpace(secretRef))
        {
            var secret = await secretStore.GetSecretAsync(secretRef, cancellationToken);
            if (!string.IsNullOrWhiteSpace(secret))
            {
                return secret;
            }
        }

        var prefix = channelId.Replace("-", "_").Replace(".", "_").ToUpperInvariant();
        var prefixed = $"{prefix}_{varName}";
        var prefixedValue = Environment.GetEnvironmentVariable(prefixed);
        if (!string.IsNullOrWhiteSpace(prefixedValue))
        {
            return prefixedValue;
        }

        return Environment.GetEnvironmentVariable(varName);
    }

    private async Task<string[]> GetMissingRequiredEnvVarsAsync(ChannelManifest manifest, ChannelRuntimeInstance instance, CancellationToken cancellationToken)
    {
        var missing = new List<string>();
        foreach (var env in manifest.Env.Where(static item => item.Required))
        {
            var value = await ResolveEnvVarAsync(manifest.Id, env.Name, instance, cancellationToken);
            if (string.IsNullOrWhiteSpace(value))
            {
                missing.Add(env.Name);
            }
        }

        return [.. missing];
    }

    private void EnsureIpcDirectories(string runtimeKey)
    {
        var ipcRoot = Path.Combine(rootPath, "data", "ipc", "channels", runtimeKey);
        Directory.CreateDirectory(Path.Combine(ipcRoot, "inbound"));
        Directory.CreateDirectory(Path.Combine(ipcRoot, "outbound"));
        Directory.CreateDirectory(Path.Combine(ipcRoot, "receipts"));
        Directory.CreateDirectory(Path.Combine(ipcRoot, "status"));
        Directory.CreateDirectory(Path.Combine(ipcRoot, "assets", "inbound"));
        Directory.CreateDirectory(Path.Combine(ipcRoot, "assets", "outbound"));
    }

    /// <summary>Docker container name for a channel. Sanitized to alphanumeric + hyphens.</summary>
    private static string GetContainerName(string runtimeKey)
    {
        var safe = string.Concat(runtimeKey.Select(c => char.IsLetterOrDigit(c) || c == '-' ? c : '-'));
        return $"netbot-channel-{safe}";
    }

    private async Task<IReadOnlyList<ChannelRuntimeInstance>> ResolveInstancesAsync(ChannelManifest manifest, CancellationToken cancellationToken)
    {
        var store = new SqliteNetbotStore(rootPath);
        await store.InitializeAsync(cancellationToken);
        var endpoints = await store.GetChannelEndpointsAsync(cancellationToken);
        var matches = endpoints
            .Where(endpoint => endpoint.Enabled && string.Equals(endpoint.ChannelId, manifest.Id, StringComparison.OrdinalIgnoreCase))
            .Select(endpoint => new ChannelRuntimeInstance(
                RuntimeKey: ChannelRuntimeInstanceId.Build(manifest.Id, endpoint.EndpointId),
                EndpointId: endpoint.EndpointId,
                AccountId: endpoint.AccountId,
                DisplayName: endpoint.DisplayName,
                Settings: ParseDictionary(endpoint.SettingsJson),
                SecretRefs: ParseDictionary(endpoint.SecretBindingsJson)))
            .ToArray();

        if (matches.Length > 0)
        {
            return matches;
        }

        return [new ChannelRuntimeInstance(
            RuntimeKey: ChannelRuntimeInstanceId.Build(manifest.Id),
            EndpointId: null,
            AccountId: null,
            DisplayName: manifest.Name,
            Settings: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase),
            SecretRefs: new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase))];
    }

    private static Dictionary<string, string> ParseDictionary(string? json)
    {
        if (string.IsNullOrWhiteSpace(json))
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        try
        {
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }
    }

    private static string ResolveContainerExecutable()
    {
        var configured = Environment.GetEnvironmentVariable("NETBOT_CONTAINER_CLI");
        if (string.Equals(configured, "podman", StringComparison.OrdinalIgnoreCase))
        {
            return "podman";
        }

        var binary = Environment.GetEnvironmentVariable("NETBOT_CONTAINER_BINARY");
        return string.IsNullOrWhiteSpace(binary) ? "docker" : binary;
    }

    private sealed class ChannelRuntimeEntry
    {
        public string BaseChannelId { get; set; } = string.Empty;
        public string ChannelName { get; set; } = string.Empty;
        public string? EndpointId { get; set; }
        public string? AccountId { get; set; }
        public ChannelServiceState State { get; set; }
        public int RestartCount { get; set; }
        public string? LastError { get; set; }
    }

    private sealed record ChannelRuntimeInstance(
        string RuntimeKey,
        string? EndpointId,
        string? AccountId,
        string DisplayName,
        IReadOnlyDictionary<string, string> Settings,
        IReadOnlyDictionary<string, string> SecretRefs);
}
