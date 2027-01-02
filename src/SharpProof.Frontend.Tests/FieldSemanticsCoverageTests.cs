using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
internal sealed class FieldSemanticsCoverageTests
{
    private const string Source = """
        using System;
        public class Holder
        {
            public static int Plain;
            [ThreadStatic] public static int PerThread;
            public static readonly int Fixed = 1;
            public static volatile int Shared;
            public const int Constant = 1;
            public int Instance;
            public static string Name;
            public static double Ratio;
            public static decimal Money;
            public static System.Text.StringBuilder Builder;
            public static int[] Table;
            public static System.DateTime Stamp;
            public static Boxed Pair;
        }
        public struct Boxed { public int F; }
        public struct StructHolder { public static int Plain; }
        public class NoCctorHolder
        {
            public static int Plain;
            [ThreadStatic] public static int PerThread;
            public static volatile int Shared;
            public static readonly int Fixed;
            public int Instance;
        }
        public struct WithPrimary(int x) { public int F = x; }
        public readonly struct ReadonlyPrimary(int x) { public int F { get; } = x; }
        public struct Declared { public int F; public Declared(int x) { F = x; } }
        public readonly record struct Immutable { public int F { get; } public Immutable(int x) { F = x; } }
        public record struct Mutable { public int F; public Mutable(int x) { F = x; } }
        public readonly record struct Positional(int F);
        public record struct MutablePositional(int F);
        namespace Fake.InteropServices
        {
            public sealed class StructLayoutAttribute : System.Attribute { public StructLayoutAttribute(int kind) { } }
        }
        [Fake.InteropServices.StructLayoutAttribute(2)] public struct FakeLayout { public int F; }
        namespace System.Runtime.InteropServices
        {
            public static class NestedLayoutHolder
            {
                public sealed class StructLayoutAttribute : System.Attribute { public StructLayoutAttribute(int kind) { } }
            }
        }
        [System.Runtime.InteropServices.NestedLayoutHolder.StructLayoutAttribute(2)] public struct NestedFakeLayout { public int F; }
        [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
        public struct RealLayout { public int F; }
        """;

    [TestCase("Plain", true)]
    [TestCase("PerThread", false)]
    [TestCase("Fixed", false)]
    [TestCase("Shared", false)]
    [TestCase("Constant", false)]
    [TestCase("Instance", false)]
    [TestCase("Name", true)]
    [TestCase("Ratio", true)]
    [TestCase("Money", true)]
    [TestCase("Builder", true)]
    [TestCase("Table", true)]
    [TestCase("Stamp", true)]
    [TestCase("Pair", true)]
    public void AStaticStoreIsAdmittedAfterInitializationOnlyForAPlainMutableStatic(string name, bool expected)
    {
        var (compilation, _) = Compile();
        var field = compilation.GetTypeByMetadataName("Holder")!.GetMembers(name).OfType<IFieldSymbol>().Single();

        Assert.That(CSharpOperationSemantics.IsStaticFieldWriteAfterInitialization(field, compilation.Assembly), Is.EqualTo(expected));
    }

    [TestCase("Plain", true, true)]
    [TestCase("PerThread", false, false)]
    [TestCase("Shared", false, false)]
    [TestCase("Fixed", true, false)]
    [TestCase("Instance", true, true)]
    public void SupportedFieldReadAndWriteRejectThreadStaticWithoutStaticConstructor(string name, bool readable, bool writable)
    {
        var (compilation, _) = Compile();
        var field = compilation.GetTypeByMetadataName("NoCctorHolder")!.GetMembers(name).OfType<IFieldSymbol>().Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(CSharpOperationSemantics.IsSupportedFieldRead(field), Is.EqualTo(readable));
            Assert.That(CSharpOperationSemantics.IsSupportedFieldWrite(field, compilation.Assembly), Is.EqualTo(writable));
        }
    }

    [Test]
    public void AStaticOfAStructIsAdmittedButOneFromAnotherAssemblyIsNot()
    {
        var (compilation, _) = Compile();
        var inStruct = compilation.GetTypeByMetadataName("StructHolder")!.GetMembers("Plain").OfType<IFieldSymbol>().Single();

        Assert.That(CSharpOperationSemantics.IsStaticFieldWriteAfterInitialization(inStruct, compilation.Assembly), Is.True);

        var library = CSharpCompilation.Create(
            "Other",
            [CSharpSyntaxTree.ParseText("public class Other { public static int Plain; }")],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var otherField = library.GetTypeByMetadataName("Other")!.GetMembers("Plain").OfType<IFieldSymbol>().Single();

        Assert.That(CSharpOperationSemantics.IsStaticFieldWriteAfterInitialization(otherField, compilation.Assembly), Is.False);
    }

    [TestCase("Boxed", true, true)]
    [TestCase("Declared", true, true)]
    [TestCase("WithPrimary", false, false)]
    [TestCase("ReadonlyPrimary", true, false)]
    [TestCase("Immutable", true, false)]
    [TestCase("Mutable", true, true)]
    [TestCase("Positional", true, false)]
    [TestCase("MutablePositional", false, false)]
    // Only the well-known System.Runtime.InteropServices.StructLayoutAttribute affects layout;
    // a same-named attribute in another InteropServices namespace, or nested in one, is ignored
    // by the compiler, so the struct keeps its default layout and stays modeled.
    [TestCase("FakeLayout", true, true)]
    [TestCase("NestedFakeLayout", true, true)]
    [TestCase("RealLayout", false, false)]
    public void StructStorageRequiresIndependentFieldsAndSupportedConstruction(string name, bool modeled, bool mutable)
    {
        var (compilation, _) = Compile();
        var type = compilation.GetTypeByMetadataName(name)!;

        Assert.That(CSharpOperationSemantics.IsModeledStruct(type), Is.EqualTo(modeled));
        Assert.That(CSharpOperationSemantics.IsMutableModeledStruct(type), Is.EqualTo(mutable));
    }

    // A StructLayoutAttribute nested in a type named InteropServices (inside
    // System.Runtime) is not the well-known top-level attribute, so
    // IsModeledStruct's identity check alone would not disqualify this struct.
    // HasIndependentFieldStorage keeps its containing-symbol walk instead:
    // Roslyn's source layout recognition matches that shape (the emitted-PE
    // audit in ExplicitLayoutFieldAdmissionTests pins Explicit layout for
    // the "source-nested-attribute" scenario), so independent storage — and,
    // through it, modeled storage — is denied.
    [Test]
    public void AStructLayoutAttributeNestedInAnInteropServicesNamedTypeHasNoIndependentOrModeledStorage()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var source = """
            namespace System.Runtime
            {
                public static class InteropServices
                {
                    public sealed class StructLayoutAttribute : System.Attribute { public StructLayoutAttribute(int kind) { } }
                }
            }
            [System.Runtime.InteropServices.StructLayoutAttribute(2)] public struct NestedLayout { public int F; }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "NestedLayout",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        Assert.That(
            compilation.GetDiagnostics(token).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
            Is.Empty
        );

        var type = compilation.GetTypeByMetadataName("NestedLayout")!;
        var field = type.GetMembers("F").OfType<IFieldSymbol>().Single();

        Assert.That(CSharpOperationSemantics.HasIndependentFieldStorage(field), Is.False);
        Assert.That(CSharpOperationSemantics.IsModeledStruct(type), Is.False);
    }

    private static (CSharpCompilation Compilation, SyntaxTree Tree) Compile()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(Source, new CSharpParseOptions(LanguageVersion.CSharp12), cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "FieldSemantics",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        Assert.That(
            compilation.GetDiagnostics(token).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
            Is.Empty
        );
        return (compilation, tree);
    }
}
