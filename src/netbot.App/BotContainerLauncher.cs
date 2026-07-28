using System.Text.Json;
using netbot.Core.Containers;
using netbot.Infrastructure.Containers;

namespace netbot.App;

public static class BotContainerLauncher
{
    private const string ContainerizedFlag = "NETBOT_BOT_CONTAINERIZED";

    public static async Task<bool> TryRelaunchAsync(string rootPath, string[] args, CancellationToken cancellationToken = default)
    {
        var mode = Environment.GetEnvironmentVariable("NETBOT_BOT_EXECUTION_MODE");
        if (!string.Equals(mode, "container", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (!ShouldRelaunchInContainer(args))
        {
            return false;
        }

        if (string.Equals(Environment.GetEnvironmentVariable(ContainerizedFlag), "1", StringComparison.OrdinalIgnoreCase)
            || string.Equals(Environment.GetEnvironmentVariable(ContainerizedFlag), "true", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        var config = ContainerExecutionConfig.FromEnvironment(rootPath);
        var image = Environment.GetEnvironmentVariable("NETBOT_BOT_CONTAINER_IMAGE") ?? "netbot-bot:local";
        var dockerfile = Environment.GetEnvironmentVariable("NETBOT_BOT_CONTAINER_DOCKERFILE")
            ?? Path.Combine(rootPath, "containers", "bot", "Dockerfile");
        var context = Environment.GetEnvironmentVariable("NETBOT_BOT_CONTAINER_CONTEXT") ?? rootPath;

        var autoAllowlist = ParseBool(Environment.GetEnvironmentVariable("NETBOT_CONTAINER_ALLOWLIST_AUTOADD")) ?? true;
        var dindMode = Environment.GetEnvironmentVariable("NETBOT_DIND_MODE");
        var dindEnabled = string.Equals(dindMode, "socket", StringComparison.OrdinalIgnoreCase);
        var dindSocket = Environment.GetEnvironmentVariable("NETBOT_DIND_SOCKET")
            ?? GetDefaultDockerSocket();
        var dindIsNetwork = IsNetworkSocket(dindSocket);
        if (autoAllowlist)
        {
            EnsureAllowlist(context);
            EnsureAllowlist(rootPath);
            EnsureAllowlist("/workspace");
            if (dindEnabled && !dindIsNetwork && !string.IsNullOrWhiteSpace(dindSocket))
            {
                EnsureAllowlist(dindSocket);
            }
        }

        var imageManager = new ContainerImageManager();
        await imageManager.EnsureImageAvailableAsync(
            image,
            new ContainerImageBuild(dockerfile, context),
            allowPull: config.AutoPull,
            allowBuild: config.AutoBuild,
            cancellationToken: cancellationToken);

        var containerEnv = BuildContainerEnvironment();
        if (!containerEnv.ContainsKey("NETBOT_CONTAINER_GUARD_MODE"))
        {
            containerEnv["NETBOT_CONTAINER_GUARD_MODE"] = "off";
        }

        if (dindEnabled)
        {
            containerEnv["DOCKER_HOST"] = dindIsNetwork ? dindSocket! : "unix:///var/run/docker.sock";
            containerEnv["NETBOT_CONTAINER_AUTO_BUILD"] = "false";
            containerEnv["NETBOT_CONTAINER_FORCE_REBUILD"] = "false";
        }

        var repoMount = Path.GetFullPath(context);
        var workspaceMount = Path.GetFullPath(rootPath);

        containerEnv[ContainerizedFlag] = "1";
        containerEnv["NETBOT_CONTAINER_WORKSPACE_ROOT"] = "/workspace";
        containerEnv["NETBOT_HOST_WORKSPACE_MOUNT"] = workspaceMount;

        var command = BuildContainerCommand(args);

        var processRunner = new ProcessContainerRunner(new HostMountAllowlistPolicy(HostMountAllowlistPolicy.GetDefaultPath()));
        var linuxRunner = new LinuxContainerRunner(processRunner);

        var runRequest = new LinuxContainerRunRequest(
            Image: image,
            Command: command,
            Mounts: BuildMounts(repoMount, workspaceMount, dindEnabled && !dindIsNetwork ? dindSocket : null),
            Environment: containerEnv,
            ContainerWorkingDirectory: "/workspace",
            GroupFolder: "main",
            MainGroupFolder: "main",
            ContainerNamespaceRoot: "/workspace",
            Timeout: null);

        var result = await linuxRunner.RunAsync(runRequest, cancellationToken);
        if (!string.IsNullOrWhiteSpace(result.StandardOutput))
        {
            Console.WriteLine(result.StandardOutput.Trim());
        }

        if (!string.IsNullOrWhiteSpace(result.StandardError))
        {
            Console.Error.WriteLine(result.StandardError.Trim());
        }
        if (result.TimedOut || result.ExitCode != 0)
        {
            var details = string.Join(Environment.NewLine,
            [
                $"Bot container exited with code {result.ExitCode} (timedOut={result.TimedOut}).",
                string.IsNullOrWhiteSpace(result.StandardError) ? string.Empty : result.StandardError.Trim(),
                string.IsNullOrWhiteSpace(result.StandardOutput) ? string.Empty : result.StandardOutput.Trim()
            ]).Trim();

            throw new InvalidOperationException(details);
        }

        return true;
    }

    private static bool ShouldRelaunchInContainer(string[] args)
    {
        return false;
    }

    private static IReadOnlyList<string> BuildContainerCommand(string[] args)
    {
        var command = new List<string>
        {
            "/agent-runtime/netbot-bot-runtime"
        };

        command.AddRange(args);
        return command;
    }

    private static IReadOnlyList<ContainerMount> BuildMounts(
        string repoMount,
        string workspaceMount,
        string? dindSocket)
    {
        var mounts = new List<ContainerMount>
        {
            new ContainerMount(repoMount, "/repo", ReadOnly: false),
            new ContainerMount(workspaceMount, "/workspace", ReadOnly: false)
        };

        if (!string.IsNullOrWhiteSpace(dindSocket))
        {
            mounts.Add(new ContainerMount(dindSocket, "/var/run/docker.sock", ReadOnly: false));
        }

        return mounts;
    }

    private static Dictionary<string, string> BuildContainerEnvironment()
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in Environment.GetEnvironmentVariables().Keys)
        {
            if (key is not string name)
            {
                continue;
            }

            if (name.StartsWith("NETBOT_", StringComparison.OrdinalIgnoreCase))
            {
                var value = Environment.GetEnvironmentVariable(name);
                if (value is not null)
                {
                    env[name] = value;
                }
            }
        }

        return env;
    }

    private static string? GetDefaultDockerSocket()
    {
        if (OperatingSystem.IsWindows())
        {
            return "//./pipe/docker_engine";
        }

        return "/var/run/docker.sock";
    }

    private static bool IsNetworkSocket(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return false;
        }

        return value.StartsWith("tcp://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("http://", StringComparison.OrdinalIgnoreCase)
            || value.StartsWith("https://", StringComparison.OrdinalIgnoreCase);
    }

    private static void EnsureAllowlist(string mountPath)
    {
        var configDir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".config", "netbot");
        Directory.CreateDirectory(configDir);
        var allowlistPath = Path.Combine(configDir, "mount-allowlist.json");

        var allowed = new List<string>();
        if (File.Exists(allowlistPath))
        {
            try
            {
                var json = File.ReadAllText(allowlistPath);
                var config = JsonSerializer.Deserialize<MountAllowlistConfig>(json, new JsonSerializerOptions
                {
                    PropertyNameCaseInsensitive = true
                });
                if (config?.Allow is not null)
                {
                    allowed.AddRange(config.Allow);
                }
            }
            catch
            {
            }
        }

        string fullPath;
        try
        {
            fullPath = Path.GetFullPath(mountPath);
        }
        catch
        {
            return;
        }
        if (!allowed.Any(path => string.Equals(Path.GetFullPath(path), fullPath, StringComparison.OrdinalIgnoreCase)))
        {
            allowed.Add(fullPath);
        }

        var payload = JsonSerializer.Serialize(new MountAllowlistConfig(allowed.Distinct(StringComparer.OrdinalIgnoreCase).ToArray()), new JsonSerializerOptions
        {
            WriteIndented = true
        });

        File.WriteAllText(allowlistPath, payload);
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

    private sealed record MountAllowlistConfig(string[] Allow);
}
