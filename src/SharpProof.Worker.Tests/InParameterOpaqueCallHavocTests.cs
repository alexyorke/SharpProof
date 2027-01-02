using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class InParameterOpaqueCallHavocTests
{
    [Test]
    public async Task UnexpandedInIntMutatedViaUnsafeAsRefIsNotProven()
    {
        const string source = """
            using System.Runtime.CompilerServices;
            using SharpProof.Attributes;

            public static class Subject
            {
                static int Mut(in int x)
                {
                    ref int r = ref Unsafe.AsRef(in x);
                    r = unchecked(r + 1);
                    return r;
                }

                public static int Target(int x)
                {
                    Contract.Ensures(Contract.Result<int>() == 0);
                    int before = x;
                    Mut(in x);
                    return x - before;
                }
            }
            """;

        var result = await VerifySinglePostconditionAsync(source, native: true, TestContext.CurrentContext.CancellationToken);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), $"Native: {result.Outcome} ({result.Reason})");

        var legacy = await VerifySinglePostconditionAsync(source, native: false, TestContext.CurrentContext.CancellationToken);
        Assert.That(legacy.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), $"Legacy: {legacy.Outcome} ({legacy.Reason})");
    }

    [Test]
    public async Task UnexpandedInStructMutatedViaUnsafeAsRefIsNotProven()
    {
        const string source = """
            using System.Runtime.CompilerServices;
            using SharpProof.Attributes;

            public struct Box { public int V; }

            public static class Subject
            {
                static void Mut(in Box b)
                {
                    ref Box r = ref Unsafe.AsRef(in b);
                    r.V = 99;
                }

                public static int Target()
                {
                    Contract.Ensures(Contract.Result<int>() == 0);
                    Box b = default;
                    Mut(in b);
                    return b.V;
                }
            }
            """;

        var result = await VerifySinglePostconditionAsync(source, native: true, TestContext.CurrentContext.CancellationToken);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), $"Native: {result.Outcome} ({result.Reason})");

        var legacy = await VerifySinglePostconditionAsync(source, native: false, TestContext.CurrentContext.CancellationToken);
        Assert.That(legacy.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), $"Legacy: {legacy.Outcome} ({legacy.Reason})");
    }

    [Test]
    public async Task PureExpandedInIntPreservesCallerValue()
    {
        const string source = """
            using SharpProof.Attributes;

            public static class Subject
            {
                static int Pure(in int x) => x + 1;

                public static int Target(int x)
                {
                    Contract.Ensures(Contract.Result<int>() == 0);
                    int before = x;
                    _ = Pure(in x);
                    return x - before;
                }
            }
            """;

        var result = await VerifySinglePostconditionAsync(source, native: true, TestContext.CurrentContext.CancellationToken);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), $"Native: {result.Outcome} ({result.Reason})");
    }

    [TestCase(2)]
    [TestCase(3)]
    public async Task TransitivelyForwardedInParameterMutatedViaUnsafeAsRefIsNotProven(int hops)
    {
        var forwarders = string.Concat(Enumerable.Range(1, hops - 1).Select(static i => $"static void F{i}(in int p) {{ F{i + 1}(in p); }}\n                "));
        var source = $$"""
            using System.Runtime.CompilerServices;
            using SharpProof.Attributes;

            public static class Subject
            {
                static void F{{hops}}(in int p) { Unsafe.AsRef(in p) = 99; }
                {{forwarders}}
                public static bool Target()
                {
                    Contract.Ensures(Contract.Result<bool>());
                    int x = 1;
                    F1(in x);
                    return x == 1;
                }
            }
            """;

        var result = await VerifySinglePostconditionAsync(source, native: true, TestContext.CurrentContext.CancellationToken);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), $"Native: {result.Outcome} ({result.Reason})");
    }

    [Test]
    public async Task PureTransitivelyForwardedInParameterPreservesCallerValue()
    {
        const string source = """
            using SharpProof.Attributes;

            public static class Subject
            {
                static int Inner(in int p) => p + 1;
                static int Outer(in int p) => Inner(in p);

                public static bool Target()
                {
                    Contract.Ensures(Contract.Result<bool>());
                    int x = 1;
                    _ = Outer(in x);
                    return x == 1;
                }
            }
            """;

        var result = await VerifySinglePostconditionAsync(source, native: true, TestContext.CurrentContext.CancellationToken);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), $"Native: {result.Outcome} ({result.Reason})");
    }
    private static async Task<WorkerClaimResult> VerifySinglePostconditionAsync(
        string source,
        bool native,
        CancellationToken cancellationToken)
    {
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = native
            ? SharpProofWorker.CreateNative(project.Request.Budgets)
            : SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, cancellationToken);

        Assert.That(response.Errors, Is.Empty);
        var claim = response.Manifest.Claims.Single(static item => item.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
    }
}
