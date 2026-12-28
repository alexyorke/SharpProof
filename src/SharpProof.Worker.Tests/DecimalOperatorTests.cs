using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A built-in decimal operator gives an unknown value. `+`, `-`, `*`, `/`, `%`,
// `++`, `--` and compound assignment may throw OverflowException in every
// context, `/` and `%` may throw DivideByZeroException unless the divisor is a
// nonzero constant, and comparisons and unary operators never throw.
[TestFixture]
public sealed class DecimalOperatorTests
{
    private const string Types = "#nullable enable\nusing System;\nusing SharpProof.Attributes;\n";

    [TestCase(
        "[DoesNotThrow] public static bool M(decimal a, decimal b) { return a < b || a >= b && a == b && a != b && a <= b && a > b; }"
    )]
    [TestCase("[DoesNotThrow] public static decimal M(decimal a) { return -(+a); }")]
    [TestCase(
        "[DoesNotThrow] public static int M(decimal? a, decimal? b) { try { a /= b; a %= b; } catch (DivideByZeroException) { } catch (OverflowException) { } return 0; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(decimal? a, decimal? b) { try { a += b; a -= b; a *= b; } catch (OverflowException) { } return 0; }"
    )]
    [TestCase("[DoesNotThrow] public static bool M(decimal a) { return a is < 0m or > 1m and not 2m; }")]
    [TestCase(
        "[DoesNotThrow] public static int M(decimal a, decimal b) { try { var x = a / b; var y = a % b; } catch (DivideByZeroException) { } catch (OverflowException) { } return 0; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(decimal a) { try { var x = a / 2m; var y = a % 100; a /= 3; a %= 4m; } catch (OverflowException) { } return 0; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(decimal a, decimal b) { try { var x = a + b - a * b; x++; --x; x += b; x -= 1; x *= b; checked { x = x + b; } unchecked { x = x * b; } } catch (OverflowException) { } return 0; }"
    )]
    [TestCase(
        "public static int M(decimal a) { Contract.Ensures(Contract.Result<int>() == 2); var i = 0; var x = (a < i++) == (a > i++); return i; }"
    )]
    public async Task OperatorsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // Each arithmetic operator may throw, checked or not.
    [TestCase("[DoesNotThrow] public static decimal M(decimal a, decimal b) { return a + b; }")]
    [TestCase("[DoesNotThrow] public static decimal M(decimal a, decimal b) { return a - b; }")]
    [TestCase("[DoesNotThrow] public static decimal M(decimal a, decimal b) { return unchecked(a * b); }")]
    [TestCase("[DoesNotThrow] public static decimal M(decimal a) { return a / 0.5m; }")]
    [TestCase("[DoesNotThrow] public static decimal M(decimal a) { return a % 0.5m; }")]
    [TestCase("[DoesNotThrow] public static decimal M(decimal a) { a++; return a; }")]
    [TestCase("[DoesNotThrow] public static decimal M(decimal a) { return --a; }")]
    [TestCase("[DoesNotThrow] public static decimal M(decimal a, decimal b) { a += b; return a; }")]
    [TestCase(
        "[DoesNotThrow] public static void M(Box b) { if (b != null) { b.Total *= 2m; } } public sealed class Box { public decimal Total; }"
    )]
    [TestCase("[DoesNotThrow] public static void M(decimal[] a) { if (a != null && a.Length == 1) { a[0]++; } }")]
    [TestCase(
        "[DoesNotThrow] public static void M(Box b) { if (b != null) { b.Total -= 1m; } } public sealed class Box { public decimal Total { get; set; } }"
    )]
    // A divisor that is not a constant may be zero.
    [TestCase("[DoesNotThrow] public static void M(decimal a, decimal b) { try { var x = a / b; } catch (OverflowException) { } }")]
    [TestCase("[DoesNotThrow] public static void M(decimal a, decimal b) { try { var x = a % b; } catch (OverflowException) { } }")]
    [TestCase("[DoesNotThrow] public static void M(decimal a, decimal b) { try { a /= b; } catch (OverflowException) { } }")]
    [TestCase("[DoesNotThrow] public static void M(decimal a, decimal b) { try { var x = a / b; } catch (DivideByZeroException) { } }")]
    [TestCase("public static void M(decimal a, decimal b) { Contract.Ensures(false); var x = a / b; }")]
    // Nothing is assumed about a result.
    [TestCase("[DoesNotThrow] public static void M(decimal a) { if (-(-a) != a) { throw new InvalidOperationException(); } }")]
    [TestCase(
        "[DoesNotThrow] public static void M(decimal a) { try { if (a * 1m != a) { throw new InvalidOperationException(); } } catch (OverflowException) { } }"
    )]
    [TestCase("[DoesNotThrow] public static void M(decimal a) { if (a < 0 && a > 0) { throw new InvalidOperationException(); } }")]
    // A field or element update is a write.
    [TestCase("[EnforcePure] public static void M(Box b) { b.Total += 1m; } public sealed class Box { public decimal Total; }")]
    [TestCase("[EnforcePure] public static void M(decimal[] a) { a[0] += 1m; }")]
    // A callee that returns a result under a branch.
    [TestCase(
        "[DoesNotThrow] public static void M(decimal a, bool c) { var y = Get(a, c); } private static decimal Get(decimal a, bool c) { if (c) { return a + a; } return 0m; }"
    )]
    // Evaluation order: the operands run once, left to right.
    [TestCase(
        "public static int M(decimal a) { Contract.Ensures(Contract.Result<int>() == 0); var i = 0; var x = (a < i++) == (a > i++); return i; }"
    )]
    public async Task ClaimsThatDependOnThemAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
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
