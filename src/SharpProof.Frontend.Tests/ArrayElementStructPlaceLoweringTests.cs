using System.Numerics;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A leaf field place on a modeled-struct array element (`a[i].Count = v`,
// `a[i].Count++`, `a[i].Count += v`) is a read-modify-write of the element:
// the array reference and index are evaluated once (pinned), the index is
// bounds-guarded, and the element is loaded fresh at store time so side
// effects in the right-hand side cannot redirect the store.
[TestFixture]
public sealed class ArrayElementStructPlaceLoweringTests
{
    private const string Types =
        "public struct Counter { public int Count; public Counter(int c) { Count = c; } public void Bump() { Count++; } } "
        + "public struct Pair2 { public int Count; public long Total; } "
        + "public struct Pair { public Counter Left; public int Right; }";

    [TestCase("var a = new Counter[2]; a[0].Count = 3; a[1].Count = 4; return a[0].Count * 10 + a[1].Count;")]
    [TestCase("var a = new Counter[1]; a[0].Count = 10; a[0].Count += 2; return a[0].Count;")]
    [TestCase("var a = new Counter[1]; a[0].Count = 10; var x = a[0].Count++; var y = ++a[0].Count; return x * 1000 + y * 100 + a[0].Count;")]
    [TestCase("var a = new Counter[2]; int i = 0; a[i].Count = (i = 1); return a[0].Count * 10 + a[1].Count;")]
    [TestCase("Counter[]? a = null; try { a[0].Count = 1; } catch (System.NullReferenceException) { return 5; } return 0;")]
    [TestCase("var a = new Counter[1]; a[0].Count = 10; a[0].Count = (a[0].Count = 7); return a[0].Count;")]
    [TestCase("var a = new Pair2[1]; a[0].Count = 3; a[0].Total = 4; return a[0].Count * 10 + (int)a[0].Total;")]
    [TestCase("var a = new Pair2[1]; a[0].Total = 4; a[0].Total += 5; a[0].Count++; return a[0].Count * 100 + (int)a[0].Total;")]
    public void AModeledStructLeafPlaceOnAnArrayElementRunsLikeTheCompiledCode(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", Types);
        var expected = subject.Invoke([]);
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var execution = subject.Execute(lowering, []);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), execution.Unsupported?.Detail);
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(
            execution.ReturnValue!.IntegerNumericValue,
            Is.EqualTo(new BigInteger(System.Convert.ToInt32(expected, System.Globalization.CultureInfo.InvariantCulture)))
        );
    }

    [TestCase("int Target(Counter[] a) { a[0].Count = 3; return a[0].Count; }")]
    [TestCase("int Target(Counter[] a) { a[0].Count++; return a[0].Count; }")]
    [TestCase("int Target(Counter[] a) { return a[0].Count--; }")]
    [TestCase("int Target(Counter[] a) { a[0].Count += 2; return a[0].Count; }")]
    [TestCase("int Target(Counter[] a, int i, int v) { a[i].Count = v; return a[i].Count; }")]
    public void AModeledStructLeafPlaceOnAParameterArrayIsAdmitted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types, languageVersion: LanguageVersion.CSharp13);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    // Neighbours that must stay refused: only a leaf field directly on the
    // element is admitted. A further field hop from the element, a nested
    // local struct leaf, and a ref-return leaf keep their previous
    // UnsupportedOperationKind abstention.
    [TestCase("int Target(Pair[] a) { a[0].Left.Count = 3; return a[0].Left.Count; }")]
    [TestCase("int Target() { Pair p = default; p.Left.Count = 3; return p.Left.Count; }")]
    [TestCase("int Target(Counter[] a) { ref var r = ref At(a); r.Count = 3; return r.Count; } static ref Counter At(Counter[] a) => ref a[0];")]
    public void NonLeafStructPlacesOnArrayElementsStayRefused(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types, languageVersion: LanguageVersion.CSharp13);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.False, lowered.Classification.Abstention.ToString());
    }
}
