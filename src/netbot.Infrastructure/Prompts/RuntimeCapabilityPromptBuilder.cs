using System.Text;
using netbot.Core.Runtime;
using netbot.Core.Skills;

namespace netbot.Infrastructure.Prompts;

public static class RuntimeCapabilityPromptBuilder
{
    public static bool HasDirectRuntimeToolSupport(RuntimeCapabilityProfile capabilityProfile) => capabilityProfile.HasDirectToolSupport;

    public static string CurrentToolModeLabel(RuntimeCapabilityProfile capabilityProfile) => capabilityProfile.ToolModeLabel;

    public static void AppendPlatformCapabilitiesAndSkills(
        StringBuilder sb,
        RuntimeCapabilityProfile capabilityProfile,
        IReadOnlyList<SkillManifestEntry>? skills)
    {
        var hasDirectTools = HasDirectRuntimeToolSupport(capabilityProfile);
        var hasSubAgentSupport = capabilityProfile.SupportsSubAgents;

        sb.AppendLine("# Platform Capabilities");
        sb.AppendLine();
        sb.AppendLine("You are running inside **netbot** — a multi-channel messaging platform that routes conversations to this AI agent.");
        sb.AppendLine();
        sb.AppendLine("## Runtime Tools");

        if (hasDirectTools)
        {
            sb.AppendLine("This runtime currently exposes direct agent-invoked tools.");
            if (capabilityProfile.DirectTools.Contains("exec", StringComparer.Ordinal))
            {
                var shellTool = GetToolDisplayName(capabilityProfile, "exec");
                sb.AppendLine($"- **{shellTool}** — Run shell commands in the agent sandbox");
                sb.AppendLine($"Use **{shellTool}** when you need shell utilities, skill entrypoints, or `/agent-tools/*` workflows.");
            }

            if (capabilityProfile.DirectTools.Contains("read_file", StringComparer.Ordinal))
            {
                sb.AppendLine($"- **{GetToolDisplayName(capabilityProfile, "read_file")}** — Read files from the mounted workspace");
            }

            if (capabilityProfile.DirectTools.Contains("list_dir", StringComparer.Ordinal))
            {
                sb.AppendLine($"- **{GetToolDisplayName(capabilityProfile, "list_dir")}** — Inspect files and folders in the mounted workspace");
            }

            if (capabilityProfile.DirectTools.Contains("write_file", StringComparer.Ordinal))
            {
                var writeTool = GetToolDisplayName(capabilityProfile, "write_file");
                sb.AppendLine($"- **{writeTool}** — Create or overwrite files in the mounted workspace");
                sb.AppendLine("  Persistent group memory lives under `memory/` in the mounted group workspace, for example `memory/YYYY-MM-DD.md` or `MEMORY.md`.");
            }

            if (capabilityProfile.DirectTools.Contains("web_fetch", StringComparer.Ordinal))
            {
                sb.AppendLine($"- **{GetToolDisplayName(capabilityProfile, "web_fetch")}** — Fetch and read web pages");
            }

            if (capabilityProfile.DirectTools.Contains("mcp", StringComparer.Ordinal))
            {
                sb.AppendLine($"- **{GetToolDisplayName(capabilityProfile, "mcp")}** — Use configured MCP servers when available through the runtime");
            }

            if (capabilityProfile.DirectTools.Contains("custom-tool", StringComparer.Ordinal))
            {
                sb.AppendLine($"- **{GetToolDisplayName(capabilityProfile, "custom-tool")}** — Invoke runtime-specific custom tools when exposed by the adapter");
                if (capabilityProfile.AllowedAgentTools.Count > 0)
                {
                    sb.AppendLine("  Allowed agent tools in this turn:");
                    foreach (var toolId in capabilityProfile.AllowedAgentTools)
                    {
                        var definition = AgentToolCatalog.Find(toolId);
                        if (definition is null)
                        {
                            continue;
                        }

                        sb.AppendLine($"  - `{definition.Id}` — {definition.Description}");
                    }
                }
            }

            sb.AppendLine("Only claim tool actions that you actually performed and for which you received tool output.");
            sb.AppendLine($"If `{GetToolDisplayName(capabilityProfile, "write_file")}` is listed here, you may write memory files in the mounted group workspace and those writes persist.");
        }
        else
        {
            sb.AppendLine("This runtime currently has **no direct agent-invoked tools**.");
            sb.AppendLine("- Do **not** claim to run commands, inspect files, browse the web, query memory, or delegate to sub-agents.");
            sb.AppendLine("- Work only from the conversation text, the injected workspace files, and any skill results already included in the prompt.");
            sb.AppendLine("- If a task requires tool use, say that this runtime cannot perform it directly instead of pretending it happened.");
            sb.AppendLine("- Do not invent external explanations such as being in a Copilot CLI sandbox unless the platform explicitly told you that.");
        }

        sb.AppendLine("TOOLS.md is workspace guidance only; it does not grant runtime tool access.");
        sb.AppendLine($"The Platform Capabilities section is the source of truth for whether direct tools such as `{GetToolDisplayName(capabilityProfile, "write_file")}` are available in this turn.");
        sb.AppendLine();
        sb.AppendLine("## Channel Scope");

        if (capabilityProfile.AllowedChannels.Count > 0)
        {
            sb.AppendLine($"This agent may target these channels: {string.Join(", ", capabilityProfile.AllowedChannels)}.");
        }
        else
        {
            sb.AppendLine("This agent currently inherits the platform default channel scope.");
        }

        sb.AppendLine(capabilityProfile.AllowCrossChannelResponses
            ? "Cross-channel responses are allowed when a tool supports targeting another destination."
            : "Cross-channel responses are currently disabled unless the request stays in the current conversation.");

        sb.AppendLine();
        sb.AppendLine("## Sub-Agents");

        if (hasSubAgentSupport)
        {
            sb.AppendLine("For complex or long-running tasks, delegate work to a sub-agent:");
            sb.AppendLine("- Spawned sub-agents can report results back through the parent flow, but named agents do not auto-relay replies to this channel.");
            sb.AppendLine("- `send_to_agent` is one-way delivery unless you explicitly establish a separate return path.");
            sb.AppendLine("- Coordinate parallel workstreams by spawning multiple independent agents.");
            sb.AppendLine("- See TOOLS.md for the spawn protocol and IPC details.");
        }
        else
        {
            sb.AppendLine("Sub-agent delegation is currently unavailable because this runtime has no direct tool bridge.");
        }

        sb.AppendLine();
        sb.AppendLine("## Available Skills");
        if (skills is { Count: > 0 })
        {
            sb.AppendLine("<available_skills>");
            foreach (var skill in skills)
            {
                sb.AppendLine("  <skill>");
                sb.AppendLine($"    <name>{skill.Name}</name>");
                sb.AppendLine($"    <description>{skill.Description}</description>");
                if (skill.Runtime is not null)
                {
                    sb.AppendLine($"    <runtime>{skill.Runtime}</runtime>");
                }
                if (skill.EntryPoint is not null)
                {
                    sb.AppendLine($"    <entry_point>{skill.EntryPoint}</entry_point>");
                }
                sb.AppendLine("  </skill>");
            }
            sb.AppendLine("</available_skills>");

            if (capabilityProfile.SupportsSkills)
            {
                sb.AppendLine("To use a skill: read its SKILL.md file for instructions, then execute it via the appropriate runtime tool.");
            }
            else
            {
                sb.AppendLine("Skills may still be auto-selected by the platform before your turn, but you cannot directly invoke skill scripts from this runtime.");
            }
        }
        else
        {
            sb.AppendLine("(No skills are currently configured for this group.)");
        }

        sb.AppendLine();
    }

    private static string GetToolDisplayName(RuntimeCapabilityProfile capabilityProfile, string toolId)
    {
        if (!string.Equals(capabilityProfile.Engine, "claude-cli", StringComparison.Ordinal))
        {
            return toolId;
        }

        return toolId switch
        {
            "exec" => "Bash",
            "read_file" => "Read",
            "list_dir" => "Glob / Grep",
            "write_file" => "Edit / Write",
            "web_fetch" => "WebFetch / WebSearch",
            "mcp" => "MCP tools",
            "custom-tool" => "netbot MCP tools",
            _ => toolId,
        };
    }
}