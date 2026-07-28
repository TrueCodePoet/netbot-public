using netbot.Core.Containers;
using netbot.Core.Observability;
using netbot.Core.Errors;
using System.Diagnostics;
using System.Text;

namespace netbot.Infrastructure.Containers;

public sealed class ProcessContainerRunner : IContainerRunner
{
    private readonly IHostMountPolicy? hostMountPolicy;
    private readonly IContainerProcessObserver? processObserver;

    public ProcessContainerRunner(IHostMountPolicy? hostMountPolicy = null, IContainerProcessObserver? processObserver = null)
    {
        this.hostMountPolicy = hostMountPolicy;
        this.processObserver = processObserver;
    }

    public async Task<ContainerRunResult> RunAsync(ContainerRunRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Executable))
        {
            throw new NetbotException(NetbotErrorCode.InvalidRequest, "Executable is required.");
        }

        ValidateHostMounts(request);
        var correlationId = $"container-{DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()}";
        NetbotLog.Info("container.run.start", new Dictionary<string, object?>
        {
            ["correlationId"] = correlationId,
            ["executable"] = request.Executable,
            ["argCount"] = request.Arguments.Count
        });

        var startInfo = new ProcessStartInfo
        {
            FileName = request.Executable,
            RedirectStandardInput = request.StandardInput is not null,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        var workingDirectory = string.IsNullOrWhiteSpace(request.WorkingDirectory)
            ? Environment.CurrentDirectory
            : request.WorkingDirectory;
        if (!string.IsNullOrWhiteSpace(workingDirectory) && Directory.Exists(workingDirectory))
        {
            startInfo.WorkingDirectory = workingDirectory;
        }
        else
        {
            var fallback = GetFallbackWorkingDirectory();
            if (!string.IsNullOrWhiteSpace(fallback))
            {
                startInfo.WorkingDirectory = fallback;
            }
        }

        foreach (var argument in request.Arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        if (request.Environment is not null)
        {
            foreach (var (key, value) in request.Environment)
            {
                startInfo.Environment[key] = value;
            }
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();
        processObserver?.OnProcessStarted(request.Executable, process.Id, request.Arguments);

        if (request.StandardInput is not null)
        {
            await process.StandardInput.WriteAsync(request.StandardInput.AsMemory(), cancellationToken);
            process.StandardInput.Close();
        }

        using var runCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var runnerToken = runCts.Token;

        long lastActivityTicks = DateTime.UtcNow.Ticks;
        void MarkActivity() => Interlocked.Exchange(ref lastActivityTicks, DateTime.UtcNow.Ticks);

        var stdOutBuilder = new StringBuilder();
        var stdErrBuilder = new StringBuilder();
        var stdOutTask = ReadStreamLinesAsync(
            process.StandardOutput,
            stdOutBuilder,
            "stdout",
            request.OnStreamEvent,
            MarkActivity,
            runnerToken);
        var stdErrTask = ReadStreamLinesAsync(
            process.StandardError,
            stdErrBuilder,
            "stderr",
            request.OnStreamEvent,
            MarkActivity,
            runnerToken);
        var waitForExitTask = process.WaitForExitAsync(runnerToken);

        var timeout = request.Timeout ?? TimeSpan.FromMinutes(5);
        var hardTimeoutTask = Task.Delay(timeout);

        using var idleMonitorCts = CancellationTokenSource.CreateLinkedTokenSource(runnerToken);
        var idleTimeout = request.IdleTimeout;
        var idleTimeoutTask = MonitorIdleTimeoutAsync(process, idleTimeout, () => new DateTime(Interlocked.Read(ref lastActivityTicks), DateTimeKind.Utc), idleMonitorCts.Token);

        var completed = await Task.WhenAny(waitForExitTask, hardTimeoutTask, idleTimeoutTask);
        var hardTimedOut = completed == hardTimeoutTask;
        var idleTimedOut = completed == idleTimeoutTask && idleTimeoutTask.Result;
        var timedOut = hardTimedOut || idleTimedOut;

        if (timedOut && !process.HasExited)
        {
            runCts.Cancel();
            process.Kill(entireProcessTree: true);
            NetbotLog.Info("container.run.timeout", new Dictionary<string, object?>
            {
                ["correlationId"] = correlationId,
                ["hardTimedOut"] = hardTimedOut,
                ["idleTimedOut"] = idleTimedOut
            });
        }
        else
        {
            await waitForExitTask;
        }

        idleMonitorCts.Cancel();

        var stdOut = await stdOutTask;
        var stdErr = await stdErrTask;
        processObserver?.OnProcessExited(process.Id, process.HasExited ? process.ExitCode : -1, timedOut);

        NetbotLog.Info("container.run.end", new Dictionary<string, object?>
        {
            ["correlationId"] = correlationId,
            ["processId"] = process.Id,
            ["exitCode"] = process.HasExited ? process.ExitCode : -1,
            ["timedOut"] = timedOut
        });

        return new ContainerRunResult(
            ExitCode: process.HasExited ? process.ExitCode : -1,
            StandardOutput: stdOut,
            StandardError: stdErr,
            TimedOut: timedOut);
    }

    private void ValidateHostMounts(ContainerRunRequest request)
    {
        if (request.HostMountPaths is null || request.HostMountPaths.Count == 0)
        {
            return;
        }

        if (hostMountPolicy is null)
        {
            return;
        }

        foreach (var hostPath in request.HostMountPaths)
        {
            if (!hostMountPolicy.IsAllowed(hostPath))
            {
                NetbotLog.Info("container.mount.blocked", new Dictionary<string, object?>
                {
                    ["hostPath"] = hostPath
                });
                throw new NetbotException(NetbotErrorCode.PolicyViolation, $"Host mount path is not allowlisted: {hostPath}");
            }
        }
    }

    private static async Task<string> ReadStreamLinesAsync(
        StreamReader reader,
        StringBuilder buffer,
        string streamType,
        Action<ContainerStreamEvent>? onStreamEvent,
        Action markActivity,
        CancellationToken cancellationToken)
    {
        try
        {
            while (true)
            {
                var line = await reader.ReadLineAsync(cancellationToken);
                if (line is null)
                {
                    break;
                }

                markActivity();
                onStreamEvent?.Invoke(new ContainerStreamEvent(streamType, line, null, DateTimeOffset.UtcNow));
                if (buffer.Length > 0)
                {
                    buffer.AppendLine();
                }

                buffer.Append(line);
            }
        }
        catch (OperationCanceledException)
        {
        }

        return buffer.ToString();
    }

    private static async Task<bool> MonitorIdleTimeoutAsync(
        Process process,
        TimeSpan? idleTimeout,
        Func<DateTime> readLastActivityUtc,
        CancellationToken cancellationToken)
    {
        if (idleTimeout is null || idleTimeout <= TimeSpan.Zero)
        {
            return false;
        }

        var interval = TimeSpan.FromMilliseconds(Math.Clamp(idleTimeout.Value.TotalMilliseconds / 4, 100, 1_000));

        while (!cancellationToken.IsCancellationRequested && !process.HasExited)
        {
            await Task.Delay(interval, cancellationToken);
            var idleFor = DateTime.UtcNow - readLastActivityUtc();
            if (idleFor >= idleTimeout.Value)
            {
                return true;
            }
        }

        return false;
    }

    private static string? GetFallbackWorkingDirectory()
    {
        var candidates = new List<string>();
        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            candidates.Add(userProfile);
        }

        if (OperatingSystem.IsWindows())
        {
            var systemRoot = Path.GetPathRoot(Environment.SystemDirectory);
            if (!string.IsNullOrWhiteSpace(systemRoot))
            {
                candidates.Add(systemRoot);
            }
        }
        else
        {
            candidates.Add("/");
        }

        foreach (var candidate in candidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate) && Directory.Exists(candidate))
            {
                return candidate;
            }
        }

        return null;
    }
}
