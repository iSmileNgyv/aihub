using AiHub.Modules.Models.Contracts;

namespace AiHub.Modules.Models;

internal sealed class ModelEngineFactory : IModelEngineFactory
{
    private static readonly Dictionary<string, IModelEngine> Engines = new(StringComparer.Ordinal)
    {
        [ModelProviders.OpenAi] = new ModelEngine(ModelProviders.OpenAi, ModelEngineKinds.Api),
        [ModelProviders.Anthropic] = new ModelEngine(ModelProviders.Anthropic, ModelEngineKinds.Api),
        [ModelProviders.Google] = new ModelEngine(ModelProviders.Google, ModelEngineKinds.Api),
        [ModelProviders.ClaudeCode] = new ModelEngine(ModelProviders.ClaudeCode, ModelEngineKinds.Cli),
        [ModelProviders.Codex] = new ModelEngine(ModelProviders.Codex, ModelEngineKinds.Cli),
        [ModelProviders.Gemini] = new ModelEngine(ModelProviders.Gemini, ModelEngineKinds.Cli),
    };

    public IModelEngine? Resolve(string? provider, string? kind = null) =>
        provider is not null && Engines.TryGetValue(provider, out var engine) && (kind is null || engine.Kind == kind)
            ? engine
            : null;

    private sealed record ModelEngine(string Provider, string Kind) : IModelEngine
    {
        public ValueTask<bool> ValidateCredentialAsync(string credential, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return ValueTask.FromResult(!string.IsNullOrWhiteSpace(credential));
        }
    }
}
