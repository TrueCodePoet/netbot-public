using System.Text.Json;
using System.Text.Json.Serialization;
using netbot.Core.Channels;

namespace netbot.Infrastructure.Channels;

/// <summary>
/// Scans the channels/ directory for channel.json manifests and deserializes them
/// into ChannelManifest records. Invalid manifests are skipped with a logged warning.
/// </summary>
public static class ChannelManifestLoader
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    public static async Task<IReadOnlyList<ChannelManifest>> LoadAsync(string rootPath)
    {
        var channelsDir = Path.Combine(rootPath, "channels");
        if (!Directory.Exists(channelsDir))
        {
            return [];
        }

        var manifests = new List<ChannelManifest>();

        foreach (var dir in Directory.EnumerateDirectories(channelsDir).OrderBy(d => d))
        {
            var manifestPath = Path.Combine(dir, "channel.json");
            if (!File.Exists(manifestPath))
            {
                continue;
            }

            try
            {
                var json = await File.ReadAllTextAsync(manifestPath);
                var doc = JsonSerializer.Deserialize<ChannelManifestDocument>(json, JsonOptions);
                if (doc is null)
                {
                    Console.Error.WriteLine($"[channels] skipping empty manifest: {manifestPath}");
                    continue;
                }

                if (string.IsNullOrWhiteSpace(doc.Id) || string.IsNullOrWhiteSpace(doc.Name))
                {
                    Console.Error.WriteLine($"[channels] manifest missing id or name, skipping: {manifestPath}");
                    continue;
                }

                manifests.Add(MapDocument(doc, dir));
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine($"[channels] invalid manifest at {manifestPath}: {ex.Message}");
            }
        }

        return manifests;
    }

    private static ChannelManifest MapDocument(ChannelManifestDocument doc, string manifestDir)
    {
        // Resolve relative dockerfile path against manifest directory
        string? resolvedDockerfile = null;
        if (!string.IsNullOrWhiteSpace(doc.Dockerfile))
        {
            resolvedDockerfile = Path.IsPathRooted(doc.Dockerfile)
                ? doc.Dockerfile
                : Path.GetFullPath(Path.Combine(manifestDir, doc.Dockerfile));
        }

        return new ChannelManifest(
            Id: doc.Id!,
            Name: doc.Name!,
            Description: doc.Description,
            Version: doc.Version,
            Image: doc.Image,
            Dockerfile: resolvedDockerfile,
            AutoBuild: doc.AutoBuild,
            AutoPull: doc.AutoPull,
            RestartPolicy: doc.RestartPolicy ?? "on-failure",
            MaxRestarts: doc.MaxRestarts > 0 ? doc.MaxRestarts : 5,
            IpcProtocolVersion: doc.IpcProtocolVersion ?? "1",
            Env: doc.Env?.Select(e => new ChannelEnvSpec(
                Name: e.Name ?? string.Empty,
                Description: e.Description,
                Required: e.Required,
                Secret: e.Secret)).ToArray() ?? [],
            Mounts: doc.Mounts?.Select(m => new ChannelMountSpec(
                HostPath: m.HostPath ?? string.Empty,
                ContainerPath: m.ContainerPath ?? string.Empty,
                ReadOnly: m.ReadOnly)).ToArray() ?? [],
            OwnsJidPatterns: doc.OwnsJidPatterns ?? [],
            Capabilities: doc.Capabilities ?? [],
            Ports: doc.Ports ?? []);
    }

    // ─── JSON deserialization models ───────────────────────────────────────

    private sealed class ChannelManifestDocument
    {
        public string? Id { get; set; }
        public string? Name { get; set; }
        public string? Description { get; set; }
        public string? Version { get; set; }
        public string? Image { get; set; }
        public string? Dockerfile { get; set; }
        public bool AutoBuild { get; set; }
        public bool AutoPull { get; set; } = true;
        public string? RestartPolicy { get; set; }
        public int MaxRestarts { get; set; } = 5;
        public string? IpcProtocolVersion { get; set; }
        public EnvSpecDocument[]? Env { get; set; }
        public MountSpecDocument[]? Mounts { get; set; }
        public string[]? OwnsJidPatterns { get; set; }
        public string[]? Capabilities { get; set; }
        public string[]? Ports { get; set; }
    }

    private sealed class EnvSpecDocument
    {
        public string? Name { get; set; }
        public string? Description { get; set; }
        public bool Required { get; set; }
        public bool Secret { get; set; }
    }

    private sealed class MountSpecDocument
    {
        public string? HostPath { get; set; }
        public string? ContainerPath { get; set; }
        public bool ReadOnly { get; set; } = true;
    }
}
