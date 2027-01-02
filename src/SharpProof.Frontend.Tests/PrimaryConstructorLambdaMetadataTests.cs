using System.Collections.Immutable;
using System.Reflection;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class PrimaryConstructorLambdaMetadataTests
{
    [TestCase(false, false, false, false, true)]
    [TestCase(true, false, false, false, false)]
    [TestCase(false, true, false, false, false)]
    [TestCase(false, false, true, false, false)]
    [TestCase(false, false, false, true, true)]
    [TestCase(true, false, false, true, false)]
    [TestCase(false, true, false, true, false)]
    [TestCase(false, false, true, true, false)]
    public async Task PrimaryCaptureRequiresReviewedDelegateConstruction(
        bool initializer,
        bool managedConstructor,
        bool badSignature,
        bool generic,
        bool admitted
    )
    {
        var delegateName = generic ? "ExternalDelegate<int>" : "ExternalDelegate";
        var tree = CSharpSyntaxTree.ParseText(
            $"public class C(int value) {{ public {delegateName} Target() => () => System.GC.KeepAlive(value); }}"
        );
        var reference = MetadataReference.CreateFromImage(CreateImage(initializer, managedConstructor, badSignature, generic));
        var compilation = CSharpCompilation.Create(
            "subject",
            [tree],
            TestMetadataReferences.Platform.Add(reference),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var diagnostics = compilation.GetDiagnostics();
        if (!badSignature)
        {
            Assert.That(diagnostics.Where(static item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
        }
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static item => item.Identifier.ValueText == "Target");
        var operation = compilation.GetSemanticModel(tree).GetOperation(method)!;
        var creations = operation.Descendants().OfType<IDelegateCreationOperation>().ToArray();
        if (creations.Length == 0 && badSignature)
        {
            Assert.That(diagnostics.Any(static item => item.Severity == DiagnosticSeverity.Error), Is.True);
            return;
        }

        Assert.That(creations, Has.Length.EqualTo(1));
        Assert.That(
            AnonymousFunctionCreation.Captures(creations[0], compilation, TestContext.CurrentContext.CancellationToken) != null,
            Is.EqualTo(admitted)
        );
    }

    [TestCase(true, false, false)]
    [TestCase(true, false, true)]
    [TestCase(false, true, false)]
    [TestCase(false, true, true)]
    public async Task PrimaryCaptureRejectsMalformedDelegateType(bool unsealedType, bool managedInvoke, bool generic)
    {
        var delegateName = generic ? "ExternalDelegate<int>" : "ExternalDelegate";
        var tree = CSharpSyntaxTree.ParseText(
            $"public class C(int value) {{ public {delegateName} Target() => () => System.GC.KeepAlive(value); }}"
        );
        var reference = MetadataReference.CreateFromImage(CreateImage(false, false, false, generic, unsealedType, managedInvoke));
        var compilation = CSharpCompilation.Create(
            "subject",
            [tree],
            TestMetadataReferences.Platform.Add(reference),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static item => item.Identifier.ValueText == "Target");
        var creation = compilation.GetSemanticModel(tree).GetOperation(method)!.Descendants().OfType<IDelegateCreationOperation>().Single();

        Assert.That(AnonymousFunctionCreation.Captures(creation, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [TestCase(false, false, false, true)]
    [TestCase(true, false, false, false)]
    [TestCase(false, true, false, false)]
    [TestCase(false, false, true, false)]
    public async Task PrimaryLocalFunctionGroupRequiresReviewedDelegateConstruction(
        bool initializer,
        bool managedConstructor,
        bool managedInvoke,
        bool admitted
    )
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(
            "public class C(int value) { public ExternalDelegate Target() { void Read() => System.GC.KeepAlive(value); return Read; } }",
            cancellationToken: token
        );
        var reference = MetadataReference.CreateFromImage(
            CreateImage(initializer, managedConstructor, badSignature: false, generic: false, managedInvoke: managedInvoke)
        );
        var compilation = CSharpCompilation.Create(
            "subject",
            [tree],
            TestMetadataReferences.Platform.Add(reference),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        Assert.That(compilation.GetDiagnostics(token).Where(static item => item.Severity == DiagnosticSeverity.Error), Is.Empty);

        var method = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static item => item.Identifier.ValueText == "Target");
        var model = compilation.GetSemanticModel(tree);
        var owner = model.GetDeclaredSymbol(method, token)!;
        var creation = model.GetOperation(method, token)!.Descendants().OfType<IDelegateCreationOperation>().Single();

        Assert.That(
            AnonymousFunctionCreation.LocalFunctionGroupCaptures(creation, owner, compilation, static () => { }, token) != null,
            Is.EqualTo(admitted)
        );
    }

    private static ImmutableArray<byte> CreateImage(
        bool initializer,
        bool managedConstructor,
        bool badSignature,
        bool generic,
        bool unsealedType = false,
        bool managedInvoke = false
    )
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("DelegateBoundary.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(
            metadata.GetOrAddString("DelegateBoundary"),
            new Version(1, 0, 0, 0),
            default,
            default,
            (AssemblyFlags)0,
            AssemblyHashAlgorithm.None
        );
        var name = typeof(object).Assembly.GetName();
        var core = metadata.AddAssemblyReference(
            metadata.GetOrAddString(name.Name!),
            name.Version!,
            default,
            metadata.GetOrAddBlob(ImmutableArray.Create<byte>((name.GetPublicKeyToken() ?? []).AsSpan())),
            (AssemblyFlags)0,
            default
        );
        var parent = metadata.AddTypeReference(core, metadata.GetOrAddString("System"), metadata.GetOrAddString("MulticastDelegate"));
        var parameters = MetadataTokens.ParameterHandle(1);
        var constructorSignature = badSignature
            ? ImmutableArray.Create<byte>(0x20, 1, 1, 0x1c)
            : ImmutableArray.Create<byte>(0x20, 2, 1, 0x1c, 0x18);
        metadata.AddMethodDefinition(
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            managedConstructor ? MethodImplAttributes.IL : MethodImplAttributes.Runtime,
            metadata.GetOrAddString(".ctor"),
            metadata.GetOrAddBlob(constructorSignature),
            managedConstructor ? 4 : 0,
            parameters
        );
        metadata.AddMethodDefinition(
            MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.Virtual,
            managedInvoke ? MethodImplAttributes.IL : MethodImplAttributes.Runtime,
            metadata.GetOrAddString("Invoke"),
            metadata.GetOrAddBlob(ImmutableArray.Create<byte>(0x20, 0, 1)),
            managedInvoke ? 4 : 0,
            parameters
        );
        if (initializer)
        {
            metadata.AddMethodDefinition(
                MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                MethodImplAttributes.IL,
                metadata.GetOrAddString(".cctor"),
                metadata.GetOrAddBlob(ImmutableArray.Create<byte>(0, 0, 1)),
                4,
                parameters
            );
        }
        metadata.AddTypeDefinition(
            TypeAttributes.NotPublic,
            default,
            metadata.GetOrAddString("<Module>"),
            default,
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(1)
        );
        var definition = metadata.AddTypeDefinition(
            TypeAttributes.Public | (unsealedType ? 0 : TypeAttributes.Sealed),
            default,
            metadata.GetOrAddString(generic ? "ExternalDelegate`1" : "ExternalDelegate"),
            parent,
            MetadataTokens.FieldDefinitionHandle(1),
            MetadataTokens.MethodDefinitionHandle(1)
        );
        if (generic)
        {
            metadata.AddGenericParameter(definition, GenericParameterAttributes.None, metadata.GetOrAddString("T"), 0);
        }
        var il = new BlobBuilder();
        il.WriteBytes(ImmutableArray.Create<byte>(0, 0, 0, 0, 6, 0x2a));
        var image = new BlobBuilder();
        new ManagedPEBuilder(
            new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll),
            new MetadataRootBuilder(metadata),
            il,
            flags: CorFlags.ILOnly
        ).Serialize(image);
        using var stream = new MemoryStream();
        image.WriteContentTo(stream);
        return ImmutableArray.Create<byte>(stream.GetBuffer().AsSpan(0, checked((int)stream.Length)));
    }
}
