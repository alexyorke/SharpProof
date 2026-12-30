using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class CollectionExpressionsAndArraysTests
{
    private const string Types =
        "using System;\nusing System.Collections.Generic;\nusing System.Runtime.CompilerServices;\nusing SharpProof.Attributes;\n"
        + "public sealed class Bag : List<int> { }\n"
        + "public class GuardedBase : List<int> { public GuardedBase() { Contract.Requires(Globals.Flag); } }\n"
        + "public sealed class GuardedDerived : GuardedBase { }\n"
        + "public sealed class Item { public int Id; }\n"
        + "public struct Cell { public int Value; }\n"
        + "[CollectionBuilder(typeof(SmallList), nameof(SmallList.Create))]\n"
        + "public readonly struct SmallList : IEnumerable<int>\n"
        + "{\n"
        + "    public static SmallList Create(ReadOnlySpan<int> items) => default;\n"
        + "    public IEnumerator<int> GetEnumerator() => null!;\n"
        + "    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!;\n"
        + "}\n"
        + "[CollectionBuilder(typeof(GuardedList), nameof(GuardedList.Create))]\n"
        + "public readonly struct GuardedList : IEnumerable<int>\n"
        + "{\n"
        + "    public static GuardedList Create(ReadOnlySpan<int> items) { Contract.Requires(Globals.Flag); return default; }\n"
        + "    public IEnumerator<int> GetEnumerator() => null!;\n"
        + "    System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => null!;\n"
        + "}\n"
        + "public static class Globals { public static bool Flag; public static int Count; public static int Touch() { Count++; return 1; } }\n";

    [TestCase("[DoesNotThrow] public static int M(int x) { ReadOnlySpan<int> s = [x, 1]; return x; }")]
    [TestCase("[DoesNotThrow] public static int M() { ReadOnlySpan<char> s = []; return 0; }")]
    [TestCase("public static int M(int n) { Contract.Requires(n < int.MaxValue); Contract.Ensures(Contract.Result<int>() == n + 1); int x = n; int[] a = new int[1]; int[] b = [..a, x++]; return x; }")]
    [TestCase("public static int M(int n) { Contract.Requires(n < int.MaxValue); Contract.Ensures(Contract.Result<int>() == n + 1); int x = n; int[] a = new int[1]; List<int> b = [..a, x++, ..a]; return x; }")]
    [TestCase("[ZeroAllocations] public static int M() { ReadOnlySpan<char> s = []; return 0; }")]
    [TestCase("[EnforcePure] public static int M(int x) { ReadOnlySpan<int> s = [x, 1]; return x; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); Bag b = []; return 1; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 1); SmallList s = [x, 2]; return 1; }")]
    [TestCase("[DoesNotThrow] public static byte[] M(long n) { Contract.Requires(n >= 0 && n <= 1024); return new byte[n]; }")]
    [TestCase("[DoesNotThrow] public static byte[] M(uint n) { Contract.Requires(n <= 1024u); return new byte[n]; }")]
    [TestCase("[DoesNotThrow] public static byte[] M(ulong n) { Contract.Requires(n <= 1024UL); return new byte[n]; }")]
    [TestCase("public static int M(long n) { Contract.Requires(n >= 0 && n <= 100); Contract.Ensures(Contract.Result<int>() == (int)n); return new byte[n].Length; }")]
    [TestCase("public static int M(Item a, Item b) { Contract.Ensures(Contract.Result<int>() == 2); return Count(new[] { a, b }); } static int Count(Item[] items) => items.Length;")]
    [TestCase("[DoesNotThrow] public static double[,,] M(double x) => new double[,,] { { { x, 1.0 } } };")]
    [TestCase("[DoesNotThrow] public static void M(double[] a, double x) { Contract.Requires(a != null && a.Length >= 1); a[^1] = x; }")]
    [TestCase("[DoesNotThrow] public static void M(double[,] a, bool flag, double x, double y) { Contract.Requires(a != null); try { a[0, 0] = flag ? x : y; } catch (IndexOutOfRangeException) { } }")]
    public async Task ValidClaimsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static int[] M(int[] x) { Contract.Requires(x == null); return [..x, x.Length]; }")]
    [TestCase("[DoesNotThrow] public static List<int> M(int[] x) { Contract.Requires(x == null); return [..x, x.Length]; }")]
    [TestCase("[DoesNotThrow] public static byte[] M(long n) { Contract.Requires(n == -1L); return new byte[n]; }")]
    [TestCase("[DoesNotThrow] public static byte[] M() => new byte[3000000000L];")]
    [TestCase("[DoesNotThrow] public static byte[] M() => new byte[3000000000u];")]
    [TestCase("[DoesNotThrow] public static byte[] M() => new byte[3000000000UL];")]
    [TestCase("[DoesNotThrow] public static void M(double[] a, double x) { Contract.Requires(a != null && a.Length == 0); a[^1] = x; }")]
    public async Task InvalidClaimsAreRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase("[ZeroAllocations] public static int M(int x) { ReadOnlySpan<int> s = [x]; return 1; }")]
    [TestCase("public static int M(int n) { Contract.Ensures(Contract.Result<int>() == n); int x = n; int[] a = new int[1]; int[] b = [..a, x++]; return x; }")]
    [TestCase("[DoesNotThrow] public static int M(int[] a, int n) { int[] b = [..a, 1 / n]; return b.Length; }")]
    [TestCase("[EnforcePure] public static int M(int[] a) { int[] b = [..a, Globals.Touch()]; return b.Length; }")]
    [TestCase("[ZeroAllocations] public static int M(IEnumerable<int> xs) { ReadOnlySpan<int> s = [.. xs]; return 1; }")]
    [TestCase("[DoesNotThrow] public static int M(IEnumerable<int> xs) { ReadOnlySpan<int> s = [.. xs]; return 1; }")]
    [TestCase("[EnforcePure] public static int M(int x) { SmallList s = [x]; return 1; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); GuardedDerived b = []; return 1; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 1); GuardedList s = [x]; return 1; }")]
    [TestCase("[DoesNotThrow] public static byte[] M(long n) { Contract.Requires(n >= 0); return new byte[n]; }")]
    [TestCase("[DoesNotThrow] public static void M(double[,] a, bool flag, double x, double y) { Contract.Requires(a != null); a[0, 0] = flag ? x : y; }")]
    public async Task UnsoundOrGuardedClaimsAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), string.Join("; ", response.Errors));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
