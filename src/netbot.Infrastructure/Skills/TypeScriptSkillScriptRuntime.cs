using netbot.Core.Skills;

namespace netbot.Infrastructure.Skills;

public sealed class TypeScriptSkillScriptRuntime : ProcessSkillScriptRuntimeBase
{
    private readonly string command;
    private readonly string launcher;
    private readonly IReadOnlyList<string>? preludeArgs;

    public TypeScriptSkillScriptRuntime(string? command = null, string launcher = "tsx")
    {
        this.launcher = launcher;

        if (string.IsNullOrWhiteSpace(command))
        {
            if (OperatingSystem.IsWindows())
            {
                this.command = "cmd";
                this.preludeArgs = ["/c", "npx", "--yes", launcher];
            }
            else
            {
                this.command = "npx";
                this.preludeArgs = ["--yes", launcher];
            }
        }
        else
        {
            this.command = command;
            this.preludeArgs = ["--yes", launcher];
        }
    }

    public override ScriptRuntimeKind Kind => ScriptRuntimeKind.TypeScript;

    protected override ProcessRuntimeRequest BuildRuntimeRequest(SkillExecutionRequest request)
    {
        var entryPoint = request.Script.EntryPoint;
        if (string.IsNullOrWhiteSpace(entryPoint))
        {
            throw new InvalidOperationException("Skill script entry point is required.");
        }

        var baseArgs = preludeArgs is null
            ? new[] { entryPoint }
            : [.. preludeArgs, entryPoint];
        var args = MergeArguments(baseArgs, request.Script.Arguments);
        return new ProcessRuntimeRequest(
            Command: command,
            Arguments: args,
            WorkingDirectory: request.Script.WorkingDirectory,
            Environment: request.Script.Environment);
    }
}
