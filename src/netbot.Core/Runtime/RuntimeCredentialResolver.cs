namespace netbot.Core.Runtime;

public static class RuntimeCredentialResolver
{
    public static readonly string[] GitHubCredentialNames = ["COPILOT_GITHUB_TOKEN", "GH_TOKEN", "GITHUB_TOKEN"];
    public static readonly string[] RuntimeCredentialNames =
    [
        "COPILOT_GITHUB_TOKEN",
        "GH_TOKEN",
        "GITHUB_TOKEN",
        "OPENAI_API_KEY",
        "AZURE_OPENAI_API_KEY",
        "ANTHROPIC_AUTH_TOKEN",
        "ANTHROPIC_API_KEY"
    ];

    public static bool HasAnyRuntimeCredential()
    {
        return RuntimeCredentialNames.Any(HasResolvedValue);
    }

    public static bool HasResolvedValue(string name)
    {
        return TryGetResolvedValue(name, out _, out _);
    }

    public static string? GetFirstResolvedValue(params string[] names)
    {
        foreach (var name in names)
        {
            if (TryGetResolvedValue(name, out var value, out _))
            {
                return value;
            }
        }

        return null;
    }

    public static Dictionary<string, string>? BuildSecretEnvironment()
    {
        var secretEnvironment = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in RuntimeCredentialNames)
        {
            if (TryGetResolvedValue(name, out var value, out _))
            {
                secretEnvironment[name] = value;
            }
        }

        return secretEnvironment.Count == 0 ? null : secretEnvironment;
    }

    public static bool TryGetResolvedValue(string name, out string value, out string? error)
    {
        value = string.Empty;
        error = null;

        var directValue = Normalize(Environment.GetEnvironmentVariable(name));
        if (directValue is not null)
        {
            value = directValue;
            return true;
        }

        var fileVariable = $"{name}_FILE";
        var filePath = Normalize(Environment.GetEnvironmentVariable(fileVariable));
        if (filePath is null)
        {
            return false;
        }

        try
        {
            if (!File.Exists(filePath))
            {
                error = $"{fileVariable} points to a missing file: {filePath}";
                return false;
            }

            var fileValue = Normalize(File.ReadAllText(filePath));
            if (fileValue is null)
            {
                error = $"{fileVariable} points to an empty file: {filePath}";
                return false;
            }

            value = fileValue;
            return true;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            error = $"{fileVariable} could not be read: {ex.Message}";
            return false;
        }
    }

    public static string GetRuntimeCredentialMode()
    {
        if (HasResolvedValue("OPENAI_API_KEY"))
        {
            return "openai-byok";
        }

        if (HasResolvedValue("AZURE_OPENAI_API_KEY"))
        {
            return "azure-openai-byok";
        }

        if (HasResolvedValue("ANTHROPIC_AUTH_TOKEN"))
        {
            return "anthropic-auth-token";
        }

        if (HasResolvedValue("ANTHROPIC_API_KEY"))
        {
            return "anthropic-byok";
        }

        if (GitHubCredentialNames.Any(HasResolvedValue))
        {
            return "copilot-github-token";
        }

        return "missing";
    }

    public static string GetRuntimeCredentialStatus()
    {
        if (!HasAnyRuntimeCredential())
        {
            return "missing";
        }

        return TryGetRuntimeCredentialValidationError(out _) ? "invalid" : "configured";
    }

    public static bool TryGetRuntimeCredentialValidationError(out string? errorMessage)
    {
        foreach (var name in RuntimeCredentialNames)
        {
            if (!TryGetResolvedValue(name, out _, out var resolutionError) && !string.IsNullOrWhiteSpace(resolutionError))
            {
                errorMessage = resolutionError;
                return true;
            }
        }

        errorMessage = null;
        if (GetRuntimeCredentialMode() is not "copilot-github-token")
        {
            return false;
        }

        var token = GetFirstResolvedValue(GitHubCredentialNames);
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

    public static bool TryGetAnthropicCredential(out string value, out string? error)
    {
        if (TryGetResolvedValue("ANTHROPIC_AUTH_TOKEN", out value, out error))
        {
            return true;
        }

        return TryGetResolvedValue("ANTHROPIC_API_KEY", out value, out error);
    }

    public static bool LooksLikePlaceholderCredential(string value)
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

    public static bool LooksLikeGitHubToken(string value)
    {
        var trimmed = value.Trim();
        return trimmed.StartsWith("ghp_", StringComparison.Ordinal)
            || trimmed.StartsWith("github_pat_", StringComparison.Ordinal)
            || trimmed.StartsWith("ghu_", StringComparison.Ordinal)
            || trimmed.StartsWith("gho_", StringComparison.Ordinal)
            || trimmed.Length >= 30;
    }

    private static string? Normalize(string? value)
    {
        return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
    }
}