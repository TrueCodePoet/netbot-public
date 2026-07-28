using System.Text;
using netbot.Core.Channels;
using netbot.Core.Runtime;
using netbot.Core.Skills;
using netbot.Core.Workspace;

namespace netbot.Infrastructure.Prompts;

public static class WorkspacePromptComposer
{
    public static string BuildWorkspacePreamble(
        WorkspaceContextResult? context,
        string groupFolder,
        string chatJid,
        RuntimeCapabilityProfile capabilityProfile,
        IReadOnlyList<SkillManifestEntry>? skills)
    {
        var sb = new StringBuilder();

        RuntimeCapabilityPromptBuilder.AppendPlatformCapabilitiesAndSkills(sb, capabilityProfile, skills);

        if (context is { IsEmpty: false })
        {
            sb.AppendLine("---");
            sb.AppendLine();
            sb.AppendLine("# Workspace Context");
            sb.AppendLine();
            sb.AppendLine("The following workspace files have been loaded:");

            if (context.HasSoulFile)
            {
                sb.AppendLine(
                    "SOUL.md is present — embody its persona and tone. " +
                    "Avoid stiff, generic replies; follow its guidance unless higher-priority instructions override it.");
            }

            sb.AppendLine();

            foreach (var file in context.Files)
            {
                sb.AppendLine($"## {file.Name}");
                sb.AppendLine();
                sb.AppendLine(file.Content);
                sb.AppendLine();
            }
        }

        sb.AppendLine("---");
        sb.AppendLine();
        sb.Append($"Runtime: channel={chatJid} group={groupFolder} platform=netbot toolSupport={RuntimeCapabilityPromptBuilder.CurrentToolModeLabel(capabilityProfile)}");

        return sb.ToString().TrimEnd();
    }
}