using System.Diagnostics;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Projects.Provisioning;
using AiHub.Modules.Runners.Contracts;
using AiHub.Modules.Tenancy.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Projects.Features.RepositoryAccess;

internal sealed class RepositoryAccessEndpoints : IEndpoint
{
    private const string Collection = "/repository-access";
    private const string Item = Collection + "/{id}";

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(Collection, (RepositoryAccessService service, string? repository, CancellationToken ct) =>
                service.ListAsync(repository, ct))
            .RequireAuthenticatedOnly().WithName("listRepositoryAccess").WithTags(ProjectsModule.Tag);
        routes.MapPost(Collection, async (RepositoryCredentialInput input, RepositoryAccessService service, CancellationToken ct) =>
                TypedResults.Ok(await service.AddAsync(input, ct)))
            .RequireAuthenticatedOnly().WithoutIdempotency().WithName("addRepositoryAccess").WithTags(ProjectsModule.Tag);
        routes.MapDelete(Item, async (string id, RepositoryAccessService service, CancellationToken ct) =>
            {
                await service.DeleteAsync(id, ct);
                return TypedResults.NoContent();
            })
            .RequireAuthenticatedOnly().WithName("deleteRepositoryAccess").WithTags(ProjectsModule.Tag);
        routes.MapPost(Item + "/test", async (string id, RepositoryAccessTest input, RepositoryAccessService service, CancellationToken ct) =>
            {
                await service.TestAsync(id, input.RunnerId, ct);
                return TypedResults.NoContent();
            })
            .RequireAuthenticatedOnly().WithoutIdempotency().WithName("testRepositoryAccess").WithTags(ProjectsModule.Tag);
        routes.MapPost(ProjectRoutes.Item + "/repository-access/retry", async ([FromRoute(Name = ProjectRoutes.Id)] string id,
                RepositoryAccessRetry input, RepositoryAccessService service, CancellationToken ct) =>
            {
                await service.RetryAsync(id, input.ConnectionId, ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(ProjectPermissions.Update, ProjectRoutes.ResourceAsync).WithoutIdempotency()
            .WithName("retryRepositoryAccess").WithTags(ProjectsModule.Tag);
    }
}

internal sealed class RepositoryCredentialInput
{
    public string? Kind { get; init; }
    public string? Target { get; init; }
    public string? Username { get; init; }
    public string? Secret { get; init; }
    public string? SshHostKey { get; init; }
    public bool Shared { get; init; }
}

internal sealed record RepositoryAccessTest(string? RunnerId);
internal sealed record RepositoryAccessRetry(string? ConnectionId);

internal sealed record RepositoryCredentialView(string Id, string Kind, string Target, bool Shared, string? PublicKey, DateTimeOffset CreatedAt)
{
    public static RepositoryCredentialView From(RepositoryCredentialRow row) =>
        new(row.Id, row.Kind, row.Target, row.UserId is null, row.PublicKey, row.CreatedAt);
}

internal sealed class RepositoryAccessService(ProjectsDbContext db, ProjectScope scope, IAuthorizer authorizer,
    RepositoryCredentialVault vault, IGitCredentialSource credentials, IPrefixedIdGenerator ids, TimeProvider clock,
    IOptions<ProjectOptions> options, IRunnerDirectory runners, StationClient station)
{
    public async Task<IReadOnlyList<RepositoryCredentialView>> ListAsync(string? repository, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        var query = Visible(caller).AsNoTracking();
        if (repository is not null)
        {
            var target = RepositoryTargets.Git(repository, options.Value.AllowLocalSources);
            query = query.Where(x => x.Target == target && x.Kind != RepositoryCredentialKinds.ChronoVcs);
        }
        return (await query.OrderByDescending(x => x.UserId != null).ThenByDescending(x => x.CreatedAt)
            .ThenBy(x => x.Id).ToListAsync(ct)).Select(RepositoryCredentialView.From).ToList();
    }

    public async Task<RepositoryCredentialView> AddAsync(RepositoryCredentialInput input, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        if (input.Shared)
        {
            await RequireSharedManagementAsync(caller, ct);
        }

        var allowLocal = options.Value.AllowLocalSources;
        var kind = input.Kind;
        var target = kind == RepositoryCredentialKinds.ChronoVcs
            ? RepositoryTargets.Chrono(input.Target, allowLocal)
            : RepositoryTargets.Git(input.Target, allowLocal);
        if (target is null)
        {
            throw Invalid("target", "Enter a valid repository or ChronoVCS server URL.");
        }

        string? username = input.Username?.Trim();
        string? publicKey = null;
        var secret = input.Secret;
        var sshHostKey = input.SshHostKey?.Trim();
        if (sshHostKey is not null && (kind != RepositoryCredentialKinds.Ssh || !SourceRules.IsSshHostKey(sshHostKey)))
        {
            throw Invalid("ssh_host_key", "Enter an OpenSSH public host key without its hostname or comment.");
        }

        if (kind == RepositoryCredentialKinds.Ssh && target.StartsWith("ssh://", StringComparison.Ordinal))
        {
            (publicKey, secret) = await GenerateKeyAsync(ct);
        }
        else if (kind == RepositoryCredentialKinds.ChronoVcs)
        {
            if (!System.Net.Mail.MailAddress.TryCreate(username, out var email) || email.Address != username)
            {
                throw Invalid("username", "Enter a valid account email.");
            }
        }
        else if (target.StartsWith("https://", StringComparison.Ordinal) || target.StartsWith("http://", StringComparison.Ordinal))
        {
            var host = new Uri(target).IdnHost;
            username = kind switch
            {
                RepositoryCredentialKinds.GitHub when host == "github.com" => "x-access-token",
                RepositoryCredentialKinds.GitLab when host == "gitlab.com" || host != "github.com" && host != "bitbucket.org" => "oauth2",
                RepositoryCredentialKinds.Bitbucket when host == "bitbucket.org" => string.IsNullOrEmpty(username) ? "x-bitbucket-api-token-auth" : username,
                RepositoryCredentialKinds.Https => username,
                _ => throw Invalid("kind", "Choose a credential type that matches the repository."),
            };
        }
        else
        {
            throw Invalid("kind", "Choose a credential type that matches the repository.");
        }

        if (kind != RepositoryCredentialKinds.Ssh &&
            (string.IsNullOrWhiteSpace(username) || username.Length > 254 || username.Any(c => char.IsControl(c) || c == ':')
                || string.IsNullOrWhiteSpace(secret) || secret.Length > 8192 || secret.Any(char.IsControl)))
        {
            throw Invalid("secret", "Enter a valid username and token.");
        }

        var row = new RepositoryCredentialRow
        {
            Id = ids.Create(RepositoryCredentialRow.IdPrefix), TenantId = caller.TenantId, UserId = input.Shared ? null : caller.Id,
            Kind = kind!, Target = target, PublicKey = publicKey, ProtectedSecret = "", CreatedAt = clock.GetUtcNow(),
        };
        row.ProtectedSecret = vault.Protect(row, new RepositorySecret(username, secret!, sshHostKey));
        db.RepositoryCredentials.Add(row);
        await db.SaveChangesAsync(ct);
        return RepositoryCredentialView.From(row);
    }

    public async Task DeleteAsync(string id, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        var row = await GetAsync(caller, id, ct);
        if (row.UserId is null)
        {
            await RequireSharedManagementAsync(caller, ct);
        }

        db.RepositoryCredentials.Remove(row);
        await db.SaveChangesAsync(ct);
    }

    public async Task TestAsync(string id, string? runnerId, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        var row = await GetAsync(caller, id, ct);
        var runner = (await runners.ListAsync(caller.TenantId, ct))
            .Where(x => x.Kind == "station" && x.Online && (runnerId == null || x.Id == runnerId))
            .OrderBy(x => x.Id, StringComparer.Ordinal).FirstOrDefault()
            ?? throw Problems.Conflict("runner_offline", "An online station is required to test access.");
        var job = new RepositoryCommand();
        string command;
        try
        {
            var secret = vault.Unprotect(row);
            if (row.Kind == RepositoryCredentialKinds.ChronoVcs)
            {
                job.ChronoHttp(row, secret, "/api/auth/self");
                command = RepositoryCommand.ChronoHttpTest;
            }
            else
            {
                job.Git(row.Target, row, secret);
                job.Env["AIHUB_REPO_URL"] = row.Target;
                command = """git ls-remote -- "$AIHUB_REPO_URL" >/dev/null""";
            }
            var seconds = options.Value.ToolTimeoutSeconds;
            var (_, output) = await station.RunAsync(caller.TenantId, runner.Id, "exec.run",
                job.Input(ids.Create("vcstest"), true, command, seconds, removeWorktree: true), secrets: job.Secrets, ct: ct);
            if (RepositoryCommand.Failure(output) is { } failure)
            {
                throw new StationException(failure, "The station could not verify repository access.");
            }
        }
        catch (StationException exception)
        {
            throw RepositoryAccessProblems.FromStation(exception.Code);
        }
    }

    public async Task RetryAsync(string projectId, string? connectionId, CancellationToken ct)
    {
        var caller = await scope.CallerAsync(ct);
        var project = await scope.GetAsync(caller, projectId, ct);
        if (connectionId is null || project.SourceUrl is null ||
            await credentials.FindAsync(caller.TenantId, caller.Id, connectionId, project.SourceKind, project.SourceUrl, ct) is null)
        {
            throw RepositoryAccessProblems.Access(403);
        }

        var updated = await db.Projects.Where(x => x.Id == projectId && x.TenantId == caller.TenantId && x.ArchivedAt == null
                && x.Work == null && x.Status == ProjectStatuses.Failed
                && (x.ProvisionErrorCode == RepositoryAccessProblems.Required || x.ProvisionErrorCode == RepositoryAccessProblems.Forbidden))
            .ExecuteUpdateAsync(set => set.SetProperty(x => x.ConnectionId, connectionId).SetProperty(x => x.ProvisionedBy, caller.Id)
                .SetProperty(x => x.Work, ProjectWork.Provision).SetProperty(x => x.Status, ProjectStatuses.Cloning)
                .SetProperty(x => x.ProvisionErrorCode, (string?)null).SetProperty(x => x.Attempts, 0), ct);
        if (updated == 0)
        {
            throw Problems.Conflict("provision_not_retryable", "The project is no longer waiting for repository access.");
        }
    }

    private IQueryable<RepositoryCredentialRow> Visible(Subject caller) =>
        db.RepositoryCredentials.Where(x => x.TenantId == caller.TenantId && (x.UserId == null || x.UserId == caller.Id));

    private async Task<RepositoryCredentialRow> GetAsync(Subject caller, string id, CancellationToken ct) =>
        await Visible(caller).SingleOrDefaultAsync(x => x.Id == id, ct) ?? throw Problems.NotFound("Repository access not found");

    private async Task RequireSharedManagementAsync(Subject caller, CancellationToken ct)
    {
        if (!await authorizer.CanAsync(caller, TenancyPermissions.Members.ManageRoles, null, ct))
        {
            throw Problems.Forbidden("Managing shared repository access requires tenant administration.");
        }
    }

    private static ProblemException Invalid(string field, string message) =>
        Problems.Validation(new Dictionary<string, string[]> { [field] = [message] });

    private static async Task<(string PublicKey, string PrivateKey)> GenerateKeyAsync(CancellationToken ct)
    {
        var directory = Directory.CreateTempSubdirectory("aihub-vcs-");
        try
        {
            var key = Path.Combine(directory.FullName, "deploy");
            using var process = Process.Start(new ProcessStartInfo("ssh-keygen")
            {
                ArgumentList = { "-q", "-t", "ed25519", "-N", "", "-C", "aihub-deploy", "-f", key },
                RedirectStandardOutput = true,
                RedirectStandardError = true,
            }) ?? throw new InvalidOperationException("Could not start ssh-keygen.");
            using var cancellation = ct.Register(() =>
            {
                try { process.Kill(); }
                catch (InvalidOperationException) { }
            });
            await process.WaitForExitAsync(CancellationToken.None);
            ct.ThrowIfCancellationRequested();
            if (process.ExitCode != 0)
            {
                throw new InvalidOperationException("ssh-keygen failed.");
            }
            return ((await File.ReadAllTextAsync(key + ".pub", ct)).Trim(), await File.ReadAllTextAsync(key, ct));
        }
        catch (Exception exception) when (exception is IOException or System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            throw new ProblemException(503, "ssh_key_generation_failed", "The deploy key could not be generated.");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }
}
