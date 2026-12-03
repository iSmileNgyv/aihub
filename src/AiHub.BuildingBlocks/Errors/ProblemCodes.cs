using Microsoft.AspNetCore.Http;

namespace AiHub.BuildingBlocks.Errors;

/// <summary>Stable machine-readable error codes.</summary>
public static class ProblemCodes
{
    public const string BadRequest = "bad_request";
    public const string Unauthorized = "unauthorized";
    public const string Forbidden = "forbidden";
    public const string NotFound = "not_found";
    public const string Conflict = "conflict";
    public const string ValidationFailed = "validation_failed";
    public const string Internal = "internal_error";
    public const string IdempotencyKeyInvalid = "idempotency_key_invalid";
    public const string IdempotencyKeyReused = "idempotency_key_reused";
    public const string IdempotencyInProgress = "idempotency_in_progress";
    public const string TenantInvalid = "tenant_invalid";
    public const string TenantRequired = "tenant_required";

    /// <summary>Fallback code derived from the HTTP status when none was set explicitly.</summary>
    public static string FromStatus(int status) => status switch
    {
        StatusCodes.Status400BadRequest => BadRequest,
        StatusCodes.Status401Unauthorized => Unauthorized,
        StatusCodes.Status403Forbidden => Forbidden,
        StatusCodes.Status404NotFound => NotFound,
        StatusCodes.Status409Conflict => Conflict,
        StatusCodes.Status422UnprocessableEntity => ValidationFailed,
        _ => status >= 500 ? Internal : BadRequest,
    };
}

/// <summary>Factory helpers for common problems.</summary>
public static class Problems
{
    public static ProblemException NotFound(string title, string? detail = null) =>
        new(StatusCodes.Status404NotFound, ProblemCodes.NotFound, title, detail);

    public static ProblemException Conflict(string code, string title, string? detail = null) =>
        new(StatusCodes.Status409Conflict, code, title, detail);

    /// <summary>403 with the standard way out: ask a tenant owner for the permission.</summary>
    public static ProblemException Forbidden(string title, string? detail = null) =>
        new(StatusCodes.Status403Forbidden, ProblemCodes.Forbidden, title, detail,
            actions: [new ProblemAction("Ask a tenant owner for this permission")]);

    public static ProblemException BadRequest(string code, string title, string? detail = null) =>
        new(StatusCodes.Status400BadRequest, code, title, detail);

    public static ProblemException Validation(IReadOnlyDictionary<string, string[]> errors) =>
        new(StatusCodes.Status422UnprocessableEntity, ProblemCodes.ValidationFailed,
            "Validation failed", "One or more fields are invalid.", errors);
}
