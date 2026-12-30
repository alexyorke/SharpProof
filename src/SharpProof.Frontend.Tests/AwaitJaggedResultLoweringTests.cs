using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class AwaitJaggedResultLoweringTests
{
    private const string Helpers = """
        public static partial class H
        {
            public static partial System.Threading.Tasks.Task<int[][]> LoadJagged();
            public static partial System.Threading.Tasks.Task<string[][][]> LoadTriple();
        }
        public static partial class H
        {
            public static partial async System.Threading.Tasks.Task<int[][]> LoadJagged() { await System.Threading.Tasks.Task.Yield(); return null!; }
            public static partial async System.Threading.Tasks.Task<string[][][]> LoadTriple() { await System.Threading.Tasks.Task.Yield(); return null!; }
        }
        """;

    // Every case awaited a jagged array that was not the enclosing method's
    // returned type. The await gate admitted such results only when they
    // equalled the returned type, so each case abstained with
    // UnsupportedOperationKind ("Await of array") before the gate was unified
    // on the admitted-array predicate.
    [TestCase("async System.Threading.Tasks.Task Target() { await H.LoadJagged(); }", true)]
    [TestCase("async System.Threading.Tasks.Task Target() { await H.LoadTriple(); }", true)]
    [TestCase("async System.Threading.Tasks.Task<int> Target() { var x = await H.LoadJagged(); return x.Length; }", true)]
    [TestCase("async System.Threading.Tasks.Task Target() { var x = await H.LoadJagged(); _ = x[0]; }", true)]
    [TestCase("async System.Threading.Tasks.Task Target() { await H.LoadJagged().ConfigureAwait(false); }", true)]
    [TestCase("async System.Threading.Tasks.Task Target() { var t = H.LoadJagged(); await t; }", true)]
    [TestCase("async System.Threading.Tasks.Task Target(int[][] a) { await System.Threading.Tasks.Task.FromResult(a); }", false)]
    [TestCase("async System.Threading.Tasks.Task<byte> Target(System.Threading.Tasks.Task<byte[][]> task) => (await task)[0][0];", true)]
    [TestCase("async System.Threading.Tasks.Task<int> Target(System.Threading.Tasks.Task<byte[][]> task) { var rows = await task; return rows.Length; }", true)]
    [TestCase("async System.Threading.Tasks.Task<int[][]> Target() => await H.LoadJagged();", true)]
    public void AwaitedJaggedResultsLowerOutsideReturnedType(string member, bool expectsOpaqueAwait)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Helpers, admitsAsync: true, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        if (expectsOpaqueAwait)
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
