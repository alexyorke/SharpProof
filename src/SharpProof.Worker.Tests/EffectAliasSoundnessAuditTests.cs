using System.Runtime.Loader;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
internal sealed class EffectAliasSoundnessAuditTests
{
    [Test]
    public async Task InlinedParameterStoreToCallerReceiverCannotUseArgumentOnlySummary()
    {
        const string source =
            "using SharpProof.Attributes; public sealed class C { "
            + "public int Stored; private static void Set(C target, int value) { target.Stored = value; } "
            + "[EffectContract(SharpProofEffect.WritesArgumentState)] "
            + "public int Target(int value) { Set(this, value); return value; } }";

        using var image = new MemoryStream();

        Assert.That(TestCompilation.Create("EffectAliasOracle", source).Emit(image).Success, Is.True);
        image.Position = 0;
        var context = new AssemblyLoadContext("effect-alias-oracle", isCollectible: true);
        try
        {
            var type = context.LoadFromStream(image).GetType("C")!;
            var receiver = Activator.CreateInstance(type)!;
            Assert.That(type.GetMethod("Target")!.Invoke(receiver, [7]), Is.EqualTo(7));
            Assert.That(type.GetField("Stored")!.GetValue(receiver), Is.EqualTo(7));
        }
        finally
        {
            context.Unload();
        }

        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var preparation = preparations.Single(item => item.EffectClaims.Length != 0);

        Assert.That(
            preparation
                .Total!.Program.Blocks.SelectMany(block => block.Instructions)
                .OfType<IrWriteInstruction>()
                .Any(write => write.Region == IrWriteRegion.Parameter && write.Field != null),
            Is.True,
            "The source callee must be inlined as a modeled parameter-region field store."
        );

        var verified = await NativeEffectSiteVerifier.VerifyEffectContractAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(verified.Outcome, Is.TypeOf<RefutedOutcome>(), verified.Reason.ToString());
        Assert.That(verified.WriteWitness, Is.Not.Null);
    }

    [TestCase("SharpProofEffect.WritesReceiverState", true, typeof(ProvenOutcome))]
    [TestCase("SharpProofEffect.WritesArgumentState", false, typeof(ProvenOutcome))]
    [TestCase("SharpProofEffect.WritesReceiverState", false, typeof(RefutedOutcome))]
    [TestCase("SharpProofEffect.None", true, typeof(RefutedOutcome))]
    public async Task InlinedStoreFollowsCallerOwner(string effects, bool writeReceiver, Type expected)
    {
        System.ArgumentNullException.ThrowIfNull(effects);
        System.ArgumentNullException.ThrowIfNull(expected);

        var source =
            "using SharpProof.Attributes; public sealed class C { "
            + "public int Stored; private static void Set(C target, int value) { target.Stored = value; } "
            + "[EffectContract("
            + effects
            + ")] "
            + "public int Target([NonNull] C other, int value) { Set("
            + (writeReceiver ? "this" : "other")
            + ", value); return value; } }";
        using var image = new MemoryStream();

        Assert.That(TestCompilation.Create("EffectAliasControlOracle", source).Emit(image).Success, Is.True);
        image.Position = 0;
        var context = new AssemblyLoadContext("effect-alias-control-oracle", isCollectible: true);
        try
        {
            var type = context.LoadFromStream(image).GetType("C")!;
            var receiver = Activator.CreateInstance(type)!;
            var other = Activator.CreateInstance(type)!;
            Assert.That(type.GetMethod("Target")!.Invoke(receiver, [other, 7]), Is.EqualTo(7));
            using (Assert.EnterMultipleScope())
            {
                Assert.That(type.GetField("Stored")!.GetValue(receiver), Is.EqualTo(writeReceiver ? 7 : 0));
                Assert.That(type.GetField("Stored")!.GetValue(other), Is.EqualTo(writeReceiver ? 0 : 7));
            }
            if (!writeReceiver)
            {
                Assert.That(type.GetMethod("Target")!.Invoke(receiver, [receiver, 11]), Is.EqualTo(11));
                Assert.That(type.GetField("Stored")!.GetValue(receiver), Is.EqualTo(11));
                Assert.That(type.GetField("Stored")!.GetValue(other), Is.EqualTo(7));
            }
        }
        finally
        {
            context.Unload();
        }

        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var preparation = preparations.Single(item => item.EffectClaims.Length != 0);
        var verified = await NativeEffectSiteVerifier.VerifyEffectContractAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(verified.Outcome, Is.TypeOf(expected), verified.Reason.ToString());
        if (expected == typeof(RefutedOutcome))
        {
            Assert.That(verified.WriteWitness, Is.Not.Null);
        }
    }

    [TestCase("int", "public int Target(int x) { Set(this); return x; }", "1", WorkerEffectSet.WritesReceiverState)]
    [TestCase(
        "int",
        "public static int Target([NonNull] C other) { var local = other; local.Stored = 1; return 0; }",
        "1",
        WorkerEffectSet.WritesArgumentState
    )]
    [TestCase(
        "int?",
        "public static int Target([NonNull] C other) { other.Stored = null; return 0; }",
        "null",
        WorkerEffectSet.WritesArgumentState
    )]
    public async Task PurityWitnessUsesTheReplayedOwner(string type, string target, string value, WorkerEffectSet expected)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(value);

        var source =
            "using SharpProof.Attributes; public sealed class C { public "
            + type
            + " Stored; "
            + "private static void Set(C p) { p.Stored = "
            + value
            + "; } [EnforcePure] "
            + target
            + " }";
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var claim = (
            await NativeEffectClaims.VerifyAsync(
                preparations.Single(item => item.EffectClaims.Length != 0),
                CallableEntryFeasibility.Feasible,
                new WorkerBudgets(),
                TestContext.CurrentContext.CancellationToken
            )
        ).Single();

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), claim.Reason.ToString());
        Assert.That(claim.EffectWitness!.Effects, Is.EqualTo(expected));
    }

    [Test]
    public async Task PurityDoesNotAttributeANestedFieldToTheRootReceiver()
    {
        const string source =
            "using SharpProof.Attributes; public sealed class C { public int Stored; public C Next; "
            + "[EnforcePure] public static int Target([NonNull] C other) { var n = other.Next; if (n != null) n.Stored = 1; return 0; } }";
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var claim = (
            await NativeEffectClaims.VerifyAsync(
                preparations.Single(item => item.EffectClaims.Length != 0),
                CallableEntryFeasibility.Feasible,
                new WorkerBudgets(),
                TestContext.CurrentContext.CancellationToken
            )
        ).Single();

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(claim.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
        Assert.That(claim.EffectWitness, Is.Null);
    }

    [Test]
    public async Task InlinedReceiverStoreWitnessNamesReceiverEffect()
    {
        const string source =
            "using SharpProof.Attributes; public sealed class C { "
            + "public int Stored; private static void Set(C target, int value) { target.Stored = value; } "
            + "[EffectContract(SharpProofEffect.WritesArgumentState)] "
            + "public int Target(int value) { Set(this, value); return value; } }";
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var preparation = preparations.Single(item => item.EffectClaims.Length != 0);
        var results = await NativeEffectClaims.VerifyAsync(
            preparation,
            CallableEntryFeasibility.Feasible,
            new WorkerBudgets(),
            TestContext.CurrentContext.CancellationToken
        );
        var claim = results.Single();

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
        Assert.That(claim.EffectWitness, Is.Not.Null);
        Assert.That(claim.EffectWitness!.Kind, Is.EqualTo("nonlocal-write"));
        Assert.That(claim.EffectWitness.Effects, Is.EqualTo(WorkerEffectSet.WritesReceiverState));
        Assert.That(claim.EffectWitness.Location.Line, Is.GreaterThan(0));
        Assert.That(claim.EffectWitness.Location.Length, Is.GreaterThan(0));
    }

    [TestCase("[DoesNotThrow] public int Target(bool flag) { var chosen = flag ? this : null; return chosen.Stored; }")]
    [TestCase("[EnforcePure] public int Target(bool flag) { (flag ? ref default(C).Stored : ref this.Stored) = 7; return 0; }")]
    public async Task AConditionalReceiverCannotHideAFaultOrStore(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var source = "using SharpProof.Attributes; public sealed class C { public int Stored; " + member + " }";
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        Assert.That(response.ClaimResults.Single().Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("WritesReceiverState | SharpProofEffect.WritesArgumentState", WorkerClaimOutcome.Proven, WorkerEffectSet.None)]
    [TestCase("WritesArgumentState", WorkerClaimOutcome.Refuted, WorkerEffectSet.WritesReceiverState)]
    [TestCase("WritesReceiverState", WorkerClaimOutcome.Refuted, WorkerEffectSet.WritesArgumentState)]
    public async Task DirectConditionalStoreReportsTheSelectedOwner(string effect, WorkerClaimOutcome outcome, WorkerEffectSet violation)
    {
        ArgumentNullException.ThrowIfNull(effect);

        var source =
            "using SharpProof.Attributes; public sealed class C { public int Stored; "
            + "[EffectContract(SharpProofEffect."
            + effect
            + ")] "
            + "public int Target([NonNull] C other, bool flag) "
            + "{ (flag ? this : other).Stored = 1; return 0; } }";
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var preparation = preparations.Single(item => item.EffectClaims.Length != 0);
        var claim = (
            await NativeEffectClaims.VerifyAsync(
                preparation,
                CallableEntryFeasibility.Feasible,
                new WorkerBudgets(),
                TestContext.CurrentContext.CancellationToken
            )
        ).Single();

        Assert.That(claim.Outcome, Is.EqualTo(outcome), claim.Reason.ToString());
        Assert.That(claim.EffectWitness?.Effects ?? WorkerEffectSet.None, Is.EqualTo(violation));
    }

    [TestCase("WritesArgumentState", "Set(this);", typeof(RefutedOutcome))]
    [TestCase("WritesArgumentState", "other = this; other.Stored = null;", typeof(RefutedOutcome))]
    [TestCase("WritesReceiverState", "Stored = null;", typeof(ProvenOutcome))]
    [TestCase("WritesReceiverState", "Set(this);", typeof(ProvenOutcome))]
    public async Task NullableFieldClearsDoNotClaimTheWrongOwner(string allowed, string body, Type expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(allowed);
        ArgumentNullException.ThrowIfNull(body);

        var source = $$"""
            using SharpProof.Attributes;
            public sealed class C {
                public int? Stored;
                static void Set(C x) { x.Stored = null; }
                [EffectContract(SharpProofEffect.{{allowed}})]
                public int Target(C other) { {{body}} return 0; }
            }
            """;
        using var image = new MemoryStream();

        Assert.That(TestCompilation.Create("NullableClear", source).Emit(image).Success, Is.True);
        image.Position = 0;
        var context = new AssemblyLoadContext("nullable-clear", isCollectible: true);
        try
        {
            var type = context.LoadFromStream(image).GetType("C")!;
            var receiver = Activator.CreateInstance(type)!;
            var field = type.GetField("Stored")!;
            field.SetValue(receiver, 7);
            type.GetMethod("Target")!.Invoke(receiver, [Activator.CreateInstance(type)]);
            Assert.That(field.GetValue(receiver), Is.Null);
        }
        finally
        {
            context.Unload();
        }
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var result = await NativeEffectSiteVerifier.VerifyEffectContractAsync(
            preparations.Single(item => item.EffectClaims.Length != 0),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.TypeOf(expected), result.Reason.ToString());
    }

    [Test]
    public async Task InlinedNullableStoreToThisIsNotAnArgumentWrite()
    {
        const string source =
            "using SharpProof.Attributes; public sealed class C { public int? Stored; "
            + "static void Set(C x, int value) { x.Stored = value; } "
            + "[EffectContract(SharpProofEffect.WritesArgumentState)] "
            + "public int Target(int value) { Set(this, value); return value; } }";
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var result = await NativeEffectSiteVerifier.VerifyEffectContractAsync(
            preparations.Single(item => item.EffectClaims.Length != 0),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedContract));
        Assert.That(result.Outcome, Is.Not.TypeOf<ProvenOutcome>(), result.Reason.ToString());
    }

    [TestCase("int?", "Set(this);")]
    [TestCase("int", "var n = Next; if (n != null) Set(n);")]
    public async Task HelperParameterIsNotNecessarilyARootArgument(string fieldType, string body)
    {
        ArgumentNullException.ThrowIfNull(fieldType);
        ArgumentNullException.ThrowIfNull(body);

        var source = $$"""
            using SharpProof.Attributes;
            public sealed class C {
                public C Next;
                public {{fieldType}} Stored;
                static void Set(C x) { x.Stored = 5; }
                [EffectContract(SharpProofEffect.WritesArgumentState | SharpProofEffect.ReadsReceiverState |
                    SharpProofEffect.ReadsArgumentState | SharpProofEffect.ReadsCapturedState |
                    SharpProofEffect.ReadsStaticState | SharpProofEffect.ReadsAmbientState)]
                public int Target(int value) { {{body}} return value; }
            }
            """;
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var claim = (
            await NativeEffectClaims.VerifyAsync(
                preparations.Single(item => item.EffectClaims.Length != 0),
                CallableEntryFeasibility.Feasible,
                new WorkerBudgets(),
                TestContext.CurrentContext.CancellationToken
            )
        ).Single();

        Assert.That(claim.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedContract));
        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
        if (claim.Outcome == WorkerClaimOutcome.Refuted)
        {
            Assert.That(claim.EffectWitness!.Effects, Is.EqualTo(WorkerEffectSet.WritesReceiverState));
        }
    }

    [TestCase("this", true)]
    [TestCase("other", false)]
    public async Task NonNullAsCastPreservesWriteOwnership(string input, bool writesReceiver)
    {
        ArgumentNullException.ThrowIfNull(input);

        var source =
            "using SharpProof.Attributes; public sealed class C { public int Stored; "
            + "static void Set(C target) { target.Stored = 1; } "
            + "[EffectContract(SharpProofEffect.WritesArgumentState)] public int Target([NonNull] C other) "
            + "{ object o = "
            + input
            + "; var self = o as C; if (self != null) Set(self); return 0; } }";
        using var image = new MemoryStream();

        Assert.That(TestCompilation.Create("CastOwner", source).Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("cast-owner", isCollectible: true);
        try
        {
            var type = runtime.LoadFromStream(image).GetType("C")!;
            var receiver = Activator.CreateInstance(type)!;
            var other = Activator.CreateInstance(type)!;
            type.GetMethod("Target")!.Invoke(receiver, [other]);
            Assert.That(type.GetField("Stored")!.GetValue(receiver), Is.EqualTo(writesReceiver ? 1 : 0));
            Assert.That(type.GetField("Stored")!.GetValue(other), Is.EqualTo(writesReceiver ? 0 : 1));
        }
        finally
        {
            runtime.Unload();
        }
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var claim = (
            await NativeEffectClaims.VerifyAsync(
                preparations.Single(item => item.EffectClaims.Length != 0),
                CallableEntryFeasibility.Feasible,
                new WorkerBudgets(),
                TestContext.CurrentContext.CancellationToken
            )
        ).Single();
        // Replay cannot certify an "as" test on an input without a concrete
        // runtime type tag. Such a model must never justify a proof.
        if (!writesReceiver)
        {
            Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
        }
        else if (claim.Outcome == WorkerClaimOutcome.Refuted)
        {
            Assert.That(claim.EffectWitness!.Effects, Is.EqualTo(WorkerEffectSet.WritesReceiverState));
        }
        else
        {
            Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
            Assert.That(claim.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
        }
    }

    [Test]
    public async Task WideningTheReceiverPreservesTheWriteOwner()
    {
        const string source =
            "using SharpProof.Attributes; public class Base { public int Stored; } public sealed class C : Base { "
            + "[EffectContract(SharpProofEffect.WritesReceiverState)] "
            + "public int Target(int value) { Base self = this; self.Stored = value; return value; } }";
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var preparation = preparations.Single(item => item.EffectClaims.Length != 0);
        var verified = await NativeEffectSiteVerifier.VerifyEffectContractAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(verified.Outcome, Is.TypeOf<ProvenOutcome>(), verified.Reason.ToString());
    }

    [TestCase("WritesArgumentState", "!flag")]
    [TestCase("WritesReceiverState", "flag")]
    public async Task PreconditionCanSelectASingleWriteOwner(string effect, string condition)
    {
        ArgumentNullException.ThrowIfNull(effect);
        ArgumentNullException.ThrowIfNull(condition);

        var source =
            "using SharpProof.Attributes; public sealed class C { "
            + "public int Stored; private static void Set(C target) { target.Stored = 1; } "
            + "[EffectContract(SharpProofEffect."
            + effect
            + ")] "
            + "public int Target([NonNull] C other, bool flag) "
            + "{ Contract.Requires("
            + condition
            + "); Set(flag ? this : other); return 0; } }";
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var preparation = preparations.Single(item => item.EffectClaims.Length != 0);
        var verified = await NativeEffectSiteVerifier.VerifyEffectContractAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(verified.Outcome, Is.TypeOf<ProvenOutcome>(), verified.Reason.ToString());
    }

    [TestCase("WritesArgumentState")]
    [TestCase("WritesReceiverState")]
    public async Task ConditionalInlinedParameterOwnerCanWriteEitherObject(string effect)
    {
        ArgumentNullException.ThrowIfNull(effect);

        var source =
            "using SharpProof.Attributes; public sealed class C { "
            + "public int Stored; private static void Set(C target, int value) { target.Stored = value; } "
            + "[EffectContract(SharpProofEffect."
            + effect
            + ")] "
            + "public int Target([NonNull] C other, bool flag, int value) "
            + "{ Set(flag ? this : other, value); return value; } }";
        using var image = new MemoryStream();

        Assert.That(TestCompilation.Create("ConditionalEffectAliasOracle", source).Emit(image).Success, Is.True);
        image.Position = 0;
        var context = new AssemblyLoadContext("conditional-effect-alias-oracle", isCollectible: true);
        try
        {
            var type = context.LoadFromStream(image).GetType("C")!;
            var receiver = Activator.CreateInstance(type)!;
            var other = Activator.CreateInstance(type)!;
            Assert.That(type.GetMethod("Target")!.Invoke(receiver, [other, true, 7]), Is.EqualTo(7));
            Assert.That(type.GetField("Stored")!.GetValue(receiver), Is.EqualTo(7));
            Assert.That(type.GetField("Stored")!.GetValue(other), Is.EqualTo(0));
            var secondReceiver = Activator.CreateInstance(type)!;
            Assert.That(type.GetMethod("Target")!.Invoke(secondReceiver, [other, false, 9]), Is.EqualTo(9));
            Assert.That(type.GetField("Stored")!.GetValue(secondReceiver), Is.EqualTo(0));
            Assert.That(type.GetField("Stored")!.GetValue(other), Is.EqualTo(9));
        }
        finally
        {
            context.Unload();
        }

        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var preparation = preparations.Single(item => item.EffectClaims.Length != 0);

        Assert.That(preparation.Total, Is.Not.Null);
        Assert.That(preparation.Total!.EffectsCompleteAtEntry, Is.True);
        Assert.That(
            preparation
                .Total.Program.Blocks.SelectMany(block => block.Instructions)
                .OfType<IrWriteInstruction>()
                .Any(write => write.Region == IrWriteRegion.Parameter && write.Field != null),
            Is.True,
            "The helper write must stay a modeled field store."
        );

        var verified = await NativeEffectSiteVerifier.VerifyEffectContractAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(verified.Outcome, Is.TypeOf<RefutedOutcome>(), verified.Reason.ToString());
        Assert.That(verified.WriteWitness, Is.Not.Null);
        Assert.That(verified.ReceiverWriteWitness, Is.EqualTo(effect == "WritesArgumentState"));
    }
}
