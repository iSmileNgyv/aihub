namespace AiHub.BuildingBlocks.Errors;

/// <summary>An expected failure that maps to an RFC 9457 problem response.</summary>
public sealed class ProblemException : Exception
{
    public ProblemException(int status, string code, string title, string? detail = null,
        IReadOnlyDictionary<string, string[]>? errors = null, IReadOnlyList<ProblemAction>? actions = null)
        : base(detail ?? title)
    {
        Status = status;
        Code = code;
        Title = title;
        Detail = detail;
        Errors = errors;
        Actions = actions;
    }

    public int Status { get; }
    public string Code { get; }
    public string Title { get; }
    public string? Detail { get; }
    public IReadOnlyDictionary<string, string[]>? Errors { get; }
    public IReadOnlyList<ProblemAction>? Actions { get; }
}

/// <summary>A way out of the error the user can take themselves (OpenAPI <c>Problem.actions</c>).</summary>
public sealed record ProblemAction(
    string Label,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Method = null,
    [property: System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)] string? Href = null);
