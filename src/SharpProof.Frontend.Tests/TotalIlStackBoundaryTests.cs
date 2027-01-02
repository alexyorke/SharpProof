using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class TotalIlStackBoundaryTests
{
    [TestCase("M", "Ldarg,Ret")]
    [TestCase("Add", "Ldc_i4,Ldc_i8,Add,Ret")]
    [TestCase("Call", "Call,Ret")]
    public void AStackShapeTheModelDoesNotHoldIsRejected(string name, string codes)
    {
        ArgumentNullException.ThrowIfNull(codes);

        var compilation = CSharpCompilation.Create(
            "Il",
            [
                CSharpSyntaxTree.ParseText(
                    "public static class C { public static void M(double x) { } public static int Add() => 0; public static void Call() { } public static double D() => 0; }"
                ),
            ],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var type = compilation.GetTypeByMetadataName("C")!;
        var called = type.GetMembers("D").OfType<IMethodSymbol>().Single();
        var instructions = codes
            .Split(',')
            .Select((code, offset) => new TotalIlInstruction(offset, code, 0, method: code == "Call" ? called : null));
        var body = new TotalIlBody(
            type.GetMembers(name).OfType<IMethodSymbol>().Single(),
            new string('0', 64),
            "library",
            [],
            true,
            8,
            [.. instructions]
        );

        Assert.That(TotalIlStack.TryValidate(body, static _ => true, out _), Is.False);
    }

    [Test]
    public void StringWidensToObjectWhenJoinedOnStackAndLowersCleanly()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "IlSubtyping",
            [
                CSharpSyntaxTree.ParseText(
                    """
                    public static class Library
                    {
                        public static object Pick(bool flag, string text, object fallback) => flag ? text : fallback;
                    }
                    public static class Caller
                    {
                        public static object Target(bool flag, string text, object fallback) => Library.Pick(flag, text, fallback);
                    }
                    """
                ),
            ],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var caller = compilation.GetTypeByMetadataName("Caller")!;
        var target = caller.GetMembers("Target").OfType<IMethodSymbol>().Single();
        var syntax = (MethodDeclarationSyntax)target.DeclaringSyntaxReferences.Single().GetSyntax(token);
        var model = compilation.GetSemanticModel(syntax.SyntaxTree);
        var pick = compilation.GetTypeByMetadataName("Library")!.GetMembers("Pick").OfType<IMethodSymbol>().Single();
        var body = new TotalIlBody(
            pick,
            new string('0', 64),
            "library",
            [],
            true,
            4,
            [
                new(0, "Ldarg", 0),
                new(1, "Brtrue", 0, target: 4),
                new(2, "Ldarg", 2),
                new(3, "Br", 0, target: 5),
                new(4, "Ldarg", 1),
                new(5, "Ret", 0),
            ]
        );

        Assert.That(TotalIlStack.TryValidate(body, static _ => true, out var shapes), Is.True);
        Assert.That(shapes[5].HasValue, Is.True);
        Assert.That(shapes[5]!.Value[0].Accepts(SpecialType.System_Object), Is.True);

        var context = new TotalLoweringContext(new IrFactory(), target);
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(syntax, model, token)!,
            context,
            static _ => true,
            (method, _) => method.ContainingType.Name == "Library" ? body : null,
            token
        );

        Assert.That(lowered.Classification, Is.EqualTo(FrontendSubsetClassification.Exact));
    }

    [Test]
    public void StringWidensToObjectViaStlocAndRet()
    {
        var compilation = CSharpCompilation.Create(
            "IlStloc",
            [
                CSharpSyntaxTree.ParseText("public static class C { public static object Widen(string text) => text; }"),
            ],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var method = compilation.GetTypeByMetadataName("C")!.GetMembers("Widen").OfType<IMethodSymbol>().Single();
        var body = new TotalIlBody(
            method,
            new string('0', 64),
            "library",
            [SpecialType.System_Object],
            true,
            2,
            [new(0, "Ldarg", 0), new(1, "Stloc", 0), new(2, "Ldloc", 0), new(3, "Ret", 0)]
        );

        Assert.That(TotalIlStack.TryValidate(body, static _ => true, out _), Is.True);
    }

    [Test]
    public void ObjectNarrowingToStringStaysRejected()
    {
        var compilation = CSharpCompilation.Create(
            "IlNarrow",
            [
                CSharpSyntaxTree.ParseText(
                    """
                    public static class C
                    {
                        public static string Narrow(object value) => (string)value;
                        public static string PickString(bool flag, string text, object fallback) => flag ? text : (string)fallback;
                    }
                    """
                ),
            ],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var type = compilation.GetTypeByMetadataName("C")!;
        var direct = new TotalIlBody(
            type.GetMembers("Narrow").OfType<IMethodSymbol>().Single(),
            new string('0', 64),
            "library",
            [],
            true,
            2,
            [new(0, "Ldarg", 0), new(1, "Ret", 0)]
        );
        var joined = new TotalIlBody(
            type.GetMembers("PickString").OfType<IMethodSymbol>().Single(),
            new string('0', 64),
            "library",
            [],
            true,
            4,
            [
                new(0, "Ldarg", 0),
                new(1, "Brtrue", 0, target: 4),
                new(2, "Ldarg", 2),
                new(3, "Br", 0, target: 5),
                new(4, "Ldarg", 1),
                new(5, "Ret", 0),
            ]
        );

        Assert.That(TotalIlStack.TryValidate(direct, static _ => true, out _), Is.False);
        Assert.That(TotalIlStack.TryValidate(joined, static _ => true, out _), Is.False);
    }
}
