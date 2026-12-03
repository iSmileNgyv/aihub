using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Features;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Projects.EnvVars;

internal sealed class EnvEndpoints : IEndpoint
{
    private const string Env = ProjectRoutes.Item + "/env";
    private const string Name = "name";
    private const string Variable = Env + "/{" + Name + "}";

    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet(Env, async ([FromRoute(Name = ProjectRoutes.Id)] string id, string? environment, EnvHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.ListAsync(id, environment, ct)))
            .RequirePermission(ProjectPermissions.SecretsRead, ProjectRoutes.ResourceAsync)
            .WithName("getProjectsEnv").WithTags(ProjectsModule.Tag);

        routes.MapPut(Variable, async ([FromRoute(Name = ProjectRoutes.Id)] string id, [FromRoute(Name = Name)] string name, string? environment,
                EnvVarInput body, EnvHandler handler, HttpContext http, CancellationToken ct) => TypedResults.Ok(await handler.PutAsync(id, environment, name, body, http, ct)))
            .RequirePermission(ProjectPermissions.SecretsWrite, ProjectRoutes.ResourceAsync, deferStepUp: true)
            .WithName("putProjectsEnvByName").WithTags(ProjectsModule.Tag);

        routes.MapDelete(Variable, async ([FromRoute(Name = ProjectRoutes.Id)] string id, [FromRoute(Name = Name)] string name, string? environment,
                EnvHandler handler, HttpContext http, CancellationToken ct) =>
            {
                await handler.DeleteAsync(id, environment, name, http, ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(ProjectPermissions.SecretsWrite, ProjectRoutes.ResourceAsync, deferStepUp: true)
            .WithName("deleteProjectsEnvByName").WithTags(ProjectsModule.Tag);

        routes.MapPost(Variable + "/reveal", async ([FromRoute(Name = ProjectRoutes.Id)] string id, [FromRoute(Name = Name)] string name, string? environment,
                EnvHandler handler, HttpContext http, CancellationToken ct) =>
            {
                http.Response.Headers.CacheControl = "no-store";
                return TypedResults.Ok(await handler.RevealAsync(id, environment, name, http, ct));
            })
            .RequirePermission(ProjectPermissions.SecretsReveal, ProjectRoutes.ResourceAsync, deferStepUp: true)
            .WithoutIdempotency()
            .WithName("postProjectsEnvReveal").WithTags(ProjectsModule.Tag);

        routes.MapPost(Env + "/import/preview", async ([FromRoute(Name = ProjectRoutes.Id)] string id, string? environment, EnvImportInput body,
                EnvHandler handler, CancellationToken ct) => TypedResults.Ok(await handler.PreviewAsync(id, environment ?? body.Environment, body.Text, ct)))
            .RequirePermission(ProjectPermissions.SecretsWrite, ProjectRoutes.ResourceAsync)
            .WithName("postProjectsEnvImportPreview").WithTags(ProjectsModule.Tag);

        routes.MapPost(Env + "/import", async ([FromRoute(Name = ProjectRoutes.Id)] string id, EnvImportInput body, EnvHandler handler, HttpContext http, CancellationToken ct) =>
                TypedResults.Ok(await handler.ImportAsync(id, body, http, ct)))
            .RequirePermission(ProjectPermissions.SecretsWrite, ProjectRoutes.ResourceAsync, deferStepUp: true)
            .WithName("postProjectsEnvImport").WithTags(ProjectsModule.Tag);

        routes.MapGet(Env + "/export", async ([FromRoute(Name = ProjectRoutes.Id)] string id, string? environment, EnvHandler handler, CancellationToken ct) =>
                TypedResults.Text(await handler.ExportAsync(id, environment, ct), "text/plain"))
            .RequirePermission(ProjectPermissions.SecretsRead, ProjectRoutes.ResourceAsync)
            .WithName("getProjectsEnvExport").WithTags(ProjectsModule.Tag);

        routes.MapGet(ProjectRoutes.Item + "/secrets", async ([FromRoute(Name = ProjectRoutes.Id)] string id, EnvHandler handler, CancellationToken ct) =>
                TypedResults.Ok(await handler.SecretNamesAsync(id, ct)))
            .RequirePermission(ProjectPermissions.SecretsRead, ProjectRoutes.ResourceAsync)
            .WithName("getProjectsSecrets").WithTags(ProjectsModule.Tag);

        routes.MapPut(ProjectRoutes.Item + "/secrets", async ([FromRoute(Name = ProjectRoutes.Id)] string id, SecretsPutInput body, EnvHandler handler, CancellationToken ct) =>
            {
                await handler.PutSecretsAsync(id, body, ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(ProjectPermissions.SecretsWrite, ProjectRoutes.ResourceAsync)
            .WithName("putProjectsSecrets").WithTags(ProjectsModule.Tag);
    }
}
