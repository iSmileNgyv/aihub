using System.Text.RegularExpressions;

namespace AiHub.Modules.Projects.Provisioning;

/// <summary>Validation of where a project's code comes from. Credentials never belong in a URL (argv, logs, process lists).</summary>
internal static partial class SourceRules
{
    public static string? ValidateGitUrl(string? url, bool allowLocal)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            return "Repository URL is required.";
        }

        if (url.Length > 2048 || url.Any(char.IsControl) || url.Any(char.IsWhiteSpace) || url.StartsWith('-'))
        {
            return "Repository URL is not valid.";
        }

        if (CredentialsPattern().IsMatch(url) || url.Contains('?') || url.Contains('#') || url.Contains('\\')
            || (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https" && uri.UserInfo.Length > 0))
        {
            return "Do not put credentials in the URL; connect an account instead.";
        }

        if (RemotePattern().IsMatch(url))
        {
            return null;
        }

        var local = url.StartsWith('/') || url.StartsWith("file://", StringComparison.Ordinal);
        return local && allowLocal ? null : "Use an https://, ssh:// or git@host:path repository URL.";
    }

    public static string? ValidateRepoKey(string? repo) =>
        !string.IsNullOrWhiteSpace(repo) && RepoKeyPattern().IsMatch(repo) ? null : "Repository key is not valid.";

    public static bool IsSshHostKey(string value) => value.Length <= 8192 && HostKeyPattern().IsMatch(value);

    [GeneratedRegex(@"\A(?:ssh-ed25519|ssh-rsa|ecdsa-sha2-nistp(?:256|384|521)) [A-Za-z0-9+/]+=*\z")]
    private static partial Regex HostKeyPattern();

    public static string? Host(string? url)
    {
        if (url is null)
        {
            return null;
        }

        if (Uri.TryCreate(url, UriKind.Absolute, out var uri) && uri.Host.Length > 0)
        {
            return uri.Host.ToLowerInvariant();
        }

        var scp = ScpPattern().Match(url);
        return scp.Success ? scp.Groups["host"].Value.ToLowerInvariant() : null;
    }

    [GeneratedRegex(@"^(?:(?:https?|ssh|git)://(?:[^/@\s:]+@)?[^/@\s]+(?::\d+)?/\S+|git@[\w.\-]+:\S+)$", RegexOptions.IgnoreCase)]
    private static partial Regex RemotePattern();

    [GeneratedRegex(@"://[^/@\s]*:[^/@\s]*@", RegexOptions.IgnoreCase)]
    private static partial Regex CredentialsPattern();

    [GeneratedRegex(@"^[\w.\-]{1,100}(?:/[\w.\-]{1,100})?$")]
    private static partial Regex RepoKeyPattern();

    [GeneratedRegex(@"^(?:[\w.\-]+@)?(?<host>[\w.\-]+):")]
    private static partial Regex ScpPattern();
}
