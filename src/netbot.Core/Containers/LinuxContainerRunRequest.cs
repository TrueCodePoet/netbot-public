namespace netbot.Core.Containers;

public sealed record LinuxContainerRunRequest(
    string Image,
    IReadOnlyList<string> Command,
    IReadOnlyList<ContainerMount>? Mounts = null,
    IReadOnlyDictionary<string, string>? Environment = null,
    IReadOnlyDictionary<string, string>? SecretEnvironment = null,
    IReadOnlyList<string>? AdditionalAllowedContainerPaths = null,
    string? ContainerWorkingDirectory = null,
    string GroupFolder = "main",
    string MainGroupFolder = "main",
    string ContainerNamespaceRoot = "/groups",
    string? StandardInput = null,
    TimeSpan? Timeout = null,
    // Resource limits — passed as --memory / --cpus docker flags when set.
    string? MemoryLimit = null,
    string? CpuLimit = null,
    Action<ContainerStreamEvent>? OnStreamEvent = null
);
