namespace Iso.Access;

public sealed record Operation(string Code, string Module, string Description,
    bool RequiresStepUpByDefault = false, bool AlwaysRequiresStepUp = false, bool PlatformScoped = false);

public interface IOperationCatalog
{
    IReadOnlyList<Operation> Operations { get; }
}

public interface IAccessStore
{
    Task<bool?> GetStepUpOverrideAsync(string scope, string operation, CancellationToken ct);
    Task<IReadOnlyDictionary<string, bool>> GetStepUpOverridesAsync(string scope, CancellationToken ct);
    Task SetStepUpOverrideAsync(string scope, string operation, bool required, CancellationToken ct);
}

public interface IAccessEvaluator
{
    Task<bool> IsAllowedAsync(string scope, string user, string operation, string? resource, CancellationToken ct);
}

public static class RoleMatrix
{
    public static IEnumerable<string> OperationsFor(IEnumerable<IEnumerable<string>> roles) =>
        roles.SelectMany(operations => operations).Distinct(StringComparer.Ordinal);

    public static string? GrantingRole(IReadOnlyDictionary<string, IReadOnlySet<string>> roles, string operation) =>
        roles.FirstOrDefault(role => role.Value.Contains(operation)).Key;
}

public sealed class OperationPolicy(IOperationCatalog catalog, IAccessStore store)
{
    public async Task<bool> RequiresStepUpAsync(string scope, string code, CancellationToken ct)
    {
        var operation = catalog.Operations.FirstOrDefault(entry => entry.Code == code)
            ?? throw new InvalidOperationException($"Undeclared operation '{code}'.");
        if (operation.AlwaysRequiresStepUp)
        {
            return true;
        }

        return await store.GetStepUpOverrideAsync(operation.PlatformScoped ? string.Empty : scope, code, ct)
            ?? operation.RequiresStepUpByDefault;
    }

    public static bool IsRequired(Operation operation, IReadOnlyDictionary<string, bool> overrides) =>
        operation.AlwaysRequiresStepUp || overrides.GetValueOrDefault(operation.Code, operation.RequiresStepUpByDefault);
}
