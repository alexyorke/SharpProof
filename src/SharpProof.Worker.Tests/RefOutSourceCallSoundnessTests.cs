using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class RefOutSourceCallSoundnessTests
{
    [TestCase("try { S.Zero(ref x, true); } catch { return 10 / x; } return 0;")]
    [TestCase("try { S.Zero(ref x, false); } catch { return 0; } return 10 / x;")]
    [TestCase("try { S.FillZero(out x); } catch { return 0; } return 10 / x;")]
    [TestCase("static void LocalZero(ref int n, bool fail) { var r = __makeref(n); n = 0; if (fail) throw new System.Exception(); } try { LocalZero(ref x, true); } catch { return 10 / x; } return 0;")]
    public async Task OpaqueStaticStructAndLocalRefOutCallsInvalidateOutputsOnBothExits(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var source = $$"""
            using SharpProof.Attributes;
            public struct S
            {
                public static void Zero(ref int n, bool fail)
                {
                    var r = __makeref(n);
                    n = 0;
                    if (fail) throw new System.Exception();
                }
                public static void FillZero(out int n)
                {
                    int m = 0;
                    var r = __makeref(m);
                    n = 0;
                }
            }
            public static class C
            {
                [DoesNotThrow] public static int M() { int x = 1; {{body}} }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("C.M", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);

        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedCallable));
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("Normalize(ref this); return 10 / X;")]
    [TestCase("try { NormalizeAndThrow(ref this); } catch { return 10 / X; } return 0;")]
    public async Task RefThisInvalidatesModeledStructReceiverOnBothExits(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var source = $$"""
            using SharpProof.Attributes;
            public struct Counter
            {
                public int X;
                private static void Normalize(ref Counter c) { var r = __makeref(c); c.X = 0; }
                private static void NormalizeAndThrow(ref Counter c) { var r = __makeref(c); c.X = 0; throw new System.Exception(); }
                [DoesNotThrow] public int Target() { X = 1; {{body}} }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("Counter.Target", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);

        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedCallable));
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("Clear(ref item.X);")]
    [TestCase("try { ClearAndThrow(out item.X); } catch { }")]
    [TestCase("ClearBoth(ref item, ref item.X);")]
    public async Task FieldReferencesInvalidateTheContainingStructOnNormalAndExceptionalExits(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var source = $$"""
            using SharpProof.Attributes;
            public struct Counter
            {
                public int X;
                private static void Clear(ref int value) => value = 0;
                private static void ClearAndThrow(out int value) { value = 0; throw new System.Exception(); }
                private static void ClearBoth(ref Counter item, ref int value) { item.X = 1; value = 0; }
                public static int Target()
                {
                    Contract.Ensures(Contract.Result<int>() == 1);
                    Counter item = default;
                    item.X = 1;
                    {{body}}
                    return item.X;
                }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("Counter.Target", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Postcondition
        );
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);

        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedCallable));
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task LeadingBeforeFieldInitRefOutCallKeepsEffectsUnknownAndRejectsEarlierReads()
    {
        const string source = """
            using SharpProof.Attributes;
            public sealed class Box { public int Value; }
            public static class Parser
            {
                private static readonly int s_seed = System.Environment.ProcessorCount;
                public static bool TryParse(string text, out int value) { value = s_seed; return text != null; }
                public static void Step(ref int value) { value += s_seed; }
                public static int ReadIn(in int value) => value + s_seed;
            }
            public readonly struct Offset
            {
                public readonly int X;
                public Offset(int x) { X = x; }
                public static readonly Offset Seed = new Offset(System.Environment.TickCount);
                public static Offset operator +(in Offset a, in Offset b) => new Offset(a.X + b.X + Seed.X);
            }
            public static class C
            {
                public static int LeadingOperator(Offset a, Offset b)
                {
                    Contract.Ensures(Contract.Result<int>() == 1);
                    _ = a + b;
                    return 1;
                }
                [EnforcePure] public static Offset OperatorPure(Offset a, Offset b) => a + b;
                [DoesNotThrow] public static Offset OperatorSafe(Offset a, Offset b) => a + b;
                public static int LeadingProven(string s)
                {
                    Contract.Ensures(Contract.Result<int>() == 1);
                    _ = Parser.TryParse(s, out _);
                    return 1;
                }
                public static int LeadingComputed(int input)
                {
                    Contract.Ensures(Contract.Result<int>() == input);
                    int n = input + 1;
                    Parser.Step(ref n);
                    return input;
                }
                public static int LeadingWrapped(int input)
                {
                    Contract.Ensures(Contract.Result<int>() == input);
                    _ = input + Parser.ReadIn(in input);
                    return input;
                }
                public static int LeadingForgetsRef()
                {
                    Contract.Ensures(Contract.Result<int>() == 1);
                    int x = 1;
                    Parser.Step(ref x);
                    return x;
                }
                [EnforcePure] public static int LeadingPure(string s) => Parser.TryParse(s, out var x) ? x : 0;
                [DoesNotThrow] public static int LeadingSafe(string s) => Parser.TryParse(s, out var x) ? x : 0;
                public static int AfterRead(Box b, string s)
                {
                    Contract.Requires(b != null);
                    Contract.Requires(b.Value == 1);
                    Contract.Ensures(Contract.Result<int>() == 1);
                    int before = b.Value;
                    _ = Parser.TryParse(s, out _);
                    return before;
                }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));

        var provenClaim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("C.LeadingProven", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Postcondition
        );
        Assert.That(
            response.ClaimResults.Single(item => item.ClaimId == provenClaim.ClaimId).Outcome,
            Is.EqualTo(WorkerClaimOutcome.Proven)
        );

        foreach (var name in new[] { "LeadingComputed", "LeadingWrapped", "LeadingOperator" })
        {
            var claim = response.Manifest.Claims.Single(item =>
                item.CallableId.Contains("C." + name, StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Postcondition
            );
            var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
            Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), name + ": " + result.Reason);
        }

        var forgetsClaim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("C.LeadingForgetsRef", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Postcondition
        );
        var forgetsResult = response.ClaimResults.Single(item => item.ClaimId == forgetsClaim.ClaimId);
        Assert.That(forgetsResult.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(forgetsResult.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));

        foreach (var name in new[] { "LeadingPure", "LeadingSafe", "OperatorPure", "OperatorSafe" })
        {
            var claim = response.Manifest.Claims.Single(item =>
                item.CallableId.Contains("C." + name, StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Effect
            );
            var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
            Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), name + ": " + result.Reason);
        }

        var afterReadClaim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("C.AfterRead", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Postcondition
        );
        var afterReadResult = response.ClaimResults.Single(item => item.ClaimId == afterReadClaim.ClaimId);
        Assert.That(afterReadResult.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(afterReadResult.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
    }
}
