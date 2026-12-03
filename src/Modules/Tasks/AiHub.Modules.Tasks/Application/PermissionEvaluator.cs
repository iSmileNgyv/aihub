using System.Text.RegularExpressions;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Runners.Contracts;

namespace AiHub.Modules.Tasks.Application;

internal enum PermissionVerdict
{
    Allow, Ask, Deny,
}

/// <param name="Tool">Platform tool name shown in the timeline and the approval (<c>exec.run</c>, <c>fs.edit</c>…).</param>
/// <param name="SuggestedPattern">Command rule offered for "always allow"; null when no rule may be created.</param>
internal sealed record PermissionCheck(PermissionVerdict Verdict, string Category, string Tool, string? Command,
    string? Path, string Reason, string? SuggestedPattern);

/// <summary>
/// Applies the agent permission policy to one tool use of a CLI agent: command rules first (first match wins, per command
/// segment), then the category default. A compound command is only as permissive as its strictest segment.
/// </summary>
internal static partial class PermissionEvaluator
{
    private const string Deny = "never";
    internal const string CodexCommand = "CodexCommand";

    public static PermissionCheck Evaluate(AgentPermissionPolicy policy, string tool, System.Text.Json.JsonElement input, string? agentWritePolicy)
    {
        var (platformTool, category) = Classify(tool);
        var path = Text(input, "file_path") ?? Text(input, "notebook_path");
        var command = tool is "Bash" or CodexCommand or "RemoteExec" or VpsTools.Exec ? Text(input, "command") : null;
        if (command is not null)
        {
            var result = EvaluateCommand(policy, command, agentWritePolicy, tool == CodexCommand);
            return tool switch
            {
                "RemoteExec" => result with { Tool = "remote_exec", SuggestedPattern = null },
                VpsTools.Exec => result with { Tool = VpsTools.Exec, SuggestedPattern = null },
                _ => result,
            };
        }

        if (tool is CodexCommand or "RemoteExec" or VpsTools.Exec)
        {
            return Build(Deny, "run_commands", platformTool, null, null, null, agentWritePolicy, true);
        }

        var action = ActionOf(policy, category);
        return Build(action, category, platformTool, null, path, null, agentWritePolicy, category == "edit_files");
    }

    private static PermissionCheck EvaluateCommand(AgentPermissionPolicy policy, string command, string? agentWritePolicy, bool structured)
    {
        var segments = structured ? [command] : Split(command);
        var worst = PermissionActions.Allow;
        var category = "run_commands";
        foreach (var segment in segments)
        {
            var segmentCategory = CommandCategory(segment);
            var rule = policy.Rules.FirstOrDefault(rule => structured && rule.Source == PermissionActions.ApprovalSource
                ? rule.Pattern == segment : Matches(rule.Pattern, segment));
            var action = rule?.Action ?? ActionOf(policy, segmentCategory);
            if (structured && rule is { Action: PermissionActions.Ask } && policy.Rules.Any(saved =>
                saved is { Source: PermissionActions.ApprovalSource, Action: PermissionActions.Allow }
                && saved.Pattern == segment && saved.CreatedAt > rule.CreatedAt))
            {
                action = PermissionActions.Allow;
            }
            if (Rank(action) >= Rank(worst))
            {
                worst = action;
                category = segmentCategory;
            }
        }

        var suggested = segments.Count == 1 && worst == PermissionActions.Ask && category is not ("delete_outside_branch" or "deploy_production")
            && (!structured || segments[0].Length <= 500 && !segments[0].Contains('*'))
            ? segments[0]
            : null;
        return Build(worst, category, "exec.run", command, null, suggested, agentWritePolicy, true);
    }

    private static PermissionCheck Build(string action, string category, string tool, string? command, string? path,
        string? suggested, string? agentWritePolicy, bool writes)
    {
        if (action == Deny || (writes && agentWritePolicy == "deny"))
        {
            return new PermissionCheck(PermissionVerdict.Deny, category, tool, command, path,
                $"Blocked by the agent permission rules ({category}).", null);
        }

        return action == PermissionActions.Allow
            ? new PermissionCheck(PermissionVerdict.Allow, category, tool, command, path, "Allowed by the agent permission rules.", null)
            : new PermissionCheck(PermissionVerdict.Ask, category, tool, command, path, "Waiting for approval.", suggested);
    }

    private static (string Tool, string Category) Classify(string tool) => tool switch
    {
        VpsTools.Exec => (VpsTools.Exec, "run_commands"),
        VpsTools.Read => (VpsTools.Read, "read_files"),
        VpsTools.Write => (VpsTools.Write, "edit_files"),
        "RemoteExec" => ("remote_exec", "run_commands"),
        "RemoteRead" => ("remote_read", "read_files"),
        "Bash" or CodexCommand => ("exec.run", "run_commands"),
        "Edit" or "MultiEdit" or "NotebookEdit" => ("fs.edit", "edit_files"),
        "Write" => ("fs.write", "edit_files"),
        "Read" or "Glob" or "Grep" or "LS" => ("fs.read", "read_files"),
        "WebFetch" or "WebSearch" => ("web.fetch", "network"),
        _ => (tool, "run_commands"),
    };

    private static string CommandCategory(string command)
    {
        var text = command.Trim();
        if (DeleteOutside().IsMatch(text))
        {
            return "delete_outside_branch";
        }

        if (Deploy().IsMatch(text))
        {
            return text.Contains("prod", StringComparison.OrdinalIgnoreCase) ? "deploy_production" : "deploy_staging";
        }

        return text switch
        {
            _ when Install().IsMatch(text) => "install_packages",
            _ when Regex.IsMatch(text, @"^git\s+commit\b") => "commit",
            _ when Regex.IsMatch(text, @"^git\s+(push|merge)\b") => "push_or_merge_main",
            _ when Regex.IsMatch(text, @"^docker\s+(compose\s+down|rm|rmi|volume\s+rm|system\s+prune|image\s+prune)\b") => "docker_remove",
            _ when Regex.IsMatch(text, @"^docker\b") => "docker_start_stop",
            _ when Regex.IsMatch(text, @"^(curl|wget|ssh|scp|nc|ftp)\b") => "network",
            _ => "run_commands",
        };
    }

    private static List<string> Split(string command) =>
        SegmentSplit().Split(command).Select(part => part.Trim()).Where(part => part.Length > 0).ToList();

    /// <summary>Glob match of a rule pattern (<c>*</c> = anything) against a whole command segment.</summary>
    internal static bool Matches(string pattern, string command) =>
        Regex.IsMatch(command, "^" + Regex.Escape(pattern.Trim()).Replace("\\*", ".*", StringComparison.Ordinal) + "$", RegexOptions.Singleline);

    private static string ActionOf(AgentPermissionPolicy policy, string category) =>
        policy.Categories.TryGetValue(category, out var action) ? action : PermissionActions.Ask;

    private static int Rank(string action) => action switch { PermissionActions.Allow => 0, PermissionActions.Ask => 1, _ => 2 };

    private static string? Text(System.Text.Json.JsonElement input, string name) =>
        input.ValueKind == System.Text.Json.JsonValueKind.Object && input.TryGetProperty(name, out var value)
        && value.ValueKind == System.Text.Json.JsonValueKind.String ? value.GetString() : null;

    [GeneratedRegex(@"&&|\|\||;|\||\n")]
    private static partial Regex SegmentSplit();

    [GeneratedRegex(@"^(sudo\s+)?(npm|pnpm|yarn|bun)\s+(i|install|add|ci)\b|^(pip3?|uv\s+pip)\s+install\b|^composer\s+(install|require)\b|^cargo\s+(add|install)\b|^go\s+(get|install)\b|^dotnet\s+add\b|^(apt|apt-get|brew)\s+install\b")]
    private static partial Regex Install();

    [GeneratedRegex(@"^rm\s+(-\w+\s+)*(/|~|\.\.|\$HOME)")]
    private static partial Regex DeleteOutside();

    [GeneratedRegex(@"\bdeploy\b")]
    private static partial Regex Deploy();
}
