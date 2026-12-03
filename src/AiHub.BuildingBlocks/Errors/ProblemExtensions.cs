using System.Diagnostics;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace AiHub.BuildingBlocks.Errors;

/// <summary>Extension member names of the Problem schema.</summary>
internal static class ProblemExtensions
{
    public const string Code = "code";
    public const string TraceId = "trace_id";
    public const string Errors = "errors";
    public const string Actions = "actions";

    /// <summary>Registers ProblemDetails with the AI Hub shape (<c>type</c>, <c>code</c>, <c>trace_id</c>).</summary>
    public static IServiceCollection AddProblemHandling(this IServiceCollection services)
    {
        services.AddOptions<ProblemOptions>().BindConfiguration(ProblemOptions.SectionName);
        services.AddExceptionHandler<GlobalExceptionHandler>();
        services.AddProblemDetails(o => o.CustomizeProblemDetails = ctx =>
        {
            var options = ctx.HttpContext.RequestServices.GetRequiredService<IOptions<ProblemOptions>>().Value;
            var problem = ctx.ProblemDetails;
            var status = problem.Status ?? ctx.HttpContext.Response.StatusCode;
            problem.Status = status;

            if (!problem.Extensions.TryGetValue(Code, out var code) || code is not string)
            {
                code = ProblemCodes.FromStatus(status);
                problem.Extensions[Code] = code;
            }

            problem.Type = $"{options.TypeBaseUri.TrimEnd('/')}/{code}";
            problem.Instance = null;
            problem.Extensions[TraceId] = Activity.Current?.TraceId.ToString() ?? ctx.HttpContext.TraceIdentifier;
        });

        return services;
    }

    /// <summary>Adds exception handling and problem bodies for bare status codes (401, 404, ...).</summary>
    public static IApplicationBuilder UseProblemHandling(this IApplicationBuilder app)
    {
        app.UseExceptionHandler();
        app.UseStatusCodePages();
        return app;
    }
}
