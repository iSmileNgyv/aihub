using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AiHub.BuildingBlocks.Errors;
using AiHub.Modules.Projects.Persistence;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Projects.Provisioning;

internal static class RepositoryCredentialKinds
{
    public const string GitHub = "github";
    public const string GitLab = "gitlab";
    public const string Bitbucket = "bitbucket";
    public const string Https = "https";
    public const string Ssh = "ssh";
    public const string ChronoVcs = "chronovcs";
}

internal sealed class RepositoryCredentialRow
{
    public const string IdPrefix = "vcsconn";

    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public string? UserId { get; init; }
    public required string Kind { get; init; }
    public required string Target { get; init; }
    public string? PublicKey { get; init; }
    public required string ProtectedSecret { get; set; }
    public required DateTimeOffset CreatedAt { get; init; }
}

internal sealed class RepositorySecret(string? username, string value, string? sshHostKey = null)
{
    public string? Username { get; } = username;
    public string Value { get; } = value;
    public string? SshHostKey { get; } = sshHostKey;
}

internal sealed class RepositoryCredentialVault(IDataProtectionProvider protection)
{
    public string Protect(RepositoryCredentialRow row, RepositorySecret secret) =>
        Protector(row).Protect(JsonSerializer.Serialize(secret));

    public RepositorySecret Unprotect(RepositoryCredentialRow row)
    {
        try
        {
            return JsonSerializer.Deserialize<RepositorySecret>(Protector(row).Unprotect(row.ProtectedSecret))
                ?? throw new CryptographicException();
        }
        catch (Exception exception) when (exception is CryptographicException or JsonException)
        {
            throw new StationException(RepositoryAccessProblems.Required, "Repository access could not be decrypted.");
        }
    }

    private IDataProtector Protector(RepositoryCredentialRow row) => protection.CreateProtector(
        "AiHub.Projects.RepositoryCredential.v1", row.TenantId, row.UserId ?? "", row.Id, row.Kind, row.Target);
}

internal interface IGitCredentialSource
{
    Task<RepositoryCredentialRow?> FindAsync(string tenantId, string? userId, string? connectionId, string sourceKind,
        string repository, CancellationToken ct);
}

internal sealed class GitCredentialSource(ProjectsDbContext db, IOptions<ProjectOptions> options) : IGitCredentialSource
{
    public async Task<RepositoryCredentialRow?> FindAsync(string tenantId, string? userId, string? connectionId, string sourceKind,
        string repository, CancellationToken ct)
    {
        var chrono = sourceKind == SourceKinds.ChronoVcs;
        var target = chrono ? RepositoryTargets.Chrono(options.Value.ChronoServerUrl, options.Value.AllowLocalSources)
            : RepositoryTargets.Git(repository, options.Value.AllowLocalSources);
        var candidates = db.RepositoryCredentials.AsNoTracking().Where(x => x.TenantId == tenantId
            && (x.UserId == null || x.UserId == userId) && (x.Kind == RepositoryCredentialKinds.ChronoVcs) == chrono);
        if (connectionId is not null)
        {
            var selected = await candidates.SingleOrDefaultAsync(x => x.Id == connectionId, ct);
            return selected is not null && (chrono || selected.Target == target) ? selected : null;
        }

        if (target is null)
        {
            return null;
        }

        return await candidates.Where(x => x.Target == target).OrderByDescending(x => x.UserId != null)
            .ThenByDescending(x => x.CreatedAt).ThenBy(x => x.Id).FirstOrDefaultAsync(ct);
    }
}

internal static class RepositoryTargets
{
    public static string? Git(string? value, bool allowLocal)
    {
        if (value is null || SourceRules.ValidateGitUrl(value, false) is not null)
        {
            return null;
        }

        var url = value;
        if (url.StartsWith("git@", StringComparison.Ordinal))
        {
            var separator = url.IndexOf(':', StringComparison.Ordinal);
            url = "ssh://" + url[..separator] + "/" + url[(separator + 1)..];
        }
        return Normalize(url, allowLocal, ssh: true);
    }

    public static string? Chrono(string? url, bool allowLocal) => Normalize(url, allowLocal, ssh: false)?.TrimEnd('/');

    public static string Basic(string username, string secret) =>
        "Basic " + Convert.ToBase64String(Encoding.UTF8.GetBytes(username + ":" + secret));

    private static string? Normalize(string? value, bool allowLocal, bool ssh)
    {
        if (string.IsNullOrEmpty(value) || value.Length > 2048 || value.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))
            || value.Contains('\\') || !Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Host.Length == 0
            || uri.Query.Length != 0 || uri.Fragment.Length != 0)
        {
            return null;
        }

        var isSsh = ssh && uri.Scheme == "ssh";
        if (!(isSsh || uri.Scheme == "https" || (allowLocal && uri.Scheme == "http" && uri.IsLoopback))
            || (uri.UserInfo.Length > 0 && (!isSsh || uri.UserInfo.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('-' or '_' or '.')))))
        {
            return null;
        }

        if (isSsh && uri.IdnHost.Any(c => !char.IsAsciiLetterOrDigit(c) && c is not ('.' or '-' or ':')))
        {
            return null;
        }

        return uri.GetComponents(UriComponents.SchemeAndServer | UriComponents.UserInfo | UriComponents.Path,
            UriFormat.UriEscaped);
    }
}

internal static class RepositoryAccessProblems
{
    public const string Required = "repository_access_required";
    public const string Forbidden = "repository_access_forbidden";
    public const string Settings = "/settings/repositories";

    public static ProblemException FromStation(string code) => code switch
    {
        Required => Access(),
        Forbidden => Access(403),
        _ => new ProblemException(502, code, "The repository command failed"),
    };

    public static ProblemException Access(int status = 401) => new(status, Required,
        "Repository access is required", actions: [new ProblemAction("Add repository access", "GET", Settings)]);
}
