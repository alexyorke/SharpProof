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
        + "public struct Pair { public Counter Left; public int Right; }"
        + "public sealed class Box { public Counter Value; public readonly Counter ReadOnlyValue; }"
        + "public readonly struct ReadOnlyCounter { public readonly int Count; public ReadOnlyCounter(int c) { Count = c; } }";

    [TestCase("var a = new Counter[2]; a[0].Count = 3; a[1].Count = 4; return a[0].Count * 10 + a[1].Count;")]
    [TestCase("var a = new Counter[1]; a[0].Count = 10; a[0].Count += 2; return a[0].Count;")]
    [TestCase("var a = new Counter[1]; a[0].Count = 10; var x = a[0].Count++; var y = ++a[0].Count; return x * 1000 + y * 100 + a[0].Count;")]
    [TestCase("var a = new Counter[2]; int i = 0; a[i].Count = (i = 1); return a[0].Count * 10 + a[1].Count;")]
    [TestCase("Counter[]? a = null; try { a[0].Count = 1; } catch (System.NullReferenceException) { return 5; } return 0;")]
    [TestCase("var a = new Counter[1]; a[0].Count = 10; a[0].Count = (a[0].Count = 7); return a[0].Count;")]
    [TestCase("var a = new Pair2[1]; a[0].Count = 3; a[0].Total = 4; return a[0].Count * 10 + (int)a[0].Total;")]
    [TestCase("var a = new Pair2[1]; a[0].Total = 4; a[0].Total += 5; a[0].Count++; return a[0].Count * 100 + (int)a[0].Total;")]
    [TestCase("Pair p = default; p.Left.Count = 2; p.Left.Count += (p.Right = 4); return p.Left.Count * 10 + p.Right;")]
    [TestCase("Pair p = default; p.Left.Count = 3; var before = p.Left.Count++; return before * 10 + p.Left.Count;")]
    [TestCase("var a = new Pair[2]; int i = 0; a[0].Left.Count = 2; a[i++].Left.Count += (a[0].Right = 4); return a[0].Left.Count * 100 + a[0].Right * 10 + i;")]
    [TestCase("var a = new Pair[1]; a[0].Left.Count = 3; a[0].Left.Count += (a[0].Left.Count = 5); return a[0].Left.Count;")]
    [TestCase("var a = new Pair[1]; int i = 0; try { a[1].Left.Count = i++; } catch (System.IndexOutOfRangeException) { return i; } return -1;")]
    [TestCase("Pair p = default; p.Left.Count = int.MaxValue; try { checked { ++p.Left.Count; } } catch (System.OverflowException) { return p.Left.Count; } return -1;")]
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

    [TestCase("Pair p = default; bool h = true; p.Left.Count = 3; p.Left.Count += h ? (p.Left.Count = 5) : 1; return p.Left.Count;")]
    [TestCase("var a = new Pair[2]; bool h = true; int i = 0; a[0].Left.Count = 2; a[i++].Left.Count += h ? (a[0].Right = 4) : 1; return a[0].Left.Count * 100 + a[0].Right * 10 + i;")]
    [TestCase("var a = new Pair[1]; bool h = true; int i = 0; try { a[1].Left.Count = h ? i++ : 0; } catch (System.IndexOutOfRangeException) { return i; } return -1;")]
    [TestCase("var a = new Pair[1]; var other = a; ref int n = ref a[0].Left.Count; a = new Pair[1]; other[0].Right = 4; n++; return other[0].Left.Count * 10 + other[0].Right;")]
    [TestCase("var a = new Pair[2]; ref Pair p = ref a[0]; p.Left.Count = 3; p.Left.Count += (a[0].Right = 4); return a[0].Left.Count * 10 + p.Right;")]
    [TestCase("var a = new Pair[1]; a[0].Left.Count = 3; ref int n = ref a[0].Left.Count; bool h = true; n += h ? (a[0].Left.Count = 5) : 1; return n;")]
    public void BranchesAndRefAliasesRetainTheOriginalAddress(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", Types);
        var expected = subject.Invoke([]);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var result = subject.Execute(lowered, []);
        Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), result.Unsupported?.Detail);
        Assert.That(result.ConsumedApproximation, Is.False);
        Assert.That(result.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)expected!)));
    }

    [TestCase("int Target(Counter[] a) { a[0].Count = 3; return a[0].Count; }")]
    [TestCase("int Target(Counter[] a) { a[0].Count++; return a[0].Count; }")]
    [TestCase("int Target(Counter[] a) { return a[0].Count--; }")]
    [TestCase("int Target(Counter[] a) { a[0].Count += 2; return a[0].Count; }")]
    [TestCase("int Target(Counter[] a, int i, int v) { a[i].Count = v; return a[i].Count; }")]
    [TestCase("int Target(Counter[] a) { ref var r = ref At(a); r.Count = 3; return r.Count; } static ref Counter At(Counter[] a) => ref a[0];")]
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

    [TestCase("int Target(Pair[] a) { a[0].Left.Count = 3; return a[0].Left.Count; }")]
    [TestCase("int Target() { Pair p = default; p.Left.Count = 3; return p.Left.Count; }")]
    public void NestedFieldPlacesUseTheSameStorageAsTheirContainingStruct(string member)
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

    [TestCase("Counter c = default; ref int r = ref c.Count; r = 5; return c.Count;")]
    [TestCase("Counter c = new Counter(1); ref int r = ref c.Count; c.Count = 9; return r;")]
    [TestCase("Counter c = new Counter(2); ref readonly int r = ref c.Count; c.Count = 7; return r;")]
    [TestCase("Pair p = new Pair { Left = new Counter(1), Right = 2 }; ref int r = ref p.Left.Count; r += 3; return p.Left.Count * 10 + p.Right;")]
    [TestCase("Counter c = new Counter(1); ref int r = ref c.Count; c = new Counter(8); return r;")]
    [TestCase("var b = new Box { Value = new Counter(3) }; var other = b; ref int r = ref b.Value.Count; b = new Box { Value = new Counter(99) }; r += 4; return other.Value.Count * 100 + b.Value.Count;")]
    public void RefLocalBoundToModeledStructFieldRunsLikeTheCompiledCode(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", Types);
        var expected = subject.Invoke([]);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var result = subject.Execute(lowered, []);
        Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), result.Unsupported?.Detail);
        Assert.That(result.ConsumedApproximation, Is.False);
        Assert.That(result.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)expected!)));
    }

    [TestCase("int Target(Counter c) { ref int r = ref c.Count; r++; return c.Count; }")]
    [TestCase("int Target(Counter c) { ref readonly int r = ref c.Count; return r; }")]
    [TestCase("int Target(in Counter c) { ref readonly int r = ref c.Count; return r; }")]
    public void RefLocalBoundToStructParameterFieldLowersExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, Types, languageVersion: LanguageVersion.CSharp13);
        subject.Context.AdmitsReferenceParameters = true;
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target() { Counter c = default; System.Func<int> f = () => c.Count; ref int r = ref c.Count; r = 5; return f(); }")]
    [TestCase("int Target(ReadOnlyCounter c) { ref readonly int r = ref c.Count; return r; }")]
    [TestCase("int Target(Box b) { ref readonly int r = ref b.ReadOnlyValue.Count; return r; }")]
    public void UnsupportedStructFieldRefLocalsStayClosed(string member)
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

        Assert.That(lowered.IsExact, Is.False);
    }
}
