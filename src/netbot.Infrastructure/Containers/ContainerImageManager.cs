using System.Diagnostics;
using System.Text;

namespace netbot.Infrastructure.Containers;

public sealed record ContainerImageBuild(
    string DockerfilePath,
    string ContextPath
);

public sealed class ContainerImageManager : IContainerImageManager
{
    private readonly string executable;

    public ContainerImageManager(string? executable = null)
    {
        if (!string.IsNullOrWhiteSpace(executable))
        {
            this.executable = executable;
            return;
        }

        var configuredCli = Environment.GetEnvironmentVariable("NETBOT_CONTAINER_CLI");
        if (string.Equals(configuredCli, "podman", StringComparison.OrdinalIgnoreCase))
        {
            this.executable = "podman";
            return;
        }

        var overrideBinary = Environment.GetEnvironmentVariable("NETBOT_CONTAINER_BINARY");
        this.executable = string.IsNullOrWhiteSpace(overrideBinary) ? "docker" : overrideBinary;
    }

    public async Task EnsureImageAvailableAsync(
        string image,
        ContainerImageBuild? build,
        bool allowPull,
        bool allowBuild,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(image))
        {
            throw new InvalidOperationException("Container image is required.");
        }

        var forceRebuild = ParseBool(Environment.GetEnvironmentVariable("NETBOT_CONTAINER_FORCE_REBUILD")) ?? false;
        if (forceRebuild && allowBuild && build is not null)
        {
            await BuildImageAsync(image, build, cancellationToken);
            return;
        }

        if (await ImageExistsAsync(image, cancellationToken))
        {
            return;
        }

        if (allowBuild && build is not null)
        {
            await BuildImageAsync(image, build, cancellationToken);
            return;
        }

        if (allowPull)
        {
            await PullImageAsync(image, cancellationToken);
            return;
        }

        throw new InvalidOperationException($"Container image '{image}' is not available.");
    }

    private static bool? ParseBool(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }

        return value.Equals("true", StringComparison.OrdinalIgnoreCase)
            || value.Equals("1", StringComparison.OrdinalIgnoreCase)
            || value.Equals("yes", StringComparison.OrdinalIgnoreCase);
    }

    private async Task<bool> ImageExistsAsync(string image, CancellationToken cancellationToken)
    {
        var result = await RunProcessAsync(["image", "inspect", image], cancellationToken, allowFailure: true);
        return result.ExitCode == 0;
    }

    private Task PullImageAsync(string image, CancellationToken cancellationToken)
    {
        return RunProcessAsync(["pull", image], cancellationToken, allowFailure: false);
    }

    private Task BuildImageAsync(string image, ContainerImageBuild build, CancellationToken cancellationToken)
    {
        var dockerfile = Path.GetFullPath(build.DockerfilePath);
        var context = Path.GetFullPath(build.ContextPath);
        return RunProcessAsync(["build", "-t", image, "-f", dockerfile, context], cancellationToken, allowFailure: false);
    }

    private async Task<ProcessResult> RunProcessAsync(
        IReadOnlyList<string> arguments,
        CancellationToken cancellationToken,
        bool allowFailure)
    {
        var startInfo = new ProcessStartInfo
        {
            FileName = executable,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            UseShellExecute = false,
            CreateNoWindow = true
        };

        foreach (var argument in arguments)
        {
            startInfo.ArgumentList.Add(argument);
        }

        using var process = new Process { StartInfo = startInfo };
        process.Start();

        var stdOutTask = process.StandardOutput.ReadToEndAsync(cancellationToken);
        var stdErrTask = process.StandardError.ReadToEndAsync(cancellationToken);

        await process.WaitForExitAsync(cancellationToken);
        var stdOut = await stdOutTask;
        var stdErr = await stdErrTask;

        if (process.ExitCode != 0 && !allowFailure)
        {
            var message = new StringBuilder();
            if (!string.IsNullOrWhiteSpace(stdErr))
            {
                message.Append(stdErr.Trim());
            }
            else if (!string.IsNullOrWhiteSpace(stdOut))
            {
                message.Append(stdOut.Trim());
            }

            if (message.Length > 0)
            {
                throw new InvalidOperationException($"Container command failed: {message}");
            }
        }

        return new ProcessResult(process.ExitCode, stdOut, stdErr);
    }

    private sealed record ProcessResult(int ExitCode, string StdOut, string StdErr);
}
