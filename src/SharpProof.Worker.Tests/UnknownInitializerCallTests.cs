using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class UnknownInitializerCallTests
{
    private const string Declarations = """
        using SharpProof.Attributes;
        using System.Threading.Tasks;
        public sealed class Box { public int Value; public static Box Shared; }
        public class Explicit {
            static Explicit() { if (Box.Shared != null) { Box.Shared.Value++; } }
            public static int One() { Contract.Ensures(Contract.Result<int>() == 1); return 1; }
            public static int AutoValue { get; set; }
            [System.Obsolete("attr")]
            public static int AttributedValue { get; set; }
            public static void Run() { }
            public static Task RunAsync() => Task.CompletedTask;
            public static int Positive(int x) { Contract.Requires(x > 0); return x; }
            public static void Invoke(System.Action action) { action(); }
            public static void Fill(int[] values) { values[0] = 1; }
        }
        public class FieldsOnly {
            public static readonly int s_start = Explicit.One();
            public FieldsOnly() { if (s_start > 0 && Box.Shared != null) Box.Shared.Value++; }
            public static void Run() { }
            public static int Read() => s_start;
        }

        """;

    [TestCase("Explicit.Run(); return 1;")]
    [TestCase("FieldsOnly.Run(); return 1;")]
    [TestCase("var value = FieldsOnly.s_start; return 1;")]
    [TestCase("_ = new FieldsOnly(); return 1;")]
    [TestCase("var one = Explicit.One(); return 1;")]
    [TestCase("var v = Explicit.AutoValue; return 1;")]
    [TestCase("Explicit.AutoValue = 3; return 1;")]
    [TestCase("var task = Explicit.RunAsync(); return 1;")]
    [TestCase("int before = b.Value; var x = before; Explicit.Run(); return x == before ? 1 : 0;")]
    public async Task ACallWithNoUnmodeledStaticAccessLowers(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = await VerifyAsync(body);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("int before = b.Value; Explicit.Run(); return before == b.Value ? 1 : 0;")]
    [TestCase("int before = b.Value; _ = new FieldsOnly(); return before == b.Value ? 1 : 0;")]
    [TestCase("int before = b.Value; var v = Explicit.AutoValue; return before == b.Value ? 1 : 0;")]
    [TestCase("return Explicit.One();")]
    [TestCase("return FieldsOnly.s_start;")]
    [TestCase("int before = b.Value; var value = FieldsOnly.s_start; return before == b.Value ? 1 : 0;")]
    [TestCase("var task = Explicit.RunAsync(); return task == null ? 0 : 1;")]
    [TestCase("int x = 0; Explicit.Invoke(() => x = 1); return x == 0 ? 1 : 0;")]
    [TestCase("var values = new int[1]; Explicit.Fill(values); return values[0] == 0 ? 1 : 0;")]
    public async Task ItsEffectsAndResultAreUnknown(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = await VerifyAsync(body);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("FieldsOnly.Read(); return 1;")]
    [TestCase("var x = Explicit.Positive(1); return 1;")]
    [TestCase("Explicit.AttributedValue = 1; return 1;")]
    public async Task OtherCallsIntoSuchTypesStayUnsupported(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = await VerifyAsync(body);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [Test]
    public async Task AViolationAfterAThrowingConstructorIsNotRefuted()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Throws {
                static Throws() => throw new System.Exception();
                public static void Run() { }
            }
            public static class C {
                private static void Positive(int value) { Contract.Requires(value > 0); }
                public static void M() { Throws.Run(); Positive(-1); }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.ClaimResults.Select(static result => result.Outcome), Does.Not.Contain(WorkerClaimOutcome.Refuted));
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string body)
    {
        var source =
            Declarations
            + "public static class C { public static int M(Box b) { "
            + "Contract.Requires(b != null); Contract.Ensures(Contract.Result<int>() == 1); "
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
