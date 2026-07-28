using netbot.Infrastructure.Containers;
using System.Text.Json;

namespace netbot.Infrastructure.Tests;

public sealed class HostMountAllowlistPolicyTests
{
    [Fact]
    public void GetDefaultPath_ReturnsNetbotConfigPath()
    {
        var path = HostMountAllowlistPolicy.GetDefaultPath();
        Assert.EndsWith(Path.Combine(".config", "netbot", "mount-allowlist.json"), path, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task IsAllowed_UsesAllowlistPrefixes()
    {
        var root = Path.Combine(Path.GetTempPath(), "netbot-allowlist-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var allowed = Path.Combine(root, "allowed");
            var blocked = Path.Combine(root, "blocked");
            Directory.CreateDirectory(allowed);
            Directory.CreateDirectory(blocked);

            var allowlistPath = Path.Combine(root, "mount-allowlist.json");
            var payload = JsonSerializer.Serialize(new { Allow = new[] { allowed } });
            await File.WriteAllTextAsync(allowlistPath, payload);

            var policy = new HostMountAllowlistPolicy(allowlistPath);

            Assert.True(policy.IsAllowed(Path.Combine(allowed, "subfolder")));
            Assert.False(policy.IsAllowed(Path.Combine(blocked, "subfolder")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task IsAllowed_BlocksSensitivePathMarkersEvenIfAllowlisted()
    {
        var root = Path.Combine(Path.GetTempPath(), "netbot-allowlist-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var sensitive = Path.Combine(root, ".ssh");
            Directory.CreateDirectory(sensitive);

            var allowlistPath = Path.Combine(root, "mount-allowlist.json");
            var payload = JsonSerializer.Serialize(new { Allow = new[] { root } });
            await File.WriteAllTextAsync(allowlistPath, payload);

            var policy = new HostMountAllowlistPolicy(allowlistPath);
            Assert.False(policy.IsAllowed(Path.Combine(sensitive, "id_rsa")));
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }
}
