using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class SourceConstructorReferenceTests
{
    private const string Declarations = """
        public struct State<T> { public T Value; }
        public sealed class Failure : System.Exception
        {
            public Failure(string message, ref State<int> state, bool fail) : base(message)
            {
                state.Value = 1;
                if (fail) throw new System.Exception();
            }

            public Failure(ref int x) : base("write") { x++; }
            public Failure(ref int x, ref int y) : base("pair") { x++; y++; }
            public Failure(ref int x, in int y, bool copy) : base("mixed") { if (copy) x = y; }
            public Failure(string message, out int x) : base(message) { x = 1; }
        }
        """;

    [TestCase(
        "public sealed class P : System.Exception { public P(ref int v) : base(\"m\") { v = 1; } }",
        "object Target(int x) => new P(ref x);"
    )]
    [TestCase(
        "public struct S { public int A; } public sealed class P : System.Exception { public P(ref S s) : base(\"m\") { s.A = 1; } }",
        "object Target(S s) => new P(ref s);"
    )]
    public void AWritableParameterIsInvalidatedAfterTheCall(string declaration, string member)
    {
        using var subject = TypedProgramSubject.Create(member, declaration);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());

        var parameter = subject.Context.Parameters.Single();
        var block = result.Program.Blocks.Single(block => block.Instructions.OfType<IrCallInstruction>().Any());
        var after = block.Instructions.SkipWhile(instruction => instruction is not IrCallInstruction).Skip(1).ToArray();
        var unknowns = after.OfType<IrHavocInstruction>().SelectMany(havoc => havoc.Variables).ToHashSet();
        Assert.That(after.OfType<IrAssignInstruction>().Any(assign => assign.Target == parameter.Current &&
            assign.Value is IrVariableTerm value && unknowns.Contains(value.Variable)), Is.True);
    }

    [TestCase("object Target(ref State<int> state) => new Failure(\"message\", ref state, false);")]
    [TestCase("void Target(ref State<int> state) => throw new Failure(fail: false, state: ref state, message: \"bad\");")]
    [TestCase("object Target(ref int state) => new Failure(ref state);")]
    [TestCase("object Target(out int state) => new Failure(\"message\", out state);")]
    public void ConstructionExposesCallerStorageBeforeTheExceptionalExit(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Declarations);
        subject.Context.AdmitsReferenceParameters = true;
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());

        var binding = subject.Context.Parameters.Single();
        var block = result.Program.Blocks.Single(block => block.Instructions.OfType<IrCallInstruction>().Any());
        var call = block.Instructions.OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        var after = block.Instructions.SkipWhile(instruction => instruction != call).Skip(1).ToArray();
        var unknowns = after.OfType<IrHavocInstruction>().SelectMany(havoc => havoc.Variables).ToHashSet();
        Assert.That(after.OfType<IrAssignInstruction>().Any(assign => assign.Target == binding.Current &&
            assign.Value is IrVariableTerm value && unknowns.Contains(value.Variable)), Is.True);
        Assert.That(after.OfType<IrWriteInstruction>().Any(write => write.Region == IrWriteRegion.Parameter), Is.True);
        Assert.That(after.OfType<IrAssignInstruction>().Any(assign => assign.Target == binding.Entry), Is.False);
    }

    [TestCase("int Target() { int x = 0; new Failure(ref x); return x; }")]
    [TestCase("int Target(int a, int b) { new Failure(ref a, ref b); return a + b; }")]
    [TestCase("int Target(int a, int b) { new Failure(ref a, in b, true); return a; }")]
    [TestCase("int Target() { new Failure(\"message\", out var x); return x; }")]
    [TestCase("int Target() { int x = 0; try { new Failure(ref x); } catch { return x; } return x; }")]
    public void WritesToLocalStorageSurviveConstructorControlFlow(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Declarations);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var calls = result.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>();
        Assert.That(calls.Any(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
    }

    [TestCase("object Target(int x) => new Failure(ref x, ref x);")]
    [TestCase("object Target(int x) => new Failure(ref x, in x, true);")]
    public void OverlappingAddressesReachOneUnknownConstructor(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Declarations);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [Test]
    public void TheFallbackRequiresOpaqueCallsAndCheckedPreconditions()
    {
        const string member = "object Target(int x) => new Failure(ref x);";
        using var direct = TypedProgramSubject.Create(member, Declarations);
        Assert.That(direct.LowerSourceCalls().IsExact, Is.False);
        using var uncheckedContract = TypedProgramSubject.Create(member, Declarations);
        var result = RoslynProgramLowering.LowerCandidate(
            uncheckedContract.Graph,
            uncheckedContract.Context,
            static _ => false,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        Assert.That(result.IsExact, Is.False);
    }
}
