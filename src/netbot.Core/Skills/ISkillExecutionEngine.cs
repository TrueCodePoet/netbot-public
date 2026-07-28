namespace netbot.Core.Skills;

public interface ISkillExecutionEngine
{
    Task<SkillExecutionResult> ExecuteSkillAsync(SkillExecutionRequest request, CancellationToken cancellationToken = default);

    IReadOnlyCollection<ScriptRuntimeKind> GetSupportedRuntimes();
}
