extern alias ApiApp;
extern alias WebApp;

using System.Net.Http.Headers;
using System.Net.Http.Json;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using netbot.Core.Storage;
using netbot.Infrastructure.Storage;
using ApiProgram = ApiApp::Program;
using WebProgram = WebApp::Program;

namespace netbot.Web.Tests;

public sealed class WebSmokeTests : IClassFixture<WebSmokeHarness>
{
    private readonly WebSmokeHarness harness;

    public WebSmokeTests(WebSmokeHarness harness)
    {
        this.harness = harness;
    }

    [Theory]
    [InlineData("/", "netbot Control Plane")]
    [InlineData("/setup", "First-Run Setup")]
    [InlineData("/login", "Operator Login")]
    [InlineData("/settings", "Operator Settings")]
    [InlineData("/agents", "Agents")]
    public async Task ControlPages_RenderCoreContent(string path, string expectedText)
    {
        using var client = harness.CreateClient();

        using var response = await client.GetAsync(path);
        response.EnsureSuccessStatusCode();

        var html = await response.Content.ReadAsStringAsync();
        Assert.Contains(expectedText, html, StringComparison.Ordinal);
        Assert.Contains("netbot", html, StringComparison.OrdinalIgnoreCase);
    }
}

public sealed class WebSmokeHarness : IAsyncLifetime, IDisposable
{
    private const string InstallBootstrapToken = "bootstrap-token-for-web-tests-1234567890";
    private const string PersistedBootstrapToken = "persisted-admin-token-for-web-tests-1234567890";
    private const string SigningKey = "signing-key-for-web-tests-1234567890-abcdef";

    private WebApplicationFactory<ApiProgram>? apiFactory;
    private WebApplicationFactory<WebProgram>? webFactory;
    private string? previousBootstrapToken;
    private string? previousSigningKey;
    private string? previousDataDir;
    private string? previousIssuer;
    private string? previousAudience;
    private string? previousWebBootstrapToken;
    private string? previousApiBaseUrl;

    public string RootPath { get; private set; } = string.Empty;

    public Task InitializeAsync()
    {
        RootPath = Path.Combine(Path.GetTempPath(), "netbot-web-tests", Guid.NewGuid().ToString("N"));
        return InitializeCoreAsync();
    }

    public async Task DisposeAsync()
    {
        if (webFactory is not null)
        {
            await webFactory.DisposeAsync();
        }

        if (apiFactory is not null)
        {
            await apiFactory.DisposeAsync();
        }

        Environment.SetEnvironmentVariable("NETBOT_CONTROL_BOOTSTRAP_TOKEN", previousBootstrapToken);
        Environment.SetEnvironmentVariable("NETBOT_CONTROL_JWT_SIGNING_KEY", previousSigningKey);
        Environment.SetEnvironmentVariable("NETBOT_DATA_DIR", previousDataDir);
        Environment.SetEnvironmentVariable("NETBOT_CONTROL_TOKEN_ISSUER", previousIssuer);
        Environment.SetEnvironmentVariable("NETBOT_CONTROL_TOKEN_AUDIENCE", previousAudience);
        Environment.SetEnvironmentVariable("NETBOT_WEB_BOOTSTRAP_TOKEN", previousWebBootstrapToken);
        Environment.SetEnvironmentVariable("NETBOT_CONTROL_API_BASE_URL", previousApiBaseUrl);

        if (!string.IsNullOrWhiteSpace(RootPath) && Directory.Exists(RootPath))
        {
            Directory.Delete(RootPath, recursive: true);
        }
    }

    public HttpClient CreateClient()
    {
        if (webFactory is null)
        {
            throw new InvalidOperationException("Web smoke harness is not initialized.");
        }

        return webFactory.CreateClient(new WebApplicationFactoryClientOptions
        {
            AllowAutoRedirect = true
        });
    }

    public void Dispose()
    {
    }

    private async Task InitializeCoreAsync()
    {
        previousBootstrapToken = Environment.GetEnvironmentVariable("NETBOT_CONTROL_BOOTSTRAP_TOKEN");
        previousSigningKey = Environment.GetEnvironmentVariable("NETBOT_CONTROL_JWT_SIGNING_KEY");
        previousDataDir = Environment.GetEnvironmentVariable("NETBOT_DATA_DIR");
        previousIssuer = Environment.GetEnvironmentVariable("NETBOT_CONTROL_TOKEN_ISSUER");
        previousAudience = Environment.GetEnvironmentVariable("NETBOT_CONTROL_TOKEN_AUDIENCE");
        previousWebBootstrapToken = Environment.GetEnvironmentVariable("NETBOT_WEB_BOOTSTRAP_TOKEN");
        previousApiBaseUrl = Environment.GetEnvironmentVariable("NETBOT_CONTROL_API_BASE_URL");

        Environment.SetEnvironmentVariable("NETBOT_DATA_DIR", RootPath);
        Environment.SetEnvironmentVariable("NETBOT_CONTROL_BOOTSTRAP_TOKEN", InstallBootstrapToken);
        Environment.SetEnvironmentVariable("NETBOT_CONTROL_JWT_SIGNING_KEY", SigningKey);
        Environment.SetEnvironmentVariable("NETBOT_CONTROL_TOKEN_ISSUER", "netbot-web-tests");
        Environment.SetEnvironmentVariable("NETBOT_CONTROL_TOKEN_AUDIENCE", "netbot-web-tests-clients");
        Environment.SetEnvironmentVariable("NETBOT_WEB_BOOTSTRAP_TOKEN", PersistedBootstrapToken);
        Environment.SetEnvironmentVariable("NETBOT_CONTROL_API_BASE_URL", "http://localhost/");

        Directory.CreateDirectory(RootPath);
        Directory.CreateDirectory(Path.Combine(RootPath, "groups"));
        Directory.CreateDirectory(Path.Combine(RootPath, "data", "ipc"));
        Directory.CreateDirectory(Path.Combine(RootPath, "data", "sessions", "main"));
        await File.WriteAllTextAsync(Path.Combine(RootPath, "data", "sessions", "main", "session.json"), "{}");

        var store = new SqliteNetbotStore(RootPath);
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

        apiFactory = new WebApplicationFactory<ApiProgram>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureTestServices(_ => { });
            builder.ConfigureAppConfiguration((_, configBuilder) =>
            {
                configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["NETBOT_DATA_DIR"] = RootPath,
                    ["NETBOT_CONTROL_BOOTSTRAP_TOKEN"] = InstallBootstrapToken,
                    ["NETBOT_CONTROL_JWT_SIGNING_KEY"] = SigningKey,
                    ["NETBOT_CONTROL_TOKEN_ISSUER"] = "netbot-web-tests",
                    ["NETBOT_CONTROL_TOKEN_AUDIENCE"] = "netbot-web-tests-clients"
                });
            });
        });

        await BootstrapPersistedAdminAsync();

        webFactory = new WebApplicationFactory<WebProgram>().WithWebHostBuilder(builder =>
        {
            builder.ConfigureAppConfiguration((_, configBuilder) =>
            {
                configBuilder.AddInMemoryCollection(new Dictionary<string, string?>
                {
                    ["NETBOT_CONTROL_API_BASE_URL"] = "http://localhost/",
                    ["NETBOT_WEB_BOOTSTRAP_TOKEN"] = PersistedBootstrapToken,
                    ["NETBOT_CONTROL_BOOTSTRAP_TOKEN"] = InstallBootstrapToken
                });
            });

            builder.ConfigureTestServices(services =>
            {
                services.RemoveAll<IHttpClientFactory>();
                services.AddSingleton<IHttpClientFactory>(_ => new TestServerHttpClientFactory(apiFactory));
            });
        });
    }

    private async Task BootstrapPersistedAdminAsync()
    {
        if (apiFactory is null)
        {
            throw new InvalidOperationException("API factory is not initialized.");
        }

        using var client = apiFactory.CreateClient();
        using var response = await client.PostAsJsonAsync("/api/setup/bootstrap-admin", new
        {
            installToken = InstallBootstrapToken,
            displayName = "Primary Admin",
            bootstrapToken = PersistedBootstrapToken
        });
        response.EnsureSuccessStatusCode();

        using var authResponse = await client.PostAsJsonAsync("/api/auth/token", new
        {
            bootstrapToken = PersistedBootstrapToken
        });
        authResponse.EnsureSuccessStatusCode();

        var tokenPayload = await authResponse.Content.ReadFromJsonAsync<TokenExchangeResponse>()
            ?? throw new InvalidOperationException("Missing token exchange payload.");

        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", tokenPayload.AccessToken);
        using var heartbeatResponse = await client.PostAsync("/api/agents/main/access-key", content: null);
        heartbeatResponse.EnsureSuccessStatusCode();
    }

    private sealed class TestServerHttpClientFactory : IHttpClientFactory
    {
        private readonly WebApplicationFactory<ApiProgram> apiFactory;

        public TestServerHttpClientFactory(WebApplicationFactory<ApiProgram> apiFactory)
        {
            this.apiFactory = apiFactory;
        }

        public HttpClient CreateClient(string name)
        {
            var client = apiFactory.Server.CreateClient();
            client.BaseAddress = new Uri("http://localhost/");
            return client;
        }
    }

    private sealed record TokenExchangeResponse(string AccessToken, DateTimeOffset ExpiresAt, string TokenType);
}