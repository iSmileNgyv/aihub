using System.Text;
using System.Text.RegularExpressions;
using AiHub.Modules.Projects.Contracts;

namespace AiHub.Modules.Tasks.Infrastructure;

/// <summary>
/// What the agent learns about a project's environment variables: every name goes into the prompt context, and only the
/// values the owner marked <c>agent_access</c> reach the process, as job secrets (never job input, events or logs).
/// </summary>
internal sealed partial record AgentEnvironment(IReadOnlyList<string> Names, IReadOnlyDictionary<string, string> Values, string PromptNote)
{
    public static AgentEnvironment Empty { get; } = new([], new Dictionary<string, string>(), string.Empty);

    public const string SecretPrefix = "projenv_";

    [GeneratedRegex("^[A-Za-z_][A-Za-z0-9_]*$", RegexOptions.CultureInvariant)]
    private static partial Regex ValidName();

    public static async Task<AgentEnvironment> BuildAsync(IProjectEnvironment environment, string tenantId, string projectId,
        IEnumerable<string> reserved, CancellationToken ct)
    {
        var blocked = new HashSet<string>(reserved, StringComparer.Ordinal);
        var names = (await environment.NamesAsync(tenantId, projectId, ct)).Where(name => ValidName().IsMatch(name)).ToList();
        var values = (await environment.AgentValuesAsync(tenantId, projectId, ct))
            .Where(pair => ValidName().IsMatch(pair.Key) && !blocked.Contains(pair.Key) && !string.IsNullOrEmpty(pair.Value))
            .ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.Ordinal);
        if (names.Count == 0)
        {
            return new AgentEnvironment(names, values, string.Empty);
        }

        var note = new StringBuilder("\n\n---\nProject environment variables (names only; values are never shown to you):\n");
        foreach (var name in names)
        {
            note.Append("- ").Append(name).Append(values.ContainsKey(name) ? " (available in your process environment)" : " (not available to you)").Append('\n');
        }

        return new AgentEnvironment(names, values, note.ToString());
    }
}
