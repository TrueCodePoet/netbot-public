using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using netbot.Core.Storage;
using netbot.Infrastructure.Storage;

namespace netbot.Integration.Tests;

[Collection(nameof(ControlPlaneApiCollection))]
public sealed class ControlPlaneApiTests
{
    [Fact]
    public async Task TokenExchange_ReturnsJwt_ForValidBootstrapToken()
    {
        await using var harness = await ControlPlaneApiHarness.CreateAsync();

        using var response = await harness.Client.PostAsJsonAsync("/api/auth/token", new { bootstrapToken = harness.InstallBootstrapToken });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var payload = await response.Content.ReadFromJsonAsync<TokenExchangeResponse>();
        Assert.NotNull(payload);
        Assert.False(string.IsNullOrWhiteSpace(payload!.AccessToken));
        Assert.Equal("Bearer", payload.TokenType);
    }

    [Fact]
    public async Task ProtectedEndpoint_RejectsAnonymousRequest()
    {
        await using var harness = await ControlPlaneApiHarness.CreateAsync();

        using var response = await harness.Client.GetAsync("/api/health");

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    [Fact]
    public async Task ProtectedEndpoint_ReturnsState_ForAuthenticatedRequest()
    {
        await using var harness = await ControlPlaneApiHarness.CreateAsync();
        await harness.AuthenticateAsync();

        var agents = await harness.Client.GetFromJsonAsync<List<AgentSummary>>("/api/agents");

        Assert.NotNull(agents);
        Assert.Contains(agents!, agent => agent.Folder == "main" && agent.Jid == "main@g.us");
    }

    [Fact]
    public async Task Runtime_ReturnsPerAgentRuntimeInventory()
    {
        await using var harness = await ControlPlaneApiHarness.CreateAsync();
        await harness.AuthenticateAsync();

        var store = new SqliteNetbotStore(harness.RootPath);
        await store.InitializeAsync();
        await store.SetRegisteredGroupAsync(
            "jarvis@persona",
            new RegisteredGroup(
                "Jarvis",
                "JarvisAgent",
                ".*",
                DateTimeOffset.UtcNow,
                false,
                "{\"runtime\":{\"engine\":\"claude-cli\",\"model\":\"claude-sonnet-4-6\",\"reasoningEffort\":\"low\"}}",
                AgentId: "JarvisAgent",
                LastHeartbeatAt: DateTimeOffset.UtcNow,
                LastHeartbeatStatus: "idle",
                LastHeartbeatDetailsJson: "{\"details\":\"turn completed\",\"runtimeSessionId\":\"sess-jarvis\"}"));
        await store.SetSessionAsync("JarvisAgent", "sess-jarvis");

        var runtime = await harness.Client.GetFromJsonAsync<RuntimeResponse>("/api/runtime");

        Assert.NotNull(runtime);
        Assert.NotNull(runtime!.AgentRuntimes);
        Assert.Contains(runtime.AgentRuntimes, agent => agent.AgentId == "JarvisAgent" && agent.Engine == "claude-cli" && agent.HealthStatus == "idle");
    }

    [Fact]
    public async Task SessionReset_DeletesPersistedSession_AndPreservesEmptyDirectory()
    {
        await using var harness = await ControlPlaneApiHarness.CreateAsync();
        await harness.AuthenticateAsync();

        using var response = await harness.Client.PostAsync("/api/sessions/main/reset", content: null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var store = new SqliteNetbotStore(harness.RootPath);
        await store.InitializeAsync();
        var sessions = await store.GetAllSessionsAsync();
        Assert.DoesNotContain("main", sessions.Keys);

        var sessionDirectory = Path.Combine(harness.RootPath, "data", "sessions", "main");
        Assert.True(Directory.Exists(sessionDirectory));
        Assert.Empty(Directory.EnumerateFileSystemEntries(sessionDirectory));
    }

    [Fact]
    public async Task TaskMutations_UpdateAndDeleteTasks()
    {
        await using var harness = await ControlPlaneApiHarness.CreateAsync();
        await harness.AuthenticateAsync();

        using var pauseResponse = await harness.Client.PostAsync("/api/tasks/task-1/pause", content: null);
        Assert.Equal(HttpStatusCode.OK, pauseResponse.StatusCode);

        var store = new SqliteNetbotStore(harness.RootPath);
        await store.InitializeAsync();
        var paused = await store.GetTaskByIdAsync("task-1");
        Assert.Equal("paused", paused!.Status);

        using var resumeResponse = await harness.Client.PostAsync("/api/tasks/task-1/resume", content: null);
        Assert.Equal(HttpStatusCode.OK, resumeResponse.StatusCode);

        var resumed = await store.GetTaskByIdAsync("task-1");
        Assert.Equal("active", resumed!.Status);

        using var cancelResponse = await harness.Client.PostAsync("/api/tasks/task-1/cancel", content: null);
        Assert.Equal(HttpStatusCode.OK, cancelResponse.StatusCode);

        var deleted = await store.GetTaskByIdAsync("task-1");
        Assert.Null(deleted);
    }

    [Fact]
    public async Task ChannelEndpoints_UpsertListAndDelete_PersistsSecretRefs()
    {
        await using var harness = await ControlPlaneApiHarness.CreateAsync();
        await harness.AuthenticateAsync();

        using var upsertResponse = await harness.Client.PostAsJsonAsync("/api/channel-endpoints/endpoint-1", new
        {
            channelId = "test-channel",
            displayName = "Primary Endpoint",
            accountId = "acct-1",
            enabled = true,
            settings = new Dictionary<string, string> { ["TEST_ACCOUNT"] = "acct-1" },
            secretValues = new Dictionary<string, string> { ["TEST_TOKEN"] = "super-secret-token" }
        });
        upsertResponse.EnsureSuccessStatusCode();

        var upserted = await upsertResponse.Content.ReadFromJsonAsync<ControlActionResponse<ChannelEndpointResponse>>();
        Assert.NotNull(upserted);
        Assert.True(upserted!.Success);
        Assert.NotNull(upserted.Payload);
        Assert.Equal("test-channel", upserted.Payload!.ChannelId);
        Assert.Equal("acct-1", upserted.Payload.AccountId);
        Assert.Equal("acct-1", upserted.Payload.Settings["TEST_ACCOUNT"]);
        Assert.True(upserted.Payload.SecretRefs.ContainsKey("TEST_TOKEN"));
        Assert.DoesNotContain("super-secret-token", upserted.Payload.SecretRefs["TEST_TOKEN"], StringComparison.Ordinal);

        var listed = await harness.Client.GetFromJsonAsync<List<ChannelEndpointResponse>>("/api/channel-endpoints");
        Assert.NotNull(listed);
        Assert.Contains(listed!, endpoint => endpoint.EndpointId == "endpoint-1");

        var store = new SqliteNetbotStore(harness.RootPath);
        await store.InitializeAsync();
        var persisted = await store.GetChannelEndpointAsync("endpoint-1");
        Assert.NotNull(persisted);
        Assert.Contains("TEST_TOKEN", persisted!.SecretBindingsJson, StringComparison.Ordinal);
        var secretsPath = Path.Combine(harness.RootPath, "store", "channel-secrets.v1.json");
        Assert.True(File.Exists(secretsPath));
        var persistedSecrets = await File.ReadAllTextAsync(secretsPath);
        Assert.DoesNotContain("super-secret-token", persistedSecrets, StringComparison.Ordinal);

        using var deleteResponse = await harness.Client.DeleteAsync("/api/channel-endpoints/endpoint-1");
        deleteResponse.EnsureSuccessStatusCode();
        Assert.Null(await store.GetChannelEndpointAsync("endpoint-1"));
    }

    [Fact]
    public async Task RouteBindings_UpsertListAndDelete_PersistsEndpointBoundRoute()
    {
        await using var harness = await ControlPlaneApiHarness.CreateAsync();
        await harness.AuthenticateAsync();

        using var endpointResponse = await harness.Client.PostAsJsonAsync("/api/channel-endpoints/endpoint-1", new
        {
            channelId = "test-channel",
            displayName = "Primary Endpoint",
            accountId = "acct-1",
            enabled = true,
            settings = new Dictionary<string, string> { ["TEST_ACCOUNT"] = "acct-1" },
            secretValues = new Dictionary<string, string> { ["TEST_TOKEN"] = "super-secret-token" }
        });
        endpointResponse.EnsureSuccessStatusCode();

        using var upsertResponse = await harness.Client.PostAsJsonAsync("/api/route-bindings/binding-1", new
        {
            agentId = "main",
            channelId = "test-channel",
            instanceId = "test-channel--endpoint-1",
            chatJid = "alerts@test-channel",
            priority = 5,
            enabled = true
        });
        upsertResponse.EnsureSuccessStatusCode();

        var listed = await harness.Client.GetFromJsonAsync<List<RouteBindingResponse>>("/api/route-bindings");
        Assert.NotNull(listed);
        Assert.Contains(listed!, binding => binding.BindingId == "binding-1" && binding.InstanceId == "test-channel--endpoint-1");

        var store = new SqliteNetbotStore(harness.RootPath);
        await store.InitializeAsync();
        var persisted = await store.GetRouteBindingAsync("binding-1");
        Assert.NotNull(persisted);
        Assert.Equal("main", persisted!.AgentId);
        Assert.Equal("alerts@test-channel", persisted.ChatJid);

        using var deleteResponse = await harness.Client.DeleteAsync("/api/route-bindings/binding-1");
        deleteResponse.EnsureSuccessStatusCode();
        Assert.Null(await store.GetRouteBindingAsync("binding-1"));
    }

    [Fact]
    public async Task AgentLinks_UpsertListAndDelete_PersistsPolicy()
    {
        await using var harness = await ControlPlaneApiHarness.CreateAsync();
        await harness.AuthenticateAsync();

        var store = new SqliteNetbotStore(harness.RootPath);
        await store.InitializeAsync();
        await store.SetRegisteredGroupAsync(
            "worker@sub-agent",
            new RegisteredGroup("Worker", "worker", "@netbot", DateTimeOffset.UtcNow, false, null, AgentId: "worker"));

        using var upsertResponse = await harness.Client.PostAsJsonAsync("/api/agent-links/main/worker", new
        {
            allowMessages = true,
            allowExternalDelivery = false,
            allowedChannelIds = new[] { "test-channel" }
        });
        upsertResponse.EnsureSuccessStatusCode();

        var listed = await harness.Client.GetFromJsonAsync<List<AgentLinkPolicyResponse>>("/api/agent-links");
        Assert.NotNull(listed);
        Assert.Contains(listed!, link => link.SourceAgentId == "main" && link.TargetAgentId == "worker");

        var persisted = await store.GetAgentLinkPolicyAsync("main", "worker");
        Assert.NotNull(persisted);
        Assert.True(persisted!.AllowMessages);
        Assert.False(persisted.AllowExternalDelivery);
        Assert.Equal(new[] { "test-channel" }, persisted.AllowedChannelIds);

        using var deleteResponse = await harness.Client.DeleteAsync("/api/agent-links/main/worker");
        deleteResponse.EnsureSuccessStatusCode();
        Assert.Null(await store.GetAgentLinkPolicyAsync("main", "worker"));
    }

    [Fact]
    public async Task BootstrapAdmin_PersistsAdmin_AndAllowsPersistedTokenLogin()
    {
        await using var harness = await ControlPlaneApiHarness.CreateAsync();

        using var statusResponse = await harness.Client.GetAsync("/api/setup/status");
        statusResponse.EnsureSuccessStatusCode();
        var status = await statusResponse.Content.ReadFromJsonAsync<SetupStatusResponse>();
        Assert.NotNull(status);
        Assert.True(status!.NeedsBootstrap);

        using var bootstrapResponse = await harness.Client.PostAsJsonAsync("/api/setup/bootstrap-admin", new
        {
            installToken = harness.InstallBootstrapToken,
            displayName = "Primary Admin",
            bootstrapToken = "persisted-admin-token-12345678901234567890"
        });
        bootstrapResponse.EnsureSuccessStatusCode();

        var store = new SqliteNetbotStore(harness.RootPath);
        await store.InitializeAsync();
        var admins = await store.GetAllControlAdminsAsync();
        Assert.Single(admins);
        Assert.Equal("Primary Admin", admins[0].DisplayName);

        using var authResponse = await harness.Client.PostAsJsonAsync("/api/auth/token", new { bootstrapToken = "persisted-admin-token-12345678901234567890" });
        authResponse.EnsureSuccessStatusCode();
    }

    [Fact]
    public async Task AgentAccessKey_AllowsConfigPull_AndHeartbeat()
    {
        await using var harness = await ControlPlaneApiHarness.CreateAsync();
        await harness.AuthenticateAsync();

        using var provisionResponse = await harness.Client.PostAsync("/api/agents/main/access-key", content: null);
        provisionResponse.EnsureSuccessStatusCode();
        var provisioned = await provisionResponse.Content.ReadFromJsonAsync<ControlActionResponse<AgentAccessKeyResponse>>();
        Assert.NotNull(provisioned);
        Assert.True(provisioned!.Success);

        using var agentClient = harness.CreateAgentClient(provisioned.Payload!.AccessKey);
        var config = await agentClient.GetFromJsonAsync<AgentConfigResponse>("/agent-api/agents/main/config");
        Assert.NotNull(config);
        Assert.Equal("main", config!.AgentId);
        Assert.Equal("main@g.us", config.Jid);

        using var heartbeatResponse = await agentClient.PostAsJsonAsync("/agent-api/agents/main/heartbeat", new
        {
            status = "online",
            details = "ready",
            runtimeSessionId = "runtime-main-1"
        });
        heartbeatResponse.EnsureSuccessStatusCode();

        var store = new SqliteNetbotStore(harness.RootPath);
        await store.InitializeAsync();
        var groups = await store.GetAllRegisteredGroupsAsync();
        Assert.True(groups.TryGetValue("main@g.us", out var group));
        Assert.Equal("online", group!.LastHeartbeatStatus);
        Assert.NotNull(group.LastHeartbeatAt);
    }

    [Fact]
    public async Task BootstrapToken_AllowsInternalRuntimeHeartbeat()
    {
        await using var harness = await ControlPlaneApiHarness.CreateAsync();

        using var runtimeClient = harness.CreateRuntimeHeartbeatClient();
        using var heartbeatResponse = await runtimeClient.PostAsJsonAsync("/agent-api/agents/main/heartbeat", new
        {
            status = "running",
            details = "copilot-sdk: turn in progress",
            runtimeSessionId = "runtime-main-internal"
        });
        heartbeatResponse.EnsureSuccessStatusCode();

        var store = new SqliteNetbotStore(harness.RootPath);
        await store.InitializeAsync();
        var groups = await store.GetAllRegisteredGroupsAsync();
        Assert.True(groups.TryGetValue("main@g.us", out var group));
        Assert.Equal("running", group!.LastHeartbeatStatus);
        Assert.Contains("turn in progress", group.LastHeartbeatDetailsJson, StringComparison.Ordinal);
    }

    [Fact]
    public async Task AdminAgentConfig_ReturnsEffectiveRuntimeSnapshot()
    {
        await using var harness = await ControlPlaneApiHarness.CreateAsync();
        await harness.AuthenticateAsync();

        var config = await harness.Client.GetFromJsonAsync<AdminAgentConfigResponse>("/api/agents/main/config");

        Assert.NotNull(config);
        Assert.Equal("main", config!.AgentId);
        Assert.Equal("main@g.us", config.Jid);
        Assert.False(string.IsNullOrWhiteSpace(config.Runtime.Engine));
        Assert.NotEmpty(config.Runtime.AllowedPermissions);
    }

    [Fact]
    public async Task AdminAgentConfigUpdate_PersistsToolAndChannelPolicy()
    {
        await using var harness = await ControlPlaneApiHarness.CreateAsync();
        await harness.AuthenticateAsync();

        using var updateResponse = await harness.Client.PostAsJsonAsync("/api/agents/main/config", new
        {
            engine = "copilot",
            model = "gpt-5.4",
            reasoningEffort = "medium",
            botRuntimeImage = "netbot-bot:test",
            allowedPermissions = new[] { "read", "custom-tool" },
            allowedAgentTools = new[] { "schedule_task", "list_tasks" },
            allowedChannels = new[] { "test-channel" },
            defaultTargetJid = "alerts@test-channel",
            allowCrossChannelResponses = true,
        });
        updateResponse.EnsureSuccessStatusCode();

        var updated = await updateResponse.Content.ReadFromJsonAsync<ControlActionResponse<AdminAgentConfigResponse>>();
        Assert.NotNull(updated);
        Assert.True(updated!.Success);
        Assert.NotNull(updated.Payload);
        Assert.Equal("copilot", updated.Payload!.Runtime.Engine);
        Assert.Equal("gpt-5.4", updated.Payload.Runtime.Model);
        Assert.Equal("medium", updated.Payload.Runtime.ReasoningEffort);
        Assert.Equal("netbot-bot:test", updated.Payload.Runtime.BotRuntimeImage);
        Assert.Equal(new[] { "custom-tool", "read" }, updated.Payload.Runtime.AllowedPermissions.OrderBy(static value => value, StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { "list_tasks", "schedule_task" }, updated.Payload.Runtime.AllowedAgentTools.OrderBy(static value => value, StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { "test-channel" }, updated.Payload.Runtime.AllowedChannels);
        Assert.Equal("alerts@test-channel", updated.Payload.Runtime.DefaultTargetJid);
        Assert.True(updated.Payload.Runtime.AllowCrossChannelResponses);
        Assert.Contains(updated.Payload.Runtime.AvailableAgentTools, tool => tool.Id == "schedule_task");

        var store = new SqliteNetbotStore(harness.RootPath);
        await store.InitializeAsync();
        var groups = await store.GetAllRegisteredGroupsAsync();
        Assert.True(groups.TryGetValue("main@g.us", out var group));
        Assert.False(string.IsNullOrWhiteSpace(group!.ContainerConfigJson));
        Assert.Contains("schedule_task", group.ContainerConfigJson, StringComparison.Ordinal);
        Assert.Contains("test-channel", group.ContainerConfigJson, StringComparison.Ordinal);

        var refreshed = await harness.Client.GetFromJsonAsync<AdminAgentConfigResponse>("/api/agents/main/config");
        Assert.NotNull(refreshed);
        Assert.Equal(new[] { "list_tasks", "schedule_task" }, refreshed!.Runtime.AllowedAgentTools.OrderBy(static value => value, StringComparer.Ordinal).ToArray());
        Assert.Equal(new[] { "test-channel" }, refreshed.Runtime.AllowedChannels);
        Assert.Equal("alerts@test-channel", refreshed.Runtime.DefaultTargetJid);
        Assert.True(refreshed.Runtime.AllowCrossChannelResponses);
    }

    [Fact]
    public async Task RotateBootstrapToken_InvalidatesOldToken_AndAcceptsNewToken()
    {
        await using var harness = await ControlPlaneApiHarness.CreateAsync();
        var persistedToken = await harness.BootstrapPersistedAdminAsync();
        await harness.AuthenticateWithBootstrapTokenAsync(persistedToken);

        using var rotateResponse = await harness.Client.PostAsJsonAsync("/api/admin/bootstrap-token/rotate", new
        {
            newBootstrapToken = "persisted-admin-token-rotated-12345678901234567890"
        });
        rotateResponse.EnsureSuccessStatusCode();

        var rotated = await rotateResponse.Content.ReadFromJsonAsync<ControlActionResponse<RotatedAdminTokenResponse>>();
        Assert.NotNull(rotated);
        Assert.True(rotated!.Success);

        using var oldTokenResponse = await harness.AnonymousClient.PostAsJsonAsync("/api/auth/token", new { bootstrapToken = persistedToken });
        Assert.Equal(HttpStatusCode.Unauthorized, oldTokenResponse.StatusCode);

        using var newTokenResponse = await harness.AnonymousClient.PostAsJsonAsync("/api/auth/token", new { bootstrapToken = rotated.Payload!.BootstrapToken });
        Assert.Equal(HttpStatusCode.OK, newTokenResponse.StatusCode);
    }

    [Fact]
    public async Task RevokedAgentAccessKey_BlocksAgentEndpoints()
    {
        await using var harness = await ControlPlaneApiHarness.CreateAsync();
        await harness.AuthenticateAsync();

        using var provisionResponse = await harness.Client.PostAsync("/api/agents/main/access-key", content: null);
        provisionResponse.EnsureSuccessStatusCode();
        var provisioned = await provisionResponse.Content.ReadFromJsonAsync<ControlActionResponse<AgentAccessKeyResponse>>();
        Assert.NotNull(provisioned);

        using var revokeResponse = await harness.Client.PostAsync("/api/agents/main/access-key/revoke", content: null);
        revokeResponse.EnsureSuccessStatusCode();

        using var agentClient = harness.CreateAgentClient(provisioned!.Payload!.AccessKey);
        using var configResponse = await agentClient.GetAsync("/agent-api/agents/main/config");
        Assert.Equal(HttpStatusCode.Unauthorized, configResponse.StatusCode);

        using var heartbeatResponse = await agentClient.PostAsJsonAsync("/agent-api/agents/main/heartbeat", new
        {
            status = "online",
            details = "stale",
            runtimeSessionId = "runtime-main-stale"
        });
        Assert.Equal(HttpStatusCode.Unauthorized, heartbeatResponse.StatusCode);
    }

    [Fact]
    public async Task OperatorProfile_ReturnsPersistedAdminIdentity()
    {
        await using var harness = await ControlPlaneApiHarness.CreateAsync();
        var persistedToken = await harness.BootstrapPersistedAdminAsync();
        await harness.AuthenticateWithBootstrapTokenAsync(persistedToken);

        var profile = await harness.Client.GetFromJsonAsync<OperatorProfileResponse>("/api/admin/me");

        Assert.NotNull(profile);
        Assert.True(profile!.Persisted);
        Assert.Equal("Primary Admin", profile.DisplayName);
    }

    private sealed class ControlPlaneApiHarness : IAsyncDisposable
    {
        private readonly WebApplicationFactory<Program> factory;
        private readonly string? previousBootstrapToken;
        private readonly string? previousSigningKey;
        private readonly string? previousDataDir;

        private ControlPlaneApiHarness(string rootPath, string bootstrapToken, string signingKey, WebApplicationFactory<Program> factory)
        {
            RootPath = rootPath;
            InstallBootstrapToken = bootstrapToken;
            this.factory = factory;
            previousBootstrapToken = Environment.GetEnvironmentVariable("NETBOT_CONTROL_BOOTSTRAP_TOKEN");
            previousSigningKey = Environment.GetEnvironmentVariable("NETBOT_CONTROL_JWT_SIGNING_KEY");
            previousDataDir = Environment.GetEnvironmentVariable("NETBOT_DATA_DIR");
            Environment.SetEnvironmentVariable("NETBOT_CONTROL_BOOTSTRAP_TOKEN", bootstrapToken);
            Environment.SetEnvironmentVariable("NETBOT_CONTROL_JWT_SIGNING_KEY", signingKey);
            Environment.SetEnvironmentVariable("NETBOT_DATA_DIR", rootPath);
            Client = factory.CreateClient();
            AnonymousClient = factory.CreateClient();
        }

        public string RootPath { get; }

        public string InstallBootstrapToken { get; }

        public HttpClient Client { get; }

        public HttpClient AnonymousClient { get; }

        public static async Task<ControlPlaneApiHarness> CreateAsync()
        {
            var rootPath = Path.Combine(Path.GetTempPath(), "netbot-control-api-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(rootPath);
            Directory.CreateDirectory(Path.Combine(rootPath, "groups"));
                        Directory.CreateDirectory(Path.Combine(rootPath, "channels", "test-channel"));
            Directory.CreateDirectory(Path.Combine(rootPath, "data", "ipc"));
            Directory.CreateDirectory(Path.Combine(rootPath, "data", "sessions", "main"));
            await File.WriteAllTextAsync(Path.Combine(rootPath, "data", "sessions", "main", "session.json"), "{}");
                        await File.WriteAllTextAsync(
                                Path.Combine(rootPath, "channels", "test-channel", "channel.json"),
                                """
                                {
                                    "id": "test-channel",
                                    "name": "Test Channel",
                                    "ownsJidPatterns": ["@test-channel$"],
                                    "env": [
                                        { "name": "TEST_ACCOUNT", "secret": false },
                                        { "name": "TEST_TOKEN", "secret": true }
                                    ]
                                }
                                """);

            var store = new SqliteNetbotStore(rootPath);
            await store.InitializeAsync();
            await store.SetRegisteredGroupAsync("main@g.us", new RegisteredGroup("Main", "main", ".*", DateTimeOffset.UtcNow, false, null));
            await store.SetSessionAsync("main", "session-1");
            await store.CreateTaskAsync(new ScheduledTask(
                Id: "task-1",
                GroupFolder: "main",
                ChatJid: "main@g.us",
                Prompt: "daily digest",
                ScheduleType: "interval",
                ScheduleValue: "60000",
                ContextMode: "isolated",
                NextRun: DateTimeOffset.UtcNow.AddMinutes(1),
                LastRun: null,
                LastResult: null,
                Status: "active",
                CreatedAt: DateTimeOffset.UtcNow));

            var bootstrapToken = "bootstrap-token-for-tests-1234567890";
            var signingKey = "signing-key-for-tests-1234567890-abcdef";

            var factory = new WebApplicationFactory<Program>().WithWebHostBuilder(builder =>
            {
                builder.ConfigureTestServices(_ => { });
                builder.ConfigureAppConfiguration((_, configBuilder) =>
                {
                    configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                    {
                        ["NETBOT_DATA_DIR"] = rootPath,
                        ["NETBOT_CONTROL_BOOTSTRAP_TOKEN"] = bootstrapToken,
                        ["NETBOT_CONTROL_JWT_SIGNING_KEY"] = signingKey,
                        ["NETBOT_CONTROL_TOKEN_ISSUER"] = "netbot-tests",
                        ["NETBOT_CONTROL_TOKEN_AUDIENCE"] = "netbot-tests-clients"
                    });
                });
            });

            return new ControlPlaneApiHarness(rootPath, bootstrapToken, signingKey, factory);
        }

        public async Task AuthenticateAsync()
        {
            using var response = await AnonymousClient.PostAsJsonAsync("/api/auth/token", new { bootstrapToken = InstallBootstrapToken });
            response.EnsureSuccessStatusCode();
            var payload = await response.Content.ReadFromJsonAsync<TokenExchangeResponse>()
                ?? throw new InvalidOperationException("Missing token response.");
            Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", payload.AccessToken);
        }

        public async Task<string> BootstrapPersistedAdminAsync(string? bootstrapToken = null)
        {
            var effectiveToken = bootstrapToken ?? "persisted-admin-token-12345678901234567890";
            using var response = await AnonymousClient.PostAsJsonAsync("/api/setup/bootstrap-admin", new
            {
                installToken = InstallBootstrapToken,
                displayName = "Primary Admin",
                bootstrapToken = effectiveToken
            });
            response.EnsureSuccessStatusCode();
            return effectiveToken;
        }

        public async Task AuthenticateWithBootstrapTokenAsync(string bootstrapToken)
        {
            using var response = await AnonymousClient.PostAsJsonAsync("/api/auth/token", new { bootstrapToken });
            response.EnsureSuccessStatusCode();
            var payload = await response.Content.ReadFromJsonAsync<TokenExchangeResponse>()
                ?? throw new InvalidOperationException("Missing token response.");
            Client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", payload.AccessToken);
        }

        public HttpClient CreateAgentClient(string accessKey)
        {
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Netbot-Agent-Key", accessKey);
            return client;
        }

        public HttpClient CreateRuntimeHeartbeatClient()
        {
            var client = factory.CreateClient();
            client.DefaultRequestHeaders.Add("X-Netbot-Control-Bootstrap-Token", InstallBootstrapToken);
            return client;
        }

        public async ValueTask DisposeAsync()
        {
            Client.Dispose();
            AnonymousClient.Dispose();
            await factory.DisposeAsync();
            Environment.SetEnvironmentVariable("NETBOT_CONTROL_BOOTSTRAP_TOKEN", previousBootstrapToken);
            Environment.SetEnvironmentVariable("NETBOT_CONTROL_JWT_SIGNING_KEY", previousSigningKey);
            Environment.SetEnvironmentVariable("NETBOT_DATA_DIR", previousDataDir);
            if (Directory.Exists(RootPath))
            {
                Directory.Delete(RootPath, recursive: true);
            }
        }
    }

    [CollectionDefinition(nameof(ControlPlaneApiCollection), DisableParallelization = true)]
    public sealed class ControlPlaneApiCollection;

    private sealed record TokenExchangeResponse(string AccessToken, DateTimeOffset ExpiresAt, string TokenType);

    private sealed record SetupStatusResponse(bool NeedsBootstrap, int AdminCount, bool InstallBootstrapConfigured);

    private sealed record ControlActionResponse<T>(bool Success, bool NotFound, string Message, T? Payload);

    private sealed record AgentAccessKeyResponse(string AgentId, string AgentName, string AccessKey, DateTimeOffset IssuedAt);

    private sealed record RotatedAdminTokenResponse(string AdminId, string DisplayName, string BootstrapToken, DateTimeOffset RotatedAt);

    private sealed record AgentConfigResponse(string AgentId, string Jid, string Name, string Folder, string? ParentFolder, bool IsEphemeral);

    private sealed record AdminAgentConfigResponse(string AgentId, string Jid, string Name, string Folder, string? ParentFolder, bool IsEphemeral, string TriggerPattern, bool RequiresTrigger, string? CurrentRuntimeSessionId, AdminAgentRuntimeResponse Runtime, DateTimeOffset GeneratedAt);

    private sealed record AdminAgentRuntimeResponse(
        string Engine,
        string? Model,
        string? ReasoningEffort,
        string? BotRuntimeImage,
        string CredentialStatus,
        IReadOnlyList<string> AllowedPermissions,
        IReadOnlyList<string> AllowedAgentTools,
        IReadOnlyList<AdminAgentToolResponse> AvailableAgentTools,
        IReadOnlyList<string> AllowedChannels,
        string? DefaultTargetJid,
        bool AllowCrossChannelResponses,
        string OverrideSource);

    private sealed record AdminAgentToolResponse(string Id, string DisplayName, string Description, bool SupportsSubAgents, bool SupportsTaskScheduling);

    private sealed record ChannelEndpointResponse(
        string EndpointId,
        string ChannelId,
        string DisplayName,
        string? AccountId,
        bool Enabled,
        IReadOnlyDictionary<string, string> Settings,
        IReadOnlyDictionary<string, string> SecretRefs,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt);

    private sealed record RouteBindingResponse(
        string BindingId,
        string AgentId,
        string? ChannelId,
        string? InstanceId,
        string? ChatJid,
        int Priority,
        bool Enabled,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt);

    private sealed record AgentLinkPolicyResponse(
        string SourceAgentId,
        string TargetAgentId,
        bool AllowMessages,
        bool AllowExternalDelivery,
        IReadOnlyList<string>? AllowedChannelIds,
        DateTimeOffset CreatedAt,
        DateTimeOffset UpdatedAt);

    private sealed record OperatorProfileResponse(string AdminId, string DisplayName, bool Persisted, DateTimeOffset? CreatedAt, DateTimeOffset? LastLoginAt);

    private sealed record AgentSummary(string Jid, string Name, string Folder);

    private sealed record RuntimeResponse(
        bool Configured,
        bool Ready,
        string Engine,
        string? Model,
        string? ReasoningEffort,
        string? BotRuntimeImage,
        string CredentialMode,
        string CredentialStatus,
        int StoredSessionCount,
        int SessionDirectoryCount,
        DateTimeOffset? NextTaskWake,
        int ActiveTaskCount,
        int DisabledTaskCount,
        IReadOnlyList<SystemHeartbeatResponse> Heartbeats,
        IReadOnlyList<AgentRuntimeResponse> AgentRuntimes);

    private sealed record AgentRuntimeResponse(
        string AgentId,
        string Jid,
        string Name,
        string Folder,
        bool IsEphemeral,
        string? CurrentRuntimeSessionId,
        bool Configured,
        bool Ready,
        string HealthStatus,
        string? HealthDetails,
        DateTimeOffset? LastHeartbeatAt,
        string? LastHeartbeatRuntimeSessionId,
        string Engine,
        string? Model,
        string? ReasoningEffort,
        string? BotRuntimeImage,
        string CredentialStatus,
        IReadOnlyList<string> AllowedPermissions,
        IReadOnlyList<string> AllowedAgentTools,
        IReadOnlyList<string> AllowedChannels,
        string? DefaultTargetJid,
        bool AllowCrossChannelResponses,
        string OverrideSource);

    private sealed record SystemHeartbeatResponse(
        string ComponentId,
        string ComponentType,
        string DisplayName,
        string Status,
        string? Detail,
        DateTimeOffset LastSeenAt,
        DateTimeOffset? LastHealthyAt,
        DateTimeOffset? NextExpectedAt,
        string? MetadataJson);
}