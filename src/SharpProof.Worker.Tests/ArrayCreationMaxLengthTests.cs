using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
internal sealed class ArrayCreationMaxLengthTests
{
    [TestCase("public static byte[] Target(int n) { Contract.Requires(n >= 0); return new byte[n]; }")]
    [TestCase("public static int Target(int n) { Contract.Requires(n >= 0); return new long[n].Length; }")]
    [TestCase("public static int Target(int z) { return new byte[int.MaxValue].Length; }")]
    [TestCase("public static int Target(int z) { int n = 2147483600; var a = new int[n]; return a.Length; }")]
    [TestCase("public static int Target(int n) { var a = new int[65536, 65536]; return n; }")]
    [TestCase("public static int Target(int n) { var a = new int[int.MaxValue, 0]; return n; }")]
    [TestCase("public static decimal[,] Target() => new decimal[15000, 10000];")]
    [TestCase("public static int[,,] Target() => new int[65536, 65536, 0];")]
    [TestCase("public static int[,,,] Target() => new int[65536, 65536, 65536, 65536];")]
    [TestCase("public static decimal[,,] Target() => new decimal[1000, 1000, 150];")]
    [TestCase("public static byte[,,] Target() => new byte[0, 1, int.MaxValue];")]
    [TestCase("public static double?[,] Target() => new double?[15000, 10000];")]
    [TestCase("public static decimal?[,] Target() => new decimal?[10000, 10000];")]
    [TestCase("public static System.Guid[,] Target() => new System.Guid[32753, 1];")]
    [TestCase("public static System.Guid[,] Target() => new System.Guid[65536, 65536];")]
    [TestCase("public static System.Guid[,,] Target() => new System.Guid[65536, 65536, 0];")]
    [TestCase("public static System.Guid[,] Target() => new System.Guid[ulong.MaxValue, 0];")]
    [TestCase(
        "public static int Target() { _ = new Huge[0, 0]; return 1; } "
        + "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Size = 65536)] "
        + "public struct Huge { }"
    )]
    public async Task LengthBeyondTheRuntimeMaximumMayThrow(string declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);

        Assert.That(await VerifyAsync(declaration), Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase(
        "public static byte[] Target(int n) { Contract.Requires(n >= 0 && n <= 1000); return new byte[n]; }",
        WorkerClaimOutcome.Proven
    )]
    [TestCase(
        "public static int Target(int n) { Contract.Requires(n >= 0 && n <= 2146435071); return new long[n].Length; }",
        WorkerClaimOutcome.Proven
    )]
    [TestCase("public static int Target(int z) { return new int[4].Length; }", WorkerClaimOutcome.Proven)]
    [TestCase("public static int[,] Target() => new[,] { { 1, 2 }, { 3, 4 } };", WorkerClaimOutcome.Proven)]
    [TestCase("public static double[,] Target() => new double[,] { { 1, 2 }, { 3, 4 } };", WorkerClaimOutcome.Proven)]
    [TestCase(
        "public static int[,] Target(int n) { Contract.Requires(n == 0); return new[,] { { 1, n }, { 3, 4 / n } }; }",
        WorkerClaimOutcome.Refuted
    )]
    [TestCase(
        "public static int[,] Target(int n) { Contract.Requires(n == 2); return new[,] { { 1, n }, { 3, 4 / n } }; }",
        WorkerClaimOutcome.Proven
    )]
    [TestCase("public static long Target(int[] a) { Contract.Requires(a != null); return a.LongLength; }", WorkerClaimOutcome.Proven)]
    [TestCase("public static long Target(int[] a) { Contract.Requires(a == null); return a.LongLength; }", WorkerClaimOutcome.Refuted)]
    [TestCase("public static long Target(int[][] a) { Contract.Requires(a != null); return a.LongLength; }", WorkerClaimOutcome.Proven)]
    [TestCase("public static long Target(int[][] a) { Contract.Requires(a == null); return a.LongLength; }", WorkerClaimOutcome.Refuted)]
    [TestCase("public static int Target() => new int[2][].Length;", WorkerClaimOutcome.Proven)]
    [TestCase("public static long Target() => new int[2][].LongLength;", WorkerClaimOutcome.Proven)]
    [TestCase("public static int Target(int n) { Contract.Requires(n == -1); return new int[n][].Length; }", WorkerClaimOutcome.Refuted)]
    [TestCase("public static int Target() => Rows.Length; static int[][] Rows;", WorkerClaimOutcome.Unknown)]
    [TestCase("public static int Target() => Rows == null ? 0 : Rows.Length; static int[][] Rows;", WorkerClaimOutcome.Unknown)]
    [TestCase(
        "public static int Target() { var rows = Rows; return rows == null ? 0 : rows.Length; } static int[][] Rows;",
        WorkerClaimOutcome.Proven
    )]
    [TestCase("public static int Target(int z) { return new int[] { 1, 2 }.Length; }", WorkerClaimOutcome.Proven)]
    [TestCase("public static int Target(int n) { Contract.Requires(n == -1); return new int[n].Length; }", WorkerClaimOutcome.Refuted)]
    [TestCase(
        "public static int Target(int n) { Contract.Requires(n >= 0 && n <= 100); var a = new int[n, 2]; return n; }",
        WorkerClaimOutcome.Proven
    )]
    [TestCase(
        "public static int Target(int n) { Contract.Requires(n == -1); var a = new int[2, n]; return n; }",
        WorkerClaimOutcome.Refuted
    )]
    [TestCase(
        "public static int Target(int n) { Contract.Requires(n == -1); var a = new int[n, n = 2]; return n; }",
        WorkerClaimOutcome.Refuted
    )]
    [TestCase("public static double[,] Target() => new double[15000, 10000];", WorkerClaimOutcome.Proven)]
    [TestCase("public static decimal[,] Target() => new decimal[100, 100];", WorkerClaimOutcome.Proven)]
    [TestCase("public static float[,] Target(int n) { Contract.Requires(n == -1); return new float[n, 2]; }", WorkerClaimOutcome.Refuted)]
    [TestCase("public static byte[,,] Target() => new byte[128, 256, 3];", WorkerClaimOutcome.Proven)]
    [TestCase("public static int[,,,] Target() => new int[2, 3, 4, 5];", WorkerClaimOutcome.Proven)]
    [TestCase(
        "public static int[,,] Target(int n) { Contract.Requires(n == -1); return new int[2, n, n = 3]; }",
        WorkerClaimOutcome.Refuted
    )]
    [TestCase("public static int[,,] Target(int n) { Contract.Requires(n == -1); return new int[2, 3, n]; }", WorkerClaimOutcome.Refuted)]
    [TestCase(
        "public static void Target(int n) { Contract.Requires(n == 0); try { _ = new int[n - 1, 2, 1 / n]; } catch (System.DivideByZeroException) { } }",
        WorkerClaimOutcome.Proven
    )]
    [TestCase("public static double?[,] Target() => new double?[100, 100];", WorkerClaimOutcome.Proven)]
    [TestCase("public static int?[,] Target(int n) { Contract.Requires(n == -1); return new int?[n, 2]; }", WorkerClaimOutcome.Refuted)]
    [TestCase("public static double?[,,] Target() => new double?[4, 5, 6];", WorkerClaimOutcome.Proven)]
    [TestCase("public static System.DateTime[,] Target() => new System.DateTime[12, 31];", WorkerClaimOutcome.Proven)]
    [TestCase("public static System.Guid?[,,] Target() => new System.Guid?[3, 4, 5];", WorkerClaimOutcome.Proven)]
    [TestCase("public static System.Guid[,] Target() => new System.Guid[32752, 1];", WorkerClaimOutcome.Proven)]
    [TestCase("public static System.Guid[,,] Target() => new System.Guid[0, 0, 0];", WorkerClaimOutcome.Proven)]
    [TestCase(
        "public static System.Guid[,] Target(int rows) { Contract.Requires(rows >= 0 && rows <= 256); return new System.Guid[rows, 2]; }",
        WorkerClaimOutcome.Proven
    )]
    [TestCase(
        "public static System.TimeSpan[,] Target(long rows, ulong cols) { Contract.Requires(rows == 4L && cols <= 16UL); return new System.TimeSpan[rows, cols]; }",
        WorkerClaimOutcome.Proven
    )]
    [TestCase(
        "public static System.Guid[,] Target(int n) { Contract.Requires(n == -1); return new System.Guid[n, n = 2]; }",
        WorkerClaimOutcome.Refuted
    )]
    [TestCase(
        "public static void Target(int n) { Contract.Requires(n == 0); try { _ = new System.Guid[n - 1, 2, 1 / n]; } catch (System.DivideByZeroException) { } }",
        WorkerClaimOutcome.Proven
    )]
    public async Task BoundedLengthsKeepTheirOutcome(string declaration, WorkerClaimOutcome expected)
    {
        ArgumentNullException.ThrowIfNull(declaration);

        Assert.That(await VerifyAsync(declaration), Is.EqualTo(expected));
    }

    [Test]
    public void RuntimeRejectsLengthsBeyondItsMaximum()
    {
        const int length = int.MaxValue;

        Assert.Throws<OutOfMemoryException>(new Action(() => AllocateBytes(length)));
    }

    private static void AllocateBytes(int length)
    {
        _ = new byte[length];
    }

    private static async Task<WorkerClaimOutcome> VerifyAsync(string declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public static class Subject { [DoesNotThrow] " + declaration + " }",
            cacheEnabled: false
        );
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.ClaimResults.Single();
        await TestContext.Out.WriteLineAsync(claim.Outcome + " " + claim.Reason);
        return claim.Outcome;
    }
}
