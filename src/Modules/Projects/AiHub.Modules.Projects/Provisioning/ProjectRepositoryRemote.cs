using System.Text;
using System.Text.Json;
using AiHub.BuildingBlocks.Identity;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Runners.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Projects.Provisioning;

internal sealed class ProjectRepositoryRemote(ProjectsDbContext db, IGitCredentialSource credentials,
    RepositoryCredentialVault vault, ICurrentUser user, StationClient station, IOptions<ProjectOptions> options) : IProjectRepositoryRemote
{
    private const int StationTailBytes = 8192;

    public async Task<RepositoryRemoteResult?> RunAsync(string tenantId, string projectId, RepositoryRemoteRequest request, CancellationToken ct)
    {
        var project = await db.Projects.AsNoTracking().SingleOrDefaultAsync(x => x.Id == projectId && x.TenantId == tenantId
            && x.ArchivedAt == null, ct);
        if (project?.SourceUrl is null)
        {
            return null;
        }

        try
        {
            var isChrono = project.SourceKind == SourceKinds.ChronoVcs;
            var actor = user.IsAuthenticated ? user.UserId : null;
            var credential = request.Operation == RepositoryRemoteOperation.Rebase ? null
                : await credentials.FindAsync(tenantId, actor, project.ConnectionId, project.SourceKind, project.SourceUrl, ct);
            if (!isChrono && credential is null && project.ConnectionId is not null && request.Operation != RepositoryRemoteOperation.Rebase)
            {
                credential = await credentials.FindAsync(tenantId, actor, null, project.SourceKind, project.SourceUrl, ct);
            }

            if (project.ConnectionId is not null && credential is null && request.Operation != RepositoryRemoteOperation.Rebase)
            {
                return new RepositoryRemoteResult(RepositoryAccessProblems.Required);
            }

            if (!isChrono && credential is null && request.Operation != RepositoryRemoteOperation.Rebase)
            {
                return null;
            }

            var job = new RepositoryCommand();
            string command;
            if (isChrono)
            {
                var server = credential?.Target ?? RepositoryTargets.Chrono(options.Value.ChronoServerUrl, options.Value.AllowLocalSources);
                if (server is null)
                {
                    return new RepositoryRemoteResult(RepositoryAccessProblems.Required);
                }

                if (request.Operation is RepositoryRemoteOperation.ListReleases or RepositoryRemoteOperation.CreateRelease)
                {
                    if (credential is null)
                    {
                        return new RepositoryRemoteResult(RepositoryAccessProblems.Required);
                    }

                    var create = request.Operation == RepositoryRemoteOperation.CreateRelease;
                    job.ChronoHttp(credential, vault.Unprotect(credential), "/api/repositories/" + Uri.EscapeDataString(project.SourceUrl) + "/releases");
                    if (create)
                    {
                        job.Env["AIHUB_RELEASE_PAYLOAD"] = JsonSerializer.Serialize(new { version = request.Version, message = request.Message });
                    }
                    command = create ? RepositoryCommand.ChronoReleaseCreate : RepositoryCommand.ChronoReleaseList;
                }
                else
                {
                    job.Env["AIHUB_CHRONO_URL"] = server;
                    job.Env["AIHUB_REPO_KEY"] = project.SourceUrl;
                    if (credential is not null)
                    {
                        job.Chrono(vault.Unprotect(credential));
                    }
                    command = ChronoCommand(request.Operation);
                }
            }
            else
            {
                var target = RepositoryTargets.Git(project.SourceUrl, options.Value.AllowLocalSources);
                job.Git(target, credential, credential is null ? null : vault.Unprotect(credential));
                job.Env["AIHUB_REPO_URL"] = target ?? project.SourceUrl;
                job.Env["AIHUB_BRANCH"] = request.Branch ?? "";
                command = GitCommand(request.Operation);
            }

            var seconds = options.Value.ToolTimeoutSeconds;
            var (completed, output) = await station.RunAsync(tenantId, project.RunnerId, "exec.run",
                job.Input(projectId, false, command, seconds), secrets: job.Secrets, ct: ct);
            if (RepositoryCommand.Failure(output) is { } failure)
            {
                return new RepositoryRemoteResult(failure);
            }

            return request.Operation == RepositoryRemoteOperation.ListReleases
                ? new RepositoryRemoteResult(Releases: await ReleaseVersionsAsync(completed, output, ct)) : new RepositoryRemoteResult();
        }
        catch (StationException exception)
        {
            return new RepositoryRemoteResult(exception.Code);
        }
        catch (JsonException)
        {
            return new RepositoryRemoteResult("repository_command_failed");
        }
    }

    private static string GitCommand(RepositoryRemoteOperation operation) => operation switch
    {
        RepositoryRemoteOperation.Fetch => """git fetch --prune -- "$AIHUB_REPO_URL" '+refs/heads/*:refs/remotes/origin/*' >/dev/null""",
        RepositoryRemoteOperation.Push => """
            (
              git check-ref-format "refs/heads/$AIHUB_BRANCH" || exit 1
              git push -- "$AIHUB_REPO_URL" "refs/heads/$AIHUB_BRANCH:refs/heads/$AIHUB_BRANCH" >/dev/null || exit 1
              git update-ref "refs/remotes/origin/$AIHUB_BRANCH" "refs/heads/$AIHUB_BRANCH" >/dev/null || exit 1
              if ! git rev-parse --symbolic-full-name "$AIHUB_BRANCH@{upstream}" >/dev/null 2>&1; then
                git branch --set-upstream-to="origin/$AIHUB_BRANCH" -- "$AIHUB_BRANCH" >/dev/null
              fi
            )
            """,
        RepositoryRemoteOperation.Rebase => """
            (
              GIT_SEQUENCE_EDITOR=true GIT_COMMITTER_NAME='AI Hub' GIT_COMMITTER_EMAIL=aihub@localhost \
                git rebase "refs/remotes/origin/$AIHUB_BRANCH" >/dev/null
            )
            """,
        _ => throw new ArgumentOutOfRangeException(nameof(operation)),
    };

    private static string ChronoCommand(RepositoryRemoteOperation operation)
    {
        // Reapply the project's trusted remote identity before the CLI reads it. No credential goes into remote.json.
        var action = operation switch
        {
            RepositoryRemoteOperation.Fetch => "fetch",
            RepositoryRemoteOperation.Pull => "pull",
            RepositoryRemoteOperation.Push => "push",
            _ => throw new ArgumentOutOfRangeException(nameof(operation)),
        };
        return """(env -u CHRONOVCS_TOKEN -u CHRONOVCS_EMAIL chrono remote-config --url "$AIHUB_CHRONO_URL" --repo "$AIHUB_REPO_KEY" >/dev/null && chrono """
            + action + " >/dev/null)";
    }

    private async Task<List<string>> ReleaseVersionsAsync(RunnerJob job, JsonElement output, CancellationToken ct)
    {
        var body = output.GetProperty("stdout_tail").GetString() ?? "";
        if (Encoding.UTF8.GetByteCount(body) >= StationTailBytes)
        {
            // The station returns the tail in the result and streams the full response in stdout events.
            var events = await station.EventsAsync(job.TenantId, job.Id, ct);
            var fullResponse = new StringBuilder();
            foreach (var entry in events.Where(entry => entry.Attempt == job.Attempt))
            {
                var evt = entry.Payload.TryGetProperty("event", out var nested) ? nested : entry.Payload;
                if (evt.TryGetProperty("stream", out var stream) && stream.GetString() == "stdout"
                    && evt.TryGetProperty("text", out var text))
                {
                    fullResponse.Append(text.GetString());
                }
            }
            body = fullResponse.ToString();
        }

        using var json = JsonDocument.Parse(body);
        if (json.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new JsonException("The ChronoVCS release list was not an array.");
        }

        var versions = new List<string>();
        foreach (var item in json.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object || !item.TryGetProperty("version", out var version) ||
                version.ValueKind != JsonValueKind.String || version.GetString() is not { Length: > 0 } name)
            {
                throw new JsonException("A ChronoVCS release had no version.");
            }
            versions.Add(name);
        }
        return versions;
    }
}
