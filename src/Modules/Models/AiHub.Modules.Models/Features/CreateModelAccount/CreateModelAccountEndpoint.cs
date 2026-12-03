using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Idempotency;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Agents.Contracts;
using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Models.Persistence;
using AiHub.Modules.Tenancy.Contracts;
using FluentValidation;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace AiHub.Modules.Models.Features.CreateModelAccount;

internal sealed class CreateModelAccountEndpoint : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes) =>
        routes.MapPost(ModelAccountRoutes.Collection,
                async (CreateModelAccountInput input, CreateModelAccountHandler handler, CancellationToken ct) =>
                    TypedResults.Created((string?)null, await handler.CreateAsync(input, ct)))
            .RequirePermission(ModelPermissions.Create)
            .WithoutIdempotency()
            .WithValidation<CreateModelAccountInput>()
            .WithName("postModelAccounts").WithTags(ModelsModule.Tag);
}

internal sealed class CreateModelAccountInput
{
    public string? Provider { get; init; }
    public string? Label { get; init; }
    public string? Credential { get; init; }

    /// <summary><c>oauth_token</c>, <c>api_key</c> or <c>auth_file</c>; inferred from the engine and credential when omitted.</summary>
    public string? AuthKind { get; init; }
}

internal sealed class CreateModelAccountValidator : AbstractValidator<CreateModelAccountInput>
{
    public CreateModelAccountValidator(IModelEngineFactory engines)
    {
        RuleFor(x => x.Provider).Must(provider => engines.Resolve(provider) is not null)
            .WithMessage("Choose a supported provider.");
        RuleFor(x => x.Credential).NotEmpty().WithMessage("Credential is required.");
        RuleFor(x => x.AuthKind).Must(kind => kind is null || ModelAuthKinds.All.Contains(kind)).WithMessage("Use oauth_token, api_key or auth_file.");
        RuleFor(x => x).Must(x => AccountKinds.Allowed(x.Provider, AccountKinds.Resolve(x.Provider, x.AuthKind, x.Credential)))
            .When(x => engines.Resolve(x.Provider) is not null && !string.IsNullOrWhiteSpace(x.Credential))
            .WithName("auth_kind").WithMessage("This engine does not support that credential type.");
        RuleFor(x => x.Credential).Must(AccountKinds.ValidAuthFile)
            .When(x => x.Provider == ModelProviders.Codex && AccountKinds.Resolve(x.Provider, x.AuthKind, x.Credential) == ModelAuthKinds.AuthFile)
            .WithMessage("auth.json must be a JSON object with tokens.");
    }
}

internal static class AccountKinds
{
    public static string Resolve(string? provider, string? kind, string? credential) =>
        kind ?? (provider switch
        {
            ModelProviders.ClaudeCode when credential?.StartsWith("sk-ant-oat", StringComparison.Ordinal) == true => ModelAuthKinds.OAuthToken,
            ModelProviders.Codex when credential?.TrimStart().StartsWith('{') == true => ModelAuthKinds.AuthFile,
            _ => ModelAuthKinds.ApiKey,
        });

    public static bool Allowed(string? provider, string kind) => provider switch
    {
        ModelProviders.ClaudeCode => kind is ModelAuthKinds.OAuthToken or ModelAuthKinds.ApiKey,
        ModelProviders.Codex => kind is ModelAuthKinds.AuthFile or ModelAuthKinds.ApiKey,
        _ => kind == ModelAuthKinds.ApiKey,
    };

    public static bool ValidAuthFile(string? credential)
    {
        try
        {
            using var document = System.Text.Json.JsonDocument.Parse(credential ?? string.Empty);
            return document.RootElement.ValueKind == System.Text.Json.JsonValueKind.Object;
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }
}

internal sealed class CreateModelAccountHandler(
    ModelsDbContext db, ICurrentTenant tenant, ICurrentUser user, IPrefixedIdGenerator ids, IModelEngineFactory engines,
    CredentialVault vault, IResourceOwnership ownership, TimeProvider clock, IDefaultAgents defaultAgents,
    ILogger<CreateModelAccountHandler> log)
{
    private static readonly Action<ILogger, string, Exception?> DefaultAgentFailed = LoggerMessage.Define<string>(LogLevel.Warning,
        new EventId(1, nameof(DefaultAgentFailed)), "Default agent for {Provider} was not created; it is created on first use");

    public async Task<ModelAccountResponse> CreateAsync(CreateModelAccountInput input, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        var account = await BuildAsync(engines, ids, vault, tenantId, user.UserId, input.Provider!, input.Label, input.AuthKind, input.Credential!, clock, ct);
        await ownership.CreateAsync(new ResourceRef(ModelPermissions.AccountResource, account.Id),
            ModelPermissions.OwnerRole, async (transaction, token) =>
            {
                db.Database.SetDbConnection(transaction.Connection!);
                await using var enlistment = await db.Database.UseTransactionAsync(transaction, token);
                db.Accounts.Add(account);
                await db.SaveChangesAsync(token);
            }, ct);

        // An account is all a person has to add: the agent that uses it is created for them (never fails the account itself).
        try
        {
            await defaultAgents.EnsureForProviderAsync(Subject.ForUser(tenantId, user.UserId), account.Provider, ct);
        }
        catch (Exception exception) when (exception is not OperationCanceledException)
        {
            DefaultAgentFailed(log, account.Provider, exception);
        }

        return ModelAccountResponse.From(account, user.UserId);
    }

    /// <summary>Builds an encrypted account row (tenant account when <paramref name="tenantId"/> is set, pool account otherwise).</summary>
    internal static async Task<ModelAccount> BuildAsync(IModelEngineFactory engines, IPrefixedIdGenerator ids, CredentialVault vault,
        string? tenantId, string ownerUserId, string provider, string? label, string? authKind, string credential, TimeProvider clock, CancellationToken ct)
    {
        // `claude setup-token` wraps the long token across terminal lines; copying it brings the line breaks along.
        if (provider == ModelProviders.ClaudeCode && string.Concat(credential.Where(c => !char.IsWhiteSpace(c))) is var joined
            && joined.StartsWith("sk-ant-oat", StringComparison.Ordinal))
        {
            credential = joined;
        }

        var engine = engines.Resolve(provider)!;
        if (!await engine.ValidateCredentialAsync(credential, ct))
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["credential"] = ["Invalid credential."] });
        }

        var kind = AccountKinds.Resolve(provider, authKind, credential);
        if (provider == ModelProviders.ClaudeCode && kind == ModelAuthKinds.OAuthToken && !AccountSelection.ClaudeTokenShape(credential))
        {
            throw Problems.Validation(new Dictionary<string, string[]>
            {
                ["credential"] = ["Paste the single-line token printed by `claude setup-token` (it starts with sk-ant-oat). Other values make Claude Code answer \"Not logged in\"."],
            });
        }

        var accountId = ids.Create(ModelAccount.IdPrefix);
        return new ModelAccount
        {
            Id = accountId,
            TenantId = tenantId,
            OwnerUserId = tenantId is null ? null : ownerUserId,
            Provider = engine.Provider,
            Label = string.IsNullOrWhiteSpace(label) ? engine.Provider : label.Trim(),
            AuthKind = kind,
            ProtectedCredential = vault.Protect(tenantId, accountId, credential.Trim()),
            CreatedAt = clock.GetUtcNow(),
        };
    }
}
