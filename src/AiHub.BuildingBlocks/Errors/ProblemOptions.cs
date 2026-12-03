namespace AiHub.BuildingBlocks.Errors;

/// <summary>Settings for problem responses.</summary>
public sealed class ProblemOptions
{
    public const string SectionName = "Problems";

    /// <summary>Base URI of the error type URLs; the code is appended.</summary>
    public string TypeBaseUri { get; set; } = "https://ai.iso.com.az/errors";
}
