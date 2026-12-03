using AiHub.BuildingBlocks.Idempotency;
using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using Microsoft.Extensions.Hosting;
using AiHub.BuildingBlocks.Errors;
using AiHub.BuildingBlocks.Authorization;
using AiHub.BuildingBlocks.Http;
using AiHub.BuildingBlocks.Identity;
using AiHub.BuildingBlocks.Ids;
using AiHub.BuildingBlocks.Modules;
using AiHub.Modules.Models.Contracts;
using AiHub.Modules.Models.Features.CreateModelAccount;
using AiHub.Modules.Models.Persistence;
using AiHub.Modules.Tenancy.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace AiHub.Modules.Models.Features.ModelAccountLogins;

/// <summary>Device-code / OAuth login for an agent engine: start, poll for url + code, (claude) send the pasted code, cancel.</summary>
internal sealed class ModelAccountLoginsEndpoints : IEndpoint
{
    public void Map(IEndpointRouteBuilder routes)
    {
        routes.MapPost(ModelAccountRoutes.Logins, async (StartLoginInput input, ModelAccountLoginsHandler h, CancellationToken ct) =>
                TypedResults.Accepted((string?)null, await h.StartAsync(input, ct)))
            .RequirePermission(ModelPermissions.Create).WithoutIdempotency().WithName("postModelAccountLogins").WithTags(ModelsModule.Tag);
        routes.MapGet(ModelAccountRoutes.Logins + "/{login_id}", async (string login_id, ModelAccountLoginsHandler h, CancellationToken ct) =>
                TypedResults.Ok(await h.GetAsync(login_id, ct)))
            .RequirePermission(ModelPermissions.Create).WithName("getModelAccountLogins").WithTags(ModelsModule.Tag);
        routes.MapGet(ModelAccountRoutes.Logins + "/{login_id}/events", async (string login_id, ModelAccountLoginsHandler h, HttpContext http, CancellationToken ct) =>
            {
                var session = await h.FindAsync(login_id, ct);
                http.Response.Headers.CacheControl = "no-store";
                return TypedResults.ServerSentEvents(h.StreamAsync(session, ct));
            })
            .RequirePermission(ModelPermissions.Create).WithName("streamModelAccountLogin").WithTags(ModelsModule.Tag);
        routes.MapPost(ModelAccountRoutes.Logins + "/{login_id}/code", async (string login_id, LoginCodeInput input, ModelAccountLoginsHandler h, CancellationToken ct) =>
                TypedResults.Ok(await h.SendCodeAsync(login_id, input, ct)))
            .RequirePermission(ModelPermissions.Create).WithoutIdempotency().WithName("postModelAccountLoginCode").WithTags(ModelsModule.Tag);
        routes.MapDelete(ModelAccountRoutes.Logins + "/{login_id}", async (string login_id, ModelAccountLoginsHandler h, CancellationToken ct) =>
            {
                await h.CancelAsync(login_id, ct);
                return TypedResults.NoContent();
            })
            .RequirePermission(ModelPermissions.Create).WithoutIdempotency().WithName("deleteModelAccountLogins").WithTags(ModelsModule.Tag);
    }
}

internal sealed class StartLoginInput
{
    public string? Provider { get; init; }
    public string? Label { get; init; }
}

internal sealed class LoginCodeInput
{
    public string? Code { get; init; }
}

internal sealed record LoginResponse(string Id, string Provider, string Status, string? Url, string? Code, bool NeedsCode, string? AccountId, string? Error);

internal sealed class LoginSession(string id, string tenantId, string userId, string provider, string? label, IAgentLoginProcess process, DateTimeOffset startedAt)
{
    public string Id { get; } = id;
    public string TenantId { get; } = tenantId;
    public string UserId { get; } = userId;
    public string Provider { get; } = provider;
    public string? Label { get; } = label;
    public IAgentLoginProcess? Process { get; set; } = process;
    public DateTimeOffset StartedAt { get; } = startedAt;
    public string? AccountId { get; set; }
    public string? Error { get; set; }
    public string? Url { get; set; }
    public string? Code { get; set; }
    public string Status { get; set; } = "starting";
    public bool IsPending => Status is "starting" or "waiting_for_user";
    public SemaphoreSlim Gate { get; } = new(1, 1);
}

/// <summary>In-memory login sessions (one API instance; the production station-job variant is tracked in QUESTIONS.md).</summary>
internal sealed class LoginSessions
{
    public ConcurrentDictionary<string, LoginSession> All { get; } = new(StringComparer.Ordinal);

    public async Task RemoveAsync(LoginSession session, CancellationToken ct)
    {
        await session.Gate.WaitAsync(ct);
        try
        {
            All.TryRemove(session.Id, out _);
            await ModelAccountLoginsHandler.EndAsync(session);
        }
        finally
        {
            session.Gate.Release();
        }
    }
}

internal sealed class LoginSessionCleanup(LoginSessions sessions, TimeProvider clock) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(30), clock);
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            foreach (var session in sessions.All.Values)
            {
                if (clock.GetUtcNow() - session.StartedAt > ModelAccountLoginsHandler.Lifetime)
                {
                    await sessions.RemoveAsync(session, stoppingToken);
                }
            }
        }
    }

    public override async Task StopAsync(CancellationToken cancellationToken)
    {
        await base.StopAsync(cancellationToken);
        foreach (var session in sessions.All.Values)
        {
            await sessions.RemoveAsync(session, cancellationToken);
        }
    }
}

internal sealed class ModelAccountLoginsHandler(
    LoginSessions sessions, IAgentLoginLauncher launcher, ICurrentTenant tenant, ICurrentUser user, IPrefixedIdGenerator ids,
    ModelsDbContext db, IModelEngineFactory engines, CredentialVault vault, IResourceOwnership ownership, TimeProvider clock)
{
    internal static readonly TimeSpan Lifetime = TimeSpan.FromMinutes(20);

    public async Task<LoginResponse> StartAsync(StartLoginInput input, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        if (input.Provider is not (ModelProviders.Codex or ModelProviders.ClaudeCode))
        {
            throw Problems.Validation(new Dictionary<string, string[]> { ["provider"] = ["Login is available for codex and claude-code. Use an API key for other engines."] });
        }

        if (!launcher.Enabled)
        {
            throw Problems.Conflict("login_unavailable", "Login is not available", "CLI login is not enabled on this server. Paste a token instead.");
        }

        foreach (var old in sessions.All.Values.Where(x => x.UserId == user.UserId && x.TenantId == tenantId))
        {
            await sessions.RemoveAsync(old, ct);
        }

        IAgentLoginProcess process;
        try
        {
            process = launcher.Start(input.Provider);
        }
        catch (Win32Exception)
        {
            throw Problems.Conflict("login_unavailable", "Login is not available", "The CLI could not start. Paste a token instead.");
        }

        var session = new LoginSession(ids.Create("mlg"), tenantId, user.UserId, input.Provider, input.Label, process, clock.GetUtcNow());
        sessions.All[session.Id] = session;
        return await ReadAsync(session, ct);
    }

    public async Task<LoginResponse> GetAsync(string id, CancellationToken ct) => await ReadAsync(await FindAsync(id, ct), ct);

    public async IAsyncEnumerable<LoginResponse> StreamAsync(LoginSession session, [EnumeratorCancellation] CancellationToken ct)
    {
        LoginResponse? previous = null;
        while (true)
        {
            var update = await ReadAsync(session, ct);
            if (update != previous)
            {
                yield return update;
                previous = update;
            }

            if (!session.IsPending)
            {
                yield break;
            }

            await Task.Delay(TimeSpan.FromMilliseconds(500), clock, ct);
        }
    }

    public async Task<LoginResponse> SendCodeAsync(string id, LoginCodeInput input, CancellationToken ct)
    {
        var session = await FindAsync(id, ct);
        var code = input.Code?.Trim();
        await session.Gate.WaitAsync(ct);
        try
        {
            if (string.IsNullOrEmpty(code) || code.Length > 1024 || code.Any(char.IsControl)
                || session.Provider != ModelProviders.ClaudeCode || session.Status != "waiting_for_user" || session.Process is null)
            {
                throw Problems.Validation(new Dictionary<string, string[]> { ["code"] = ["Enter the code requested by this login."] });
            }

            await session.Process.WriteAsync(code + "\r", ct);
        }
        finally
        {
            session.Gate.Release();
        }

        return await ReadAsync(session, ct);
    }

    public async Task CancelAsync(string id, CancellationToken ct) =>
        await sessions.RemoveAsync(await FindAsync(id, ct), ct);

    public async Task<LoginSession> FindAsync(string id, CancellationToken ct)
    {
        var tenantId = (await tenant.GetAsync(ct)).TenantId;
        return sessions.All.TryGetValue(id, out var session) && session.UserId == user.UserId && session.TenantId == tenantId
            ? session
            : throw Problems.NotFound("Login not found");
    }

    private async Task<LoginResponse> ReadAsync(LoginSession session, CancellationToken ct)
    {
        await session.Gate.WaitAsync(ct);
        try
        {
            if (session.Process is { } process)
            {
                var raw = process.Output;
                session.Url ??= LoginOutput.FindUrl(raw);
                session.Code ??= session.Provider == ModelProviders.Codex ? LoginOutput.FindDeviceCode(raw) : null;
                if (session.Url is not null && session.Status == "starting")
                {
                    session.Status = "waiting_for_user";
                }

                if (process.Exited)
                {
                    await FinishAsync(session, process, ct);
                }
                else if (clock.GetUtcNow() - session.StartedAt > Lifetime)
                {
                    session.Status = "failed";
                    session.Error = "The login timed out.";
                    await EndAsync(session);
                }
            }

            return new(session.Id, session.Provider, session.Status, session.Url, session.Code,
                session.Provider == ModelProviders.ClaudeCode && session.Status == "waiting_for_user", session.AccountId, session.Error);
        }
        finally
        {
            session.Gate.Release();
        }
    }

    private async Task FinishAsync(LoginSession session, IAgentLoginProcess process, CancellationToken ct)
    {
        var credential = process.Credential;
        if (string.IsNullOrWhiteSpace(credential))
        {
            session.Status = "failed";
            session.Error = "The login did not finish. Try again or paste a token.";
        }
        else
        {
            var kind = session.Provider == ModelProviders.Codex ? ModelAuthKinds.AuthFile : ModelAuthKinds.OAuthToken;
            var account = await CreateModelAccountHandler.BuildAsync(engines, ids, vault, session.TenantId, session.UserId, session.Provider, session.Label, kind, credential, clock, ct);
            await ownership.CreateAsync(new ResourceRef(ModelPermissions.AccountResource, account.Id), ModelPermissions.OwnerRole,
                async (transaction, token) =>
                {
                    db.Database.SetDbConnection(transaction.Connection!);
                    await using var enlistment = await db.Database.UseTransactionAsync(transaction, token);
                    db.Accounts.Add(account);
                    await db.SaveChangesAsync(token);
                }, ct);
            session.AccountId = account.Id;
            session.Status = "completed";
        }

        await EndAsync(session);
    }

    internal static async Task EndAsync(LoginSession session)
    {
        if (session.Process is { } process)
        {
            session.Process = null;
            await process.DisposeAsync();
        }

        session.Url = null;
        session.Code = null;
        if (session.IsPending)
        {
            session.Status = "cancelled";
        }
    }
}
