using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Projects.Contracts;
using AiHub.Modules.Projects.Runtime;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Projects.Features.Runtime;

/// <summary>
/// Additive (not yet in the OpenAPI contract): the web UI forwards console errors of the embedded preview here. The project's
/// owners get a de-duplicated, rate-limited inbox suggestion.
/// </summary>
internal sealed class PreviewErrorEndpoint : IEndpoint
{
    public const string Route = ProjectRoutes.Item + "/preview/console-errors";
    private const int MaxMessage = 4000;

    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapPost(Route, async ([FromRoute(Name = ProjectRoutes.Id)] string id, JsonElement body, ProjectScope scope, PreviewProblems problems,
                CancellationToken ct) =>
            {
                var message = Text(body, "message");
                if (string.IsNullOrWhiteSpace(message) || message.Length > MaxMessage)
                {
                    throw Problems.Validation(new Dictionary<string, string[]> { ["message"] = ["A message of up to 4000 characters is required."] });
                }

                var project = await scope.GetAsync(id, ct);
                await problems.ReportConsoleErrorAsync(project.TenantId, project.Id, project.Name, message, Text(body, "stack"), Text(body, "url"), ct);
                return TypedResults.Accepted((string?)null);
            })
            .RequirePermission(ProjectPermissions.Read, ProjectRoutes.ResourceAsync)
            .WithName("postProjectsPreviewConsoleErrors").WithTags(ProjectsModule.Tag);

    private static string? Text(JsonElement body, string name) =>
        body.ValueKind == JsonValueKind.Object && body.TryGetProperty(name, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
}
