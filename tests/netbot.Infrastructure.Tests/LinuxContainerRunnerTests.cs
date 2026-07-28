using netbot.Core.Containers;
using netbot.Infrastructure.Containers;

namespace netbot.Infrastructure.Tests;

public sealed class LinuxContainerRunnerTests
{
    [Fact]
    public async Task RunAsync_BuildsDockerCommandWithMountsEnvironmentAndWorkdir()
    {
        var fakeRunner = new CapturingContainerRunner();
        var runner = new LinuxContainerRunner(fakeRunner, LinuxContainerCli.Docker);

        await runner.RunAsync(new LinuxContainerRunRequest(
            Image: "ghcr.io/example/agent:latest",
            Command: new[] { "agent", "run" },
            Mounts: new[] { new ContainerMount("/host/a", "/work/a", ReadOnly: true) },
            Environment: new Dictionary<string, string> { ["A"] = "1" },
            ContainerWorkingDirectory: "/work/a",
            Timeout: TimeSpan.FromSeconds(30)));

        Assert.NotNull(fakeRunner.LastRequest);
        Assert.Equal("docker", fakeRunner.LastRequest!.Executable);
        Assert.Contains("run", fakeRunner.LastRequest.Arguments);
        Assert.Contains("--rm", fakeRunner.LastRequest.Arguments);
        Assert.Contains("-w", fakeRunner.LastRequest.Arguments);
        Assert.Contains("/work/a", fakeRunner.LastRequest.Arguments);
        Assert.Contains("-e", fakeRunner.LastRequest.Arguments);
        Assert.Contains("A=1", fakeRunner.LastRequest.Arguments);
        Assert.Contains("--mount", fakeRunner.LastRequest.Arguments);
        Assert.Contains("type=bind,src=/host/a,dst=/work/a,readonly", fakeRunner.LastRequest.Arguments);
        Assert.Contains("ghcr.io/example/agent:latest", fakeRunner.LastRequest.Arguments);
        Assert.Equal(new[] { "/host/a" }, fakeRunner.LastRequest.HostMountPaths);
    }

    [Fact]
    public async Task RunAsync_UsesPodmanWhenConfigured()
    {
        var fakeRunner = new CapturingContainerRunner();
        var runner = new LinuxContainerRunner(fakeRunner, LinuxContainerCli.Podman);

        await runner.RunAsync(new LinuxContainerRunRequest(
            Image: "alpine:3.20",
            Command: new[] { "echo", "hi" }));

        Assert.NotNull(fakeRunner.LastRequest);
        Assert.Equal("podman", fakeRunner.LastRequest!.Executable);
    }

    [Fact]
    public async Task RunAsync_ThrowsWhenMountPathMissing()
    {
        var fakeRunner = new CapturingContainerRunner();
        var runner = new LinuxContainerRunner(fakeRunner, LinuxContainerCli.Docker);

        await Assert.ThrowsAsync<InvalidOperationException>(() => runner.RunAsync(new LinuxContainerRunRequest(
            Image: "alpine:3.20",
            Command: Array.Empty<string>(),
            Mounts: new[] { new ContainerMount("", "/work") })));
    }

    [Fact]
    public async Task RunAsync_AllowsWritableMountForNonMainGroupWhenRequested()
    {
        var fakeRunner = new CapturingContainerRunner();
        var runner = new LinuxContainerRunner(fakeRunner, LinuxContainerCli.Docker);

        await runner.RunAsync(new LinuxContainerRunRequest(
            Image: "alpine:3.20",
            Command: new[] { "echo", "hi" },
            GroupFolder: "team-a",
            MainGroupFolder: "main",
            ContainerNamespaceRoot: "/groups",
            Mounts: new[] { new ContainerMount("/host/a", "/groups/team-a/work", ReadOnly: false) }));

        Assert.NotNull(fakeRunner.LastRequest);
        Assert.Contains("type=bind,src=/host/a,dst=/groups/team-a/work", fakeRunner.LastRequest!.Arguments);
        Assert.DoesNotContain("type=bind,src=/host/a,dst=/groups/team-a/work,readonly", fakeRunner.LastRequest.Arguments);
    }

    [Fact]
    public async Task RunAsync_AllowsWritableMountForMainGroupWhenRequested()
    {
        var fakeRunner = new CapturingContainerRunner();
        var runner = new LinuxContainerRunner(fakeRunner, LinuxContainerCli.Docker);

        await runner.RunAsync(new LinuxContainerRunRequest(
            Image: "alpine:3.20",
            Command: new[] { "echo", "hi" },
            GroupFolder: "main",
            MainGroupFolder: "main",
            Mounts: new[] { new ContainerMount("/host/a", "/work/a", ReadOnly: false) }));

        Assert.NotNull(fakeRunner.LastRequest);
        Assert.DoesNotContain("type=bind,src=/host/a,dst=/work/a,readonly", fakeRunner.LastRequest!.Arguments);
        Assert.Contains("type=bind,src=/host/a,dst=/work/a", fakeRunner.LastRequest.Arguments);
    }

    [Fact]
    public async Task RunAsync_RejectsNonMainMountOutsideGroupNamespace()
    {
        var fakeRunner = new CapturingContainerRunner();
        var runner = new LinuxContainerRunner(fakeRunner, LinuxContainerCli.Docker);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => runner.RunAsync(new LinuxContainerRunRequest(
            Image: "alpine:3.20",
            Command: new[] { "echo", "hi" },
            GroupFolder: "team-a",
            MainGroupFolder: "main",
            ContainerNamespaceRoot: "/groups",
            Mounts: new[] { new ContainerMount("/host/a", "/groups/main/work", ReadOnly: true) })));
    }

    [Fact]
    public async Task RunAsync_AllowsNonMainMountWithinGroupNamespace()
    {
        var fakeRunner = new CapturingContainerRunner();
        var runner = new LinuxContainerRunner(fakeRunner, LinuxContainerCli.Docker);

        await runner.RunAsync(new LinuxContainerRunRequest(
            Image: "alpine:3.20",
            Command: new[] { "echo", "hi" },
            GroupFolder: "team-a",
            MainGroupFolder: "main",
            ContainerNamespaceRoot: "/groups",
            Mounts: new[] { new ContainerMount("/host/a", "/groups/team-a/work", ReadOnly: true) }));

        Assert.NotNull(fakeRunner.LastRequest);
        Assert.Contains("type=bind,src=/host/a,dst=/groups/team-a/work,readonly", fakeRunner.LastRequest!.Arguments);
    }

    [Fact]
    public async Task RunAsync_AllowsWritableMountForNonMainAdditionalAllowedPath()
    {
        var fakeRunner = new CapturingContainerRunner();
        var runner = new LinuxContainerRunner(fakeRunner, LinuxContainerCli.Docker);

        await runner.RunAsync(new LinuxContainerRunRequest(
            Image: "alpine:3.20",
            Command: new[] { "echo", "hi" },
            GroupFolder: "team-a",
            MainGroupFolder: "main",
            ContainerNamespaceRoot: "/groups",
            AdditionalAllowedContainerPaths: new[] { "/tmp/runtime-sessions/team-a" },
            Mounts: new[] { new ContainerMount("/host/a", "/tmp/runtime-sessions/team-a", ReadOnly: false) }));

        Assert.NotNull(fakeRunner.LastRequest);
        Assert.Contains("type=bind,src=/host/a,dst=/tmp/runtime-sessions/team-a", fakeRunner.LastRequest!.Arguments);
        Assert.DoesNotContain("type=bind,src=/host/a,dst=/tmp/runtime-sessions/team-a,readonly", fakeRunner.LastRequest.Arguments);
    }

    [Fact]
    public async Task RunAsync_RejectsSecretFileMounts()
    {
        var fakeRunner = new CapturingContainerRunner();
        var runner = new LinuxContainerRunner(fakeRunner, LinuxContainerCli.Docker);

        await Assert.ThrowsAsync<UnauthorizedAccessException>(() => runner.RunAsync(new LinuxContainerRunRequest(
            Image: "alpine:3.20",
            Command: new[] { "echo", "hi" },
            GroupFolder: "main",
            MainGroupFolder: "main",
            Mounts: new[] { new ContainerMount("/host/secret.pem", "/work/secret.pem", ReadOnly: true) })));
    }

    [Fact]
    public async Task RunAsync_SendsSecretEnvironmentViaEnvFlags()
    {
        var fakeRunner = new CapturingContainerRunner();
        var runner = new LinuxContainerRunner(fakeRunner, LinuxContainerCli.Docker);

        await runner.RunAsync(new LinuxContainerRunRequest(
            Image: "alpine:3.20",
            Command: new[] { "echo", "hi" },
            SecretEnvironment: new Dictionary<string, string> { ["API_TOKEN"] = "super-secret" }));

        Assert.NotNull(fakeRunner.LastRequest);
        Assert.Contains("-e", fakeRunner.LastRequest!.Arguments);
        Assert.Contains("API_TOKEN=super-secret", fakeRunner.LastRequest.Arguments);
    }

    private sealed class CapturingContainerRunner : IContainerRunner
    {
        public ContainerRunRequest? LastRequest { get; private set; }

        public Task<ContainerRunResult> RunAsync(ContainerRunRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(new ContainerRunResult(0, string.Empty, string.Empty, false));
        }
    }
}
