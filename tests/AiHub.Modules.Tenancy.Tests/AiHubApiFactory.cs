using Microsoft.AspNetCore.Http;
using System.Text.Json;
using System.Net.Http.Json;
using Iso.Access;
using AiHub.BuildingBlocks.Authorization;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.IdentityModel.Protocols;
using Microsoft.IdentityModel.Protocols.OpenIdConnect;
using Testcontainers.PostgreSql;

namespace AiHub.Modules.Tenancy.Tests;

/// <summary>Shares one Postgres container and host across all API test classes.</summary>
[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class SharedApiHost : ICollectionFixture<AiHubApiFactory>
{
    public const string Name = "api";
}

/// <summary>Runs the real host against a throwaway Postgres container with a test token signer.</summary>
public class AiHubApiFactory : WebApplicationFactory<Program>, IAsyncLifetime
{
    private readonly PostgreSqlContainer postgres = new PostgreSqlBuilder("postgres:17-alpine").Build();

    public async Task InitializeAsync()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(2));
        await postgres.StartAsync(timeout.Token);
    }

    public new async Task DisposeAsync()
    {
        await base.DisposeAsync();
        await postgres.DisposeAsync();
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        builder.UseEnvironment("Testing");
        // Test hosts use immutable configuration. Native file watching can hang in restricted environments.
        builder.UseSetting("hostBuilder:reloadConfigOnChange", "false");
        builder.UseSetting("ConnectionStrings:aihub", postgres.GetConnectionString());
        builder.UseSetting("Authentication:Authority", TestJwt.Issuer);
        builder.UseSetting("Authentication:Audience", TestJwt.Audience);
        builder.UseSetting("Authentication:RequireHttpsMetadata", "false");
        builder.UseSetting("Database:MigrateOnStartup", "true");
        builder.UseSetting("AiHub:Roles", "Api,Worker");
        builder.UseSetting("Tasks:UseFakeExecutor", "true");
        builder.UseSetting("Runners:EnableDevDispatch", "true");
        builder.UseSetting("Tasks:FakeStepDelayMs", "500");
        builder.UseSetting("Platform:AdminUserIds:0", PlatformAdminSubject);

        builder.ConfigureTestServices(services =>
        {
            services.AddSingleton<IDataProtectionProvider, EphemeralDataProtectionProvider>();
            services.AddSingleton(TestAuthorization.Manifest);
            services.AddSingleton<IStepUpVerifier, TestStepUpVerifier>();
            services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options =>
            {
                // Trust the test key instead of discovering Keycloak's metadata.
                options.ConfigurationManager = new StaticConfigurationManager<OpenIdConnectConfiguration>(
                    new OpenIdConnectConfiguration { Issuer = TestJwt.Issuer });
                options.TokenValidationParameters.IssuerSigningKey = TestJwt.Key;
            });
        });
    }

    public const string PlatformAdminSubject = "platform-admin";

    public HttpClient CreateAuthenticatedClient(string subject, string? email = null, string? name = null, string? locale = null, bool autoStepUp = true)
    {
        var client = autoStepUp ? CreateDefaultClient(new TestStepUpHandler()) : CreateClient();
        client.DefaultRequestHeaders.Authorization =
            new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", TestJwt.Create(subject, email, name, locale));
        return client;
    }
}

/// <summary>A fake module that declares a resource type, so grants can be tested before real resource modules exist.</summary>
internal static class TestAuthorization
{
    public static readonly PermissionKey Read = new("test.projects.read");
    public static readonly PermissionKey Edit = new("test.projects.edit");
    public const string ProjectType = "test_project";

    public static ModuleAuthorizationManifest Manifest { get; } = new(
        "test",
        [
            new(Read, "Read projects", RoleSet.Everyone),
            new(Edit, "Edit projects", RoleSet.Collaborators),
        ],
        [
            new(ProjectType, "viewer", [Read]),
            new(ProjectType, "editor", [Read, Edit]),
            new(ProjectType, "owner",
                [Read, Edit, AiHub.Modules.Tenancy.Contracts.TenancyPermissions.Grants.Read, AiHub.Modules.Tenancy.Contracts.TenancyPermissions.Grants.Manage]),
        ]);
}

internal sealed class TestStepUpVerifier : IStepUpVerifier
{
    internal const string Code = "123456";
    public string EnrollmentUrl => "https://identity.example.test/realms/iso/account";

    public Task<TotpResult> CheckAsync(HttpContext http, string? code, CancellationToken ct) =>
        Task.FromResult(code is null or Code ? TotpResult.Valid : TotpResult.Invalid);
}

// Authorization tests use their own token issuer. Automatically answer the real API challenge
// with the fixture's OTP unless the test explicitly opts out to inspect the handshake.
internal sealed class TestStepUpHandler : DelegatingHandler
{
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var response = await base.SendAsync(request, cancellationToken);
        if ((int)response.StatusCode != 428)
        {
            return response;
        }

        var problem = await response.Content.ReadFromJsonAsync<JsonElement>(cancellationToken);
        using var retry = new HttpRequestMessage(request.Method, request.RequestUri);
        foreach (var (name, values) in request.Headers)
        {
            retry.Headers.TryAddWithoutValidation(name, values);
        }

        if (request.Content is { } content)
        {
            retry.Content = new ByteArrayContent(await content.ReadAsByteArrayAsync(cancellationToken));
            foreach (var (name, values) in content.Headers)
            {
                retry.Content.Headers.TryAddWithoutValidation(name, values);
            }
        }

        retry.Headers.Add(StepUp.ChallengeHeader, problem.GetProperty("challenge").GetString());
        retry.Headers.Add(StepUp.CodeHeader, TestStepUpVerifier.Code);
        response.Dispose();
        return await base.SendAsync(retry, cancellationToken);
    }
}
