using netbot.Core.Containers;
using netbot.Core.Errors;
using netbot.Infrastructure.Containers;
using System.Runtime.InteropServices;

namespace netbot.Infrastructure.Tests;

public sealed class ProcessContainerRunnerTests
{
    [Fact]
    public async Task RunAsync_ExecutesCommandAndCapturesStdOut()
    {
        var runner = new ProcessContainerRunner();
        var result = await runner.RunAsync(new ContainerRunRequest(
            Executable: "dotnet",
            Arguments: new[] { "--version" }));

        Assert.False(result.TimedOut);
        Assert.Equal(0, result.ExitCode);
        Assert.False(string.IsNullOrWhiteSpace(result.StandardOutput));
    }

    [Fact]
    public async Task RunAsync_ReturnsNonZeroExitCodeOnFailure()
    {
        var runner = new ProcessContainerRunner();
        var result = await runner.RunAsync(new ContainerRunRequest(
            Executable: "dotnet",
            Arguments: new[] { "definitely-not-a-real-command" }));

        Assert.False(result.TimedOut);
        Assert.NotEqual(0, result.ExitCode);
    }

    [Fact]
    public async Task RunAsync_RejectsDisallowedHostMounts()
    {
        var root = Path.Combine(Path.GetTempPath(), "netbot-container-runner-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var allowed = Path.Combine(root, "allowed");
            var blocked = Path.Combine(root, "blocked");
            Directory.CreateDirectory(allowed);
            Directory.CreateDirectory(blocked);

            var allowlistPath = Path.Combine(root, "mount-allowlist.json");
            await File.WriteAllTextAsync(allowlistPath, System.Text.Json.JsonSerializer.Serialize(new { Allow = new[] { allowed } }));
            var policy = new HostMountAllowlistPolicy(allowlistPath);

            var runner = new ProcessContainerRunner(policy);

            var exception = await Assert.ThrowsAsync<NetbotException>(() => runner.RunAsync(new ContainerRunRequest(
                Executable: "dotnet",
                Arguments: new[] { "--version" },
                HostMountPaths: new[] { blocked })));
            Assert.Equal(NetbotErrorCode.PolicyViolation, exception.Code);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RunAsync_AllowsAllowlistedHostMounts()
    {
        var root = Path.Combine(Path.GetTempPath(), "netbot-container-runner-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);

        try
        {
            var allowed = Path.Combine(root, "allowed");
            Directory.CreateDirectory(allowed);

            var allowlistPath = Path.Combine(root, "mount-allowlist.json");
            await File.WriteAllTextAsync(allowlistPath, System.Text.Json.JsonSerializer.Serialize(new { Allow = new[] { allowed } }));
            var policy = new HostMountAllowlistPolicy(allowlistPath);
            var runner = new ProcessContainerRunner(policy);

            var result = await runner.RunAsync(new ContainerRunRequest(
                Executable: "dotnet",
                Arguments: new[] { "--version" },
                HostMountPaths: new[] { allowed }));

            Assert.Equal(0, result.ExitCode);
            Assert.False(result.TimedOut);
        }
        finally
        {
            if (Directory.Exists(root))
            {
                Directory.Delete(root, recursive: true);
            }
        }
    }

    [Fact]
    public async Task RunAsync_NotifiesProcessObserverOnStartAndExit()
    {
        var observer = new RecordingProcessObserver();
        var runner = new ProcessContainerRunner(processObserver: observer);

        var result = await runner.RunAsync(new ContainerRunRequest(
            Executable: "dotnet",
            Arguments: new[] { "--version" }));

        Assert.Equal(0, result.ExitCode);
        Assert.True(observer.Started);
        Assert.True(observer.Exited);
        Assert.NotEqual(0, observer.ProcessId);
    }

    [Fact]
    public async Task RunAsync_IdleTimeoutKillsSilentProcess()
    {
        var runner = new ProcessContainerRunner();
        var (executable, args) = GetSilentSleepCommand();

        var result = await runner.RunAsync(new ContainerRunRequest(
            Executable: executable,
            Arguments: args,
            Timeout: TimeSpan.FromSeconds(10),
            IdleTimeout: TimeSpan.FromMilliseconds(300)));

        Assert.True(result.TimedOut);
    }

    private static (string Executable, string[] Args) GetSilentSleepCommand()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            return ("pwsh", new[] { "-NoProfile", "-Command", "Start-Sleep -Seconds 5" });
        }

        return ("/bin/sh", new[] { "-c", "sleep 5" });
    }

    private sealed class RecordingProcessObserver : IContainerProcessObserver
    {
        public bool Started { get; private set; }
        public bool Exited { get; private set; }
        public int ProcessId { get; private set; }

        public void OnProcessStarted(string executable, int processId, IReadOnlyList<string> arguments)
        {
            Started = true;
            ProcessId = processId;
        }

        public void OnProcessExited(int processId, int exitCode, bool timedOut)
        {
            Exited = true;
        }
    }
}
