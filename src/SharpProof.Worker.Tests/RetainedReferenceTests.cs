using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A call can hand back a reference to a local that it received by reference. A later store through that
// reference changes the local, so a value that was read before the store says nothing about the local.
[TestFixture]
public sealed class RetainedReferenceTests
{
    private const string Library = """
        using System;
        using System.Diagnostics.CodeAnalysis;
        using System.Runtime.CompilerServices;
        public struct Cell
        {
            public int F;
            [UnscopedRef] public ref int Slot(out int n) { n = 0; return ref F; }
            [UnscopedRef] public Span<int> View(out int n) { n = 0; return new Span<int>(ref F); }
        }
        public class Holder
        {
            public ref int At(ref int n) => ref n;
        }
        public static class Library
        {
            public static ref T Same<T>(ref T n) => ref n;
            public static ref int Second(ref int a, ref int b) => ref b;
            public static ref int Input(ref int a, in int b) => ref Unsafe.AsRef(in b);
            public static ref int Output([UnscopedRef] out int n) { n = 0; return ref n; }
            public static Span<int> View([UnscopedRef] out int n) { n = 0; return new Span<int>(ref n); }
            public static void Keep([UnscopedRef] out int n, out Span<int> view) { n = 0; view = new Span<int>(ref n); }
            public static ref int First(int[] a) => ref a[0];
            public static ref int FirstAndCount(int[] a, out int n) { n = a.Length; return ref a[0]; }
        }
        """;

    private TempDirectory? _directory;
    private MetadataReference? _library;

    [OneTimeSetUp]
    public void CompileLibrary()
    {
        var library = TestCompilation.Create("RetainedReferenceLibrary", Library);
        _directory = new TempDirectory("sharpproof-retained-");
        var path = Path.Combine(_directory.FullName, "Library.dll");
        var emitted = library.Emit(path, cancellationToken: TestContext.CurrentContext.CancellationToken);
        Assert.That(emitted.Success, Is.True, string.Join(Environment.NewLine, emitted.Diagnostics));
        _library = MetadataReference.CreateFromFile(path);
    }

    [OneTimeTearDown]
    public void DeleteLibrary()
    {
        _directory?.Dispose();
    }

    [TestCase("ref int alias = ref Unsafe.Add(ref x, 0); int before = x; alias = before + 1; return x - before;")]
    [TestCase("ref int alias = ref Unsafe.As<int, int>(ref x); int before = x; alias = before + 1; return x - before;")]
    [TestCase("ref int alias = ref Library.Same(ref x); int before = x; alias++; return x - before;")]
    [TestCase("ref int alias = ref Library.Same(ref x); ref int copy = ref alias; x = 0; copy = 1; return x;")]
    [TestCase("ref int alias = ref Library.Same(ref x); int before = x; alias += 2; return x - before;")]
    [TestCase("ref int alias = ref Library.Second(ref x, ref y); int before = y; alias = before + 1; return y - before;")]
    [TestCase("ref int alias = ref Library.Input(ref x, in y); int before = y; alias = before + 1; return y - before;")]
    [TestCase("ref int alias = ref new Holder().At(ref x); int before = x; alias = before + 1; return x - before;")]
    [TestCase("ref int alias = ref Library.Output(out x); x = 0; alias = 1; return x;")]
    [TestCase("ref int alias = ref Library.Same(ref x); x = 0; for (int i = 0; i < 2; i++) { alias = 1; } return x;")]
    [TestCase("ref int alias = ref Library.Same(ref x); x = 0; try { alias = 1; } finally { } return x;")]
    [TestCase("ref int[] alias = ref Library.Same(ref a); a = new int[0]; alias = new int[5]; return a.Length;")]
    [TestCase("return Inner(x); static int Inner(int n) { ref int alias = ref Library.Same(ref n); n = 0; alias = 1; return n; }")]
    [TestCase("ref int alias = ref Library.Second(ref x, ref x); x = 0; alias = 1; return x;")]
    [TestCase("ref int alias = ref Library.Same(ref a[0]); a[0] = 0; alias = 1; return a[0];")]
    public async Task AStoreThroughAReturnedReferenceIsNotProven(string body)
    {
        await AssertNotProvenAsync(body);
    }

    [TestCase("ref int alias = ref Same(ref x); x = 0; alias = 1; return x; static ref int Same(ref int n) => ref n;")]
    [TestCase("ref int alias = ref Same(ref x); x = 0; alias = 1; return x; static ref int Same(ref int n) => ref Library.Same(ref n);")]
    [TestCase("ref int alias = ref First(a); a[0] = 0; alias = 1; return a[0]; static ref int First(int[] v) => ref v[0];")]
    [TestCase("var slot = new Slot(); ref int alias = ref slot.Value; slot.F = 0; alias = 1; return slot.F;")]
    [TestCase("ref int alias = ref Slot.Shared(); Slot.S = 0; alias = 1; return Slot.S;")]
    [TestCase("_ = new Keeper(ref x, out var alias); x = 0; alias[0] = 1; return x;")]
    [TestCase("Own own = default; ref int alias = ref own.Self(); own.F = 0; alias = 1; return own.F;")]
    public async Task AStoreThroughASourceReferenceIsNotProven(string body)
    {
        await AssertNotProvenAsync(body);
    }

    [TestCase("var alias = MemoryMarshal.CreateSpan(ref x, 1); x = 0; alias[0] = 1; return x;")]
    [TestCase("ref int alias = ref Unsafe.AsRef(in x); x = 0; alias = 1; return x;")]
    public async Task AParameterThatIsOnlyDeclaredScopedIsStillRetained(string body)
    {
        await AssertNotProvenAsync(body);
    }

    [TestCase("var alias = Library.View(out x); x = 0; alias[0] = 1; return x;")]
    [TestCase("var alias = Library.View(out x); x = 0; alias.Fill(1); return x;")]
    [TestCase("Library.Keep(out x, out var alias); x = 0; alias[0] = 1; return x;")]
    [TestCase("var alias = View(out x); x = 0; alias[0] = 1; return x; static Span<int> View([UnscopedRef] out int n) => Library.View(out n);")]
    public async Task AStoreThroughAStackOnlyResultIsNotProven(string body)
    {
        await AssertNotProvenAsync(body);
    }

    [TestCase("Cell cell = default; ref int alias = ref cell.Slot(out x); int before = cell.F; alias = before + 1; return cell.F - before;")]
    [TestCase("Cell cell = default; var alias = cell.View(out x); int before = cell.F; alias[0] = before + 1; return cell.F - before;")]
    [TestCase("Own own = default; ref Own alias = ref Library.Same(ref own); own.F = 1; alias.F = 2; return own.F - 1;")]
    public async Task AStoreThroughAReferenceToAStructFieldIsNotProven(string body)
    {
        await AssertNotProvenAsync(body);
    }

    [TestCase("ref int alias = ref Library.Same(ref x); int before = y; alias = 1; return y - before;")]
    [TestCase("ref int alias = ref Unsafe.Add(ref x, 0); int before = y; alias = 1; return y - before;")]
    [TestCase("ref int alias = ref Library.Same(ref x); int before = x; int read = alias; return x - before;")]
    [TestCase("ref int alias = ref Library.Same(ref x); alias = 1; x = 0; return x;")]
    [TestCase("ref int alias = ref a[0]; int before = x; alias = before + 1; return x - before;")]
    [TestCase("ref int alias = ref Library.First(a); int before = x; alias = before + 1; return x - before;")]
    [TestCase("ref int alias = ref MemoryMarshal.GetArrayDataReference(a); int before = x; alias = 1; return x - before;")]
    [TestCase("ref int alias = ref Library.FirstAndCount(a, out x); int before = x; alias = before + 1; return x - before;")]
    [TestCase("ref int alias = ref Library.Same(ref a[0]); int before = x; alias = before + 1; return x - before;")]
    [TestCase("ref int alias = ref Unsafe.Add(ref a[0], 0); int before = x; alias = before + 1; return x - before;")]
    [TestCase("ref int alias = ref First(a); int before = x; alias = before + 1; return x - before; static ref int First(int[] v) => ref v[0];")]
    [TestCase("ref int alias = ref new Slot().Value; int before = x; alias = before + 1; return x - before;")]
    [TestCase("var alias = MemoryMarshal.CreateSpan(ref x, 1); int before = y; alias[0] = before + 1; return y - before;")]
    [TestCase(
        "ref int alias = ref CollectionsMarshal.GetValueRefOrAddDefault(new Dictionary<int, int>(), x, out bool exists); exists = true; alias = 1; return exists ? 0 : 1;"
    )]
    [TestCase("bool ok = int.TryParse(\"1\", out x); x = 0; a[0] = 1; return x;")]
    [TestCase("Cell cell = default; ref int alias = ref cell.Slot(out x); int before = x; alias = before + 1; return x - before;")]
    [TestCase(
        "int before = y; try { var alias = View(out x); alias[0] = 1; } catch { } return y - before; "
            + "static Span<int> View([UnscopedRef] out int n) => Library.View(out n);"
    )]
    public async Task AnUnrelatedLocalStaysProven(string body)
    {
        var result = await ResultAsync(body);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private async Task AssertNotProvenAsync(string body)
    {
        var result = await ResultAsync(body);

        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private async Task<WorkerClaimResult> ResultAsync(string body)
    {
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        var source = $$"""
            using System;
            using System.Collections.Generic;
            using System.Diagnostics.CodeAnalysis;
            using System.Runtime.CompilerServices;
            using System.Runtime.InteropServices;
            using SharpProof.Attributes;
            public struct Own { public int F; [UnscopedRef] public ref int Self() => ref F; }
            public sealed class Keeper { public Keeper([UnscopedRef] ref int n, out Span<int> view) => view = new Span<int>(ref n); }
            public sealed class Slot
            {
                public static int S;
                public int F;
                public ref int Value => ref F;
                public static ref int Shared() => ref S;
            }
            public static class C
            {
                public static int M(int x, int y, int[] a) { Contract.Ensures(Contract.Result<int>() == 0); {{body}} }
            }
            """;
        var empty = TestCompilation.Create("RetainedReference", "public static class Empty { }");
        var compilation = empty
            .AddReferences(_library!)
            .AddSyntaxTrees(
                CSharpSyntaxTree.ParseText(
                    source,
                    (CSharpParseOptions)empty.SyntaxTrees[0].Options,
                    "Subject.cs",
                    cancellationToken: cancellationToken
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
                cancellationToken
            )
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, cancellationToken);

        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Postcondition
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
