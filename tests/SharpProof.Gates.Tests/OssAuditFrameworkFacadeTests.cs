using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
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
    [TestCase("netcoreapp1.0", true)]
    [TestCase("NETCOREAPP1.1", true)]
    [TestCase("netcoreapp1.2", false)]
    [TestCase("netcoreapp1.0-extra", false)]
    [TestCase("netcoreapp2.0", false)]
    public void OnlyEarlyRuntimeTargetsSelectTheRuntimeFacade(string framework, bool expected)
    {
        Assert.That(OssAudit.IsRuntimeFacadeTarget(framework), Is.EqualTo(expected));
    }

    [TestCase("netstandard1.3", false)]
    [TestCase("netstandard1.3", true)]
    [TestCase("netcoreapp1.0", false)]
    [TestCase("netcoreapp1.0", true)]
    [TestCase("netcoreapp1.1", false)]
    [TestCase("netcoreapp1.1", true)]
    public async Task EarlyRuntimeResolvesOnlyTheRealConditionalAttribute(string framework, bool shadowConditional)
    {
        using var directory = new TempDirectory("oss-standard-facade-");
        var corePath = Path.Combine(AppContext.BaseDirectory, "ReferencePacks", "netstandard1.3", "System.Runtime.dll");
        var core = MetadataReference.CreateFromFile(corePath);
        var contract = OssAudit.ContractAttributesReference();
        var incomplete = CSharpCompilation.Create(
            "StandardWithoutFacade",
            references: [core, contract],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        Assert.That(ContractApiIdentityResolver.ForCompilation(incomplete).Contract, Is.Null);

        const string input = "/work/src/Legacy.cs";
        const string reference = "/framework/System.Runtime.dll";
        var source = shadowConditional
            ? "namespace System.Diagnostics { public sealed class ConditionalAttribute : System.Attribute { public ConditionalAttribute(string value) { } } }"
            : "public static class Legacy { public static bool Echo(bool value) => value; }";
        await WriteHashedAsync(directory.FullName, "files", input, Encoding.UTF8.GetBytes(source));
        await WriteHashedAsync(
            directory.FullName,
            "refs",
            reference,
            await File.ReadAllBytesAsync(corePath, TestContext.CurrentContext.CancellationToken)
        );
        var dump = new OssAudit.ProjectDump
        {
            AssemblyName = "StandardAudit",
            TargetFramework = framework,
            Compile = [input],
            References = [reference],
        };
        var result = await OssAudit.BuildCompilationAsync(directory.FullName, dump, new Dictionary<string, MetadataReference>(StringComparer.Ordinal), TestContext.CurrentContext.CancellationToken);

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
            var method = result
                .Compilation.GetTypeByMetadataName("SharpProof.Attributes.Contract")!
                .GetMembers("Requires")
                .OfType<IMethodSymbol>()
                .Single();
            var attribute = method.GetAttributes().Single(item => item.AttributeClass?.Name == "ConditionalAttribute");
            Assert.That(SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, conditional), Is.True);
            Assert.That(attribute.ConstructorArguments, Has.Length.EqualTo(1));
            Assert.That(attribute.ConstructorArguments[0].Value, Is.EqualTo("SHARPPROOF_CONTRACTS"));
        }
    }

    [Test]
    public async Task FrameworkCompilationResolvesTheShippedContractUsingAnAliasOnlyFacade()
    {
        using var directory = new TempDirectory("oss-framework-facade-");
        var corePath = Path.Combine(AppContext.BaseDirectory, "ReferencePacks", "net472", "mscorlib.dll");
        var core = MetadataReference.CreateFromFile(corePath);
        var contract = OssAudit.ContractAttributesReference();
        var incomplete = CSharpCompilation.Create(
            "FrameworkWithoutFacade",
            references: [core, contract],
            options: new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        Assert.That(ContractApiIdentityResolver.ForCompilation(incomplete).Contract, Is.Null);

        const string input = "/work/src/Legacy.cs";
        const string reference = "/framework/mscorlib.dll";
        await WriteHashedAsync(
            directory.FullName,
            "files",
            input,
            Encoding.UTF8.GetBytes("public static class Legacy { public static bool Echo(bool value) => value; }")
        );
        await WriteHashedAsync(
            directory.FullName,
            "refs",
            reference,
            await File.ReadAllBytesAsync(corePath, TestContext.CurrentContext.CancellationToken)
        );
        var dump = new OssAudit.ProjectDump
        {
            AssemblyName = "LegacyAudit",
            TargetFramework = "net472",
            Compile = [input],
            References = [reference],
        };
        var result = await OssAudit.BuildCompilationAsync(directory.FullName, dump, new Dictionary<string, MetadataReference>(StringComparer.Ordinal), TestContext.CurrentContext.CancellationToken);

        Assert.That(result.MissingReferences, Is.Zero);
        Assert.That(result.MissingInputs, Is.Zero);
        Assert.That(result.Compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(ContractApiIdentityResolver.ForCompilation(result.Compilation).Contract, Is.Not.Null);

        var facade = result.Compilation.References.Single(item => item.Properties.Aliases.Any(IsAuditFacadeAlias));

        Assert.That(facade.Properties.Aliases, Has.None.EqualTo("global"));
        Assert.That(
            result.Compilation.GetTypeByMetadataName("System.Diagnostics.ConditionalAttribute")!.ContainingAssembly.Name,
            Is.EqualTo("mscorlib")
        );
    }

    [Test]
    public async Task FrameworkCompilationRetargetsPortableValueTypeReferencesLikeCsc()
    {
        using var directory = new TempDirectory("oss-framework-retargeting-");
        const string input = "/work/src/Consumer.cs";
        const string framework = "/framework/mscorlib.dll";
        const string dependency = "/package/PortableFixture.dll";
        var corePath = Path.Combine(AppContext.BaseDirectory, "ReferencePacks", "net472", "mscorlib.dll");
        await WriteHashedAsync(
            directory.FullName,
            "files",
            input,
            Encoding.UTF8.GetBytes("public static class Consumer { public static object Box(PortableValue value) => value; }")
        );
        await WriteHashedAsync(
            directory.FullName,
            "refs",
            framework,
            await File.ReadAllBytesAsync(corePath, TestContext.CurrentContext.CancellationToken)
        );
        await WriteHashedAsync(directory.FullName, "refs", dependency, PortableValueTypeAssembly());
        var dump = new OssAudit.ProjectDump
        {
            AssemblyName = "PortableConsumer",
            TargetFramework = "net472",
            Compile = [input],
            References = [framework, dependency],
        };
        var result = await OssAudit.BuildCompilationAsync(directory.FullName, dump, new Dictionary<string, MetadataReference>(StringComparer.Ordinal), TestContext.CurrentContext.CancellationToken);

        var strict = result.Compilation.WithOptions(
            result.Compilation.Options.WithAssemblyIdentityComparer(AssemblyIdentityComparer.Default)
        );

        Assert.That(strict.GetDiagnostics().Any(diagnostic => diagnostic.Id == "CS0012"), Is.True);
        Assert.That(result.Compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);

        var value = result.Compilation.GetTypeByMetadataName("PortableValue");

        Assert.That(value?.IsValueType, Is.True);
        Assert.That(value?.BaseType?.SpecialType, Is.EqualTo(SpecialType.System_ValueType));
    }

    private static byte[] PortableValueTypeAssembly()
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("PortableFixture.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(
            metadata.GetOrAddString("PortableFixture"),
            new Version(1, 0, 0, 0),
            default,
            default,
            (AssemblyFlags)0,
            AssemblyHashAlgorithm.None
        );
        var portableCore = metadata.AddAssemblyReference(
            metadata.GetOrAddString("mscorlib"),
            new Version(2, 0, 5, 0),
            default,
            metadata.GetOrAddBlob(Convert.FromHexString("7cec85d7bea7798e")),
            AssemblyFlags.Retargetable,
            default
        );
        var valueType = metadata.AddTypeReference(portableCore, metadata.GetOrAddString("System"), metadata.GetOrAddString("ValueType"));
        var firstField = MetadataTokens.FieldDefinitionHandle(1);
        var firstMethod = MetadataTokens.MethodDefinitionHandle(1);
        metadata.AddTypeDefinition(
            TypeAttributes.NotPublic,
            default,
            metadata.GetOrAddString("<Module>"),
            default,
            firstField,
            firstMethod
        );
        metadata.AddTypeDefinition(
            TypeAttributes.Public | TypeAttributes.Sealed | TypeAttributes.SequentialLayout,
            default,
            metadata.GetOrAddString("PortableValue"),
            valueType,
            firstField,
            firstMethod
        );
        var image = new BlobBuilder();
        new ManagedPEBuilder(
            new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
            new MetadataRootBuilder(metadata),
            new BlobBuilder()
        ).Serialize(image);
        return image.ToArray();
    }

    [TestCase("net472", true, false)]
    [TestCase("net472", false, true)]
    [TestCase("netstandard1.3", true, false)]
    [TestCase("netstandard1.3", false, true)]
    [TestCase("netstandard2.0", false, false)]
    [TestCase("net8.0", false, false)]
    public async Task ExistingAssemblyIdentityAndTargetControlFacadeInjection(
        string framework,
        bool existingFacade,
        bool expectInjectedFacade
    )
    {
        using var directory = new TempDirectory("oss-framework-identity-");
        const string reference = "/framework/netstandard.dll";
        byte[] image;
        if (existingFacade)
        {
            using var stream = typeof(OssAudit).Assembly.GetManifestResourceStream("SharpProof.Gates.Audit.NetStandardFacade")
                ?? throw new InvalidOperationException("The pinned facade is missing.");
            using var bytes = new MemoryStream();
            await stream.CopyToAsync(bytes, TestContext.CurrentContext.CancellationToken);
            image = bytes.ToArray();
        }
        else
        {
            image = await File.ReadAllBytesAsync(
                Path.Combine(AppContext.BaseDirectory, "ReferencePacks", "net472", "mscorlib.dll"),
                TestContext.CurrentContext.CancellationToken
            );
        }
        await WriteHashedAsync(directory.FullName, "refs", reference, image);
        var dump = new OssAudit.ProjectDump
        {
            AssemblyName = "IdentityAudit",
            TargetFramework = framework,
            References = [reference],
        };
        var result = await OssAudit.BuildCompilationAsync(directory.FullName, dump, new Dictionary<string, MetadataReference>(StringComparer.Ordinal), TestContext.CurrentContext.CancellationToken);

        Assert.That(result.MissingReferences, Is.Zero);
        Assert.That(
            result.Compilation.References.Any(item => item.Properties.Aliases.Any(IsAuditFacadeAlias)),
            Is.EqualTo(expectInjectedFacade)
        );
        Assert.That(result.Compilation.References.Count(), Is.EqualTo(expectInjectedFacade ? 3 : 2));
    }

    [TestCase("net472")]
    [TestCase("netstandard1.3")]
    public async Task FacadeAliasCannotSatisfyAnExternAliasInSource(string framework)
    {
        using var directory = new TempDirectory("oss-framework-alias-collision-");
        const string input = "/work/src/Legacy.cs";
        const string reference = "/framework/mscorlib.dll";
        await WriteHashedAsync(
            directory.FullName,
            "files",
            input,
            Encoding.UTF8.GetBytes(
                "extern alias __SharpProofAuditFacade; namespace N { extern alias @__SharpProofAuditFacade1; class C { } }"
            )
        );
        var core =
            framework == "net472"
                ? Path.Combine(AppContext.BaseDirectory, "ReferencePacks", "net472", "mscorlib.dll")
                : Path.Combine(AppContext.BaseDirectory, "ReferencePacks", "netstandard1.3", "System.Runtime.dll");
        await WriteHashedAsync(
            directory.FullName,
            "refs",
            reference,
            await File.ReadAllBytesAsync(core, TestContext.CurrentContext.CancellationToken)
        );
        var dump = new OssAudit.ProjectDump
        {
            AssemblyName = "AliasAudit",
            TargetFramework = framework,
            Compile = [input],
            References = [reference],
        };
        var result = await OssAudit.BuildCompilationAsync(directory.FullName, dump, new Dictionary<string, MetadataReference>(StringComparer.Ordinal), TestContext.CurrentContext.CancellationToken);

        Assert.That(
            result.Compilation.References.Single(item => item.Properties.Aliases.Any(IsAuditFacadeAlias)).Properties.Aliases.Single(),
            Is.EqualTo("__SharpProofAuditFacade2")
        );
        Assert.That(result.Compilation.GetDiagnostics().Count(diagnostic => diagnostic.Id == "CS0430"), Is.EqualTo(2));
    }

    private static bool IsAuditFacadeAlias(string alias)
    {
        return alias.StartsWith("__SharpProofAuditFacade", StringComparison.Ordinal);
    }

    private static async Task WriteHashedAsync(string directory, string folder, string logicalPath, byte[] bytes)
    {
        var target = Path.Combine(directory, folder);
        Directory.CreateDirectory(target);
        var name = Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(logicalPath)));
        await File.WriteAllBytesAsync(Path.Combine(target, name), bytes, TestContext.CurrentContext.CancellationToken);
    }
}
