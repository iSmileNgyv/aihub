using System.Reflection;

namespace AiHub.ArchitectureTests;

/// <summary>Discovers the solution's assemblies by naming convention, so new modules are covered automatically.</summary>
internal static class Solution
{
    private const string ModulePrefix = "AiHub.Modules.";
    private const string ContractsSuffix = ".Contracts";
    private const string TestsSuffix = ".Tests";

    public static readonly Assembly BuildingBlocks = typeof(AiHub.BuildingBlocks.BuildingBlocksExtensions).Assembly;

    /// <summary>All module assemblies: the implementation and the public contracts.</summary>
    private static readonly Lazy<IReadOnlyList<Assembly>> AllModuleAssemblies = new(() =>
    {
        var assemblies = Directory.GetFiles(AppContext.BaseDirectory, ModulePrefix + "*.dll")
            .Select(path => Path.GetFileNameWithoutExtension(path))
            .ToHashSet(StringComparer.Ordinal);
        return assemblies
            .Where(name => !name.EndsWith(TestsSuffix, StringComparison.Ordinal) || assemblies.Contains(name + ContractsSuffix))
            .Select(name => Assembly.Load(name))
            .ToList();
    });

    public static IEnumerable<Assembly> Implementations =>
        AllModuleAssemblies.Value.Where(a => !IsContracts(a.GetName().Name!));

    public static IEnumerable<Assembly> Contracts =>
        AllModuleAssemblies.Value.Where(a => IsContracts(a.GetName().Name!));

    public static bool IsContracts(string assemblyName) => assemblyName.EndsWith(ContractsSuffix, StringComparison.Ordinal);

    public static bool IsModuleAssembly(string assemblyName) => assemblyName.StartsWith(ModulePrefix, StringComparison.Ordinal);

    /// <summary>"AiHub.Modules.Tenancy" -> "Tenancy".</summary>
    public static string ModuleName(Assembly implementation) => implementation.GetName().Name![ModulePrefix.Length..];

    public static IEnumerable<string> ModuleReferences(Assembly assembly) =>
        assembly.GetReferencedAssemblies().Select(a => a.Name!).Where(IsModuleAssembly);
}
