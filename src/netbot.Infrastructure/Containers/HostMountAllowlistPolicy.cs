using netbot.Core.Containers;
using System.Text.Json;

namespace netbot.Infrastructure.Containers;

public sealed class HostMountAllowlistPolicy : IHostMountPolicy
{
    private readonly string[] allowedPrefixes;
    private static readonly string[] BlockedPathMarkers =
    [
        ".ssh",
        ".gnupg",
        ".aws",
        ".config/1password",
        ".config\\1password",
        "/etc",
        "\\windows\\system32"
    ];

    public HostMountAllowlistPolicy(string allowlistPath)
    {
        AllowlistPath = allowlistPath;
        allowedPrefixes = LoadAllowedPrefixes(allowlistPath);
    }

    public string AllowlistPath { get; }

    public bool IsAllowed(string hostPath)
    {
        if (string.IsNullOrWhiteSpace(hostPath))
        {
            return false;
        }

        var fullPath = Path.GetFullPath(hostPath);
        if (IsBlocked(fullPath))
        {
            return false;
        }

        return allowedPrefixes.Any(prefix => fullPath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase));
    }

    public static string GetDefaultPath()
    {
        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        return Path.Combine(home, ".config", "netbot", "mount-allowlist.json");
    }

    private static string[] LoadAllowedPrefixes(string allowlistPath)
    {
        if (!File.Exists(allowlistPath))
        {
            return Array.Empty<string>();
        }

        using var stream = File.OpenRead(allowlistPath);
        var config = JsonSerializer.Deserialize<MountAllowlistConfig>(stream);
        if (config?.Allow is null)
        {
            return Array.Empty<string>();
        }

        return config.Allow
            .Where(path => !string.IsNullOrWhiteSpace(path))
            .Select(Path.GetFullPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private static bool IsBlocked(string fullPath)
    {
        foreach (var marker in BlockedPathMarkers)
        {
            if (fullPath.Contains(marker, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private sealed record MountAllowlistConfig(string[] Allow);
}
