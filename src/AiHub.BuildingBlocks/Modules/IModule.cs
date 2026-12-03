using System.Reflection;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.BuildingBlocks.Modules;

/// <summary>Entry point of a module; the only public type of a module assembly.</summary>
public interface IModule
{
    string Name { get; }

    void ConfigureServices(IServiceCollection services, IConfiguration configuration);

    /// <summary>Maps the module's endpoints into the <c>/api/v1</c> group.</summary>
    void MapEndpoints(IEndpointRouteBuilder v1);

    /// <summary>Applies the module's database migrations.</summary>
    Task MigrateAsync(IServiceProvider services, CancellationToken cancellationToken);
}

/// <summary>A vertical-slice endpoint (one feature folder = endpoint + handler + validator).</summary>
public interface IEndpoint
{
    void Map(IEndpointRouteBuilder routes);
}

public static class EndpointDiscovery
{
    /// <summary>Instantiates and maps every <see cref="IEndpoint"/> found in <paramref name="assembly"/> (internal types included).</summary>
    public static void MapEndpointsFrom(this IEndpointRouteBuilder routes, Assembly assembly)
    {
        var endpoints = assembly.GetTypes()
            .Where(t => t is { IsAbstract: false, IsInterface: false } && typeof(IEndpoint).IsAssignableFrom(t))
            .OrderBy(t => t.FullName, StringComparer.Ordinal);

        foreach (var type in endpoints)
        {
            ((IEndpoint)Activator.CreateInstance(type, nonPublic: true)!).Map(routes);
        }
    }
}
