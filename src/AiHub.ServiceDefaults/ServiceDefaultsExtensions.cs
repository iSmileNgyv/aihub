using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Diagnostics.HealthChecks;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Npgsql;
using OpenTelemetry;
using OpenTelemetry.Metrics;
using OpenTelemetry.Resources;
using OpenTelemetry.Trace;

namespace AiHub.ServiceDefaults;

/// <summary>Names used by the shared service defaults.</summary>
public static class ServiceDefaultsConstants
{
    public const string OtlpEndpointKey = "OTEL_EXPORTER_OTLP_ENDPOINT";
    public const string ServiceNameKey = "OTEL_SERVICE_NAME";
    public const string WolverineTelemetryName = "Wolverine";
    public const string HealthPath = "/health";
    public const string AlivePath = "/alive";
    public const string LiveTag = "live";
}

/// <summary>Shared defaults: OpenTelemetry (traces, metrics, logs), health checks, service discovery, HTTP resilience.</summary>
public static class ServiceDefaultsExtensions
{
    public static TBuilder AddServiceDefaults<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        ArgumentNullException.ThrowIfNull(builder);

        builder.ConfigureOpenTelemetry();
        builder.Services.AddHealthChecks()
            .AddCheck("self", () => HealthCheckResult.Healthy(), [ServiceDefaultsConstants.LiveTag]);
        builder.Services.AddServiceDiscovery();
        builder.Services.ConfigureHttpClientDefaults(http =>
        {
            http.AddStandardResilienceHandler();
            http.AddServiceDiscovery();
        });

        return builder;
    }

    public static TBuilder ConfigureOpenTelemetry<TBuilder>(this TBuilder builder) where TBuilder : IHostApplicationBuilder
    {
        if (!builder.Environment.IsDevelopment())
        {
            // Structured (JSON) console logs outside development.
            builder.Logging.ClearProviders();
            builder.Logging.AddJsonConsole();
        }

        builder.Logging.AddOpenTelemetry(logging =>
        {
            logging.IncludeFormattedMessage = true;
            logging.IncludeScopes = true;
        });

        var otel = builder.Services.AddOpenTelemetry()
            .WithMetrics(metrics => metrics
                .AddAspNetCoreInstrumentation()
                .AddHttpClientInstrumentation()
                .AddRuntimeInstrumentation()
                .AddNpgsqlInstrumentation()
                .AddMeter(ServiceDefaultsConstants.WolverineTelemetryName))
            .WithTracing(tracing => tracing
                .AddSource(builder.Environment.ApplicationName)
                .AddSource(ServiceDefaultsConstants.WolverineTelemetryName)
                .AddAspNetCoreInstrumentation(o => o.Filter = ctx =>
                    !ctx.Request.Path.StartsWithSegments(ServiceDefaultsConstants.HealthPath)
                    && !ctx.Request.Path.StartsWithSegments(ServiceDefaultsConstants.AlivePath))
                .AddHttpClientInstrumentation()
                .AddNpgsql());

        if (string.IsNullOrWhiteSpace(builder.Configuration[ServiceDefaultsConstants.ServiceNameKey]))
        {
            otel.ConfigureResource(r => r.AddService(builder.Environment.ApplicationName));
        }

        // The exporter is opt-in: enabled only when an OTLP endpoint is configured (env or config).
        if (!string.IsNullOrWhiteSpace(builder.Configuration[ServiceDefaultsConstants.OtlpEndpointKey]))
        {
            otel.UseOtlpExporter();
        }

        return builder;
    }

    /// <summary>Maps <c>/health</c> (readiness) and <c>/alive</c> (liveness) anonymously.</summary>
    public static WebApplication MapDefaultEndpoints(this WebApplication app)
    {
        ArgumentNullException.ThrowIfNull(app);

        app.MapHealthChecks(ServiceDefaultsConstants.HealthPath).AllowAnonymous();
        app.MapHealthChecks(ServiceDefaultsConstants.AlivePath, new HealthCheckOptions
        {
            Predicate = r => r.Tags.Contains(ServiceDefaultsConstants.LiveTag),
        }).AllowAnonymous();
        return app;
    }
}
