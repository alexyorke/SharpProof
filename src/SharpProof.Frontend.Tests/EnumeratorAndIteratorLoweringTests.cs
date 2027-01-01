using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Compiler.Semantics;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class EnumeratorAndIteratorLoweringTests
{
    private const string CommonUsings =
        "using System; using System.Collections; using System.Collections.Frozen; using System.Collections.Generic; "
        + "using System.Collections.Immutable; using System.Runtime.InteropServices; using System.Threading; using System.Threading.Tasks;\n";

    private static FrontendProgramLoweringResult Lower(string source, string methodName = "M", MetadataReference[]? extraReferences = null)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var references = extraReferences == null ? TestMetadataReferences.Platform : [.. TestMetadataReferences.Platform, .. extraReferences];
        var compilation = CSharpCompilation.Create(
            "EnumeratorAndIteratorLowering",
            [CSharpSyntaxTree.ParseText(CommonUsings + source, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: token)],
            references,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        var tree = compilation.SyntaxTrees.Single();
        var model = CompilationModelProvider.GetSemanticModel(compilation, tree);
        var declaration = tree.GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Last(m => m.Identifier.ValueText == methodName);
        var method = model.GetDeclaredSymbol(declaration, token)!;
        var context = new TotalLoweringContext(new IrFactory(singleThreaded: true), method)
        {
            AdmitsAsync = true,
            AdmitsOutParameters = true,
            AdmitsReferenceParameters = true,
            AdmitsUnknownInitializerCalls = true,
        };
        context.ModelReceiver();
        context.ModelExtensionReceiver();
        var binding = new TotalContractBinder(compilation, context.Factory).BindTotal(context, cancellationToken: token);
        Assert.That(binding.IsSuccess, Is.True, binding.Failure.ToString());
        var graph = SourceBodyGraphs.CreateGraph(declaration, method, model, token, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        return TotalBodyLowering.Lower(compilation, graph!, context, token, opaqueCalls: true, stopAtFirstAbstention: false);
    }

    private static MetadataReference CompileMetadataReference(string assemblyName, string source)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create(
            assemblyName,
            [CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: token)],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        using var stream = new MemoryStream();
        var emit = compilation.Emit(stream, cancellationToken: token);
        Assert.That(emit.Success, Is.True, string.Join("\n", emit.Diagnostics));
        return MetadataReference.CreateFromImage(stream.ToArray());
    }

    [TestCase("public static class C { public static int M(Span<int> s) { int sum = 0; foreach (var x in s) sum += x; return sum; } }")]
    [TestCase("public static class C { public static int M(ReadOnlySpan<char> s) { int sum = 0; foreach (var c in s) sum += c; return sum; } }")]
    [TestCase("public static class C { public static int M(ReadOnlySpan<byte> s) { int sum = 0; foreach (int b in s) sum += b; return sum; } }")]
    [TestCase("public static class C { public static int M(Span<string> s) { int n = 0; foreach (var x in s) if (x != null) n++; return n; } }")]
    [TestCase("public static class C { public static int M(Span<int?> s) { int sum = 0; foreach (var x in s) sum += x ?? 0; return sum; } }")]
    [TestCase("public struct Item { public int V; } public static class C { public static int M(ReadOnlySpan<Item> s) { int sum = 0; foreach (var x in s) sum += x.V; return sum; } }")]
    [TestCase("public struct Item { public int V; } public static class C { public static int M(Span<Item> s) { int sum = 0; foreach (var x in s) sum += x.V; return sum; } }")]
    [TestCase("public readonly struct Item { public int V { get; } } public static class C { public static int M(ReadOnlySpan<Item> s) { int sum = 0; foreach (var x in s) sum += x.V; return sum; } }")]
    [TestCase("public static class C { public static int M<T>(ReadOnlySpan<T> s) { int n = 0; foreach (var x in s) n++; return n; } }")]
    [TestCase("public static class C { public static int M(ReadOnlySpan<(int a, int b)> s) { int sum = 0; foreach (var (a, b) in s) sum += a + b; return sum; } }")]
    [TestCase("public static class C { public static int M(ReadOnlySpan<char> a, ReadOnlySpan<char> b) { int n = 0; foreach (var x in a) foreach (var y in b) if (x == y) n++; return n; } }")]
    [TestCase("public static class C { public static int M(string text) { int n = 0; foreach (var c in text.AsSpan()) if (c == 'a') n++; return n; } }")]
    [TestCase("public static class C { public static int M() { Span<byte> s = stackalloc byte[8]; int sum = 0; foreach (var b in s) sum += b; return sum; } }")]
    [TestCase("public static class C { public static int M(Span<int> s) { var e = s.GetEnumerator(); int sum = 0; while (e.MoveNext()) sum += e.Current; return sum; } }")]
    [TestCase("public static class C { public static void M(Span<int> s) { var e = s.GetEnumerator(); while (e.MoveNext()) e.Current = 1; } }")]
    [TestCase("public static class C { public static void M(Span<int> s) { var e = s.GetEnumerator(); while (e.MoveNext()) e.Current++; } }")]
    [TestCase("public static class C { public static void M(Span<int> s) { var e = s.GetEnumerator(); while (e.MoveNext()) e.Current += 2; } }")]
    [TestCase("public static class C { public static int M(ReadOnlySpan<int> s, bool flag) { var e = s.GetEnumerator(); return e.MoveNext() ? (flag ? e.Current : 0) : -1; } }")]
    [TestCase("public struct Item { public int V; } public static class C { public static int M(ReadOnlySpan<Item> s) => s[0].V; }")]
    [TestCase("public static class C { public static string M(ReadOnlySpan<DateTime> s) => s[0].ToString(); }")]
    [TestCase("public static class C { public static int M(FrozenDictionary<string, int> d, string k) => d[k]; }")]
    public void SpanEnumeratorsAndReadOnlyRefPropertiesLower(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var result = Lower(source);

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
    }

    [TestCase("public static class C { public static int M(Span<DateTime> s) { var e = s.GetEnumerator(); return e.MoveNext() ? e.Current.Year : 0; } }")]
    [TestCase("public static class C { public static long M(Span<TimeSpan> s) { var e = s.GetEnumerator(); return e.Current.Ticks; } }")]
    [TestCase("public static class C { public static int M(Span<KeyValuePair<int, string>> s) { var e = s.GetEnumerator(); return e.Current.Key; } }")]
    [TestCase("public static class C { public static bool M(Span<int?> s) { var e = s.GetEnumerator(); return e.Current.HasValue; } }")]
    [TestCase("public static class C { public static int M(Span<(int count, long total)> s) { var e = s.GetEnumerator(); return e.Current.count; } }")]
    [TestCase("public struct Item { public int Value; } public static class C { public static int M(Span<Item> s) { var e = s.GetEnumerator(); return e.Current.Value; } }")]
    [TestCase("public struct Item { public int Value; public readonly int Get() => Value; } public static class C { public static int M(Span<Item> s) { var e = s.GetEnumerator(); return e.Current.Get(); } }")]
    [TestCase("public static class C { public static string M(Span<DateTime> s) { var e = s.GetEnumerator(); return e.MoveNext() ? e.Current.ToString() : \"\"; } }")]
    public void CurrentCanSupplyAValueWithoutRetainingTheElementReference(string source)
    {
        var result = Lower(source);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var getter = CurrentCalls(result).Single();
        Assert.That(IrOpaqueCallSite.Effects(result.Program.Factory, getter.Operation),
            Is.EqualTo(IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.Throws));
    }

    [Test]
    public void ExternalMetadataByRefEnumeratorAndStaticRefReadOnlyPropertyLower()
    {
        var metadata = CompileMetadataReference(
            "ExternalRefProperties",
            """
            public readonly struct Unit
            {
                private static readonly Unit s_value = default;
                public static ref readonly Unit Value => ref s_value;
            }
            public struct CustomFastEnumerator
            {
                private readonly int[] _items;
                public ref int Current => ref _items[0];
                public bool MoveNext() => false;
            }
            public struct CustomFastEnumerable
            {
                public CustomFastEnumerator GetEnumerator() => default;
            }
            """
        );

        var unitResult = Lower("public static class C { public static Unit M() => Unit.Value; }", extraReferences: [metadata]);
        var enumResult = Lower(
            "public static class C { public static int M(CustomFastEnumerable items) { int sum = 0; foreach (var x in items) sum += x; return sum; } }",
            extraReferences: [metadata]
        );

        Assert.That(unitResult.IsExact, Is.True, unitResult.Classification.Abstention.ToString());
        Assert.That(enumResult.IsExact, Is.True, enumResult.Classification.Abstention.ToString());
    }

    [TestCase("public static class C { public static void M(Span<int> s) { foreach (ref var x in s) x++; } }")]
    [TestCase("public static class C { public static int M(ReadOnlySpan<int> s) { int sum = 0; foreach (ref readonly var x in s) sum += x; return sum; } }")]
    [TestCase("public static class C { public static void M(Span<int> s) { var e = s.GetEnumerator(); if (e.MoveNext()) { ref var r = ref e.Current; r = 1; } } }")]
    [TestCase("public static class C { public static int M(Span<int> s) { var e = s.GetEnumerator(); if (!e.MoveNext()) return 0; ref int r = ref e.Current; e.MoveNext(); r += 1; return r; } }")]
    [TestCase("public static class C { public static int M(ReadOnlySpan<int> s) { var e = s.GetEnumerator(); if (!e.MoveNext()) return 0; ref readonly int r = ref e.Current; e.MoveNext(); return r; } }")]
    [TestCase("public static class C { public static void M(Span<int> s) { var e = s.GetEnumerator(); while (e.MoveNext()) { ref int r = ref e.Current; r++; } } }")]
    [TestCase("public static class C { public static int M(Span<int> s, bool flag) { var e = s.GetEnumerator(); ref int r = ref e.Current; e.MoveNext(); r = flag ? 1 : 2; return r; } }")]
    [TestCase("public static class C { public static int M(Span<int> s) { var e = s.GetEnumerator(); ref int r = ref e.Current; e.MoveNext(); r = ref e.Current; return r; } }")]
    [TestCase("public static class C { public static int M(Span<int> a, Span<int> b) { var e = a.GetEnumerator(); ref int r = ref e.Current; e = b.GetEnumerator(); r = 1; return r; } }")]
    [TestCase("public struct Point { public int X; } public static class C { public static int M(Span<Point> s) { var e = s.GetEnumerator(); ref Point p = ref e.Current; e.MoveNext(); p.X = 1; return p.X; } }")]
    [TestCase("public static class C { public static int M(ReadOnlySpan<int> s) { var e = s.GetEnumerator(); try { ref readonly int r = ref e.Current; e.MoveNext(); return r; } catch { return 0; } } }")]
    [TestCase("public static class C { public static int M(Span<int[][]> s) { var e = s.GetEnumerator(); ref int[][] r = ref e.Current; e.MoveNext(); return r.Length; } }")]
    [TestCase("public static class C { public static int M(ReadOnlySpan<int[][]> s) { var e = s.GetEnumerator(); ref readonly int[][] r = ref e.Current; e.MoveNext(); return r.Length; } }")]
    [TestCase("public static class C { public static object M(Span<dynamic> s) { var e = s.GetEnumerator(); ref dynamic r = ref e.Current; e.MoveNext(); return r; } }")]
    [TestCase("public static class C { public static T M<T>(Span<T> s) { var e = s.GetEnumerator(); ref T r = ref e.Current; e.MoveNext(); return r; } }")]
    public void ByRefEnumeratorRefLocalsLowerExactly(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var result = Lower(source);

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
    }

    [TestCase("Span<int>", "ref int", "r++;", true)]
    [TestCase("ReadOnlySpan<int>", "ref readonly int", "", false)]
    public void RetainingCurrentChecksTheAddressOnlyAtBinding(string span, string modifier, string update, bool writable)
    {
        ArgumentNullException.ThrowIfNull(span);
        ArgumentNullException.ThrowIfNull(modifier);
        ArgumentNullException.ThrowIfNull(update);
        var lowering = Lower($"public static class C {{ public static int M({span} s) {{ var e = s.GetEnumerator(); " +
            $"if (!e.MoveNext()) return 0; {modifier} r = ref e.Current; e.MoveNext(); {update} return r; }} }}");
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var factory = lowering.Program.Factory;
        var calls = CurrentCalls(lowering);
        var effects = calls.Select(call => IrOpaqueCallSite.Effects(factory, call.Operation)).ToArray();
        var acquisition = IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.Throws;
        var expected = writable
            ? new[] { acquisition, IrOpaqueCallEffects.Reads, IrOpaqueCallEffects.Writes, IrOpaqueCallEffects.Reads }
            : new[] { acquisition, IrOpaqueCallEffects.Reads };
        Assert.That(effects, Is.EqualTo(expected));
        Assert.That(calls[0].Arguments[0], Is.TypeOf<IrVariableTerm>());
        var enumerator = lowering.Variables.Single(binding => binding.Symbol.Name == "e");
        Assert.That(((IrVariableTerm)calls[0].Arguments[0]).Variable, Is.Not.EqualTo(enumerator.Variable));
        Assert.That(calls.All(call => call.Arguments[0] == calls[0].Arguments[0]), Is.True);
    }

    [Test]
    public void RebindingCurrentCapturesTheNewPosition()
    {
        var lowering = Lower(
            "public static class C { public static int M(Span<int> s) { var e = s.GetEnumerator(); " +
            "ref int r = ref e.Current; e.MoveNext(); r = ref e.Current; return r; } }"
        );
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var calls = CurrentCalls(lowering);
        Assert.That(calls, Has.Length.EqualTo(3));
        Assert.That(calls[1].Arguments[0], Is.Not.EqualTo(calls[0].Arguments[0]));
        Assert.That(calls[2].Arguments[0], Is.SameAs(calls[1].Arguments[0]));
    }

    private static IrCallInstruction[] CurrentCalls(FrontendProgramLoweringResult lowering)
    {
        ArgumentNullException.ThrowIfNull(lowering);
        var factory = lowering.Program.Factory;
        return lowering.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .Where(call => factory.GetString(factory.GetMemberInfo(call.Member).Name).Contains("Current", StringComparison.Ordinal))
            .OrderBy(static call => call.Id.Value).ToArray();
    }

    [TestCase("public static class C { static void Touch(ref int x) { x = 1; } public static void M(Span<int> s) { var e = s.GetEnumerator(); if (e.MoveNext()) Touch(ref e.Current); } }")]
    [TestCase("public static class C { static void Read(in int x) { } public static void M(ReadOnlySpan<int> s) { var e = s.GetEnumerator(); if (e.MoveNext()) Read(in e.Current); } }")]
    [TestCase("public struct Item { public int Value; public int Get() => ++Value; } public static class C { public static int M(Span<Item> s) { var e = s.GetEnumerator(); return e.Current.Get(); } }")]
    [TestCase("public struct Item { public int Value; public int Count { get { return ++Value; } } } public static class C { public static int M(Span<Item> s) { var e = s.GetEnumerator(); return e.Current.Count; } }")]
    [TestCase("public struct Item { public int Value; } public static class C { public static void M(Span<Item> s) { var e = s.GetEnumerator(); e.Current.Value++; } }")]
    [TestCase("public struct Item { public int Value; } public static class C { static void Set(ref int x) { x = 1; } public static void M(Span<Item> s) { var e = s.GetEnumerator(); Set(ref e.Current.Value); } }")]
    [TestCase("public struct Item { public int Value; } public static class C { public static void M(Span<Item> s, bool flag) { var e = s.GetEnumerator(); e.Current.Value = flag ? 3 : 4; } }")]
    public void ByRefEnumeratorUsesThatExposeReferencesStayUnsupported(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var result = Lower(source);

        Assert.That(result.IsExact, Is.False);
    }

    [TestCase("public class C { public static readonly int Seed = Environment.ProcessorCount; public static IEnumerable<int> Items() { yield return Seed; } } public class D { public static IEnumerable<int> M() { Console.WriteLine(); return C.Items(); } }")]
    [TestCase("public class C { public static readonly int Seed = Environment.ProcessorCount; public async IAsyncEnumerable<int> Items() { await Task.Yield(); yield return Seed; } } public class D { public IAsyncEnumerable<int> M(C c) { Console.WriteLine(); return c.Items(); } }")]
    [TestCase("public class C { public static readonly int Seed = Environment.ProcessorCount; public static IEnumerable<T> Items<T>(T x) { yield return x; if (Seed > 0) yield break; } } public class D { public static IEnumerable<int> M() { Console.WriteLine(); return C.Items(1); } }")]
    [TestCase("public class C { public static readonly int Seed = Environment.ProcessorCount; public static IEnumerable<int> Helper() => Items(); static IEnumerable<int> Items() { yield return Seed; } } public class D { public static IEnumerable<int> M() { Console.WriteLine(); return C.Helper(); } }")]
    [TestCase("public struct S { public async IAsyncEnumerable<int> Items() { await Task.Yield(); yield return 1; } public IAsyncEnumerable<int> M() => Items(); }")]
    [TestCase("public struct S { public static async IAsyncEnumerator<int> Items() { await Task.Yield(); yield return 1; } public static IAsyncEnumerator<int> M() => Items(); }")]
    [TestCase("public partial class C { public partial IAsyncEnumerable<int> Items(); public IAsyncEnumerable<int> M() => Items(); } public partial class C { public async partial IAsyncEnumerable<int> Items() { await Task.Yield(); yield return 1; } }")]
    [TestCase("public class C { IEnumerable<int> Items([Optional] int x) { yield return x; } public IEnumerable<int> M() => Items(); }")]
    [TestCase("public class C { IEnumerable<int> Items([Optional] CancellationToken ct) { yield return 1; } public IEnumerable<int> M() => Items(); }")]
    [TestCase("public static class C { public static IAsyncEnumerable<T> M<T>(this IEnumerable<T> source) { ArgumentNullException.ThrowIfNull(source); return Items(source); static async IAsyncEnumerable<T> Items(IEnumerable<T> xs) { foreach (var x in xs) yield return x; } } }")]
    [TestCase("public static class C { public static IAsyncEnumerable<int> M(int n) { return Items(n); static async IAsyncEnumerable<int> Items(int x) { await Task.Yield(); yield return x; } } }")]
    [TestCase("public static class C { public static IAsyncEnumerator<int> M(int n) { return Items(n); static async IAsyncEnumerator<int> Items(int x) { await Task.Yield(); yield return x; } } }")]
    [TestCase("public static class C { public static IAsyncEnumerable<T> M<T>(IEnumerable<T> xs) { return Items(xs, default); static async IAsyncEnumerable<T> Items(IEnumerable<T> source, [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken token) { await Task.Yield(); foreach (var x in source) yield return x; } } }")]
    [TestCase("public class C { public static IEnumerable<int> M(int[] xs) { return Items(0); IEnumerable<int> Items(int i) { if (i == xs.Length) yield break; foreach (var x in System.Linq.Enumerable.Where(xs, y => y > i)) yield return x; foreach (var x in Items(i + 1)) yield return x; } } }")]
    [TestCase("public class C { public static IEnumerable<int> M(int[] xs) { return Items(); IEnumerable<int> Items() { int Read() => xs.Length; yield return Read(); } } }")]
    public void IteratorCallsLowerAcrossBeforeFieldInitStructPartialAndOptionalForms(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var result = Lower(source);

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
    }

    [Test]
    public void BeforeFieldInitStaticIteratorTracksUncheckedInitialization()
    {
        var result = Lower(
            "public class C { public static readonly int Seed = Environment.ProcessorCount; public static IEnumerable<int> Items() { yield return Seed; } } "
            + "public class D { public static IEnumerable<int> M() { Console.WriteLine(); return C.Items(); } }"
        );

        Assert.That(result.IsExact, Is.True);
        Assert.That(result.HasUncheckedStaticInitializer, Is.True);
        Assert.That(result.SourceInitializationEffectsComplete, Is.False);
    }

    [TestCase("int Read() { xs = null; return 1; } yield return Read();")]
    [TestCase("Func<int> read = () => { xs = null; return 1; }; yield return read();")]
    [TestCase("int Read() { xs = null; return 1; } await Task.Yield(); yield return Read();", true)]
    [TestCase("Func<int> read = () => { xs = null; return 1; }; await Task.Yield(); yield return read();", true)]
    public void LocalIteratorMayDeferAWriteToAnEnclosingCell(string body, bool asynchronous = false)
    {
        ArgumentNullException.ThrowIfNull(body);

        var type = asynchronous ? "IAsyncEnumerable<int>" : "IEnumerable<int>";
        var result = Lower(
            "public class C { public static " + type + " M(int[] xs) { return Items(); "
            + (asynchronous ? "async " : "") + type + " Items() { " + body + " } } }"
        );

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
    }

    [Test]
    public void IteratorWithPreconditionStaysUnsupported()
    {
        var result = Lower(
            "public class C { IEnumerable<int> Items([Optional] int x) { SharpProof.Attributes.Contract.Requires(x >= 0); yield return x; } public IEnumerable<int> M() => Items(); }"
        );

        Assert.That(result.IsExact, Is.False);
    }
}
