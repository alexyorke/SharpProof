using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// IL a compiler does not emit is rejected before anything is allocated for it.
[TestFixture]
public sealed class TotalIlStackBoundaryTests
{
    [TestCase("M", "Ldarg,Ret")]
    [TestCase("Add", "Ldc_i4,Ldc_i8,Add,Ret")]
    [TestCase("Call", "Call,Ret")]
    public void AStackShapeTheModelDoesNotHoldIsRejected(string name, string codes)
    {
        System.ArgumentNullException.ThrowIfNull(codes);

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
}
