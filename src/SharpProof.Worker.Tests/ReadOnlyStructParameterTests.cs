using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ReadOnlyStructParameterTests
{
    private const string Declarations = """
        using SharpProof.Attributes;
        public readonly struct Cell {
            public readonly int Number;
            public readonly Holder Owner;
            public Cell(int number, Holder owner) { Number = number; Owner = owner; }
            public int Read => Number;
            public int GetNumber() => Number;
            public int ReadAfter(Cell replacement) => Number;
            public int ReplaceThenRead(ref Cell other) { other = new Cell(1, null); return Number; }
            public int Changing { get { Owner.Change(); return Number; } }
        }
        public sealed class Holder { public void Change() { System.Console.WriteLine(this); } }

        """;

    [TestCase("in Cell p", "p.Number == 0", "return p.Number;")]
    [TestCase("in Cell p", "p.Number == 0", "return p.Read;")]
    [TestCase("ref readonly Cell p", "p.Number == 0", "return p.Number;")]
    [TestCase("ref readonly Cell p", "p.Number == 0", "return p.Read;")]
    [TestCase("in Cell p", "p.Number == 0", "return p.GetNumber();")]
    [TestCase("ref readonly Cell p", "p.Number == 0", "return p.GetNumber();")]
    [TestCase("ref Cell p", "p.Number == 0", "return p.GetNumber();")]
    [TestCase("in System.DateTime d, int x", "x == 0", "return x;")]
    [TestCase("in System.DateTime d, int x", "x == 0", "var copy = d; return x;")]
    public async Task ItsValueIsRead(string parameters, string requires, string body)
    {
        var result = await VerifyAsync(parameters, requires, body);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("in Cell p, Holder h", "h != null && p.Number == 0", "h.Change(); return p.Number;")]
    [TestCase("in Cell p, Holder h", "h != null && p.Number == 0", "System.Console.WriteLine(h); return p.Number;")]
    [TestCase("in Cell p, int[] a", "a != null && a.Length == 1 && p.Number == 0", "System.Array.Clear(a); return p.Number;")]
    [TestCase("in Cell p", "p.Number == 0", "return p.Changing;")]
    [TestCase("ref readonly Cell p", "p.Number == 0", "return p.Changing;")]
    [TestCase("ref readonly Cell p, ref int field", "p.Number == 0", "field = 1; return p.Number;")]
    [TestCase("in Cell p, ref Cell other", "p.Number == 0", "return p.ReadAfter(other = new Cell(1, null));")]
    [TestCase("ref readonly Cell p, ref Cell other", "p.Number == 0", "return p.ReplaceThenRead(ref other);")]
    public async Task AWriteOrCallMayChangeIt(string parameters, string requires, string body)
    {
        var result = await VerifyAsync(parameters, requires, body);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string parameters, string requires, string body)
    {
        var source =
            Declarations
            + "public static class C { public static int M("
            + parameters
            + ") { Contract.Requires("
            + requires
            + "); Contract.Ensures(Contract.Result<int>() == 0); "
            + body
            + " } }";
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", System.StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Postcondition
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
