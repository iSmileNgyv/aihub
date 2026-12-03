using System.Net;
using AiHub.BuildingBlocks.Authorization;
using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Models.Features;
using AiHub.Modules.Models.Persistence;
using AiHub.Modules.Tenancy.Tests;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace AiHub.Modules.Models.Tests;

[Collection(SharedApiHost.Name)]
public sealed class ModelAccountApiTests(AiHubApiFactory factory)
{
    private const string Accounts = "/api/v1/model-accounts";

    [Fact]
    public async Task Create_encrypts_credential_and_lists_only_visible_account_metadata()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var credential = "secret-" + Guid.NewGuid().ToString("N");
        var tenant = workspace.TenantId;
        var owner = workspace.Owner;
        var created = await owner.CallAsync(HttpMethod.Post, Accounts,
            new { provider = "openai", label = "Work key", credential }, tenant);
        Assert.Equal(HttpStatusCode.Created, created.Status);
        Assert.Equal("tenant", created.Body.GetProperty("owner").GetString());
        Assert.Equal("active", created.Body.GetProperty("status").GetString());
        Assert.True(created.Body.GetProperty("credential_set").GetBoolean());
        Assert.True(created.Body.GetProperty("own").GetBoolean());
        Assert.Equal("Work key", created.Body.GetProperty("label").GetString());
        Assert.False(created.Body.TryGetProperty("credential", out _));
        Assert.DoesNotContain(credential, created.Body.GetRawText(), StringComparison.Ordinal);
        var id = created.Body.GetProperty("id").GetString();

        var listed = await owner.GetAsync(Accounts, tenant);
        Assert.Equal(HttpStatusCode.OK, listed.Status);
        Assert.DoesNotContain(credential, listed.Body.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain("\"credential\"", listed.Body.GetRawText(), StringComparison.Ordinal);
        Assert.Contains(listed.Body.EnumerateArray(), x => x.GetProperty("id").GetString() == id);

        var other = await owner.CreateTenantAsync("Other workspace");
        var foreign = await owner.GetAsync(Accounts, other);
        Assert.DoesNotContain(foreign.Body.EnumerateArray(), x => x.GetProperty("id").GetString() == id);

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ModelsDbContext>();
        var persisted = await db.Accounts.SingleAsync(x => x.Id == id);
        Assert.NotEmpty(persisted.ProtectedCredential);
        Assert.DoesNotContain(credential, persisted.ProtectedCredential, StringComparison.Ordinal);
        var protection = scope.ServiceProvider.GetRequiredService<IDataProtectionProvider>();
        var protector = protection.CreateProtector(CredentialVault.Purpose, tenant, persisted.Id);
        Assert.Equal(credential, protector.Unprotect(persisted.ProtectedCredential));
    }

    [Fact]
    public async Task Create_joins_wrapped_claude_oauth_token_before_storing_it()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var created = await workspace.Owner.CallAsync(HttpMethod.Post, Accounts,
            new { provider = ModelProviders.ClaudeCode, credential = "sk-ant-oat01-AbCd\n  Ef Gh" }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Created, created.Status);
        var id = created.Body.GetProperty("id").GetString();

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<ModelsDbContext>();
        var persisted = await db.Accounts.SingleAsync(x => x.Id == id);
        Assert.Equal(ModelAuthKinds.OAuthToken, persisted.AuthKind);
        var vault = scope.ServiceProvider.GetRequiredService<CredentialVault>();
        Assert.Equal("sk-ant-oat01-AbCdEfGh", vault.Unprotect(persisted));
    }

    [Fact]
    public async Task Create_checks_permission_before_credential_validation()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var viewer = await workspace.AddMemberAsync(BuiltInRoles.Viewer);
        var denied = await viewer.CallAsync(HttpMethod.Post, Accounts, new { }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.Forbidden, denied.Status);
        Assert.Equal("forbidden", denied.Body.GetProperty("code").GetString());
    }

    [Fact]
    public async Task Invalid_provider_and_empty_credential_return_validation_errors()
    {
        var workspace = await Workspace.CreateAsync(factory);
        var result = await workspace.Owner.CallAsync(HttpMethod.Post, Accounts,
            new { provider = "unsupported", credential = " " }, workspace.TenantId);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, result.Status);
        Assert.Equal("validation_failed", result.Body.GetProperty("code").GetString());
        var errors = result.Body.GetProperty("errors");
        Assert.True(errors.TryGetProperty("provider", out _));
        Assert.True(errors.TryGetProperty("credential", out _));
    }

    [Theory]
    [InlineData(ModelProviders.OpenAi, ModelEngineKinds.Api)]
    [InlineData(ModelProviders.Anthropic, ModelEngineKinds.Api)]
    [InlineData(ModelProviders.ClaudeCode, ModelEngineKinds.Cli)]
    [InlineData(ModelProviders.Codex, ModelEngineKinds.Cli)]
    public async Task Factory_resolves_only_supported_provider_and_kind_pairs(string provider, string kind)
    {
        var engines = factory.Services.GetRequiredService<IModelEngineFactory>();
        var engine = Assert.IsAssignableFrom<IModelEngine>(engines.Resolve(provider, kind));
        Assert.Same(engine, engines.Resolve(provider));
        Assert.Equal(kind, engine.Kind);
        Assert.Equal(provider, engine.Provider);
        Assert.Null(engines.Resolve(provider, kind == ModelEngineKinds.Api ? ModelEngineKinds.Cli : ModelEngineKinds.Api));
        Assert.Null(engines.Resolve("unsupported"));
        Assert.True(await engine.ValidateCredentialAsync("local-test", CancellationToken.None));
        Assert.False(await engine.ValidateCredentialAsync(" ", CancellationToken.None));
    }
}
