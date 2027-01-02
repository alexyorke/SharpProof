using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class DeconstructMethodTests
{
    private const string Types = """
        using System.Collections.Generic;
        using SharpProof.Attributes;
        public static class Globals { public static int Count; }
        public sealed class Pt { public void Deconstruct(out int x, out int y) { Globals.Count++; x = 1; y = 2; } }
        public sealed class Bad { public void Deconstruct(out int x, out int y) { throw new System.InvalidOperationException(); } }
        public static class Ext {
            public static void Deconstruct(this List<int> v, out int a, out int b) { v.Add(1); a = 1; b = 2; }
            public static void Deconstruct(this int[] v, out int a, out int b) { v[0] = 1; a = 1; b = 2; }
            public static void Deconstruct<T>(this System.Lazy<T> v, out T a, out T b) { a = v.Value; b = v.Value; }
            public static void Deconstruct(this System.Version v, out int a, out int b) { Contract.Requires(v.Major > 0); a = 1; b = 2; }
        }

        """;

    [TestCase(
        "public static int M((int, int)[] d, int x) { Contract.Ensures(Contract.Result<int>() == x); var t = 0; foreach (var (a, b) in d) { t += a; } return x; }"
    )]
    [TestCase(
        "public static int M(Dictionary<int, int> d, int x) { Contract.Ensures(Contract.Result<int>() == x); var t = 0; foreach (var (a, b) in d) { t += a; } return x; }"
    )]
    [TestCase("public static int M(Pt p, int x) { Contract.Ensures(Contract.Result<int>() == x); var (a, b) = p; return x; }")]
    [TestCase(
        "public static int M(System.Lazy<int> v, int x) { Contract.Ensures(Contract.Result<int>() == x); var (a, b) = v; return x; }"
    )]
    [TestCase(
        "public static int M(Pt p, int a, int x) { Contract.Ensures(Contract.Result<int>() == x); (a, _) = p; return x; }"
    )]
    [TestCase(
        "int x, y; public int M(Pt p, int k) { Contract.Ensures(Contract.Result<int>() == k); (x, y) = p; return k; }"
    )]
    [TestCase(
        "int X { get; set; } int Y { get; set; } public int M(Pt p, int k) { Contract.Ensures(Contract.Result<int>() == k); (X, Y) = p; return k; }"
    )]
    public async Task AClaimThatDoesNotDependOnTheElementsIsProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static int M(Pt p) { Contract.Ensures(Contract.Result<int>() == 1); var (a, b) = p; return a; }")]
    [TestCase("public static int M(Pt p) { Contract.Ensures(Contract.Result<int>() == 5); int a = 5, b = 0; (a, b) = p; return a; }")]
    [TestCase(
        "public static int M(Pt p) { Contract.Ensures(Contract.Result<int>() == 0); var before = Globals.Count; var (a, b) = p; return Globals.Count - before; }"
    )]
    [TestCase(
        "public static int M(Pt[] d) { Contract.Ensures(Contract.Result<int>() == 0); var before = Globals.Count; foreach (var (a, b) in d) { } return Globals.Count - before; }"
    )]
    [TestCase(
        "public static int M(Dictionary<int, int> d) { Contract.Ensures(Contract.Result<int>() == 0); var t = 0; foreach (var (a, b) in d) { t = a; } return t; }"
    )]
    [TestCase(
        "public static int M((int, int)[] d) { Contract.Ensures(Contract.Result<int>() == 7); var t = 7; foreach (var (a, b) in d) { t = b; } return t; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var list = new List<int>(); var (a, b) = list; return list.Count; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var array = new int[1]; var (a, b) = array; return array[0]; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(Bad p) { Contract.Requires(p != null); var (a, b) = p; return 0; }")]
    [TestCase("[DoesNotThrow] public static int M(Pt p) { var (a, b) = p; return 0; }")]
    [TestCase("[EnforcePure] public static int M(Pt p) { var (a, b) = p; return 0; }")]
    [TestCase("public static int M(System.Version v) { Contract.Ensures(Contract.Result<int>() == 0); var (a, b) = v; return 0; }")]
    [TestCase("public static int M(Pt p, int a) { Contract.Ensures(Contract.Result<int>() == 5); a = 5; (a, _) = p; return a; }")]
    [TestCase("int x, y; public int M(Pt p) { Contract.Ensures(Contract.Result<int>() == 5); x = 5; (x, y) = p; return x; }")]
    [TestCase("int X { get; set; } int Y { get; set; } public int M(Pt p) { Contract.Ensures(Contract.Result<int>() == 5); X = 5; (X, Y) = p; return X; }")]
    [TestCase("int x, y; [EnforcePure] public void M(Pt p) { (x, y) = p; }")]
    [TestCase("int x, y; [DoesNotThrow] public void M(Bad p) { Contract.Requires(p != null); (x, y) = p; }")]
    [TestCase("int x, y; [DoesNotThrow] public void M(Pt p) { (x, y) = p; }")]
    public async Task TheDeconstructionProvesNothingAboutWhatItWritesOrRuns(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public sealed class C { " + member + " }\n");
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
