using Iso.Access;
using Microsoft.AspNetCore.Diagnostics;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;

namespace AiHub.BuildingBlocks.Errors;

/// <summary>Maps exceptions to RFC 9457 problem responses.</summary>
internal sealed partial class GlobalExceptionHandler(
    IProblemDetailsService problemDetails,
    ILogger<GlobalExceptionHandler> logger) : IExceptionHandler
{
    public async ValueTask<bool> TryHandleAsync(HttpContext httpContext, Exception exception, CancellationToken cancellationToken)
    {
        var problem = exception switch
        {
            StepUpException stepUp => BuildStepUp(httpContext, stepUp),
            ProblemException pe => Build(pe.Status, pe.Code, pe.Title, pe.Detail, pe.Errors, pe.Actions),
            BadHttpRequestException bad => Build(bad.StatusCode, ProblemCodes.BadRequest, "Bad request", bad.Message, null, null),
            _ => null,
        };

        if (problem is null)
        {
            LogUnhandled(exception);
            problem = Build(StatusCodes.Status500InternalServerError, ProblemCodes.Internal,
                "Internal server error", null, null, null);
        }

        httpContext.Response.StatusCode = problem.Status ?? StatusCodes.Status500InternalServerError;
        await problemDetails.TryWriteAsync(new ProblemDetailsContext
        {
            HttpContext = httpContext,
            ProblemDetails = problem,
            Exception = exception,
        });
        // Clients requesting only an event stream may decline a JSON body. The status still handles the error.
        return true;
    }

    private static ProblemDetails BuildStepUp(HttpContext http, StepUpException error)
    {
        http.Response.Headers.CacheControl = "no-store";
        IReadOnlyList<ProblemAction>? actions = error.EnrollmentUrl is { } url
            ? [new ProblemAction("Enable 2FA", "GET", url)]
            : null;
        var problem = Build(error.Status, error.Code, error.Message, null, null, actions);
        if (error.Challenge is { } challenge)
        {
            problem.Extensions["challenge"] = challenge;
            problem.Extensions["expires_in"] = error.ExpiresIn;
            problem.Extensions["provider"] = "totp";
        }

        return problem;
    }

    private static ProblemDetails Build(int status, string code, string title, string? detail,
        IReadOnlyDictionary<string, string[]>? errors, IReadOnlyList<ProblemAction>? actions)
    {
        var problem = new ProblemDetails { Status = status, Title = title, Detail = detail };
        problem.Extensions[ProblemExtensions.Code] = code;
        if (errors is { Count: > 0 })
        {
            problem.Extensions[ProblemExtensions.Errors] = errors;
        }

        if (actions is { Count: > 0 })
        {
            problem.Extensions[ProblemExtensions.Actions] = actions;
        }

        return problem;
    }

    [LoggerMessage(Level = LogLevel.Error, Message = "Unhandled exception")]
    private partial void LogUnhandled(Exception exception);
}
