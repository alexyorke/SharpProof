using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class RefPointerArrayDynamicLocalSoundnessTests
{
    private const string SupportingTypes = """
        using System;
        using System.Collections.Generic;
        using System.Runtime.InteropServices;
        using SharpProof.Attributes;

        public struct Point
        {
            public int X;
            public int Y;
            public Point(int x, int y) { X = x; Y = y; }
        }

        public sealed class Box
        {
            public int Value;
            public string Name;
            public Point Location;
        }
        """;

    [TestCase("int x = 1; ref int r = ref x; r = 5; return x == 5;")]
    [TestCase("int x = 1, y = 2; ref int r = ref x; ref int saved = ref r; r = ref y; saved++; return x == 2 && y == 2;")]
    [TestCase("var a = new int[2]; int i = 0; ref int r = ref a[i++]; ref int saved = ref r; r = ref a[1]; saved = 5; return i == 1 && a[0] == 5 && a[1] == 0;")]
    [TestCase("int x = 1; ref int r = ref x; r += 4; r++; return x == 6;")]
    [TestCase("int x = 1, y = 2; ref int r = ref x; r = ref y; r = 5; return x == 1 && y == 5;")]
    [TestCase(
        "int x = 0, y = 1; ref int r = ref x; r = ref y; int captured; try { r++; captured = r; } finally { y++; } return captured == 2 && x == 0 && y == 3;"
    )]
    [TestCase(
        "int x = 1, y = 2; ref int r = ref x; try { r = ref y; } catch { return x == 1; } r++; return x == 1 && y == 3;"
    )]
    [TestCase(
        "int x = 1, y = 2; ref int r = ref x; try { r = ref y; } finally { x++; } r++; return x == 2 && y == 3;"
    )]
    [TestCase(
        "int x = 1, y = 2; ref int r = ref x; ref int saved = ref r; try { r = ref y; r++; return saved == 1 && y == 3; } finally { x++; }"
    )]
    [TestCase(
        "var a = new int[2]; int i = 1; ref int r = ref a[0]; r = ref a[i]; try { i = 0; r = 5; } finally { a[0]++; } return a[0] == 1 && a[1] == 5;"
    )]
    [TestCase("var a = new int[2]; int i = 1; ref int r = ref a[0]; r = ref a[i]; i = 0; r++; return a[0] == 0 && a[1] == 1;")]
    [TestCase("Point p = new Point(1, 2); ref Point r = ref p; r.X = 7; return p.X == 7 && p.Y == 2;")]
    [TestCase("var a = new int[2]; ref int r = ref a[0]; r = flag ? 1 : 2; return r == a[0];")]
    [TestCase("var box = new Box(); ref int r = ref box.Value; r = 9; return box.Value == 9;")]
    [TestCase("dynamic d = default; return d is null;")]
    [TestCase("dynamic d = new object(); return d is not null;")]
    [TestCase("int[][] rows = default; return rows is null;")]
    [TestCase("int[][,] grids = new int[3][,]; return grids.Length == 3;")]
    [TestCase("int* p = default; return p is null;")]
    public async Task LocalSemanticsAreProvenEndToEnd(string body)
    {
        var claim = await SingleAsync(
            SupportingTypes
                + "\npublic static unsafe class C { public static bool M(bool flag) { Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [TestCase(
        "int x = 1, y = 2; ref int r = ref x; r = ref y; try { r = 5; } finally { x++; } return y == 2;",
        nameof(WorkerClaimOutcome.Refuted)
    )]
    [TestCase(
        "int x = 1, y = 2; ref int r = ref x; r = ref y; try { y++; } finally { r = ref x; } return r == 3;",
        nameof(WorkerClaimOutcome.Unknown)
    )]
    [TestCase(
        "int x = 1, y = 2; ref int r = ref x; try { throw null!; } catch { do { if (r == x) return false; r = ref y; } while (flag); return true; }",
        nameof(WorkerClaimOutcome.Unknown)
    )]
    [TestCase(
        "int x = 1; var a = new int[1]; ref int r = ref x; try { r = ref a[1]; } catch { return r == 0; } return true;",
        nameof(WorkerClaimOutcome.Unknown)
    )]
    public async Task ProtectedRebindingCannotProveAStaleLocation(string body, string expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        var claim = await SingleAsync(
            SupportingTypes
                + "\npublic static class C { public static bool M(bool flag) { Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome.ToString(), Is.EqualTo(expected), claim.Reason.ToString());
    }

    [TestCase("ref int r = ref a.Value; int before = r; b.Value = before + 1; return r == before;")]
    [TestCase("int x = 1, y = 2; ref int r = ref x; ref int saved = ref r; r = ref y; saved++; return x == 1;")]
    [TestCase("ref int r = ref arr[0]; ref int saved = ref r; r = ref arr[1]; saved = 5; return arr[1] == 5;")]
    [TestCase("ref int r = ref arr[0]; r = flag ? 1 : 2; return arr[0] == 1;")]
    [TestCase("ref int r = ref arr[0]; r = ref arr[1]; r = 5; return arr[0] == 5;")]
    [TestCase("ref Point p = ref pts[0]; p.X = 5; return otherPts[0].X == 0;")]
    [TestCase("ref int r = ref span[0]; int before = r; span[0] = before + 1; return r == before;")]
    [TestCase("ref int r = ref CollectionsMarshal.GetValueRefOrNullRef(map, key); r = 5; return r == 5;")]
    public async Task AliasedOrOpaqueRefLocalsDoNotProveUnsoundClaims(string body)
    {
        var claim = await SingleAsync(
            SupportingTypes
                + "\npublic static class C { public static bool M(Box a, Box b, int[] arr, Point[] pts, Point[] otherPts, Span<int> span, Dictionary<string, int> map, string key, bool flag) { "
                + "Contract.Ensures(Contract.Result<bool>()); "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("ref string r = ref names[0]; r = \"x\";")]
    [TestCase("ref string r = ref names[0]; r ??= \"x\";")]
    [TestCase("ref int r = ref arr[0]; r = flag ? 1 : 2;")]
    [TestCase("int x = 0; ref int r = ref x; r = ref arr[0]; r = 1;")]
    [TestCase("ref Point p = ref pts[0]; p.X = 1;")]
    [TestCase("ref int r = ref box.Value; r = 1;")]
    [TestCase("ref int r = ref box.Value; ref int saved = ref r; saved++;")]
    [TestCase("ref Point p = ref box.Location; p.X = 1;")]
    [TestCase("ref int r = ref span[0]; r = 1;")]
    [TestCase("ref int r = ref CollectionsMarshal.GetValueRefOrNullRef(map, key); r = 1;")]
    [TestCase("dynamicItems[0] = \"x\";")]
    public async Task WritesThroughAliasedRefAndDynamicElementsAreNotPure(string body)
    {
        var claim = await SingleAsync(
            SupportingTypes
                + "\npublic static class C { [EnforcePure] public static void M(Box box, int[] arr, string[] names, Point[] pts, Span<int> span, Dictionary<string, int> map, string key, dynamic[] dynamicItems, bool flag) { "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("int x = 0; ref int r = ref x; r = 5;")]
    [TestCase("Point p = new Point(1, 2); ref Point r = ref p; r.X = 4;")]
    [TestCase("dynamic d = default; if (d is null) return;")]
    [TestCase("int* p = default; if (p is null) return;")]
    [TestCase("int[][,] grids = new int[2][,]; if (grids.Length > 0) return;")]
    public async Task LocalOnlyRefDynamicPointerAndMixedArrayOperationsStayPure(string body)
    {
        var claim = await SingleAsync(
            SupportingTypes
                + "\npublic static unsafe class C { [EnforcePure] public static void M() { "
                + body
                + " } }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> SingleAsync(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(
            source,
            new CSharpParseOptions(LanguageVersion.CSharp13),
            path: "Subject.cs",
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var compilation = CSharpCompilation.Create(
            "LocalSoundness",
            [tree],
            TestMetadataReferences.Platform.Add(MetadataReference.CreateFromFile(typeof(SharpProof.Attributes.Contract).Assembly.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        CompilationAssert.NoErrors(compilation);
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net9.0",
            WorkerFeatureSet.All,
            new ClaimManifestBuilder(compilation).Build(),
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
        using var project = await ShadowTestProject.CreateAsync(artifact);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), () =>
            string.Join("; ", response.Errors.Select(static error => error.Code + ": " + error.Message))
        );
        Assert.That(response.ClaimResults, Has.Length.EqualTo(1));
        return response.ClaimResults[0];
    }
}
