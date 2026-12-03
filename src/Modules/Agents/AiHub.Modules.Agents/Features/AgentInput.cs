using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using AiHub.Modules.Models.Contracts;
using FluentValidation;

namespace AiHub.Modules.Agents.Features;

internal record AgentInput
{
    internal static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
    };

    public string? Name { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? Description { get; init; }
    public string? Instructions { get; init; }
    public AgentEngine? Engine { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Tools { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string[]? Skills { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public AgentBudget? Budget { get; init; }
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public Dictionary<string, string>? ApprovalPolicy { get; init; }
}

internal sealed record AgentEngine(
    string? Kind,
    string? Provider,
    string? Model,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Effort,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? AccountId);

internal sealed record AgentBudget(
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? MaxCost,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? MaxTurns,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] long? MaxMinutes);

internal sealed class AgentInputValidator : AbstractValidator<AgentInput>
{
    private static readonly string[] Efforts = ["low", "medium", "high", "xhigh", "max"];
    private static readonly string[] Risks = ["read", "write", "deploy", "money", "destroy"];
    private static readonly string[] ApprovalModes = ["auto", "ask", "deny"];

    public AgentInputValidator(IModelEngineFactory engines)
    {
        RuleFor(x => x.Name).NotEmpty();
        RuleFor(x => x.Instructions).NotNull();
        RuleFor(x => x.Engine).NotNull();
        When(x => x.Engine is not null, () =>
        {
            RuleFor(x => x.Engine!.Kind).Must(kind => kind is ModelEngineKinds.Api or ModelEngineKinds.Cli)
                .WithMessage("Choose api or cli.");
            RuleFor(x => x.Engine!.Provider).Must((input, provider) =>
                    input.Engine!.Kind is ModelEngineKinds.Api or ModelEngineKinds.Cli
                        ? engines.Resolve(provider, input.Engine.Kind) is not null
                        : engines.Resolve(provider) is not null)
                .WithMessage("Choose a supported provider for the engine kind.");
            RuleFor(x => x.Engine!.Model).NotEmpty();
            RuleFor(x => x.Engine!.Effort).Must(effort => effort is null || Efforts.Contains(effort, StringComparer.Ordinal))
                .WithMessage("Choose a supported effort.");
            RuleFor(x => x.Engine!.AccountId).Must(id => id is null || !string.IsNullOrWhiteSpace(id))
                .WithMessage("Account ID must be nonblank.");
        });
        RuleForEach(x => x.Tools).NotNull();
        RuleForEach(x => x.Skills).NotNull();
        RuleFor(x => x.Budget!.MaxCost)
            .Must(cost => cost is null || decimal.TryParse(cost, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint,
                CultureInfo.InvariantCulture, out _))
            .When(x => x.Budget is not null)
            .WithMessage("Use a decimal amount in USD.");
        RuleFor(x => x.ApprovalPolicy)
            .Must(policy => policy is null || policy.All(entry =>
                Risks.Contains(entry.Key, StringComparer.Ordinal) && ApprovalModes.Contains(entry.Value, StringComparer.Ordinal)))
            .WithMessage("Choose a supported approval mode for each risk level.");
    }
}
