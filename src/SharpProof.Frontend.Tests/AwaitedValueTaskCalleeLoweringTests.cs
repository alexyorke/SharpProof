using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// An awaited source async callee runs its body. A generic callee returning a ValueTask of a constructed type could not be
// expanded, which made its caller inexact. The caller is lowered once more with such callees refused
// (CalleeExtension.ExpandedAwaitedCallee): the call is then an unknown call that may do anything, and its await an unknown
// await. Every other lowering of the caller comes first, so no callee that expands is lost.
[TestFixture]
public sealed class AwaitedValueTaskCalleeLoweringTests
{
    private const string Types = "public class Box<T> { public int Count; public T? Value; }";

    [TestCase("int")]
    [TestCase("string")]
    [TestCase("Box<int>")]
    [TestCase("object")]
    [TestCase("int[]")]
    [TestCase("System.DateTime")]
    public void AnAwaitedGenericValueTaskCalleeRunsAsAnUnknownCallAndAnUnknownAwait(string argument)
    {
        using var subject = Create("ValueTask", argument);
        var (expanded, session) = Attempt(subject, CalleeExtension.None);
        Assert.That(expanded.IsExact, Is.False);
        Assert.That(session.BoundExtensions & CalleeExtension.ExpandedAwaitedCallee, Is.EqualTo(CalleeExtension.ExpandedAwaitedCallee));
        var (unknown, _) = Attempt(subject, CalleeExtension.ExpandedAwaitedCallee);
        Assert.That(unknown.IsExact, Is.True, unknown.Classification.Abstention.ToString());
        // The call to the callee and the await of its task are two unknown calls.
        Assert.That(unknown.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Count(), Is.GreaterThanOrEqualTo(2));
        Assert.That(Lower(subject).IsExact, Is.True);
    }

    // A callee returning a Task, or a non-generic ValueTask, expands, and is never refused its body.
    [TestCase("Task", "int")]
    [TestCase("Task", "Box<int>")]
    public void AnAwaitedTaskCalleeExpands(string task, string argument)
    {
        using var subject = Create(task, argument);
        var (expanded, session) = Attempt(subject, CalleeExtension.None);
        Assert.That(expanded.IsExact, Is.True, expanded.Classification.Abstention.ToString());
        Assert.That(session.BoundExtensions & CalleeExtension.ExpandedAwaitedCallee, Is.EqualTo(CalleeExtension.None));
    }

    [Test]
    public void AnAwaitedValueTaskCalleeThatExpandsKeepsItsBody()
    {
        using var subject = TypedProgramSubject.Create("async System.Threading.Tasks.Task<int> Target(int x) { return await Callee(x).ConfigureAwait(false); }\n" +
            "private static async System.Threading.Tasks.ValueTask<int> Callee(int x) { return x + 1; }", "", admitsAsync: true);
        var (expanded, session) = Attempt(subject, CalleeExtension.None);
        Assert.That(expanded.IsExact, Is.True, expanded.Classification.Abstention.ToString());
        // The retry that refuses it was never needed, and the first lowering is the one returned.
        Assert.That(Lower(subject).Program.Blocks.SelectMany(static block => block.Instructions).Count(),
            Is.EqualTo(expanded.Program.Blocks.SelectMany(static block => block.Instructions).Count()));
        Assert.That(session.BoundExtensions & CalleeExtension.ExpandedAwaitedCallee, Is.EqualTo(CalleeExtension.ExpandedAwaitedCallee));
    }

    private static TypedProgramSubject Create(string task, string argument)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(argument);
        return TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<int> Target(int x) { var b = await Callee<" + argument + ">(x).ConfigureAwait(false); return b.Count; }\n" +
            "private static async System.Threading.Tasks." + task + "<Box<T>> Callee<T>(int x) { await System.Threading.Tasks.Task.Yield(); return new Box<T>(); }",
            Types, admitsAsync: true);
    }

    private static TotalLoweringContext Context(TypedProgramSubject subject)
    {
        return new(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true, AdmitsAsync = true };
    }

    // One lowering with the work of the retries and `refused` refused.
    private static (FrontendProgramLoweringResult Result, TotalSourceCallSession Session) Attempt(TypedProgramSubject subject, CalleeExtension refused)
    {
        var session = TotalSourceCallSession.CreatePrepared(subject.Compilation, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true, refuseCalleeExtensions: refused, budgetScale: 8, unknownInitializerCalls: true);
        return (new RoslynTotalProgramLowerer(Context(subject), TestContext.CurrentContext.CancellationToken, session) { StopAtFirstAbstention = true }.Lower(subject.Graph), session);
    }

    private static FrontendProgramLoweringResult Lower(TypedProgramSubject subject)
    {
        return RoslynProgramLowering.LowerCandidate(subject.Graph, Context(subject), static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
    }
}
