using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Attributes;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// On an older target the ValueTask types come from the extensions package. Its struct is the core library's, so an async method
// returning one is verified exactly as one returning the core library's is: each case runs with both and must give the expected
// outcome with both. Where a claim is not proved, the same body with the core type is not proved either, so a body that stops
// lowering cannot pass as Unknown. The stub is ExtensionsValueTaskStub (tests/Shared).
[TestFixture]
public sealed class ExtensionsValueTaskRootTests
{
    private const string Header =
        "using System.Threading.Tasks; using SharpProof.Attributes;\npublic sealed class Box { public int F; }\npublic sealed class Cell<T> { public int Count; }\n";

    [TestCase("[EnforcePure] public static async VT<int> M(int x) => x * 2;", "Proven")]
    [TestCase("[EnforcePure] public static async VT M() { }", "Proven")]
    [TestCase("[EnforcePure] public static async Task<int> M(int x) { return await new VT<int>(x).ConfigureAwait(false); }", "Proven")]
    [TestCase(
        "[EnforcePure] public static async Task<int> M(int x) { return await Twice(x); } private static async VT<int> Twice(int x) { return x * 2; }",
        "Proven"
    )]
    [TestCase(
        "[EnforcePure] public static async Task<int> M(int x) { return await Twice(x).ConfigureAwait(false); } private static async VT<int> Twice(int x) { return x * 2; }",
        "Proven"
    )]
    [TestCase("[DoesNotThrow] public static async VT M() { }", "Proven")]
    [TestCase("[DoesNotThrow] public static async VT<int> M(int[] a) { return a.Length; }", "Refuted")]
    [TestCase("[DoesNotThrow] public static async VT M() { throw new System.InvalidOperationException(\"x\"); }", "Refuted")]
    [TestCase(
        "[EnforcePure] public static async Task M() { await Store(); } private static async VT Store() { s_value = 1; } private static int s_value;",
        "Refuted"
    )]
    [TestCase("[EnforcePure] public static async VT M(Box b) { b.F = 1; }", "Unknown")]
    [TestCase(
        "[AllowedExceptions(typeof(System.ArgumentException))] public static async VT M() { throw new System.InvalidOperationException(\"x\"); }",
        "Refuted"
    )]
    // An awaited generic callee returning a ValueTask of a constructed type runs as an unknown call: a claim is proved by a
    // path that never reaches it, and is not proved, or refuted, by what the callee would do.
    [TestCase(
        "[EnforcePure] public static async Task<int> M(int x) { if (x > 0) { return x; } if (x <= 0) { return 0; } return (await Make<string>(x).ConfigureAwait(false)).Count; } private static async VT<Cell<T>> Make<T>(int x) { return new Cell<T>(); }",
        "Proven"
    )]
    [TestCase(
        "[EnforcePure] public static async Task<int> M(int x) { return (await Make<string>(x).ConfigureAwait(false)).Count; } private static async VT<Cell<T>> Make<T>(int x) { return new Cell<T>(); }",
        "Unknown"
    )]
    [TestCase(
        "[DoesNotThrow] public static async Task<int> M(int x) { return (await Make<int>(x)).Count; } private static async VT<Cell<T>> Make<T>(int x) { throw new System.InvalidOperationException(\"x\"); }",
        "Unknown"
    )]
    // An unknown await may do and throw anything.
    [TestCase("[EnforcePure] public static async VT<int> M(VT<int> t) { return await t; }", "Unknown")]
    [TestCase("[DoesNotThrow] public static async VT M(VT t) { await t; }", "Unknown")]
    [TestCase("[EnforcePure] public static async Task M(VT t) { await t.ConfigureAwait(false); }", "Unknown")]
    // The returned task is a possible allocation: an allocation claim is never proved, and no replay shows the allocation.
    [TestCase("[ZeroAllocations] public static async VT<int> M(int x) => x * 2;", "Unknown")]
    public async Task AnExtensionsValueTaskIsVerifiedAsTheCoreOneIs(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(outcome);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        var core = await ResultAsync(member, extensions: false);
        var package = await ResultAsync(member, extensions: true);

        Assert.That(core.Outcome, Is.EqualTo(expected), "core: " + core.Reason);
        Assert.That(package.Outcome, Is.EqualTo(expected), "package: " + package.Reason);
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member, bool extensions)
    {
        var prefix = extensions ? "ext::System.Threading.Tasks.ValueTask" : "System.Threading.Tasks.ValueTask";
        var source =
            (extensions ? "extern alias ext;\n" : "")
            + Header
            + "public sealed class C { "
            + member.Replace("VT", prefix, StringComparison.Ordinal)
            + " }\n";
        using var directory = new TempDirectory("sharpproof-extensions-");
        // The helper that compiles a test source requires it to have no error before a reference can be added.
        var compilation = CSharpCompilation.Create(
            "TotalArtifact",
            [
                CSharpSyntaxTree.ParseText(
                    source,
                    new CSharpParseOptions(LanguageVersion.CSharp12, preprocessorSymbols: [Contract.ConditionalSymbol]),
                    "Subject.cs",
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            ],
            extensions
                ?
                [
                    .. TestMetadataReferences.WithSharpProof,
                    await ExtensionsValueTaskStub.CreateFileAsync("System.Threading.Tasks.Extensions", directory.FullName, TestContext.CurrentContext.CancellationToken),
                ]
                : TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net9.0",
            WorkerFeatureSet.All,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
        using var project = await ShadowTestProject.CreateAsync(artifact);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
