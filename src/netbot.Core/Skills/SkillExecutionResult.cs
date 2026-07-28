namespace netbot.Core.Skills;

public sealed record SkillExecutionResult(
    bool Succeeded,
    string? Output,
    string? Error,
    int ExitCode,
    ScriptRuntimeKind Runtime,
    TimeSpan Duration,
    bool TimedOut = false
);
