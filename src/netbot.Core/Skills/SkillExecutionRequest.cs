namespace netbot.Core.Skills;

public sealed record SkillExecutionRequest(
    string SkillName,
    SkillScript Script,
    string Input,
    string? GroupFolder = null,
    string? CorrelationId = null,
    TimeSpan? Timeout = null
);
