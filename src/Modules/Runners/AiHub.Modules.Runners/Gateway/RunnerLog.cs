using Microsoft.Extensions.Logging;

namespace AiHub.Modules.Runners.Gateway;

internal static partial class RunnerLog
{
    [LoggerMessage(Level = LogLevel.Warning, Message = "Runner {RunnerId} sent nothing for {Seconds}s; closing")]
    public static partial void HeartbeatTimeout(ILogger logger, string runnerId, int seconds);

    [LoggerMessage(Level = LogLevel.Error, Message = "Runner supervisor tick failed")]
    public static partial void SupervisorFailed(ILogger logger, Exception exception);

    [LoggerMessage(Level = LogLevel.Error, Message = "Runner {RunnerId} message failed")]
    public static partial void MessageFailed(ILogger logger, Exception exception, string runnerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Could not record that runner {RunnerId} went offline")]
    public static partial void OfflineNotRecorded(ILogger logger, Exception exception, string runnerId);

    [LoggerMessage(Level = LogLevel.Warning, Message = "Job observer failed for {JobId}")]
    public static partial void ObserverFailed(ILogger logger, Exception exception, string jobId);
}
