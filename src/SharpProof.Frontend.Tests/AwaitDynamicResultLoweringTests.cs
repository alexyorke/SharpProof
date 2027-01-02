using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class AwaitDynamicResultLoweringTests
{
    private const string Helpers = """
        public struct DynamicAwaitable
        {
            public DynamicAwaiter GetAwaiter() => default;
        }
        public struct DynamicAwaiter : System.Runtime.CompilerServices.INotifyCompletion
        {
            public bool IsCompleted => true;
            public dynamic GetResult() => 1;
            public void OnCompleted(System.Action continuation) { }
        }
        public interface IDynamicAwaitable { DynamicAwaiter GetAwaiter(); }
        """;

    // Pattern-based await on a statically typed awaitable binds GetAwaiter
    // without the runtime binder, so a dynamic GetResult result only needs
    // object storage and shares the generic opaque-await path. These cases
    // abstained with UnsupportedOperationKind before the dynamic branch of
    // LowerAwait learned to fall through for non-dynamic awaited types.
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(DynamicAwaitable a) => await a;")]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(IDynamicAwaitable a) => await a;")]
    [TestCase("async System.Threading.Tasks.Task Target(DynamicAwaitable a) { await a; }")]
    [TestCase("async System.Threading.Tasks.Task Target() { var a = new DynamicAwaitable(); await a; }")]
    public void StaticallyBoundAwaitablesWithDynamicResultsLowerWithUnknownAwait(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Helpers, admitsAsync: true, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(OpaqueMembers(subject, lowering), Does.Contain("await"));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void BareDynamicAwaitableFollowsOpaqueCalls(bool opaque)
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<dynamic> Target(dynamic value) => await value;",
            Helpers,
            admitsAsync: true,
            admitsUnknownCalls: true
        );

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: opaque);
        Assert.That(lowering.IsExact, Is.EqualTo(opaque), lowering.Classification.Abstention.ToString());
        if (opaque)
        {
            Assert.That(OpaqueMembers(subject, lowering), Does.Contain("await"));
        }
    }

    private static ImmutableArray<string> OpaqueMembers(TypedProgramSubject subject, FrontendProgramLoweringResult lowering)
    {
        return
        [
            .. lowering
                .Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrCallInstruction>()
                .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name))
                .Where(static name => name.StartsWith("opaque-call:", StringComparison.Ordinal))
                .Select(static name => name["opaque-call:".Length..]),
        ];
    }
}
