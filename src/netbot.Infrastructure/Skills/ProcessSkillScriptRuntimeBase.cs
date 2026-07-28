using System.Diagnostics;
using System.Text;
using netbot.Core.Skills;

namespace netbot.Infrastructure.Skills;

public abstract class ProcessSkillScriptRuntimeBase : ISkillScriptRuntime
{
    public abstract ScriptRuntimeKind Kind { get; }

    public async Task<SkillExecutionResult> ExecuteAsync(SkillExecutionRequest request, CancellationToken cancellationToken = default)
    {
        var startedAt = DateTimeOffset.UtcNow;
        var timeout = request.Timeout ?? TimeSpan.FromMinutes(2);
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);

        var runtimeRequest = BuildRuntimeRequest(request);
        var processStartInfo = new ProcessStartInfo
        {
            FileName = runtimeRequest.Command,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = string.IsNullOrWhiteSpace(runtimeRequest.WorkingDirectory)
                ? Environment.CurrentDirectory
                : runtimeRequest.WorkingDirectory
        };

        foreach (var argument in runtimeRequest.Arguments)
        {
            processStartInfo.ArgumentList.Add(argument);
        }

        if (runtimeRequest.Environment is not null)
        {
            foreach (var (key, value) in runtimeRequest.Environment)
            {
                processStartInfo.Environment[key] = value;
            }
        }

        using var process = new Process { StartInfo = processStartInfo };
        try
        {
            process.Start();

            if (!string.IsNullOrEmpty(request.Input))
            {
                await process.StandardInput.WriteAsync(request.Input.AsMemory(), timeoutCts.Token);
            }

            process.StandardInput.Close();

            var stdOutTask = process.StandardOutput.ReadToEndAsync(timeoutCts.Token);
            var stdErrTask = process.StandardError.ReadToEndAsync(timeoutCts.Token);
            await process.WaitForExitAsync(timeoutCts.Token);

            var stdOut = (await stdOutTask).Trim();
            var stdErr = (await stdErrTask).Trim();
            var duration = DateTimeOffset.UtcNow - startedAt;

            var succeeded = process.ExitCode == 0;
            var output = succeeded
                ? stdOut
                : string.IsNullOrWhiteSpace(stdErr) ? stdOut : stdErr;

            return new SkillExecutionResult(
                Succeeded: succeeded,
                Output: string.IsNullOrWhiteSpace(output) ? null : output,
                Error: succeeded ? null : (string.IsNullOrWhiteSpace(stdErr) ? "Script execution failed." : stdErr),
                ExitCode: process.ExitCode,
                Runtime: Kind,
                Duration: duration,
                TimedOut: false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKillProcess(process);
            var duration = DateTimeOffset.UtcNow - startedAt;
            return new SkillExecutionResult(
                Succeeded: false,
                Output: null,
                Error: $"Script execution timed out after {timeout.TotalSeconds:0.#} seconds.",
                ExitCode: -1,
                Runtime: Kind,
                Duration: duration,
                TimedOut: true);
        }
        catch (Exception ex)
        {
            TryKillProcess(process);
            var duration = DateTimeOffset.UtcNow - startedAt;
            return new SkillExecutionResult(
                Succeeded: false,
                Output: null,
                Error: ex.Message,
                ExitCode: -1,
                Runtime: Kind,
                Duration: duration,
                TimedOut: false);
        }
    }

    protected abstract ProcessRuntimeRequest BuildRuntimeRequest(SkillExecutionRequest request);

    protected static string[] MergeArguments(IReadOnlyList<string>? defaultArgs, IReadOnlyList<string>? scriptArgs)
    {
        if ((defaultArgs is null || defaultArgs.Count == 0) && (scriptArgs is null || scriptArgs.Count == 0))
        {
            return [];
        }

        var values = new List<string>();
        if (defaultArgs is not null)
        {
            values.AddRange(defaultArgs);
        }

        if (scriptArgs is not null)
        {
            values.AddRange(scriptArgs);
        }

        return [.. values];
    }

    private static void TryKillProcess(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch
        {
        }
    }

    protected sealed record ProcessRuntimeRequest(
        string Command,
        IReadOnlyList<string> Arguments,
        string? WorkingDirectory,
        IReadOnlyDictionary<string, string>? Environment
    );
}
