using netbot.Core.Skills;

namespace netbot.Infrastructure.Skills;

public sealed class PythonSkillScriptRuntime : ProcessSkillScriptRuntimeBase
{
    private readonly string pythonCommand;
    private readonly IReadOnlyList<string>? pythonPreludeArgs;

    public PythonSkillScriptRuntime(string? pythonCommand = null)
    {
        if (string.IsNullOrWhiteSpace(pythonCommand))
        {
            if (OperatingSystem.IsWindows())
            {
                this.pythonCommand = "py";
                this.pythonPreludeArgs = ["-3"];
            }
            else
            {
                this.pythonCommand = "python";
                this.pythonPreludeArgs = null;
            }
        }
        else
        {
            this.pythonCommand = pythonCommand;
            this.pythonPreludeArgs = null;
        }
    }

    public override ScriptRuntimeKind Kind => ScriptRuntimeKind.Python;

    protected override ProcessRuntimeRequest BuildRuntimeRequest(SkillExecutionRequest request)
    {
        var entryPoint = request.Script.EntryPoint;
        if (string.IsNullOrWhiteSpace(entryPoint))
        {
            throw new InvalidOperationException("Skill script entry point is required.");
        }

        var baseArgs = pythonPreludeArgs is null
            ? new[] { entryPoint }
            : [.. pythonPreludeArgs, entryPoint];
        var args = MergeArguments(baseArgs, request.Script.Arguments);
        return new ProcessRuntimeRequest(
            Command: pythonCommand,
            Arguments: args,
            WorkingDirectory: request.Script.WorkingDirectory,
            Environment: request.Script.Environment);
    }
}
