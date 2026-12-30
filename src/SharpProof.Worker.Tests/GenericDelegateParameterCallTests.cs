using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class GenericDelegateParameterCallTests
{
    private const string Types = "using System;\nusing SharpProof.Attributes;\n";

    private const string Helpers = """
        public sealed class Box { }
        public static class H
        {
            public static int Probe<T>(Func<T, bool> f, T x) { return f == null ? 0 : 1; }
            public static int Guard<T>(Func<T, T> f, T x)
            {
                if (f == null) { throw new ArgumentNullException(nameof(f)); }
                return 0;
            }
            public static T Call<T>(Func<T, T> f, T x) { return f(x); }
            public static int Either<T>(Func<T, bool> f, Func<T, bool> g) { return f == g ? 1 : 0; }
        }
        """;

    [TestCase("[DoesNotThrow] public static int M(Func<int, bool> f) { return H.Probe(f, 3); }")]
    [TestCase(
        "public static int M(Func<int, bool> f) { Contract.Requires(f != null); Contract.Ensures(Contract.Result<int>() == 1); return H.Probe(f, 0); }"
    )]
    [TestCase(
        "public static int M(Func<Box, bool> f, Box b) { Contract.Ensures(f != null || Contract.Result<int>() == 0); return H.Probe(f, b); }"
    )]
    [TestCase("[DoesNotThrow] public static int M(Func<int, int> f) { Contract.Requires(f != null); return H.Guard(f, 1); }")]
    [TestCase("[EnforcePure] public static int M(Func<long, bool> f) { return H.Probe(f, 2L); }")]
    public async Task InlinedCalleesAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static int M(Func<int, int> f) { return H.Guard(f, 1); }")]
    [TestCase("public static int M(Func<int, bool> f) { Contract.Ensures(Contract.Result<int>() == 1); return H.Probe(f, 0); }")]
    public async Task InlinedCalleesAreRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [Test]
    public async Task GenericDelegateEqualityIsReflexive()
    {
        var result = await ResultAsync(
            "public static int M(Func<int, bool> f) { Contract.Ensures(Contract.Result<int>() == 1); return H.Either(f, f); }"
        );
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task GenericDelegateEqualityHasAReplayableNullCounterexample()
    {
        var result = await ResultAsync(
            "public static int M(Func<int, bool> f, Func<int, bool> g) { Contract.Ensures(Contract.Result<int>() == 1); return H.Either(f, g); }"
        );
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
        Assert.That(result.Model.Select(value => value.Kind), Is.EquivalentTo(new[] { "Reference", "Null" }));
        Func<int, bool> callback = static value => value > 0;
        var first = result.Model.Single(value => value.Variable == "parameter:0").Kind == "Null" ? null : callback;
        var second = result.Model.Single(value => value.Variable == "parameter:1").Kind == "Null" ? null : callback;
        Assert.That(ReplayEquality(first, second), Is.EqualTo(0));
    }

    [Test]
    public async Task DistinctNonNullDelegatesMayHaveMatchingInvocationLists()
    {
        var result = await ResultAsync(
            "public static int M(Func<int, bool> f, Func<int, bool> g) { "
                + "Contract.Requires(f != null && g != null && !object.ReferenceEquals(f, g)); "
                + "Contract.Ensures(Contract.Result<int>() == 1); return H.Either(f, g); }"
        );
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());

        Func<int, bool> positive = static value => value > 0;
        Func<int, bool> even = static value => value % 2 == 0;
        var first = positive + even;
        var second = positive + even;
        Assert.That(ReferenceEquals(first, second), Is.False);
        Assert.That(ReplayEquality(first, second), Is.EqualTo(1));
        Assert.That(ReplayEquality(first, even + positive), Is.EqualTo(0));
    }

    private static int ReplayEquality(Func<int, bool>? first, Func<int, bool>? second)
    {
        var compilation = TestCompilation.CreateExact("DelegateEquality", [("Helpers.cs", Types + Helpers)]);
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        var result = -1;
        RuntimeAssemblyTestHost.WithRuntimeAssembly("DelegateEquality", image, assembly =>
        {
            var method = assembly.GetType("H")!.GetMethod("Either")!.MakeGenericMethod(typeof(int));
            result = (int)method.Invoke(null, [first, second])!;
        });
        return result;
    }

    [TestCase("[DoesNotThrow] public static int M(Func<int, int> f) { Contract.Requires(f != null); return H.Call(f, 1); }")]
    [TestCase("[EnforcePure] public static int M(Func<int, int> f) { Contract.Requires(f != null); return H.Call(f, 1); }")]
    [TestCase(
        "public static int M(Func<int, int> f) { Contract.Requires(f != null); Contract.Ensures(Contract.Result<int>() == 1); return H.Call(f, 1); }"
    )]
    public async Task DelegateInvocationsStayUnknown(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + Helpers + "\npublic static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
