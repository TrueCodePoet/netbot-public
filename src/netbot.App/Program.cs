using netbot.Core.Hosting;
using netbot.Core.Queue;
using netbot.Core.Runtime;
using netbot.Core.Skills;
using netbot.Core.Storage;
using netbot.App;
using netbot.Channels.WhatsApp;
using netbot.Core.Channels;
using netbot.Infrastructure.Channels;
using netbot.Infrastructure.ControlPlane;
using netbot.Infrastructure.Containers;
using netbot.Infrastructure.Hosting;
using netbot.Infrastructure.Ipc;
using netbot.Infrastructure.Orchestration;
using netbot.Infrastructure.Queue;
using netbot.Infrastructure.Runtime;
using netbot.Infrastructure.Scheduling;
using netbot.Infrastructure.Skills;
using netbot.Infrastructure.Storage;
using netbot.Infrastructure.Workspace;
using System.Diagnostics;
using System.Text;
using System.Text.Json;

// NETBOT_DATA_DIR separates the binary layer from the data layer in production deployments.
// When unset, falls back to cwd so existing "dotnet run" dev workflows are unchanged.
var rootPath = Environment.GetEnvironmentVariable("NETBOT_DATA_DIR")
    ?? Directory.GetCurrentDirectory();
var bootstrapper = new RuntimeFoldersBootstrapper();
await bootstrapper.EnsureAsync(new RuntimeFoldersOptions(rootPath));

if (await BotContainerLauncher.TryRelaunchAsync(rootPath, args))
{
	return;
}

try
{
	var command = args.FirstOrDefault()?.ToLowerInvariant() ?? "run";
	LogInfo("command.start", new Dictionary<string, object?> { ["command"] = command });

	switch (command)
	{
		case "run":
			await RunAsync(rootPath, args.Skip(1).ToArray());
			break;

		case "status":
			await PrintStatusAsync(rootPath, args.Skip(1).ToArray());
			break;

		case "setup":
			await RunSetupAsync(rootPath, args.Skip(1).ToArray());
			break;

		case "doctor":
			await RunDoctorAsync(rootPath, args.Skip(1).ToArray());
			break;

		case "groups":
			await HandleGroupsAsync(rootPath, args.Skip(1).ToArray());
			break;

		case "tasks":
			await HandleTasksAsync(rootPath, args.Skip(1).ToArray());
			break;

		case "send":
			await HandleSendAsync(rootPath, args.Skip(1).ToArray());
			break;

		case "schedule":
			await HandleScheduleAsync(rootPath, args.Skip(1).ToArray());
			break;

		case "skills":
			await HandleSkillsAsync(rootPath, args.Skip(1).ToArray());
			break;

		case "runtime":
			await HandleRuntimeAsync(rootPath, args.Skip(1).ToArray());
			break;

		case "channels":
			await HandleChannelsAsync(rootPath, args.Skip(1).ToArray());
			break;

		case "agents":
			await HandleAgentsAsync(rootPath, args.Skip(1).ToArray());
			break;

		default:
			Console.Error.WriteLine($"Unknown command '{command}'. Supported commands: run, status, setup, doctor, groups, tasks, send, schedule, skills, runtime, channels, agents");
			Environment.ExitCode = 1;
			break;
	}

	LogInfo("command.end", new Dictionary<string, object?> { ["command"] = command, ["exitCode"] = Environment.ExitCode });
}
catch (Exception ex)
{
	LogError("command.crash", ex, new Dictionary<string, object?> { ["args"] = args });
	Console.Error.WriteLine($"Fatal error: {ex.Message}");
	Environment.ExitCode = 1;
}

static async Task RunAsync(string rootPath, string[] runArgs)
{
	EnsureAgentRuntimeConfiguredForRun();

	// Single-instance guard: prevent two gateways from running against the same data dir.
	var force = runArgs.Contains("--force", StringComparer.OrdinalIgnoreCase);
	ProcessLockFile processLock;
	try
	{
		processLock = ProcessLockFile.Acquire(rootPath, force);
	}
	catch (ProcessLockFileException ex)
	{
		LogError("run.already-running", ex, new Dictionary<string, object?> { ["lockPath"] = Path.Combine(rootPath, "data", "netbot.pid") });
		Console.Error.WriteLine($"Error: {ex.Message}");
		Console.Error.WriteLine("Use --force to override (kills any stale lock).");
		Environment.ExitCode = 1;
		return;
	}

	using var cancel = new CancellationTokenSource();
	Console.CancelKeyPress += (_, eventArgs) =>
	{
		eventArgs.Cancel = true;
		cancel.Cancel();
	};

	var store = new SqliteNetbotStore(rootPath);
	await store.InitializeAsync(cancel.Token);

	// Use channel skill containers when any channel manifests are present under channels/;
	// otherwise fall back to the legacy WhatsApp webhook channel adapter.
	var channelServiceManager = new ChannelServiceManager(rootPath);
	var loadedManifests = await ChannelManifestLoader.LoadAsync(rootPath);
	IChannel channel;
	if (loadedManifests.Count > 0)
	{
		Console.WriteLine($"channel skills: {loadedManifests.Count} manifest(s) found — using ChannelIpcBridge");
		channel = new ChannelIpcBridge(rootPath, channelServiceManager, store);
	}
	else
	{
		Console.WriteLine("no channel skill manifests found — using WhatsApp webhook adapter");
		channel = new WhatsAppChannel();
	}
	await channel.ConnectAsync(cancel.Token);

	var containerConfigResolver = new ContainerExecutionConfigResolver(rootPath, store);
	var runtimeCapabilityProfileResolver = new RuntimeCapabilityProfileResolver(containerConfigResolver);
	var skillExecutionEngine = CreateSkillExecutionEngine(rootPath, containerConfigResolver);
	var runtime = CreateRuntime(rootPath, skillExecutionEngine, containerConfigResolver);
	var skillPromptAugmentor = new AutoSkillPromptAugmentor(rootPath);
	var workspaceContextLoader = new WorkspaceContextLoader(rootPath);
	var streamingStatusOptions = ReadStreamingStatusOptions();
	var runLoopDelayMs = int.TryParse(Environment.GetEnvironmentVariable("NETBOT_RUN_LOOP_DELAY_MS"), out var parsedRunLoopDelay)
		? Math.Max(0, parsedRunLoopDelay)
		: 350;

	// Debounce window: read from env, default 250 ms (0 = disabled).
	var debounceMs = int.TryParse(Environment.GetEnvironmentVariable("NETBOT_MESSAGE_DEBOUNCE_MS"), out var parsed) ? parsed : 250;
	var queue = new GroupQueue(new GroupQueueOptions(
		MessageDebounce: debounceMs > 0 ? TimeSpan.FromMilliseconds(debounceMs) : TimeSpan.Zero));
	var scheduler = new TaskSchedulerRunner(
		store,
		queue,
		runtime,
		skillPromptAugmentor,
		workspaceContextLoader,
		runtimeCapabilityProfileResolver,
		(jid, text, ct) => channel.SendMessageAsync(jid, text, ct),
		channel: channel,
		streamingStatusOptions: streamingStatusOptions,
		rootPath: rootPath);
	var orchestrator = new MessageOrchestrator(
		store,
		queue,
		runtime,
		channel,
		skillPromptAugmentor,
		workspaceContextLoader,
		runtimeCapabilityProfileResolver,
		(groupFolder, ct) => EnsureGroupRuntimeFoldersAsync(rootPath, groupFolder, ct),
		rootPath: rootPath,
		streamingStatusOptions: streamingStatusOptions);
	var ipcProcessor = new IpcProcessor(
		store,
		(jid, text, ct) => channel.SendMessageAsync(jid, text, ct),
		(jid, group, ct) => EnsureGroupRuntimeFoldersAsync(rootPath, group.Folder, ct),
		rootPath: rootPath,
		onGroupFolderReady: folder => queue.EnqueueMessageCheck(folder));
	var ipcWatcher = new IpcWatcher(rootPath, ipcProcessor);
	var appHeartbeat = new SystemHeartbeatProbe("app-loop", "service", "Control plane app loop");
	var heartbeatRunner = new SystemHeartbeatRunner(store, [appHeartbeat, scheduler.HeartbeatProbe]);
	var schedulerTask = scheduler.RunLoopAsync(cancel.Token);
	var heartbeatTask = heartbeatRunner.RunAsync(cancel.Token);

	Console.WriteLine("netbot run loop started. Press Ctrl+C to stop.");

	try
	{
		while (!cancel.Token.IsCancellationRequested)
		{
			var loopStartedAt = DateTimeOffset.UtcNow;
			await orchestrator.RunOnceAsync(cancel.Token);
			await ipcWatcher.ProcessPendingAsync(cancel.Token);
			// Monitor channel skill container liveness and restart as needed
			if (loadedManifests.Count > 0)
			{
				await channelServiceManager.MonitorAsync(cancel.Token);
			}
			appHeartbeat.Report(
				"healthy",
				"App loop completed orchestrator, IPC, and channel monitor cycle.",
				loopStartedAt.AddMilliseconds(runLoopDelayMs * 2),
				new
				{
					runLoopDelayMs,
					loadedManifestCount = loadedManifests.Count
				});
			await Task.Delay(TimeSpan.FromMilliseconds(runLoopDelayMs), cancel.Token);
		}
	}
	catch (OperationCanceledException)
	{
	}
	finally
	{
		appHeartbeat.Report("stopping", "App loop stopping.");
		await queue.ShutdownAsync(cancel.Token);
		try { await schedulerTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
		try { await heartbeatTask.ConfigureAwait(false); } catch (OperationCanceledException) { }
		await channel.DisconnectAsync(cancel.Token);
		processLock.Release();
	}
}

static IAgentRuntime CreateRuntime(
	string rootPath,
	ISkillExecutionEngine skillExecutionEngine,
	IContainerExecutionConfigResolver configResolver)
{
	IAgentRuntime runtime = new OpenAiCompatibleHostRuntime(rootPath);
	var hostMountPolicy = IsContainerGuardEnabled()
		? new HostMountAllowlistPolicy(HostMountAllowlistPolicy.GetDefaultPath())
		: null;
	var processRunner = new ProcessContainerRunner(hostMountPolicy);
	var linuxRunner = new LinuxContainerRunner(processRunner);
	var imageManager = new ContainerImageManager();
	var runtimeSelectionPolicy = new DeterministicRuntimeSelectionPolicy();
	runtime = new ContainerIsolationRuntime(rootPath, runtime, linuxRunner, configResolver, imageManager, runtimeSelectionPolicy);
	runtime = new SkillExecutionRuntimeDecorator(rootPath, runtime, skillExecutionEngine);
	return runtime;
}

static StreamingStatusOptions ReadStreamingStatusOptions()
{
	var mode = Environment.GetEnvironmentVariable("NETBOT_STREAMING_STATUS_MODE")?.Trim();
	if (string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase)
		|| string.Equals(mode, "disabled", StringComparison.OrdinalIgnoreCase)
		|| string.Equals(mode, "false", StringComparison.OrdinalIgnoreCase)
		|| string.Equals(mode, "0", StringComparison.OrdinalIgnoreCase))
	{
		return StreamingStatusOptions.Disabled;
	}

	var initialDelayMs = int.TryParse(Environment.GetEnvironmentVariable("NETBOT_STREAMING_STATUS_DELAY_MS"), out var parsedDelay)
		? Math.Max(0, parsedDelay)
		: 1200;
	var minIntervalMs = int.TryParse(Environment.GetEnvironmentVariable("NETBOT_STREAMING_STATUS_MIN_INTERVAL_MS"), out var parsedInterval)
		? Math.Max(0, parsedInterval)
		: 1800;
	var maxMessages = int.TryParse(Environment.GetEnvironmentVariable("NETBOT_STREAMING_STATUS_MAX_MESSAGES"), out var parsedMaxMessages)
		? Math.Max(0, parsedMaxMessages)
		: 2;

	return new StreamingStatusOptions(
		Enabled: maxMessages > 0,
		InitialDelay: TimeSpan.FromMilliseconds(initialDelayMs),
		MinInterval: TimeSpan.FromMilliseconds(minIntervalMs),
		MaxMessages: maxMessages,
		CheckInterval: TimeSpan.FromMilliseconds(100));
}

static async Task EnsureGroupRuntimeFoldersAsync(string rootPath, string groupFolder, CancellationToken cancellationToken = default)
{
	cancellationToken.ThrowIfCancellationRequested();
	Directory.CreateDirectory(Path.Combine(rootPath, "groups", groupFolder));
	Directory.CreateDirectory(Path.Combine(rootPath, "data", "sessions", groupFolder));
	Directory.CreateDirectory(Path.Combine(rootPath, "data", "ipc", groupFolder, "messages"));
	Directory.CreateDirectory(Path.Combine(rootPath, "data", "ipc", groupFolder, "tasks"));
	Directory.CreateDirectory(Path.Combine(rootPath, "data", "ipc", groupFolder, "input"));

	// Seed default workspace files (AGENTS.md, SOUL.md, IDENTITY.md, USER.md) so the
	// agent has context from the first message. Existing files are never overwritten.
	var bootstrapper = new RuntimeFoldersBootstrapper();
	await bootstrapper.SeedGroupWorkspaceAsync(rootPath, groupFolder, cancellationToken);
}

static async Task PrintStatusAsync(string rootPath, string[] args)
{
	var asJson = args.Any(value => string.Equals(value, "--json", StringComparison.OrdinalIgnoreCase));

	var store = new SqliteNetbotStore(rootPath);
	await store.InitializeAsync();
	var runtimeStatus = await BuildRuntimeStatusSnapshotAsync(rootPath, store);

	var chats = await store.GetAllChatsAsync();
	var groups = await store.GetAllRegisteredGroupsAsync();
	var sessions = await store.GetAllSessionsAsync();
	var dueTasks = await store.GetDueTasksAsync(DateTimeOffset.UtcNow);

	if (asJson)
	{
		var payload = new
		{
			chats = chats.Count,
			registeredGroups = groups.Count,
			sessions = sessions.Count,
			dueTasks = dueTasks.Count,
			runtime = new
			{
				configured = runtimeStatus.Configured,
				configValid = runtimeStatus.ConfigValid,
				ready = runtimeStatus.Ready,
				engine = runtimeStatus.Engine,
				bridgeMode = runtimeStatus.BridgeMode,
				model = runtimeStatus.Model,
				reasoningEffort = runtimeStatus.ReasoningEffort,
				toolMode = runtimeStatus.ToolMode,
				authPath = runtimeStatus.AuthPath,
				credentialStatus = runtimeStatus.CredentialStatus,
				botRuntimeImage = runtimeStatus.BotRuntimeImage,
				containerImageConfigured = runtimeStatus.ContainerImageConfigured,
				guardMode = runtimeStatus.ContainerGuardMode,
				storedSessionCount = runtimeStatus.StoredSessionCount,
				sessionDirectoryCount = runtimeStatus.SessionDirectoryCount,
				configError = runtimeStatus.ConfigError,
			},
			generatedAt = DateTimeOffset.UtcNow
		};

		Console.WriteLine(JsonSerializer.Serialize(payload));
		return;
	}

	Console.WriteLine("netbot status");
	Console.WriteLine($"Chats: {chats.Count}");
	Console.WriteLine($"Registered groups: {groups.Count}");
	Console.WriteLine($"Sessions: {sessions.Count}");
	Console.WriteLine($"Due tasks: {dueTasks.Count}");
	Console.WriteLine($"Runtime engine: {runtimeStatus.Engine}");
	Console.WriteLine($"Runtime bridge mode: {runtimeStatus.BridgeMode}");
	Console.WriteLine($"Runtime model: {runtimeStatus.Model ?? "(none)"}");
	Console.WriteLine($"Runtime reasoning effort: {FormatReasoningEffort(runtimeStatus.ReasoningEffort)}");
	Console.WriteLine($"Runtime tool mode: {runtimeStatus.ToolMode}");
	Console.WriteLine($"Runtime auth path: {runtimeStatus.AuthPath}");
	Console.WriteLine($"Runtime credential status: {runtimeStatus.CredentialStatus}");
	Console.WriteLine($"Runtime ready: {(runtimeStatus.Ready ? "yes" : "no")}");
	Console.WriteLine($"Runtime stored session count: {runtimeStatus.StoredSessionCount}");
	Console.WriteLine($"Runtime session directory count: {runtimeStatus.SessionDirectoryCount}");
}

static async Task RunSetupAsync(string rootPath, string[] args)
{
	var asJson = args.Any(value => string.Equals(value, "--json", StringComparison.OrdinalIgnoreCase));

	var bootstrapper = new RuntimeFoldersBootstrapper();
	await bootstrapper.EnsureAsync(new RuntimeFoldersOptions(rootPath));

	var store = new SqliteNetbotStore(rootPath);
	await store.InitializeAsync();
	var runtimeStatus = await BuildRuntimeStatusSnapshotAsync(rootPath, store);

	var connected = false;
	string? connectError = null;

	try
	{
		var channel = new WhatsAppChannel();
		await channel.ConnectAsync();
		await channel.DisconnectAsync();
		connected = true;
	}
	catch (Exception ex)
	{
		connectError = ex.Message;
	}

	if (asJson)
	{
		Console.WriteLine(JsonSerializer.Serialize(new
		{
			rootPath,
			databasePath = Path.Combine(rootPath, "store", "messages.db"),
			whatsAppConnectivity = connected,
			connectError,
			agentRuntimeConfigured = IsAgentRuntimeConfigured(),
			agentRuntimeAuthPath = GetRuntimeCredentialMode(),
			agentRuntimeCredentialStatus = GetRuntimeCredentialStatus(),
			agentRuntimeEngine = runtimeStatus.Engine,
			agentRuntimeBridgeMode = runtimeStatus.BridgeMode,
			agentRuntimeToolMode = runtimeStatus.ToolMode,
			containerGuardMode = IsContainerGuardEnabled() ? "on" : "off",
			skillExecutionMode = Environment.GetEnvironmentVariable("NETBOT_SKILL_EXECUTION_MODE") ?? "host",
			containerImageConfigured = IsContainerImageConfigured(),
			agentRuntimeStoredSessions = runtimeStatus.StoredSessionCount,
			agentRuntimeSessionDirs = runtimeStatus.SessionDirectoryCount,
			agentRuntimeReady = IsAgentRuntimeReady(),
			agentRuntimeConfigError = GetAgentRuntimeConfigurationError()
		}));

		if (!IsAgentRuntimeReady())
		{
			Environment.ExitCode = 1;
		}

		return;
	}

	Console.WriteLine("setup complete");
	Console.WriteLine($"Database: {Path.Combine(rootPath, "store", "messages.db")}");
	Console.WriteLine($"WhatsApp connectivity: {(connected ? "ok" : "failed")}");
	Console.WriteLine($"Agent runtime configured: {(IsAgentRuntimeConfigured() ? "yes" : "no")}");
	Console.WriteLine($"Agent runtime auth path: {GetRuntimeCredentialMode()}");
	Console.WriteLine($"Agent runtime credential status: {GetRuntimeCredentialStatus()}");
	Console.WriteLine($"Agent runtime engine: {runtimeStatus.Engine}");
	Console.WriteLine($"Agent runtime bridge mode: {runtimeStatus.BridgeMode}");
	Console.WriteLine($"Agent runtime tool mode: {runtimeStatus.ToolMode}");
	Console.WriteLine($"Container guard mode: {(IsContainerGuardEnabled() ? "on" : "off")}");
	Console.WriteLine($"Skill execution mode: {Environment.GetEnvironmentVariable("NETBOT_SKILL_EXECUTION_MODE") ?? "host"}");
	Console.WriteLine($"Container image configured: {(IsContainerImageConfigured() ? "yes" : "no")}");
	Console.WriteLine($"Agent runtime stored sessions: {runtimeStatus.StoredSessionCount}");
	Console.WriteLine($"Agent runtime session dirs: {runtimeStatus.SessionDirectoryCount}");
	Console.WriteLine($"Agent runtime ready: {(IsAgentRuntimeReady() ? "yes" : "no")}");
	if (!string.IsNullOrWhiteSpace(connectError))
	{
		Console.WriteLine($"Connect error: {connectError}");
	}

	var runtimeConfigError = GetAgentRuntimeConfigurationError();
	if (!string.IsNullOrWhiteSpace(runtimeConfigError))
	{
		Console.WriteLine($"Agent runtime config error: {runtimeConfigError}");
		Environment.ExitCode = 1;
	}
}

static async Task RunDoctorAsync(string rootPath, string[] args)
{
	var asJson = args.Any(value => string.Equals(value, "--json", StringComparison.OrdinalIgnoreCase));
	var store = new SqliteNetbotStore(rootPath);
	await store.InitializeAsync();
	var runtimeStatus = await BuildRuntimeStatusSnapshotAsync(rootPath, store);
	var registeredGroups = await store.GetAllRegisteredGroupsAsync();
	var storedSessions = await store.GetAllSessionsAsync();
	var requiredDirectories = new[]
	{
		Path.Combine(rootPath, "groups"),
		Path.Combine(rootPath, "store"),
		Path.Combine(rootPath, "data", "ipc"),
		Path.Combine(rootPath, "data", "sessions")
	};

	var missingDirectories = requiredDirectories.Where(directory => !Directory.Exists(directory)).ToArray();
	var writableChecks = requiredDirectories.ToDictionary(
		directory => directory,
		directory => Directory.Exists(directory) && HasWriteAccess(directory),
		StringComparer.OrdinalIgnoreCase);
	var registeredFolders = registeredGroups.Values
		.Select(group => group.Folder)
		.Where(folder => !string.IsNullOrWhiteSpace(folder))
		.Distinct(StringComparer.Ordinal)
		.OrderBy(folder => folder, StringComparer.Ordinal)
		.ToArray();
	var recognizedRuntimeFolders = registeredFolders
		.Concat(["main"])
		.Distinct(StringComparer.Ordinal)
		.ToArray();
	var sessionRoot = Path.Combine(rootPath, "data", "sessions");
	var sessionDirectories = Directory.Exists(sessionRoot)
		? Directory.EnumerateDirectories(sessionRoot)
			.Select(Path.GetFileName)
			.Where(folder => !string.IsNullOrWhiteSpace(folder))
			.Select(folder => folder!)
			.OrderBy(folder => folder, StringComparer.Ordinal)
			.ToArray()
		: Array.Empty<string>();
	var missingGroupFolders = registeredFolders
		.Where(folder => !Directory.Exists(Path.Combine(rootPath, "groups", folder)))
		.ToArray();
	var orphanedSessionRecords = storedSessions.Keys
		.Where(folder => !recognizedRuntimeFolders.Contains(folder, StringComparer.Ordinal))
		.OrderBy(folder => folder, StringComparer.Ordinal)
		.ToArray();
	var orphanedSessionDirectories = sessionDirectories
		.Where(folder => !recognizedRuntimeFolders.Contains(folder, StringComparer.Ordinal))
		.ToArray();
	var sessionRecordsMissingDirectories = storedSessions.Keys
		.Where(folder => !Directory.Exists(Path.Combine(sessionRoot, folder)))
		.OrderBy(folder => folder, StringComparer.Ordinal)
		.ToArray();
	var sessionDirectoriesWithoutRecords = sessionDirectories
		.Where(folder => !storedSessions.ContainsKey(folder))
		.ToArray();

	var checks = new Dictionary<string, object?>
	{
		["rootExists"] = Directory.Exists(rootPath),
		["groupsDir"] = Directory.Exists(Path.Combine(rootPath, "groups")),
		["storeDir"] = Directory.Exists(Path.Combine(rootPath, "store")),
		["ipcDir"] = Directory.Exists(Path.Combine(rootPath, "data", "ipc")),
		["sessionsDir"] = Directory.Exists(Path.Combine(rootPath, "data", "sessions")),
		["missingDirectories"] = missingDirectories,
		["writableDirectories"] = writableChecks,
		["whatsappWebhookConfigured"] = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NETBOT_WHATSAPP_WEBHOOK_URL")),
		["containerGuardMode"] = IsContainerGuardEnabled() ? "on" : "off",
		["skillExecutionMode"] = Environment.GetEnvironmentVariable("NETBOT_SKILL_EXECUTION_MODE") ?? "host",
		["agentRuntimeConfigured"] = IsAgentRuntimeConfigured(),
		["agentRuntimeAuthPath"] = GetRuntimeCredentialMode(),
		["agentRuntimeCredentialStatus"] = GetRuntimeCredentialStatus(),
		["agentRuntimeEngine"] = runtimeStatus.Engine,
		["agentRuntimeBridgeMode"] = runtimeStatus.BridgeMode,
		["agentRuntimeModel"] = runtimeStatus.Model,
		["agentRuntimeReasoningEffort"] = runtimeStatus.ReasoningEffort,
		["agentRuntimeToolMode"] = runtimeStatus.ToolMode,
		["agentRuntimeDirectTools"] = runtimeStatus.DirectTools,
		["agentRuntimePermissions"] = runtimeStatus.Permissions,
		["agentRuntimeCapabilitySource"] = runtimeStatus.BridgeCapabilitySource,
		["agentRuntimeCapabilities"] = runtimeStatus.BridgeCapabilities,
		["agentRuntimeSupported"] = runtimeStatus.BridgeSupported,
		["agentRuntimeHealthError"] = runtimeStatus.BridgeHealthError,
		["agentRuntimeSessionDirectory"] = runtimeStatus.RuntimeSessionDirectory,
		["containerImageConfigured"] = IsContainerImageConfigured(),
		["agentRuntimeStoredSessions"] = runtimeStatus.StoredSessionCount,
		["agentRuntimeSessionDirs"] = runtimeStatus.SessionDirectoryCount,
		["registeredGroupCount"] = registeredGroups.Count,
		["registeredGroupFoldersMissing"] = missingGroupFolders,
		["orphanedSessionRecords"] = orphanedSessionRecords,
		["orphanedSessionDirectories"] = orphanedSessionDirectories,
		["sessionRecordsMissingDirectories"] = sessionRecordsMissingDirectories,
		["sessionDirectoriesWithoutRecords"] = sessionDirectoriesWithoutRecords,
		["agentRuntimeConfigValid"] = IsAgentRuntimeConfigurationValid(),
		["agentRuntimeReady"] = IsAgentRuntimeReady(),
		["agentRuntimeConfigError"] = GetAgentRuntimeConfigurationError()
	};

	if (missingGroupFolders.Length > 0
		|| orphanedSessionRecords.Length > 0
		|| orphanedSessionDirectories.Length > 0
		|| sessionRecordsMissingDirectories.Length > 0)
	{
		Environment.ExitCode = 1;
	}

	if (!IsAgentRuntimeReady())
	{
		Environment.ExitCode = 1;
	}

	// Channel skill checks: probe container state for each discovered manifest
	var channelServiceManager = new ChannelServiceManager(rootPath);
	await channelServiceManager.RefreshStatusesAsync();
	var channelStatuses = channelServiceManager.GetStatuses();

	checks["channelsFound"] = channelStatuses.Count;

	foreach (var cs in channelStatuses)
	{
		checks[$"channel.{cs.ChannelId}.state"] = cs.State.ToString().ToLowerInvariant();
		checks[$"channel.{cs.ChannelId}.restarts"] = cs.RestartCount;
		if (!string.IsNullOrWhiteSpace(cs.LastError))
		{
			checks[$"channel.{cs.ChannelId}.error"] = cs.LastError;
		}
	}

	// Any channel in Failed state is a hard problem
	if (channelStatuses.Any(cs => cs.State == ChannelServiceState.Failed))
	{
		Environment.ExitCode = 1;
	}

	if (asJson)
	{
		Console.WriteLine(JsonSerializer.Serialize(checks));
		return;
	}

	Console.WriteLine("doctor checks");
	foreach (var (key, value) in checks)
	{
		Console.WriteLine($"- {key}: {value}");
	}
}

static async Task HandleRuntimeAsync(string rootPath, string[] args)
{
	var action = args.FirstOrDefault()?.ToLowerInvariant() ?? "turn";
	var asJson = args.Any(value => string.Equals(value, "--json", StringComparison.OrdinalIgnoreCase));
	var options = ParseOptions(args.Skip(1).ToArray());
	var streamOutput = args.Any(value => string.Equals(value, "--stream", StringComparison.OrdinalIgnoreCase));
	var newSession = args.Any(value => string.Equals(value, "--new-session", StringComparison.OrdinalIgnoreCase));
	var persistSession = !args.Any(value => string.Equals(value, "--no-persist-session", StringComparison.OrdinalIgnoreCase));

	switch (action)
	{
		case "turn":
		{
			var prompt = RequireOption(options, "prompt");
			var groupFolder = options.TryGetValue("group-folder", out var groupValue) && !string.IsNullOrWhiteSpace(groupValue)
				? groupValue
				: "main";
			var chatJid = options.TryGetValue("chat-jid", out var chatValue) && !string.IsNullOrWhiteSpace(chatValue)
				? chatValue
				: "main@g.us";
			var sessionId = options.TryGetValue("session-id", out var sessionValue) && !string.IsNullOrWhiteSpace(sessionValue)
				? sessionValue
				: null;

			var result = await ExecuteRuntimeTurnCommandAsync(rootPath, groupFolder, chatJid, prompt, sessionId, newSession, persistSession, streamOutput && !asJson);
			WriteRuntimeTurnResult(result, asJson, streamOutput);
			return;
		}

		case "status":
		{
			var groupFolder = options.TryGetValue("group-folder", out var groupValue) && !string.IsNullOrWhiteSpace(groupValue)
				? groupValue
				: "main";
			var store = new SqliteNetbotStore(rootPath);
			await store.InitializeAsync(CancellationToken.None);
			var runtimeStatus = await BuildRuntimeStatusSnapshotAsync(rootPath, store, groupFolder);

			if (asJson)
			{
				Console.WriteLine(JsonSerializer.Serialize(new
				{
					groupFolder = runtimeStatus.GroupFolder,
					configured = runtimeStatus.Configured,
					configValid = runtimeStatus.ConfigValid,
					ready = runtimeStatus.Ready,
					engine = runtimeStatus.Engine,
					bridgeMode = runtimeStatus.BridgeMode,
					model = runtimeStatus.Model,
					reasoningEffort = runtimeStatus.ReasoningEffort,
					toolMode = runtimeStatus.ToolMode,
					directTools = runtimeStatus.DirectTools,
					permissions = runtimeStatus.Permissions,
					authPath = runtimeStatus.AuthPath,
					credentialStatus = runtimeStatus.CredentialStatus,
					botRuntimeImage = runtimeStatus.BotRuntimeImage,
					containerImageConfigured = runtimeStatus.ContainerImageConfigured,
					guardMode = runtimeStatus.ContainerGuardMode,
					runtimeSessionDirectory = runtimeStatus.RuntimeSessionDirectory,
					bridgeCapabilitySource = runtimeStatus.BridgeCapabilitySource,
					bridgeCapabilities = runtimeStatus.BridgeCapabilities,
					bridgeSupported = runtimeStatus.BridgeSupported,
					bridgeHealthError = runtimeStatus.BridgeHealthError,
					storedSessionCount = runtimeStatus.StoredSessionCount,
					sessionDirectoryCount = runtimeStatus.SessionDirectoryCount,
					configError = runtimeStatus.ConfigError,
				}));
			}
			else
			{
				Console.WriteLine("runtime status");
				Console.WriteLine($"groupFolder: {runtimeStatus.GroupFolder}");
				Console.WriteLine($"configured: {runtimeStatus.Configured}");
				Console.WriteLine($"configValid: {runtimeStatus.ConfigValid}");
				Console.WriteLine($"ready: {runtimeStatus.Ready}");
				Console.WriteLine($"engine: {runtimeStatus.Engine}");
				Console.WriteLine($"bridgeMode: {runtimeStatus.BridgeMode}");
				Console.WriteLine($"model: {runtimeStatus.Model ?? "(none)"}");
				Console.WriteLine($"reasoningEffort: {FormatReasoningEffort(runtimeStatus.ReasoningEffort)}");
				Console.WriteLine($"toolMode: {runtimeStatus.ToolMode}");
				Console.WriteLine($"directTools: {(runtimeStatus.DirectTools.Count == 0 ? "(none)" : string.Join(", ", runtimeStatus.DirectTools))}");
				Console.WriteLine($"permissions: {FormatEffectivePermissions(runtimeStatus.Permissions)}");
				Console.WriteLine($"authPath: {runtimeStatus.AuthPath}");
				Console.WriteLine($"credentialStatus: {runtimeStatus.CredentialStatus}");
				Console.WriteLine($"botRuntimeImage: {runtimeStatus.BotRuntimeImage ?? "(none)"}");
				Console.WriteLine($"runtimeSessionDirectory: {runtimeStatus.RuntimeSessionDirectory}");
				Console.WriteLine($"bridgeCapabilitySource: {runtimeStatus.BridgeCapabilitySource}");
				Console.WriteLine($"bridgeCapabilities: {(runtimeStatus.BridgeCapabilities.Count == 0 ? "(none)" : string.Join(", ", runtimeStatus.BridgeCapabilities))}");
				Console.WriteLine($"bridgeSupported: {runtimeStatus.BridgeSupported}");
				Console.WriteLine($"storedSessionCount: {runtimeStatus.StoredSessionCount}");
				Console.WriteLine($"sessionDirectoryCount: {runtimeStatus.SessionDirectoryCount}");
				if (!string.IsNullOrWhiteSpace(runtimeStatus.BridgeHealthError))
				{
					Console.WriteLine($"bridgeHealthError: {runtimeStatus.BridgeHealthError}");
				}
				if (!string.IsNullOrWhiteSpace(runtimeStatus.ConfigError))
				{
					Console.WriteLine($"configError: {runtimeStatus.ConfigError}");
				}
			}

			if (!runtimeStatus.Ready)
			{
				Environment.ExitCode = 1;
			}

			return;
		}

		case "session":
		{
			var store = new SqliteNetbotStore(rootPath);
			await store.InitializeAsync(CancellationToken.None);
			var controlState = new ControlPlaneStateService(rootPath);
			var controlMutation = new ControlPlaneMutationService(rootPath);
			var sessionAction = args.Skip(1).FirstOrDefault()?.ToLowerInvariant() ?? "status";
			var groupFolder = options.TryGetValue("group-folder", out var groupValue) && !string.IsNullOrWhiteSpace(groupValue)
				? groupValue
				: "main";

			switch (sessionAction)
			{
				case "status":
				{
						var sessionStatus = await controlState.GetSessionAsync(groupFolder, CancellationToken.None);
					if (asJson)
					{
						Console.WriteLine(JsonSerializer.Serialize(new
						{
							groupFolder = sessionStatus.GroupFolder,
							persistedSessionId = sessionStatus.PersistedSessionId,
							runtimeSessionDirectory = sessionStatus.RuntimeSessionDirectory,
							directoryExists = sessionStatus.DirectoryExists,
							fileCount = sessionStatus.FileCount,
							hasArtifacts = sessionStatus.HasArtifacts,
						}));
					}
					else
					{
						Console.WriteLine("runtime session status");
						Console.WriteLine($"groupFolder: {sessionStatus.GroupFolder}");
						Console.WriteLine($"persistedSessionId: {sessionStatus.PersistedSessionId ?? "(none)"}");
						Console.WriteLine($"runtimeSessionDirectory: {sessionStatus.RuntimeSessionDirectory}");
						Console.WriteLine($"directoryExists: {sessionStatus.DirectoryExists}");
						Console.WriteLine($"fileCount: {sessionStatus.FileCount}");
						Console.WriteLine($"hasArtifacts: {sessionStatus.HasArtifacts}");
					}

					return;
				}

				case "reset":
				{
						var before = await controlState.GetSessionAsync(groupFolder, CancellationToken.None);
						var reset = await controlMutation.ResetSessionAsync(groupFolder, CancellationToken.None);
						var after = reset.Payload ?? await controlState.GetSessionAsync(groupFolder, CancellationToken.None);

					if (asJson)
					{
						Console.WriteLine(JsonSerializer.Serialize(new
						{
							groupFolder,
							reset = true,
							previousSessionId = before.PersistedSessionId,
							remainingSessionId = after.PersistedSessionId,
							runtimeSessionDirectory = after.RuntimeSessionDirectory,
							directoryExists = after.DirectoryExists,
							fileCount = after.FileCount,
						}));
					}
					else
					{
						Console.WriteLine("runtime session reset");
						Console.WriteLine($"groupFolder: {groupFolder}");
						Console.WriteLine($"previousSessionId: {before.PersistedSessionId ?? "(none)"}");
						Console.WriteLine($"remainingSessionId: {after.PersistedSessionId ?? "(none)"}");
						Console.WriteLine($"runtimeSessionDirectory: {after.RuntimeSessionDirectory}");
						Console.WriteLine($"directoryExists: {after.DirectoryExists}");
						Console.WriteLine($"fileCount: {after.FileCount}");
					}

					return;
				}

				case "new":
				{
					var prompt = RequireOption(options, "prompt");
					var chatJid = options.TryGetValue("chat-jid", out var chatValue) && !string.IsNullOrWhiteSpace(chatValue)
						? chatValue
						: "main@g.us";
					var result = await ExecuteRuntimeTurnCommandAsync(rootPath, groupFolder, chatJid, prompt, explicitSessionId: null, newSession: true, persistSession: persistSession, streamOutput: streamOutput && !asJson);
					WriteRuntimeTurnResult(result, asJson, streamOutput);
					return;
				}

				default:
					throw new InvalidOperationException("Unknown runtime session action. Supported: status, reset, new");
			}
		}

		default:
			throw new InvalidOperationException("Unknown runtime action. Supported: turn, status, session");
	}
}

static async Task<RuntimeTurnCommandResult> ExecuteRuntimeTurnCommandAsync(
	string rootPath,
	string groupFolder,
	string chatJid,
	string prompt,
	string? explicitSessionId,
	bool newSession,
	bool persistSession,
	bool streamOutput,
	CancellationToken cancellationToken = default)
{
	EnsureAgentRuntimeConfiguredForRun();

	var store = new SqliteNetbotStore(rootPath);
	await store.InitializeAsync(cancellationToken);
	var sessions = await store.GetAllSessionsAsync(cancellationToken);
	sessions.TryGetValue(groupFolder, out var storedSessionId);
	var effectiveSessionId = newSession ? null : explicitSessionId ?? storedSessionId;

	var containerConfigResolver = new ContainerExecutionConfigResolver(rootPath, store);
	var skillExecutionEngine = CreateSkillExecutionEngine(rootPath, containerConfigResolver);
	var runtime = CreateRuntime(rootPath, skillExecutionEngine, containerConfigResolver);
	await EnsureGroupRuntimeFoldersAsync(rootPath, groupFolder, cancellationToken);

	var request = new AgentRunRequest(
		GroupFolder: groupFolder,
		ChatJid: chatJid,
		Prompt: prompt,
		SessionId: effectiveSessionId,
		IsScheduledTask: false,
		CorrelationId: $"runtime-turn-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}");

	var execution = await RuntimeTurnExecutor.ExecuteAsync(
		runtime,
		request,
		streamOutput
			? streamEvent =>
			{
				EmitRuntimeStreamEvent(streamEvent);
				return ValueTask.CompletedTask;
			}
			: null,
		cancellationToken);

	if (persistSession && !string.IsNullOrWhiteSpace(execution.NewSessionId))
	{
		await store.SetSessionAsync(groupFolder, execution.NewSessionId, cancellationToken);
	}

	if (!execution.Succeeded)
	{
		Environment.ExitCode = 1;
	}

	return new RuntimeTurnCommandResult(
		GroupFolder: groupFolder,
		ChatJid: chatJid,
		Prompt: prompt,
		RequestedSessionId: explicitSessionId,
		StoredSessionId: storedSessionId,
		EffectiveSessionId: effectiveSessionId,
		PersistSession: persistSession,
		StartedNewSession: newSession,
		Execution: execution);
}

static void WriteRuntimeTurnResult(RuntimeTurnCommandResult result, bool asJson, bool includeEvents)
{
	if (asJson)
	{
		Console.WriteLine(JsonSerializer.Serialize(new
		{
			groupFolder = result.GroupFolder,
			chatJid = result.ChatJid,
			requestedSessionId = result.RequestedSessionId,
			storedSessionId = result.StoredSessionId,
			effectiveSessionId = result.EffectiveSessionId,
			startedNewSession = result.StartedNewSession,
			persistSession = result.PersistSession,
			succeeded = result.Execution.Succeeded,
			newSessionId = result.Execution.NewSessionId,
			result = result.Execution.Result,
			error = result.Execution.Error,
			events = includeEvents
				? result.Execution.Events.Select(streamEvent => new
				{
					eventType = streamEvent.EventType,
					text = streamEvent.Text,
					newSessionId = streamEvent.NewSessionId,
						occurredAt = streamEvent.OccurredAt,
				})
				: null,
		}));
		return;
	}

	Console.WriteLine("runtime turn");
	Console.WriteLine($"groupFolder: {result.GroupFolder}");
	Console.WriteLine($"chatJid: {result.ChatJid}");
	Console.WriteLine($"requestedSessionId: {result.RequestedSessionId ?? "(none)"}");
	Console.WriteLine($"storedSessionId: {result.StoredSessionId ?? "(none)"}");
	Console.WriteLine($"effectiveSessionId: {result.EffectiveSessionId ?? "(none)"}");
	Console.WriteLine($"startedNewSession: {result.StartedNewSession}");
	Console.WriteLine($"persistSession: {result.PersistSession}");
	Console.WriteLine($"succeeded: {result.Execution.Succeeded}");
	Console.WriteLine($"newSessionId: {result.Execution.NewSessionId ?? "(none)"}");
	if (!string.IsNullOrWhiteSpace(result.Execution.Result))
	{
		Console.WriteLine("result:");
		Console.WriteLine(result.Execution.Result);
	}

	if (!string.IsNullOrWhiteSpace(result.Execution.Error))
	{
		Console.WriteLine("error:");
		Console.WriteLine(result.Execution.Error);
	}
}

static void EmitRuntimeStreamEvent(AgentStreamEvent streamEvent)
{
	var timestamp = streamEvent.OccurredAt.ToString("O");
	var sessionSegment = string.IsNullOrWhiteSpace(streamEvent.NewSessionId)
		? string.Empty
		: $" session={streamEvent.NewSessionId}";
	var text = string.IsNullOrWhiteSpace(streamEvent.Text) ? string.Empty : $" {streamEvent.Text}";
	Console.WriteLine($"[{timestamp}] {streamEvent.EventType}{sessionSegment}{text}");
}

static async Task<RuntimeStatusSnapshot> BuildRuntimeStatusSnapshotAsync(
	string rootPath,
	INetbotStore store,
	string groupFolder = "main",
	CancellationToken cancellationToken = default)
{
	var sessions = await store.GetAllSessionsAsync(cancellationToken);
	var sessionRoot = Path.Combine(rootPath, "data", "sessions");
	var sessionDirectoryCount = Directory.Exists(sessionRoot)
		? Directory.EnumerateDirectories(sessionRoot).Count()
		: 0;
	var configResolver = new ContainerExecutionConfigResolver(rootPath, store);
	var config = await configResolver.ResolveAsync(groupFolder, cancellationToken);
	var selectionPolicy = new DeterministicRuntimeSelectionPolicy();
	var selection = selectionPolicy.Select(
		new AgentRunRequest(groupFolder, $"{groupFolder}@status", "status", null),
		new RuntimeSelectionContext(config.Runtime.BotRuntimeImage, config.Runtime.Engine));
	var fallbackProfile = RuntimeCapabilityProfileFactory.Build(config.Runtime.Engine, config.Runtime.PermissionPolicy);
	RuntimeBridgeInspectionResult? bridge = null;
	if (!TryGetAgentRuntimeConfigurationError(out _)
		&& selection.RunInBotContainer
		&& !string.IsNullOrWhiteSpace(selection.BotRuntimeImage))
	{
		var hostMountPolicy = IsContainerGuardEnabled()
			? new HostMountAllowlistPolicy(HostMountAllowlistPolicy.GetDefaultPath())
			: null;
		var processRunner = new ProcessContainerRunner(hostMountPolicy);
		var linuxRunner = new LinuxContainerRunner(processRunner);
		var imageManager = new ContainerImageManager();
		var inspector = new RuntimeBridgeInspector(rootPath, linuxRunner, imageManager);
		bridge = await inspector.InspectAsync(groupFolder, config, selection, cancellationToken);
	}

	var effectiveEngine = bridge?.Engine ?? config.Runtime.Engine ?? selection.Engine.ToString();
	var effectiveBridgeMode = bridge?.BridgeMode ?? selection.BridgeMode;
	var effectiveModel = bridge?.Model ?? config.Runtime.Model;
	var credentialMode = bridge?.CredentialMode ?? GetRuntimeCredentialMode();
	var credentialStatus = bridge?.CredentialStatus ?? GetRuntimeCredentialStatus();
	var sessionDirectory = bridge?.SessionDirectory ?? Path.Combine(rootPath, "data", "sessions", groupFolder);
	var directTools = bridge?.DirectTools ?? fallbackProfile.DirectTools;
	var permissions = bridge?.Permissions ?? fallbackProfile.Permissions;
	var toolMode = directTools.Count > 0 ? "direct" : "none";

	return new RuntimeStatusSnapshot(
		GroupFolder: groupFolder,
		Configured: IsAgentRuntimeConfigured(),
		ConfigValid: IsAgentRuntimeConfigurationValid(),
		Ready: bridge?.Ready ?? IsAgentRuntimeReady(),
		Engine: effectiveEngine,
		BridgeMode: effectiveBridgeMode,
		Model: effectiveModel,
		ReasoningEffort: config.Runtime.ReasoningEffort,
		ToolMode: toolMode,
		DirectTools: directTools,
		Permissions: permissions,
		AuthPath: credentialMode,
		CredentialStatus: credentialStatus,
		BotRuntimeImage: config.Runtime.BotRuntimeImage,
		ContainerImageConfigured: IsContainerImageConfigured(),
		ContainerGuardMode: IsContainerGuardEnabled() ? "on" : "off",
		RuntimeSessionDirectory: sessionDirectory,
		BridgeCapabilitySource: bridge?.CapabilitySource ?? "host-fallback",
		BridgeCapabilities: bridge?.Capabilities ?? Array.Empty<string>(),
		BridgeSupported: bridge?.Supported ?? selection.RunInBotContainer,
		BridgeHealthError: bridge?.HealthError,
		StoredSessionCount: sessions.Count,
		SessionDirectoryCount: sessionDirectoryCount,
		ConfigError: GetAgentRuntimeConfigurationError());
}

static void EnsureAgentRuntimeConfiguredForRun()
{
	if (TryGetAgentRuntimeConfigurationError(out var errorMessage))
	{
		throw new InvalidOperationException(
			$"Agent runtime is required for this operation. Configure NETBOT_BOT_CONTAINER_IMAGE and runtime credentials. {errorMessage}");
	}
}

static bool IsAgentRuntimeConfigured()
{
	return !TryGetAgentRuntimeConfigurationError(out _);
}

static bool IsContainerImageConfigured()
{
	if (!IsContainerGuardEnabled())
	{
		return true;
	}

	return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("NETBOT_CONTAINER_IMAGE"));
}

static bool IsAgentRuntimeConfigurationValid()
{
	return !TryGetAgentRuntimeConfigurationError(out _);
}

static bool IsAgentRuntimeReady()
{
	return !TryGetAgentRuntimeConfigurationError(out _);
}

static string? GetAgentRuntimeConfigurationError()
{
	return TryGetAgentRuntimeConfigurationError(out var errorMessage) ? errorMessage : null;
}

static bool TryGetAgentRuntimeConfigurationError(out string? errorMessage)
{
	errorMessage = null;
	var botRuntimeImage = Environment.GetEnvironmentVariable("NETBOT_BOT_CONTAINER_IMAGE");

	if (string.IsNullOrWhiteSpace(botRuntimeImage))
	{
		errorMessage = "NETBOT_BOT_CONTAINER_IMAGE is not set.";
		return true;
	}

	if (!HasAnyRuntimeCredential())
	{
		errorMessage = "Set one of COPILOT_GITHUB_TOKEN, GH_TOKEN, GITHUB_TOKEN, OPENAI_API_KEY, AZURE_OPENAI_API_KEY, or ANTHROPIC_API_KEY.";
		return true;
	}

	if (TryGetRuntimeCredentialValidationError(out var runtimeCredentialError))
	{
		errorMessage = runtimeCredentialError;
		return true;
	}

	if (IsContainerGuardEnabled())
	{
		var containerImage = Environment.GetEnvironmentVariable("NETBOT_CONTAINER_IMAGE");
		if (string.IsNullOrWhiteSpace(containerImage))
		{
			errorMessage = "NETBOT_CONTAINER_IMAGE is not set.";
			return true;
		}
	}

	return false;
}

static bool HasAnyRuntimeCredential()
{
	return RuntimeCredentialResolver.HasAnyRuntimeCredential();
}

static bool TryGetRuntimeCredentialValidationError(out string? errorMessage)
{
	return RuntimeCredentialResolver.TryGetRuntimeCredentialValidationError(out errorMessage);
}

static string GetRuntimeCredentialMode()
{
	return RuntimeCredentialResolver.GetRuntimeCredentialMode();
}

static string GetRuntimeCredentialStatus()
{
	return RuntimeCredentialResolver.GetRuntimeCredentialStatus();
}

static bool IsContainerGuardEnabled()
{
	var mode = Environment.GetEnvironmentVariable("NETBOT_CONTAINER_GUARD_MODE");
	return !string.Equals(mode, "off", StringComparison.OrdinalIgnoreCase);
}

static bool HasWriteAccess(string directory)
{
	try
	{
		var probePath = Path.Combine(directory, $".netbot-write-probe-{Guid.NewGuid():N}");
		File.WriteAllText(probePath, string.Empty);
		File.Delete(probePath);
		return true;
	}
	catch
	{
		return false;
	}
}

static void LogInfo(string eventName, IReadOnlyDictionary<string, object?>? fields = null)
{
	WriteLog("info", eventName, fields, null);
}

static void LogError(string eventName, Exception exception, IReadOnlyDictionary<string, object?>? fields = null)
{
	WriteLog("error", eventName, fields, exception);
}

static void WriteLog(string level, string eventName, IReadOnlyDictionary<string, object?>? fields, Exception? exception)
{
	var payload = new Dictionary<string, object?>
	{
		["timestamp"] = DateTimeOffset.UtcNow,
		["level"] = level,
		["event"] = eventName
	};

	if (fields is not null)
	{
		foreach (var (key, value) in fields)
		{
			payload[key] = value;
		}
	}

	if (exception is not null)
	{
		payload["error"] = exception.Message;
		payload["errorType"] = exception.GetType().FullName;
	}

	Console.Error.WriteLine(JsonSerializer.Serialize(payload));
}

static async Task HandleGroupsAsync(string rootPath, string[] args)
{
	var action = args.FirstOrDefault()?.ToLowerInvariant() ?? "list";
	var asJson = args.Any(value => string.Equals(value, "--json", StringComparison.OrdinalIgnoreCase));
	var options = ParseOptions(args.Skip(1).ToArray());

	var store = new SqliteNetbotStore(rootPath);
	await store.InitializeAsync();

	switch (action)
	{
		case "list":
		{
			var groups = await store.GetAllRegisteredGroupsAsync();
			if (asJson)
			{
				Console.WriteLine(JsonSerializer.Serialize(groups));
				return;
			}

			Console.WriteLine("registered groups");
			foreach (var (jid, group) in groups)
			{
				Console.WriteLine($"- {jid} => folder={group.Folder}, trigger={group.TriggerPattern}, requiresTrigger={group.RequiresTrigger}");
			}

			return;
		}

		case "register":
		{
			if (!options.TryGetValue("jid", out var jid)
				|| !options.TryGetValue("name", out var name)
				|| !options.TryGetValue("folder", out var folder)
				|| !options.TryGetValue("trigger", out var trigger))
			{
				throw new InvalidOperationException("groups register requires --jid, --name, --folder, and --trigger");
			}

			var requiresTrigger = !options.TryGetValue("requires-trigger", out var requiresTriggerRaw)
				|| !string.Equals(requiresTriggerRaw, "false", StringComparison.OrdinalIgnoreCase);

			// --allow-from accepts comma-separated sender IDs; * = allow all; omit = unrestricted
			IReadOnlyList<string>? allowFrom = null;
			if (options.TryGetValue("allow-from", out var allowFromRaw) && !string.IsNullOrWhiteSpace(allowFromRaw))
			{
				allowFrom = allowFromRaw
					.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
					.ToList();
			}

			await store.SetRegisteredGroupAsync(jid, new RegisteredGroup(
				Name: name,
				Folder: folder,
				TriggerPattern: trigger,
				AddedAt: DateTimeOffset.UtcNow,
				RequiresTrigger: requiresTrigger,
				ContainerConfigJson: null,
				AllowFrom: allowFrom));

			await EnsureGroupRuntimeFoldersAsync(rootPath, folder);

			Console.WriteLine($"registered group {jid}");
			return;
		}

		case "runtime":
		{
			var subAction = args.ElementAtOrDefault(1)?.ToLowerInvariant() ?? "show";
			var subOptions = ParseOptions(args.Skip(2).ToArray());
			var groupEntry = await FindRegisteredGroupAsync(store, subOptions);
			var resolver = new ContainerExecutionConfigResolver(rootPath, store);

			switch (subAction)
			{
				case "show":
				{
					var overrides = ContainerExecutionConfig.ParseOverrides(groupEntry.Group.ContainerConfigJson);
					var effective = await resolver.ResolveAsync(groupEntry.Group.Folder);
					var payload = new
					{
						jid = groupEntry.Jid,
						folder = groupEntry.Group.Folder,
						overrideRuntime = overrides?.Runtime,
						effectiveRuntime = new
						{
							engine = effective.Runtime.Engine,
							model = effective.Runtime.Model,
							botRuntimeImage = effective.Runtime.BotRuntimeImage,
							reasoningEffort = effective.Runtime.ReasoningEffort,
							permissions = effective.Runtime.PermissionPolicy,
						}
					};

					if (asJson)
					{
						Console.WriteLine(JsonSerializer.Serialize(payload, new JsonSerializerOptions
						{
							PropertyNamingPolicy = JsonNamingPolicy.CamelCase
						}));
					}
					else
					{
						Console.WriteLine($"runtime config for {groupEntry.Jid} ({groupEntry.Group.Folder})");
						Console.WriteLine($"override.engine: {overrides?.Runtime?.Engine ?? "(none)"}");
						Console.WriteLine($"override.model: {overrides?.Runtime?.Model ?? "(none)"}");
						Console.WriteLine($"override.botRuntimeImage: {overrides?.Runtime?.BotRuntimeImage ?? "(none)"}");
						Console.WriteLine($"override.reasoningEffort: {FormatConfiguredReasoningOverride(overrides?.Runtime?.ReasoningEffort)}");
						Console.WriteLine($"override.permissions: {FormatAllowedPermissions(overrides?.Runtime?.Permissions)}");
						Console.WriteLine($"effective.engine: {effective.Runtime.Engine ?? "(none)"}");
						Console.WriteLine($"effective.model: {effective.Runtime.Model ?? "(none)"}");
						Console.WriteLine($"effective.botRuntimeImage: {effective.Runtime.BotRuntimeImage ?? "(none)"}");
						Console.WriteLine($"effective.reasoningEffort: {FormatReasoningEffort(effective.Runtime.ReasoningEffort)}");
						Console.WriteLine($"effective.permissions: {FormatResolvedPermissions(effective.Runtime.PermissionPolicy)}");
					}

					return;
				}

				case "set":
				{
					var clear = subOptions.ContainsKey("clear");
					string? normalizedThinking = null;
					var hasThinkingOption = subOptions.TryGetValue("thinking", out var thinking)
						|| subOptions.TryGetValue("reasoning-effort", out thinking);
					var hasSetValue = subOptions.TryGetValue("engine", out var engine)
						|| subOptions.TryGetValue("model", out var model)
						|| subOptions.TryGetValue("bot-runtime-image", out var botRuntimeImage)
						|| hasThinkingOption
						|| HasRuntimePermissionOption(subOptions);

					if (!clear && !hasSetValue)
					{
						throw new InvalidOperationException("groups runtime set requires --engine, --model, --bot-runtime-image, --thinking, or --clear");
					}

					if (hasThinkingOption && !TryNormalizeReasoningEffortOption(thinking, out normalizedThinking))
					{
						throw new InvalidOperationException("--thinking must be one of low, medium, high, off, default, or auto");
					}

					var current = ContainerExecutionConfig.ParseOverrides(groupEntry.Group.ContainerConfigJson)
						?? new ContainerExecutionOverrides(null, null, null, null);
					var runtimeOverrides = clear
						? null
						: new RuntimeExecutionOverrides(
							Engine: subOptions.TryGetValue("engine", out engine) ? engine : current.Runtime?.Engine,
							Model: subOptions.TryGetValue("model", out model) ? model : current.Runtime?.Model,
							BotRuntimeImage: subOptions.TryGetValue("bot-runtime-image", out botRuntimeImage) ? botRuntimeImage : current.Runtime?.BotRuntimeImage,
							ReasoningEffort: hasThinkingOption ? (normalizedThinking ?? "off") : current.Runtime?.ReasoningEffort,
							Permissions: MergeRuntimePermissionOverrides(current.Runtime?.Permissions, subOptions),
							Tools: current.Runtime?.Tools,
							Channels: current.Runtime?.Channels);

					var updatedOverrides = current with { Runtime = runtimeOverrides };
					var updatedGroup = groupEntry.Group with
					{
						ContainerConfigJson = SerializeContainerConfigOverrides(updatedOverrides)
					};

					await store.SetRegisteredGroupAsync(groupEntry.Jid, updatedGroup);
					Console.WriteLine($"updated runtime config for {groupEntry.Jid}");
					return;
				}

				default:
					throw new InvalidOperationException($"Unknown runtime action '{subAction}'. Supported: show, set");
			}
		}

		case "allowlist":
		{
			var subAction = args.ElementAtOrDefault(1)?.ToLowerInvariant() ?? "show";
			var subOptions = ParseOptions(args.Skip(2).ToArray());

			if (!subOptions.TryGetValue("jid", out var jid))
			{
				throw new InvalidOperationException("groups allowlist requires --jid");
			}

			var groups = await store.GetAllRegisteredGroupsAsync();
			if (!groups.TryGetValue(jid, out var group))
			{
				throw new InvalidOperationException($"No registered group found for jid '{jid}'");
			}

			switch (subAction)
			{
				case "show":
				{
					if (group.AllowFrom is null)
					{
						Console.WriteLine($"allowlist for {jid}: unrestricted (no allowFrom set)");
					}
					else if (group.AllowFrom.Count == 0)
					{
						Console.WriteLine($"allowlist for {jid}: block all (empty list)");
					}
					else
					{
						Console.WriteLine($"allowlist for {jid}:");
						foreach (var id in group.AllowFrom)
						{
							Console.WriteLine($"  - {id}");
						}
					}
					return;
				}

				case "add":
				{
					if (!subOptions.TryGetValue("sender", out var sender))
					{
						throw new InvalidOperationException("groups allowlist add requires --sender");
					}

					var current = group.AllowFrom?.ToList() ?? [];
					if (!current.Contains(sender, StringComparer.OrdinalIgnoreCase))
					{
						current.Add(sender);
					}

					await store.SetRegisteredGroupAsync(jid, group with { AllowFrom = current });
					Console.WriteLine($"added '{sender}' to allowlist for {jid}");
					return;
				}

				case "remove":
				{
					if (!subOptions.TryGetValue("sender", out var sender))
					{
						throw new InvalidOperationException("groups allowlist remove requires --sender");
					}

					var current = group.AllowFrom?.ToList() ?? [];
					current.RemoveAll(s => string.Equals(s, sender, StringComparison.OrdinalIgnoreCase));
					var updated = current.Count == 0 && group.AllowFrom is null ? null : (IReadOnlyList<string>?)current;
					await store.SetRegisteredGroupAsync(jid, group with { AllowFrom = updated });
					Console.WriteLine($"removed '{sender}' from allowlist for {jid}");
					return;
				}

				case "clear":
				{
					await store.SetRegisteredGroupAsync(jid, group with { AllowFrom = null });
					Console.WriteLine($"allowlist cleared for {jid} (now unrestricted)");
					return;
				}

				default:
					throw new InvalidOperationException($"Unknown allowlist action '{subAction}'. Supported: show, add, remove, clear");
			}
		}

		default:
			throw new InvalidOperationException($"Unknown groups action '{action}'. Supported: list, register, runtime, allowlist");
	}
}

static async Task<(string Jid, RegisteredGroup Group)> FindRegisteredGroupAsync(
	INetbotStore store,
	IReadOnlyDictionary<string, string> options,
	CancellationToken cancellationToken = default)
{
	var groups = await store.GetAllRegisteredGroupsAsync(cancellationToken);
	if (options.TryGetValue("jid", out var jid))
	{
		if (groups.TryGetValue(jid, out var byJid))
		{
			return (jid, byJid);
		}

		throw new InvalidOperationException($"No registered group found for jid '{jid}'");
	}

	if (options.TryGetValue("folder", out var folder))
	{
		foreach (var pair in groups)
		{
			if (string.Equals(pair.Value.Folder, folder, StringComparison.Ordinal))
			{
				return (pair.Key, pair.Value);
			}
		}

		throw new InvalidOperationException($"No registered group found for folder '{folder}'");
	}

	throw new InvalidOperationException("Expected --jid or --folder");
}

static string? SerializeContainerConfigOverrides(ContainerExecutionOverrides overrides)
{
	if (overrides.ContainerGuard is null
		&& overrides.SkillExecution is null
		&& overrides.Container is null
		&& overrides.Runtime is null)
	{
		return null;
	}

	return JsonSerializer.Serialize(overrides, new JsonSerializerOptions
	{
		PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
		DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
	});
}

static bool HasRuntimePermissionOption(IReadOnlyDictionary<string, string> options)
{
	return options.ContainsKey("allow-read")
		|| options.ContainsKey("allow-write")
		|| options.ContainsKey("allow-shell")
		|| options.ContainsKey("allow-url")
		|| options.ContainsKey("allow-mcp")
		|| options.ContainsKey("allow-custom-tools");
}

static netbot.App.RuntimePermissionOverrides? MergeRuntimePermissionOverrides(
	netbot.App.RuntimePermissionOverrides? current,
	IReadOnlyDictionary<string, string> options)
{
	var allowRead = ReadOptionalBoolOption(options, "allow-read") ?? current?.AllowRead;
	var allowWrite = ReadOptionalBoolOption(options, "allow-write") ?? current?.AllowWrite;
	var allowShell = ReadOptionalBoolOption(options, "allow-shell") ?? current?.AllowShell;
	var allowUrl = ReadOptionalBoolOption(options, "allow-url") ?? current?.AllowUrl;
	var allowMcp = ReadOptionalBoolOption(options, "allow-mcp") ?? current?.AllowMcp;
	var allowCustomTools = ReadOptionalBoolOption(options, "allow-custom-tools") ?? current?.AllowCustomTools;

	if (allowRead is null
		&& allowWrite is null
		&& allowShell is null
		&& allowUrl is null
		&& allowMcp is null
		&& allowCustomTools is null)
	{
		return current;
	}

	return new netbot.App.RuntimePermissionOverrides(
		AllowRead: allowRead,
		AllowWrite: allowWrite,
		AllowShell: allowShell,
		AllowUrl: allowUrl,
		AllowMcp: allowMcp,
		AllowCustomTools: allowCustomTools);
}

static bool? ReadOptionalBoolOption(IReadOnlyDictionary<string, string> options, string key)
{
	if (!options.TryGetValue(key, out var value))
	{
		return null;
	}

	if (string.IsNullOrWhiteSpace(value))
	{
		return true;
	}

	return value.Trim().ToLowerInvariant() switch
	{
		"true" or "1" or "yes" or "on" => true,
		"false" or "0" or "no" or "off" => false,
		_ => throw new InvalidOperationException($"Invalid boolean value '{value}' for --{key}."),
	};
}

static bool TryNormalizeReasoningEffortOption(string? value, out string? normalized)
{
	normalized = ContainerExecutionConfig.NormalizeReasoningEffort(value);
	if (normalized is not null)
	{
		return true;
	}

	if (string.IsNullOrWhiteSpace(value))
	{
		return false;
	}

	var trimmed = value.Trim().ToLowerInvariant();
	return trimmed is "off" or "default" or "auto" or "none";
}

static string FormatReasoningEffort(string? value)
{
	return ContainerExecutionConfig.NormalizeReasoningEffort(value) ?? "(none)";
}

static string FormatConfiguredReasoningOverride(string? value)
{
	return string.IsNullOrWhiteSpace(value) ? "(none)" : value.Trim().ToLowerInvariant();
}

static string FormatAllowedPermissions(netbot.App.RuntimePermissionOverrides? permissions)
{
	if (permissions is null)
	{
		return "(none)";
	}

	var names = new List<string>();
	AppendPermissionOverride(names, RuntimePermissionKinds.Read, permissions.AllowRead);
	AppendPermissionOverride(names, RuntimePermissionKinds.Write, permissions.AllowWrite);
	AppendPermissionOverride(names, RuntimePermissionKinds.Shell, permissions.AllowShell);
	AppendPermissionOverride(names, RuntimePermissionKinds.Url, permissions.AllowUrl);
	AppendPermissionOverride(names, RuntimePermissionKinds.Mcp, permissions.AllowMcp);
	AppendPermissionOverride(names, RuntimePermissionKinds.CustomTool, permissions.AllowCustomTools);
	return names.Count == 0 ? "(none)" : string.Join(", ", names);
}

static string FormatResolvedPermissions(RuntimePermissionPolicy permissions)
{
	var names = permissions.AllowedPermissionKinds();
	return names.Count == 0 ? "(none)" : string.Join(", ", names);
}

static string FormatEffectivePermissions(IReadOnlyDictionary<string, bool> permissions)
{
	var names = permissions
		.OrderBy(pair => pair.Key, StringComparer.Ordinal)
		.Select(pair => $"{pair.Key}={(pair.Value ? "allow" : "deny")}")
		.ToArray();
	return names.Length == 0 ? "(none)" : string.Join(", ", names);
}

static void AppendPermissionOverride(List<string> names, string kind, bool? allowed)
{
	if (allowed is null)
	{
		return;
	}

	names.Add($"{kind}={(allowed.Value ? "allow" : "deny")}");
}

static async Task HandleTasksAsync(string rootPath, string[] args)
{
	var action = args.FirstOrDefault()?.ToLowerInvariant() ?? "list";
	var asJson = args.Any(value => string.Equals(value, "--json", StringComparison.OrdinalIgnoreCase));
	var options = ParseOptions(args.Skip(1).ToArray());

	var store = new SqliteNetbotStore(rootPath);
	await store.InitializeAsync();

	switch (action)
	{
		case "list":
		{
			var tasks = await store.GetAllTasksAsync();
			if (asJson)
			{
				Console.WriteLine(JsonSerializer.Serialize(tasks));
				return;
			}

			Console.WriteLine("tasks");
			foreach (var task in tasks)
			{
				Console.WriteLine($"- {task.Id} [{task.Status}] {task.ScheduleType}:{task.ScheduleValue} => {task.ChatJid}");
			}

			return;
		}

		case "pause":
			await UpdateTaskStatusAsync(store, options, "paused");
			return;

		case "resume":
			await UpdateTaskStatusAsync(store, options, "active");
			return;

		case "cancel":
		{
			var taskId = RequireOption(options, "id");
			await store.DeleteTaskAsync(taskId);
			Console.WriteLine($"cancelled task {taskId}");
			return;
		}

		default:
			throw new InvalidOperationException($"Unknown tasks action '{action}'. Supported: list, pause, resume, cancel");
	}
}

static async Task HandleSendAsync(string rootPath, string[] args)
{
	var options = ParseOptions(args);
	var jid = RequireOption(options, "jid");
	var text = RequireOption(options, "text");

	var channel = new WhatsAppChannel();
	await channel.ConnectAsync();
	try
	{
		await channel.SendMessageAsync(jid, text);
		Console.WriteLine($"sent message to {jid}");
	}
	finally
	{
		await channel.DisconnectAsync();
	}
}

static async Task HandleScheduleAsync(string rootPath, string[] args)
{
	var options = ParseOptions(args);
	var groupFolder = RequireOption(options, "group-folder");
	var chatJid = RequireOption(options, "chat-jid");
	var prompt = RequireOption(options, "prompt");
	var scheduleType = RequireOption(options, "type");
	var scheduleValue = RequireOption(options, "value");
	var contextMode = options.TryGetValue("context-mode", out var mode) && string.Equals(mode, "group", StringComparison.OrdinalIgnoreCase)
		? "group"
		: "isolated";

	if (!TryComputeNextRun(scheduleType, scheduleValue, out var nextRun) || nextRun is null)
	{
		throw new InvalidOperationException("Invalid schedule options. Use --type cron|interval|once with a valid --value.");
	}

	var store = new SqliteNetbotStore(rootPath);
	await store.InitializeAsync();

	var taskId = $"task-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}-{Guid.NewGuid():N}";
	if (taskId.Length > 30)
	{
		taskId = taskId[..30];
	}

	await store.CreateTaskAsync(new ScheduledTask(
		Id: taskId,
		GroupFolder: groupFolder,
		ChatJid: chatJid,
		Prompt: prompt,
		ScheduleType: scheduleType,
		ScheduleValue: scheduleValue,
		ContextMode: contextMode,
		NextRun: nextRun,
		LastRun: null,
		LastResult: null,
		Status: "active",
		CreatedAt: DateTimeOffset.UtcNow));

	Console.WriteLine($"scheduled task {taskId} for {chatJid}");
}

static async Task HandleAgentsAsync(string rootPath, string[] args)
{
	var action = args.FirstOrDefault()?.ToLowerInvariant() ?? "list";
	var asJson = args.Any(value => string.Equals(value, "--json", StringComparison.OrdinalIgnoreCase));
	var options = ParseOptions(args.Skip(1).ToArray());

	var store = new SqliteNetbotStore(rootPath);
	await store.InitializeAsync();

	switch (action)
	{
		case "list":
		{
			var groups = await store.GetAllRegisteredGroupsAsync();
			// Named agents are registered with AgentSessionId == "named-agent"; sub-agents use GUIDs
			var agents = groups
				.Where(kv => string.Equals(kv.Value.AgentSessionId, "named-agent", StringComparison.Ordinal))
				.Select(kv => new
				{
					jid = kv.Key,
					name = kv.Value.Name,
					folder = kv.Value.Folder
				})
				.ToList();

			if (asJson)
			{
				Console.WriteLine(JsonSerializer.Serialize(agents));
				return;
			}

			if (agents.Count == 0)
			{
				Console.WriteLine("no named agents registered");
				return;
			}

			Console.WriteLine("named agents");
			foreach (var agent in agents)
			{
				Console.WriteLine($"  {agent.name} (folder={agent.folder}, jid={agent.jid})");
			}
			return;
		}

		case "add":
		{
			if (!options.TryGetValue("name", out var name) || string.IsNullOrWhiteSpace(name))
				throw new InvalidOperationException("agents add requires --name");

			var folder = options.TryGetValue("folder", out var f) && !string.IsNullOrWhiteSpace(f)
				? f
				: $"agent-{name.ToLowerInvariant().Replace(' ', '-').Replace('_', '-')}";

			var persona = options.TryGetValue("persona", out var p) ? p : null;

			// JID uses the folder name directly (folder already has "agent-" prefix)
			var jid = $"{folder}@netbot-agent";

			// Check for existing registration
			var existing = await store.GetAllRegisteredGroupsAsync();
			if (existing.ContainsKey(jid))
				throw new InvalidOperationException($"Agent '{name}' already registered (jid={jid}). Use agents delete first.");

			// Register as non-ephemeral group; use AgentSessionId column as a flag/marker
			await store.SetRegisteredGroupAsync(jid, new RegisteredGroup(
				Name: name,
				Folder: folder,
				TriggerPattern: ".*",
				AddedAt: DateTimeOffset.UtcNow,
				RequiresTrigger: false,
				ContainerConfigJson: null,
				AllowFrom: null,
				ParentFolder: null,
				IsEphemeral: false,
				AgentSessionId: "named-agent",
				AgentId: folder));

			// Create runtime directories and seed default workspace files (EnsureGroupRuntimeFoldersAsync calls SeedGroupWorkspaceAsync internally)
			await EnsureGroupRuntimeFoldersAsync(rootPath, folder);

			if (!string.IsNullOrWhiteSpace(persona))
			{
				var soulPath = Path.Combine(rootPath, "groups", folder, "SOUL.md");
				File.WriteAllText(soulPath,
					$"# SOUL.md — {name}\n\n{persona}\n",
					System.Text.Encoding.UTF8);
			}

			if (asJson)
				Console.WriteLine(JsonSerializer.Serialize(new { ok = true, name, folder, jid }));
			else
				Console.WriteLine($"registered named agent '{name}' (folder={folder}, jid={jid})");
			return;
		}

		case "delete":
		{
			if (!options.TryGetValue("name", out var name) || string.IsNullOrWhiteSpace(name))
				throw new InvalidOperationException("agents delete requires --name");

			var folder = $"agent-{name.ToLowerInvariant().Replace(' ', '-').Replace('_', '-')}";
			if (options.TryGetValue("folder", out var f) && !string.IsNullOrWhiteSpace(f))
				folder = f;

			var jid = $"{folder}@netbot-agent";

			var groups = await store.GetAllRegisteredGroupsAsync();
			if (!groups.ContainsKey(jid))
				throw new InvalidOperationException($"No named agent found with jid '{jid}'.");

			await store.DeleteRegisteredGroupAsync(jid);

			if (asJson)
				Console.WriteLine(JsonSerializer.Serialize(new { ok = true, name, folder, jid }));
			else
				Console.WriteLine($"deleted named agent '{name}' (folder={folder})");
			return;
		}

		default:
			throw new InvalidOperationException($"Unknown agents action '{action}'. Supported: list, add, delete");
	}
}

static async Task HandleSkillsAsync(string rootPath, string[] args)
{
	var action = args.FirstOrDefault()?.ToLowerInvariant() ?? "list";
	var asJson = args.Any(value => string.Equals(value, "--json", StringComparison.OrdinalIgnoreCase));
	var options = ParseOptions(args.Skip(1).ToArray());

	switch (action)
	{
		case "list":
		{
			var groupFolder = options.TryGetValue("group-folder", out var groupValue) && !string.IsNullOrWhiteSpace(groupValue)
				? groupValue
				: null;
			var skills = await SkillDefinitionLoader.LoadValidDefinitionsAsync(rootPath, groupFolder);
			if (asJson)
			{
				Console.WriteLine(JsonSerializer.Serialize(skills.Select(ToSkillSummary)));
				return;
			}

			Console.WriteLine("skills");
			foreach (var skill in skills.OrderBy(value => value.Name, StringComparer.OrdinalIgnoreCase))
			{
				if (skill.Runtime is null || string.IsNullOrWhiteSpace(skill.EntryPoint))
				{
					Console.WriteLine($"- {skill.Name} [instructions] => {skill.DefinitionPath}");
				}
				else
				{
					Console.WriteLine($"- {skill.Name} [{skill.Runtime}] => {skill.EntryPoint}");
				}
			}

			return;
		}

		case "doctor":
		{
			var checks = await RunSkillRuntimeChecksAsync();
			if (asJson)
			{
				Console.WriteLine(JsonSerializer.Serialize(checks));
				return;
			}

			Console.WriteLine("skill runtime checks");
			foreach (var check in checks.OrderBy(value => value.Runtime.ToString()))
			{
				Console.WriteLine($"- {check.Runtime}: {(check.Available ? "ok" : "missing")} ({check.Command}) {check.Message}");
			}

			return;
		}

		case "run":
		{
			var name = RequireOption(options, "name");
			var input = options.TryGetValue("input", out var value) ? value : string.Empty;
			var groupFolder = options.TryGetValue("group-folder", out var groupValue) && !string.IsNullOrWhiteSpace(groupValue)
				? groupValue
				: "main";
			var skills = await SkillDefinitionLoader.LoadValidDefinitionsAsync(rootPath, groupFolder);
			var skill = skills.FirstOrDefault(candidate => string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase));
			if (skill is null)
			{
				throw new InvalidOperationException($"Skill '{name}' was not found. Add a skill definition under skills/*.json or skills/**/SKILL.md.");
			}

			if (skill.Runtime is null || string.IsNullOrWhiteSpace(skill.EntryPoint) || string.IsNullOrWhiteSpace(skill.WorkingDirectory))
			{
				throw new InvalidOperationException($"Skill '{name}' is instruction-only and has no executable runtime entry point.");
			}

			var store = new SqliteNetbotStore(rootPath);
			await store.InitializeAsync(CancellationToken.None);
			var containerConfigResolver = new ContainerExecutionConfigResolver(rootPath, store);
			var engine = CreateSkillExecutionEngine(rootPath, containerConfigResolver);
			var result = await engine.ExecuteSkillAsync(
				new SkillExecutionRequest(
					SkillName: skill.Name,
					Script: new SkillScript(
						Name: skill.Name,
						Runtime: skill.Runtime.Value,
						EntryPoint: skill.EntryPoint,
						WorkingDirectory: skill.WorkingDirectory,
						Environment: skill.Environment,
						Arguments: skill.Arguments),
					Input: input,
					GroupFolder: groupFolder,
					CorrelationId: $"skill-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}",
					Timeout: skill.Timeout),
				CancellationToken.None);

			if (asJson)
			{
				Console.WriteLine(JsonSerializer.Serialize(result));
			}
			else
			{
				Console.WriteLine($"skill run: {skill.Name}");
				Console.WriteLine($"runtime: {result.Runtime}");
				Console.WriteLine($"succeeded: {result.Succeeded}");
				Console.WriteLine($"durationMs: {(int)result.Duration.TotalMilliseconds}");
				if (!string.IsNullOrWhiteSpace(result.Output))
				{
					Console.WriteLine("output:");
					Console.WriteLine(result.Output);
				}

				if (!string.IsNullOrWhiteSpace(result.Error))
				{
					Console.WriteLine("error:");
					Console.WriteLine(result.Error);
				}
			}

			if (!result.Succeeded)
			{
				Environment.ExitCode = 1;
			}

			return;
		}

		case "validate":
		{
			var report = await SkillDefinitionLoader.ValidateAsync(rootPath);
			if (asJson)
			{
				Console.WriteLine(JsonSerializer.Serialize(report));
			}
			else
			{
				Console.WriteLine("skill manifest validation");
				Console.WriteLine($"- totalFiles: {report.TotalFiles}");
				Console.WriteLine($"- validFiles: {report.ValidFiles}");
				Console.WriteLine($"- invalidFiles: {report.InvalidFiles}");
				foreach (var issue in report.Issues)
				{
					Console.WriteLine($"  - [{issue.Code}] {issue.File}: {issue.Message}");
				}
			}

			if (report.InvalidFiles > 0)
			{
				Environment.ExitCode = 1;
			}

			return;
		}

		case "explain":
		{
			var input = RequireOption(options, "input");
			var augmentor = new AutoSkillPromptAugmentor(rootPath);
			var explanation = await augmentor.ExplainSkillSelectionAsync(input);

			if (asJson)
			{
				Console.WriteLine(JsonSerializer.Serialize(explanation));
				return;
			}

			Console.WriteLine("skill selection explain");
			Console.WriteLine($"- matched: {explanation.Matched}");
			Console.WriteLine($"- selectedSkill: {explanation.SelectedSkill ?? "(none)"}");
			Console.WriteLine($"- score: {explanation.Score}");
			Console.WriteLine($"- threshold: {explanation.Threshold}");
			if (explanation.MatchedTokens.Count > 0)
			{
				Console.WriteLine($"- matchedTokens: {string.Join(", ", explanation.MatchedTokens)}");
			}

			if (explanation.Candidates.Count > 0)
			{
				Console.WriteLine("- candidates:");
				foreach (var candidate in explanation.Candidates)
				{
					Console.WriteLine($"  - {candidate.Skill}: {candidate.Score}");
				}
			}

			return;
		}

		default:
			throw new InvalidOperationException("Unknown skills action. Supported: list, doctor, run, validate, explain");
	}
}

static ISkillExecutionEngine CreateSkillExecutionEngine(
	string rootPath,
	IContainerExecutionConfigResolver configResolver)
{
	var runtimes = new ISkillScriptRuntime[]
	{
		new DotNetSkillScriptRuntime(),
		new PythonSkillScriptRuntime(),
		new TypeScriptSkillScriptRuntime()
	};
	var hostEngine = new SkillExecutionEngine(runtimes);
	var hostMountPolicy = IsRunningInsideBotContainer()
		? null
		: new HostMountAllowlistPolicy(HostMountAllowlistPolicy.GetDefaultPath());
	var processRunner = new ProcessContainerRunner(hostMountPolicy);
	var linuxRunner = new LinuxContainerRunner(processRunner);
	var imageManager = new ContainerImageManager();
	var containerEngine = new ContainerizedSkillExecutionEngine(linuxRunner, imageManager);
	return new ConfigurableSkillExecutionEngine(hostEngine, containerEngine, configResolver);
}

static bool IsRunningInsideBotContainer()
{
	var value = Environment.GetEnvironmentVariable("NETBOT_BOT_CONTAINERIZED");
	return string.Equals(value, "1", StringComparison.OrdinalIgnoreCase)
		|| string.Equals(value, "true", StringComparison.OrdinalIgnoreCase);
}

static SkillSummary ToSkillSummary(SkillDefinitionLoader.SkillDefinition manifest)
{
	return new SkillSummary(
		manifest.Name,
		manifest.Description,
		manifest.Runtime,
		manifest.EntryPoint,
		manifest.WorkingDirectory,
		manifest.DefinitionPath,
		manifest.Source.ToString(),
		manifest.Timeout?.TotalSeconds);
}

static async Task<IReadOnlyList<SkillRuntimeCheck>> RunSkillRuntimeChecksAsync()
{
	var checks = new List<SkillRuntimeCheck>
	{
		await RunRuntimeCheckAsync(ScriptRuntimeKind.DotNet, "dotnet", ["--version"]),
		await RunRuntimeCheckAsync(ScriptRuntimeKind.Python, "python", ["--version"]),
		await RunRuntimeCheckAsync(ScriptRuntimeKind.TypeScript, "npx", ["--version"])
	};

	return checks;
}

static async Task<SkillRuntimeCheck> RunRuntimeCheckAsync(ScriptRuntimeKind runtime, string command, IReadOnlyList<string> arguments)
{
	var startInfo = new ProcessStartInfo
	{
		FileName = command,
		RedirectStandardOutput = true,
		RedirectStandardError = true,
		UseShellExecute = false,
		CreateNoWindow = true
	};

	foreach (var argument in arguments)
	{
		startInfo.ArgumentList.Add(argument);
	}

	try
	{
		using var process = Process.Start(startInfo);
		if (process is null)
		{
			return new SkillRuntimeCheck(runtime, command, false, "Failed to start process.");
		}

		using var timeoutCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
		var stdOutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
		var stdErrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
		await process.WaitForExitAsync(timeoutCts.Token);

		var message = (await stdOutTask).Trim();
		if (string.IsNullOrWhiteSpace(message))
		{
			message = (await stdErrTask).Trim();
		}

		return new SkillRuntimeCheck(runtime, command, process.ExitCode == 0, string.IsNullOrWhiteSpace(message) ? "no output" : message);
	}
	catch (Exception ex)
	{
		return new SkillRuntimeCheck(runtime, command, false, ex.Message);
	}
}

static bool TryComputeNextRun(string scheduleType, string scheduleValue, out DateTimeOffset? nextRun)
{
	nextRun = null;

	if (string.Equals(scheduleType, "once", StringComparison.OrdinalIgnoreCase))
	{
		if (!DateTimeOffset.TryParse(scheduleValue, out var onceAt))
		{
			return false;
		}

		nextRun = onceAt.ToUniversalTime();
		return true;
	}

	if (string.Equals(scheduleType, "interval", StringComparison.OrdinalIgnoreCase))
	{
		if (!long.TryParse(scheduleValue, out var millis) || millis <= 0)
		{
			return false;
		}

		nextRun = DateTimeOffset.UtcNow.AddMilliseconds(millis);
		return true;
	}

	if (string.Equals(scheduleType, "cron", StringComparison.OrdinalIgnoreCase))
	{
		try
		{
			var expression = Cronos.CronExpression.Parse(scheduleValue);
			var occurrence = expression.GetNextOccurrence(DateTime.UtcNow, TimeZoneInfo.Utc, false);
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

	return false;
}

static async Task UpdateTaskStatusAsync(SqliteNetbotStore store, IReadOnlyDictionary<string, string> options, string status)
{
	var taskId = RequireOption(options, "id");
	await store.UpdateTaskAsync(taskId, new TaskUpdate(Status: status));
	Console.WriteLine($"updated task {taskId} => {status}");
}

static async Task HandleChannelsAsync(string rootPath, string[] args)
{
	var action = args.FirstOrDefault()?.ToLowerInvariant() ?? "list";
	var asJson = args.Any(value => string.Equals(value, "--json", StringComparison.OrdinalIgnoreCase));
	var options = ParseOptions(args.Skip(1).ToArray());

	var serviceManager = new ChannelServiceManager(rootPath);
	var manifests = await ChannelManifestLoader.LoadAsync(rootPath);

	switch (action)
	{
		case "list":
		{
			// Probe container runtime without starting anything
			await serviceManager.RefreshStatusesAsync();
			var statuses = serviceManager.GetStatuses();

			if (asJson)
			{
				var payload = statuses.Select(s => new
				{
					id = s.ChannelId,
					name = s.ChannelName,
					state = s.State.ToString().ToLowerInvariant(),
					restarts = s.RestartCount,
					error = s.LastError
				});
				Console.WriteLine(JsonSerializer.Serialize(payload));
				return;
			}

			Console.WriteLine($"{"CHANNEL",-20} {"STATE",-14} {"RESTARTS",-10} DETAIL/ERROR");
			foreach (var status in statuses)
			{
				var detail = status.LastError ?? status.Detail ?? "-";
				Console.WriteLine($"{status.ChannelId,-20} {status.State.ToString().ToLowerInvariant(),-14} {status.RestartCount,-10} {detail}");
			}

			if (manifests.Count == 0)
			{
				Console.WriteLine("(no channel manifests found under channels/)");
			}

			return;
		}

		case "enable":
		{
			var id = RequireOption(options, "id");
			var manifest = manifests.FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));
			if (manifest is null)
			{
				throw new InvalidOperationException($"Channel '{id}' not found. Run 'netbot channels list' to see available channels.");
			}

			Console.WriteLine($"Starting channel container: {id}");
			await serviceManager.StartAsync(id);
			await serviceManager.RefreshStatusesAsync();
			var statuses = serviceManager.GetStatuses();
			var status = statuses.FirstOrDefault(s => string.Equals(s.ChannelId, id, StringComparison.OrdinalIgnoreCase));
			Console.WriteLine($"{id}: {status?.State.ToString().ToLowerInvariant() ?? "unknown"}");
			return;
		}

		case "disable":
		{
			var id = RequireOption(options, "id");
			Console.WriteLine($"Stopping channel container: {id}");
			await serviceManager.StopAsync(id);
			Console.WriteLine($"{id}: stopped");
			return;
		}

		case "restart":
		{
			var id = RequireOption(options, "id");
			Console.WriteLine($"Restarting channel container: {id}");
			await serviceManager.StopAsync(id);
			await serviceManager.StartAsync(id);
			await serviceManager.RefreshStatusesAsync();
			var statuses = serviceManager.GetStatuses();
			var status = statuses.FirstOrDefault(s => string.Equals(s.ChannelId, id, StringComparison.OrdinalIgnoreCase));
			Console.WriteLine($"{id}: {status?.State.ToString().ToLowerInvariant() ?? "unknown"}");
			return;
		}

		case "logs":
		{
			var id = RequireOption(options, "id");
			var containerName = $"netbot-channel-{id}";
			var cli = Environment.GetEnvironmentVariable("NETBOT_CONTAINER_CLI");
			var executable = string.Equals(cli, "podman", StringComparison.OrdinalIgnoreCase) ? "podman" : "docker";

			Console.WriteLine($"Tailing logs for container: {containerName}");
			var startInfo = new System.Diagnostics.ProcessStartInfo
			{
				FileName = executable,
				UseShellExecute = false,
				CreateNoWindow = true
			};
			startInfo.ArgumentList.Add("logs");
			startInfo.ArgumentList.Add("-f");
			startInfo.ArgumentList.Add(containerName);

			using var process = System.Diagnostics.Process.Start(startInfo);
			if (process is not null)
			{
				await process.WaitForExitAsync();
			}

			return;
		}

		default:
			throw new InvalidOperationException($"Unknown channels action '{action}'. Supported: list, enable, disable, restart, logs");
	}
}

static IReadOnlyDictionary<string, string> ParseOptions(string[] args)
{
	var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
	for (var index = 0; index < args.Length; index++)
	{
		var current = args[index];
		if (!current.StartsWith("--", StringComparison.Ordinal) || index + 1 >= args.Length)
		{
			continue;
		}

		var key = current[2..];
		var value = args[index + 1];
		if (value.StartsWith("--", StringComparison.Ordinal))
		{
			continue;
		}

		result[key] = value;
		index++;
	}

	return result;
}

static string RequireOption(IReadOnlyDictionary<string, string> options, string key)
{
	if (!options.TryGetValue(key, out var value) || string.IsNullOrWhiteSpace(value))
	{
		throw new InvalidOperationException($"Missing required option --{key}");
	}

	return value;
}

file sealed record RuntimeTurnCommandResult(
	string GroupFolder,
	string ChatJid,
	string Prompt,
	string? RequestedSessionId,
	string? StoredSessionId,
	string? EffectiveSessionId,
	bool PersistSession,
	bool StartedNewSession,
	RuntimeTurnExecutionResult Execution);

file sealed record RuntimeStatusSnapshot(
	string GroupFolder,
	bool Configured,
	bool ConfigValid,
	bool Ready,
	string Engine,
	string BridgeMode,
	string? Model,
	string? ReasoningEffort,
	string ToolMode,
	IReadOnlyList<string> DirectTools,
	IReadOnlyDictionary<string, bool> Permissions,
	string AuthPath,
	string CredentialStatus,
	string? BotRuntimeImage,
	bool ContainerImageConfigured,
	string ContainerGuardMode,
	string RuntimeSessionDirectory,
	IReadOnlyList<string> BridgeCapabilities,
	string BridgeCapabilitySource,
	bool BridgeSupported,
	string? BridgeHealthError,
	int StoredSessionCount,
	int SessionDirectoryCount,
	string? ConfigError);

file sealed record RuntimeSessionSnapshot(
	string GroupFolder,
	string? PersistedSessionId,
	string RuntimeSessionDirectory,
	bool DirectoryExists,
	int FileCount,
	bool HasArtifacts);

file sealed record SkillSummary(
	string Name,
	string? Description,
	ScriptRuntimeKind? Runtime,
	string? EntryPoint,
	string? WorkingDirectory,
	string DefinitionPath,
	string Source,
	double? TimeoutSeconds);

file sealed record SkillRuntimeCheck(
	ScriptRuntimeKind Runtime,
	string Command,
	bool Available,
	string Message);

