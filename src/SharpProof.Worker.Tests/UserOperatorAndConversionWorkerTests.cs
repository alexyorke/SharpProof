using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class UserOperatorAndConversionWorkerTests
{
    private const string Preamble = "#nullable enable\nusing System;\nusing SharpProof.Attributes;\n";

    [TestCase("n", "value.Value", true)]
    [TestCase("n", "value.Value + 1", false)]
    [TestCase("n + 1", "value.Value + 1", true)]
    public async Task SourceConversionsUseTheActualOperatorResult(string expected, string body, bool proven)
    {
        var result = await ResultAsync($$"""
            public readonly struct Meters
            {
                public readonly int Value;
                public Meters(int value) { Value = value; }
                public static explicit operator int(Meters value) => {{body}};
            }

            public static int M(int n)
            {
                Contract.Ensures(Contract.Result<int>() == {{expected}});
                return (int)new Meters(n);
            }
            """, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static double M(nint x) => (double)x;")]
    [TestCase("[DoesNotThrow] public static float M(nuint x) => (float)x;")]
    [TestCase("[DoesNotThrow] public static nint M(double x) => unchecked((nint)x);")]
    [TestCase("[DoesNotThrow] public static nuint M(float x) => unchecked((nuint)x);")]
    [TestCase("[DoesNotThrow] public static nint M(double x) { try { return checked((nint)x); } catch (OverflowException) { return 0; } }")]
    [TestCase("[DoesNotThrow] public static long? M(nint? x) => checked((long?)x);")]
    [TestCase("[DoesNotThrow] public static ulong? M(nuint? x) => checked((ulong?)x);")]
    [TestCase("[DoesNotThrow] public static nint? M(int? x) => checked((nint?)x);")]
    [TestCase("[DoesNotThrow] public static int? M(nint? x) => unchecked((int?)x);")]
    [TestCase("[DoesNotThrow] public static int? M(nint? x) { try { return checked((int?)x); } catch (OverflowException) { return 0; } }")]
    [TestCase("[DoesNotThrow] public static int M(nint? x) { try { return unchecked((int)x); } catch (Exception) { return 0; } }")]
    [TestCase("[DoesNotThrow] public static int M<T>(T x) { try { return (int)(object)x; } catch (InvalidCastException) { return 0; } catch (NullReferenceException) { return -1; } }")]
    [TestCase(
        "[DoesNotThrow] public static bool? M(Flag? f) { Contract.Requires(f == null); return f; } "
        + "public readonly struct Flag { public readonly int N; public static implicit operator bool(Flag f) { if (f.N == 0) throw new InvalidOperationException(); return true; } }"
    )]
    public async Task SoundConversionAndOperatorClaimsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var result = await ResultAsync(member, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static nint M(double x) => checked((nint)x);")]
    [TestCase("[DoesNotThrow] public static nuint M(float x) => checked((nuint)x);")]
    [TestCase("[DoesNotThrow] public static int? M(nint? x) => checked((int?)x);")]
    [TestCase("[DoesNotThrow] public static nint? M(long? x) => checked((nint?)x);")]
    [TestCase("[DoesNotThrow] public static int M(nint? x) => unchecked((int)x);")]
    [TestCase("[DoesNotThrow] public static int M<T>(T x) => (int)(object)x;")]
    [TestCase("[DoesNotThrow] public static int M<T>(T x) { try { return (int)(object)x; } catch (InvalidCastException) { return 0; } }")]
    [TestCase(
        "[DoesNotThrow] public static byte M(Token t) => checked((byte)t); "
        + "public readonly struct Token { public static implicit operator int(Token t) => 300; }"
    )]
    [TestCase(
        "public static int M(int n) { Contract.Ensures(Contract.Result<int>() == n); var v = new Value(n); bool _ = v; return v.Number; } "
        + "public readonly struct Value { public readonly int Number; public Value(int n) { Number = n; } public static implicit operator bool(in Value x) => Environment.TickCount != 0; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static Flag M(Flag a, Flag b) => a && b; "
        + "public readonly struct Flag { public static bool operator true(in Flag x) => Environment.TickCount != 0; public static bool operator false(in Flag x) => Environment.TickCount == 0; public static Flag operator &(in Flag x, in Flag y) => x; }"
    )]
    public async Task UnsoundConversionAndOperatorClaimsAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var result = await ResultAsync(member, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Preamble + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, cancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
