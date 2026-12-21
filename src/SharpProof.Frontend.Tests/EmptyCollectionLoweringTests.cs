using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// `[]` whose target is an array, or IEnumerable<T>, IReadOnlyCollection<T> or IReadOnlyList<T>, is the cached empty
// array of the element type that the compiler returns, as `Array.Empty<T>()`; its boundary is recorded at the
// expression, because initializing the cache may allocate.
[TestFixture]
public sealed class EmptyCollectionLoweringTests
{
    [TestCase("int[] value = []; return value.Length + x;", 3, 3)]
    [TestCase("string[] value = []; return value.Length + x;", 3, 3)]
    [TestCase("return Length([]) + x;", 3, 3, "static int Length(int[] values) { return values.Length; }")]
    [TestCase("return x + Make().Length;", 3, 3, "static int[] Make() { return []; }")]
    // The lowering of a protected region holds the model as the rest of the body does.
    [TestCase("try { return x; } catch (System.InvalidOperationException) { int[] value = []; return value.Length; }", 3, 3)]
    [TestCase("try { int[] value = []; return value.Length + x; } finally { x++; }", 3, 3)]
    public void AnArrayLowersExactly(string body, int input, int expected, string members = "")
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(members);
        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " } " + members);
        Assert.That(subject.Invoke([input]), Is.EqualTo(expected));
        var lowering = subject.LowerSourceCalls(true, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    // A cast of the expression to its own type is an identity conversion over it, which is the expression.
    [TestCase("int[] value = (int[])[]; return x + value.Length;", 3, 3)]
    [TestCase("string[] value = (string[])[]; return x + value.Length;", 3, 3)]
    public void AnIdentityCastOfAnEmptyArrayLowersExactly(string body, int input, int expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " }");
        Assert.That(subject.Invoke([input]), Is.EqualTo(expected));
        var lowering = subject.LowerSourceCalls(true, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var cast = subject.Graph.OriginalOperation.DescendantsAndSelf().OfType<IConversionOperation>()
            .Single(static conversion => conversion.Operand is ICollectionExpressionOperation);
        Assert.That(CSharpOperationSemantics.EmptyCollectionElement(cast), Is.Not.Null);
    }

    // An interface holds the array as any widened array is held, which only the lowering of a claim admits.
    [TestCase("System.Collections.Generic.IEnumerable<int> value = []; return x + 1;", 3, 4)]
    [TestCase("System.Collections.Generic.IReadOnlyCollection<string> value = []; return x + 1;", 3, 4)]
    [TestCase("System.Collections.Generic.IReadOnlyList<int> value = []; return x + 1;", 3, 4)]
    [TestCase("return Count([]) + x;", 3, 3, "static int Count(System.Collections.Generic.IEnumerable<string> values) { return 0; }")]
    public void AnInterfaceLowersExactlyInTheLoweringOfAClaim(string body, int input, int expected, string members = "")
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(members);
        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " } " + members);
        Assert.That(subject.Invoke([input]), Is.EqualTo(expected));
        var lowering = Lower(subject, verified: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    // Two empty collections of one element type are one array, as two calls of Array.Empty are.
    [TestCase("int[] a = []; int[] b = []; return a == b;")]
    [TestCase("int[] a = []; return a == System.Array.Empty<int>();")]
    public void EmptyCollectionsOfOneElementTypeAreOneArray(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create("bool Target(int x) { " + body + " }");
        Assert.That(subject.Invoke([0]), Is.EqualTo(true));
        var lowering = subject.LowerSourceCalls(true, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var replay = subject.Execute(lowering, [0]);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.Boolean, Is.True);
    }

    // The boundary of the call is recorded once at the expression: it may allocate, and nothing else.
    [Test]
    public void TheExpressionRecordsTheAllocationBoundaryOfTheCachedArray()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { int[] value = []; return x; }");
        var lowering = Lower(subject, verified: false);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToList();
        Assert.That(calls, Has.Count.EqualTo(1));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, calls[0].Operation), Is.EqualTo(IrOpaqueCallEffects.Allocates));
    }

    // Without a model of Array.Empty the compiler's call is not modeled, so neither is the expression.
    [TestCase("int[] value = []; return x;")]
    [TestCase("System.Collections.Generic.IEnumerable<int> value = []; return x;")]
    public void WithoutAModelOfArrayEmptyTheExpressionIsNotLowered(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " }");
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    // An interface holds the array as any widened array is held, which the lowering admits with unknown calls.
    [Test]
    public void AnInterfaceNeedsTheLoweringThatAdmitsAWidenedArray()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { System.Collections.Generic.IEnumerable<int> value = []; return x; }");
        Assert.That(subject.LowerSourceCalls(true).IsExact, Is.False);
    }

    // ICollection<T> and IList<T> hold a fresh list, and an array of elements the model does not hold stays out.
    [TestCase("System.Collections.Generic.ICollection<int> value = []; return x;")]
    [TestCase("System.Collections.Generic.IList<string> value = []; return x;")]
    [TestCase("System.Collections.Generic.IEnumerable<int[]> value = []; return x;")]
    [TestCase("int[][] value = []; return x;")]
    public void OtherTargetsStayUnlowered(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " }");
        Assert.That(Lower(subject, verified: true).IsExact, Is.False);
    }

    // Only the body being verified holds the array as an interface: a callee that returns one stays an unknown call, as does a
    // class the body constructs when its initializer holds one, because the worker cannot replay the counterexample of a claim
    // about one (the run would fail). An array held as an array is expanded there, so its boundary is recorded.
    [TestCase("return Make() != null ? x : 0;", "static System.Collections.Generic.IEnumerable<int> Make() { return []; }", "", 0)]
    [TestCase("return Make() != null ? x : 0;", "static int[] Make() { return []; }", "", 1)]
    [TestCase("System.Collections.Generic.IEnumerable<int> value = []; return x;", "", "", 1)]
    public void AnInterfaceViewIsLoweredOnlyInTheBodyBeingVerified(string body, string members, string types, int boundaries)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(members);
        ArgumentNullException.ThrowIfNull(types);
        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " } " + members, types);
        var lowering = Lower(subject, verified: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var allocations = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Count(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.Allocates);
        Assert.That(allocations, Is.EqualTo(boundaries));
    }

    // The initializers of a class the body constructs are that class's code, so an interface view in one keeps its refusal.
    [Test]
    public void AnInterfaceViewInAConstructedClassInitializerKeepsItsRefusal()
    {
        const string construct = "int Target(int x) { var h = new Holder(); return x; }";
        using var refused = TypedProgramSubject.Create(construct, "public sealed class Holder { private readonly System.Collections.Generic.IEnumerable<int> _a = []; }");
        Assert.That(Lower(refused, verified: true).IsExact, Is.False);
        using var scalar = TypedProgramSubject.Create(construct, "public sealed class Holder { private readonly int _a = 1; }");
        Assert.That(Lower(scalar, verified: true).IsExact, Is.True);
    }

    // A callee's collection binds only as the lowering admits it: a retry that refuses the extension leaves the callee
    // an unknown call.
    [TestCase(false, true)]
    [TestCase(true, false)]
    public void ACalleesCollectionBindsUnlessTheRetryRefusesIt(bool refuse, bool bound)
    {
        const string member = "int Target(Box box, int x) { return box.Run(x); }";
        const string types = "public sealed class Box { public int Run(int x) { int[] value = []; return x; } }";
        using var subject = TypedProgramSubject.Create(member, types);
        var session = TotalSourceCallSession.CreatePrepared(subject.Compilation, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true, resolveScalarModel: ArrayEmpty(subject),
            refuseCalleeExtensions: refuse ? CalleeExtension.All : CalleeExtension.None);
        var lowered = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session)
            .Lower(subject.Graph);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That((session.BoundExtensions & CalleeExtension.EmptyCollection) != CalleeExtension.None, Is.EqualTo(bound));
    }

    // The body being verified always admits it, whatever the retry refuses.
    [Test]
    public void TheVerifiedBodyAdmitsACollectionWhateverTheRetryRefuses()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { int[] value = []; return x; }");
        var session = TotalSourceCallSession.CreatePrepared(subject.Compilation, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true, resolveScalarModel: ArrayEmpty(subject),
            refuseCalleeExtensions: CalleeExtension.All);
        var lowered = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session)
            .Lower(subject.Graph);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    private static FrontendProgramLoweringResult Lower(TypedProgramSubject subject, bool verified)
    {
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = verified };
        return RoslynProgramLowering.LowerCandidate(subject.Graph, context, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, ArrayEmpty(subject), opaqueCalls: true);
    }

    private static Func<IMethodSymbol, TotalScalarCallModel?> ArrayEmpty(TypedProgramSubject subject)
    {
        return method => method.IsStatic && method.ContainingType.SpecialType == SpecialType.System_Array && method.Name == "Empty" &&
            method.Arity == 1 && method.Parameters.IsEmpty && CSharpOperationSemantics.IsReferenceDomain(method.ReturnType)
            ? new(0, _ => CSharpOperationSemantics.ArrayEmpty(subject.Factory, new RoslynTypeMapper(subject.Factory).GetTypeId(method.ReturnType)),
                effects: IrOpaqueCallEffects.Allocates) : null;
    }
}
