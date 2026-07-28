using netbot.App;
using netbot.Core.Runtime;
using netbot.Core.Skills;

namespace netbot.Integration.Tests;

public sealed class SkillExecutionRuntimeDecoratorTests
{
    [Fact]
    public async Task RunTurnAsync_ExecutesHintedSkillAndInjectsResultIntoPrompt()
    {
        var root = CreateTempRoot();
        try
        {
            var skillDir = Path.Combine(root, "skills", "echo");
            Directory.CreateDirectory(skillDir);
            var entryPoint = Path.Combine(skillDir, "echo.py");
            await File.WriteAllTextAsync(entryPoint, "print('ok')\n");
            await File.WriteAllTextAsync(
                Path.Combine(skillDir, "SKILL.md"),
                """
                ---
                name: echo-skill
                runtime: python
                entryPoint: echo.py
                ---
                """);

            var innerRuntime = new CapturingRuntime();
            var skillEngine = new CapturingSkillEngine();
            var decorator = new SkillExecutionRuntimeDecorator(root, innerRuntime, skillEngine, TimeSpan.FromMinutes(5));

            var prompt = string.Join(Environment.NewLine,
            [
                "[AUTO_SKILL_HINT]",
                "name=echo-skill",
                "runtime=Python",
                "[/AUTO_SKILL_HINT]",
                "<messages><message sender=\"user\">run echo</message></messages>"
            ]);

            await decorator.RunTurnAsync(new AgentRunRequest("main", "main@g.us", prompt, null));

            Assert.NotNull(skillEngine.LastRequest);
            Assert.Equal("echo-skill", skillEngine.LastRequest!.SkillName);

            Assert.NotNull(innerRuntime.LastRequest);
            Assert.Contains("[AUTO_SKILL_RESULT]", innerRuntime.LastRequest!.Prompt, StringComparison.Ordinal);
            Assert.Contains("name=echo-skill", innerRuntime.LastRequest.Prompt, StringComparison.Ordinal);
            Assert.Contains("status=success", innerRuntime.LastRequest.Prompt, StringComparison.Ordinal);
            Assert.Contains("output=script-output", innerRuntime.LastRequest.Prompt, StringComparison.Ordinal);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task RunTurnAsync_InjectsInstructionContextForMarkdownOnlySkill()
    {
        var root = CreateTempRoot();
        try
        {
            var skillDir = Path.Combine(root, "skills", "guide");
            Directory.CreateDirectory(skillDir);
            await File.WriteAllTextAsync(
                Path.Combine(skillDir, "SKILL.md"),
                """
                ---
                name: deploy-guide
                description: deployment guidance
                ---

                # Deploy Guide

                Step 1: verify configuration.
                Step 2: run health checks.
                """);

            var innerRuntime = new CapturingRuntime();
            var skillEngine = new CapturingSkillEngine();
            var decorator = new SkillExecutionRuntimeDecorator(root, innerRuntime, skillEngine, TimeSpan.FromMinutes(5));

            var prompt = string.Join(Environment.NewLine,
            [
                "[AUTO_SKILL_HINT]",
                "name=deploy-guide",
                "mode=instructions",
                "[/AUTO_SKILL_HINT]",
                "<messages><message sender=\"user\">help deploy safely</message></messages>"
            ]);

            await decorator.RunTurnAsync(new AgentRunRequest("main", "main@g.us", prompt, null));

            Assert.Null(skillEngine.LastRequest);
            Assert.NotNull(innerRuntime.LastRequest);
            Assert.Contains("[AUTO_SKILL_CONTEXT]", innerRuntime.LastRequest!.Prompt, StringComparison.Ordinal);
            Assert.Contains("name=deploy-guide", innerRuntime.LastRequest.Prompt, StringComparison.Ordinal);
            Assert.Contains("Step 1: verify configuration.", innerRuntime.LastRequest.Prompt, StringComparison.Ordinal);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    [Fact]
    public async Task RunTurnAsync_UsesGroupFolderSpecificSkillCache()
    {
        // Verify that skills are loaded per group folder so a skill that exists only
        // for group-a is found for group-a but reports "not found" for group-b.
        var root = CreateTempRoot();
        try
        {
            // Group-specific markdown skill: only present in "group-a" folder.
            var groupASkillDir = Path.Combine(root, "groups", "group-a", "skills", "group-a-tool");
            Directory.CreateDirectory(groupASkillDir);
            await File.WriteAllTextAsync(Path.Combine(groupASkillDir, "SKILL.md"),
                """
                ---
                name: group-a-tool
                description: group a only
                ---

                # Group A Tool

                Instructions for group-a only.
                """);

            var runtimeA = new CapturingRuntime();
            var runtimeB = new CapturingRuntime();
            var skillEngine = new CapturingSkillEngine();

            var decoratorA = new SkillExecutionRuntimeDecorator(root, runtimeA, skillEngine, TimeSpan.FromMinutes(5));
            var decoratorB = new SkillExecutionRuntimeDecorator(root, runtimeB, skillEngine, TimeSpan.FromMinutes(5));

            var hintPrompt = string.Join(Environment.NewLine,
            [
                "[AUTO_SKILL_HINT]",
                "name=group-a-tool",
                "mode=instructions",
                "[/AUTO_SKILL_HINT]",
                "<messages><message sender=\"user\">use the tool</message></messages>"
            ]);

            // Group-a has the skill: context should be injected.
            await decoratorA.RunTurnAsync(new AgentRunRequest("group-a", "a@g.us", hintPrompt, null));
            Assert.NotNull(runtimeA.LastRequest);
            Assert.Contains("[AUTO_SKILL_CONTEXT]", runtimeA.LastRequest!.Prompt, StringComparison.Ordinal);
            Assert.Contains("group-a-tool", runtimeA.LastRequest.Prompt, StringComparison.Ordinal);

            // Group-b does NOT have the skill: "not found" result injected instead.
            await decoratorB.RunTurnAsync(new AgentRunRequest("group-b", "b@g.us", hintPrompt, null));
            Assert.NotNull(runtimeB.LastRequest);
            Assert.Contains("Selected skill not found", runtimeB.LastRequest!.Prompt, StringComparison.Ordinal);
            Assert.DoesNotContain("[AUTO_SKILL_CONTEXT]", runtimeB.LastRequest.Prompt, StringComparison.Ordinal);
        }
        finally
        {
            SafeDelete(root);
        }
    }

    private static string CreateTempRoot()
    {
        var path = Path.Combine(Path.GetTempPath(), $"netbot-runtime-decorator-tests-{Guid.NewGuid():N}");
        Directory.CreateDirectory(path);
        return path;
    }

    private static void SafeDelete(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
        }
    }

    private sealed class CapturingRuntime : IAgentRuntime
    {
        public AgentRunRequest? LastRequest { get; private set; }

        public Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(new AgentRunResult(true, "ok", null, null));
        }

        public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentRunRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            await Task.Yield();
            yield return new AgentStreamEvent("result", "ok", null, DateTimeOffset.UtcNow);
        }
    }

    private sealed class CapturingSkillEngine : ISkillExecutionEngine
    {
        public SkillExecutionRequest? LastRequest { get; private set; }

        public Task<SkillExecutionResult> ExecuteSkillAsync(SkillExecutionRequest request, CancellationToken cancellationToken = default)
        {
            LastRequest = request;
            return Task.FromResult(new SkillExecutionResult(
                Succeeded: true,
                Output: "script-output",
                Error: null,
                ExitCode: 0,
                Runtime: request.Script.Runtime,
                Duration: TimeSpan.FromMilliseconds(5),
                TimedOut: false));
        }

        public IReadOnlyCollection<ScriptRuntimeKind> GetSupportedRuntimes()
        {
            return [ScriptRuntimeKind.DotNet, ScriptRuntimeKind.Python, ScriptRuntimeKind.TypeScript];
        }
    }
}
