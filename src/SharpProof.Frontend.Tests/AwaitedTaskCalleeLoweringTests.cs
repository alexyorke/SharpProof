using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// An awaited source Task callee whose frame cannot be prepared, such as a recursive call, runs as an unknown call whose task
// is awaited as an unknown call.
[TestFixture]
public sealed class AwaitedTaskCalleeLoweringTests
{
    [TestCase("async System.Threading.Tasks.Task<int> Target(int x) { return x > 0 ? await Target(x - 1).ConfigureAwait(false) : 0; }")]
    [TestCase("async System.Threading.Tasks.Task Target(int x) { if (x > 0) { await Target(x - 1); } }")]
    [TestCase(
        "async System.Threading.Tasks.Task<int> Target(System.ArraySegment<int> a) { return await Size(a); } "
            + "private static async System.Threading.Tasks.Task<int> Size<T>(System.ArraySegment<T> a) { return a.Count; }"
    )]
    public void AnAwaitedTaskCalleeWithoutAFrameRunsAsAnUnknownCallAndAnUnknownAwait(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsAsync: true);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        // The call to the callee and the await of its task are two unknown calls.
        var calls = lowering
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name))
            .ToArray();

        Assert.That(calls, Does.Contain("opaque-call:await"));
        Assert.That(
            calls.Count(static name =>
                name.StartsWith("opaque-call:", StringComparison.Ordinal)
                && !name.StartsWith("opaque-call:async-", StringComparison.Ordinal)
            ),
            Is.GreaterThanOrEqualTo(2)
        );
    }

    private static FrontendProgramLoweringResult Lower(TypedProgramSubject subject)
    {
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsAsync = true,
        };
        return RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
    }
}
