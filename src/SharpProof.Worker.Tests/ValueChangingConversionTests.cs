using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ValueChangingConversionTests
{
    private const string Types = "#nullable enable\nusing System;\nusing SharpProof.Attributes;\n";

    [TestCase("[DoesNotThrow] public static int M(double x) { return (int)x; }")]
    [TestCase("[DoesNotThrow] public static nint M(nint i, int step) => unchecked(i += step);")]
    [TestCase("[DoesNotThrow] public static nint M(nint offset, int count) => unchecked(offset + count);")]
    [TestCase("[DoesNotThrow] public static long M(nint x) => checked((long)unchecked(x + 1));")]
    [TestCase("[DoesNotThrow] public static int M(nint x) { try { return checked((int)(x + 1)); } catch (OverflowException) { return 0; } }")]
    [TestCase("[DoesNotThrow] public static nuint M(nuint n, nuint size) { try { return n / size; } catch (DivideByZeroException) { return 0; } }")]
    [TestCase("[ZeroAllocations] public static nuint M(nuint width, nuint height) => unchecked(width * height);")]
    [TestCase(
        "public static int M(nint x, nint y) { Contract.Ensures(Contract.Result<int>() == 2); int i = 0; var sum = (i++ == 0 ? x : y) + (i++ == 1 ? y : x); return i; }"
    )]
    [TestCase("[EnforcePure] public static nuint M(nuint x, nuint y) => x ^= y;")]
    [TestCase("[DoesNotThrow] public static nint M(nint x, nint y) { try { return checked(x -= y); } catch (OverflowException) { return x; } }")]
    [TestCase("[DoesNotThrow] public static double M(decimal x, float y) { return (double)x + (float)(double)y; }")]
    [TestCase(
        "public static int M(double x) { Contract.Ensures(Contract.Result<int>() == 1); var i = 0; var y = (long)(x + i++); return i; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(decimal x) { try { return (int)x; } catch (OverflowException) { return 0; } }")]
    [TestCase("[DoesNotThrow] public static int M(double x) { try { return checked((int)x); } catch (OverflowException) { return 0; } }")]
    [TestCase("public static bool M(double x) { Contract.Ensures(Contract.Result<bool>()); var y = (byte)x; return y <= 255; }")]
    [TestCase("[DoesNotThrow] public static bool M(nint x, nint y) => x < y;")]
    [TestCase("[DoesNotThrow] public static nint M(nint x, int count) => checked((~x) << count);")]
    [TestCase("[EnforcePure] public static nuint M(nuint x, nuint y) => x & y;")]
    [TestCase("[ZeroAllocations] public static nint M(nint x, nint y) => x ^ y;")]
    [TestCase(
        "public static int M(nint x, nint y) { Contract.Ensures(Contract.Result<int>() == 2); int i = 0; var mask = (i++ == 0 ? x : y) | (i++ == 1 ? y : x); return i; }"
    )]
    [TestCase("[DoesNotThrow] public static long M(nint x) => checked((long)x);")]
    [TestCase("[DoesNotThrow] public static E M(nuint x) => checked((E)x); public enum E : ulong { None = 0 }")]
    [TestCase("[DoesNotThrow] public static E M(nuint x) => unchecked((E)x); public enum E : byte { None = 0 }")]
    [TestCase("[DoesNotThrow] public static ulong M(nuint x) => checked((ulong)x);")]
    [TestCase("[DoesNotThrow] public static int M(nint x) { try { return checked((int)x); } catch (OverflowException) { return 0; } }")]
    [TestCase("[DoesNotThrow] public static nuint M(uint x) => checked((nuint)x);")]
    [TestCase("[EnforcePure] public static ulong M(nint x) => unchecked((ulong)x);")]
    [TestCase("[EnforcePure] public static bool M(nuint x, nuint y) => x >= y;")]
    [TestCase("[ZeroAllocations] public static bool M(nint x, nint y) => x <= y;")]
    [TestCase("[DoesNotThrow] public static nint M(nint x) => unchecked(++x);")]
    [TestCase("[EnforcePure] public static nuint M(nuint x) => x--;")]
    [TestCase("[DoesNotThrow] public static nuint M(nuint x) { try { return checked(--x); } catch (OverflowException) { return x; } }")]
    [TestCase(
        "public static int M(nint x, nint y) { Contract.Ensures(Contract.Result<int>() == 2); int i = 0; bool b = (i++ == 0 ? x : y) < (i++ == 1 ? y : x); return i; }"
    )]
    public async Task ClaimsThatHoldForEveryResultAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static int M(double x) { Contract.Ensures(Contract.Result<int>() == 1); return (int)x; }")]
    [TestCase("[DoesNotThrow] public static nint M(nint x, nint y) => checked(x += y);")]
    [TestCase("[DoesNotThrow] public static nint M(nint offset, int count) => checked(offset + count);")]
    [TestCase("[DoesNotThrow] public static int M(nint x) => checked((int)(x + 1));")]
    [TestCase("[DoesNotThrow] public static nuint M(nuint n, nuint size) => n / size;")]
    [TestCase("[DoesNotThrow] public static nint M(nint n, nint size) { try { return n / size; } catch (DivideByZeroException) { return 0; } }")]
    [TestCase("[EnforcePure] public static void M(Box b, nint x) { if (b != null) b.Value = x + 1; } public sealed class Box { public nint Value; }")]
    [TestCase("public static bool M(nint x) { Contract.Ensures(Contract.Result<bool>()); return x + 1 > x; }")]
    [TestCase("[DoesNotThrow] public static nuint M(nuint x, nuint y) => x /= y;")]
    [TestCase("[DoesNotThrow] public static nint M(nint x, int y) => x <<= (2 / y);")]
    [TestCase("public static bool M(double x) { Contract.Ensures(Contract.Result<bool>()); return (int)x == (int)x; }")]
    [TestCase("public static bool M(nuint x, nuint y) { Contract.Ensures(Contract.Result<bool>()); return x > y; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 2); var x = 2.5; return (int)x; }")]
    [TestCase(
        "public static int M(double x, bool c) { Contract.Ensures(Contract.Result<int>() == 1); return Get(x, c); } private static int Get(double x, bool c) { if (c) { return (int)x; } return 1; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(double x) { return checked((int)x); }")]
    [TestCase("[DoesNotThrow] public static nint M(nint x, int divisor) => x >> (32 / divisor);")]
    [TestCase("public static bool M(nint x, nint y) { Contract.Ensures(Contract.Result<bool>()); return (x & y) == x; }")]
    [TestCase("[DoesNotThrow] public static int M(nint x) => checked((int)x);")]
    [TestCase("[DoesNotThrow] public static E M(nuint x) => checked((E)x); public enum E : byte { None = 0 }")]
    [TestCase("[DoesNotThrow] public static nuint M(E x) => checked((nuint)x); public enum E : long { None = 0 }")]
    [TestCase("[DoesNotThrow] public static nuint M(long x) => checked((nuint)x);")]
    [TestCase("[DoesNotThrow] public static long M(nuint x) => checked((long)x);")]
    [TestCase("public static long M(nint x) { Contract.Ensures(Contract.Result<long>() == 0); return (long)x; }")]
    [TestCase("[DoesNotThrow] public static int M(decimal x) { return unchecked((int)x); }")]
    [TestCase("[DoesNotThrow] public static decimal M(double x) { return (decimal)x; }")]
    [TestCase("[DoesNotThrow] public static nint M(nint x) => checked(x++);")]
    [TestCase("[DoesNotThrow] public static nuint M(nuint x) => checked(--x);")]
    public async Task ClaimsThatDependOnTheResultAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static int M(double x, bool c) { Contract.Requires(c); Contract.Ensures(Contract.Result<int>() == 1); if (c) { return 2; } return (int)x; }"
    )]
    public async Task AnEarlyReturnIsStillRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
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
