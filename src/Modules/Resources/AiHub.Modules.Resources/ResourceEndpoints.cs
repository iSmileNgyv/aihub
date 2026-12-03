using System.Text.Json;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Modules;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace AiHub.Modules.Resources;

internal sealed class ResourceEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapGet("/resources", async (ResourceLibrary library, ICurrentTenant tenant, ICurrentUser user,
            [FromQuery(Name = "project_id")] string? projectId, string? query, string? after, string? scope, CancellationToken ct) =>
            TypedResults.Ok(await library.ListAsync(await SubjectAsync(tenant, user, ct), projectId, query, after, scope, ct)))
            .RequireAuthenticatedOnly().WithName("listResources").WithTags("Resources");
        routes.MapGet("/resources/suggestions", async (TaskResources resources, ICurrentTenant tenant, ICurrentUser user,
            [FromQuery(Name = "project_id")] string projectId, string? query, CancellationToken ct) =>
            TypedResults.Ok(await resources.SuggestAsync((await tenant.GetAsync(ct)).TenantId, projectId, user.UserId, query ?? "", ct)))
            .RequireAuthenticatedOnly().WithName("suggestResources").WithTags("Resources");
        routes.MapGet("/resources/types", async (ResourceLibrary library, ICurrentTenant tenant, ICurrentUser user,
            [FromQuery(Name = "project_id")] string? projectId, CancellationToken ct) =>
            TypedResults.Ok(await library.TypesAsync(await SubjectAsync(tenant, user, ct), projectId, ct)))
            .RequireAuthenticatedOnly().WithName("listResourceTypes").WithTags("Resources");
        routes.MapPost("/resources", async (HttpRequest request, ResourceLibrary library, ICurrentTenant tenant, ICurrentUser user, CancellationToken ct) =>
            TypedResults.Accepted((string?)null, await library.UploadAsync(request.HttpContext, await SubjectAsync(tenant, user, ct), await ReadFormAsync(request, ct), null, ct)))
            .RequireAuthenticatedOnly().WithoutIdempotency().WithMetadata(new Iso.Access.StepUpRequestMetadata()).WithName("uploadResource").WithTags("Resources");
        routes.MapPost("/resources/{resource_id}/versions", async (HttpRequest request, ResourceLibrary library, ICurrentTenant tenant, ICurrentUser user,
            [FromRoute(Name = "resource_id")] string id, CancellationToken ct) =>
            TypedResults.Accepted((string?)null, await library.UploadAsync(request.HttpContext, await SubjectAsync(tenant, user, ct), await ReadFormAsync(request, ct), id, ct)))
            .RequireAuthenticatedOnly().WithoutIdempotency().WithMetadata(new Iso.Access.StepUpRequestMetadata()).WithName("uploadResourceVersion").WithTags("Resources");
        routes.MapPost("/resources/{resource_id}/share", async (HttpRequest request, ResourceLibrary library, ICurrentTenant tenant, ICurrentUser user,
            [FromRoute(Name = "resource_id")] string id, CancellationToken ct) =>
            TypedResults.Ok(await library.ShareAsync(request.HttpContext, await SubjectAsync(tenant, user, ct), id, ct)))
            .RequireAuthenticatedOnly().WithoutIdempotency().WithName("shareResource").WithTags("Resources");
        routes.MapGet("/resources/{resource_id}", async (ResourceLibrary library, ICurrentTenant tenant, ICurrentUser user,
            [FromRoute(Name = "resource_id")] string id, int? version, CancellationToken ct) =>
            TypedResults.Ok(await library.DetailAsync(await SubjectAsync(tenant, user, ct), id, version, ct)))
            .RequireAuthenticatedOnly().WithName("getResource").WithTags("Resources");
        routes.MapGet("/resources/{resource_id}/parts/{part}", async (HttpResponse response, ResourceLibrary library,
            ICurrentTenant tenant, ICurrentUser user, [FromRoute(Name = "resource_id")] string id, string part, int? version, CancellationToken ct) =>
            {
                response.Headers.CacheControl = "private, no-store";
                return TypedResults.Ok(await library.PreviewAsync(await SubjectAsync(tenant, user, ct), id, version, part, ct));
            }).RequireAuthenticatedOnly().WithName("previewResourcePart").WithTags("Resources");
        routes.MapPost("/resources/{resource_id}/parts/{part}/query", async (HttpResponse response, ResourceLibrary library,
            ICurrentTenant tenant, ICurrentUser user, [FromRoute(Name = "resource_id")] string id, string part, int? version,
            JsonElement query, CancellationToken ct) =>
            {
                response.Headers.CacheControl = "private, no-store";
                return TypedResults.Ok(await library.QueryAsync(await SubjectAsync(tenant, user, ct), id, version, part, query, ct));
            }).RequireAuthenticatedOnly().WithoutIdempotency().WithName("queryResourcePart").WithTags("Resources");
        routes.MapPost("/resources/mcp", ResourceMcp.DispatchAsync).AllowAnonymous().WithoutIdempotency().ExcludeFromDescription();
        routes.MapGet("/resources/mcp", (HttpResponse response) =>
        {
            response.Headers.Allow = "POST";
            return Results.StatusCode(StatusCodes.Status405MethodNotAllowed);
        }).AllowAnonymous().ExcludeFromDescription();
    }

    private static async Task<Subject> SubjectAsync(ICurrentTenant tenant, ICurrentUser user, CancellationToken ct) =>
        Subject.ForUser((await tenant.GetAsync(ct)).TenantId, user.UserId);

    private static async Task<IFormCollection> ReadFormAsync(HttpRequest request, CancellationToken ct)
    {
        if (!request.HasFormContentType)
            throw Problems.BadRequest("invalid_resource_file", "Upload the resource as multipart form data");
        try
        {
            request.EnableBuffering();
            return await request.ReadFormAsync(ct);
        }
        catch (InvalidDataException)
        {
            throw Problems.BadRequest("invalid_resource_file", "The upload form is invalid");
        }
    }
}

internal static class ResourceMcp
{
    private static readonly JsonSerializerOptions WireJson = new(JsonSerializerDefaults.Web);
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        Converters = { new System.Text.Json.Serialization.JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower) },
    };

    private static readonly JsonElement Tools = JsonSerializer.Deserialize<JsonElement>("""
        {"tools":[
          {"name":"resources.search","description":"Find resource cards for this task without reading content. Use an empty query to browse.",
           "inputSchema":{"type":"object","properties":{"query":{"type":"string","maxLength":200}},"required":["query"]}},
          {"name":"resources.read","description":"Read exactly one indexed part. Use part index for an index page (index, index-2, …), or a listed key to read one part. Supply query only for dynamic parts.",
           "inputSchema":{"type":"object","properties":{"id":{"type":"string"},"part":{"type":"string"},"query":{"type":"object"}},"required":["id","part"]}},
          {"name":"resources.attach","description":"Attach a ready resource version to this task.",
           "inputSchema":{"type":"object","properties":{"id":{"type":"string"}},"required":["id"]}}
        ]}
        """);

    internal static async Task<IResult> DispatchAsync(HttpContext http, TaskResources resources, CancellationToken ct)
    {
        var header = http.Request.Headers.Authorization.ToString();
        if (!header.StartsWith("Bearer ", StringComparison.Ordinal) ||
            await resources.AuthenticateAsync(header[7..], ct) is not { } agent)
            return Results.Unauthorized();

        http.Response.Headers.CacheControl = "no-store";
        if (http.Request.ContentLength is > 16_384)
            return Results.StatusCode(StatusCodes.Status413PayloadTooLarge);
        if (http.Features.Get<Microsoft.AspNetCore.Http.Features.IHttpMaxRequestBodySizeFeature>() is { IsReadOnly: false } limit)
            limit.MaxRequestBodySize = 16_384;

        JsonElement message;
        try
        {
            message = await http.Request.ReadFromJsonAsync<JsonElement>(ct);
        }
        catch (JsonException)
        {
            return Error(null, -32700, "Parse error");
        }

        if (message.ValueKind != JsonValueKind.Object || Value(message, "jsonrpc") != "2.0" || Value(message, "method") is not { } method)
            return Error(null, -32600, "Invalid request");
        if (!message.TryGetProperty("id", out var id))
            return Results.Accepted();
        var args = message.TryGetProperty("params", out var value) && value.ValueKind == JsonValueKind.Object ? value : default;
        if (method == "initialize")
            return Reply(id, new { protocolVersion = Value(args, "protocolVersion") is "2025-06-18" ? "2025-06-18" : "2025-03-26",
                capabilities = new { tools = new { } }, serverInfo = new { name = "aihub-resources", version = "1.0.0" } });
        if (method == "ping")
            return Reply(id, new { });
        if (method == "tools/list")
            return Reply(id, Tools);
        if (method != "tools/call")
            return Error(id, -32601, "Method not found");

        var name = Value(args, "name");
        var input = args.ValueKind == JsonValueKind.Object && args.TryGetProperty("arguments", out var argument) ? argument : default;
        try
        {
            switch (name)
            {
                case "resources.search" when Value(input, "query") is { Length: <= 200 } text:
                    var suggestions = await resources.SuggestAsync(agent.TenantId, agent.ProjectId, agent.UserId, text, ct);
                    var cards = suggestions.Select(item => item.Card);
                    if (string.IsNullOrWhiteSpace(text))
                    {
                        var attached = await resources.AttachedCardsAsync(new(agent.TenantId, agent.ProjectId, agent.TaskId, agent.UserId), ct);
                        cards = attached.Concat(cards).DistinctBy(card => card.Id).Take(Math.Max(12, attached.Count));
                    }
                    return Reply(id, new { content = Content(JsonSerializer.Serialize(cards, Json)) });
                case "resources.read" when Value(input, "id") is { Length: <= 120 } resourceId &&
                    Value(input, "part") is { } key && ResourceProcessing.ValidKey(key):
                    var query = input.TryGetProperty("query", out var q) ? (JsonElement?)q : null;
                    if (TaskResources.IndexPage(key) is { } page && query is null)
                    {
                        var index = await resources.IndexAsync(agent, resourceId, page, ct);
                        return Reply(id, new { content = Content(JsonSerializer.Serialize(index, Json)) });
                    }
                    var part = await resources.ReadAgentAsync(agent, resourceId, key, query, ct);
                    var content = Content(JsonSerializer.Serialize(new { part.Key, part.Label, part.Text, part.EstimatedTokens }, Json));
                    if (part.JpegBase64 is { } image)
                        content.Add(new { type = "image", data = image, mimeType = "image/jpeg" });
                    return Reply(id, new { content });
                case "resources.attach" when Value(input, "id") is { Length: <= 120 } target:
                    var attachment = await resources.AttachAgentAsync(agent, target, ct);
                    return Reply(id, new { content = Content(JsonSerializer.Serialize(attachment, Json)) });
            }
        }
        catch (ProblemException)
        {
            return Reply(id, new { content = Content("Resource, scope, or requested part is unavailable."), isError = true });
        }

        return Error(id, -32602, "Invalid tool or arguments");
    }

    private static string? Value(JsonElement value, string key) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(key, out var found) && found.ValueKind == JsonValueKind.String
            ? found.GetString() : null;

    private static List<object> Content(string text) => [new { type = "text", text }];

    private static IResult Reply(JsonElement id, object result) => Results.Json(new { jsonrpc = "2.0", id, result }, WireJson);
    private static IResult Error(JsonElement? id, int code, string message) => Results.Json(new { jsonrpc = "2.0", id, error = new { code, message } }, WireJson);
}
