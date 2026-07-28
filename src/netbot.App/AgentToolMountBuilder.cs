using System.Text;
using netbot.Core.Runtime;

namespace netbot.App;

internal static class AgentToolMountBuilder
{
    private const string ContainerToolSourceRoot = "/opt/netbot-agent-tools-all";

    public static string PrepareFilteredToolDirectory(string rootPath, string groupFolder, AgentToolPolicy toolPolicy)
    {
        var toolsRoot = Path.Combine(rootPath, "data", "runtime-agent-tools");
        var targetDir = Path.Combine(toolsRoot, groupFolder);
        Directory.CreateDirectory(targetDir);

        foreach (var existing in Directory.EnumerateFiles(targetDir, "*.ts", SearchOption.TopDirectoryOnly))
        {
            File.Delete(existing);
        }

        foreach (var toolId in toolPolicy.NormalizedAllowedToolIds)
        {
            var definition = AgentToolCatalog.Find(toolId);
            if (definition is null)
            {
                continue;
            }

            File.WriteAllText(
                Path.Combine(targetDir, definition.ScriptFileName),
                BuildWrapperScript(definition.ScriptFileName),
                Encoding.UTF8);
        }

        return targetDir;
    }

    private static string BuildWrapperScript(string scriptFileName)
    {
        return $$"""
        #!/usr/bin/env tsx
        import { spawnSync } from "node:child_process";

        const result = spawnSync(
          "tsx",
          ["{{ContainerToolSourceRoot}}/{{scriptFileName}}", ...process.argv.slice(2)],
          {
            stdio: "inherit",
            env: process.env,
          },
        );

        if (result.error) {
          console.error(result.error.message);
          process.exit(1);
        }

        process.exit(result.status ?? 0);
        """;
    }
}