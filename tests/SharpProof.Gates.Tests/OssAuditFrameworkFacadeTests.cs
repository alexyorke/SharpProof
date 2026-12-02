using System.Security.Cryptography;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Frontend;
using SharpProof.Gates.Audit;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class OssAuditFrameworkFacadeTests
{
    [TestCase("net20", true)]
    [TestCase("net35", true)]
    [TestCase("net46", true)]
    [TestCase("net472", true)]
    [TestCase("NET481", true)]
    [TestCase("net4", false)]
    [TestCase("net4500", false)]
    [TestCase("net8.0", false)]
    [TestCase("netstandard2.0", false)]
    [TestCase("netcoreapp3.1", false)]
    public void OnlyFrameworkTargetNamesSelectTheFacade(string framework, bool expected)
    {
        Assert.That(OssAudit.IsFrameworkTarget(framework), Is.EqualTo(expected));
    }

    [TestCase("netstandard1.0", true)]
    [TestCase("NETSTANDARD1.3", true)]
    [TestCase("netstandard1.6", true)]
    [TestCase("netstandard1.7", false)]
    [TestCase("netstandard1.3-extra", false)]
    [TestCase("netstandard2.0", false)]
    [TestCase("net8.0", false)]
    public void OnlyEarlyNetStandardTargetsSelectTheRuntimeFacade(string framework, bool expected)
    {
        Assert.That(OssAudit.IsEarlyNetStandardTarget(framework), Is.EqualTo(expected));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void EarlyNetStandardResolvesOnlyTheRealConditionalAttribute(bool shadowConditional)
    {
        using var directory = new TempDirectory("oss-standard-facade-");
        var corePath = Path.Combine(AppContext.BaseDirectory, "ReferencePacks", "netstandard1.3", "System.Runtime.dll");
        var core = MetadataReference.CreateFromFile(corePath);
        var contract = MetadataReference.CreateFromFile(typeof(SharpProof.Attributes.Contract).Assembly.Location);
        var incomplete = CSharpCompilation.Create("StandardWithoutFacade", references: [core, contract],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.That(ContractApiIdentityResolver.ForCompilation(incomplete).Contract, Is.Null);

        const string input = "/work/src/Legacy.cs";
        const string reference = "/framework/System.Runtime.dll";
        var source = shadowConditional
            ? "namespace System.Diagnostics { public sealed class ConditionalAttribute : System.Attribute { public ConditionalAttribute(string value) { } } }"
            : "public static class Legacy { public static bool Echo(bool value) => value; }";
        WriteHashed(directory.FullName, "files", input, Encoding.UTF8.GetBytes(source));
        WriteHashed(directory.FullName, "refs", reference, File.ReadAllBytes(corePath));
        var dump = new OssAudit.ProjectDump
        {
            AssemblyName = "StandardAudit",
            TargetFramework = "netstandard1.3",
            Compile = [input],
            References = [reference],
        };
        var result = OssAudit.BuildCompilation(directory.FullName, dump, new Dictionary<string, MetadataReference>(StringComparer.Ordinal));

        Assert.That(result.MissingReferences, Is.Zero);
        Assert.That(result.MissingInputs, Is.Zero);
        Assert.That(result.Compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var facade = result.Compilation.References.Single(item => item.Properties.Aliases.Any(IsAuditFacadeAlias));
        Assert.That(facade.Properties.Aliases, Has.None.EqualTo("global"));
        var resolved = ContractApiIdentityResolver.ForCompilation(result.Compilation).Contract;
        Assert.That(resolved is not null, Is.EqualTo(!shadowConditional));
        if (!shadowConditional)
        {
            var conditional = result.Compilation.GetTypeByMetadataName("System.Diagnostics.ConditionalAttribute")!;
            Assert.That(conditional.ContainingAssembly.Name, Is.EqualTo("System.Runtime"));
            var method = result.Compilation.GetTypeByMetadataName("SharpProof.Attributes.Contract")!
                .GetMembers("Requires").OfType<IMethodSymbol>().Single();
            var attribute = method.GetAttributes().Single(item => item.AttributeClass?.Name == "ConditionalAttribute");
            Assert.That(SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, conditional), Is.True);
            Assert.That(attribute.ConstructorArguments, Has.Length.EqualTo(1));
            Assert.That(attribute.ConstructorArguments[0].Value, Is.EqualTo("SHARPPROOF_CONTRACTS"));
        }
    }

    [Test]
    public void FrameworkCompilationResolvesTheShippedContractUsingAnAliasOnlyFacade()
    {
        using var directory = new TempDirectory("oss-framework-facade-");
        var corePath = Path.Combine(AppContext.BaseDirectory, "ReferencePacks", "net472", "mscorlib.dll");
        var core = MetadataReference.CreateFromFile(corePath);
        var contract = MetadataReference.CreateFromFile(typeof(SharpProof.Attributes.Contract).Assembly.Location);
        var incomplete = CSharpCompilation.Create("FrameworkWithoutFacade", references: [core, contract],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.That(ContractApiIdentityResolver.ForCompilation(incomplete).Contract, Is.Null);

        const string input = "/work/src/Legacy.cs";
        const string reference = "/framework/mscorlib.dll";
        WriteHashed(directory.FullName, "files", input, Encoding.UTF8.GetBytes("public static class Legacy { public static bool Echo(bool value) => value; }"));
        WriteHashed(directory.FullName, "refs", reference, File.ReadAllBytes(corePath));
        var dump = new OssAudit.ProjectDump
        {
            AssemblyName = "LegacyAudit",
            TargetFramework = "net472",
            Compile = [input],
            References = [reference],
        };
        var result = OssAudit.BuildCompilation(directory.FullName, dump, new Dictionary<string, MetadataReference>(StringComparer.Ordinal));

        Assert.That(result.MissingReferences, Is.Zero);
        Assert.That(result.MissingInputs, Is.Zero);
        Assert.That(result.Compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(ContractApiIdentityResolver.ForCompilation(result.Compilation).Contract, Is.Not.Null);
        var facade = result.Compilation.References.Single(item => item.Properties.Aliases.Any(IsAuditFacadeAlias));
        Assert.That(facade.Properties.Aliases, Has.None.EqualTo("global"));
        Assert.That(result.Compilation.GetTypeByMetadataName("System.Diagnostics.ConditionalAttribute")!.ContainingAssembly.Name, Is.EqualTo("mscorlib"));

    }

    [TestCase("net472", true, false)]
    [TestCase("net472", false, true)]
    [TestCase("netstandard1.3", true, false)]
    [TestCase("netstandard1.3", false, true)]
    [TestCase("netstandard2.0", false, false)]
    [TestCase("net8.0", false, false)]
    public void ExistingAssemblyIdentityAndTargetControlFacadeInjection(string framework, bool existingFacade, bool expectInjectedFacade)
    {
        using var directory = new TempDirectory("oss-framework-identity-");
        const string reference = "/framework/netstandard.dll";
        byte[] image;
        if (existingFacade)
        {
            using var stream = typeof(OssAudit).Assembly.GetManifestResourceStream("SharpProof.Gates.Audit.NetStandardFacade") ??
                throw new InvalidOperationException("The pinned facade is missing.");
            using var bytes = new MemoryStream();
            stream.CopyTo(bytes);
            image = bytes.ToArray();
        }
        else
        {
            // A matching filename is not proof that the assembly is netstandard.
            image = File.ReadAllBytes(Path.Combine(AppContext.BaseDirectory, "ReferencePacks", "net472", "mscorlib.dll"));
        }
        WriteHashed(directory.FullName, "refs", reference, image);
        var dump = new OssAudit.ProjectDump { AssemblyName = "IdentityAudit", TargetFramework = framework, References = [reference] };
        var result = OssAudit.BuildCompilation(directory.FullName, dump, new Dictionary<string, MetadataReference>(StringComparer.Ordinal));

        Assert.That(result.MissingReferences, Is.Zero);
        Assert.That(result.Compilation.References.Any(item => item.Properties.Aliases.Any(IsAuditFacadeAlias)), Is.EqualTo(expectInjectedFacade));
        Assert.That(result.Compilation.References.Count(), Is.EqualTo(expectInjectedFacade ? 3 : 2));
    }

    [TestCase("net472")]
    [TestCase("netstandard1.3")]
    public void FacadeAliasCannotSatisfyAnExternAliasInSource(string framework)
    {
        using var directory = new TempDirectory("oss-framework-alias-collision-");
        const string input = "/work/src/Legacy.cs";
        const string reference = "/framework/mscorlib.dll";
        WriteHashed(directory.FullName, "files", input, Encoding.UTF8.GetBytes(
            "extern alias __SharpProofAuditFacade; namespace N { extern alias @__SharpProofAuditFacade1; class C { } }"));
        var core = framework == "net472"
            ? Path.Combine(AppContext.BaseDirectory, "ReferencePacks", "net472", "mscorlib.dll")
            : Path.Combine(AppContext.BaseDirectory, "ReferencePacks", "netstandard1.3", "System.Runtime.dll");
        WriteHashed(directory.FullName, "refs", reference, File.ReadAllBytes(core));
        var dump = new OssAudit.ProjectDump { AssemblyName = "AliasAudit", TargetFramework = framework, Compile = [input], References = [reference] };
        var result = OssAudit.BuildCompilation(directory.FullName, dump, new Dictionary<string, MetadataReference>(StringComparer.Ordinal));

        Assert.That(result.Compilation.References.Single(item => item.Properties.Aliases.Any(IsAuditFacadeAlias)).Properties.Aliases.Single(),
            Is.EqualTo("__SharpProofAuditFacade2"));
        Assert.That(result.Compilation.GetDiagnostics().Count(diagnostic => diagnostic.Id == "CS0430"), Is.EqualTo(2));
    }

    private static bool IsAuditFacadeAlias(string alias)
    { return alias.StartsWith("__SharpProofAuditFacade", StringComparison.Ordinal); }

    private static void WriteHashed(string directory, string folder, string logicalPath, byte[] bytes)
    {
        var target = Path.Combine(directory, folder);
        Directory.CreateDirectory(target);
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(logicalPath)));
        File.WriteAllBytes(Path.Combine(target, name), bytes);
    }
}
