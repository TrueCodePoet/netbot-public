using netbot.Core.Containers;
using netbot.Core.Skills;
using netbot.Infrastructure.Containers;

namespace netbot.Infrastructure.Skills;

public sealed record SkillContainerExecutionConfig(
    string Image,
    string? DockerfilePath,
    string? ContextPath,
    bool AutoBuild,
    bool AutoPull
);

public sealed class ContainerizedSkillExecutionEngine
{
    private readonly ILinuxContainerRunner containerRunner;
    private readonly ContainerImageManager imageManager;

    public ContainerizedSkillExecutionEngine(
        ILinuxContainerRunner containerRunner,
        ContainerImageManager imageManager)
    {
        this.containerRunner = containerRunner;
        this.imageManager = imageManager;
    }

    public async Task<SkillExecutionResult> ExecuteSkillAsync(
        SkillExecutionRequest request,
        SkillContainerExecutionConfig config,
        CancellationToken cancellationToken = default)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var timeout = request.Timeout ?? TimeSpan.FromMinutes(2);

        var workingDirectory = ResolveWorkingDirectory(request);
        var hostWorkingDirectory = ResolveHostWorkingDirectory(workingDirectory);
        var entryPoint = request.Script.EntryPoint
            ?? throw new InvalidOperationException("Skill script entry point is required.");

        var relativeEntry = ResolveRelativeEntryPoint(workingDirectory, entryPoint);
        var groupFolder = request.GroupFolder ?? "main";
        var containerRoot = $"/workspace/{groupFolder}";
        var containerEntry = $"{containerRoot}/{relativeEntry.Replace('\\', '/')}";

        await imageManager.EnsureImageAvailableAsync(
            config.Image,
            config.DockerfilePath is null || config.ContextPath is null
                ? null
                : new ContainerImageBuild(config.DockerfilePath, config.ContextPath),
            allowPull: config.AutoPull,
            allowBuild: config.AutoBuild,
            cancellationToken: cancellationToken);

        var command = BuildRuntimeCommand(request.Script.Runtime, containerEntry, request.Script.Arguments);

        var runRequest = new LinuxContainerRunRequest(
            Image: config.Image,
            Command: command,
            Mounts: [new ContainerMount(hostWorkingDirectory, containerRoot, ReadOnly: false)],
            Environment: request.Script.Environment,
            ContainerWorkingDirectory: containerRoot,
            GroupFolder: groupFolder,
            MainGroupFolder: "main",
            ContainerNamespaceRoot: "/workspace",
            StandardInput: request.Input,
            Timeout: timeout);

        try
        {
            var result = await containerRunner.RunAsync(runRequest, cancellationToken);
            var duration = DateTimeOffset.UtcNow - startedAt;
            var succeeded = result.ExitCode == 0 && !result.TimedOut;
            var output = succeeded
                ? result.StandardOutput
                : string.IsNullOrWhiteSpace(result.StandardError) ? result.StandardOutput : result.StandardError;

            return new SkillExecutionResult(
                Succeeded: succeeded,
                Output: string.IsNullOrWhiteSpace(output) ? null : output.Trim(),
                Error: succeeded ? null : (string.IsNullOrWhiteSpace(result.StandardError) ? "Script execution failed." : result.StandardError.Trim()),
                ExitCode: result.ExitCode,
                Runtime: request.Script.Runtime,
                Duration: duration,
                TimedOut: result.TimedOut);
        }
        catch (Exception ex)
        {
            var duration = DateTimeOffset.UtcNow - startedAt;
            return new SkillExecutionResult(
                Succeeded: false,
                Output: null,
                Error: ex.Message,
                ExitCode: -1,
                Runtime: request.Script.Runtime,
                Duration: duration,
                TimedOut: false);
        }
    }

    private static string ResolveWorkingDirectory(SkillExecutionRequest request)
    {
        if (!string.IsNullOrWhiteSpace(request.Script.WorkingDirectory))
        {
            return request.Script.WorkingDirectory;
        }

        var entryPoint = request.Script.EntryPoint
            ?? throw new InvalidOperationException("Skill script entry point is required.");

        var dir = Path.GetDirectoryName(entryPoint);
        if (string.IsNullOrWhiteSpace(dir))
        {
            throw new InvalidOperationException("Skill working directory could not be resolved.");
        }

        return dir;
    }

    private static string ResolveHostWorkingDirectory(string workingDirectory)
    {
        var containerRoot = Environment.GetEnvironmentVariable("NETBOT_CONTAINER_WORKSPACE_ROOT");
        var hostRoot = Environment.GetEnvironmentVariable("NETBOT_HOST_WORKSPACE_MOUNT");

        if (string.IsNullOrWhiteSpace(containerRoot)
            || string.IsNullOrWhiteSpace(hostRoot)
            || !workingDirectory.StartsWith(containerRoot, StringComparison.Ordinal))
        {
            return workingDirectory;
        }

        var suffix = workingDirectory.Substring(containerRoot.Length).TrimStart('/', '\\');
        return string.IsNullOrWhiteSpace(suffix)
            ? hostRoot
            : Path.Combine(hostRoot, suffix.Replace('/', Path.DirectorySeparatorChar));
    }

    private static string ResolveRelativeEntryPoint(string workingDirectory, string entryPoint)
    {
        var relative = Path.GetRelativePath(workingDirectory, entryPoint);
        if (relative.StartsWith("..", StringComparison.Ordinal) || Path.IsPathRooted(relative))
        {
            throw new InvalidOperationException("Skill entry point must be under the working directory for container execution.");
        }

        return relative;
    }

    private static IReadOnlyList<string> BuildRuntimeCommand(
        ScriptRuntimeKind runtime,
        string entryPoint,
        IReadOnlyList<string>? scriptArgs)
    {
        var args = new List<string>();

        switch (runtime)
        {
            case ScriptRuntimeKind.DotNet:
                var extension = Path.GetExtension(entryPoint).ToLowerInvariant();
                if (extension == ".csproj")
                {
                    args.AddRange(["dotnet", "run", "--project", entryPoint]);
                }
                else if (extension == ".csx")
                {
                    args.AddRange(["dotnet", "script", entryPoint]);
                }
                else if (extension == ".dll")
                {
                    args.AddRange(["dotnet", entryPoint]);
                }
                else
                {
                    args.AddRange(["dotnet", "run", "--project", entryPoint]);
                }
                break;
            case ScriptRuntimeKind.Python:
                args.AddRange(["python3", entryPoint]);
                break;
            case ScriptRuntimeKind.TypeScript:
                args.AddRange(["npx", "--yes", "tsx", entryPoint]);
                break;
            default:
                throw new InvalidOperationException($"Unsupported runtime '{runtime}'.");
        }

        if (scriptArgs is not null && scriptArgs.Count > 0)
        {
            args.AddRange(scriptArgs);
        }

        return args;
    }
}
