using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using AiHub.BuildingBlocks.Http;
using AiHub.Modules.Tenancy.Persistence;
using Iso.Access;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.Modules.Tenancy.Tests;

[Collection(SharedApiHost.Name)]
public sealed class SharedAccessTests(AiHubApiFactory factory)
{
    [Fact]
    public async Task Role_matrix_and_access_explanation_follow_membership()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var role = await workspace.CreateRoleAsync("Editors", TestAuthorization.Edit.Code);
        var editor = await workspace.AddMemberAsync(role);
        var report = await editor.GetAsync("/api/v1/me/access", workspace.TenantId);

        Assert.Equal(HttpStatusCode.OK, report.Status);
        Assert.Contains(report.Body.GetProperty("roles").EnumerateArray(), value => value.GetString() == role);
        Assert.Contains(report.Body.GetProperty("operations").EnumerateArray(), value => value.GetString() == TestAuthorization.Edit.Code);
        Assert.Contains(report.Body.GetProperty("sources").EnumerateArray(), source =>
            source.GetProperty("permission").GetString() == TestAuthorization.Edit.Code
            && source.GetProperty("role_id").GetString() == role);

        await using var scope = factory.Services.CreateAsyncScope();
        var evaluator = scope.ServiceProvider.GetRequiredService<IAccessEvaluator>();
        Assert.True(await evaluator.IsAllowedAsync(workspace.TenantId, editor.Subject, TestAuthorization.Edit.Code, null, default));
        Assert.False(await evaluator.IsAllowedAsync(workspace.TenantId, editor.Subject, "tenancy.roles.manage", null, default));
        Assert.False(await evaluator.IsAllowedAsync(workspace.TenantId, "nonmember", TestAuthorization.Edit.Code, null, default));
    }

    [Fact]
    public async Task Step_up_is_bound_to_body_and_consumed_only_once_and_expires()
    {
        var workspace = await Workspace.CreateAsync(factory);
        using var client = factory.CreateAuthenticatedClient(workspace.Owner.Subject, autoStepUp: false);
        client.DefaultRequestHeaders.Add(HeaderNames.Tenant, workspace.TenantId);
        var initial = await CreateAsync(client, "Fresh Role");
        Assert.Equal(HttpStatusCode.PreconditionRequired, initial.Status);
        Assert.Equal(120, initial.Body.GetProperty("expires_in").GetInt32());
        var challenge = initial.Body.GetProperty("challenge").GetString();

        var tampered = await CreateAsync(client, "Changed Role", challenge);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, tampered.Status);
        Assert.Equal(StepUp.Invalid, tampered.Body.GetProperty("code").GetString());

        var accepted = await CreateAsync(client, "Fresh Role", challenge);
        Assert.Equal(HttpStatusCode.Created, accepted.Status);
        var replay = await CreateAsync(client, "Fresh Role", challenge);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, replay.Status);

        var issued = await CreateAsync(client, "Expired Role");
        var expired = issued.Body.GetProperty("challenge").GetString();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<TenancyDbContext>();
        await db.Set<StepUpChallenge>().Where(row => row.ExpiresAt > DateTimeOffset.UtcNow)
            .ExecuteUpdateAsync(update => update.SetProperty(row => row.ExpiresAt, DateTimeOffset.UtcNow.AddSeconds(-1)));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await CreateAsync(client, "Expired Role", expired)).Status);
    }

    private static async Task<(HttpStatusCode Status, JsonElement Body)> CreateAsync(HttpClient client, string name, string? challenge = null)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/v1/roles")
        {
            Content = JsonContent.Create(new { name, permissions = Array.Empty<string>() }),
        };
        if (challenge is not null)
        {
            request.Headers.Add(StepUp.ChallengeHeader, challenge);
            request.Headers.Add(StepUp.CodeHeader, TestStepUpVerifier.Code);
        }

        using var response = await client.SendAsync(request);
        return (response.StatusCode, await response.Content.ReadFromJsonAsync<JsonElement>());
    }
}
