using System.Text.Json;
using netbot.Core.Skills;

namespace netbot.Infrastructure.Skills;

public static class SkillDefinitionLoader
{
    public static async Task<IReadOnlyList<SkillDefinition>> LoadValidDefinitionsAsync(string rootPath, string? groupFolder = null)
    {
        var scan = await ScanAsync(rootPath, groupFolder);
        return [.. scan.Documents.Where(document => document.Issues.Count == 0).Select(document => document.Definition!)];
    }

    public static async Task<SkillValidationReport> ValidateAsync(string rootPath, string? groupFolder = null)
    {
        var scan = await ScanAsync(rootPath, groupFolder);
        var total = scan.Documents.Count;
        var invalid = scan.Documents.Count(document => document.Issues.Count > 0);
        var valid = total - invalid;

        var issues = scan.Documents
            .SelectMany(document => document.Issues)
            .Select(issue => new SkillValidationIssue(issue.File, issue.Code, issue.Message))
            .ToArray();

        return new SkillValidationReport(total, valid, invalid, issues);
    }

    private static async Task<SkillScanResult> ScanAsync(string rootPath, string? groupFolder = null)
    {
        var documents = new List<SkillScanDocument>();

        // ── Global skills dir ─────────────────────────────────────────────────
        var globalSkillsDir = Path.Combine(rootPath, "skills");
        if (Directory.Exists(globalSkillsDir))
        {
            await ScanDirectoryAsync(globalSkillsDir, documents);
        }

        // ── Per-group skills dir (merged with global) ─────────────────────────
        if (!string.IsNullOrWhiteSpace(groupFolder))
        {
            var groupSkillsDir = Path.Combine(rootPath, "groups", groupFolder, "skills");
            if (Directory.Exists(groupSkillsDir))
            {
                await ScanDirectoryAsync(groupSkillsDir, documents);
            }
        }

        return new SkillScanResult(documents);
    }

    private static async Task ScanDirectoryAsync(string skillsDir, List<SkillScanDocument> documents)
    {
        var jsonFiles = Directory
            .EnumerateFiles(skillsDir, "*.json", SearchOption.AllDirectories)
            .Where(file => !IsIgnoredSkillFile(file, skillsDir));
        foreach (var file in jsonFiles)
        {
            documents.Add(await ParseJsonDocumentAsync(file, skillsDir));
        }

        var skillFiles = Directory
            .EnumerateFiles(skillsDir, "SKILL.md", SearchOption.AllDirectories)
            .Where(file => !IsIgnoredSkillFile(file, skillsDir));
        foreach (var file in skillFiles)
        {
            documents.Add(await ParseTextSkillDocumentAsync(file, skillsDir));
        }
    }

    private static bool IsIgnoredSkillFile(string filePath, string skillsDir)
    {
        var relative = Path.GetRelativePath(skillsDir, filePath);
        var separators = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
        var segments = relative.Split(separators, StringSplitOptions.RemoveEmptyEntries);

        foreach (var segment in segments)
        {
            if (string.Equals(segment, "bin", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment, "obj", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment, "node_modules", StringComparison.OrdinalIgnoreCase)
                || string.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static async Task<SkillScanDocument> ParseJsonDocumentAsync(string filePath, string skillsDir)
    {
        try
        {
            var json = await File.ReadAllTextAsync(filePath);
            var manifest = JsonSerializer.Deserialize<SkillManifestDocument>(json, new JsonSerializerOptions
            {
                PropertyNameCaseInsensitive = true
            });

            if (manifest is null)
            {
                return SkillScanDocument.WithIssue(filePath, "manifest_empty", "Manifest is empty or invalid JSON object.");
            }

            return BuildDocument(manifest, filePath, skillsDir, SkillDefinitionSource.JsonManifest);
        }
        catch (Exception ex)
        {
            return SkillScanDocument.WithIssue(filePath, "json_parse_error", ex.Message);
        }
    }

    private static async Task<SkillScanDocument> ParseTextSkillDocumentAsync(string filePath, string skillsDir)
    {
        try
        {
            var content = await File.ReadAllTextAsync(filePath);
            var frontmatter = ParseFrontmatter(content);
            var heading = ExtractHeading(content);
            var parentDirName = Path.GetFileName(Path.GetDirectoryName(filePath) ?? string.Empty);

            var arguments = ParseArguments(frontmatter.TryGetValue("arguments", out var argsRaw) ? argsRaw : null);
            var environment = ParseEnvironment(frontmatter);
            var timeoutSeconds = ParsePositiveInt(frontmatter.TryGetValue("timeoutSeconds", out var timeoutRaw) ? timeoutRaw : null);

            var manifest = new SkillManifestDocument(
                Name: ResolveFirstValue(frontmatter, "name") ?? parentDirName,
                Runtime: ResolveFirstValue(frontmatter, "runtime"),
                EntryPoint: ResolveFirstValue(frontmatter, "entryPoint"),
                Description: ResolveFirstValue(frontmatter, "description") ?? heading,
                WorkingDirectory: ResolveFirstValue(frontmatter, "workingDirectory"),
                Environment: environment,
                Arguments: arguments,
                TimeoutSeconds: timeoutSeconds);

            return BuildDocument(manifest, filePath, skillsDir, SkillDefinitionSource.TextSkill);
        }
        catch (Exception ex)
        {
            return SkillScanDocument.WithIssue(filePath, "skill_parse_error", ex.Message);
        }
    }

    private static SkillScanDocument BuildDocument(
        SkillManifestDocument manifest,
        string filePath,
        string skillsDir,
        SkillDefinitionSource source)
    {
        var issues = ValidateManifest(filePath, manifest, skillsDir, source);
        if (issues.Count > 0)
        {
            return new SkillScanDocument(filePath, source, null, issues);
        }

        ScriptRuntimeKind? runtime = null;
        if (!string.IsNullOrWhiteSpace(manifest.Runtime))
        {
            TryParseRuntimeKind(manifest.Runtime!, out var parsedRuntime);
            runtime = parsedRuntime;
        }

        var manifestDir = Path.GetDirectoryName(filePath) ?? skillsDir;
        var resolvedEntry = string.IsNullOrWhiteSpace(manifest.EntryPoint)
            ? null
            : ResolvePath(manifest.EntryPoint!, manifestDir);
        var resolvedWorkingDirectory = string.IsNullOrWhiteSpace(manifest.WorkingDirectory)
            ? (resolvedEntry is null ? null : manifestDir)
            : ResolvePath(manifest.WorkingDirectory, manifestDir);
        TimeSpan? timeout = manifest.TimeoutSeconds is > 0
            ? TimeSpan.FromSeconds(manifest.TimeoutSeconds.Value)
            : null;

        var definition = new SkillDefinition(
            Name: manifest.Name.Trim(),
            Description: manifest.Description?.Trim(),
            Runtime: runtime,
            EntryPoint: resolvedEntry,
            WorkingDirectory: resolvedWorkingDirectory,
            Environment: manifest.Environment,
            Arguments: manifest.Arguments,
            Timeout: timeout,
            DefinitionPath: filePath,
            Source: source);

        return new SkillScanDocument(filePath, source, definition, []);
    }

    private static List<SkillValidationIssue> ValidateManifest(
        string filePath,
        SkillManifestDocument manifest,
        string skillsDir,
        SkillDefinitionSource source)
    {
        var issues = new List<SkillValidationIssue>();

        var isTextSkill = source == SkillDefinitionSource.TextSkill;
        var hasRuntime = !string.IsNullOrWhiteSpace(manifest.Runtime);
        var hasEntryPoint = !string.IsNullOrWhiteSpace(manifest.EntryPoint);

        if (string.IsNullOrWhiteSpace(manifest.Name))
        {
            issues.Add(new SkillValidationIssue(filePath, "name_missing", "Field 'name' is required."));
        }

        if (!isTextSkill && !hasRuntime)
        {
            issues.Add(new SkillValidationIssue(filePath, "runtime_missing", "Field 'runtime' is required."));
        }

        if (!isTextSkill && !hasEntryPoint)
        {
            issues.Add(new SkillValidationIssue(filePath, "entrypoint_missing", "Field 'entryPoint' is required."));
        }

        if (isTextSkill && hasRuntime != hasEntryPoint)
        {
            issues.Add(new SkillValidationIssue(
                filePath,
                "text_skill_executable_fields_incomplete",
                "Text skills must provide both 'runtime' and 'entryPoint' to be executable, or omit both for instruction-only mode."));
        }

        if (hasRuntime && !TryParseRuntimeKind(manifest.Runtime!, out _))
        {
            issues.Add(new SkillValidationIssue(filePath, "runtime_invalid", $"Unsupported runtime '{manifest.Runtime}'."));
        }

        if (manifest.TimeoutSeconds is <= 0)
        {
            issues.Add(new SkillValidationIssue(filePath, "timeout_invalid", "Field 'timeoutSeconds' must be greater than 0 when provided."));
        }

        var manifestDir = Path.GetDirectoryName(filePath) ?? skillsDir;

        if (hasEntryPoint)
        {
            var entryPoint = ResolvePath(manifest.EntryPoint!, manifestDir);
            if (!File.Exists(entryPoint))
            {
                issues.Add(new SkillValidationIssue(filePath, "entrypoint_not_found", $"Entry point not found: {entryPoint}"));
            }
        }

        if (!string.IsNullOrWhiteSpace(manifest.WorkingDirectory))
        {
            var workingDirectory = ResolvePath(manifest.WorkingDirectory, manifestDir);
            if (!Directory.Exists(workingDirectory))
            {
                issues.Add(new SkillValidationIssue(filePath, "working_directory_not_found", $"Working directory not found: {workingDirectory}"));
            }
        }

        return issues;
    }

    private static Dictionary<string, string> ParseFrontmatter(string content)
    {
        var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (!content.StartsWith("---", StringComparison.Ordinal))
        {
            return result;
        }

        var separator = "\n---";
        var end = content.IndexOf(separator, 3, StringComparison.Ordinal);
        if (end < 0)
        {
            return result;
        }

        var block = content[3..end].Trim();
        foreach (var rawLine in block.Split('\n'))
        {
            var line = rawLine.Trim();
            if (string.IsNullOrWhiteSpace(line) || line.StartsWith('#'))
            {
                continue;
            }

            var colon = line.IndexOf(':');
            if (colon <= 0)
            {
                continue;
            }

            var key = line[..colon].Trim();
            var value = line[(colon + 1)..].Trim().Trim('"', '\'');
            result[key] = value;
        }

        return result;
    }

    private static string? ExtractHeading(string content)
    {
        foreach (var rawLine in content.Split('\n'))
        {
            var line = rawLine.Trim();
            if (line.StartsWith("# ", StringComparison.Ordinal))
            {
                return line[2..].Trim();
            }
        }

        return null;
    }

    private static List<string>? ParseArguments(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        var normalized = raw.Trim();
        if (normalized.StartsWith('[') && normalized.EndsWith(']'))
        {
            normalized = normalized[1..^1];
        }

        var parts = normalized
            .Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries)
            .Select(value => value.Trim('"', '\''))
            .Where(value => !string.IsNullOrWhiteSpace(value))
            .ToList();

        return parts.Count == 0 ? null : parts;
    }

    private static Dictionary<string, string>? ParseEnvironment(Dictionary<string, string> frontmatter)
    {
        var env = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in frontmatter)
        {
            if (key.StartsWith("env.", StringComparison.OrdinalIgnoreCase))
            {
                env[key[4..]] = value;
                continue;
            }

            if (key.StartsWith("environment.", StringComparison.OrdinalIgnoreCase))
            {
                env[key[12..]] = value;
            }
        }

        return env.Count == 0 ? null : env;
    }

    private static int? ParsePositiveInt(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        return int.TryParse(raw, out var value) ? value : null;
    }

    private static string? ResolveFirstValue(Dictionary<string, string> frontmatter, string key)
    {
        return frontmatter.TryGetValue(key, out var value) ? value : null;
    }

    private static bool TryParseRuntimeKind(string runtime, out ScriptRuntimeKind kind)
    {
        kind = ScriptRuntimeKind.DotNet;
        if (string.Equals(runtime, "dotnet", StringComparison.OrdinalIgnoreCase)
            || string.Equals(runtime, "csharp", StringComparison.OrdinalIgnoreCase))
        {
            kind = ScriptRuntimeKind.DotNet;
            return true;
        }

        if (string.Equals(runtime, "python", StringComparison.OrdinalIgnoreCase)
            || string.Equals(runtime, "py", StringComparison.OrdinalIgnoreCase))
        {
            kind = ScriptRuntimeKind.Python;
            return true;
        }

        if (string.Equals(runtime, "typescript", StringComparison.OrdinalIgnoreCase)
            || string.Equals(runtime, "ts", StringComparison.OrdinalIgnoreCase))
        {
            kind = ScriptRuntimeKind.TypeScript;
            return true;
        }

        return false;
    }

    private static string ResolvePath(string pathValue, string baseDirectory)
    {
        if (Path.IsPathRooted(pathValue))
        {
            return pathValue;
        }

        return Path.GetFullPath(Path.Combine(baseDirectory, pathValue));
    }

    public sealed record SkillManifestDocument(
        string Name,
        string? Runtime,
        string? EntryPoint,
        string? Description,
        string? WorkingDirectory,
        Dictionary<string, string>? Environment,
        List<string>? Arguments,
        int? TimeoutSeconds);

    public sealed record SkillDefinition(
        string Name,
        string? Description,
        ScriptRuntimeKind? Runtime,
        string? EntryPoint,
        string? WorkingDirectory,
        IReadOnlyDictionary<string, string>? Environment,
        IReadOnlyList<string>? Arguments,
        TimeSpan? Timeout,
        string DefinitionPath,
        SkillDefinitionSource Source);

    public enum SkillDefinitionSource
    {
        JsonManifest,
        TextSkill
    }

    public sealed record SkillValidationIssue(string File, string Code, string Message);

    public sealed record SkillValidationReport(
        int TotalFiles,
        int ValidFiles,
        int InvalidFiles,
        IReadOnlyList<SkillValidationIssue> Issues);

    private sealed record SkillScanDocument(
        string File,
        SkillDefinitionSource Source,
        SkillDefinition? Definition,
        IReadOnlyList<SkillValidationIssue> Issues)
    {
        public static SkillScanDocument WithIssue(string file, string code, string message)
        {
            return new SkillScanDocument(file, SkillDefinitionSource.JsonManifest, null, [new SkillValidationIssue(file, code, message)]);
        }
    }

    private sealed record SkillScanResult(IReadOnlyList<SkillScanDocument> Documents);
}
