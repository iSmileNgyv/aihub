using AiHub.BuildingBlocks;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Http;
using AiHub.Host;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.ArchitectureTests;

/// <summary>Every mapped endpoint must carry an explicit authorization decision.</summary>
public sealed class EndpointAuthorizationTests
{
    private static readonly PermissionKey SamplePermission = new("tenancy.members.read");

    /// <summary>Builds the host's module composition without starting it (no database is touched).</summary>
    private static WebApplication BuildModuleApp()
    {
        var builder = WebApplication.CreateBuilder(["--hostBuilder:reloadConfigOnChange=false"]);
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"ConnectionStrings:{ConnectionNames.Database}"] = "Host=localhost;Database=unused",
        });
        builder.Services.AddBuildingBlocks(builder.Configuration);
        foreach (var module in AppModules.All)
        {
            module.ConfigureServices(builder.Services, builder.Configuration);
        }

        var app = builder.Build();
        var v1 = app.MapGroup(ApiRoutes.V1);
        foreach (var module in AppModules.All)
        {
            module.MapEndpoints(v1);
        }

        return app;
    }

    private static List<Endpoint> Endpoints(WebApplication app) =>
        ((IEndpointRouteBuilder)app).DataSources.SelectMany(d => d.Endpoints).ToList();

    [Fact]
    public void Every_module_endpoint_declares_its_authorization()
    {
        using var app = BuildModuleApp();
        var endpoints = Endpoints(app);

        Assert.NotEmpty(endpoints);
        var unprotected = EndpointAudit.FindUnprotected(endpoints);
        Assert.True(unprotected.Count == 0,
            "Endpoints without RequirePermission / AllowAnonymous / RequireAuthenticatedOnly: " + string.Join("; ", unprotected));
    }

    [Fact]
    public void The_detector_flags_only_unmarked_endpoints()
    {
        var builder = WebApplication.CreateBuilder(["--hostBuilder:reloadConfigOnChange=false"]);
        builder.Services.AddAuthorization();
        using var app = builder.Build();
        app.MapGet("/unmarked", () => "x");
        app.MapGet("/anonymous", () => "x").AllowAnonymous();
        app.MapGet("/authenticated", () => "x").RequireAuthenticatedOnly();
        app.MapGet("/permission", () => "x").RequirePermission(SamplePermission);

        var unprotected = EndpointAudit.FindUnprotected(Endpoints(app));

        Assert.Equal(["GET /unmarked"], unprotected);
    }

    [Fact]
    public void The_catalog_is_valid_and_built_in_roles_are_consistent()
    {
        using var app = BuildModuleApp();
        var catalog = app.Services.GetRequiredService<PermissionCatalog>();

        var all = catalog.Permissions.Select(p => p.Code).ToHashSet();
        Assert.Equal(all, catalog.BuiltInRolePermissions(BuiltInRoles.Owner)!);
        Assert.Subset(all, catalog.BuiltInRolePermissions(BuiltInRoles.Admin)!.ToHashSet());
        Assert.DoesNotContain("tenancy.billing.manage", catalog.BuiltInRolePermissions(BuiltInRoles.Admin)!);
        Assert.DoesNotContain(catalog.BuiltInRolePermissions(BuiltInRoles.Viewer)!, p => p.EndsWith(".manage", StringComparison.Ordinal));
    }

    [Fact]
    public void Duplicate_or_foreign_permission_codes_are_rejected()
    {
        var duplicate = new ModuleAuthorizationManifest("a", [new(new("a.x"), "x", RoleSet.None), new(new("a.x"), "y", RoleSet.None)], []);
        var foreign = new ModuleAuthorizationManifest("a", [new(new("b.x"), "x", RoleSet.None)], []);

        Assert.Throws<InvalidOperationException>(() => new PermissionCatalog([duplicate]));
        Assert.Throws<InvalidOperationException>(() => new PermissionCatalog([foreign]));
    }
}
