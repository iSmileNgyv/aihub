using NetArchTest.Rules;

namespace AiHub.ArchitectureTests;

public sealed class EncapsulationTests
{
    [Fact]
    public void Module_implementations_expose_only_their_entry_point()
    {
        foreach (var module in Solution.Implementations)
        {
            var entryPoint = Solution.ModuleName(module) + "Module";
            var exposed = module.GetExportedTypes().Select(t => t.Name).Where(n => n != entryPoint).ToList();

            Assert.True(exposed.Count == 0,
                $"{module.GetName().Name} must keep everything internal except {entryPoint}; public: {string.Join(", ", exposed)}");
            Assert.Contains(module.GetExportedTypes(), t => t.Name == entryPoint);
        }
    }

    [Fact]
    public void There_is_no_repository_layer()
    {
        var assemblies = Solution.Implementations.Append(Solution.BuildingBlocks);
        foreach (var assembly in assemblies)
        {
            var result = Types.InAssembly(assembly).ShouldNot().HaveNameEndingWith("Repository").GetResult();
            Assert.True(result.IsSuccessful,
                $"{assembly.GetName().Name}: use the DbContext directly. {string.Join(", ", result.FailingTypeNames ?? [])}");
        }
    }

    [Fact]
    public void Dbcontexts_are_internal_and_sealed()
    {
        foreach (var module in Solution.Implementations)
        {
            var result = Types.InAssembly(module).That().Inherit(typeof(Microsoft.EntityFrameworkCore.DbContext))
                .Should().NotBePublic().And().BeSealed().GetResult();
            Assert.True(result.IsSuccessful, string.Join(", ", result.FailingTypeNames ?? []));
        }
    }
}
