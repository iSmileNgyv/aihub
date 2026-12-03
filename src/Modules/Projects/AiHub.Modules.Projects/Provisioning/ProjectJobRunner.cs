using System.Text.Json;
using AiHub.Modules.Projects.Detection;
using AiHub.Modules.Projects.Persistence;
using AiHub.Modules.Runners.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace AiHub.Modules.Projects.Provisioning;

/// <summary>Clones a project on its station and scans it. The station only reads files; every decision is made here.</summary>
internal sealed class ProjectJobRunner(
    ProjectsDbContext db, StationClient station, IGitCredentialSource credentials, RepositoryCredentialVault vault, IOptions<ProjectOptions> options,
    TimeProvider clock, IServiceScopeFactory scopes, ILogger<ProjectJobRunner> logger)
{
    private const string UrlVariable = "AIHUB_REPO_URL";
    private const string KeyVariable = "AIHUB_REPO_KEY";
    private const string ChronoUrlVariable = "AIHUB_CHRONO_URL";
    private const int TreeDepth = 4;
    private const int ReadLimitBytes = DetectionEngine.MaxFileBytes;
    private const int ReadParallelism = 8;

    public async Task RunAsync(ProjectRow project, CancellationToken ct)
    {
        try
        {
            if (project.Work == ProjectWork.Provision)
            {
                await CloneAsync(project, ct);
            }

            await DetectAsync(project, ct);
            project.Status = ProjectStatuses.Ready;
            project.StatusMessage = null;
            project.ProvisionErrorCode = null;
        }
        catch (Exception exception) when (exception is StationException or JsonException or InvalidOperationException)
        {
            if (exception is StationException stationFailure &&
                stationFailure.Code is RepositoryAccessProblems.Required or "repository_access_forbidden")
            {
                project.ProvisionErrorCode = stationFailure.Code;
            }
            ProjectLog.ProjectFailed(logger, project.Id, exception.Message);
            project.Status = ProjectStatuses.Failed;
            project.StatusMessage = Truncate(exception.Message, 500);
            await MarkDetectionFailedAsync(project, exception.Message, ct);
        }

        project.Work = null;
        project.LeaseUntil = null;
        await db.SaveChangesAsync(ct);
    }

    private async Task CloneAsync(ProjectRow project, CancellationToken ct)
    {
        project.Status = ProjectStatuses.Cloning;
        await db.SaveChangesAsync(ct);

        var job = new RepositoryCommand();
        var credential = project.SourceUrl is null ? null : await credentials.FindAsync(
            project.TenantId, project.ProvisionedBy, project.ConnectionId, project.SourceKind, project.SourceUrl, ct);
        if (project.ConnectionId is not null && credential is null)
        {
            throw new StationException(RepositoryAccessProblems.Required, "The selected repository credential is unavailable.");
        }

        string command;
        switch (project.SourceKind)
        {
            case SourceKinds.Git:
                var target = RepositoryTargets.Git(project.SourceUrl, options.Value.AllowLocalSources);
                job.Git(target, credential, credential is null ? null : vault.Unprotect(credential));
                if (credential is not null)
                {
                    project.ConnectionId = credential.Id;
                }
                job.Env[UrlVariable] = target ?? project.SourceUrl!;
                command = RepositoryCommand.GitClone;
                break;
            case SourceKinds.ChronoVcs:
                var server = credential?.Target ?? RepositoryTargets.Chrono(options.Value.ChronoServerUrl, options.Value.AllowLocalSources)
                    ?? throw new StationException(RepositoryAccessProblems.Required, "Connect a ChronoVCS account.");
                job.Env[ChronoUrlVariable] = server;
                job.Env[KeyVariable] = project.SourceUrl!;
                if (credential is not null)
                {
                    job.Chrono(vault.Unprotect(credential));
                    project.ConnectionId = credential.Id;
                }
                command = """(chrono clone "$AIHUB_CHRONO_URL" "$AIHUB_REPO_KEY" . >/dev/null)""";
                break;
            default:
                command = project.Engine == VcsEngines.ChronoVcs ? "chrono init >/dev/null" : "(git init -b main . >/dev/null && git symbolic-ref --short HEAD)";
                break;
        }

        var seconds = options.Value.CloneTimeoutSeconds;
        var timeout = TimeSpan.FromSeconds(seconds);
        var (_, output) = await station.RunAsync(project.TenantId, project.RunnerId, "exec.run",
            job.Input(project.Id, true, command, seconds), timeout, job.Secrets, async jobId =>
            {
                project.CloneJobId = jobId;
                await db.SaveChangesAsync(ct);
            }, ct: ct);

        if (RepositoryCommand.Failure(output) is { } failure)
        {
            throw new StationException(failure, failure is RepositoryAccessProblems.Required or "repository_access_forbidden"
                ? "The repository rejected access." : "Clone failed on the station.");
        }

        if (output.TryGetProperty("stdout_tail", out var stdout) && LastLine(stdout.GetString()) is { Length: > 0 and < 100 } branch)
        {
            project.DefaultBranch = branch;
        }

        project.Status = ProjectStatuses.Detecting;
        await db.SaveChangesAsync(ct);
    }

    private async Task DetectAsync(ProjectRow project, CancellationToken ct)
    {
        project.Status = ProjectStatuses.Detecting;
        project.ProfileStatus = ProfileStatuses.Detecting;
        await UpsertAsync(project, DetectionStatuses.Scanning, 0, ServiceSources.Detector, [], [], [], ct);

        var (_, tree) = await station.RunAsync(project.TenantId, project.RunnerId, "fs.tree", new
        {
            worktree_id = project.Id,
            path = ".",
            depth = TreeDepth,
            ignore_gitignored = true,
        }, ct: ct);
        var entries = tree.TryGetProperty("entries", out var list) && list.ValueKind == JsonValueKind.Array
            ? list.EnumerateArray().Select(x => (Path: x.GetProperty("path").GetString()!, IsDirectory: x.GetProperty("kind").GetString() == "directory")).ToList()
            : [];
        var snapshot = new RepoSnapshot(entries);

        var contents = new Dictionary<string, string>();
        var gate = new SemaphoreSlim(ReadParallelism);
        var reads = DetectionEngine.PlanReads(snapshot).Select(async path =>
        {
            await gate.WaitAsync(ct);
            try
            {
                if (await ReadAsync(project, path, ct) is { } text)
                {
                    lock (contents)
                    {
                        contents[path] = text;
                    }
                }
            }
            finally
            {
                gate.Release();
            }
        });
        await Task.WhenAll(reads);

        var result = DetectionEngine.Run(snapshot.WithContents(contents), clock.GetUtcNow());
        await UpsertAsync(project, result.Status, result.Confidence, result.ConfigSource, result.Services, result.Log, result.Questions, ct);
        project.ProfileStatus = result.ConfigSource == ServiceSources.DevConfig ? ProfileStatuses.Confirmed : ProfileStatuses.Proposed;
    }

    /// <summary>Reads one text file; missing, binary or large files are skipped instead of failing the scan.</summary>
    private async Task<string?> ReadAsync(ProjectRow project, string path, CancellationToken ct)
    {
        try
        {
            // The dispatcher's DbContext is not thread-safe, so each parallel read gets its own scope.
            await using var scope = scopes.CreateAsyncScope();
            var (_, output) = await scope.ServiceProvider.GetRequiredService<StationClient>().RunAsync(project.TenantId, project.RunnerId, "fs.read",
                new { worktree_id = project.Id, path, offset = 0, length = ReadLimitBytes }, ct: ct);
            return output.ValueKind == JsonValueKind.Object && output.TryGetProperty("content", out var content) && content.ValueKind == JsonValueKind.String
                ? content.GetString() : null;
        }
        catch (StationException exception)
        {
            ProjectLog.FileSkipped(logger, path, project.Id, exception.Code);
            return null;
        }
    }

    private async Task UpsertAsync(ProjectRow project, string status, double confidence, string source, IReadOnlyList<ServiceDto> services,
        IReadOnlyList<DetectionLogLine> log, IReadOnlyList<DetectionQuestion> questions, CancellationToken ct)
    {
        var row = await db.Detections.SingleOrDefaultAsync(x => x.ProjectId == project.Id, ct);
        if (row is null)
        {
            row = new DetectionRow
            {
                ProjectId = project.Id, Status = status, ConfigSource = source, ServicesJson = "[]", LogJson = "[]", QuestionsJson = "[]",
            };
            db.Detections.Add(row);
        }

        row.Status = status;
        row.Confidence = confidence;
        row.ConfigSource = source;
        row.ServicesJson = JsonSerializer.Serialize(services, DetectionJson.Options);
        row.LogJson = JsonSerializer.Serialize(log, DetectionJson.Options);
        row.QuestionsJson = JsonSerializer.Serialize(questions, DetectionJson.Options);
        row.ScannedAt = clock.GetUtcNow();
        await db.SaveChangesAsync(ct);
    }

    private async Task MarkDetectionFailedAsync(ProjectRow project, string message, CancellationToken ct)
    {
        var line = new DetectionLogLine(clock.GetUtcNow(), null, "error", Truncate(message, 500));
        var existing = await db.Detections.AsNoTracking().SingleOrDefaultAsync(x => x.ProjectId == project.Id, ct);
        var log = existing is null ? [] : JsonSerializer.Deserialize<List<DetectionLogLine>>(existing.LogJson, DetectionJson.Options) ?? [];
        log.Add(line);
        await UpsertAsync(project, DetectionStatuses.Failed, 0, ServiceSources.Detector, [], log, [], ct);
    }

    private static string LastLine(string? text) =>
        (text ?? string.Empty).Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? string.Empty;

    private static string Truncate(string text, int max) => text.Length <= max ? text : text[..max];
}
