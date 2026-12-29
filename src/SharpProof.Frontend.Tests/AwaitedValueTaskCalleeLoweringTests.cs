using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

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
        var unknown = Lower(subject);

        Assert.That(unknown.IsExact, Is.True, unknown.Classification.Abstention.ToString());
        Assert.That(
            unknown.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Count(),
            Is.GreaterThanOrEqualTo(2)
        );
    }

    [TestCase("Task", "int")]
    [TestCase("Task", "Box<int>")]
    public void AnAwaitedTaskCalleeExpands(string task, string argument)
    {
        using var subject = Create(task, argument);
        var (expanded, session) = Attempt(subject);

        Assert.That(expanded.IsExact, Is.True, expanded.Classification.Abstention.ToString());
        Assert.That(session.BoundExpansion, Is.True);
    }

    [Test]
    public void AnAwaitedValueTaskCalleeThatExpandsKeepsItsBody()
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<int> Target(int x) { return await Callee(x).ConfigureAwait(false); }\n"
                + "private static async System.Threading.Tasks.ValueTask<int> Callee(int x) { return x + 1; }",
            "",
            admitsAsync: true
        );
        var (expanded, _) = Attempt(subject);

        Assert.That(expanded.IsExact, Is.True, expanded.Classification.Abstention.ToString());
        Assert.That(
            Lower(subject).Program.Blocks.SelectMany(static block => block.Instructions).Count(),
            Is.EqualTo(expanded.Program.Blocks.SelectMany(static block => block.Instructions).Count())
        );
    }

    private static TypedProgramSubject Create(string task, string argument)
    {
        ArgumentNullException.ThrowIfNull(task);
        ArgumentNullException.ThrowIfNull(argument);
        return TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<int> Target(int x) { var b = await Callee<"
                + argument
                + ">(x).ConfigureAwait(false); return b.Count; }\n"
                + "private static async System.Threading.Tasks."
                + task
                + "<Box<T>> Callee<T>(int x) { await System.Threading.Tasks.Task.Yield(); return new Box<T>(); }",
            Types,
            admitsAsync: true
        );
    }

    private static TotalLoweringContext Context(TypedProgramSubject subject)
    {
        return new(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true, AdmitsAsync = true };
    }

    private static (FrontendProgramLoweringResult Result, TotalSourceCallSession Session) Attempt(TypedProgramSubject subject)
    {
        var session = TotalSourceCallSession.CreatePrepared(
            subject.Compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true,
            budgetScale: 8,
            unknownInitializerCalls: true
        );
        return (
            new RoslynTotalProgramLowerer(Context(subject), TestContext.CurrentContext.CancellationToken, session)
            {
                StopAtFirstAbstention = true,
            }.Lower(subject.Graph),
            session
        );
    }

    private static FrontendProgramLoweringResult Lower(TypedProgramSubject subject)
    {
        return RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            Context(subject),
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
    }
}
