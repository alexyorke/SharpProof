using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class UnmodeledFieldStoreTests
{
    private const string Types = """
        public sealed class Holder
        {
            public int? N;
            public System.Guid G;
            public (int Index, string Label) State;
            public int? P { get; set; }
            public static int? Shared;
        }
        public sealed class Box<T> { public T Value; }
        public struct Vector { public float X; public int Count; }
        public struct Ray { public Vector Origin; }
        public sealed class Body { public Vector Position; public Ray Aim; }
        public struct Inner { public int X; public int Y; }
        public struct Outer { public float Tag; public Inner M; }
        public sealed class OuterHolder { public Outer O; }

        """;

    [TestCase("Holder h", "h.N = 5; return true;")]
    [TestCase("Holder h, int x", "return (h.P = x).HasValue;")]
    [TestCase("Holder h, System.Guid g", "h.G = g; var x = 1; return x == 1;")]
    [TestCase("float f", "var v = new Vector(); v.X = f; return true;")]
    [TestCase("float f", "Vector v; v.X = f; v.Count = 2; var x = 1; return x == 1;")]
    [TestCase("Ray r", "r.Origin.X = 1f; return true;")]
    [TestCase("Body b, int n", "var x = n; b.Position.X = 1f; return x == n;")]
    [TestCase("int x", "var pair = (x, x); int n = 0; pair.Item1 = ++n; return n == 1;")]
    [TestCase("(int Index, string Label) row, int value", "return (row.Index = value) == value;")]
    [TestCase("Holder h, int value", "return (h.State.Index = value) == value;")]
    [TestCase("Outer o, int value", "return (o.M.X = value) == value;")]
    [TestCase("Vector v, bool flag", "var n = 0; v.X = flag ? ++n : 2f; return flag ? n == 1 : n == 0;")]
    [TestCase("Body b, bool flag", "var n = 0; try { b.Position.X = (n = 1) > 0 && flag ? 1f : 2f; } catch (System.NullReferenceException) { return n == 0; } return n == 1;")]
    public async Task TheRestOfTheBodyIsStillProven(string parameters, string body)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);

        var claim = await VerifyAsync(parameters, body);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [TestCase("Holder h", "h.N = 5; return h.N.HasValue;", "Proven")]
    [TestCase("Holder h, bool b", "h.N = b ? 1 : 2; return h.N.HasValue;", "Proven")]
    [TestCase("Holder h", "h.P = 5; return h.P.Value == 5;", "Proven")]
    [TestCase("", "var h = new Holder { N = 3 }; var saved = h.N; h.N = null; return saved.Value == 3 && !h.N.HasValue;", "Proven")]
    [TestCase("", "var h = new Holder(); return !h.N.HasValue && !h.P.HasValue;", "Proven")]
    [TestCase("Holder h", "h.N = 5; return !h.N.HasValue;", "Refuted")]
    [TestCase("Holder h", "var had = h.N.HasValue; h.N = null; return h.N.HasValue == had;", "Refuted")]
    [TestCase("Holder h", "var had = h.P.HasValue; h.P = 1; return h.P.HasValue == had;", "Refuted")]
    [TestCase("Holder a, Holder b", "a.N = 1; b.N = 2; return a.N.Value == 1;", "Refuted")]
    [TestCase("", "var h = new Holder { P = 7 }; var alias = h; alias.P = null; return h.P.HasValue;", "Refuted")]
    public async Task NullableFieldWritesRetainTheValueAndRespectAliasing(string parameters, string body, string outcome)
    {
        var claim = await VerifyAsync(parameters, body);

        Assert.That(claim.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), claim.Reason.ToString());
        Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [Test]
    public async Task AnOpaqueMutationInvalidatesTheStoredNullableField()
    {
        var claim = await VerifyAsync("Holder h, System.Action<Holder> mutate", "h.N = 5; mutate(h); return h.N.HasValue;");

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(claim.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
    }

    [TestCase("int x", "Holder.Shared = x; return Holder.Shared.HasValue;")]
    [TestCase("Holder h", "h.G = default(System.Guid); return h.G == default(System.Guid);")]
    [TestCase("Vector v", "var had = v.Count; v.Count = 1; return v.Count == had;")]
    [TestCase("Vector v", "v.Count = 1; return v.Count == 1;")]
    [TestCase("Ray r", "var had = r.Origin.Count; r.Origin.Count = 1; return r.Origin.Count == had;")]
    [TestCase("Body b", "var had = b.Position.Count; b.Position.Count = 1; return b.Position.Count == had;")]
    [TestCase("Body b", "b.Aim.Origin.Count = 1; return b.Aim.Origin.Count == 1;")]
    [TestCase("int x", "var pair = (x, 0); pair.Item2 = 1; return pair.Item2 == 0;")]
    [TestCase("Holder h", "var before = h.State.Index; h.State.Index = before + 1; return h.State.Index == before;")]
    [TestCase("Outer o", "o.M.X = 5; return o.M.X == 5;")]
    [TestCase("Outer o", "var before = o.M.Y; o.M.X = 5; return o.M.Y == before;")]
    [TestCase("OuterHolder h", "h.O.M.X = 5; return h.O.M.X == 5;")]
    [TestCase("Vector v", "var before = v.Count; v.Count++; return v.Count == before;")]
    [TestCase("((int A, int B) First, int Second) row", "row.First.B = 5; return row.First.B == 5;")]
    [TestCase("Outer o", "var r = (o.M.X = o.M.X); o.M.X = 99; return r == o.M.X;")]
    public async Task ALaterReadIsUnknown(string parameters, string body)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);

        var claim = await VerifyAsync(parameters, body);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), claim.Reason.ToString());
        Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [Test]
    public async Task AConditionalCanAssignAFieldOfThis()
    {
        var claim = await VerifySourceAsync(
            "public sealed class Subject { public int? N; "
                + "public bool Target(bool b) { Contract.Ensures(Contract.Result<bool>()); N = b ? 1 : 2; return true; } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public async Task AConditionalCanAssignAFieldOfAParameter()
    {
        var claim = await VerifyAsync("Holder h, bool b", "h.N = b ? 1 : 2; return true;");

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public async Task AStoreThroughATypeParameterCannotProveAStaleValue()
    {
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; "
                + Types
                + "public static class Subject { public static bool Target<T>(Box<T> a, Box<int> b, T v) "
                + "{ Contract.Ensures(Contract.Result<bool>()); b.Value = 1; a.Value = v; return b.Value == 1; } }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.ClaimResults.Single().Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("[EnforcePure]", "Holder h", "h.N = 5;")]
    [TestCase("[EnforcePure]", "int x", "Holder.Shared = x;")]
    [TestCase("[EnforcePure]", "Holder h", "h.G = System.Guid.Empty;")]
    [TestCase("[DoesNotThrow]", "Holder h", "h.N = 5;")]
    [TestCase("[DoesNotThrow]", "int x", "new Holder().N = 1 / x;")]
    [TestCase("[EnforcePure]", "Body b", "b.Position.X = 1f;")]
    [TestCase("[DoesNotThrow]", "Body b", "b.Position.X = 1f;")]
    [TestCase("[DoesNotThrow]", "int n", "var v = new Vector(); v.Count = 1 / n;")]
    [TestCase("[EnforcePure]", "Holder h", "h.State.Index = 1;")]
    [TestCase("[DoesNotThrow]", "Holder h", "h.State.Index = 1;")]
    [TestCase("[DoesNotThrow]", "int n", "var pair = (0, 0); pair.Item1 = 1 / n;")]
    [TestCase("[EnforcePure]", "OuterHolder h", "h.O.M.X = 5;")]
    [TestCase("[DoesNotThrow]", "OuterHolder h", "h.O.M.X = 5;")]
    [TestCase("[DoesNotThrow]", "Vector v", "checked { v.Count++; }")]
    [TestCase("[EnforcePure]", "Body b", "b.Position.Count++;")]
    [TestCase("[EnforcePure]", "Body b, bool flag", "b.Position.X = flag ? 1f : 2f;")]
    [TestCase("[DoesNotThrow]", "Body b, bool flag", "b.Position.X = flag ? 1f : 2f;")]
    public async Task ItsEffectsRemain(string attribute, string parameters, string body)
    {
        ArgumentNullException.ThrowIfNull(attribute);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);

        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; "
                + Types
                + "public static class Subject { "
                + attribute
                + " public static void Target("
                + parameters
                + ") { "
                + body
                + " } }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.ClaimResults.Single().Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("Vector v", "v.X = 1f;")]
    [TestCase("Vector v", "v.Count++;")]
    [TestCase("Vector v, bool flag", "v.X = flag ? 1f : 2f;")]
    [TestCase("Outer o", "o.M.X = 5;")]
    [TestCase("((int A, int B) First, int Second) row", "row.First.B = 5;")]
    [TestCase("(int Index, string Label) row", "row.Index = 4; row.Label = \"updated\";")]
    public async Task AStoreIntoALocalStructIsPure(string parameters, string body)
    {
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; "
                + Types
                + "public static class Subject { [EnforcePure] public static void Target(" + parameters + ") { " + body + " } }"
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);

        var result = response.ClaimResults.Single();

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task ANullHolderFaultsBeforeTheValue()
    {
        var claim = await VerifyAsync(
            "Body b",
            "var n = 0; try { b.Position.Count = n = 1; } " + "catch (System.NullReferenceException) { return n == 0; } return true;"
        );

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    private static Task<WorkerClaimResult> VerifyAsync(string parameters, string body)
    {
        return VerifySourceAsync(
            "public static class Subject { public static bool Target("
                + parameters
                + ") { Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );
    }

    private static async Task<WorkerClaimResult> VerifySourceAsync(string source)
    {
        using var project = await ShadowTestProject.CreateAsync("using SharpProof.Attributes; " + Types + source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
