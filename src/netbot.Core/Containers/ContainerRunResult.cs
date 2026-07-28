namespace netbot.Core.Containers;

public sealed record ContainerRunResult(
    int ExitCode,
    string StandardOutput,
    string StandardError,
    bool TimedOut
);
