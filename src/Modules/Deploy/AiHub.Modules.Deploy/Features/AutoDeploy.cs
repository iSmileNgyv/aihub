using AiHub.Modules.Deploy.Domain;
using AiHub.Modules.Deploy.Persistence;
using AiHub.Modules.Repos.Contracts;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace AiHub.Modules.Deploy.Features;

/// <summary>Container so the handler can be a public nested type, which Wolverine's explicit type inclusion requires.</summary>
internal static class AutoDeploy
{
    public sealed class AutoDeployOnMergeHandler
    {
        /// <summary>
        /// A pull request was merged: every environment of the project whose rule is auto-deploy and whose source branch is the merge target deploys.
        /// Each environment is handled on its own, so one failure does not stop the others.
        /// </summary>
        public static async Task Handle(PullRequestMerged message, IServiceScopeFactory scopes, CancellationToken ct)
        {
            await using var scope = scopes.CreateAsyncScope();
            var db = scope.ServiceProvider.GetRequiredService<DeployDbContext>();
            var service = scope.ServiceProvider.GetRequiredService<DeploymentService>();
            var logger = scope.ServiceProvider.GetRequiredService<ILoggerFactory>().CreateLogger("AiHub.Modules.Deploy.AutoDeploy");
            var environments = await db.Environments.AsNoTracking().Where(x => x.TenantId == message.TenantId && x.ProjectId == message.ProjectId
                && x.AutoDeploy && x.DefaultSourceType == SourceTypes.Branch && x.DefaultSourceName == message.TargetBranch).ToListAsync(ct);
            foreach (var environment in environments)
            {
                try
                {
                    await service.CreateAutoAsync(message.TenantId, environment, message.PullRequestId, ct, message.MergedBy);
                }
                catch (Exception exception) when (exception is not OperationCanceledException)
                {
                    DeployLog.AutoDeployFailed(logger, exception, environment.Id, message.PullRequestId);
                }
            }
        }
    }
}

internal static partial class DeployLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Auto-deploy of {Environment} after merging {PullRequest} failed")]
    public static partial void AutoDeployFailed(ILogger logger, Exception exception, string environment, string pullRequest);
}
