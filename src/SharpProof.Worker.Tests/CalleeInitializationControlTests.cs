using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
internal sealed class CalleeInitializationControlTests
{
    [TestCase("[System.ThreadStatic] public static int State = 1;")]
    [TestCase("static C() { System.Console.WriteLine(); }")]
    public async Task ExistingRootInitializationAdmissionIsClosed(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        var source =
            "using SharpProof.Attributes; public static class C { "
            + members
            + " [EnforcePure] public static int Target(int x) { return x; } }";
        var result = await NativeEffectSiteVerifier.VerifyPurityAsync(
            Prepare(source),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.Null);
        Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [TestCase("public static int State = 1;", WorkerClaimOutcome.Proven)]
    [TestCase("[System.ThreadStatic] public static int State = 1;", WorkerClaimOutcome.Unknown)]
    [TestCase("public static readonly int State = 1;", WorkerClaimOutcome.Proven)]
    [TestCase("static Other() { }", WorkerClaimOutcome.Proven)]
    [TestCase("static Other() { System.Console.WriteLine(); }", WorkerClaimOutcome.Unknown)]
    [TestCase("", WorkerClaimOutcome.Proven)]
    public async Task WorkerPreservesFunctionalInliningAndChecksInitializationEffects(string field, WorkerClaimOutcome pure)
    {
        ArgumentNullException.ThrowIfNull(field);

        var source =
            "using SharpProof.Attributes; public static class Other { "
            + field
            + " public static int Helper(int x) { return x; } } public static class C { [EnforcePure] public static int Target(int x) { Contract.Ensures(Contract.Result<int>() == x); return Other.Helper(x); } }";
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);

        var callable = project.Snapshot.CompilerManifest.Callables.Single();
        var purity = callable.EffectClaims.Single().ClaimId;

        Assert.That(response.ClaimResults.Single(row => row.ClaimId == purity).Outcome, Is.EqualTo(pure));
        if (!field.StartsWith("static Other() { System", StringComparison.Ordinal))
        {
            Assert.That(response.ClaimResults.Single(row => row.ClaimId != purity).Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        }
    }

    [TestCase("x", WorkerClaimOutcome.Proven)]
    [TestCase("x + 1", WorkerClaimOutcome.Refuted)]
    [TestCase("Echo(x)", WorkerClaimOutcome.Proven)]
    [TestCase("Echo(x + 1)", WorkerClaimOutcome.Refuted)]
    public async Task StaticFreeCalleeKeepsValueClaimsAndOpensEffectClaims(string result, WorkerClaimOutcome ensures)
    {
        var source =
            "using SharpProof.Attributes; public static class Other { private static readonly int State = Start(); "
            + "private static int Start() { System.Console.WriteLine(); return 1; } private static int Echo(int x) => x; "
            + "public static int Helper(int x) { return "
            + result
            + "; } } public static class C { [EnforcePure] public static int Target(int x) { Contract.Ensures(Contract.Result<int>() == x); return Other.Helper(x); } }";
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);

        var purity = project.Snapshot.CompilerManifest.Callables.Single().EffectClaims.Single().ClaimId;

        Assert.That(response.ClaimResults.Single(row => row.ClaimId == purity).Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(response.ClaimResults.Single(row => row.ClaimId != purity).Outcome, Is.EqualTo(ensures));
    }

    [Test]
    public async Task AGuardedTemporaryBuilderRetainsInitializerEffectsAndFaults()
    {
        const string source = """
            using SharpProof.Attributes;
            public ref struct Builder(Owner owner)
            {
                static readonly int Seed = System.Console.Read();
                public int Build() => Seed;
            }
            public sealed class Owner
            {
                public bool Skip;
                [EnforcePure, DoesNotThrow]
                public int Target() => Skip ? 0 : new Builder(this).Build();
            }
            """;
        var body = Prepare(source).Total;
        Assert.That(body, Is.Not.Null);
        Assert.That(body!.IsBodyAbstraction, Is.False);
        Assert.That(body.EffectsCompleteAtEntry, Is.False);
        Assert.That(body.ExceptionConstraints, Is.Empty);

        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        Assert.That(response.ClaimResults, Has.Length.EqualTo(2));
        foreach (var claim in response.ClaimResults)
        {
            Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), claim.Reason.ToString());
        }
    }

    [TestCase("public Other(int value) { Value = value; }", "new Other(x)")]
    [TestCase("", "new Other { Value = x }")]
    public async Task NonLeadingAllocationsPreserveValuesAndLeaveInitializerEffectsUnknown(string constructor, string allocation)
    {
        ArgumentNullException.ThrowIfNull(constructor);
        ArgumentNullException.ThrowIfNull(allocation);

        var source = $$"""
            using SharpProof.Attributes;
            public sealed class Other
            {
                private static readonly int Seed = System.Console.Read();
                public int Value;
                {{constructor}}
            }
            public static class Subject
            {
                [EnforcePure, DoesNotThrow]
                public static int Target(int x)
                {
                    Contract.Ensures(Contract.Result<int>() == x);
                    if (x < 0) return x;
                    return {{allocation}}.Value;
                }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);
        var callable = project.Snapshot.CompilerManifest.Callables.Single();
        var effectClaims = callable.EffectClaims.Select(static claim => claim.ClaimId).ToArray();
        Assert.That(effectClaims, Has.Length.EqualTo(2));
        foreach (var claim in effectClaims)
        {
            Assert.That(response.ClaimResults.Single(row => row.ClaimId == claim).Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        }
        Assert.That(response.ClaimResults.Single(row => !effectClaims.Contains(row.ClaimId)).Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("public sealed class Derived : Base { }", WorkerClaimOutcome.Proven)]
    [TestCase("public sealed class Derived : Base { public Derived() : base(2) { } }", WorkerClaimOutcome.Proven)]
    [TestCase("public sealed class Derived : Base { public Derived() : base(2) { Counter.Count++; } }", WorkerClaimOutcome.Unknown)]
    public async Task DerivedSingletonInitializersAreAdmitted(string derived, WorkerClaimOutcome pure)
    {
        ArgumentNullException.ThrowIfNull(derived);

        var source =
            "using SharpProof.Attributes; public static class Counter { public static int Count; } "
            + "public abstract class Base { private readonly int size; protected Base() { size = 1; } protected Base(int size) { this.size = size; } } "
            + derived
            + " public static class Other { private static readonly Base Default = new Derived(); public static int Helper(int x) { return x; } } "
            + "public static class C { [EnforcePure] public static int Target(int x) { return Other.Helper(x); } }";
        var result = await NativeEffectSiteVerifier.VerifyPurityAsync(
            Prepare(source),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(
            result.Outcome is ProvenOutcome ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Unknown,
            Is.EqualTo(pure),
            result.Reason.ToString()
        );
    }

    [Test]
    public void MutableConstantInitializerContainsAnObservableStaticStore()
    {
        const string source = "public static class Other { public static int State = 1; public static int Helper(int x) { return x; } }";
        using var image = new MemoryStream();

        Assert.That(TestCompilation.Create("CalleeInitializationRuntime", source).Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new System.Runtime.Loader.AssemblyLoadContext("CalleeInitializationRuntime", isCollectible: true);
        try
        {
            var type = runtime.LoadFromStream(image).GetType("Other")!;
            Assert.That(type.Attributes.HasFlag(System.Reflection.TypeAttributes.BeforeFieldInit), Is.True);
            Assert.That(type.TypeInitializer, Is.Not.Null);
            Assert.That(type.TypeInitializer!.GetMethodBody()!.GetILAsByteArray(), Does.Contain((byte)0x80));
            System.Runtime.CompilerServices.RuntimeHelpers.RunClassConstructor(type.TypeHandle);
            Assert.That(type.GetField("State")!.GetValue(null), Is.EqualTo(1));
            Assert.That(type.GetMethod("Helper")!.CreateDelegate<Func<int, int>>()(7), Is.EqualTo(7));
        }
        finally
        {
            runtime.Unload();
        }
    }

    [TestCase("public static int State;", "public static int Helper(int x) => x;", "Other.Helper(x)", true)]
    [TestCase("public static int State = 1;", "public int Helper(int x) => x;", "new Other().Helper(x)", true)]
    [TestCase("[System.ThreadStatic] public static int State = 1;", "public int Helper(int x) => x;", "new Other().Helper(x)", false)]
    [TestCase("public static readonly int State = 1;", "public int Helper(int x) => x;", "new Other().Helper(x)", true)]
    [TestCase("public static int State = 1;", "", "new Other(); return x", true)]
    [TestCase("[System.ThreadStatic] public static int State = 1;", "", "new Other(); return x", false)]
    [TestCase("public static readonly int State = 1;", "", "new Other(); return x", true)]
    [TestCase(
        "private static int State = Start(); private static int Start() { System.Console.WriteLine(); return 1; }",
        "public int Value; public static Other Create(int x) => new Other { Value = x };",
        "Other.Create(x).Value",
        false
    )]
    public async Task MemberAndImplicitConstructorInitializationIsPreserved(string field, string helper, string body, bool pure)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(helper);

        var expression = body?.StartsWith("new Other();", StringComparison.Ordinal) == true ? body : "return " + body;
        var source =
            "using SharpProof.Attributes; public sealed class Other { "
            + field
            + " "
            + helper
            + " } public static class C { [EnforcePure] public static int Target(int x) { "
            + expression
            + "; } }";
        var result = await NativeEffectSiteVerifier.VerifyPurityAsync(
            Prepare(source),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, pure ? Is.TypeOf<ProvenOutcome>() : Is.Null);
    }

    private static CompilerCallablePreparation Prepare(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        return preparations.Single();
    }
}
