using System.Diagnostics;
using System.Text.Json;
using netbot.Core.Storage;
using netbot.Infrastructure.Storage;

namespace netbot.Integration.Tests;

public sealed class RuntimeCliCommandTests
{
	[Fact]
	public async Task RuntimeStatus_WithMissingCredentials_ReturnsStructuredReadinessPayload()
	{
		var root = CreateRoot();
		try
		{
			var result = await RunAppAsync(root, new Dictionary<string, string?>
			{
				["NETBOT_BOT_CONTAINER_IMAGE"] = "ghcr.io/example/netbot-bot:latest",
				["NETBOT_CONTAINER_IMAGE"] = "ghcr.io/example/netbot-runtime:latest",
				["COPILOT_GITHUB_TOKEN"] = string.Empty,
				["GH_TOKEN"] = null,
				["GITHUB_TOKEN"] = null,
				["OPENAI_API_KEY"] = string.Empty,
				["AZURE_OPENAI_API_KEY"] = string.Empty,
				["ANTHROPIC_API_KEY"] = string.Empty,
				["NETBOT_RUNTIME_ENGINE"] = null,
			}, "runtime", "status", "--json");

			Assert.Equal(1, result.ExitCode);
			using var json = JsonDocument.Parse(result.StdOut);
			Assert.False(json.RootElement.GetProperty("ready").GetBoolean());
			Assert.Equal("missing", json.RootElement.GetProperty("credentialStatus").GetString());
			Assert.Equal("copilot-sdk", json.RootElement.GetProperty("bridgeMode").GetString());
			Assert.Equal(0, json.RootElement.GetProperty("storedSessionCount").GetInt32());
		}
		finally
		{
			Cleanup(root);
		}
	}

	[Fact]
	public async Task RuntimeSessionReset_CreatesCleanSessionDirectoryAndStatusReflectsIt()
	{
		var root = CreateRoot();
		try
		{
			var emptyEnvironment = new Dictionary<string, string?>();
			var before = await RunAppAsync(root, emptyEnvironment, "runtime", "session", "status", "--group-folder", "alpha", "--json");
			var reset = await RunAppAsync(root, emptyEnvironment, "runtime", "session", "reset", "--group-folder", "alpha", "--json");
			var after = await RunAppAsync(root, emptyEnvironment, "runtime", "session", "status", "--group-folder", "alpha", "--json");

			Assert.Equal(0, before.ExitCode);
			Assert.Equal(0, reset.ExitCode);
			Assert.Equal(0, after.ExitCode);

			using var beforeJson = JsonDocument.Parse(before.StdOut);
			using var resetJson = JsonDocument.Parse(reset.StdOut);
			using var afterJson = JsonDocument.Parse(after.StdOut);

			Assert.Equal(JsonValueKind.Null, beforeJson.RootElement.GetProperty("persistedSessionId").ValueKind);
			Assert.Equal(0, beforeJson.RootElement.GetProperty("fileCount").GetInt32());
			Assert.True(resetJson.RootElement.GetProperty("directoryExists").GetBoolean());
			Assert.True(afterJson.RootElement.GetProperty("directoryExists").GetBoolean());
			Assert.False(afterJson.RootElement.GetProperty("hasArtifacts").GetBoolean());
			Assert.Equal(0, afterJson.RootElement.GetProperty("fileCount").GetInt32());
		}
		finally
		{
			Cleanup(root);
		}
	}

	[Fact]
	public async Task GroupsRuntimeSet_RuntimeStatusReflectsPerGroupOverrides()
	{
		var root = CreateRoot();
		try
		{
			var environment = new Dictionary<string, string?>
			{
				["NETBOT_BOT_CONTAINER_IMAGE"] = "ghcr.io/example/netbot-bot:latest",
				["NETBOT_CONTAINER_IMAGE"] = "ghcr.io/example/netbot-runtime:latest",
				["COPILOT_GITHUB_TOKEN"] = string.Empty,
				["GH_TOKEN"] = null,
				["GITHUB_TOKEN"] = null,
				["OPENAI_API_KEY"] = string.Empty,
				["AZURE_OPENAI_API_KEY"] = string.Empty,
				["ANTHROPIC_API_KEY"] = string.Empty,
			};

			var register = await RunAppAsync(
				root,
				environment,
				"groups", "register",
				"--jid", "alpha@g.us",
				"--name", "Alpha",
				"--folder", "alpha",
				"--trigger", "!alpha");

			var setRuntime = await RunAppAsync(
				root,
				environment,
				"groups", "runtime", "set",
				"--folder", "alpha",
				"--engine", "claude-cli",
				"--model", "claude-sonnet-test",
				"--bot-runtime-image", "ghcr.io/example/custom-bot:latest",
				"--thinking", "high",
				"--allow-read", "true",
				"--allow-shell", "false",
				"--allow-custom-tools", "false");

			var showRuntime = await RunAppAsync(
				root,
				environment,
				"groups", "runtime", "show",
				"--folder", "alpha",
				"--json");

			var status = await RunAppAsync(
				root,
				environment,
				"runtime", "status",
				"--group-folder", "alpha",
				"--json");

			Assert.Equal(0, register.ExitCode);
			Assert.Equal(0, setRuntime.ExitCode);
			Assert.Equal(0, showRuntime.ExitCode);
			Assert.Equal(1, status.ExitCode);

			using var showJson = JsonDocument.Parse(showRuntime.StdOut);
			Assert.Equal("claude-cli", showJson.RootElement.GetProperty("overrideRuntime").GetProperty("engine").GetString());
			Assert.Equal("claude-sonnet-test", showJson.RootElement.GetProperty("overrideRuntime").GetProperty("model").GetString());
			Assert.Equal("ghcr.io/example/custom-bot:latest", showJson.RootElement.GetProperty("overrideRuntime").GetProperty("botRuntimeImage").GetString());
			Assert.Equal("high", showJson.RootElement.GetProperty("overrideRuntime").GetProperty("reasoningEffort").GetString());
			Assert.True(showJson.RootElement.GetProperty("overrideRuntime").GetProperty("permissions").GetProperty("allowRead").GetBoolean());
			Assert.False(showJson.RootElement.GetProperty("overrideRuntime").GetProperty("permissions").GetProperty("allowShell").GetBoolean());
			Assert.False(showJson.RootElement.GetProperty("overrideRuntime").GetProperty("permissions").GetProperty("allowCustomTools").GetBoolean());

			using var statusJson = JsonDocument.Parse(status.StdOut);
			Assert.Equal("alpha", statusJson.RootElement.GetProperty("groupFolder").GetString());
			Assert.Equal("claude-cli", statusJson.RootElement.GetProperty("engine").GetString());
			Assert.Equal("claude-sonnet-test", statusJson.RootElement.GetProperty("model").GetString());
			Assert.Equal("high", statusJson.RootElement.GetProperty("reasoningEffort").GetString());
			Assert.Equal("ghcr.io/example/custom-bot:latest", statusJson.RootElement.GetProperty("botRuntimeImage").GetString());
			Assert.Equal("direct", statusJson.RootElement.GetProperty("toolMode").GetString());
			Assert.True(statusJson.RootElement.GetProperty("directTools").GetArrayLength() > 0);
			Assert.True(statusJson.RootElement.GetProperty("permissions").GetProperty("read").GetBoolean());
			Assert.False(statusJson.RootElement.GetProperty("permissions").GetProperty("shell").GetBoolean());
		}
		finally
		{
			Cleanup(root);
		}
	}

	[Fact]
	public async Task Doctor_ReportsSessionAndGroupIntegrityDrift()
	{
		var root = CreateRoot();
		try
		{
			var store = new SqliteNetbotStore(root);
			await store.InitializeAsync();
			await store.SetRegisteredGroupAsync(
				"alpha@g.us",
				new RegisteredGroup("Alpha", "alpha", "@netbot", DateTimeOffset.UtcNow, false, null));
			await store.SetSessionAsync("ghost", "ghost-session");

			Directory.CreateDirectory(Path.Combine(root, "data", "sessions", "alpha"));
			Directory.CreateDirectory(Path.Combine(root, "data", "sessions", "zombie"));

			var result = await RunAppAsync(root, new Dictionary<string, string?>(), "doctor", "--json");

			Assert.Equal(1, result.ExitCode);
			using var json = JsonDocument.Parse(result.StdOut);
			Assert.Contains(
				json.RootElement.GetProperty("registeredGroupFoldersMissing").EnumerateArray().Select(element => element.GetString()),
				value => value == "alpha");
			Assert.Contains(
				json.RootElement.GetProperty("orphanedSessionRecords").EnumerateArray().Select(element => element.GetString()),
				value => value == "ghost");
			Assert.Contains(
				json.RootElement.GetProperty("orphanedSessionDirectories").EnumerateArray().Select(element => element.GetString()),
				value => value == "zombie");
		}
		finally
		{
			Cleanup(root);
		}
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
		var root = Path.Combine(Path.GetTempPath(), "netbot-runtime-cli-tests", Guid.NewGuid().ToString("N"));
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
}