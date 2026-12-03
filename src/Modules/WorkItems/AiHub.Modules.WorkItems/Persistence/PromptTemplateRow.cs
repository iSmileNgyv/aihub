namespace AiHub.Modules.WorkItems.Persistence;

internal sealed class PromptTemplateRow
{
    public required string Id { get; init; }
    public required string TenantId { get; init; }
    public required string OwnerId { get; init; }
    public string Name { get; set; } = string.Empty;
    public string Prompt { get; set; } = string.Empty;
    public string Mode { get; set; } = string.Empty;
    public string? ProjectId { get; set; }
}
