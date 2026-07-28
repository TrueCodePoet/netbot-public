namespace netbot.Core.Skills;

public sealed record SkillScript(
    string Name,
    ScriptRuntimeKind Runtime,
    string EntryPoint,
    string? WorkingDirectory = null,
    IReadOnlyDictionary<string, string>? Environment = null,
    IReadOnlyList<string>? Arguments = null
);
