using System.Globalization;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// An unknown call with an expanded `params` array, such as a logger's. Its
// elements are evaluated after the other arguments, and the call may do with
// them whatever it may do with any argument.
[TestFixture]
public sealed class ExpandedParamsCallTests
{
    private const string Declarations = """
        using SharpProof.Attributes;
        public sealed class Box { public int Value; public int[] Items; }
        public interface ILog {
            void Write(string format, params object[] args);
            void Level(int level, params object[] args);
            void Numbers(params int[] values);
        }

        """;

    [TestCase("var a = new int[1]; a[0] = 1; log.Write(\"{0}\", a); return a[0];", 1)]
    [TestCase("var a = new int[1]; a[0] = 1; var box = new Box(); box.Items = a; log.Write(\"{0}\", box); return a[0];", 1)]
    [TestCase("var box = new Box(); log.Write(\"{0}\", box); return box.Value;", 0)]
    [TestCase("var box = new Box(); log.Write(\"{0}{1}\", 1, box); return box.Value;", 0)]
    [TestCase("var items = new System.Collections.Generic.List<int>(); log.Write(\"{0}\", items); return items.Count;", 0)]
    [TestCase("var items = new System.Collections.Generic.Dictionary<int, int>(); log.Write(\"{0}\", items); return items.Count;", 0)]
    [TestCase("var x = 0; log.Write(\"{0}\", (System.Action)(() => x++)); return x;", 0)]
    [TestCase("try { log.Write(\"{0}\", 1); } catch (System.Exception) { return 1; } return 2;", 2)]
    public async Task CallCanChangeWhatItsElementsReachOrThrow(string body, int expected)
    {
        var result = await ResultAsync(body, expected);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("log.Write(\"ready\"); return 5;", 5)]
    [TestCase("log.Write(\"{0}{1}{2}\", System.DayOfWeek.Monday, 1.5m, default(System.Guid)); return 5;", 5)]
    [TestCase("log.Numbers(1, 2, 3); return 5;", 5)]
    [TestCase("var x = 0; log.Write(\"{0}{1}\", x++, x++); return x;", 2)]
    [TestCase("var x = 0; log.Write(\"{0}{1}\", x = 1, x = 2); return x;", 2)]
    [TestCase("var x = 0; log.Level(x = 1, x = 2); return x;", 2)]
    [TestCase("var x = 0; log.Level(x++, x++, x); return x;", 2)]
    [TestCase("var x = 0; log.Numbers(x += 3, x *= 2); return x;", 6)]
    public async Task ElementsAreEvaluatedInOrderAfterTheOtherArguments(string body, int expected)
    {
        var result = await ResultAsync(body, expected);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string body, int expected)
    {
        var source =
            Declarations
            + "public static class C { public static int M(ILog log) { "
            + "Contract.Ensures(Contract.Result<int>() == "
            + expected.ToString(CultureInfo.InvariantCulture)
            + "); "
            + body
            + " } }";
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", System.StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Postcondition
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
