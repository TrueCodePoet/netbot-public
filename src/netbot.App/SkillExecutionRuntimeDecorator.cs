using System.Text;
using System.Text.RegularExpressions;
using netbot.Core.Runtime;
using netbot.Core.Skills;
using netbot.Infrastructure.Skills;

namespace netbot.App;

public sealed class SkillExecutionRuntimeDecorator : IAgentRuntime
{
    private static readonly Regex HintBlockRegex = new(
        "\\[AUTO_SKILL_HINT\\](?<body>[\\s\\S]*?)\\[/AUTO_SKILL_HINT\\]",
        RegexOptions.Compiled | RegexOptions.IgnoreCase);

    private static readonly Regex NameLineRegex = new(
        "^\\s*name\\s*=\\s*(?<name>[^\\r\\n]+)",
        RegexOptions.Compiled | RegexOptions.IgnoreCase | RegexOptions.Multiline);

    private readonly string rootPath;
    private readonly IAgentRuntime innerRuntime;
    private readonly ISkillExecutionEngine skillExecutionEngine;
    private readonly SemaphoreSlim cacheLock = new(1, 1);
    // Per-groupFolder TTL cache: key = groupFolder (empty string = global-only).
    private readonly Dictionary<string, (IReadOnlyList<SkillDefinitionLoader.SkillDefinition> Skills, DateTimeOffset ExpiresAt)> skillCache = [];
    private readonly TimeSpan cacheTtl;

    public SkillExecutionRuntimeDecorator(
        string rootPath,
        IAgentRuntime innerRuntime,
        ISkillExecutionEngine skillExecutionEngine,
        TimeSpan? cacheTtl = null)
    {
        this.rootPath = rootPath;
        this.innerRuntime = innerRuntime;
        this.skillExecutionEngine = skillExecutionEngine;
        this.cacheTtl = cacheTtl ?? TimeSpan.FromSeconds(30);
    }

    public async Task<AgentRunResult> RunTurnAsync(AgentRunRequest request, CancellationToken cancellationToken = default)
    {
        var prepared = await PrepareRequestAsync(request, cancellationToken);
        return await innerRuntime.RunTurnAsync(prepared, cancellationToken);
    }

    public async IAsyncEnumerable<AgentStreamEvent> StreamTurnAsync(AgentRunRequest request, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken cancellationToken = default)
    {
        var prepared = await PrepareRequestAsync(request, cancellationToken);
        await foreach (var streamEvent in innerRuntime.StreamTurnAsync(prepared, cancellationToken))
        {
            yield return streamEvent;
        }
    }

    private async Task<AgentRunRequest> PrepareRequestAsync(AgentRunRequest request, CancellationToken cancellationToken)
    {
        var selectedSkillName = ExtractSkillNameFromHint(request.Prompt);
        if (string.IsNullOrWhiteSpace(selectedSkillName))
        {
            return request;
        }

        var definitions = await GetSkillDefinitionsAsync(request.GroupFolder);
        var selected = definitions.FirstOrDefault(definition =>
            string.Equals(definition.Name, selectedSkillName, StringComparison.OrdinalIgnoreCase));

        if (selected is null)
        {
            return request with { Prompt = InjectSkillResult(request.Prompt, selectedSkillName, null, "Selected skill not found.") };
        }

        if (selected.Runtime is null || string.IsNullOrWhiteSpace(selected.EntryPoint) || string.IsNullOrWhiteSpace(selected.WorkingDirectory))
        {
            var promptWithContext = await InjectInstructionSkillContextAsync(request.Prompt, selected, cancellationToken);
            return request with { Prompt = promptWithContext };
        }

        var input = ExtractIntentText(request.Prompt);
        var execution = await skillExecutionEngine.ExecuteSkillAsync(
            new SkillExecutionRequest(
                SkillName: selected.Name,
                Script: new SkillScript(
                    Name: selected.Name,
                    Runtime: selected.Runtime.Value,
                    EntryPoint: selected.EntryPoint,
                    WorkingDirectory: selected.WorkingDirectory,
                    Environment: selected.Environment,
                    Arguments: selected.Arguments),
                Input: input,
                GroupFolder: request.GroupFolder,
                CorrelationId: request.CorrelationId,
                Timeout: selected.Timeout),
            cancellationToken);

        var prompt = InjectSkillResult(request.Prompt, selected.Name, execution, null);
        return request with { Prompt = prompt };
    }

    private static async Task<string> InjectInstructionSkillContextAsync(
        string prompt,
        SkillDefinitionLoader.SkillDefinition skill,
        CancellationToken cancellationToken)
    {
        if (skill.Source != SkillDefinitionLoader.SkillDefinitionSource.TextSkill)
        {
            return prompt;
        }

        var instructions = await LoadInstructionBodyAsync(skill.DefinitionPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(instructions))
        {
            return prompt;
        }

        var trimmed = instructions.Trim();
        var maxLength = 4000;
        var truncated = trimmed.Length > maxLength ? trimmed[..maxLength] + "\n... (truncated)" : trimmed;

        var context = string.Join(Environment.NewLine,
        [
            "[AUTO_SKILL_CONTEXT]",
            $"name={skill.Name}",
            "mode=instructions",
            "instructions:",
            truncated,
            "[/AUTO_SKILL_CONTEXT]",
            string.Empty,
            prompt
        ]);

        return context;
    }

    private static async Task<string?> LoadInstructionBodyAsync(string definitionPath, CancellationToken cancellationToken)
    {
        if (!File.Exists(definitionPath))
        {
            return null;
        }

        var content = await File.ReadAllTextAsync(definitionPath, cancellationToken);
        if (string.IsNullOrWhiteSpace(content))
        {
            return null;
        }

        if (!content.StartsWith("---", StringComparison.Ordinal))
        {
            return content;
        }

        var separator = "\n---";
        var end = content.IndexOf(separator, 3, StringComparison.Ordinal);
        if (end < 0)
        {
            return content;
        }

        var bodyStart = end + separator.Length;
        return bodyStart >= content.Length ? null : content[bodyStart..].Trim();
    }

    private async Task<IReadOnlyList<SkillDefinitionLoader.SkillDefinition>> GetSkillDefinitionsAsync(string? groupFolder = null)
    {
        var key = string.IsNullOrWhiteSpace(groupFolder) ? string.Empty : groupFolder;
        var now = DateTimeOffset.UtcNow;

        if (skillCache.TryGetValue(key, out var cached) && now < cached.ExpiresAt)
        {
            return cached.Skills;
        }

        await cacheLock.WaitAsync();
        try
        {
            if (skillCache.TryGetValue(key, out cached) && now < cached.ExpiresAt)
            {
                return cached.Skills;
            }

            var skills = await SkillDefinitionLoader.LoadValidDefinitionsAsync(rootPath, string.IsNullOrWhiteSpace(groupFolder) ? null : groupFolder);
            skillCache[key] = (skills, now.Add(cacheTtl));
            return skills;
        }
        finally
        {
            cacheLock.Release();
        }
    }

    private static string? ExtractSkillNameFromHint(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return null;
        }

        var blockMatch = HintBlockRegex.Match(prompt);
        if (!blockMatch.Success)
        {
            return null;
        }

        var body = blockMatch.Groups["body"].Value;
        var nameMatch = NameLineRegex.Match(body);
        if (!nameMatch.Success)
        {
            return null;
        }

        return nameMatch.Groups["name"].Value.Trim();
    }

    private static string ExtractIntentText(string prompt)
    {
        if (string.IsNullOrWhiteSpace(prompt))
        {
            return string.Empty;
        }

        var withoutHint = HintBlockRegex.Replace(prompt, string.Empty);
        return withoutHint.Trim();
    }

    private static string InjectSkillResult(
        string prompt,
        string skillName,
        SkillExecutionResult? execution,
        string? overrideError)
    {
        var sb = new StringBuilder();
        sb.AppendLine("[AUTO_SKILL_RESULT]");
        sb.AppendLine($"name={skillName}");

        if (execution is null)
        {
            sb.AppendLine("status=failed");
            sb.AppendLine($"error={EscapeValue(overrideError ?? "Unknown skill execution error")}");
        }
        else
        {
            sb.AppendLine($"status={(execution.Succeeded ? "success" : "failed")}");
            sb.AppendLine($"runtime={execution.Runtime}");
            sb.AppendLine($"exitCode={execution.ExitCode}");
            sb.AppendLine($"timedOut={execution.TimedOut}");
            sb.AppendLine($"durationMs={(int)execution.Duration.TotalMilliseconds}");
            if (!string.IsNullOrWhiteSpace(execution.Output))
            {
                sb.AppendLine($"output={EscapeValue(execution.Output)}");
            }

            if (!string.IsNullOrWhiteSpace(execution.Error))
            {
                sb.AppendLine($"error={EscapeValue(execution.Error)}");
            }
        }

        sb.AppendLine("[/AUTO_SKILL_RESULT]");
        sb.AppendLine();
        sb.Append(prompt);
        return sb.ToString();
    }

    private static string EscapeValue(string value)
    {
        return value
            .Replace("\r", " ", StringComparison.Ordinal)
            .Replace("\n", " ", StringComparison.Ordinal)
            .Trim();
    }
}
