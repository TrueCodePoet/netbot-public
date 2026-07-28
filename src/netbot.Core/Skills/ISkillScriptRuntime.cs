namespace netbot.Core.Skills;

public interface ISkillScriptRuntime
{
    ScriptRuntimeKind Kind { get; }

    Task<SkillExecutionResult> ExecuteAsync(SkillExecutionRequest request, CancellationToken cancellationToken = default);
}
