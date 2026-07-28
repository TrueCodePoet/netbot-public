using netbot.Core.Runtime;

namespace netbot.Core.Tests;

public sealed class RuntimeCredentialResolverTests : IDisposable
{
    private readonly Dictionary<string, string?> originalValues = new(StringComparer.Ordinal);
    private readonly List<string> tempFiles = [];

    [Fact]
    public void Resolver_UsesDirectEnvironmentValue_WhenPresent()
    {
        SetEnvironment("GITHUB_TOKEN", "github_pat_test");

        var resolved = RuntimeCredentialResolver.TryGetResolvedValue("GITHUB_TOKEN", out var value, out var error);

        Assert.True(resolved);
        Assert.Equal("github_pat_test", value);
        Assert.Null(error);
    }

    [Fact]
    public void Resolver_UsesFileValue_WhenDirectEnvironmentValueIsMissing()
    {
        var secretPath = CreateTempSecretFile("ghp_test\n");
        SetEnvironment("GITHUB_TOKEN_FILE", secretPath);

        var resolved = RuntimeCredentialResolver.TryGetResolvedValue("GITHUB_TOKEN", out var value, out var error);

        Assert.True(resolved);
        Assert.Equal("ghp_test", value);
        Assert.Null(error);
    }

    [Fact]
    public void Resolver_PrefersDirectEnvironmentValue_OverFileValue()
    {
        var secretPath = CreateTempSecretFile("ghp_test");
        SetEnvironment("GITHUB_TOKEN", "github_pat_test");
        SetEnvironment("GITHUB_TOKEN_FILE", secretPath);

        var resolved = RuntimeCredentialResolver.TryGetResolvedValue("GITHUB_TOKEN", out var value, out var error);

        Assert.True(resolved);
        Assert.Equal("github_pat_test", value);
        Assert.Null(error);
    }

    [Fact]
    public void Resolver_ReturnsError_ForMissingSecretFile()
    {
        SetEnvironment("GITHUB_TOKEN_FILE", Path.Combine(Path.GetTempPath(), $"netbot-missing-secret-{Guid.NewGuid():N}.txt"));

        var resolved = RuntimeCredentialResolver.TryGetResolvedValue("GITHUB_TOKEN", out _, out var error);

        Assert.False(resolved);
        Assert.Contains("GITHUB_TOKEN_FILE points to a missing file", error);
        Assert.True(RuntimeCredentialResolver.TryGetRuntimeCredentialValidationError(out var validationError));
        Assert.Equal(error, validationError);
    }

    [Fact]
    public void StatusAndMode_RecognizeFileBackedGitHubCredential()
    {
        var secretPath = CreateTempSecretFile("github_pat_test");
        SetEnvironment("COPILOT_GITHUB_TOKEN_FILE", secretPath);

        Assert.True(RuntimeCredentialResolver.HasAnyRuntimeCredential());
        Assert.Equal("copilot-github-token", RuntimeCredentialResolver.GetRuntimeCredentialMode());
        Assert.Equal("configured", RuntimeCredentialResolver.GetRuntimeCredentialStatus());

        var secrets = RuntimeCredentialResolver.BuildSecretEnvironment();
        Assert.NotNull(secrets);
        Assert.Equal("github_pat_test", secrets!["COPILOT_GITHUB_TOKEN"]);
    }

    [Fact]
    public void StatusAndMode_RecognizeFileBackedAnthropicAuthToken()
    {
        var secretPath = CreateTempSecretFile("claude_auth_token_abcdefghijklmnopqrstuvwxyz1234567890");
        SetEnvironment("ANTHROPIC_AUTH_TOKEN_FILE", secretPath);

        Assert.True(RuntimeCredentialResolver.HasAnyRuntimeCredential());
        Assert.Equal("anthropic-auth-token", RuntimeCredentialResolver.GetRuntimeCredentialMode());
        Assert.Equal("configured", RuntimeCredentialResolver.GetRuntimeCredentialStatus());

        var resolved = RuntimeCredentialResolver.TryGetAnthropicCredential(out var credential, out var error);
        Assert.True(resolved);
        Assert.Equal("claude_auth_token_abcdefghijklmnopqrstuvwxyz1234567890", credential);
        Assert.Null(error);

        var secrets = RuntimeCredentialResolver.BuildSecretEnvironment();
        Assert.NotNull(secrets);
        Assert.Equal("claude_auth_token_abcdefghijklmnopqrstuvwxyz1234567890", secrets!["ANTHROPIC_AUTH_TOKEN"]);
    }

    [Fact]
    public void AnthropicCredential_PrefersAuthToken_OverApiKey()
    {
        SetEnvironment("ANTHROPIC_AUTH_TOKEN", "claude_auth_token_abcdefghijklmnopqrstuvwxyz1234567890");
        SetEnvironment("ANTHROPIC_API_KEY", "sk-ant-api03-abcdefghijklmnopqrstuvwxyz1234567890");

        var resolved = RuntimeCredentialResolver.TryGetAnthropicCredential(out var credential, out var error);

        Assert.True(resolved);
        Assert.Equal("claude_auth_token_abcdefghijklmnopqrstuvwxyz1234567890", credential);
        Assert.Null(error);
        Assert.Equal("anthropic-auth-token", RuntimeCredentialResolver.GetRuntimeCredentialMode());
    }

    public void Dispose()
    {
        foreach (var pair in originalValues)
        {
            Environment.SetEnvironmentVariable(pair.Key, pair.Value);
        }

        foreach (var path in tempFiles)
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
    }

    private void SetEnvironment(string name, string? value)
    {
        if (!originalValues.ContainsKey(name))
        {
            originalValues[name] = Environment.GetEnvironmentVariable(name);
        }

        Environment.SetEnvironmentVariable(name, value);
    }

    private string CreateTempSecretFile(string content)
    {
        var path = Path.Combine(Path.GetTempPath(), $"netbot-secret-{Guid.NewGuid():N}.txt");
        File.WriteAllText(path, content);
        tempFiles.Add(path);
        return path;
    }
}