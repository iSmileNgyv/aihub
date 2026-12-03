using JasperFx.CodeGeneration;
using JasperFx.CodeGeneration.Model;
using JasperFx.RuntimeCompiler;

namespace AiHub.Host;

/// <summary>Compiles Wolverine's adapters into the named friend assembly of the modules.</summary>
internal sealed class WolverineAssemblyGenerator : AssemblyGenerator, IAssemblyGenerator
{
    private const string GeneratedAssemblyName = "AiHub.Wolverine.Generated";

    void IAssemblyGenerator.Compile(GeneratedAssembly assembly, IServiceVariableSource? services) =>
        Compile(assembly, services, out _);

    void IAssemblyGenerator.Compile(GeneratedAssembly assembly, IServiceVariableSource? services, out string code) =>
        Compile(assembly, services, out code);

    private static new void Compile(GeneratedAssembly assembly, IServiceVariableSource? services, out string code)
    {
        code = assembly.GenerateCode(services);
        var compiler = new AssemblyGenerator { AssemblyName = GeneratedAssemblyName };
        foreach (var reference in assembly.Rules.Assemblies.Concat(assembly.AllReferencedAssemblies()).Distinct())
        {
            compiler.ReferenceAssembly(reference);
        }

        assembly.AttachAssembly(compiler.Generate(code));
    }
}
