using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class UnknownCollectionExpressionTests
{
    private const string Types =
        "using System.Collections.Generic;\nusing SharpProof.Attributes;\n"
        + "public sealed class Box { public int F; }\n"
        + "public sealed class Ctx : List<int> { public Ctx() { Globals.Count++; } }\n"
        + "public sealed class SrcBag : List<int> { }\n"
        + "public sealed class Guarded : List<int> { public Guarded() { Contract.Requires(Globals.Count == 1); } }\n"
        + "public static class Globals { public static int Count; public static int Counted() { Count++; return 1; } "
        + "public static int Fails() { throw new System.InvalidOperationException(); } }\n";

    [TestCase(
        "public static int M(int x) { Contract.Requires(x > -1000 && x < 1000); Contract.Ensures(Contract.Result<int>() == x + 2); var y = x; IReadOnlyList<int> a = [y++, y++]; return y; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x > -1000 && x < 1000); Contract.Ensures(Contract.Result<int>() == x + 1); var y = x; List<int> a = [y++]; return y; }"
    )]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); IList<string> a = [\"a\"]; return 1; }")]
    [TestCase(
        "public static int M(string s) { Contract.Ensures(Contract.Result<int>() == 2); return Use([s, \"b\"]) ? 2 : 2; } static bool Use(string[] a) { return a.Length == 2; }"
    )]
    [TestCase("public static int M<T>(T t) { Contract.Ensures(Contract.Result<int>() == 1); T[] a = [t, t]; return 1; }")]
    [TestCase("public static int M(System.Guid g) { Contract.Ensures(Contract.Result<int>() == 1); System.Guid[] a = [g]; return 1; }")]
    [TestCase("public static int M(int x) { Contract.Ensures(Contract.Result<int>() == 1); int?[] a = [x, null]; return 1; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); (int, int)[] a = [(1, 2)]; return 1; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); Ctx a = []; return 1; }")]
    [TestCase(
        "public static int M(string[] parts) { Contract.Ensures(Contract.Result<int>() == 1); System.Collections.Specialized.StringCollection a = [.. parts, \"end\"]; return 1; }"
    )]
    [TestCase(
        "public static int M(System.Text.Json.Nodes.JsonArray other) { Contract.Ensures(Contract.Result<int>() == 1); System.Text.Json.Nodes.JsonArray a = [.. other, 2]; return 1; }"
    )]
    [TestCase(
        "public static int M(SrcBag b, int x) { Contract.Ensures(Contract.Result<int>() == x); int[] a = [.. b]; return x; }"
    )]
    [TestCase(
        "public static int M(SrcBag b, int x) { Contract.Ensures(Contract.Result<int>() == x); List<int> a = [.. b, x]; return x; }"
    )]
    public async Task AClaimThatDoesNotDependOnTheCollectionIsProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); List<int> a = [1]; return a.Count; }")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 1); var o = new Box(); o.F = 1; List<Box> a = [o]; a[0].F = 2; return o.F; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var before = Globals.Count; IList<int> a = [Globals.Counted()]; return Globals.Count - before; }"
    )]
    [TestCase("[DoesNotThrow] public static int M(int x) { IEnumerable<int> a = [Globals.Fails()]; return x; }")]
    [TestCase("[DoesNotThrow] public static int M(IEnumerable<int> s) { int[] a = [.. s]; return 1; }")]
    [TestCase("[EnforcePure] public static int M(int x) { List<int> a = [x]; return x; }")]
    [TestCase("[EnforcePure] public static int M(IEnumerable<int> s) { List<int> a = [.. s]; return 1; }")]
    [TestCase("[ZeroAllocations] public static int M(int x) { IReadOnlyList<int> a = [x]; return x; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); List<int> a = [1]; return a.Count; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); IList<int> a = [1]; return a.Count; }")]
    [TestCase(
        "public static int M(IEnumerable<int> s) { Contract.Ensures(Contract.Result<int>() == 0); int[] a = [.. s, 7]; return a.Length == 0 ? 1 : a[0]; }"
    )]
    [TestCase(
        "public static int M(IEnumerable<int> s) { Contract.Ensures(Contract.Result<int>() == 0); return Use([7, .. s]); } static int Use(int[] a) { return a.Length == 0 ? 0 : a[0]; }"
    )]
    [TestCase(
        "public static int M(IEnumerable<string> s) { Contract.Ensures(Contract.Result<int>() == 1); string[] a = [.. s]; return a.Length == 0 || a[0] == null ? 1 : 0; }"
    )]
    [TestCase(
        "public static bool M(IEnumerable<int> s) { Contract.Ensures(Contract.Result<bool>()); int[] a = [.. s]; int[] b = [.. s]; return a != b; }"
    )]
    [TestCase("public static int M<T>(T t) { Contract.Ensures(Contract.Result<int>() == 0); T[] a = [t]; return a.Length; }")]
    [TestCase("public static bool M(int x) { Contract.Ensures(Contract.Result<bool>()); int?[] a = [x]; return a[0] == null; }")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var before = Globals.Count; System.Guid[] a = [Globals.Counted() == 1 ? default : default]; return Globals.Count - before; }"
    )]
    [TestCase("[DoesNotThrow] public static int M<T>(System.Collections.Generic.IEnumerable<T> s) { T[] a = [.. s]; return 1; }")]
    [TestCase("[EnforcePure] public static int M<T>(T t) { T[] a = [t]; return 1; }")]
    [TestCase("[ZeroAllocations] public static int M<T>(T t) { T[] a = [t]; return 1; }")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var before = Globals.Count; Ctx a = []; return Globals.Count - before; }"
    )]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 0); Ctx a = []; return a.Count; }")]
    [TestCase("[EnforcePure] public static int M() { Ctx a = []; return 1; }")]
    [TestCase("[DoesNotThrow] public static int M() { Ctx a = []; return 1; }")]
    [TestCase("public static int M() { Contract.Ensures(Contract.Result<int>() == 1); Guarded a = []; return 1; }")]
    [TestCase(
        "[EnforcePure] public static int M(string[] parts) { System.Collections.Specialized.StringCollection a = [.. parts, \"end\"]; return 1; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(System.Text.Json.Nodes.JsonArray other) { System.Text.Json.Nodes.JsonArray a = [.. other, 2]; return 1; }"
    )]
    [TestCase(
        "public static int M(string[] parts) { Contract.Ensures(Contract.Result<int>() == 0); System.Collections.Specialized.StringCollection a = [.. parts]; return a.Count; }"
    )]
    [TestCase(
        "public static int M(System.Text.Json.Nodes.JsonArray other) { Contract.Ensures(Contract.Result<int>() == 1); System.Text.Json.Nodes.JsonArray a = [.. other, 2]; return a.Count; }"
    )]
    [TestCase("[EnforcePure] public static int M(SrcBag b) { int[] a = [.. b]; return 1; }")]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var before = Globals.Count; int[] a = [.. new SrcBag(), Globals.Counted()]; return Globals.Count - before; }"
    )]
    public async Task NothingIsProvenAboutWhatItHoldsReadsOrRuns(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("IEnumerable<string>", "[s]")]
    [TestCase("IReadOnlyList<string>", "[s, s]")]
    [TestCase("IList<string>", "[s]")]
    [TestCase("List<string>", "[s]")]
    [TestCase("string[]", "[.. new[] { s }]")]
    [TestCase("IEnumerable<string>", "[.. new[] { s }]")]
    public async Task ACalleeThatReturnsOneUnderABranchLeavesTheRunComplete(string type, string expression)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(expression);

        var callee = " static " + type + " Make(string s) { if (s != null) { return " + expression + "; } return null; }";
        var result = await ResultAsync(
            "public static bool M(string s) { Contract.Ensures(!Contract.Result<bool>()); return Make(s) != null; }" + callee
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());

        var effect = await ResultAsync("[EnforcePure] public static object M(string s) { return Make(s); }" + callee);

        Assert.That(effect.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), effect.Reason.ToString());
    }

    [TestCase("IEnumerable<string>", "[s]")]
    [TestCase("string[]", "[s]")]
    [TestCase("IEnumerable<string>", "[.. new[] { s }]")]
    [TestCase("string[]", "[.. new[] { s }]")]
    [TestCase("System.Guid[]", "[default(System.Guid)]")]
    [TestCase("int?[]", "[1, null]")]
    public async Task ACollectionHandedThroughACalleeLeavesTheRunComplete(string type, string expression)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(expression);

        var result = await ResultAsync(
            "public static bool M(string s) { Contract.Ensures(!Contract.Result<bool>()); return Pass("
                + expression
                + ", s) != null; } static "
                + type
                + " Pass("
                + type
                + " value, string s) { if (s != null) { return value; } return null; }"
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static int M(int x, int[] arr) { Contract.Requires(x < int.MaxValue); Contract.Ensures(Contract.Result<int>() == x + 1); var y = x; ExternalBag<int> b = [..arr, y++]; return y; }"
    )]
    [TestCase(
        "public static int M(int x, int[] arr) { Contract.Requires(x < int.MaxValue); Contract.Ensures(Contract.Result<int>() == x + 1); var y = x; ExternalStructBag<int> b = [..arr, y++]; return y; }"
    )]
    [TestCase(
        "public static int M(int x) { Contract.Requires(x < int.MaxValue); Contract.Ensures(Contract.Result<int>() == x + 1); var y = x; ExternalBag<int> s = []; ExternalBag<int> b = [..s, y++]; return y; }"
    )]
    public async Task ExternalMetadataCollectionSpreadPreservesProvenIndependentClaims(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultWithExternalCollectionsAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow] public static int M(int[] arr) { ExternalBag<int> b = [..arr]; return 0; }")]
    [TestCase("[EnforcePure] public static int M(int[] arr) { ExternalBag<int> b = [..arr]; return 0; }")]
    [TestCase("[ZeroAllocations] public static int M(int[] arr) { ExternalBag<int> b = [..arr]; return 0; }")]
    [TestCase("[DoesNotThrow] public static int M(int[] arr) { ExternalStructBag<int> b = [..arr]; return 0; }")]
    [TestCase("[EnforcePure] public static int M(int[] arr) { ExternalStructBag<int> b = [..arr]; return 0; }")]
    [TestCase("[ZeroAllocations] public static int M(int[] arr) { ExternalStructBag<int> b = [..arr]; return 0; }")]
    [TestCase(
        "public static int M(int[] arr) { Contract.Ensures(Contract.Result<int>() == 0); var before = Globals.Count; ExternalBag<int> b = [..arr]; return Globals.Count - before; }"
    )]
    [TestCase(
        "public static int M(Box[] arr) { Contract.Ensures(Contract.Result<int>() == 1); var box = new Box(); box.F = 1; ExternalBag<Box> b = [..arr, box]; return box.F; }"
    )]
    [TestCase(
        "public static int M(int n, int[] arr) { Contract.Requires(arr == null && n < int.MaxValue); Contract.Ensures(Contract.Result<int>() == n + 1); var y = n; try { ExternalBag<int> b = [..arr, y++]; } catch (System.Exception) { } return y; }"
    )]
    public async Task ExternalMetadataCollectionSpreadDoesNotProveEffectfulOrOrderViolatingClaims(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultWithExternalCollectionsAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultWithExternalCollectionsAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var token = TestContext.CurrentContext.CancellationToken;
        var external = CSharpCompilation.Create(
            "ExternalCollections",
            [
                CSharpSyntaxTree.ParseText(
                    """
                    using System.Collections;
                    using System.Collections.Generic;
                    public sealed class ExternalBag<T> : IEnumerable<T>
                    {
                        public ExternalBag() { }
                        public void Add(T item) { }
                        public IEnumerator<T> GetEnumerator() => null!;
                        IEnumerator IEnumerable.GetEnumerator() => null!;
                    }
                    public struct ExternalStructBag<T> : IEnumerable<T>
                    {
                        public void Add(T item) { }
                        public IEnumerator<T> GetEnumerator() => null!;
                        IEnumerator IEnumerable.GetEnumerator() => null!;
                    }
                    """,
                    cancellationToken: token
                ),
            ],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var externalDir = new TempDirectory("sharpproof-ext-collections-");
        var externalPath = Path.Combine(externalDir.FullName, "ExternalCollections.dll");
        CompilationAssert.EmitSucceeded(external.Emit(externalPath, cancellationToken: token));
        var compilation = CSharpCompilation.Create(
            "TotalArtifact",
            [
                CSharpSyntaxTree.ParseText(
                    Types + "public static class C { " + member + " }\n",
                    new CSharpParseOptions(
                        LanguageVersion.CSharp12,
                        preprocessorSymbols: [SharpProof.Attributes.Contract.ConditionalSymbol]
                    ),
                    "Subject.cs",
                    cancellationToken: token
                ),
            ],
            TestMetadataReferences.WithSharpProof.Add(MetadataReference.CreateFromFile(externalPath)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net9.0",
            WorkerFeatureSet.All,
            new ClaimManifestBuilder(compilation).Build(),
            WorkerBudgets.DefaultMaximumExpressionDepth,
            token
        );
        using var project = await ShadowTestProject.CreateAsync(artifact);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, token);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), string.Join("; ", response.Errors));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(Types + "public static class C { " + member + " }\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), string.Join("; ", response.Errors));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
