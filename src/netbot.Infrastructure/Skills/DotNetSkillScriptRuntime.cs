using netbot.Core.Skills;

namespace netbot.Infrastructure.Skills;

public sealed class DotNetSkillScriptRuntime : ProcessSkillScriptRuntimeBase
{
    private readonly string dotnetCommand;

    public DotNetSkillScriptRuntime(string dotnetCommand = "dotnet")
    {
        this.dotnetCommand = dotnetCommand;
    }

    public override ScriptRuntimeKind Kind => ScriptRuntimeKind.DotNet;

    protected override ProcessRuntimeRequest BuildRuntimeRequest(SkillExecutionRequest request)
    {
        var entryPoint = request.Script.EntryPoint;
        if (string.IsNullOrWhiteSpace(entryPoint))
        {
            throw new InvalidOperationException("Skill script entry point is required.");
        }

        var extension = Path.GetExtension(entryPoint).ToLowerInvariant();
        IReadOnlyList<string> args;

        switch (extension)
        {
            case ".csproj":
                args = MergeArguments(["run", "--project", entryPoint], request.Script.Arguments);
                break;

            case ".csx":
                args = MergeArguments(["script", entryPoint], request.Script.Arguments);
                break;

            case ".dll":
                args = MergeArguments([entryPoint], request.Script.Arguments);
                break;

            default:
                args = MergeArguments(["run", "--project", entryPoint], request.Script.Arguments);
                break;
        }

        return new ProcessRuntimeRequest(
            Command: dotnetCommand,
            Arguments: args,
            WorkingDirectory: request.Script.WorkingDirectory,
            Environment: request.Script.Environment);
    }
}
