using netbot.Core.Skills;

namespace netbot.Infrastructure.Skills;

public sealed class SkillExecutionEngine : ISkillExecutionEngine
{
    private readonly IReadOnlyDictionary<ScriptRuntimeKind, ISkillScriptRuntime> runtimes;

    public SkillExecutionEngine(IEnumerable<ISkillScriptRuntime> runtimes)
    {
        this.runtimes = runtimes.ToDictionary(runtime => runtime.Kind);
    }

    public Task<SkillExecutionResult> ExecuteSkillAsync(SkillExecutionRequest request, CancellationToken cancellationToken = default)
    {
        if (!runtimes.TryGetValue(request.Script.Runtime, out var runtime))
        {
            throw new InvalidOperationException($"No runtime registered for script kind '{request.Script.Runtime}'.");
        }

        return runtime.ExecuteAsync(request, cancellationToken);
    }

    public IReadOnlyCollection<ScriptRuntimeKind> GetSupportedRuntimes()
    {
        return [.. runtimes.Keys];
    }
}
