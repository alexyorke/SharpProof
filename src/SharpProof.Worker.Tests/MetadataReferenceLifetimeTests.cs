using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class MetadataReferenceLifetimeTests
{
    private const string Resize = "byte[] buffer, int size";
    private const string Converter =
        "System.Text.Json.Serialization.JsonConverter<string> converter, ref System.Text.Json.Utf8JsonReader reader";

    [TestCase("decimal[]")]
    [TestCase("int?[]")]
    [TestCase("int[][]")]
    [TestCase("object[][]")]
    public async Task ResizingALocalSetsItsLengthForAnySource(string arrayType)
    {
        var result = await ResultAsync(
            arrayType + " source",
            "Contract.Ensures(Contract.Result<int>() == 2); var local = source; System.Array.Resize(ref local, 2); return local.Length;"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("decimal[]", 1, 0, true)]
    [TestCase("decimal[]", 1, 1, false)]
    [TestCase("int?[]", 2, 1, true)]
    [TestCase("int?[]", 2, 0, false)]
    [TestCase("object[][]", 2, 1, true)]
    [TestCase("object[][]", 1, 1, false)]
    public async Task ResizeReusesTheSourceOnlyWhenItsLengthMatches(string arrayType, int length, int expected, bool proven)
    {
        var result = await ResultAsync(
            arrayType + " source",
            $"Contract.Requires(source != null && source.Length == {length}); Contract.Ensures(Contract.Result<int>() == {expected}); "
                + "var local = source; System.Array.Resize(ref local, 2); return local == source ? 1 : 0;"
        );

        Assert.That(
            result.Outcome,
            proven ? Is.EqualTo(WorkerClaimOutcome.Proven) : Is.Not.EqualTo(WorkerClaimOutcome.Proven),
            result.Reason.ToString()
        );
    }

    [TestCase(Resize, "System.Array.Resize(ref buffer, size);")]
    [TestCase(Converter, "converter.Read(ref reader, typeof(string), null);")]
    [TestCase("System.Threading.SpinLock gate", "bool taken = false; gate.Enter(ref taken);")]
    [TestCase("int a, int b", "System.Runtime.CompilerServices.Unsafe.AreSame(in a, in b);")]
    [TestCase("string s", "int.TryParse(s, out S.F);")]
    public async Task ReferenceCallKeepsUnexposedValues(string parameters, string call)
    {
        var result = await ResultAsync(
            parameters + ", int seed",
            "Contract.Ensures(Contract.Result<int>() == seed); int keep = seed; try { " + call + " } catch { return keep; } return keep;"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(Resize, "int before = buffer.Length; System.Array.Resize(ref buffer, size); return buffer.Length - before;")]
    [TestCase(Converter, "long before = reader.BytesConsumed; converter.Read(ref reader, typeof(string), null); return reader.BytesConsumed == before ? 0 : 1;")]
    [TestCase("System.Threading.SpinLock gate", "bool taken = false; gate.Enter(ref taken); return taken ? 1 : 0;")]
    [TestCase("System.Threading.SpinLock gate", "bool taken = false; try { gate.Enter(ref taken); } catch { return taken ? 1 : 0; } return 0;")]
    [TestCase("System.Threading.SpinLock gate", "bool before = gate.IsHeld, taken = false; gate.Enter(ref taken); return before == gate.IsHeld ? 0 : 1;")]
    [TestCase("System.Threading.SpinLock gate", "bool taken = false; System.Action set = () => taken = true; gate.Enter(ref taken); set(); return taken ? 1 : 0;")]
    [TestCase("string s", "S.F = 0; int.TryParse(s, out S.F); return S.F;")]
    public async Task ReferenceCallInvalidatesExposedValuesOnBothExits(string parameters, string body)
    {
        var result = await ResultAsync(parameters, "Contract.Ensures(Contract.Result<int>() == 0); " + body);

        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    // The callee can keep the reference in a stack-only value, so a later store changes a local that was already read.
    [TestCase("Library.Keep(ref x, out var alias);", "alias[0]")]
    [TestCase("var alias = Library.View(ref x);", "alias[0]")]
    [TestCase("scoped Cursor alias = default; alias.Bind(ref x);", "alias.Slot")]
    public async Task EscapingReferenceIsNotProven(string alias, string place)
    {
        var library = TestCompilation.Create(
            "ReferenceLifetimeLibrary",
            """
            using System;
            using System.Diagnostics.CodeAnalysis;
            public ref struct Cursor { public ref int Slot; public void Bind([UnscopedRef] ref int n) => Slot = ref n; }
            public static class Library
            {
                public static void Keep(ref int n, out Span<int> s) => s = new Span<int>(ref n);
                public static Span<int> View(ref int n) => new Span<int>(ref n);
            }
            """
        );
        using var directory = new TempDirectory("sharpproof-lifetime-");
        var path = Path.Combine(directory.FullName, "Library.dll");
        Assert.That(library.Emit(path, cancellationToken: TestContext.CurrentContext.CancellationToken).Success, Is.True);
        var result = await ResultAsync(
            "int x",
            $"Contract.Ensures(Contract.Result<int>() == 0); {alias} int before = x; {place} = before + 1; return x - before;",
            MetadataReference.CreateFromFile(path)
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string parameters, string body, params MetadataReference[] references)
    {
        var empty = TestCompilation.Create("ReferenceLifetime", "public static class S { public static int F; }");
        var compilation = empty
            .AddReferences(references)
            .AddSyntaxTrees(
                CSharpSyntaxTree.ParseText(
                    $"using SharpProof.Attributes; public static class C {{ public static int M({parameters}) {{ {body} }} }}",
                    (CSharpParseOptions)empty.SyntaxTrees[0].Options,
                    "Subject.cs",
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            );
        CompilationAssert.NoErrors(compilation);
        using var project = await ShadowTestProject.CreateAsync(
            CompilerManifestArtifactProducer.Create(
                compilation,
                "/project",
                "net10.0",
                WorkerFeatureSet.All,
                new ClaimManifestBuilder(compilation).Build(),
                WorkerBudgets.DefaultMaximumExpressionDepth,
                TestContext.CurrentContext.CancellationToken
            )
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Postcondition
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
