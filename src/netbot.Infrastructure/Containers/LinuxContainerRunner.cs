using netbot.Core.Containers;

namespace netbot.Infrastructure.Containers;

public sealed class LinuxContainerRunner : ILinuxContainerRunner
{
    private readonly IContainerRunner processRunner;
    private readonly LinuxContainerCli cli;

    public LinuxContainerRunner(IContainerRunner processRunner, LinuxContainerCli? cli = null)
    {
        this.processRunner = processRunner;
        this.cli = cli ?? ResolveCliFromEnvironment();
    }

    public Task<ContainerRunResult> RunAsync(LinuxContainerRunRequest request, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(request.Image))
        {
            throw new InvalidOperationException("Container image is required.");
        }

        var executable = ResolveExecutable(cli);
        var arguments = BuildArguments(request);
        var hostMounts = request.Mounts?.Select(mount => mount.HostPath).ToArray();

        var runRequest = new ContainerRunRequest(
            Executable: executable,
            Arguments: arguments,
            WorkingDirectory: "/",
            Environment: null,
            HostMountPaths: hostMounts,
            StandardInput: request.StandardInput,
            Timeout: request.Timeout,
            OnStreamEvent: request.OnStreamEvent);

        return processRunner.RunAsync(runRequest, cancellationToken);
    }

    private static LinuxContainerCli ResolveCliFromEnvironment()
    {
        var configured = Environment.GetEnvironmentVariable("NETBOT_CONTAINER_CLI");
        if (string.Equals(configured, "podman", StringComparison.OrdinalIgnoreCase))
        {
            return LinuxContainerCli.Podman;
        }

        return LinuxContainerCli.Docker;
    }

    private static string ResolveExecutable(LinuxContainerCli cli)
    {
        var overrideBinary = Environment.GetEnvironmentVariable("NETBOT_CONTAINER_BINARY");
        if (!string.IsNullOrWhiteSpace(overrideBinary))
        {
            return overrideBinary;
        }

        return cli == LinuxContainerCli.Podman ? "podman" : "docker";
    }

    private static IReadOnlyList<string> BuildArguments(LinuxContainerRunRequest request)
    {
        var arguments = new List<string> { "run", "--rm" };
        if (!string.IsNullOrEmpty(request.StandardInput))
        {
            arguments.Add("-i");
        }
        var isMainGroup = string.Equals(request.GroupFolder, request.MainGroupFolder, StringComparison.Ordinal);
        var namespaceRoot = NormalizeNamespaceRoot(request.ContainerNamespaceRoot);
        var expectedNamespacePrefix = $"{namespaceRoot}/{request.GroupFolder}";
        var additionalAllowedPaths = request.AdditionalAllowedContainerPaths?
            .Select(NormalizeNamespaceRoot)
            .ToArray();

        if (!string.IsNullOrWhiteSpace(request.ContainerWorkingDirectory))
        {
            arguments.Add("-w");
            arguments.Add(request.ContainerWorkingDirectory);
        }

        if (request.Environment is not null)
        {
            foreach (var (key, value) in request.Environment)
            {
                arguments.Add("-e");
                arguments.Add($"{key}={value}");
            }
        }

        if (request.SecretEnvironment is not null)
        {
            foreach (var (key, value) in request.SecretEnvironment)
            {
                arguments.Add("-e");
                arguments.Add($"{key}={value}");
            }
        }

        if (request.Mounts is not null)
        {
            foreach (var mount in request.Mounts)
            {
                if (string.IsNullOrWhiteSpace(mount.HostPath) || string.IsNullOrWhiteSpace(mount.ContainerPath))
                {
                    throw new InvalidOperationException("Container mounts require both host and container paths.");
                }

                if (IsSecretFileMount(mount))
                {
                    throw new UnauthorizedAccessException($"Secret file mounts are not allowed: {mount.HostPath} -> {mount.ContainerPath}. Use SecretEnvironment instead.");
                }

                if (!isMainGroup
                    && !IsWithinNamespace(mount.ContainerPath, expectedNamespacePrefix)
                    && !IsWithinAnyAllowedPath(mount.ContainerPath, additionalAllowedPaths))
                {
                    throw new UnauthorizedAccessException($"Mount path '{mount.ContainerPath}' violates group namespace boundary '{expectedNamespacePrefix}'.");
                }

                if (IsNamedPipeMount(mount.HostPath))
                {
                    arguments.Add("-v");
                    arguments.Add($"{mount.HostPath}:{mount.ContainerPath}");
                }
                else
                {
                    arguments.Add("--mount");
                    var mode = mount.ReadOnly ? ",readonly" : string.Empty;
                    arguments.Add($"type=bind,src={mount.HostPath},dst={mount.ContainerPath}{mode}");
                }
            }
        }

        // Resource limits — applied only when set to avoid unintended defaults.
        if (!string.IsNullOrWhiteSpace(request.MemoryLimit))
        {
            arguments.Add("--memory");
            arguments.Add(request.MemoryLimit);
        }

        if (!string.IsNullOrWhiteSpace(request.CpuLimit))
        {
            arguments.Add("--cpus");
            arguments.Add(request.CpuLimit);
        }

        arguments.Add(request.Image);

        foreach (var part in request.Command)
        {
            arguments.Add(part);
        }

        return arguments;
    }

    private static bool IsWithinNamespace(string containerPath, string expectedNamespacePrefix)
    {
        var normalizedPath = NormalizeNamespaceRoot(containerPath);
        return normalizedPath.Equals(expectedNamespacePrefix, StringComparison.Ordinal)
            || normalizedPath.StartsWith(expectedNamespacePrefix + "/", StringComparison.Ordinal);
    }

    private static bool IsWithinAnyAllowedPath(string containerPath, IReadOnlyList<string>? allowedPaths)
    {
        if (allowedPaths is null || allowedPaths.Count == 0)
        {
            return false;
        }

        var normalizedPath = NormalizeNamespaceRoot(containerPath);
        foreach (var allowedPath in allowedPaths)
        {
            if (normalizedPath.Equals(allowedPath, StringComparison.Ordinal)
                || normalizedPath.StartsWith(allowedPath + "/", StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeNamespaceRoot(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return "/";
        }

        var normalized = path.Replace('\\', '/').Trim();
        if (!normalized.StartsWith('/'))
        {
            normalized = "/" + normalized;
        }

        while (normalized.Length > 1 && normalized.EndsWith('/'))
        {
            normalized = normalized[..^1];
        }

        return normalized;
    }

    private static bool IsSecretFileMount(ContainerMount mount)
    {
        var normalizedHost = mount.HostPath.Replace('\\', '/');
        var normalizedContainer = mount.ContainerPath.Replace('\\', '/').ToLowerInvariant();
        var fileName = Path.GetFileName(normalizedHost).ToLowerInvariant();

        if (normalizedContainer.Contains("/run/secrets", StringComparison.Ordinal)
            || normalizedContainer.Contains("/secrets", StringComparison.Ordinal))
        {
            return true;
        }

        if (fileName.Contains("secret", StringComparison.Ordinal)
            || fileName.EndsWith(".pem", StringComparison.Ordinal)
            || fileName.EndsWith(".key", StringComparison.Ordinal)
            || fileName.EndsWith(".p12", StringComparison.Ordinal)
            || fileName.Equals("id_rsa", StringComparison.Ordinal)
            || fileName.Equals("id_ed25519", StringComparison.Ordinal)
            || fileName.Equals(".env", StringComparison.Ordinal)
            || fileName.Equals("config", StringComparison.Ordinal) && normalizedHost.Contains(".kube", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return false;
    }

    private static bool IsNamedPipeMount(string hostPath)
    {
        if (string.IsNullOrWhiteSpace(hostPath))
        {
            return false;
        }

        return hostPath.StartsWith("//./pipe/", StringComparison.OrdinalIgnoreCase)
            || hostPath.StartsWith("\\\\.\\pipe\\", StringComparison.OrdinalIgnoreCase);
    }
}
