namespace netbot.Core.Channels;

/// <summary>
/// Describes a channel skill: the image, required env vars, IPC protocol version,
/// restart policy, and JID ownership patterns. Loaded from channels/{id}/channel.json.
/// </summary>
public sealed record ChannelManifest(
    string Id,
    string Name,
    string? Description,
    string? Version,
    string? Image,
    string? Dockerfile,
    bool AutoBuild,
    bool AutoPull,
    string RestartPolicy,
    int MaxRestarts,
    string IpcProtocolVersion,
    IReadOnlyList<ChannelEnvSpec> Env,
    IReadOnlyList<ChannelMountSpec> Mounts,
    IReadOnlyList<string> OwnsJidPatterns,
    IReadOnlyList<string> Capabilities,
    IReadOnlyList<string> Ports);

/// <summary>Declares one env var required or optional by the channel container.</summary>
public sealed record ChannelEnvSpec(
    string Name,
    string? Description,
    bool Required,
    bool Secret);

/// <summary>Declares an additional host-to-container bind mount (e.g. auth state persistence).</summary>
public sealed record ChannelMountSpec(
    string HostPath,
    string ContainerPath,
    bool ReadOnly);
