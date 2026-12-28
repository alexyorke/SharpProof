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
        System.ArgumentNullException.ThrowIfNull(members);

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
    // An empty static constructor runs nothing; one that calls code is an
    // entry effect.
    [TestCase("static Other() { }", WorkerClaimOutcome.Proven)]
    [TestCase("static Other() { System.Console.WriteLine(); }", WorkerClaimOutcome.Unknown)]
    [TestCase("", WorkerClaimOutcome.Proven)]
    public async Task WorkerPreservesFunctionalInliningAndChecksInitializationEffects(string field, WorkerClaimOutcome pure)
    {
        System.ArgumentNullException.ThrowIfNull(field);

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

    // A static method that reaches no static state is expanded even when its
    // type's initializer is arbitrary: its postcondition is proved and its
    // purity stays open.
    [TestCase("x", WorkerClaimOutcome.Proven)]
    [TestCase("x + 1", WorkerClaimOutcome.Refuted)]
    public async Task StaticFreeCalleeKeepsValueClaimsAndOpensEffectClaims(string result, WorkerClaimOutcome ensures)
    {
        var source =
            "using SharpProof.Attributes; public static class Other { private static readonly int State = Start(); "
            + "private static int Start() { System.Console.WriteLine(); return 1; } public static int Helper(int x) { return "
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

    // A singleton of a class derived from a source base: the chain of
    // constructors only stores into the new instance.
    [TestCase("public sealed class Derived : Base { }", WorkerClaimOutcome.Proven)]
    [TestCase("public sealed class Derived : Base { public Derived() : base(2) { } }", WorkerClaimOutcome.Proven)]
    [TestCase("public sealed class Derived : Base { public Derived() : base(2) { Counter.Count++; } }", WorkerClaimOutcome.Unknown)]
    public async Task DerivedSingletonInitializersAreAdmitted(string derived, WorkerClaimOutcome pure)
    {
        System.ArgumentNullException.ThrowIfNull(derived);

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
    public async Task MemberAndImplicitConstructorInitializationIsPreserved(string field, string helper, string body, bool pure)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        System.ArgumentNullException.ThrowIfNull(field);
        System.ArgumentNullException.ThrowIfNull(helper);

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
        System.ArgumentNullException.ThrowIfNull(source);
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
