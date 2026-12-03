using Microsoft.AspNetCore.SignalR;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Microsoft.Extensions.Logging;

namespace AiHub.BuildingBlocks.Realtime;

/// <summary>Names of the SignalR groups modules push to; every group name carries the tenant so one tenant never reaches another.</summary>
public static class RealtimeGroups
{
    public static string User(string tenantId, string userId) => $"user:{tenantId}:{userId}";

    public static string Project(string tenantId, string projectId) => $"project:{tenantId}:{projectId}";

    public static string Tenant(string tenantId) => $"tenant:{tenantId}";
}

/// <summary>The hubs modules may push to (names are used by <see cref="IRealtimePublisher"/>).</summary>
public static class RealtimeHubs
{
    public const string Tasks = "tasks";
    public const string Notifications = "notifications";
    public const string WorkItems = "work-items";
}

/// <summary>One hub's way to send to a group; the module that hosts the hub registers it.</summary>
public interface IRealtimeSink
{
    string Hub { get; }

    Task SendToGroupAsync(string group, string method, object?[] args, CancellationToken cancellationToken);
}

/// <summary>Realtime is notification only: a lost push is recovered over REST. Pushing never fails the caller.</summary>
public interface IRealtimePublisher
{
    Task PublishAsync(string hub, string group, string method, CancellationToken cancellationToken, params object?[] args);
}

public sealed class HubRealtimeSink<THub>(string hub, IHubContext<THub> context) : IRealtimeSink
    where THub : Hub
{
    public string Hub => hub;

    public Task SendToGroupAsync(string group, string method, object?[] args, CancellationToken cancellationToken) =>
        context.Clients.Group(group).SendCoreAsync(method, args, cancellationToken);
}

internal sealed class RealtimePublisher(IEnumerable<IRealtimeSink> sinks, ILogger<RealtimePublisher> logger) : IRealtimePublisher
{
    public async Task PublishAsync(string hub, string group, string method, CancellationToken cancellationToken, params object?[] args)
    {
        var sink = sinks.FirstOrDefault(x => x.Hub == hub);
        if (sink is null)
        {
            return;
        }

        try
        {
            await sink.SendToGroupAsync(group, method, args, cancellationToken);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            PushFailed(logger, hub, method, exception);
        }
    }

    private static readonly Action<ILogger, string, string, Exception?> PushFailed =
        LoggerMessage.Define<string, string>(LogLevel.Warning, new EventId(1), "Realtime push {Hub}.{Method} failed");
}

public static class RealtimeServiceCollectionExtensions
{
    /// <summary>Registers the publisher once; modules add <see cref="IRealtimeSink"/>s for the hubs they host.</summary>
    public static IServiceCollection AddAiHubRealtime(this IServiceCollection services)
    {
        services.TryAddSingleton<IRealtimePublisher, RealtimePublisher>();
        return services;
    }
}
