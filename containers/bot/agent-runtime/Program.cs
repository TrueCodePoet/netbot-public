using System.Text.Json;
using System.Text.Json.Serialization;
using System.Net.Http.Json;
using System.Diagnostics;
using GitHub.Copilot.SDK;
using netbot.Core.Runtime;

var command = args.FirstOrDefault()?.Trim().ToLowerInvariant() ?? "turn";

switch (command)
{
    case "turn":
        await RunTurnAsync();
        break;

    case "describe":
        await DescribeAsync(args.Skip(1).ToArray());
        break;

    default:
        Console.Error.WriteLine($"Unknown command '{command}'. Supported commands: turn, describe");
        Environment.ExitCode = 1;
        break;
}

static async Task RunTurnAsync()
{
    var rawRequest = await Console.In.ReadToEndAsync();
    if (string.IsNullOrWhiteSpace(rawRequest))
    {
        WriteResult(new BridgeResultEnvelope(false, null, null, "Empty request on stdin"));
        Environment.ExitCode = 1;
        return;
    }

    AgentRunRequest? request;
    try
    {
        request = JsonSerializer.Deserialize<AgentRunRequest>(rawRequest, JsonOptions.Default);
    }
    catch (Exception ex)
    {
        WriteResult(new BridgeResultEnvelope(false, null, null, $"Failed to parse stdin JSON: {ex.Message}"));
        Environment.ExitCode = 1;
        return;
    }

    if (request is null || string.IsNullOrWhiteSpace(request.GroupFolder) || string.IsNullOrWhiteSpace(request.ChatJid) || string.IsNullOrWhiteSpace(request.Prompt))
    {
        WriteResult(new BridgeResultEnvelope(false, null, request?.SessionId, "groupFolder, chatJid, and prompt are required."));
        Environment.ExitCode = 1;
        return;
    }

    var context = RuntimeBridgeContext.FromEnvironment(request.GroupFolder);
    Directory.CreateDirectory(context.WorkingDirectory);
    Directory.CreateDirectory(context.SessionDirectory);
    Directory.CreateDirectory(context.ConfigDirectory);

    var statusWriter = new BridgeStatusWriter(context.GroupFolder, context.StatusFilePath);
    statusWriter.TryWrite("running", busy: true);
    await using var heartbeatReporter = AgentHeartbeatReporter.TryCreate(request, context);

    try
    {
        if (heartbeatReporter is not null)
        {
            await heartbeatReporter.StartAsync(request.SessionId, CancellationToken.None);
        }
        var adapter = RuntimeEngineAdapterRegistry.Resolve(context.Engine);
        var description = await adapter.DescribeAsync(context, CancellationToken.None);
        if (!description.Ready)
        {
            if (heartbeatReporter is not null)
            {
                await heartbeatReporter.SendAsync("failed", description.HealthError ?? $"{description.Engine} runtime is not ready.", request.SessionId, CancellationToken.None);
            }
            WriteResult(new BridgeResultEnvelope(false, null, request.SessionId, description.HealthError ?? $"{description.Engine} runtime is not ready."));
            Environment.ExitCode = 1;
            return;
        }

        var result = await adapter.RunTurnAsync(request, context, EmitStreamEvent, CancellationToken.None);
        if (heartbeatReporter is not null)
        {
            await heartbeatReporter.SendAsync(
                result.Succeeded ? "idle" : "failed",
                result.Succeeded ? "turn completed" : result.Error,
                result.NewSessionId ?? request.SessionId,
                CancellationToken.None);
        }
        WriteResult(result);
        if (!result.Succeeded)
        {
            Environment.ExitCode = 1;
        }
    }
    catch (Exception ex)
    {
        if (heartbeatReporter is not null)
        {
            await heartbeatReporter.SendAsync("failed", ex.Message, request.SessionId, CancellationToken.None);
        }
        WriteResult(new BridgeResultEnvelope(false, null, request.SessionId, ex.Message));
        Environment.ExitCode = 1;
    }
    finally
    {
        statusWriter.TryWrite("idle", busy: false);
    }
}

static async Task DescribeAsync(string[] args)
{
    var options = ParseOptions(args);
    var groupFolder = options.TryGetValue("group-folder", out var groupValue) && !string.IsNullOrWhiteSpace(groupValue)
        ? groupValue
        : Environment.GetEnvironmentVariable("NETBOT_GROUP_FOLDER") ?? "main";

    try
    {
        var context = RuntimeBridgeContext.FromEnvironment(groupFolder);
        var adapter = RuntimeEngineAdapterRegistry.Resolve(context.Engine);
        var description = await adapter.DescribeAsync(context, CancellationToken.None);
        Console.Out.WriteLine(JsonSerializer.Serialize(description, JsonOptions.Default));
    }
    catch (Exception ex)
    {
        Console.Out.WriteLine(JsonSerializer.Serialize(new RuntimeBridgeDescribeResult(
            Engine: RuntimeBridgeContext.NormalizeEngine(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ENGINE")),
            BridgeMode: RuntimeBridgeContext.NormalizeEngine(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ENGINE")),
            Model: null,
            Ready: false,
            HealthError: ex.Message,
            CredentialMode: RuntimeBridgeContext.GetCredentialMode(),
            CredentialStatus: RuntimeBridgeContext.GetCredentialStatus(),
            SessionDirectory: Path.GetFullPath(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_SESSION_DIR") ?? "/tmp/netbot-runtime-sessions/unknown"),
            PersistedSessionId: null,
            SessionArtifactCount: 0,
            DirectTools: Array.Empty<string>(),
            Permissions: new Dictionary<string, bool>(StringComparer.Ordinal),
            Capabilities: Array.Empty<string>(),
            CapabilitySource: "adapter",
            WorkingDirectory: Path.GetFullPath(Environment.GetEnvironmentVariable("NETBOT_DATA_DIR") ?? "/workspace"),
            SkillDirectories: null,
            Supported: false), JsonOptions.Default));
        Environment.ExitCode = 1;
    }
}

static Dictionary<string, string> ParseOptions(string[] args)
{
    var options = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    for (var index = 0; index < args.Length; index++)
    {
        var current = args[index];
        if (!current.StartsWith("--", StringComparison.Ordinal))
        {
            continue;
        }

        var key = current[2..];
        if (index + 1 < args.Length && !args[index + 1].StartsWith("--", StringComparison.Ordinal))
        {
            options[key] = args[index + 1];
            index++;
            continue;
        }

        options[key] = "true";
    }

    return options;
}

static void EmitStreamEvent(BridgeEventEnvelope? envelope)
{
    if (envelope is null)
    {
        return;
    }

    lock (ConsoleSync.Gate)
    {
        Console.Out.WriteLine(JsonSerializer.Serialize(new
        {
            kind = "event",
            eventType = envelope.EventType,
            text = envelope.Text,
            sessionId = envelope.SessionId,
            occurredAt = envelope.OccurredAt,
        }, JsonOptions.Default));
        Console.Out.Flush();
    }
}

static void WriteResult(BridgeResultEnvelope envelope)
{
    lock (ConsoleSync.Gate)
    {
        Console.Out.WriteLine(JsonSerializer.Serialize(new
        {
            kind = "result",
            succeeded = envelope.Succeeded,
            result = envelope.Result,
            newSessionId = envelope.NewSessionId,
            error = envelope.Error,
        }, JsonOptions.Default));
        Console.Out.Flush();
    }
}

file interface IContainerRuntimeEngineAdapter
{
    string EngineKind { get; }

    Task<RuntimeBridgeDescribeResult> DescribeAsync(RuntimeBridgeContext context, CancellationToken cancellationToken);

    Task<BridgeResultEnvelope> RunTurnAsync(
        AgentRunRequest request,
        RuntimeBridgeContext context,
        Action<BridgeEventEnvelope?> emitEvent,
        CancellationToken cancellationToken);
}

file static class RuntimeEngineAdapterRegistry
{
    public static IContainerRuntimeEngineAdapter Resolve(string engine)
    {
        return engine switch
        {
            "openai-compat" => new OpenAiCompatEngineAdapter(),
            "copilot-sdk" => new CopilotSdkEngineAdapter(),
            "claude-cli" => new ClaudeSdkEngineAdapter(),
            _ => new UnsupportedEngineAdapter(engine, $"Unknown runtime engine '{engine}'."),
        };
    }
}

file sealed class OpenAiCompatEngineAdapter : IContainerRuntimeEngineAdapter
{
    public string EngineKind => "openai-compat";

    public Task<RuntimeBridgeDescribeResult> DescribeAsync(RuntimeBridgeContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sessionStore = new BridgeSessionStore(context.SessionDirectory);
        var session = sessionStore.Load();
        var healthError = ValidateContext(context);
        var ready = string.IsNullOrWhiteSpace(healthError);

        return Task.FromResult(new RuntimeBridgeDescribeResult(
            Engine: EngineKind,
            BridgeMode: EngineKind,
            Model: ResolveModel(context),
            Ready: ready,
            HealthError: healthError,
            CredentialMode: RuntimeBridgeContext.GetCredentialMode(),
            CredentialStatus: RuntimeBridgeContext.GetCredentialStatus(),
            SessionDirectory: context.SessionDirectory,
            PersistedSessionId: session?.SessionId,
            SessionArtifactCount: CountArtifacts(context.SessionDirectory),
            DirectTools: context.CapabilityProfile.DirectTools,
            Permissions: context.CapabilityProfile.Permissions,
            Capabilities: context.CapabilityProfile.CapabilityFlags(),
            CapabilitySource: "adapter+policy",
            WorkingDirectory: context.WorkingDirectory,
            SkillDirectories: context.SkillDirectories,
            Supported: true));
    }

    public async Task<BridgeResultEnvelope> RunTurnAsync(
        AgentRunRequest request,
        RuntimeBridgeContext context,
        Action<BridgeEventEnvelope?> emitEvent,
        CancellationToken cancellationToken)
    {
        var validationError = ValidateContext(context);
        if (!string.IsNullOrWhiteSpace(validationError))
        {
            return new BridgeResultEnvelope(false, null, request.SessionId, validationError);
        }

        var sessionStore = new BridgeSessionStore(context.SessionDirectory);
        var existingMetadata = sessionStore.Load();
        var sessionId = string.IsNullOrWhiteSpace(request.SessionId)
            ? existingMetadata?.SessionId ?? $"sess-{Guid.NewGuid():N}"
            : request.SessionId;

        var conversationStore = new OpenAiCompatConversationStore(context.SessionDirectory);
        var messages = conversationStore.Load(sessionId);
        if (!messages.Any(message => string.Equals(message.Role, "system", StringComparison.Ordinal))
            && !string.IsNullOrWhiteSpace(request.SystemPrompt))
        {
            messages.Insert(0, new OpenAiCompatMessage("system", request.SystemPrompt.Trim()));
        }

        messages.Add(new OpenAiCompatMessage("user", request.Prompt));

        using var client = BuildHttpClient();
        using var response = await client.PostAsJsonAsync("chat/completions", new OpenAiCompatChatRequest(
            Model: ResolveModel(context)!,
            Messages: messages), cancellationToken);
        var raw = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            return new BridgeResultEnvelope(false, null, sessionId, $"OpenAI-compatible request failed ({(int)response.StatusCode}): {raw}");
        }

        string? assistantText;
        try
        {
            using var document = JsonDocument.Parse(raw);
            assistantText = document.RootElement
                .GetProperty("choices")[0]
                .GetProperty("message")
                .GetProperty("content")
                .GetString()?
                .Trim();
        }
        catch (Exception ex)
        {
            return new BridgeResultEnvelope(false, null, sessionId, $"Failed to parse OpenAI-compatible response: {ex.Message}");
        }

        if (string.IsNullOrWhiteSpace(assistantText))
        {
            return new BridgeResultEnvelope(false, null, sessionId, "OpenAI-compatible runtime completed without a final assistant message.");
        }

        messages.Add(new OpenAiCompatMessage("assistant", assistantText));
        conversationStore.Save(sessionId, messages);
        sessionStore.Save(request.GroupFolder, EngineKind, sessionId, ResolveModel(context));
        emitEvent(new BridgeEventEnvelope("result", assistantText, sessionId, DateTimeOffset.UtcNow));
        return new BridgeResultEnvelope(true, assistantText, sessionId, null);
    }

    private static HttpClient BuildHttpClient()
    {
        var baseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL") ?? "https://api.openai.com/v1";
        var apiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY")
            ?? throw new InvalidOperationException("OPENAI_API_KEY is required for openai-compat runtime.");

        var client = new HttpClient
        {
            BaseAddress = new Uri(baseUrl.TrimEnd('/') + "/"),
        };
        client.DefaultRequestHeaders.Authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", apiKey);
        return client;
    }

    private static string? ValidateContext(RuntimeBridgeContext context)
    {
        if (string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAI_API_KEY")))
        {
            return "OPENAI_API_KEY is required for the openai-compat runtime.";
        }

        if (string.IsNullOrWhiteSpace(ResolveModel(context)))
        {
            return "OPENAI_MODEL or COPILOT_MODEL is required for the openai-compat runtime.";
        }

        return null;
    }

    private static string? ResolveModel(RuntimeBridgeContext context)
    {
        return !string.IsNullOrWhiteSpace(context.ConfiguredModel)
            ? context.ConfiguredModel
            : BridgeHelpers.FirstNonEmpty(
                Environment.GetEnvironmentVariable("OPENAI_MODEL"),
                Environment.GetEnvironmentVariable("COPILOT_MODEL"),
                "gpt-4.1-mini");
    }

    private static int CountArtifacts(string sessionDirectory)
    {
        if (!Directory.Exists(sessionDirectory))
        {
            return 0;
        }

        return Directory.EnumerateFiles(sessionDirectory, "*", SearchOption.AllDirectories).Count();
    }
}

file sealed class CopilotSdkEngineAdapter : IContainerRuntimeEngineAdapter
{
    public string EngineKind => "copilot-sdk";

    public Task<RuntimeBridgeDescribeResult> DescribeAsync(RuntimeBridgeContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sessionStore = new BridgeSessionStore(context.SessionDirectory);
        var session = sessionStore.Load();
        var healthError = ValidateContext();
        var ready = string.IsNullOrWhiteSpace(healthError);

        return Task.FromResult(new RuntimeBridgeDescribeResult(
            Engine: EngineKind,
            BridgeMode: EngineKind,
            Model: ResolveModel(context),
            Ready: ready,
            HealthError: healthError,
            CredentialMode: RuntimeBridgeContext.GetCredentialMode(),
            CredentialStatus: RuntimeBridgeContext.GetCredentialStatus(),
            SessionDirectory: context.SessionDirectory,
            PersistedSessionId: session?.SessionId,
            SessionArtifactCount: CountArtifacts(context.SessionDirectory),
            DirectTools: context.CapabilityProfile.DirectTools,
            Permissions: context.CapabilityProfile.Permissions,
            Capabilities: context.CapabilityProfile.CapabilityFlags(),
            CapabilitySource: "adapter+policy",
            WorkingDirectory: context.WorkingDirectory,
            SkillDirectories: context.SkillDirectories,
            Supported: true));
    }

    public async Task<BridgeResultEnvelope> RunTurnAsync(
        AgentRunRequest request,
        RuntimeBridgeContext context,
        Action<BridgeEventEnvelope?> emitEvent,
        CancellationToken cancellationToken)
    {
        var validationError = ValidateContext();
        if (!string.IsNullOrWhiteSpace(validationError))
        {
            return new BridgeResultEnvelope(false, null, request.SessionId, validationError);
        }

        var sessionStore = new BridgeSessionStore(context.SessionDirectory);
        var existingMetadata = sessionStore.Load();
        var resolvedModel = ResolveModel(context);
        if (existingMetadata is not null && !IsCompatible(existingMetadata, EngineKind, resolvedModel))
        {
            sessionStore.Delete();
            existingMetadata = null;
        }

        var preferredSessionId = string.IsNullOrWhiteSpace(request.SessionId)
            ? existingMetadata?.SessionId
            : request.SessionId;

        await using var client = new CopilotClient(BuildClientOptions());
        await client.StartAsync();

        try
        {
            await using var session = await CreateOrResumeSessionAsync(client, preferredSessionId, request.SystemPrompt, context, cancellationToken);
            using var _ = session.On(evt => emitEvent(MapEvent(evt, session.SessionId)));

            var reply = await session.SendAndWaitAsync(new MessageOptions
            {
                Prompt = request.Prompt,
            });

            var finalText = reply?.Data?.Content?.Trim();
            if (string.IsNullOrWhiteSpace(finalText))
            {
                return new BridgeResultEnvelope(false, null, session.SessionId, "Copilot SDK session completed without a final assistant message.");
            }

            sessionStore.Save(request.GroupFolder, EngineKind, session.SessionId, resolvedModel);
            return new BridgeResultEnvelope(true, finalText, session.SessionId, null);
        }
        finally
        {
            await client.StopAsync();
        }
    }

    private static CopilotClientOptions BuildClientOptions()
    {
        return new CopilotClientOptions
        {
            CliPath = Environment.GetEnvironmentVariable("COPILOT_CLI_PATH"),
            GitHubToken = RuntimeCredentialResolver.GetFirstResolvedValue(RuntimeCredentialResolver.GitHubCredentialNames),
        };
    }

    private static async Task<CopilotSession> CreateOrResumeSessionAsync(
        CopilotClient client,
        string? preferredSessionId,
        string? systemPrompt,
        RuntimeBridgeContext context,
        CancellationToken cancellationToken)
    {
        if (!string.IsNullOrWhiteSpace(preferredSessionId))
        {
            try
            {
                return await client.ResumeSessionAsync(preferredSessionId, new ResumeSessionConfig
                {
                    Model = ResolveModel(context),
                    ReasoningEffort = context.ReasoningEffort,
                    Provider = ResolveProvider(),
                    Streaming = true,
                    WorkingDirectory = context.WorkingDirectory,
                    ConfigDir = context.ConfigDirectory,
                    SkillDirectories = context.SkillDirectories,
                    SystemMessage = BuildSystemMessage(systemPrompt),
                    OnPermissionRequest = CreatePermissionHandler(context.PermissionPolicy),
                });
            }
            catch (InvalidOperationException)
            {
            }
        }

        cancellationToken.ThrowIfCancellationRequested();

        return await client.CreateSessionAsync(new SessionConfig
        {
            SessionId = preferredSessionId,
            ClientName = "netbot-bot-runtime",
            Model = ResolveModel(context),
            ReasoningEffort = context.ReasoningEffort,
            Provider = ResolveProvider(),
            Streaming = true,
            WorkingDirectory = context.WorkingDirectory,
            ConfigDir = context.ConfigDirectory,
            SkillDirectories = context.SkillDirectories,
            SystemMessage = BuildSystemMessage(systemPrompt),
            OnPermissionRequest = CreatePermissionHandler(context.PermissionPolicy),
        });
    }

    private static SystemMessageConfig? BuildSystemMessage(string? systemPrompt)
    {
        var trimmed = systemPrompt?.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
        {
            return null;
        }

        return new SystemMessageConfig
        {
            Content = trimmed,
        };
    }

    private static PermissionRequestHandler CreatePermissionHandler(RuntimePermissionPolicy permissionPolicy)
    {
        return (request, _) =>
        {
            var approved = permissionPolicy.Allows(request.Kind);
            return Task.FromResult(new PermissionRequestResult
            {
                Kind = approved ? PermissionRequestResultKind.Approved : PermissionRequestResultKind.DeniedByRules,
                Rules = [],
            });
        };
    }

    private static string? ValidateContext()
    {
        if (!RuntimeBridgeContext.HasAnyRuntimeCredential())
        {
            return "Set one of COPILOT_GITHUB_TOKEN, GH_TOKEN, GITHUB_TOKEN, OPENAI_API_KEY, AZURE_OPENAI_API_KEY, or ANTHROPIC_API_KEY.";
        }

        if (RuntimeBridgeContext.TryGetRuntimeCredentialValidationError(out var credentialError))
        {
            return credentialError;
        }

        return null;
    }

    private static ProviderConfig? ResolveProvider()
    {
        if (HasNativeCopilotCredential())
        {
            return null;
        }

        var openAiApiKey = Environment.GetEnvironmentVariable("OPENAI_API_KEY");
        if (!string.IsNullOrWhiteSpace(openAiApiKey))
        {
            return new ProviderConfig
            {
                Type = "openai",
                BaseUrl = Environment.GetEnvironmentVariable("OPENAI_BASE_URL") ?? "https://api.openai.com/v1",
                ApiKey = openAiApiKey,
            };
        }

        var azureApiKey = Environment.GetEnvironmentVariable("AZURE_OPENAI_API_KEY");
        if (!string.IsNullOrWhiteSpace(azureApiKey))
        {
            var baseUrl = Environment.GetEnvironmentVariable("AZURE_OPENAI_ENDPOINT");
            if (string.IsNullOrWhiteSpace(baseUrl))
            {
                throw new InvalidOperationException("AZURE_OPENAI_ENDPOINT is required when AZURE_OPENAI_API_KEY is set.");
            }

            return new ProviderConfig
            {
                Type = "azure",
                BaseUrl = baseUrl,
                ApiKey = azureApiKey,
                Azure = new AzureOptions
                {
                    ApiVersion = Environment.GetEnvironmentVariable("AZURE_API_VERSION") ?? "2024-10-21",
                },
            };
        }

        var anthropicApiKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        if (!string.IsNullOrWhiteSpace(anthropicApiKey))
        {
            return new ProviderConfig
            {
                Type = "anthropic",
                BaseUrl = Environment.GetEnvironmentVariable("ANTHROPIC_BASE_URL") ?? "https://api.anthropic.com",
                ApiKey = anthropicApiKey,
            };
        }

        return null;
    }

    private static string? ResolveModel(RuntimeBridgeContext context)
    {
        if (!string.IsNullOrWhiteSpace(context.ConfiguredModel))
        {
            return context.ConfiguredModel;
        }

        if (HasNativeCopilotCredential())
        {
            return BridgeHelpers.FirstNonEmpty(Environment.GetEnvironmentVariable("COPILOT_MODEL"));
        }

        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("AZURE_OPENAI_API_KEY")))
        {
            return BridgeHelpers.FirstNonEmpty(
                Environment.GetEnvironmentVariable("AZURE_OPENAI_MODEL"),
                Environment.GetEnvironmentVariable("COPILOT_MODEL"))
                ?? throw new InvalidOperationException("AZURE_OPENAI_MODEL or COPILOT_MODEL is required when AZURE_OPENAI_API_KEY is set.");
        }

        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
        {
            return BridgeHelpers.FirstNonEmpty(
                Environment.GetEnvironmentVariable("ANTHROPIC_MODEL"),
                Environment.GetEnvironmentVariable("COPILOT_MODEL"),
                "claude-sonnet-4.5");
        }

        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAI_API_KEY")))
        {
            return BridgeHelpers.FirstNonEmpty(
                Environment.GetEnvironmentVariable("OPENAI_MODEL"),
                Environment.GetEnvironmentVariable("COPILOT_MODEL"),
                "gpt-4.1-mini");
        }

        return BridgeHelpers.FirstNonEmpty(Environment.GetEnvironmentVariable("COPILOT_MODEL"));
    }

    private static bool HasNativeCopilotCredential()
    {
        return RuntimeCredentialResolver.GitHubCredentialNames.Any(RuntimeCredentialResolver.HasResolvedValue);
    }

    private static bool IsCompatible(BridgeSessionMetadata metadata, string engine, string? model)
    {
        if (!string.Equals(metadata.Engine, engine, StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(metadata.Model) || string.IsNullOrWhiteSpace(model))
        {
            return true;
        }

        return string.Equals(metadata.Model, model, StringComparison.OrdinalIgnoreCase);
    }

    private static BridgeEventEnvelope? MapEvent(SessionEvent evt, string? sessionId)
    {
        return evt switch
        {
            AssistantMessageDeltaEvent { Data.DeltaContent: { } deltaContent } when !string.IsNullOrWhiteSpace(deltaContent) =>
                new BridgeEventEnvelope("text", deltaContent, sessionId, DateTimeOffset.UtcNow),

            AssistantReasoningDeltaEvent { Data.DeltaContent: { } deltaContent } when !string.IsNullOrWhiteSpace(deltaContent) =>
                new BridgeEventEnvelope("reasoning", deltaContent, sessionId, DateTimeOffset.UtcNow),

            ToolExecutionStartEvent { Data.ToolName: { } toolName } =>
                new BridgeEventEnvelope("tool_start", toolName, sessionId, DateTimeOffset.UtcNow),

            AssistantMessageEvent { Data.Content: { } content } when !string.IsNullOrWhiteSpace(content) =>
                new BridgeEventEnvelope("result", content, sessionId, DateTimeOffset.UtcNow),

            _ => null,
        };
    }

    private static int CountArtifacts(string sessionDirectory)
    {
        if (!Directory.Exists(sessionDirectory))
        {
            return 0;
        }

        return Directory.EnumerateFiles(sessionDirectory, "*", SearchOption.AllDirectories).Count();
    }
}

file sealed class ClaudeSdkEngineAdapter : IContainerRuntimeEngineAdapter
{
    private const string DefaultNodeExecutable = "node";
    private const string DefaultHelperPath = "/agent-runtime/js/claude-bridge.mjs";

    public string EngineKind => "claude-cli";

    public Task<RuntimeBridgeDescribeResult> DescribeAsync(RuntimeBridgeContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        var sessionStore = new BridgeSessionStore(context.SessionDirectory);
        var session = sessionStore.Load();
        var healthError = ValidateContext();
        var ready = string.IsNullOrWhiteSpace(healthError);

        return Task.FromResult(new RuntimeBridgeDescribeResult(
            Engine: EngineKind,
            BridgeMode: EngineKind,
            Model: ResolveModel(context),
            Ready: ready,
            HealthError: healthError,
            CredentialMode: GetCredentialMode(),
            CredentialStatus: GetCredentialStatus(),
            SessionDirectory: context.SessionDirectory,
            PersistedSessionId: session?.SessionId,
            SessionArtifactCount: CountArtifacts(context.SessionDirectory),
            DirectTools: context.CapabilityProfile.DirectTools,
            Permissions: context.CapabilityProfile.Permissions,
            Capabilities: context.CapabilityProfile.CapabilityFlags(),
            CapabilitySource: "adapter+policy",
            WorkingDirectory: context.WorkingDirectory,
            SkillDirectories: context.SkillDirectories,
            Supported: true));
    }

    public async Task<BridgeResultEnvelope> RunTurnAsync(
        AgentRunRequest request,
        RuntimeBridgeContext context,
        Action<BridgeEventEnvelope?> emitEvent,
        CancellationToken cancellationToken)
    {
        var validationError = ValidateContext();
        if (!string.IsNullOrWhiteSpace(validationError))
        {
            return new BridgeResultEnvelope(false, null, request.SessionId, validationError);
        }

        var sessionStore = new BridgeSessionStore(context.SessionDirectory);
        var existingMetadata = sessionStore.Load();
        var preferredSessionId = string.IsNullOrWhiteSpace(request.SessionId)
            ? existingMetadata?.SessionId
            : request.SessionId;
        var effectiveRequest = string.Equals(preferredSessionId, request.SessionId, StringComparison.Ordinal)
            ? request
            : request with { SessionId = preferredSessionId };

        var result = await RunHelperAsync(effectiveRequest, context, emitEvent, cancellationToken);
        if (result.Succeeded)
        {
            sessionStore.Save(request.GroupFolder, EngineKind, result.NewSessionId, ResolveModel(context));
        }

        return result;
    }

    private static async Task<BridgeResultEnvelope> RunHelperAsync(
        AgentRunRequest request,
        RuntimeBridgeContext context,
        Action<BridgeEventEnvelope?> emitEvent,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = Environment.GetEnvironmentVariable("NETBOT_NODE_PATH") ?? DefaultNodeExecutable,
            WorkingDirectory = context.WorkingDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
        };
        startInfo.ArgumentList.Add(Environment.GetEnvironmentVariable("NETBOT_CLAUDE_BRIDGE_PATH") ?? DefaultHelperPath);
        startInfo.ArgumentList.Add("turn");
        startInfo.Environment["HOME"] = context.SessionDirectory;
        startInfo.Environment["CLAUDE_AGENT_SDK_CLIENT_APP"] = "netbot";
        if (startInfo.Environment.TryGetValue("ANTHROPIC_AUTH_TOKEN", out var anthropicAuthToken)
            && !string.IsNullOrWhiteSpace(anthropicAuthToken))
        {
            startInfo.Environment.Remove("ANTHROPIC_API_KEY");
        }

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
            {
                return new BridgeResultEnvelope(false, null, request.SessionId, "Failed to start Claude runtime helper.");
            }
        }
        catch (Exception ex)
        {
            return new BridgeResultEnvelope(false, null, request.SessionId, $"Failed to start Claude runtime helper: {ex.Message}");
        }

        await process.StandardInput.WriteAsync(JsonSerializer.Serialize(request, JsonOptions.Default));
        await process.StandardInput.FlushAsync();
        process.StandardInput.Close();

        var stderrTask = process.StandardError.ReadToEndAsync();
        BridgeResultEnvelope? finalResult = null;

        try
        {
            while (await process.StandardOutput.ReadLineAsync(cancellationToken) is { } line)
            {
                if (string.IsNullOrWhiteSpace(line))
                {
                    continue;
                }

                var envelope = TryParseHelperEnvelope(line);
                if (envelope?.Kind == "event")
                {
                    emitEvent(new BridgeEventEnvelope(
                        envelope.EventType ?? "result",
                        envelope.Text,
                        envelope.SessionId,
                        envelope.OccurredAt ?? DateTimeOffset.UtcNow));
                    continue;
                }

                if (envelope?.Kind == "result")
                {
                    finalResult = new BridgeResultEnvelope(
                        envelope.Succeeded ?? false,
                        envelope.Result,
                        envelope.NewSessionId,
                        envelope.Error);
                }
            }

            await process.WaitForExitAsync(cancellationToken);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            throw;
        }

        var stderr = (await stderrTask).Trim();
        if (finalResult is not null)
        {
            return finalResult;
        }

        if (process.ExitCode != 0)
        {
            return new BridgeResultEnvelope(false, null, request.SessionId,
                string.IsNullOrWhiteSpace(stderr)
                    ? $"Claude runtime helper failed with exitCode={process.ExitCode}."
                    : $"Claude runtime helper failed with exitCode={process.ExitCode}. {stderr}");
        }

        return new BridgeResultEnvelope(false, null, request.SessionId,
            string.IsNullOrWhiteSpace(stderr)
                ? "Claude runtime helper completed without returning a final result."
                : $"Claude runtime helper completed without returning a final result. {stderr}");
    }

    private static HelperEnvelope? TryParseHelperEnvelope(string line)
    {
        try
        {
            return JsonSerializer.Deserialize<HelperEnvelope>(line, JsonOptions.Default);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    private static string? ValidateContext()
    {
        if (!HasAnyClaudeCredential())
        {
            return "Set ANTHROPIC_AUTH_TOKEN or ANTHROPIC_API_KEY, or enable one of CLAUDE_CODE_USE_BEDROCK, CLAUDE_CODE_USE_VERTEX, or CLAUDE_CODE_USE_FOUNDRY for the Claude runtime.";
        }

        var authToken = Environment.GetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN");
        if (!string.IsNullOrWhiteSpace(authToken)
            && RuntimeBridgeContext.LooksLikePlaceholderCredential(authToken))
        {
            return "Anthropic auth token looks like a placeholder or test value. Configure a real Claude runtime credential.";
        }

        var anthropicKey = Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY");
        if (!string.IsNullOrWhiteSpace(anthropicKey)
            && RuntimeBridgeContext.LooksLikePlaceholderCredential(anthropicKey))
        {
            return "Anthropic API key looks like a placeholder or test value. Configure a real Claude runtime credential.";
        }

        return null;
    }

    private static bool HasAnyClaudeCredential()
    {
        return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN"))
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY"))
            || BridgeHelpers.ParseBool(Environment.GetEnvironmentVariable("CLAUDE_CODE_USE_BEDROCK")) == true
            || BridgeHelpers.ParseBool(Environment.GetEnvironmentVariable("CLAUDE_CODE_USE_VERTEX")) == true
            || BridgeHelpers.ParseBool(Environment.GetEnvironmentVariable("CLAUDE_CODE_USE_FOUNDRY")) == true;
    }

    private static string GetCredentialMode()
    {
        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_AUTH_TOKEN")))
        {
            return "anthropic-auth-token";
        }

        if (!string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("ANTHROPIC_API_KEY")))
        {
            return "anthropic-api-key";
        }

        if (BridgeHelpers.ParseBool(Environment.GetEnvironmentVariable("CLAUDE_CODE_USE_BEDROCK")) == true)
        {
            return "aws-bedrock";
        }

        if (BridgeHelpers.ParseBool(Environment.GetEnvironmentVariable("CLAUDE_CODE_USE_VERTEX")) == true)
        {
            return "google-vertex";
        }

        if (BridgeHelpers.ParseBool(Environment.GetEnvironmentVariable("CLAUDE_CODE_USE_FOUNDRY")) == true)
        {
            return "azure-foundry";
        }

        return "missing";
    }

    private static string GetCredentialStatus()
    {
        if (!HasAnyClaudeCredential())
        {
            return "missing";
        }

        return string.IsNullOrWhiteSpace(ValidateContext()) ? "configured" : "invalid";
    }

    private static string? ResolveModel(RuntimeBridgeContext context)
    {
        return !string.IsNullOrWhiteSpace(context.ConfiguredModel)
            ? context.ConfiguredModel
            : BridgeHelpers.FirstNonEmpty(
                Environment.GetEnvironmentVariable("ANTHROPIC_MODEL"),
                Environment.GetEnvironmentVariable("COPILOT_MODEL"),
                "claude-sonnet-4.5");
    }

    private static int CountArtifacts(string sessionDirectory)
    {
        if (!Directory.Exists(sessionDirectory))
        {
            return 0;
        }

        return Directory.EnumerateFiles(sessionDirectory, "*", SearchOption.AllDirectories).Count();
    }
}

file sealed class UnsupportedEngineAdapter(string engine, string message) : IContainerRuntimeEngineAdapter
{
    public string EngineKind => engine;

    public Task<RuntimeBridgeDescribeResult> DescribeAsync(RuntimeBridgeContext context, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new RuntimeBridgeDescribeResult(
            Engine: engine,
            BridgeMode: engine,
            Model: context.ConfiguredModel,
            Ready: false,
            HealthError: message,
            CredentialMode: RuntimeBridgeContext.GetCredentialMode(),
            CredentialStatus: RuntimeBridgeContext.GetCredentialStatus(),
            SessionDirectory: context.SessionDirectory,
            PersistedSessionId: null,
            SessionArtifactCount: Directory.Exists(context.SessionDirectory)
                ? Directory.EnumerateFiles(context.SessionDirectory, "*", SearchOption.AllDirectories).Count()
                : 0,
            DirectTools: context.CapabilityProfile.DirectTools,
            Permissions: context.CapabilityProfile.Permissions,
            Capabilities: context.CapabilityProfile.CapabilityFlags(),
            CapabilitySource: "adapter+policy",
            WorkingDirectory: context.WorkingDirectory,
            SkillDirectories: context.SkillDirectories,
            Supported: false));
    }

    public Task<BridgeResultEnvelope> RunTurnAsync(
        AgentRunRequest request,
        RuntimeBridgeContext context,
        Action<BridgeEventEnvelope?> emitEvent,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromResult(new BridgeResultEnvelope(false, null, request.SessionId, message));
    }
}

file sealed class BridgeSessionStore(string sessionDirectory)
{
    private const string MetadataFileName = "bridge-session.json";

    public BridgeSessionMetadata? Load()
    {
        var path = GetMetadataPath();
        if (!File.Exists(path))
        {
            return null;
        }

        try
        {
            var json = File.ReadAllText(path);
            return JsonSerializer.Deserialize<BridgeSessionMetadata>(json, JsonOptions.Default);
        }
        catch
        {
            return null;
        }
    }

    public void Save(string groupFolder, string engine, string? sessionId, string? model)
    {
        Directory.CreateDirectory(sessionDirectory);
        var existing = Load();
        var now = DateTimeOffset.UtcNow;
        var generation = existing is null
            ? 1
            : string.Equals(existing.SessionId, sessionId, StringComparison.Ordinal)
                ? existing.Generation
                : existing.Generation + 1;

        var metadata = new BridgeSessionMetadata(
            GroupFolder: groupFolder,
            Engine: engine,
            SessionId: sessionId,
            Model: model,
            CreatedAt: existing?.CreatedAt ?? now,
            LastUsedAt: now,
            Generation: generation);

        File.WriteAllText(GetMetadataPath(), JsonSerializer.Serialize(metadata, JsonOptions.Default));
    }

    public void Delete()
    {
        var path = GetMetadataPath();
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }

    private string GetMetadataPath() => Path.Combine(sessionDirectory, MetadataFileName);
}

file sealed class BridgeStatusWriter(string groupFolder, string statusFilePath)
{
    public void TryWrite(string status, bool busy)
    {
        try
        {
            var directory = Path.GetDirectoryName(statusFilePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.WriteAllText(statusFilePath, JsonSerializer.Serialize(new
            {
                folder = groupFolder,
                status,
                busy,
                lastUpdated = DateTimeOffset.UtcNow,
            }, JsonOptions.Default));
        }
        catch
        {
        }
    }
}

file sealed record RuntimeBridgeContext(
    string Engine,
    string GroupFolder,
    string WorkingDirectory,
    string ConfigDirectory,
    string SessionDirectory,
    string StatusFilePath,
    List<string>? SkillDirectories,
    string? ConfiguredModel,
    string? ReasoningEffort,
    RuntimePermissionPolicy PermissionPolicy,
    RuntimeCapabilityProfile CapabilityProfile)
{
    public static RuntimeBridgeContext FromEnvironment(string groupFolder)
    {
        var effectiveGroupFolder = string.IsNullOrWhiteSpace(groupFolder)
            ? Environment.GetEnvironmentVariable("NETBOT_GROUP_FOLDER") ?? "main"
            : groupFolder;
        var dataDir = Path.GetFullPath(Environment.GetEnvironmentVariable("NETBOT_DATA_DIR") ?? "/workspace");
        var skillsDir = Environment.GetEnvironmentVariable("NETBOT_SKILLS_DIR");
        var sessionDir = Path.GetFullPath(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_SESSION_DIR")
            ?? Path.Combine(dataDir, ".netbot-runtime", "sessions"));
        var configDir = Path.Combine(sessionDir, "copilot-config");
        var statusFile = Environment.GetEnvironmentVariable("NETBOT_STATUS_FILE")
            ?? $"/workspace/groups/{effectiveGroupFolder}/status.json";

        var skillDirectories = string.IsNullOrWhiteSpace(skillsDir) || !Directory.Exists(skillsDir)
            ? null
            : new List<string> { Path.GetFullPath(skillsDir) };

        var engine = NormalizeEngine(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ENGINE"));
        var permissionPolicy = new RuntimePermissionPolicy(
            AllowRead: BridgeHelpers.ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_READ")) ?? true,
            AllowWrite: BridgeHelpers.ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_WRITE")) ?? true,
            AllowShell: BridgeHelpers.ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_SHELL")) ?? true,
            AllowUrl: BridgeHelpers.ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_URL")) ?? true,
            AllowMcp: BridgeHelpers.ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_MCP")) ?? true,
            AllowCustomTools: BridgeHelpers.ParseBool(Environment.GetEnvironmentVariable("NETBOT_RUNTIME_ALLOW_CUSTOM_TOOLS")) ?? true);
        var toolPolicy = new AgentToolPolicy(ParseDelimitedValues(Environment.GetEnvironmentVariable("NETBOT_AGENT_ALLOWED_TOOLS")));
        var channelPolicy = new AgentChannelPolicy(
            AllowedChannelIds: ParseDelimitedValues(Environment.GetEnvironmentVariable("NETBOT_AGENT_ALLOWED_CHANNELS")),
            DefaultTargetJid: BridgeHelpers.FirstNonEmpty(Environment.GetEnvironmentVariable("NETBOT_AGENT_DEFAULT_TARGET_JID")),
            AllowCrossChannelResponses: BridgeHelpers.ParseBool(Environment.GetEnvironmentVariable("NETBOT_AGENT_ALLOW_CROSS_CHANNEL")) ?? false);

        return new RuntimeBridgeContext(
            Engine: engine,
            GroupFolder: effectiveGroupFolder,
            WorkingDirectory: dataDir,
            ConfigDirectory: configDir,
            SessionDirectory: sessionDir,
            StatusFilePath: statusFile,
            SkillDirectories: skillDirectories,
            ConfiguredModel: BridgeHelpers.FirstNonEmpty(
                Environment.GetEnvironmentVariable("COPILOT_MODEL"),
                Environment.GetEnvironmentVariable("OPENAI_MODEL"),
                Environment.GetEnvironmentVariable("AZURE_OPENAI_MODEL"),
                Environment.GetEnvironmentVariable("ANTHROPIC_MODEL")),
            ReasoningEffort: NormalizeReasoningEffort(BridgeHelpers.FirstNonEmpty(
                Environment.GetEnvironmentVariable("NETBOT_RUNTIME_REASONING_EFFORT"),
                Environment.GetEnvironmentVariable("COPILOT_REASONING_EFFORT"))),
            PermissionPolicy: permissionPolicy,
            CapabilityProfile: RuntimeCapabilityProfileFactory.Build(engine, permissionPolicy, toolPolicy, channelPolicy));
    }

    private static IReadOnlyList<string> ParseDelimitedValues(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return [];
        }

        return raw
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(static value => value, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    public static string NormalizeEngine(string? engine)
    {
        var normalized = engine?.Trim().ToLowerInvariant();
        return string.IsNullOrWhiteSpace(normalized) ? "copilot-sdk" : normalized;
    }

    private static string? NormalizeReasoningEffort(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        var normalized = value.Trim().ToLowerInvariant();
        return normalized is "low" or "medium" or "high" ? normalized : null;
    }

    public static bool HasAnyRuntimeCredential()
    {
        return HasEnvironmentValue("COPILOT_GITHUB_TOKEN")
            || HasEnvironmentValue("GH_TOKEN")
            || HasEnvironmentValue("GITHUB_TOKEN")
            || HasEnvironmentValue("OPENAI_API_KEY")
            || HasEnvironmentValue("AZURE_OPENAI_API_KEY")
            || HasEnvironmentValue("ANTHROPIC_AUTH_TOKEN")
            || HasEnvironmentValue("ANTHROPIC_API_KEY");
    }

    public static string GetCredentialMode()
    {
        if (HasEnvironmentValue("OPENAI_API_KEY"))
        {
            return "openai-byok";
        }

        if (HasEnvironmentValue("AZURE_OPENAI_API_KEY"))
        {
            return "azure-openai-byok";
        }

        if (HasEnvironmentValue("ANTHROPIC_AUTH_TOKEN"))
        {
            return "anthropic-auth-token";
        }

        if (HasEnvironmentValue("ANTHROPIC_API_KEY"))
        {
            return "anthropic-byok";
        }

        if (HasEnvironmentValue("COPILOT_GITHUB_TOKEN") || HasEnvironmentValue("GH_TOKEN") || HasEnvironmentValue("GITHUB_TOKEN"))
        {
            return "copilot-github-token";
        }

        return "missing";
    }

    public static string GetCredentialStatus()
    {
        if (!HasAnyRuntimeCredential())
        {
            return "missing";
        }

        return TryGetRuntimeCredentialValidationError(out _) ? "invalid" : "configured";
    }

    public static bool TryGetRuntimeCredentialValidationError(out string? errorMessage)
    {
        errorMessage = null;
        var mode = GetCredentialMode();
        if (mode is not "copilot-github-token")
        {
            return false;
        }

        var token = BridgeHelpers.FirstNonEmpty(
            Environment.GetEnvironmentVariable("COPILOT_GITHUB_TOKEN"),
            Environment.GetEnvironmentVariable("GH_TOKEN"),
            Environment.GetEnvironmentVariable("GITHUB_TOKEN"));
        if (string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        if (LooksLikePlaceholderCredential(token))
        {
            errorMessage = "GitHub Copilot token looks like a placeholder or test value. Configure a real GitHub token with Copilot access.";
            return true;
        }

        if (!LooksLikeGitHubToken(token))
        {
            errorMessage = "GitHub Copilot token format is not recognized. Use gh auth token, a GitHub-issued token, or configure a BYOK provider instead.";
            return true;
        }

        return false;
    }

    private static bool HasEnvironmentValue(string name)
    {
        return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable(name));
    }

    internal static bool LooksLikePlaceholderCredential(string value)
    {
        var trimmed = value.Trim();
        if (trimmed.Length < 20)
        {
            return true;
        }

        var lowered = trimmed.ToLowerInvariant();
        return lowered.Contains("test-token", StringComparison.Ordinal)
            || lowered.Contains("placeholder", StringComparison.Ordinal)
            || lowered.Contains("example", StringComparison.Ordinal)
            || lowered.Contains("dummy", StringComparison.Ordinal);
    }

    private static bool LooksLikeGitHubToken(string value)
    {
        var trimmed = value.Trim();
        return trimmed.StartsWith("ghp_", StringComparison.Ordinal)
            || trimmed.StartsWith("github_pat_", StringComparison.Ordinal)
            || trimmed.StartsWith("ghu_", StringComparison.Ordinal)
            || trimmed.StartsWith("gho_", StringComparison.Ordinal)
            || trimmed.Length >= 30;
    }
}

file sealed record BridgeEventEnvelope(
    string EventType,
    string? Text,
    string? SessionId,
    DateTimeOffset OccurredAt);

file sealed record BridgeResultEnvelope(
    bool Succeeded,
    string? Result,
    string? NewSessionId,
    string? Error);

file sealed record HelperEnvelope(
    string? Kind,
    string? EventType,
    string? Text,
    string? SessionId,
    DateTimeOffset? OccurredAt,
    bool? Succeeded,
    string? Result,
    string? NewSessionId,
    string? Error);

file sealed record BridgeSessionMetadata(
    string GroupFolder,
    string Engine,
    string? SessionId,
    string? Model,
    DateTimeOffset CreatedAt,
    DateTimeOffset LastUsedAt,
    int Generation);

file sealed record OpenAiCompatConversationDocument(
    string SessionId,
    OpenAiCompatMessage[] Messages);

file sealed record OpenAiCompatChatRequest(
    string Model,
    IReadOnlyList<OpenAiCompatMessage> Messages);

file sealed record OpenAiCompatMessage(
    string Role,
    string Content);

file sealed class OpenAiCompatConversationStore(string sessionDirectory)
{
    private const string ConversationFileName = "openai-compat-conversation.json";

    public List<OpenAiCompatMessage> Load(string? sessionId)
    {
        var path = GetPath();
        if (!File.Exists(path))
        {
            return new List<OpenAiCompatMessage>();
        }

        try
        {
            var document = JsonSerializer.Deserialize<OpenAiCompatConversationDocument>(File.ReadAllText(path), JsonOptions.Default);
            if (document is null || !string.Equals(document.SessionId, sessionId, StringComparison.Ordinal))
            {
                return new List<OpenAiCompatMessage>();
            }

            return document.Messages?.ToList() ?? new List<OpenAiCompatMessage>();
        }
        catch
        {
            return new List<OpenAiCompatMessage>();
        }
    }

    public void Save(string sessionId, IReadOnlyList<OpenAiCompatMessage> messages)
    {
        Directory.CreateDirectory(sessionDirectory);
        var document = new OpenAiCompatConversationDocument(sessionId, messages.ToArray());
        File.WriteAllText(GetPath(), JsonSerializer.Serialize(document, JsonOptions.Default));
    }

    private string GetPath() => Path.Combine(sessionDirectory, ConversationFileName);
}

file sealed record RuntimeBridgeDescribeResult(
    string Engine,
    string BridgeMode,
    string? Model,
    bool Ready,
    string? HealthError,
    string CredentialMode,
    string CredentialStatus,
    string SessionDirectory,
    string? PersistedSessionId,
    int SessionArtifactCount,
    IReadOnlyList<string> DirectTools,
    IReadOnlyDictionary<string, bool> Permissions,
    IReadOnlyList<string> Capabilities,
    string CapabilitySource,
    string WorkingDirectory,
    IReadOnlyList<string>? SkillDirectories,
    bool Supported);

file static class JsonOptions
{
    public static readonly JsonSerializerOptions Default = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        WriteIndented = false,
    };
}

file static class ConsoleSync
{
    public static readonly object Gate = new();
}

file static class BridgeHelpers
{
    public static string? FirstNonEmpty(params string?[] values)
    {
        foreach (var value in values)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                return value;
            }
        }

        return null;
    }

    public static bool? ParseBool(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("1", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }
}

file sealed class AgentHeartbeatReporter : IAsyncDisposable
{
    private static readonly TimeSpan HeartbeatInterval = TimeSpan.FromSeconds(15);

    private readonly HttpClient client;
    private readonly Uri heartbeatUri;
    private readonly string engine;
    private CancellationTokenSource? loopCancellation;
    private Task? loopTask;

    private AgentHeartbeatReporter(HttpClient client, Uri heartbeatUri, string engine)
    {
        this.client = client;
        this.heartbeatUri = heartbeatUri;
        this.engine = engine;
    }

    public static AgentHeartbeatReporter? TryCreate(AgentRunRequest request, RuntimeBridgeContext context)
    {
        var baseUrl = Environment.GetEnvironmentVariable("NETBOT_CONTROL_API_BASE_URL")?.Trim();
        var bootstrapToken = Environment.GetEnvironmentVariable("NETBOT_CONTROL_BOOTSTRAP_TOKEN")?.Trim();
        var agentId = BridgeHelpers.FirstNonEmpty(
            Environment.GetEnvironmentVariable("NETBOT_RUNTIME_AGENT_ID"),
            request.GroupFolder)?.Trim();

        if (string.IsNullOrWhiteSpace(baseUrl)
            || string.IsNullOrWhiteSpace(bootstrapToken)
            || string.IsNullOrWhiteSpace(agentId))
        {
            return null;
        }

        var rootUri = new Uri(baseUrl.EndsWith("/", StringComparison.Ordinal) ? baseUrl : $"{baseUrl}/", UriKind.Absolute);
        var heartbeatUri = new Uri(rootUri, $"agent-api/agents/{Uri.EscapeDataString(agentId)}/heartbeat");
        var client = new HttpClient();
        client.DefaultRequestHeaders.Add("X-Netbot-Control-Bootstrap-Token", bootstrapToken);
        return new AgentHeartbeatReporter(client, heartbeatUri, context.Engine);
    }

    public async Task StartAsync(string? runtimeSessionId, CancellationToken cancellationToken)
    {
        await SendAsync("running", "turn started", runtimeSessionId, cancellationToken);
        loopCancellation = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        loopTask = Task.Run(() => RunLoopAsync(runtimeSessionId, loopCancellation.Token), CancellationToken.None);
    }

    public async Task SendAsync(string status, string? details, string? runtimeSessionId, CancellationToken cancellationToken)
    {
        try
        {
            using var response = await client.PostAsJsonAsync(heartbeatUri, new
            {
                status,
                details = string.IsNullOrWhiteSpace(details) ? engine : $"{engine}: {details}",
                runtimeSessionId,
            }, cancellationToken);
            response.EnsureSuccessStatusCode();
        }
        catch (Exception ex)
        {
            Console.Error.WriteLine($"Heartbeat post failed: {ex.Message}");
        }
    }

    private async Task RunLoopAsync(string? runtimeSessionId, CancellationToken cancellationToken)
    {
        try
        {
            using var timer = new PeriodicTimer(HeartbeatInterval);
            while (await timer.WaitForNextTickAsync(cancellationToken))
            {
                await SendAsync("running", "turn in progress", runtimeSessionId, CancellationToken.None);
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (loopCancellation is not null)
        {
            await loopCancellation.CancelAsync();
            loopCancellation.Dispose();
        }

        if (loopTask is not null)
        {
            try
            {
                await loopTask;
            }
            catch (OperationCanceledException)
            {
            }
        }

        client.Dispose();
    }
}