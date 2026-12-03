using AiHub.Modules.Projects;
using AiHub.Host.Notifications;
using Iso.Access;
using AiHub.BuildingBlocks.Notifications;
using AiHub.BuildingBlocks;
using AiHub.BuildingBlocks.Http;
using AiHub.Host;
using AiHub.Host.Administration;
using AiHub.Modules.Runners;
using AiHub.Modules.Tasks;
using AiHub.Modules.Tests;
using AiHub.Modules.WorkItems;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using AiHub.ServiceDefaults;
using Scalar.AspNetCore;
using System.Text.Json;
using System.Text.Json.Serialization;
using Wolverine;
using Wolverine.EntityFrameworkCore;
using Wolverine.Postgresql;

var isMaintenance = args.FirstOrDefault() == PlatformAdminCommand.Name;
var builder = WebApplication.CreateBuilder(isMaintenance ? [] : args);

var hostOptions = builder.Configuration.GetSection(AiHubOptions.SectionName).Get<AiHubOptions>() ?? new AiHubOptions();
var databaseOptions = builder.Configuration.GetSection(DatabaseOptions.SectionName).Get<DatabaseOptions>() ?? new DatabaseOptions();
var runsApi = hostOptions.Roles.HasFlag(HostRoles.Api);
var connectionString = builder.Configuration.GetConnectionString(ConnectionNames.Database)
    ?? throw new InvalidOperationException($"Connection string '{ConnectionNames.Database}' is missing.");

builder.AddServiceDefaults();
builder.Services.AddBuildingBlocks(builder.Configuration);
builder.Services.AddTransient<IAssemblyGenerator, WolverineAssemblyGenerator>();

// Messaging: Wolverine with Postgres persistence (transactional outbox/inbox).
builder.Host.UseWolverine(options =>
{
    options.PersistMessagesWithPostgresql(connectionString, Messaging.Schema);
    options.UseEntityFrameworkCoreTransactions();
    // Module DbContexts and handler dependencies are assembly-internal.
    options.ServiceLocationPolicy = ServiceLocationPolicy.AllowedButWarn;
    options.Policies.AutoApplyTransactions();
});

foreach (var module in AppModules.All)
{
    module.ConfigureServices(builder.Services, builder.Configuration);
}

if (runsApi)
{
    builder.Services.AddAiHubAuth();
    builder.Services.Configure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, jwt =>
    {
        jwt.Events.OnMessageReceived = context =>
        {
            if ((RealtimeRoutes.IsUserHub(context.HttpContext.Request.Path)
                 || context.HttpContext.Request.Path.StartsWithSegments(RealtimeRoutes.Runners))
                && context.Request.Query.TryGetValue(RealtimeRoutes.AccessTokenQuery, out var token))
            {
                context.Token = token.ToString();
            }

            return Task.CompletedTask;
        };
    });
    builder.Services.AddOpenApi();
    var corsOptions = builder.Configuration.GetSection(CorsOptions.SectionName).Get<CorsOptions>() ?? new CorsOptions();
    builder.Services.AddCors(cors => cors.AddPolicy(CorsOptions.PolicyName, policy => policy
        .WithOrigins(corsOptions.AllowedOrigins)
        .AllowCredentials()
        .AllowAnyHeader()
        .AllowAnyMethod()));
    builder.Services.ConfigureHttpJsonOptions(json =>
    {
        // Public API contract: snake_case properties and lower-case enum names.
        json.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower;
        json.SerializerOptions.Converters.Add(new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseLower));
    });
}

var notifications = builder.Configuration.GetSection("Notifications").Get<NotificationOptions>() ?? new NotificationOptions();
if (notifications.Enabled)
{
    notifications.TokenUrl ??= builder.Configuration["Authentication:Authority"]?.TrimEnd('/') + "/protocol/openid-connect/token";
    builder.Services.AddSingleton(notifications);
    builder.Services.AddSingleton<NotificationStore>();
    builder.Services.AddSingleton<NotificationClient>();
    builder.Services.AddScoped<InboundTaskFiles>();
    builder.Services.AddScoped<NotificationCallbacks>();
    builder.Services.AddSingleton<INotificationResults, NotificationResults>();
    builder.Services.AddHttpClient(nameof(NotificationClient), client => client.Timeout = TimeSpan.FromSeconds(10))
        .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false })
        .RemoveAllLoggers();
    if (hostOptions.Roles.HasFlag(HostRoles.Worker)) builder.Services.AddHostedService<NotificationWorker>();
}

if (isMaintenance)
    builder.Logging.ClearProviders();
var app = builder.Build();

if (isMaintenance)
{
    Environment.ExitCode = await PlatformAdminCommand.RunAsync(app.Services, args[1..], CancellationToken.None);
    await app.DisposeAsync();
    return;
}

if (databaseOptions.MigrateOnStartup)
{
    await app.Services.InitializePlatformAsync(CancellationToken.None);
    foreach (var module in AppModules.All)
    {
        await module.MigrateAsync(app.Services, CancellationToken.None);
    }
}

if (notifications.Enabled)
    await app.Services.GetRequiredService<NotificationStore>().InitializeAsync(CancellationToken.None);

app.MapDefaultEndpoints();

if (runsApi)
{
    ProjectsModule.UsePreviewGateway(app);
    app.UseProblemResponses();
    app.UseCors(CorsOptions.PolicyName);
    app.UseWebSockets();
    app.UseAuthentication();
    app.UseAuthorization();
    app.UseStepUpRequestBuffering();
    app.UseIdempotency();

    if (app.Environment.IsDevelopment() || app.Configuration.GetValue<bool>("OpenApi:Enabled"))
        app.MapOpenApi().AllowAnonymous();

    if (app.Environment.IsDevelopment())
        app.MapScalarApiReference().AllowAnonymous();

    var v1 = app.MapGroup(ApiRoutes.V1);
    foreach (var module in AppModules.All)
    {
        module.MapEndpoints(v1);
    }

    if (notifications.Enabled)
    {
        app.MapPost("/integrations/notifications/callback",
            (HttpContext http, NotificationCallbacks callbacks, CancellationToken ct) => callbacks.ReceiveAsync(http, ct))
            .AllowAnonymous();
        app.MapGet("/integrations/notifications/task-files/{id}",
            (HttpContext http, InboundTaskFiles files, string id, long expires, string signature, CancellationToken ct) =>
                files.DownloadByTokenAsync(http, id, expires, signature, ct)).AllowAnonymous();
    }

    TasksModule.MapRealtime(app);
    TestsModule.MapTransport(app);
    WorkItemsModule.MapRealtime(app);
    RunnersModule.MapGateway(app);
}

await app.RunAsync();

/// <summary>Entry point marker for <c>WebApplicationFactory</c>.</summary>
public partial class Program;
