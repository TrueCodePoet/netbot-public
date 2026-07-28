using System.Diagnostics;
using System.Text.Json;

namespace netbot.Integration.Tests;

public sealed class RuntimeCliLiveTests
{
	[Fact]
	[Trait("Category", "Live")]
	public async Task RuntimeTurn_LiveCredentials_PersistsAndReusesSession()
	{
		if (!string.Equals(Environment.GetEnvironmentVariable("NETBOT_LIVE_RUNTIME_E2E"), "1", StringComparison.Ordinal))
		{
			return;
		}

		if (LooksLikePlaceholderImage(Environment.GetEnvironmentVariable("NETBOT_BOT_CONTAINER_IMAGE"))
			|| LooksLikePlaceholderImage(Environment.GetEnvironmentVariable("NETBOT_CONTAINER_IMAGE")))
		{
			return;
		}

		var root = CreateRoot();
		try
		{
			var environment = BuildLiveEnvironment();
			var first = await RunAppAsync(
				root,
				environment,
				"runtime", "turn",
				"--group-folder", "live",
				"--chat-jid", "live@g.us",
				"--prompt", "Reply with exactly NETBOT_LIVE_OK and nothing else.",
				"--json");

			Assert.Equal(0, first.ExitCode);
			using var firstJson = JsonDocument.Parse(first.StdOut);
			Assert.True(firstJson.RootElement.GetProperty("succeeded").GetBoolean());
			var newSessionId = firstJson.RootElement.GetProperty("newSessionId").GetString();
			Assert.False(string.IsNullOrWhiteSpace(newSessionId));

			var sessionStatus = await RunAppAsync(root, environment, "runtime", "session", "status", "--group-folder", "live", "--json");
			Assert.Equal(0, sessionStatus.ExitCode);
			using var sessionJson = JsonDocument.Parse(sessionStatus.StdOut);
			Assert.Equal(newSessionId, sessionJson.RootElement.GetProperty("persistedSessionId").GetString());

			var second = await RunAppAsync(
				root,
				environment,
				"runtime", "turn",
				"--group-folder", "live",
				"--chat-jid", "live@g.us",
				"--prompt", "Reply with exactly NETBOT_LIVE_SECOND and nothing else.",
				"--json");

			Assert.Equal(0, second.ExitCode);
			using var secondJson = JsonDocument.Parse(second.StdOut);
			Assert.True(secondJson.RootElement.GetProperty("succeeded").GetBoolean());
			Assert.Equal(newSessionId, secondJson.RootElement.GetProperty("effectiveSessionId").GetString());
		}
		finally
		{
			Cleanup(root);
		}
	}

	private static Dictionary<string, string?> BuildLiveEnvironment()
	{
		var environment = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase);
		foreach (var name in new[]
		{
			"NETBOT_BOT_CONTAINER_IMAGE",
			"NETBOT_CONTAINER_IMAGE",
			"COPILOT_GITHUB_TOKEN",
			"GH_TOKEN",
			"GITHUB_TOKEN",
			"OPENAI_API_KEY",
			"OPENAI_BASE_URL",
			"OPENAI_MODEL",
			"AZURE_OPENAI_API_KEY",
			"ANTHROPIC_API_KEY",
			"NETBOT_CONTAINER_GUARD_MODE",
			"NETBOT_SKILL_EXECUTION_MODE",
			"NETBOT_AGENT_RUNTIME_ENGINE",
			"NETBOT_AGENT_RUNTIME_BRIDGE_MODE",
		})
		{
			environment[name] = Environment.GetEnvironmentVariable(name);
		}

		if (string.IsNullOrWhiteSpace(environment["NETBOT_CONTAINER_GUARD_MODE"]))
		{
			environment["NETBOT_CONTAINER_GUARD_MODE"] = "off";
		}

		return environment;
	}

	private static async Task<(int ExitCode, string StdOut, string StdErr)> RunAppAsync(
		string workingDirectory,
		IReadOnlyDictionary<string, string?> environment,
		params string[] args)
	{
		var appDllPath = ResolveAppDllPath();
		var psi = new ProcessStartInfo
		{
			FileName = "dotnet",
			WorkingDirectory = workingDirectory,
			UseShellExecute = false,
			RedirectStandardOutput = true,
			RedirectStandardError = true
		};

		psi.ArgumentList.Add(appDllPath);
		foreach (var arg in args)
		{
			psi.ArgumentList.Add(arg);
		}

		foreach (var (key, value) in environment)
		{
			if (value is null)
			{
				psi.Environment.Remove(key);
			}
			else
			{
				psi.Environment[key] = value;
			}
		}

		psi.Environment["NETBOT_DATA_DIR"] = workingDirectory;

		using var process = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start netbot app process.");
		var stdOutTask = process.StandardOutput.ReadToEndAsync();
		var stdErrTask = process.StandardError.ReadToEndAsync();
		await process.WaitForExitAsync();
		return (process.ExitCode, await stdOutTask, await stdErrTask);
	}

	private static string ResolveAppDllPath()
	{
		foreach (var name in new[] { "netbot.dll", "netbot.App.dll" })
		{
			var candidate = Path.Combine(AppContext.BaseDirectory, name);
			if (File.Exists(candidate))
			{
				return candidate;
			}
		}

		throw new FileNotFoundException("Could not locate netbot.dll (or netbot.App.dll) in test output directory.",
			Path.Combine(AppContext.BaseDirectory, "netbot.dll"));
	}

	private static string CreateRoot()
	{
		var root = Path.Combine(Path.GetTempPath(), "netbot-runtime-live-tests", Guid.NewGuid().ToString("N"));
		Directory.CreateDirectory(root);
		return root;
	}

	private static void Cleanup(string root)
	{
		if (!Directory.Exists(root))
		{
			return;
		}

		try { Directory.Delete(root, recursive: true); } catch { }
	}

	private static bool LooksLikePlaceholderImage(string? value)
	{
		if (string.IsNullOrWhiteSpace(value))
		{
			return true;
		}

		return value.Contains("example", StringComparison.OrdinalIgnoreCase)
			|| value.Contains("placeholder", StringComparison.OrdinalIgnoreCase)
			|| value.Contains("invalid", StringComparison.OrdinalIgnoreCase);
	}
}