using System.Linq;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// Which nullable shapes a contract clause and a body lower exactly, and which they leave unmodeled.
[TestFixture]
public sealed class NullableLoweringBoundaryTests
{
    private const string Parameters = "(int? a, int? b, long? l, double? d, E? e, long x) => ";
    private const string Types =
        "public enum E { None, One } public enum B : byte { None, One } public static class S { public static int? Field; public static int? Get() => 1; }";

    [TestCase("a == x", false)]
    [TestCase("a == (int)x", true)]
    [TestCase("a == System.Environment.ProcessorCount", false)]
    [TestCase("(int?)a == 1", true)]
    [TestCase("(a + null) == 1", true)]
    [TestCase("(double?)a == 1.0", false)]
    [TestCase("(a + (int?)d) == 1", false)]
    [TestCase("(a + System.Environment.ProcessorCount) == 1", false)]
    [TestCase("checked(l * l) == 1L", true)]
    [TestCase("checked(a + b) == 1", true)]
    [TestCase("(a / b) == 1", true)]
    [TestCase("checked((byte?)a) == 1", true)]
    [TestCase("unchecked((long)a) == 1L", true)]
    [TestCase("checked((byte)l) == 1", true)]
    // Without a compilation the overflow context of a narrowing cast is unknown.
    [TestCase("(byte)l == 1", false)]
    [TestCase("((int?)d) == 1", false)]
    [TestCase("((int?)d).HasValue", false)]
    [TestCase("((int?)d).GetValueOrDefault() == 1", false)]
    [TestCase("a.GetValueOrDefault(System.Environment.ProcessorCount) == 1", false)]
    [TestCase("(a << 1) == 2", true)]
    [TestCase("(a >>> 1) == 2", true)]
    [TestCase("unchecked((long?)a) == 1L", true)]
    [TestCase("((long?)a) == 1L", false)]
    [TestCase("((int?)e) == 1", false)]
    [TestCase("((int?)e).HasValue", false)]
    [TestCase("((int?)e).GetValueOrDefault() == 1", false)]
    [TestCase("((int?)e + a) == 1", false)]
    [TestCase("(a + (int?)e) == 1", false)]
    [TestCase("((long?)(int?)e) == 1L", false)]
    [TestCase("((int?)x) == 1", false)]
    // A call is not a clause value, wherever it sits in a nullable shape.
    [TestCase("unchecked((long?)S.Get()) == 1L", false)]
    [TestCase("(unchecked((long?)S.Get()) + l) == 1L", false)]
    [TestCase("unchecked((long?)S.Get()).HasValue", false)]
    public void ClausesOverNullables(string expression, bool exact)
    {
        using var subject = TypedProgramSubject.Create("bool Target" + Parameters + expression + ";", Types);
        var method = subject
            .Compilation.SyntaxTrees.SelectMany(static tree => tree.GetRoot().DescendantNodes())
            .OfType<MethodDeclarationSyntax>()
            .Single(static declaration => declaration.Identifier.ValueText == "Target");
        var operation = subject.Compilation.GetSemanticModel(method.SyntaxTree).GetOperation(method.ExpressionBody!.Expression)!;

        var lowered = new RoslynTotalExpressionLowerer(subject.Context).LowerClause(operation);

        Assert.That(lowered.Classification.IsExact, Is.EqualTo(exact), lowered.Classification.Abstention.ToString());
    }

    [TestCase("int? n = (int?)d; return n ?? 0;", false)]
    [TestCase("int? n = (int?)(double)x; return n ?? 0;", false)]
    [TestCase("int? n = a + (int?)a; return n ?? 0;", true)]
    [TestCase("long? w = (long?)(int?)d; return (int)(w ?? 0);", false)]
    [TestCase("a += (int?)d; return a ?? 0;", false)]
    [TestCase("a += System.Environment.ProcessorCount; return a ?? 0;", false)]
    [TestCase("e++; return (int)(e ?? E.None);", true)]
    [TestCase("return a.Equals((object)(int?)d) ? 1 : 0;", false)]
    [TestCase("return a.Equals((object)System.Environment.ProcessorCount) ? 1 : 0;", false)]
    // Equals must propagate an unsupported field mutation even when an
    // assignment to an object local hides the boxing conversion.
    [TestCase("object o; return a.Equals(o = S.Field = b) ? 1 : 0;", true)]
    [TestCase("object o; return a.Equals(o = S.Field++) ? 1 : 0;", false)]
    [TestCase("var text = e.ToString(); return text.Length;", true)]
    [TestCase("return (d + d) > 1 ? 1 : 0;", false)]
    [TestCase("return ((int?)d + a) ?? 0;", false)]
    [TestCase("return (a + (int?)d) ?? 0;", false)]
    [TestCase("return -d > 0 ? 1 : 0;", false)]
    [TestCase("return -(int?)d ?? 0;", false)]
    [TestCase("return ((int?)d) == 1 ? 1 : 0;", false)]
    [TestCase("return ((int?)d).GetValueOrDefault();", false)]
    [TestCase("return checked(-a) ?? 0;", true)]
    [TestCase("return checked(l * l) > 1 ? 1 : 0;", true)]
    [TestCase("l = checked(l * l); l *= 3; return (int)(l ?? 0);", true)]
    [TestCase("object o = a; return o is int ? 1 : 0;", true)]
    [TestCase("int? n = (int?)e; return n ?? 0;", false)]
    [TestCase("a += (int?)e; return a ?? 0;", false)]
    [TestCase("a <<= 1; a >>= 1; a >>>= 1; return a ?? 0;", true)]
    [TestCase("return ((int?)e).GetValueOrDefault();", false)]
    [TestCase("return ((int?)e).HasValue ? 1 : 0;", false)]
    [TestCase("return ((int?)e) == 1 ? 1 : 0;", false)]
    [TestCase("return ((int?)e + a) ?? 0;", false)]
    [TestCase("return (a + (int?)e) ?? 0;", false)]
    [TestCase("return -(int?)e ?? 0;", false)]
    [TestCase("B? m = (B)x, n = B.One; return (m - n) ?? 0;", false)]
    [TestCase("B? m = (B)x; m++; return (int)(m ?? B.One);", false)]
    [TestCase("B? m = (B)x; return (int)((m - 1) ?? B.One);", false)]
    [TestCase("return a.Equals((object)(long)x) ? 1 : 0;", false)]
    [TestCase("return a.Equals(d) ? 1 : 0;", false)]
    [TestCase("return a.Equals((object)(int?)e) ? 1 : 0;", false)]
    public void BodiesOverNullables(string body, bool exact)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int? a, int? b, long? l, double? d, E? e, long x) { " + body + " }",
            Types
        );

        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.EqualTo(exact), lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void APatternNestedPastTheDepthLimitIsNotModeled()
    {
        var pattern = string.Join(" and ", Enumerable.Repeat("> 0", 300));
        using var subject = TypedProgramSubject.Create("int Target(int? a) => a is " + pattern + " ? 1 : 0;");

        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }
}
