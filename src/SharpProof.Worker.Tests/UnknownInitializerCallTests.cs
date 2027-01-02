using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class UnknownInitializerCallTests
{
    private const string Declarations = """
        using SharpProof.Attributes;
        using System.Threading.Tasks;
        public sealed class Box { public int Value; public int[] Items; public static Box Shared; }
        public static class Pick { public static int First(int first, int second) => first; }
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
            public FieldsOnly(int value) { if (s_start > value) { Run(); } }
            public static void Run() { }
            public static int Read() => s_start;
        }
        public class StaticEventFactory {
            public static event System.Action Changed = Init();
            private static System.Action Init() { if (Box.Shared != null) Box.Shared.Value++; return () => { }; }
            public int Value = 5;
            public static StaticEventFactory Create() => new StaticEventFactory();
        }
        public class StaticEventMutatingFactory {
            public static event System.Action Changed = () => { };
            public int Value = 5;
            public static StaticEventMutatingFactory Create() { if (Box.Shared != null) Box.Shared.Value++; return new StaticEventMutatingFactory(); }
        }
        public class StaticEventFactoryNonPure {
            public static event System.Action Changed = () => { };
            public int Value = 5;
            static int Helper() => 1;
            public int Computed = Helper();
            public static StaticEventFactoryNonPure Create() => new StaticEventFactoryNonPure();
        }
        public class StaticEventFactoryImpure {
            public static event System.Action Changed = () => { };
            public int Value = 5;
            static int Helper() { Changed?.Invoke(); return 1; }
            public int Computed = Helper();
            public static StaticEventFactoryImpure Create() => new StaticEventFactoryImpure();
        }
        public class ExplicitStaticFactory {
            static ExplicitStaticFactory() { if (Box.Shared != null) Box.Shared.Value++; }
            public int Value = 5;
            public static ExplicitStaticFactory Create() => new ExplicitStaticFactory();
        }
        public class StaticEventAccessingFactory {
            public static event System.Action Changed = () => { };
            public int Value = 5;
            public StaticEventAccessingFactory() { Changed?.Invoke(); }
            public static StaticEventAccessingFactory Create() => new StaticEventAccessingFactory();
        }

        """;

    [TestCase("Explicit.Run(); return 1;")]
    [TestCase("FieldsOnly.Run(); return 1;")]
    [TestCase("FieldsOnly.Read(); return 1;")]
    [TestCase("var value = FieldsOnly.s_start; return 1;")]
    [TestCase("_ = new FieldsOnly(); return 1;")]
    [TestCase("var item = new FieldsOnly(5); return 1;")]
    [TestCase("var one = Explicit.One(); return 1;")]
    [TestCase("var v = Explicit.AutoValue; return 1;")]
    [TestCase("Explicit.AutoValue = 3; return 1;")]
    [TestCase("Explicit.AttributedValue = 1; return 1;")]
    [TestCase("var task = Explicit.RunAsync(); return 1;")]
    [TestCase("int before = b.Value; var x = before; Explicit.Run(); return x == before ? 1 : 0;")]
    [TestCase("int before = b.Value; FieldsOnly.Read(); return 1;")]
    [TestCase("return Pick.First(1, FieldsOnly.Read());")]
    [TestCase("var x = Pick.First(b.Value, FieldsOnly.Read()); return 1;")]
    [TestCase("var x = Pick.First(b.Items[0], FieldsOnly.Read()); return 1;")]
    [TestCase("if (b.Value == 1) { _ = StaticEventFactory.Create(); } return 1;")]
    [TestCase("if (b.Value == 1) { _ = StaticEventFactoryNonPure.Create(); } return 1;")]
    public async Task ACallWithNoUnmodeledStaticAccessLowers(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = await VerifyAsync(body);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("int before = b.Value; Explicit.Run(); return before == b.Value ? 1 : 0;")]
    [TestCase("int before = b.Value; _ = new FieldsOnly(); return before == b.Value ? 1 : 0;")]
    [TestCase("int before = b.Value; var v = Explicit.AutoValue; return before == b.Value ? 1 : 0;")]
    [TestCase("int before = b.Value; Explicit.AttributedValue = 1; return before == b.Value ? 1 : 0;")]
    [TestCase("return Explicit.One();")]
    [TestCase("return FieldsOnly.Read();")]
    [TestCase("FieldsOnly.Read(); return b.Value;")]
    [TestCase("return FieldsOnly.s_start;")]
    [TestCase("int before = b.Value; _ = FieldsOnly.Read(); return before;")]
    [TestCase("int before = b.Value; var value = FieldsOnly.s_start; return before == b.Value ? 1 : 0;")]
    [TestCase("var task = Explicit.RunAsync(); return task == null ? 0 : 1;")]
    [TestCase("int x = 0; Explicit.Invoke(() => x = 1); return x == 0 ? 1 : 0;")]
    [TestCase("var values = new int[1]; Explicit.Fill(values); return values[0] == 0 ? 1 : 0;")]
    [TestCase("if (b.Value == 1) { _ = ExplicitStaticFactory.Create(); return b.Value; } return 1;")]
    [TestCase("if (b.Value == 1) { _ = StaticEventMutatingFactory.Create(); return b.Value; } return 1;")]
    public async Task ItsEffectsAndResultAreUnknown(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = await VerifyAsync(body);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    // The runtime may run a beforefieldinit initializer before the constructor
    // that first needs it, and so before anything the caller did earlier.
    [TestCase("int before = b.Value; _ = new FieldsOnly(); return before;")]
    [TestCase("int before = b.Value; var item = new FieldsOnly(0); return before;")]
    [TestCase("int before = b.Value; if (before == 1) { _ = new FieldsOnly(); } return before;")]
    [TestCase("int before = 0; _ = new FieldsOnly(before = b.Value); return before;")]
    [TestCase("int step = 0; try { step = 1; _ = new FieldsOnly(); } catch (System.Exception) { return step; } return 1;")]
    [TestCase("if (b.Value == 1) { _ = StaticEventFactoryImpure.Create(); } return 1;")]
    [TestCase("if (b.Value == 1) { _ = StaticEventAccessingFactory.Create(); } return 1;")]
    public async Task AnImplicitInitializerIsNotPlacedAfterEarlierObservations(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = await VerifyAsync(body, "Contract.Requires(b.Value == 1); ");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    // A read in an earlier argument may see the state before or after the
    // initializer of the type a later argument calls into.
    [TestCase("return Pick.First(b.Value, FieldsOnly.Read());")]
    [TestCase("var first = Pick.First(b.Value, FieldsOnly.Read()); return first == b.Value ? 1 : 0;")]
    [TestCase("return Pick.First(b.Items[0], FieldsOnly.Read());")]
    [TestCase("var first = Pick.First(b.Items[0], FieldsOnly.Read()); return first == b.Items[0] ? 1 : 0;")]
    public async Task AnArgumentReadBeforeANestedCallIsUnorderedWithItsInitializer(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = await VerifyAsync(body, "Contract.Requires(b.Value == 1); "
            + "Contract.Requires(b.Items != null); Contract.Requires(b.Items.Length == 1); Contract.Requires(b.Items[0] == 1); ");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("var x = Explicit.Positive(1); return 1;")]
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

    [TestCase("_ = b.Value; _ = r.ReadMore(1); return 1;", true, true)]
    [TestCase("int before = b.Value; _ = r.ReadMore(1); return before;", true, false)]
    [TestCase("int before = b.Value; _ = r.Maybe(choose) + r.ReadMore(1); return before;", true, false)]
    [TestCase("int before = b.Value; _ = r.ReadMore(1); return before;", false, true)]
    public async Task DeferredInstanceEstablishingCallOrdersInitializerBeforeEarlierHeapRead(
        string body, bool beforeFieldInit, bool expectProven)
    {
        ArgumentNullException.ThrowIfNull(body);
        var init = beforeFieldInit
            ? "public static readonly int First = Mutate();"
            : "public static readonly int First; static DeferredReader() { First = Mutate(); }";
        var source = $$"""
            using SharpProof.Attributes;
            public sealed class Box { public int Value; public static Box Shared; }
            public sealed class DeferredReader
            {
                {{init}}
                private static int Mutate() { if (Box.Shared != null) { Box.Shared.Value++; } return 1; }
                public int Maybe(bool choose) => choose ? First : 0;
                public int ReadMore(int x) => First + x;
            }
            public static class C
            {
                public static int M(DeferredReader r, Box b, bool choose)
                {
                    Contract.Requires(r != null);
                    Contract.Requires(b != null);
                    Contract.Requires(b.Value == 1);
                    Contract.Ensures(Contract.Result<int>() == 1);
                    {{body}}
                }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", System.StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Postcondition);
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.EqualTo(expectProven ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Unknown), result.Reason.ToString());
        if (!expectProven && !body.Contains("Maybe", System.StringComparison.Ordinal))
        { Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody)); }
    }

    private static async Task<WorkerClaimResult> VerifyAsync(string body, string requires = "")
    {
        var source =
            Declarations
            + "public static class C { public static int M(Box b) { "
            + "Contract.Requires(b != null); " + requires + "Contract.Ensures(Contract.Result<int>() == 1); "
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
