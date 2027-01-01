using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class EnumeratorAndIteratorSoundnessTests
{
    private const string Types =
        "#nullable enable\n"
        + "using System;\n"
        + "using System.Collections.Frozen;\n"
        + "using System.Collections.Generic;\n"
        + "using System.Runtime.InteropServices;\n"
        + "using System.Threading;\n"
        + "using System.Threading.Tasks;\n"
        + "using SharpProof.Attributes;\n";

    private const string Cursor =
        "public ref struct Cursor { readonly ReadOnlySpan<int> items; int index; static int disposed; "
        + "public Cursor(int[] values) { items = values; index = 0; } "
        + "public bool MoveNext() { if (index + 1 >= items.Length) return false; index++; return true; } "
        + "public readonly int Current => items.Length == 0 ? 0 : items[index]; public void Dispose() { disposed++; index = 0; } } ";

    [TestCase(
        "public static int M(ReadOnlySpan<int> s) { Contract.Ensures(Contract.Result<int>() == 0 || Contract.Result<int>() == 1); bool any = false; foreach (var x in s) { if (x == 0) { any = true; } } return any ? 1 : 0; }"
    )]
    [TestCase(
        "public static int M(Span<string> s) { Contract.Ensures(Contract.Result<int>() == 7); foreach (var x in s) { } return 7; }"
    )]
    [TestCase(
        "public struct Item { public int V; } public static int M(int[] a, ReadOnlySpan<Item> s) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; var read = s[0].V; return a[0]; }"
    )]
    [TestCase(
        "public struct Item { public int V; } public static int M(int[] a, Span<Item> s) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; var read = s[0].V; return a[0]; }"
    )]
    [TestCase(
        "public struct Item { public int V; public readonly int Get() => V; } public static int M(int[] a, Span<Item> s) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 1); a[0] = 1; var read = s[0].Get(); return a[0]; }"
    )]
    [TestCase(
        "public struct S { public async IAsyncEnumerable<int> Items(int n) { await Task.Yield(); yield return n; } } public static bool M(S s) { Contract.Ensures(Contract.Result<bool>()); int i = 0; _ = s.Items(i++); return i == 1; }"
    )]
    [TestCase(
        "public partial class P { public partial IAsyncEnumerable<int> Items(int n); } public partial class P { public async partial IAsyncEnumerable<int> Items(int n) { await Task.Yield(); yield return n; } } public static bool M(P p) { Contract.Requires(p != null); Contract.Ensures(Contract.Result<bool>()); int i = 0; _ = p.Items(i++); return i == 1; }"
    )]
    [TestCase(
        "public static bool M() { Contract.Ensures(Contract.Result<bool>()); int i = 0; _ = Items(); i++; return i == 1; } private static IEnumerable<int> Items([Optional] int n) { yield return n; }"
    )]
    [TestCase(
        Cursor + "public static int M(int[] values) { Contract.Ensures(Contract.Result<int>() == 0 || Contract.Result<int>() == 1); "
            + "var cursor = new Cursor(values); if (!cursor.MoveNext()) return 0; return cursor.Current == 0 ? 0 : 1; }"
    )]
    [TestCase(
        Cursor + "public static int M(int[] values) { Contract.Ensures(Contract.Result<int>() == 0 || Contract.Result<int>() == 1); "
            + "try { using var cursor = new Cursor(values); if (!cursor.MoveNext()) return 0; return cursor.Current == 0 ? 0 : 1; } catch { return 0; } }"
    )]
    public async Task ClaimsThatHoldAcrossSpanEnumeratorsAndIteratorsAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase(
        "public static int M(ReadOnlySpan<int> s) { Contract.Ensures(Contract.Result<int>() == 0); bool any = false; foreach (var x in s) { if (x == 0) { any = true; } } return any ? 1 : 0; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(ReadOnlySpan<int> s) { int sum = 0; foreach (var x in s) { sum += x; } return sum; }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var a = new int[1]; Span<int> s = a; var e = s.GetEnumerator(); if (e.MoveNext()) { e.Current = 1; } return a[0]; }"
    )]
    [TestCase(
        "[EnforcePure] public static void M(Span<int> s) { var e = s.GetEnumerator(); if (e.MoveNext()) { e.Current = 1; } }"
    )]
    [TestCase(
        "[EnforcePure] public static void M(Span<int> s) { var e = s.GetEnumerator(); if (e.MoveNext()) { ref int r = ref e.Current; e.MoveNext(); r = 1; } }"
    )]
    [TestCase(
        "public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var a = new int[2]; Span<int> s = a; var e = s.GetEnumerator(); if (e.MoveNext()) { ref int r = ref e.Current; e.MoveNext(); r = 1; } return a[0]; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(ReadOnlySpan<int> s) { var e = s.GetEnumerator(); ref readonly int r = ref e.Current; return r; }"
    )]
    [TestCase(
        "public struct Item { public int V; } public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var a = new Item[1]; Span<Item> s = a; s[0].V = 1; return a[0].V; }"
    )]
    [TestCase(
        "public struct Item { public int V; public int Bump() => ++V; } public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var a = new Item[1]; Span<Item> s = a; _ = s[0].Bump(); return a[0].V; }"
    )]
    [TestCase(
        "public struct Inner { public int X; } public struct Outer { public Inner Sub; } public static int M() { Contract.Ensures(Contract.Result<int>() == 0); var a = new Outer[1]; Span<Outer> s = a; s[0].Sub.X = 1; return a[0].Sub.X; }"
    )]
    [TestCase(
        "public struct Item { public int V; } public static int M(int[] a, Span<Item> s) { Contract.Requires(a != null && a.Length == 1); Contract.Ensures(Contract.Result<int>() == 0); a[0] = 0; var read = s[0].V; return read; }"
    )]
    [TestCase(
        "public struct Item { public int V; } [DoesNotThrow] public static int M(Span<Item> s) => s[0].V;"
    )]
    [TestCase(
        "public struct Item { public int V; } [EnforcePure] public static void M(Span<Item> s) { s[0].V = 1; }"
    )]
    [TestCase(
        "[DoesNotThrow] public static int M(FrozenDictionary<string, int> d, string k) { return d[k]; }"
    )]
    [TestCase(
        "public static class Holder { public static readonly int Seed = Environment.ProcessorCount; public static IEnumerable<int> Items() { yield return Seed; } } [DoesNotThrow] public static IEnumerable<int> M() { var x = 1; return x == 1 ? Holder.Items() : Array.Empty<int>(); }"
    )]
    [TestCase(
        "public static class Holder { public static readonly int Seed = Environment.ProcessorCount; public static IEnumerable<int> Items() { yield return Seed; } } [EnforcePure] public static IEnumerable<int> M() { var x = 1; return x == 1 ? Holder.Items() : Array.Empty<int>(); }"
    )]
    [TestCase(
        "public static int N; public struct S { public async IAsyncEnumerable<int> Items() { N++; await Task.Yield(); yield return N; } } public static bool M(S s) { Contract.Ensures(Contract.Result<bool>()); N = 0; _ = s.Items(); return N == 0; }"
    )]
    [TestCase(
        Cursor + "public static int M(int[] values) { Contract.Ensures(Contract.Result<int>() == 0); "
            + "var cursor = new Cursor(values); if (!cursor.MoveNext()) return 0; return cursor.Current == 0 ? 0 : 1; }"
    )]
    [TestCase(Cursor + "[EnforcePure] public static void M(int[] values) { using var cursor = new Cursor(values); }")]
    public async Task ClaimsDependingOnElementsOrOpaqueEffectsAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var source = Types + "public static class C { " + member + " }\n";
        var compilation = TestCompilation.Create(
            "EnumeratorAndIteratorSoundness",
            [("Subject.cs", source)],
            LanguageVersion.Preview
        );
        CompilationAssert.NoErrors(compilation);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        using var project = await ShadowTestProject.CreateAsync(
            CompilerManifestArtifactProducer.Create(
                compilation,
                "/project",
                "net10.0",
                WorkerFeatureSet.All,
                discovery,
                WorkerBudgets.DefaultMaximumExpressionDepth,
                TestContext.CurrentContext.CancellationToken
            )
        );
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
