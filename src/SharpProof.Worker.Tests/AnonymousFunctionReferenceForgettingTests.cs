using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// An owner may read a captured reference after its delegate escapes, because
// the variable is forgotten after anything that may write: the delegate's
// target can be changed by reflection, at that call or at any later one. These
// cases check that no claim rests on the value read before.
[TestFixture]
public sealed class AnonymousFunctionReferenceForgettingTests
{
    private const string Types = "using System;\nusing SharpProof.Attributes;\n" + "public sealed class Box { public int Value; }\n";

    private const string Exposed = "var box = new Box(); Action a = () => GC.KeepAlive(box); ";

    [TestCase("bool", Exposed + "var first = box; num(a); return first == box;", "Contract.Result<bool>()")]
    // A later call can run a delegate that an earlier one kept.
    [TestCase("bool", Exposed + "num(a); var first = box; num(null); return first == box;", "Contract.Result<bool>()")]
    [TestCase(
        "bool",
        Exposed + "var first = box; for (var i = 0; i < 2; i++) { if (box != first) { return false; } num(a); } return true;",
        "Contract.Result<bool>()"
    )]
    // The left operand is read before the call that replaces the variable.
    [TestCase(
        "bool",
        Exposed + "Box other = null; var equal = box == (other = get(a)); return equal == (box == other);",
        "Contract.Result<bool>()"
    )]
    [TestCase("int", Exposed + "box.Value = 0; num(a); return box.Value;", "Contract.Result<int>() == 0")]
    [TestCase("int", Exposed + "var copy = box; copy.Value = 0; num(a); return copy.Value;", "Contract.Result<int>() == 0")]
    [TestCase("bool", Exposed + "num(a); return box != null;", "Contract.Result<bool>()")]
    [TestCase(
        "int",
        "var items = new int[1]; Action a = () => GC.KeepAlive(items); num(a); return items.Length;",
        "Contract.Result<int>() == 1"
    )]
    [TestCase(
        "int",
        "var items = new System.Collections.Generic.List<int>(); Action a = () => items.Add(1); num(a); return items.Count;",
        "Contract.Result<int>() == 0"
    )]
    [TestCase("bool", "var first = input; Action a = () => GC.KeepAlive(input); num(a); return input == first;", "Contract.Result<bool>()")]
    [TestCase(
        "int",
        "var box = new Box(); var count = 0; Action a = () => { count++; GC.KeepAlive(box); }; num(a); GC.KeepAlive(box); return count;",
        "Contract.Result<int>() == 0"
    )]
    [TestCase("bool", "int? maybe = 1; Action a = () => GC.KeepAlive(maybe); num(a); return maybe == 1;", "Contract.Result<bool>()")]
    // An expanded callee's variables are forgotten too, and its result stays unknown.
    [TestCase("bool", "return Make(num, true) != null;", "Contract.Result<bool>()")]
    public async Task UnknownCallCanReplaceACapturedReference(string type, string body, string claim)
    {
        var result = await ResultAsync(type, body, claim);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("int", Exposed + "var kept = 3; num(a); GC.KeepAlive(box); return kept;", "Contract.Result<int>() == 3")]
    // What was copied out keeps its identity.
    [TestCase(
        "bool",
        Exposed + "var copy = box; var same = copy; num(a); GC.KeepAlive(box); return copy == same;",
        "Contract.Result<bool>()"
    )]
    public async Task OtherVariablesStayKnown(string type, string body, string claim)
    {
        var result = await ResultAsync(type, body, claim);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // A callee with its own by-reference parameter is expanded into M. That
    // parameter does not alias the callee's closure frame, and the captured
    // reference keeps no fact that the delegate can change.
    [TestCase(
        "bool",
        "var box = new Box(); Action a = () => GC.KeepAlive(box); var first = box; num(a); r = 0; return first == box;",
        "Contract.Result<bool>()"
    )]
    [TestCase(
        "bool",
        "var box = new Box(); Action a = () => GC.KeepAlive(box); r = 0; var first = box; num(a); return first == box;",
        "Contract.Result<bool>()"
    )]
    [TestCase(
        "int",
        "var box = new Box(); Action a = () => GC.KeepAlive(box); box.Value = r; num(a); return box.Value - r;",
        "Contract.Result<int>() == 0"
    )]
    public async Task ByReferenceCalleeForgetsCapturedReferences(string type, string callee, string claim)
    {
        var result = await ResultAsync(type, "var x = 0; return Callee(num, ref x);", claim, callee);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task ByReferenceCalleeKeepsOtherVariables()
    {
        var result = await ResultAsync(
            "int",
            "var x = 0; return Callee(num, ref x);",
            "Contract.Result<int>() == 3",
            "var box = new Box(); Action a = () => GC.KeepAlive(box); var kept = 3; num(a); GC.KeepAlive(box); r = 0; return kept;"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string type, string body, string ensures, string? callee = null)
    {
        var helper = callee == null ? "" : "static " + type + " Callee(Func<Action, int> num, ref int r) { " + callee + " } ";
        using var project = await ShadowTestProject.CreateAsync(
            Types
                + "public static class C { "
                + helper
                + "static Box Make(Func<Action, int> num, bool keep) { var box = new Box(); Action a = () => GC.KeepAlive(box); num(a); "
                + "if (keep) { return box; } return new Box(); } "
                + "public static "
                + type
                + " M(Func<Action, int> num, Func<Action, Box> get, Box input) { Contract.Ensures("
                + ensures
                + "); "
                + body
                + " } }\n"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M(", StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Postcondition
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
