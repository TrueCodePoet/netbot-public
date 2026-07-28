namespace netbot.Core.Containers;

public sealed record ContainerMount(
    string HostPath,
    string ContainerPath,
    bool ReadOnly = true
);
