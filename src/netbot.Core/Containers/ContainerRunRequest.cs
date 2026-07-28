namespace netbot.Core.Containers;

public sealed record ContainerRunRequest(
    string Executable,
    IReadOnlyList<string> Arguments,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string>? Environment = null,
    IReadOnlyList<string>? HostMountPaths = null,
    string? StandardInput = null,
    TimeSpan? Timeout = null,
    TimeSpan? IdleTimeout = null,
    Action<ContainerStreamEvent>? OnStreamEvent = null);
