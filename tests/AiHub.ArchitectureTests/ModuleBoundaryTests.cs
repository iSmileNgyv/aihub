using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace AiHub.ArchitectureTests;

public sealed class ModuleBoundaryTests
{
    [Fact]
    public void At_least_one_module_is_discovered()
    {
        Assert.NotEmpty(Solution.Implementations);
        Assert.Equal(Solution.Implementations.Count(), Solution.Contracts.Count());
    }

    [Fact]
    public void Modules_reference_other_modules_only_through_their_contracts()
    {
        foreach (var module in Solution.Implementations)
        {
            var own = module.GetName().Name!;
            var illegal = Solution.ModuleReferences(module)
                .Where(name => name != own && !Solution.IsContracts(name))
                .ToList();

            Assert.True(illegal.Count == 0, $"{own} references module internals: {string.Join(", ", illegal)}");
        }
    }

    [Fact]
    public void Module_types_do_not_depend_on_other_modules_namespaces()
    {
        var implementationNamespaces = Solution.Implementations.Select(a => a.GetName().Name!).ToArray();
        var contractNamespaces = Solution.Contracts.Select(a => a.GetName().Name!).ToArray();
        foreach (var module in Solution.Implementations)
        {
            var own = module.GetName().Name!;
            using var stream = File.OpenRead(module.Location);
            using var pe = new PEReader(stream);
            var metadata = pe.GetMetadataReader();

            var illegal = metadata.TypeReferences.Select(metadata.GetTypeReference)
                .Select(reference => metadata.GetString(reference.Namespace))
                .Distinct(StringComparer.Ordinal)
                .Where(ns => implementationNamespaces.Any(other => other != own && IsWithin(ns, other))
                             && !contractNamespaces.Any(contract => IsWithin(ns, contract)))
                .ToArray();

            Assert.True(illegal.Length == 0, $"{own} depends on another module: {string.Join(", ", illegal)}");
        }
    }

    [Fact]
    public void Contracts_do_not_reference_implementations_or_infrastructure()
    {
        string[] forbidden = ["Microsoft.EntityFrameworkCore", "Wolverine", "Npgsql", "AiHub.Host"];
        foreach (var contracts in Solution.Contracts)
        {
            var name = contracts.GetName().Name!;
            var references = contracts.GetReferencedAssemblies().Select(a => a.Name!).ToList();
            var illegal = references.Where(r =>
                    (Solution.IsModuleAssembly(r) && r != name && !Solution.IsContracts(r))
                    || forbidden.Any(f => r.StartsWith(f, StringComparison.Ordinal)))
                .ToList();

            Assert.True(illegal.Count == 0, $"{name} has illegal references: {string.Join(", ", illegal)}");
        }
    }

    [Fact]
    public void Building_blocks_do_not_depend_on_modules_or_host()
    {
        var illegal = Solution.BuildingBlocks.GetReferencedAssemblies()
            .Select(a => a.Name!)
            .Where(n => Solution.IsModuleAssembly(n) || n == "AiHub.Host")
            .ToList();

        Assert.True(illegal.Count == 0, $"BuildingBlocks references: {string.Join(", ", illegal)}");
    }

    private static bool IsWithin(string ns, string root) =>
        ns == root || ns.StartsWith(root + ".", StringComparison.Ordinal);
}
