using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class RuntimeTypeIdentityTests
{
    [TestCase("(int x, int y)", "System.ValueTuple<int, int>", true)]
    [TestCase("int", "int", true)]
    [TestCase("int", "uint", false)]
    [TestCase("Box<dynamic>", "Box<object>", true)]
    [TestCase("Box<(int x, int y)>", "Box<(int a, int b)>", true)]
    [TestCase("Box<(int x, int y)>", "Box<System.ValueTuple<int, int>>", true)]
    [TestCase("Box<string?>", "Box<string>", true)]
    [TestCase("Box<nint>", "Box<System.IntPtr>", true)]
    [TestCase("Box<T>", "Box<U>", false)]
    [TestCase("Box<string[]>", "Box<object[]>", false)]
    [TestCase("int[,]", "int[]", false)]
    [TestCase("Box<(int x, int y)[]>", "Box<(int a, int b)[]>", true)]
    [TestCase("Outer<int>.Inner<string>", "Outer<long>.Inner<string>", false)]
    // Array-arm hash contract: equal-under-Compare array shapes (rank/SZ
    // sequence, dynamic leaf read as object, tuple element unwrapping,
    // nullable annotation on the element) must intern identically, which
    // fails if their hashes differ.
    [TestCase("dynamic[]", "object[]", true)]
    [TestCase("dynamic[][]", "object[][]", true)]
    [TestCase("(int x, int y)[]", "System.ValueTuple<int, int>[]", true)]
    [TestCase("(int x, int y)[,]", "System.ValueTuple<int, int>[,]", true)]
    [TestCase("string?[]", "string[]", true)]
    [TestCase("int[,,]", "int[,,]", true)]
    [TestCase("int[,][][]", "int[][][,]", false)]
    public async Task RuntimeTypeInterningErasesSpellingWithoutErasingDistinctTypes(string first, string second, bool same)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        var (left, right) = await TypesAsync(first, second);
        var factory = new IrFactory();

        Assert.That(CompilerIdentityBridge.SameRuntimeType(left, right), Is.EqualTo(same));

        var identity = CompilerIdentityBridge.InternType(factory, left);

        Assert.That(CompilerIdentityBridge.InternSymbol(factory, left), Is.EqualTo(identity));
        Assert.That(CompilerIdentityBridge.InternType(factory, right) == identity, Is.EqualTo(same));
    }

    [TestCase(70, false)]
    [TestCase(12, true)]
    public async Task IncompleteRuntimeComparisonCannotCertifyDisjointness(int depth, bool binary)
    {
        var first = "(int x, int y)";
        var second = "(int a, int b)";
        for (var index = 0; index < depth; index++)
        {
            first = binary ? "Pair<" + first + "," + first + ">" : "Box<" + first + ">";
            second = binary ? "Pair<" + second + "," + second + ">" : "Box<" + second + ">";
        }
        var (left, right) = await TypesAsync(first, second);

        Assert.That(CompilerIdentityBridge.SameRuntimeType(left, right), Is.True);

        var factory = new IrFactory();

        Assert.That(CompilerIdentityBridge.InternType(factory, left), Is.Not.EqualTo(CompilerIdentityBridge.InternType(factory, right)));
    }

    [TestCase("delegate*<int>", "delegate*<int>", true)]
    [TestCase("delegate*<int>", "delegate*<long>", false)]
    [TestCase("delegate*<int, string>", "delegate*<int, string>", true)]
    [TestCase("delegate*<int*, int>", "delegate*<int*, int>", true)]
    [TestCase("delegate*<in int, int>", "delegate*<int, int>", false)]
    [TestCase("delegate* unmanaged[Cdecl]<int, int>", "delegate* unmanaged[Cdecl]<int, int>", true)]
    [TestCase("delegate* unmanaged[Cdecl, SuppressGCTransition]<int, int>", "delegate* unmanaged[SuppressGCTransition, Cdecl]<int, int>", true)]
    [TestCase("delegate*<int>", "int*", false)]
    public async Task FunctionPointerRuntimeTypesCompareBySignatureAcrossCompilations(string first, string second, bool same)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        var left = await FieldTypeAcrossCompilationAsync(first);
        var right = await FieldTypeAcrossCompilationAsync(second);
        var factory = new IrFactory();

        Assert.That(CompilerIdentityBridge.SameRuntimeType(left, right), Is.EqualTo(same), first + " vs " + second);
        Assert.That(CompilerIdentityBridge.InternType(factory, right) == CompilerIdentityBridge.InternType(factory, left), Is.EqualTo(same));
    }

    private static async Task<ITypeSymbol> FieldTypeAcrossCompilationAsync(string typeSpelling)
    {
        ArgumentNullException.ThrowIfNull(typeSpelling);

        var tree = CSharpSyntaxTree.ParseText(
            "public unsafe class Subject { public " + typeSpelling + " Field; }",
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var compilation = CSharpCompilation.Create(
            "RuntimeIdentityFunctionPointer",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        CompilationAssert.NoErrors(compilation);
        var field = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<FieldDeclarationSyntax>()
            .Single()
            .Declaration
            .Variables
            .Single();
        var model = compilation.GetSemanticModel(tree);
        return ((IFieldSymbol)model.GetDeclaredSymbol(field, TestContext.CurrentContext.CancellationToken)!).Type;
    }

    [TestCase("int*", "int*", true)]
    [TestCase("int*", "long*", false)]
    [TestCase("int[]", "int[]", true)]
    [TestCase("int[]", "long[]", false)]
    [TestCase("int[,]", "int[]", false)]
    [TestCase("string[]", "string[]", true)]
    [TestCase("int*[]", "int*[]", true)]
    [TestCase("delegate*<int>*", "delegate*<int>*", true)]
    [TestCase("delegate*<int>*", "delegate*<long>*", false)]
    [TestCase("delegate*<int>[]", "delegate*<int>[]", true)]
    public async Task PointerAndArrayRuntimeTypesCompareAndHashByIdenticalSubSteps(string first, string second, bool same)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        var left = await FieldTypeAcrossCompilationAsync(first);
        var right = await FieldTypeAcrossCompilationAsync(second);
        var factory = new IrFactory();
        var comparerType = typeof(CompilerIdentityBridge).GetNestedType("RuntimeTypeComparer", System.Reflection.BindingFlags.NonPublic)!;
        var comparer =
            (IEqualityComparer<ITypeSymbol>)
                comparerType
                    .GetField("Instance", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                    .GetValue(null)!;

        Assert.That(CompilerIdentityBridge.SameRuntimeType(left, right), Is.EqualTo(same), first + " vs " + second);
        Assert.That(CompilerIdentityBridge.InternType(factory, right) == CompilerIdentityBridge.InternType(factory, left), Is.EqualTo(same));
        if (same)
        {
            Assert.That(comparer.GetHashCode(right), Is.EqualTo(comparer.GetHashCode(left)), first + " vs " + second);
        }
    }

    // Direct hash-contract assertion for the array arm, including the
    // dynamic/object leaf pair that the structural hash must map alike.
    [TestCase("dynamic[]", "object[]")]
    [TestCase("dynamic[][][]", "object[][][]")]
    [TestCase("(int x, int y)[]", "System.ValueTuple<int, int>[]")]
    [TestCase("string?[]", "string[]")]
    public async Task RuntimeComparerArrayHashAgreesWithEquality(string first, string second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);

        var (left, right) = await TypesAsync(first, second);
        var comparerType = typeof(CompilerIdentityBridge).GetNestedType("RuntimeTypeComparer", System.Reflection.BindingFlags.NonPublic)!;
        var comparer =
            (IEqualityComparer<ITypeSymbol>)
                comparerType
                    .GetField("Instance", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                    .GetValue(null)!;

        Assert.That(comparer.Equals(left, right), Is.True);
        Assert.That(comparer.GetHashCode(left), Is.EqualTo(comparer.GetHashCode(right)));
    }

    [Test]
    public async Task RuntimeIdentityComparerRetainsItsDefensiveNullableContract()
    {
        var (symbol, _) = await TypesAsync("int", "int");
        var comparerType = typeof(CompilerIdentityBridge).GetNestedType("RuntimeTypeComparer", System.Reflection.BindingFlags.NonPublic)!;
        var comparer =
            (IEqualityComparer<ITypeSymbol>)
                comparerType
                    .GetField("Instance", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static)!
                    .GetValue(null)!;

        Assert.That(comparer.Equals(null, null), Is.True);
        Assert.That(comparer.Equals(null, symbol), Is.False);
        Assert.That(comparer.Equals(symbol, null), Is.False);
        Assert.That(comparer.Equals(symbol, symbol), Is.True);
    }

    [Test]
    public void DeepClassAncestryDoesNotEarnAnIncompleteCertificate()
    {
        var source =
            "public class Base0 { } "
            + string.Concat(Enumerable.Range(1, 66).Select(index => "public class Base" + index + " : Base" + (index - 1) + " { } "));
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "DeepAncestry",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var factory = new IrFactory();
        var mapped = new RoslynTypeMapper(factory).GetTypeId(compilation.GetTypeByMetadataName("Base66")!);
        var certificate = typeof(IrFactory).GetMethod(
            "TryGetClosedClassReferenceBase",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance
        )!;

        Assert.That(certificate.Invoke(factory, [mapped, null]), Is.False);
    }

    [Test]
    public void MissingMetadataInterfaceDoesNotPreventCertifyingResolvedInterfaces()
    {
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        var dependency = CSharpCompilation.Create(
            "InterfaceDependency",
            [CSharpSyntaxTree.ParseText("public interface IMissing { }")],
            TestMetadataReferences.Platform,
            options
        );
        using var dependencyImage = new MemoryStream();

        Assert.That(dependency.Emit(dependencyImage, cancellationToken: cancellationToken).Success, Is.True);

        var implementation = CSharpCompilation.Create(
            "InterfaceImplementation",
            [CSharpSyntaxTree.ParseText("public interface IResolved { } public class Subject : IMissing, IResolved { }")],
            TestMetadataReferences.Platform.Add(MetadataReference.CreateFromImage(dependencyImage.ToArray())),
            options
        );
        using var implementationImage = new MemoryStream();

        Assert.That(implementation.Emit(implementationImage, cancellationToken: cancellationToken).Success, Is.True);

        var consumer = CSharpCompilation.Create(
            "InterfaceConsumer",
            [CSharpSyntaxTree.ParseText("public class Consumer : Subject { }")],
            TestMetadataReferences.Platform.Add(MetadataReference.CreateFromImage(implementationImage.ToArray())),
            options
        );
        var subject = consumer.GetTypeByMetadataName("Subject")!;

        Assert.That(subject.AllInterfaces.Select(symbol => symbol.TypeKind), Does.Contain(TypeKind.Error));

        var factory = new IrFactory();
        var mapper = new RoslynTypeMapper(factory);
        var mapped = mapper.GetTypeId(subject);
        var resolved = mapper.GetTypeId(consumer.GetTypeByMetadataName("IResolved"));

        Assert.That(factory.GetImplementedReferenceInterfaces(mapped), Is.EqualTo(new[] { resolved }));
    }

    private static async Task<(ITypeSymbol First, ITypeSymbol Second)> TypesAsync(string first, string second)
    {
        ArgumentNullException.ThrowIfNull(first);
        ArgumentNullException.ThrowIfNull(second);
        var tree = CSharpSyntaxTree.ParseText(
            "public class Box<T> { } public class Pair<T, U> { } public class Outer<T> { public class Inner<U> { } } "
                + "public class Subject<T, U> { public "
                + first
                + " First; public "
                + second
                + " Second; }"
        );
        var compilation = CSharpCompilation.Create(
            "RuntimeIdentity",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var fields = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<FieldDeclarationSyntax>()
            .ToImmutableArray();
        var model = compilation.GetSemanticModel(tree);
        return (model.GetTypeInfo(fields[0].Declaration.Type).Type!, model.GetTypeInfo(fields[1].Declaration.Type).Type!);
    }
}
