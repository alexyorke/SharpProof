using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase("public static string M(string[] a, int i) { if (i < 0) throw new System.ArgumentOutOfRangeException(); ref string r = ref a[i]; r ??= \"x\"; return r; }")]
    [TestCase("public struct P { public int X; } public static void M(P[] pts, int i) { if (i < 0) throw new System.ArgumentException(); ref P p = ref pts[i]; p.X = 1; }")]
    [TestCase("public sealed class B { public int V; } public static int M(B b) { if (b == null) throw new System.ArgumentNullException(); ref int r = ref b.V; r++; return r; }")]
    [TestCase("public static int M(System.Span<int> s, int i) { try { ref int r = ref s[i]; r = 5; return r; } catch { return 0; } }")]
    [TestCase("public static int M(System.Collections.Generic.Dictionary<string, int> d, string k) { ref int r = ref System.Runtime.InteropServices.CollectionsMarshal.GetValueRefOrNullRef(d, k); return r; }")]
    [TestCase("public static int M(int x) { try { ref int r = ref x; r += 2; return r; } catch { return 0; } }")]
    [TestCase("public static int M(int n) { try { int[][,] g = new int[n][,]; return g is null ? 0 : g.Length; } catch { return -1; } }")]
    [TestCase("public static int M() { try { int[,][] t = default; return t is null ? 0 : 1; } catch { return -1; } }")]
    [TestCase("public static int M(int n, int m) { try { dynamic[,] g = new dynamic[n, m]; return g is null ? 0 : 1; } catch { return -1; } }")]
    [TestCase("public static async System.Threading.Tasks.Task<int[][]> M(int n) { if (n < 0) throw new System.ArgumentException(); int[][] rows = new int[n][]; await System.Threading.Tasks.Task.Yield(); return rows; }")]
    [TestCase("public static object M(object a, object b, bool f) { try { dynamic d = f ? a : b; return d is null ? b : d; } catch { return null!; } }")]
    [TestCase("public static object M(dynamic[] items, int i, object fallback) { try { dynamic d = items[i]; return d ?? fallback; } catch { return fallback; } }")]
    public void RefArrayAndDynamicLocalsLowerExactlyInCensus(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile("public static class C { " + member + " }");
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("public static unsafe int M(int* p) { try { int* local = p; if (local is null) throw new System.ArgumentNullException(); return 1; } catch { return 0; } }")]
    [TestCase("public static unsafe int* M(int*[] values, int i) { if (i < 0) throw new System.ArgumentOutOfRangeException(); ref int* p = ref values[i]; return p; }")]
    [TestCase("public static unsafe bool M(delegate*<int> fn) { delegate*<int> local = fn; return local is not null; }")]
    public void PointerLocalsLowerExactlyInCensus(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "pointer-locals",
            [CSharpSyntaxTree.ParseText("public static class C { " + member + " }", new CSharpParseOptions(LanguageVersion.CSharp13), cancellationToken: token)],
            TrustedPlatformAssemblyPaths.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        var declaration = compilation.SyntaxTrees[0].GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, declaration, token);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }
}
