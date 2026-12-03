using Microsoft.Extensions.Logging;

namespace AiHub.Modules.Projects.Provisioning;

internal static partial class ProjectLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not add an inbox suggestion for project {ProjectId}: {Reason}")]
    public static partial void InboxReportFailed(ILogger logger, string projectId, string reason);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Runtime change publishing failed")]
    public static partial void RuntimePublishFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Project {ProjectId} failed: {Reason}")]
    public static partial void ProjectFailed(ILogger logger, string projectId, string reason);

    [LoggerMessage(Level = LogLevel.Information, Message = "Skipped {Path} of {ProjectId}: {Code}")]
    public static partial void FileSkipped(ILogger logger, string path, string projectId, string code);

    [LoggerMessage(Level = LogLevel.Error, Message = "Project worker iteration failed")]
    public static partial void WorkerFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Runtime action {Action} of project {ProjectId} failed: {Reason}")]
    public static partial void RuntimeFailed(ILogger logger, string projectId, string action, string reason);

    [LoggerMessage(Level = LogLevel.Error, Message = "Runtime worker iteration failed")]
    public static partial void RuntimeWorkerFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not check the runtime of project {ProjectId}: {Reason}")]
    public static partial void MonitorFailed(ILogger logger, string projectId, string reason);
}
