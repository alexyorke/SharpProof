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
public sealed class DelegateInitializerMetadataTests
{
    [TestCase(false, false, false, true)]
    [TestCase(true, false, false, false)]
    [TestCase(false, true, false, false)]
    [TestCase(false, false, true, true)]
    [TestCase(true, false, true, false)]
    [TestCase(false, true, true, false)]
    public void MethodGroupRequiresReviewedDelegateMetadata(bool hasInitializer, bool managedConstructor, bool instance, bool admitted)
    {
        var source = instance
            ? "public sealed class Receiver { public void Callback() { } } public static class Subject { public static ExternalDelegate Target(Receiver receiver) => receiver.Callback; }"
            : "public static class Subject { static void Callback() { } public static ExternalDelegate Target() => Callback; }";
        var tree = CSharpSyntaxTree.ParseText(source);
        var reference = MetadataReference.CreateFromImage(CreateImage(hasInitializer, managedConstructor));
        var compilation = CSharpCompilation.Create("subject", [tree], TestMetadataReferences.Platform.Add(reference),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.That(compilation.GetDiagnostics().Where(static item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
        var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single(static item => item.Identifier.ValueText == "Target");
        var body = compilation.GetSemanticModel(tree).GetOperation(method)!;
        var creation = body.Descendants().OfType<IDelegateCreationOperation>().Single();
        var delegateType = (INamedTypeSymbol)creation.Type!;
        // Roslyn's delegate symbols omit this nonconforming metadata member.
        Assert.That(delegateType.StaticConstructors, Is.Empty);
        var actual = instance ? CSharpOperationSemantics.IsImplicitInstanceDelegateCreation(creation)
            : CSharpOperationSemantics.IsImplicitStaticDelegateCreation(creation);
        Assert.That(actual, Is.EqualTo(admitted));
    }

    private static ImmutableArray<byte> CreateImage(bool hasInitializer, bool managedConstructor)
    {
        var metadata = new MetadataBuilder();
        metadata.AddModule(0, metadata.GetOrAddString("DelegateBoundary.dll"), metadata.GetOrAddGuid(Guid.NewGuid()), default, default);
        metadata.AddAssembly(metadata.GetOrAddString("DelegateBoundary"), new Version(1, 0, 0, 0), default, default,
            (AssemblyFlags)0, AssemblyHashAlgorithm.None);
        var name = typeof(object).Assembly.GetName();
        var core = metadata.AddAssemblyReference(metadata.GetOrAddString(name.Name!), name.Version!, default,
            metadata.GetOrAddBlob(ImmutableArray.Create<byte>((name.GetPublicKeyToken() ?? []).AsSpan())), (AssemblyFlags)0, default);
        var parent = metadata.AddTypeReference(core, metadata.GetOrAddString("System"), metadata.GetOrAddString("MulticastDelegate"));
        var parameters = MetadataTokens.ParameterHandle(1);
        metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
            managedConstructor ? MethodImplAttributes.IL : MethodImplAttributes.Runtime, metadata.GetOrAddString(".ctor"),
            metadata.GetOrAddBlob(ImmutableArray.Create<byte>(0x20, 2, 1, 0x1c, 0x18)), managedConstructor ? 4 : 0, parameters);
        metadata.AddMethodDefinition(MethodAttributes.Public | MethodAttributes.HideBySig | MethodAttributes.NewSlot | MethodAttributes.Virtual,
            MethodImplAttributes.Runtime, metadata.GetOrAddString("Invoke"), metadata.GetOrAddBlob(ImmutableArray.Create<byte>(0x20, 0, 1)), 0, parameters);
        if (hasInitializer)
        {
            metadata.AddMethodDefinition(MethodAttributes.Private | MethodAttributes.Static | MethodAttributes.SpecialName | MethodAttributes.RTSpecialName,
                MethodImplAttributes.IL, metadata.GetOrAddString(".cctor"), metadata.GetOrAddBlob(ImmutableArray.Create<byte>(0, 0, 1)), 4, parameters);
        }
        metadata.AddTypeDefinition(TypeAttributes.NotPublic, default, metadata.GetOrAddString("<Module>"), default,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        metadata.AddTypeDefinition(TypeAttributes.Public | TypeAttributes.Sealed, default, metadata.GetOrAddString("ExternalDelegate"), parent,
            MetadataTokens.FieldDefinitionHandle(1), MetadataTokens.MethodDefinitionHandle(1));
        var il = new BlobBuilder();
        il.WriteBytes(ImmutableArray.Create<byte>(0, 0, 0, 0, 6, 0x2a));
        var image = new BlobBuilder();
        new ManagedPEBuilder(new PEHeaderBuilder(imageCharacteristics: Characteristics.Dll), new MetadataRootBuilder(metadata), il,
            flags: CorFlags.ILOnly).Serialize(image);
        using var stream = new MemoryStream();
        image.WriteContentTo(stream);
        return ImmutableArray.Create<byte>(stream.GetBuffer().AsSpan(0, checked((int)stream.Length)));
    }
}
