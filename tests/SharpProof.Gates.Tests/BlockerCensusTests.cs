using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Frontend;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed partial class BlockerCensusTests
{
    private static readonly string[] ExactRow = ["(lowers exactly)"];
    private static readonly string[] UnsupportedTreeRow = ["UnsupportedCallable: expression tree"];
    private static readonly string[] StaticFieldRow =
    [
        "UnsupportedOperationKind: field source class static [type initializer: static member initializers]",
    ];
    private static readonly string[] StaticPropertyRow =
    [
        "UnsupportedOperationKind: property source class static [type initializer: static member initializers]",
    ];
    private static readonly string[] EntryKinds =
    [
        "accessor",
        "constructor",
        "conversion",
        "expression indexer",
        "expression property",
        "lambda",
        "local function",
        "operator",
    ];
    private static readonly string[] NonMethodRows =
    [
        "constructor = (lowers exactly)",
        "accessor = (lowers exactly)",
        "accessor = (lowers exactly)",
        "accessor = (lowers exactly)",
        "expression property = (lowers exactly)",
        "expression indexer = (lowers exactly)",
        "lambda = (lowers exactly)",
        "anonymous method = (lowers exactly)",
        "lambda = (lowers exactly)",
        "lambda = (lowers exactly)",
        "anonymous method = (lowers exactly)",
        "lambda = (lowers exactly)",
        "lambda = (lowers exactly)",
        "lambda = (lowers exactly)",
        "lambda = (lowers exactly)",
        "lambda = (lowers exactly)",
        "anonymous method = (lowers exactly)",
        "lambda = (lowers exactly)",
        "lambda = (lowers exactly)",
        "lambda = (lowers exactly)",
        "lambda = (lowers exactly)",
        "accessor = ContractBinding: UnsupportedTarget: declaration has no body",
        "constructor = (lowers exactly)",
        "constructor = (lowers exactly)",
        "constructor = (lowers exactly)",
        "constructor = (lowers exactly)",
        "constructor = (lowers exactly)",
        "constructor = (lowers exactly)",
        "constructor = (lowers exactly)",
        "constructor = (lowers exactly)",
        "constructor = (lowers exactly)",
        "constructor = (lowers exactly)",
    ];

    private static readonly Lazy<Task<OpenSourceCorpusDocument>> CachedCatalog = new(static () =>
        OpenSourceCorpusCatalog.LoadAsync(RepositoryLayout.FindRoot(), CancellationToken.None)
    );

    [Test]
    public async Task NodaTimeCachedEmptyParseResultHasImmutableStorage()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var document = await CachedCatalog.Value;
        var source = document with { Methods = [.. document.Methods.Where(static method => method.SourceId == "nodatime").Take(1)] };
        var compilation = OpenSourceCorpusRunner.PrepareExceptionProbe(source, token, purity: true);
        var type = compilation.GetTypeByMetadataName("NodaTime.Text.ParseResult`1")!;
        var property = type.GetMembers("ValueStringEmpty").OfType<IPropertySymbol>().Single();
        var field = CSharpOperationSemantics.StaticGetOnlyAutoPropertyField(property);

        Assert.That(field, Is.Not.Null);
        Assert.That(TypeInitialization.Classify(compilation, type, token), Is.EqualTo(InitializationEffect.FreshValues));
        Assert.That(TypeInitialization.HoldsImmutableValue(compilation, field!, token), Is.True);
    }

    [Test]
    public async Task EveryMethodHasAtLeastOneRowAndExactBodiesStandAlone()
    {
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        var document = await CachedCatalog.Value;
        var source = document with { Methods = [.. document.Methods.Where(static method => method.SourceId == "nodatime").Take(40)] };
        var compilation = OpenSourceCorpusRunner.PrepareExceptionProbe(source, cancellationToken, purity: true);
        var unsupportedTree = CSharpSyntaxTree.ParseText(
            "internal static class BlockerCensusUnsupportedProbe { public static int M(int x) => __refvalue(__makeref(x), int); }",
            (CSharpParseOptions)compilation.SyntaxTrees[0].Options,
            path: "BlockerCensusUnsupportedProbe.cs",
            cancellationToken: cancellationToken
        );
        compilation = compilation.AddSyntaxTrees(unsupportedTree);
        var declarations = compilation
            .SyntaxTrees.SelectMany(tree => tree.GetRoot(cancellationToken).DescendantNodes().OfType<MethodDeclarationSyntax>())
            .Where(declaration => OpenSourceCorpusRunner.CorpusMethodId(declaration) != null || declaration.SyntaxTree == unsupportedTree)
            .ToArray();

        var rows = declarations.Select(declaration => BlockerCensus.Blockers(compilation, declaration, cancellationToken)).ToArray();

        Assert.That(declarations, Has.Length.EqualTo(41));
        Assert.That(rows, Has.All.Not.Empty);
        Assert.That(rows.Where(static row => row.Contains("(lowers exactly)")), Has.All.Length.EqualTo(1));
        Assert.That(rows.Any(static row => row.Contains("(lowers exactly)")), Is.True);
        Assert.That(rows.Any(static row => !row.Contains("(lowers exactly)")), Is.True);
    }

    [Test]
    public async Task EffectSitesAreReportedOnlyForBodiesThatLowerExactly()
    {
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        var document = await CachedCatalog.Value;
        var source = document with { Methods = [.. document.Methods.Where(static method => method.SourceId == "humanizer").Take(60)] };
        var compilation = OpenSourceCorpusRunner.PrepareExceptionProbe(source, cancellationToken, purity: true);
        var exact = compilation
            .SyntaxTrees.SelectMany(tree => tree.GetRoot(cancellationToken).DescendantNodes().OfType<MethodDeclarationSyntax>())
            .Where(static declaration => OpenSourceCorpusRunner.CorpusMethodId(declaration) != null)
            .Where(declaration => BlockerCensus.Blockers(compilation, declaration, cancellationToken).Contains("(lowers exactly)"))
            .ToArray();

        var rows = exact.Select(declaration => BlockerCensus.EffectSites(compilation, declaration, cancellationToken)).ToArray();

        Assert.That(exact, Is.Not.Empty);
        Assert.That(rows, Has.All.Not.Empty);
        Assert.That(rows.Where(static row => row.Contains("(no purity-relevant effect site)")), Has.All.Length.EqualTo(1));
        Assert.That(rows.SelectMany(static row => row), Has.None.EqualTo("(does not lower exactly)"));
    }

    [TestCase(
        "static void Read(System.ReadOnlySpan<byte> s, out int n) { n = s[0]; } public static int M(System.ReadOnlySpan<byte> s) { Read(s.Slice(1), out int n); return n; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "static async void Fire() { await System.Threading.Tasks.Task.Yield(); } public static void M() { Fire(); }",
        "(lowers exactly)"
    )]
    [TestCase("public static async void M() { await System.Threading.Tasks.Task.Yield(); }", "(lowers exactly)")]
    [TestCase(
        "[System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(object))] public static async void M() { await System.Threading.Tasks.Task.Yield(); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "[System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(object))] static async void Fire() { await System.Threading.Tasks.Task.Yield(); } public static void M() { Fire(); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "static async System.Collections.Generic.IAsyncEnumerable<int> Values(int n) { yield return n; } public static object M() => Values(1);",
        "(lowers exactly)"
    )]
    [TestCase(
        "static async System.Collections.Generic.IAsyncEnumerator<T> Values<T>(T n) { yield return n; } public static System.Collections.Generic.IAsyncEnumerator<int> M() => Values(1);",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static async System.Threading.Tasks.Task<int> M(System.Threading.Tasks.Task<int> t) { return await t.ConfigureAwait(false) + 1; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public interface ISerializer { System.Collections.Generic.Dictionary<string, dynamic> Dictify(dynamic data, object writer); } " +
        "public static dynamic M(ISerializer serializer, dynamic data, object writer) => serializer.Dictify(data, writer);",
        "(lowers exactly)"
    )]
    [TestCase(
        "public interface IReader { object Read(object value); } " +
        "[SharpProof.Attributes.ContractFor(typeof(IReader))] public static class ReaderContracts { public static object Read(IReader receiver, object value) { SharpProof.Attributes.Contract.Requires(value != null); return value; } } " +
        "public static object M(IReader reader, dynamic value) => reader.Read(value);",
        "UnsupportedOperationKind: DynamicInvocation of dynamic"
    )]
    [TestCase(
        "public sealed class Handler { private async System.Threading.Tasks.Task When(string item) { } public async System.Threading.Tasks.Task M(object item) { await When((dynamic)item); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public interface ICmd<T> { } public static class Commands { public static async System.Threading.Tasks.Task Execute(object item) { } public static async System.Threading.Tasks.Task<T> Execute<T>(ICmd<T> item) => default!; } public async System.Threading.Tasks.Task M(string text, System.Type type) { dynamic command = System.Text.Json.JsonSerializer.Deserialize(text, type); await Commands.Execute(command); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Client { private static readonly System.DateTimeOffset Epoch = new(2015, 1, 1, 0, 0, 0, System.TimeSpan.Zero); public async System.Threading.Tasks.Task ConnectAsync() { } } public static async System.Threading.Tasks.Task M(Client client) { await client.ConnectAsync(); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "[System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))] public static async System.Threading.Tasks.ValueTask M() { await System.Threading.Tasks.Task.Yield(); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "[System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))] static async System.Threading.Tasks.ValueTask Core() { } public static async System.Threading.Tasks.Task M() { await Core(); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static async System.Threading.Tasks.Task<dynamic> M() { await System.Threading.Tasks.Task.Yield(); return null!; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static async System.Threading.Tasks.Task<int[][]> M() { await System.Threading.Tasks.Task.Yield(); return null!; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static async System.Threading.Tasks.Task<int[][][]> M() { await System.Threading.Tasks.Task.Yield(); return null!; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static async System.Threading.Tasks.Task<int[,][]> M() { await System.Threading.Tasks.Task.Yield(); return null!; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static async System.Threading.Tasks.Task<dynamic[]> M() { await System.Threading.Tasks.Task.Yield(); return null!; }",
        "(lowers exactly)"
    )]
    [TestCase("public static void M(int n) { System.Span<byte> s = stackalloc byte[n]; s[0] = 1; }", "(lowers exactly)")]
    [TestCase(
        "public static void M(System.Span<byte> field, byte[] bytes) { System.MemoryExtensions.CopyTo(bytes, field); field[^1] = checked((byte)bytes.Length); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Writer { public System.Span<byte> Written => new byte[4]; } public static void M(Writer flags) { flags.Written[^1] |= 8; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static void M(byte[] data, int offset, int i, int index) { data[offset + (i / 2)] |= (i % 2) == 0 ? (byte)(index << 4) : (byte)index; }",
        "(lowers exactly)"
    )]
    [TestCase("public static void M(ref System.DateTime d) { }", "(lowers exactly)")]
    [TestCase("public static void M(out int value, ref System.DateTime d) { value = 0; }", "(lowers exactly)")]
    [TestCase("public static void M(in System.DateTime d) { }", "(lowers exactly)")]
    [TestCase("public static void M(ref System.DateTime d, in int? n) { }", "(lowers exactly)")]
    [TestCase("public static void M(bool flag, out int? n) { n = flag ? 1 : null; }", "(lowers exactly)")]
    [TestCase("public static int M(ref int? n) { n ??= 1; return n.GetValueOrDefault(); }", "(lowers exactly)")]
    [TestCase("public struct Cell { public int N; } public static void M(in Cell? value) { }", "(lowers exactly)")]
    [TestCase("public struct Cell { public int N; } public static int M(in Cell? value) => value.GetValueOrDefault().N;", "(lowers exactly)")]
    [TestCase("public struct Cell { public int N; } public static void M(ref Cell? value) => value = null;", "(lowers exactly)")]
    [TestCase(
        "public readonly struct Area { public readonly int Row; } public static bool M(out Area? result) { result = null; return false; }",
        "(lowers exactly)"
    )]
    [TestCase("public static int? M() => new int?();", "(lowers exactly)")]
    [TestCase("public static int? M(int n) => new System.Nullable<int>(n);", "(lowers exactly)")]
    [TestCase("public static System.Guid? M(System.Guid value) => new System.Guid?(value);", "(lowers exactly)")]
    [TestCase("public struct Cell { public int Number; } public static void M(ref Cell c, Cell v) { c = v; }", "(lowers exactly)")]
    [TestCase("public struct Cell { public int Number; } public static void M(out Cell c) { c = default; }", "(lowers exactly)")]
    [TestCase("public struct Cell { public int Number; } public static void M(in Cell c) { }", "(lowers exactly)")]
    [TestCase("public struct Cell { public int Number; } public static int M(in Cell c) => c!.Number;", "(lowers exactly)")]
    [TestCase("public struct Cell { public int Number; } public static int M(ref readonly Cell c) => c.Number;", "(lowers exactly)")]
    [TestCase("public static System.DateTime M(ref readonly System.DateTime d) => d;", "(lowers exactly)")]
    [TestCase(
        "public readonly struct Stats { public double Load { get; } public double Pressure { get; } } " +
            "public static bool M(ref readonly Stats s, double limit) => s.Load > limit || s.Pressure > limit;",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct Cell { public int N; } static int Read(ref readonly Cell cell) => cell.N; " +
            "public static int M(in Cell cell) => Read(in cell);",
        "(lowers exactly)"
    )]
    [TestCase("public static int M(int x) { var text = $\"{x:X}\"; return text.Length; }", "(lowers exactly)")]
    [TestCase("public static int M(char c) { var text = $\"{c,3}\"; return text.Length; }", "(lowers exactly)")]
    [TestCase("public static int M(object o) { var text = $\"{(dynamic)o}\"; return text.Length; }", "(lowers exactly)")]
    [TestCase(
        "static int Id(object o, int x) { return x; } public static int M(int x) { return Id(__refvalue(__makeref(x), int), x) + 1; }",
        "InvalidOperation: None of System_Int32"
    )]
    [TestCase("public static int M(int x) { try { return x; } catch (System.Exception e) { return 0; } }", "(lowers exactly)")]
    [TestCase("public static int M(int x) { try { return x; } catch (System.Exception) { return 0; } }", "(lowers exactly)")]
    [TestCase("public static extern int M(int x);", "ContractBinding: UnsupportedTarget: declaration has no body")]
    [TestCase("public static System.Guid M() { return default; }", "(lowers exactly)")]
    [TestCase("public static System.DateTime M() => default;", "(lowers exactly)")]
    [TestCase("public static bool M(System.Guid g) => g == default;", "(lowers exactly)")]
    [TestCase("public static void M(ref System.Guid g) { g = default; }", "(lowers exactly)")]
    [TestCase("public static System.Threading.Tasks.Task M() => System.Threading.Tasks.Task.Delay(1, default);", "(lowers exactly)")]
    [TestCase("public static T M<T>() => default!;", "(lowers exactly)")]
    [TestCase("public static double? M(double? x) { x += 1.0; return x; }", "(lowers exactly)")]
    [TestCase("public static double? M(double? x, double y) { x *= y; x -= y; return x; }", "(lowers exactly)")]
    [TestCase("public static float? M(float? x, float? y) { float? result = x; result %= y; return result; }", "(lowers exactly)")]
    [TestCase("public static decimal? M(decimal? x) { x += 1m; return x; }", "(lowers exactly)")]
    [TestCase("public static decimal? M(decimal? x, decimal? y) { decimal? result = x; result /= y; return result; }", "(lowers exactly)")]
    [TestCase("public static nint M(nint? value) => value.Value;", "(lowers exactly)")]
    [TestCase("public static nuint M(nuint? value) => value.Value;", "(lowers exactly)")]
    [TestCase("public static T? M<T>(object value) where T : struct => (T?)value;", "(lowers exactly)")]
    [TestCase("public static T? M<T>(object value) where T : struct => value as T?;", "(lowers exactly)")]
    [TestCase("public static uint? M<T>(T input) => input as uint?;", "(lowers exactly)")]
    [TestCase(
        "public static void Take<T>(int x, T value = default!) { } public static void M() { Take<System.Guid>(1); }",
        "(lowers exactly)"
    )]
    [TestCase("public static void Take(int x, System.Guid g = default) { } public static void M() { Take(1); }", "(lowers exactly)")]
    [TestCase("public sealed class H { public int? N; } public static void M(H h) { h.N = 5; }", "(lowers exactly)")]
    [TestCase("public sealed class H { public System.Guid G; } public static void M(H h, System.Guid g) { h.G = g; }", "(lowers exactly)")]
    [TestCase(
        "public sealed class H { public readonly System.Guid G; public H(System.Guid g) { G = g; } } public static void M(System.Guid g) { new H(g); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class H<T> { public T V { get; set; } } public static void M<T>(H<T> h, T v) { h.V = v; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct S { public int N; } public sealed class H { public S V { get; set; } } public static void M(H h, S v) { h.V = v; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class H<T> { public T V { get; init; } public void Set(T v) { } } public static void M<T>(T v) { new H<T> { V = v }; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class H<T> { public T V { get; } public H(T v) { V = v; } } public static void M<T>(T v) { new H<T>(v); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class H<T> { public T V { get; set; } } public static void M<T>(H<T> h, bool b, T v, T w) { h.V = b ? v : w; }",
        "(lowers exactly)"
    )]
    [TestCase("public sealed class H { public int? N; } public static void M(H h) { h.N++; }", "(lowers exactly)")]
    [TestCase(
        "public sealed class H { public int? NumberOfDeletedFiles { get; set; } } public sealed class Model { public H DeleteExportedFiles { get; set; } } public static void M(Model model) { model.DeleteExportedFiles.NumberOfDeletedFiles++; }",
        "(lowers exactly)"
    )]
    [TestCase("public sealed class H { public int? N { get; set; } } public static int? M(H h) => checked(--h.N);", "(lowers exactly)")]
    [TestCase("public sealed class View { public int? offset; } public static void M(View view) { view.offset--; }", "(lowers exactly)")]
    [TestCase(
        "public sealed class ListBox { int? index; public int? SelectedItemIndex { get => index; set { if (index != value) index = value; } } } public static void M(ListBox list) { list.SelectedItemIndex--; }",
        "(lowers exactly)"
    )]
    [TestCase("public sealed class H { public H? Next; } public static void M(H h, H v) { h.Next ??= v; }", "(lowers exactly)")]
    [TestCase("public static string M(string[] a, int i, string s) => a[i] ??= s;", "(lowers exactly)")]
    [TestCase(
        "public static string[] M(string[] platforms) { var result = new string[platforms.Length]; for (int i = 0; i < platforms.Length; i++) result[i] = platforms[i] == \"AnyCPU\" ? \"Any CPU\" : platforms[i]; return result; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static void M(string[] names, int i, string name, bool rename) { names[i] = rename ? name.ToLowerInvariant() : name; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static void M(double[,] values, double?[,] output, int y, int x) { output[y, x] = double.IsNaN(values[y, x]) ? null : values[y, x]; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static void M(byte[] data, bool hidden, byte hiddenFlag, byte visibleFlag) { data[13] = hidden ? hiddenFlag : visibleFlag; }",
        "(lowers exactly)"
    )]
    [TestCase("public static void M(byte[] data, int length) { data[1] = (byte)(length == 4 ? 1 : 2); }", "(lowers exactly)")]
    [TestCase(
        "public static void M(int[] data, int i, bool unreadable) { data[i + 1] = data[i] + (unreadable ? 1 : 0); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static string M(string[] a, int i) => (uint)i < (uint)a.Length ? (a[i] ??= i.ToString()) : i.ToString();",
        "(lowers exactly)"
    )]
    [TestCase("public static string M(System.DayOfWeek? level) => level.ToString();", "(lowers exactly)")]
    [TestCase(
        "public static string M(System.IO.DriveInfo drive) => \"volume \" + drive?.Name + \"/\" + drive?.DriveType + \"/\" + drive?.DriveFormat;",
        "(lowers exactly)"
    )]
    [TestCase("public enum Level : byte { A, B } public static string M(Level? level) => level.ToString().ToUpper();", "(lowers exactly)")]
    [TestCase(
        "public sealed class H { public H? Next { get; set; } } public static void M(H h, H v) { h.Next ??= v; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class H { public H? Next; } public struct S { public H? Next; } public static void M(S s, H v) { s.Next ??= v; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class H { public H? Next; } public struct S { public H? Next; public double Weight; } public static void M(S s, H v) { s.Next ??= v; }",
        "(lowers exactly)"
    )]
    [TestCase("public sealed class H { public static H? Shared; } public static void M(H v) { H.Shared ??= v; }", "(lowers exactly)")]
    [TestCase(
        "public sealed class H { public static volatile H? Shared; } public static void M(H v) { H.Shared ??= v; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct V { public double D; } public static void M(ref V s, double v) { s.D = v; }",
        "UnsupportedOperationKind: SimpleAssignment of System_Double to field of a struct value"
    )]
    [TestCase(
        "static void H(ref int n, out int y) { n++; y = 2; var v = __makeref(n); } public static int M(int x) { H(ref x, out var y); return y; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "static void Log(string format, params object[] args) { } public static void M(int x) { Log(\"x\", x); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "static async System.Threading.Tasks.Task Log(params object[] args) { await System.Threading.Tasks.Task.Yield(); } public static async System.Threading.Tasks.Task M(int x) { await Log(x); }",
        "(lowers exactly)"
    )]
    [TestCase("public static (int A, int B) M(int x) => (x, x + 1);", "(lowers exactly)")]
    [TestCase("static void H(params (int, int)[] args) { } public static void M(int x) { H((x, 1), (x, 2)); }", "(lowers exactly)")]
    [TestCase("static void H<T>(out T x) { x = default!; } public static int M() { H<int>(out var x); return x; }", "(lowers exactly)")]
    [TestCase(
        "static void H(ref System.Guid x) { x = default; } public static int M(System.Guid x) { H(ref x); return 1; }",
        "(lowers exactly)"
    )]
    [TestCase("static void H<T>(ref T x) { x = default!; } public static void M<T>(ref T x) { H(ref x); }", "(lowers exactly)")]
    [TestCase("public readonly struct S<T> { public int Read() => 1; } public static int M(S<int> s) => s.Read();", "(lowers exactly)")]
    [TestCase("public struct S<T> { public readonly int Value => 1; } public static int M(S<int> s) => s.Value;", "(lowers exactly)")]
    [TestCase("public readonly struct S<T> { public int Read() => 1; public int M() => Read(); }", "(lowers exactly)")]
    [TestCase(
        "[System.Runtime.InteropServices.DllImport(\"native\")] static extern int H(int x); public static int M(int x) => H(x);",
        "(lowers exactly)"
    )]
    [TestCase(
        "[System.Runtime.InteropServices.DllImport(\"native\")] static extern void H(out int x); public static int M() { H(out var x); return x; }",
        "(lowers exactly)"
    )]
    [TestCase("static T[] Empty<T>() => System.Array.Empty<T>(); public static int[] M() => Empty<int>();", "(lowers exactly)")]
    [TestCase(
        "public static int M(object[] data, int size) { var local = data; System.Array.Resize(ref local, size); return local.Length; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Box { public int[] Values; } public static void M(Box box, int size) { System.Array.Resize(ref box.Values, size); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Box { private object[] values; public void M(int count) { System.Array.Resize(ref values, count == 0 ? 4 : count * 2); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Box<T> { private T[] values; public void M(int count) { System.Array.Resize(ref values, count * 2); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static int M<T>(T[] data, int size) { var local = data; System.Array.Resize(ref local, size); return local.Length; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct Item { public object Key; public object Value; } public class Box { private Item[] data; public void M(int count) { System.Array.Resize(ref data, count + 2); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public readonly record struct Range(int Start, int End); public static int M(Range[] data, int size) { var local = data; System.Array.Resize(ref local, size); return local.Length; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Buffer { private float[] data; public void M(int count) { if (data.Length < count) System.Array.Resize(ref data, count); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static int M(double[] data, int size) { var local = data; System.Array.Resize(ref local, size); return local.Length; }",
        "(lowers exactly)"
    )]
    [TestCase("private static int[] data; public static void M(int size) { System.Array.Resize(ref data, size); }", "(lowers exactly)")]
    [TestCase(
        "public class Buffer<T> { private static T[] data; public static void M(int n) { System.Array.Resize(ref data, n * 2); } }",
        "(lowers exactly)"
    )]
    [TestCase("public static void M(int[] data) { System.Array.Resize(ref data, 1); }", "(lowers exactly)")]
    [TestCase(
        "public static int M(int n) { return System.Runtime.InteropServices.MemoryMarshal.CreateSpan(ref n, 1).Length; }",
        "(lowers exactly)"
    )]
    [TestCase("public static bool M(string s, byte[] data, int i) => byte.TryParse(s, out data[i]);", "(lowers exactly)")]
    [TestCase(
        "public class Info { public byte Level; } public static bool M(string[] parts, Info info) => byte.TryParse(parts[2], out info.Level);",
        "(lowers exactly)"
    )]
    [TestCase("static T Get<T>() => default!; public static int? M() => Get<int?>();", "(lowers exactly)")]
    [TestCase(
        "static System.ReadOnlySpan<T> Read<T>(T x) => default; public static System.ReadOnlySpan<int> M() => Read(1);",
        "(lowers exactly)"
    )]
    [TestCase(
        "static System.Span<T> Read<T>(System.Collections.Generic.List<T> x) => default; public static System.Span<int> M(System.Collections.Generic.List<int> x) => Read(x);",
        "(lowers exactly)"
    )]
    [TestCase("static int First<T>((T, int) pair) => pair.Item2; public static int M((string, int) x) => First(x);", "(lowers exactly)")]
    [TestCase(
        "static bool Ready<T>(System.Threading.Tasks.ValueTask<T> t) => t.IsCompleted; public static bool M(System.Threading.Tasks.ValueTask<int> t) => Ready(t);",
        "(lowers exactly)"
    )]
    [TestCase("public delegate int D(ref int n); public static int M(D d, int n) => d(ref n);", "(lowers exactly)")]
    [TestCase(
        "static int Read(params System.Collections.Generic.List<int> xs) => xs.Count; public static int M(System.Collections.Generic.List<int> xs) => Read(xs);",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct S { public static implicit operator string(S x) => null; } static S Get() => default; public static string M() => Get();",
        "(lowers exactly)"
    )]
    [TestCase(
        "static T[] Read<T>() => null; public static System.Collections.Generic.IEnumerable<int> M() => Read<int>();",
        "(lowers exactly)"
    )]
    [TestCase(
        "public ref struct S { public ref int Value; } static void Write(ref S s, in int x) { s.Value = x; } public static void M(ref S s, int x) { Write(ref s, in x); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct Buffer { public System.DateTime Created; public int[] Data; public readonly System.ReadOnlySpan<int> View => Data; } static void Read(System.ReadOnlySpan<int> data, ref int n) { n = data[0]; } public static void M(Buffer b, ref int n) => Read(b.View, ref n);",
        "(lowers exactly)"
    )]
    [TestCase("public static int M(dynamic d, ref int n, ref int m) { d.Change(ref n); return m; }", "(lowers exactly)")]
    [TestCase("public static int M(dynamic d, out int n) { d.Read(out n); return n; }", "(lowers exactly)")]
    [TestCase("public static int M(dynamic d, int n) { d.Change(ref n); return n; }", "(lowers exactly)")]
    [TestCase("public static int M(dynamic d) { d.Read(out int n); return n; }", "(lowers exactly)")]
    [TestCase("public static int M(dynamic d, int n) { d.Change(ref n, ref n); return n; }", "(lowers exactly)")]
    [TestCase("public static int M(dynamic d, int[] a, bool flag) { d.Change(ref a[0], flag ? 1 : 2); return a[0]; }", "(lowers exactly)")]
    [TestCase("public class Box { public Box(object d, ref int n) { } } public static Box M(dynamic d, int n) => new Box(d, ref n);", "(lowers exactly)")]
    [TestCase("public class Box { public Box(object d, out int n) { n = 1; } } public static int M(dynamic d) { new Box(d, out int n); return n; }", "(lowers exactly)")]
    [TestCase("public class Box { public int Value; public Box(object d, ref int n) { } } public static Box M(dynamic d, int n) => new Box(d, ref n) { Value = n };", "(lowers exactly)")]
    [TestCase("public static dynamic M(dynamic value) => !value;", "(lowers exactly)")]
    [TestCase("public static dynamic M(dynamic value) => checked(-value);", "(lowers exactly)")]
    [TestCase("public static void M(dynamic value) { }", "(lowers exactly)")]
    [TestCase("public static dynamic M(dynamic value) => value + 1;", "(lowers exactly)")]
    [TestCase("public static dynamic M(dynamic value) => value != null;", "(lowers exactly)")]
    [TestCase(
        "public class Handler { public class Command { } public sealed class Envelope { public Command Body { get; set; } } " +
            "private void Run<T>(T item, Envelope e) where T : Command { } public void M(Envelope e) { Run((dynamic)e.Body, e); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Builder { public class Template { public Template(Builder owner, string sql, dynamic parameters) { } } " +
            "public Template M(string sql, dynamic parameters = null) => new Template(this, sql, (object)parameters); }",
        "(lowers exactly)"
    )]
    [TestCase("public class Box { public dynamic Value; public void M(object input) { Value = input; } }", "(lowers exactly)")]
    [TestCase("public sealed class Box { public dynamic Value { get; set; } } public static Box M(string[] input) => new Box { Value = input };", "(lowers exactly)")]
    [TestCase("public sealed class Box { public dynamic Value { get; init; } } public static Box M(object input) => new Box { Value = input };", "(lowers exactly)")]
    [TestCase("public static bool M(out dynamic value) { value = null; return false; }", "(lowers exactly)")]
    [TestCase("public static void M(out dynamic value, object input) { value = input; }", "(lowers exactly)")]
    [TestCase("public static void M(ref dynamic value) { }", "(lowers exactly)")]
    [TestCase("public static void M(in dynamic value) { }", "(lowers exactly)")]
    [TestCase("public static int[][] M(ref int x) => new int[0][];", "(lowers exactly)")]
    [TestCase("public static int[][][] M() => new int[1][][];", "(lowers exactly)")]
    [TestCase("public static int[,][] M(int n, int m) => new int[n, m][];", "(lowers exactly)")]
    [TestCase("public static int[][,] M(int n) => new int[n][,];", "(lowers exactly)")]
    [TestCase("public static dynamic[] M(int n) => new dynamic[n];", "(lowers exactly)")]
    [TestCase("public static int M(int[][][] cube) => cube.Length;", "(lowers exactly)")]
    [TestCase("public static int M(int[,][] grid) => grid.Length;", "(lowers exactly)")]
    [TestCase("public static int M(int[][,] grid) => grid.Length;", "(lowers exactly)")]
    [TestCase("public static int M(dynamic[] values) => values.Length;", "(lowers exactly)")]
    [TestCase("public static void M(out int[][] rows) { rows = null!; }", "(lowers exactly)")]
    [TestCase("public static void M(ref int[][] rows, int[][] other) { rows = other; }", "(lowers exactly)")]
    [TestCase("public static int M(in int[][] rows) => rows.Length;", "(lowers exactly)")]
    [TestCase("public static void M(out int[][][] cube) { cube = null!; }", "(lowers exactly)")]
    [TestCase("public static void M(out dynamic[] values) { values = null!; }", "(lowers exactly)")]
    [TestCase("public static object M(dynamic value) => value;", "(lowers exactly)")]
    [TestCase("public static object M(string text) { dynamic x = text; return x; }", "(lowers exactly)")]
    [TestCase("public static object M(object item) { dynamic x = null; x = item; return (object)x; }", "(lowers exactly)")]
    [TestCase("public static bool M(dynamic value) => value is string;", "(lowers exactly)")]
    [TestCase("public static int M(dynamic value) => value is string text ? text.Length : 0;", "(lowers exactly)")]
    [TestCase("public static int M(dynamic value) => value is not int n ? 0 : n;", "(lowers exactly)")]
    [TestCase(
        "public sealed class Wrapper { private readonly dynamic wrapped; public void M(bool disposing) { if (disposing && wrapped is System.IDisposable d) { try { d.Dispose(); } catch { } } } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static bool M(dynamic value) => value is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } number;",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Resource { public dynamic Flags { get; set; } } " +
            "public static int M(Resource item) => item.Flags is System.Text.Json.JsonElement { ValueKind: System.Text.Json.JsonValueKind.Number } flags ? flags.GetInt32() : 0;",
        "(lowers exactly)"
    )]
    [TestCase("static int Read(int n, dynamic state = null) => n; public static int M() => Read(1);", "(lowers exactly)")]
    [TestCase(
        "static ref T Read<T>(ref System.ArraySegment<T> s) => ref s.Array[0]; public static int M(System.ArraySegment<int> s) { var x = Read(ref s); return x; }",
        "(lowers exactly)"
    )]
    [TestCase("static int Read<T>(T[] a) => a.Length; public static int M() => Read<string>(null!);", "(lowers exactly)")]
    [TestCase(
        "static int Read<T>(T[] a) => a.Length; public static string[] Data => null!; public static int M() => Read(Data);",
        "(lowers exactly)"
    )]
    [TestCase(
        "static void Copy<T>(System.ArraySegment<T> s, out int n) { n = s.Count; } public static int M(System.ArraySegment<byte> s) { Copy(s, out var n); return n; }",
        "(lowers exactly)"
    )]
    [TestCase("public interface I { int Read(in int n); } public static int M(I s, int n) => s.Read(in n);", "(lowers exactly)")]
    [TestCase("public interface I { int Read(in int n); } public static int M(I s, int n) => s.Read(n + 1);", "(lowers exactly)")]
    [TestCase(
        "public struct S { public int N; } static int Read(in S s) => s.N; public static int M(S s) => Read(in s);",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Node { public Node Next; } static void Write(ref Node x) => x = null; public static void M(Node[] a, Node n) { Write(ref a[0]); Write(ref n.Next); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Box { public event System.Action E { add { } remove { } } } public static void M(Box b, System.Action h) { b.E += h; b.E -= h; }",
        "(lowers exactly)"
    )]
    [TestCase("public static int M(int x) { void Set() { x++; } Set(); return x; }", "(lowers exactly)")]
    [TestCase(
        "public static System.Threading.Tasks.Task<int> M(int[] a) { return Core(); async System.Threading.Tasks.Task<int> Core() { a = null; await System.Threading.Tasks.Task.Yield(); return 1; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public interface I { void Get(out int n); } public static int M(I s) { int n = 0; try { s.Get(out n); } catch { return n; } return 1; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "static void H(out int n) => n = 1; public static int M(out int n) { try { H(out n); return n; } catch { n = 2; return n; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "static void H(ref int n) { n++; throw new System.Exception(); } public static int M(int n) { try { H(ref n); } catch { return n; } return 0; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "static int H(out int n) => n = 1; public static int M() { try { return H(out _); } catch { return 0; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Box { int n; public int M() { Clear(ref n); return n; } static void Clear(ref int x) => x = 0; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct Box<T> { T n; public void M() => H.Clear(ref n); } public static class H { public static void Clear<T>(ref T x) => x = default; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public interface I { int Read(ref int n); } public struct Box<T> where T : I { public T Item; public int M(int n) => Item.Read(ref n); }",
        "(lowers exactly)"
    )]
    [TestCase("public class Box { int n; public int M() { int Read() => n; return Read(); } }", "(lowers exactly)")]
    [TestCase("public class Box { int n; public int M(int x) { int Read() => n + x; return Read(); } }", "(lowers exactly)")]
    [TestCase(
        "static async System.Threading.Tasks.ValueTask<T> A<T>(T n) { await System.Threading.Tasks.Task.Yield(); return n; } public static System.Threading.Tasks.ValueTask<int> M(int n) => A(n);",
        "(lowers exactly)"
    )]
    [TestCase(
        "public ref struct S<T> { public int N; } static int Read<T>(ref S<T> s) => s.N; public static int M(ref S<int> s) => Read(ref s);",
        "(lowers exactly)"
    )]
    [TestCase(
        "static int Read<T>(ref System.Span<T> s) => s.Length; public static int M(ref System.Span<int> s) => Read(ref s);",
        "(lowers exactly)"
    )]
    [TestCase(
        "public interface I { int Read(ref int n); } public class B<T> where T : I { public readonly T F; public int M(int n) => F.Read(ref n); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public interface I { int Read(out int n); } public class B<T> where T : struct, I { public readonly T F; public int M() => F.Read(out _); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class A<T> { public static A<T> Make() => new A<T>(); } public class B<T> { public static implicit operator B<T>(A<T> x) => new B<T>(); } public static B<int> M() => A<int>.Make();",
        "(lowers exactly)"
    )]
    [TestCase(
        """
        public readonly record struct Failure(string Message);
        public readonly struct Result<T>
        {
            public static implicit operator Result<T>(Failure error) => default;
            public static implicit operator Result<T>(T value) => default;
        }
        public static async System.Threading.Tasks.Task<Result<T>> M<T>(Failure? error, System.Threading.Tasks.Task<T> task)
        {
            if (error.HasValue)
                return error.Value;
            return await task.ConfigureAwait(false);
        }
        """,
        "(lowers exactly)"
    )]
    [TestCase(
        "public ref struct State { } public interface I<T> { T Read(ref State s, T x); } public static System.Guid? M(I<System.Guid> i, ref State s, System.Guid? x) => i.Read(ref s, x.GetValueOrDefault());",
        "(lowers exactly)"
    )]
    [TestCase("public interface I { int Read(ref int n); } public static int M(I s, ref int n) => s.Read(ref n);", "(lowers exactly)")]
    [TestCase(
        "public ref struct State { } public interface I { int Read(ref State state); } public static int M(I s, ref State state) => s.Read(ref state);",
        "(lowers exactly)"
    )]
    [TestCase(
        "static int Read(ref System.Span<byte> state) => state[0]; public static int M(ref System.Span<byte> state) => Read(ref state);",
        "(lowers exactly)"
    )]
    [TestCase(
        "static bool Write(System.Span<byte> s, out int count) { count = 1; s[0] = 1; return true; } public static bool M(System.Span<byte> s, out int n) => Write(s, out n);",
        "(lowers exactly)"
    )]
    [TestCase(
        "public interface I<T> { bool Get(out T x); } public static bool M(I<int> s, out int n) => s.Get(out n);",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Outer { public static readonly int Seed = System.Environment.ProcessorCount; public class Inner { public static int Id(int x) { return x; } } } public static int M(int x) { return Outer.Inner.Id(x); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Outer { static Outer() { } public class Inner { public static int Id(int x) { return x; } } } public static int M(int x) { return Outer.Inner.Id(x); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Outer { public const int Seed = 3; public class Inner { public static int Id(int x) { return x; } } } public static int M(int x) { return Outer.Inner.Id(x); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Outer { public class Inner { public static readonly int Seed = System.Environment.ProcessorCount; public static int Id(int x) { return x; } } } public static int M(int x) { return Outer.Inner.Id(x); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class B { public virtual void Set(ref int x) { x = 1; } } public static int M(B b, int x) { b.Set(ref x); return x; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class H { public int A; public int B; } public static void M(H h) { (h.A, h.B) = (1, 2); }",
        "UnsupportedOperationKind: DeconstructionAssignment of struct from tuple to field of another object"
    )]
    [TestCase(
        "public static int M() { var (a, b) = System.Tuple.Create(1, 2); return 1; }",
        "UnsupportedOperationKind: DeconstructionAssignment of class from metadata class to local"
    )]
    [TestCase(
        "public sealed class P { public int X; public void Deconstruct(out int x, out int y) { x = X; y = 0; } } public static int M(P p) { long a; int b; (a, b) = p; return b; }",
        "UnsupportedOperationKind: DeconstructionAssignment of struct from source Deconstruct to local"
    )]
    [TestCase("public static int M(int x) { int a; (x, a) = (1, 2); return a; }", "(lowers exactly)")]
    [TestCase("public static double M(double a, double b) { while (b != 0) { (a, b) = (b, a % b); } return a; }", "(lowers exactly)")]
    [TestCase("public static bool M(double d) => d is > 0.5 and < 2;", "(lowers exactly)")]
    [TestCase("public static bool M(decimal d) => d is > 0.5m and < 2;", "(lowers exactly)")]
    [TestCase("public static bool M(string s) => s is \"a\" or \"b\";", "(lowers exactly)")]
    [TestCase("public static string[] M(string s) => s.Split('/', '\\\\');", "(lowers exactly)")]
    [TestCase("public static string[] M(string s) => s.Split('-', ':');", "(lowers exactly)")]
    [TestCase("public static string[] M(string s, char a, char b) => s.Split(a, b);", "(lowers exactly)")]
    [TestCase(
        "public static void M(System.Text.StringBuilder result, char c) { if (result.Length > 0 && result[^1] is ' ') result[^1] = c; if (result.Length > 1 && result[^2] is ',') { result[^2] = c; result.Length -= 1; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static void M(System.Collections.Generic.List<string> pieces, string element) { pieces[^1] += element; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public readonly System.Collections.Generic.List<int> EnvDraws = []; public int EntryDraws; public void M() { if (EnvDraws.Count > 0) EnvDraws[^1]++; else EntryDraws++; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Stroke { } public static void M(System.Collections.Generic.List<Stroke> strokes, Stroke stroke) { strokes[^1] = stroke; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static void M(System.Collections.Generic.List<System.Numerics.Vector3> points, System.Numerics.Vector3 to) { points[^1] = to; }",
        "(lowers exactly)"
    )]
    [TestCase("public static string[] M(string[] lines, string suffix) { lines[^1] += suffix; return lines; }", "(lowers exactly)")]
    [TestCase(
        "public int[] Counts { get; } public void M(bool includeOutliers) { if (includeOutliers) Counts[^1] += 1; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static void M(System.Collections.Generic.List<string> parts) { parts[^1] = parts[^1].TrimEnd(); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static void M(System.Collections.Generic.List<string> lines, string text) { lines[^2] = lines[^2].Replace(\",\", \"\") + text; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static void M(System.Collections.Generic.List<string> challenges, string part) { challenges[^1] += \", \" + part; }",
        "(lowers exactly)"
    )]
    [TestCase("public static bool M(System.DateTimeOffset? d) => d is { Year: > 1 };", "(lowers exactly)")]
    [TestCase("public static bool M(System.DateTime? d) => d is not { Year: 2020 };", "(lowers exactly)")]
    [TestCase(
        "public struct Cell { public bool Visible; } public static bool M(Cell? c) => c is { Visible: true } value && value.Visible;",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static bool M(System.DateTimeOffset? d) => d is System.DateTimeOffset x and { Year: > 1 };",
        "(lowers exactly)"
    )]
    [TestCase(
        "public readonly struct Value { public static implicit operator bool(in Value v) => false; } public static bool M(Value? x) => x == null || !x.Value;",
        "(lowers exactly)"
    )]
    [TestCase(
        "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)] public readonly struct Value { [System.Runtime.InteropServices.FieldOffset(0)] public readonly int Number; public static implicit operator bool(in Value v) => v.Number != 0; } public static bool M(Value? x) => x == null || !x.Value;",
        "(lowers exactly)"
    )]
    [TestCase(
        "public readonly struct Header { public static implicit operator string(Header value) => \"ok\"; } public class Request { public Header Host => default; } public static string M(Request r) => r?.Host;",
        "(lowers exactly)"
    )]
    [TestCase(
        "public readonly struct Header { public static implicit operator string(Header value) => \"ok\"; } public class Request { public Header this[string key] => default; } public static string M(Request r) => r?[\"Host\"];",
        "(lowers exactly)"
    )]
    [TestCase(
        "public readonly struct Header { public static implicit operator string(Header value) => \"ok\"; } public static string M(Header? h) => h;",
        "(lowers exactly)"
    )]
    [TestCase(
        "public readonly struct Header { public static implicit operator string(Header value) => \"ok\"; } public class Request { public Header this[string key] => default; } public class Context { public Request Headers => default; } public static string M(Context c) => c?.Headers?[\"Host\"];",
        "(lowers exactly)"
    )]
    [TestCase("public static bool M(object o) => o is string s;", "(lowers exactly)")]
    [TestCase("public static bool M(object o) => o is int[][] a;", "(lowers exactly)")]
    [TestCase("public static bool M(object o) => o is int[][][] a;", "(lowers exactly)")]
    [TestCase("public static bool M<T>(object o) => o is T t;", "(lowers exactly)")]
    [TestCase("public static bool M(object o) => o is int?;", "(lowers exactly)")]
    [TestCase("public static bool M(object o) => o is System.Nullable<System.DateTime>;", "(lowers exactly)")]
    [TestCase("public static bool M<T>(object o) where T : struct => o is T?;", "(lowers exactly)")]
    [TestCase(
        "public static int M(System.Exception[] a) { var n = 0; foreach (var k in a) { if (k != null) { n++; } } return n; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static int M(string[] a) { var n = 0; foreach (var k in a) { if (k != null) { n++; } } return n; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static int M(System.Collections.ArrayList a) { var n = 0; foreach (string k in a) { n++; } return n; }",
        "(lowers exactly)"
    )]
    [TestCase("public static int M(object[] a) { var n = 0; foreach (System.Exception k in a) { n++; } return n; }", "(lowers exactly)")]
    [TestCase(
        "public static bool M(System.Exception e) => e is System.ArgumentException { InnerException: { Message: \"a\" } };",
        "(lowers exactly)"
    )]
    [TestCase("public static bool M(int[] a) => a is [1, .., 3];", "(lowers exactly)")]
    [TestCase("public static bool M(string s) => s is ['a', 'b'];", "(lowers exactly)")]
    [TestCase("public static bool M(string s) => s is ['{', .., '}'];", "(lowers exactly)")]
    [TestCase("public static bool M(string s) => s is ['a', _, ..];", "(lowers exactly)")]
    [TestCase("public static bool M(string s) => s is [var first, ..] && first == 'a';", "(lowers exactly)")]
    [TestCase("public static bool M(string s) => s is not (\";\" or \":\" or ['z', '/' or '.' or ',']);", "(lowers exactly)")]
    [TestCase("public static bool M(string s) => s is ['a', .. var rest] && rest.Length > 0;", "(lowers exactly)")]
    [TestCase("public static bool M(int[] a) => a is [var first, ..] && first == 1;", "(lowers exactly)")]
    [TestCase("public static bool M(char[] a) => a is ['a', ..];", "(lowers exactly)")]
    [TestCase("public static bool M(bool[] a) => a is [true, .., false];", "(lowers exactly)")]
    [TestCase("public static bool M(char[] a) => a is [var first, ..] && first == 'a';", "(lowers exactly)")]
    [TestCase("public static bool M((int, int) p) => p is (1, > 2);", "(lowers exactly)")]
    [TestCase(
        "public static object Use(object[] x) => x; public static object M(object a) => Use(new object[] { a });",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static object Use(params object[] x) => x; public static object M(object a) => Use(new object[] { a });",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Result { public Result(object[] values) { } } public static Result M() => new Result(new object[] { true });",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Options { public Options(object[] values) { } } public static Options M(int length) => new Options(new object[] { length });",
        "(lowers exactly)"
    )]
    [TestCase("public static double[,] M() => new double[,] { { 10, 11 }, { 12, 13 } };", "(lowers exactly)")]
    [TestCase("public static double[,] M(double c, double s) => new[,] { { c, -s }, { s, c } };", "(lowers exactly)")]
    [TestCase("public static int[,] M() => new[,] { { 1, 2 }, { 3, 4 } };", "(lowers exactly)")]
    [TestCase("public static object M(int n) => new string[n, 2];", "(lowers exactly)")]
    [TestCase("public static double?[,] M(int height, int width) => new double?[height, width];", "(lowers exactly)")]
    [TestCase(
        "public static double[,] M(int rows, int columns) { var matrix = new double[rows, columns]; matrix[0, 0] = 1; return matrix; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static int M(string s, string t) { var matrix = new int[s.Length + 1, t.Length + 1]; matrix[0, 0] = 1; return matrix[0, 0]; }",
        "(lowers exactly)"
    )]
    [TestCase("public static byte[,,] M(int height, int width) => new byte[height, width, 3];", "(lowers exactly)")]
    [TestCase("public static double[,,] M(int m, int n) => new double[m + 1, n, n];", "(lowers exactly)")]
    [TestCase("public static object M(int n) => new int[n, 2, 3];", "(lowers exactly)")]
    [TestCase("public static object M(int n) => new int[n][];", "(lowers exactly)")]
    [TestCase("public static object Use(string[] x) => x; public static object M(string a) => Use(new[] { a, a });", "(lowers exactly)")]
    [TestCase(
        "public static object Use(params string[] x) => x; public static object M(string a) => Use(new[] { a, a });",
        "(lowers exactly)"
    )]
    [TestCase("public static T[] M<T>(T a) => [a];", "(lowers exactly)")]
    [TestCase("public static System.Guid[] M(System.Guid a) => [a, a];", "(lowers exactly)")]
    [TestCase("public static int?[] M(int a) => [a, null];", "(lowers exactly)")]
    [TestCase("public static (int, int)[] M() => [(1, 2)];", "(lowers exactly)")]
    [TestCase(
        "public sealed class Bag : System.Collections.Generic.List<int> { } public static Bag M(int a) => [a, 1];",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Bag : System.Collections.Generic.List<int> { } public static Bag M(int[] a) => [..a, 1];",
        "(lowers exactly)"
    )]
    [TestCase("public static System.Collections.Generic.IEnumerable<int> M() => [];", "(lowers exactly)")]
    [TestCase("public static int[] M() => [];", "(lowers exactly)")]
    [TestCase(
        "public interface IDirs { System.Collections.Generic.IReadOnlyList<string> Paths(string p); } public static System.Collections.Generic.IReadOnlyList<string> M(string p, IDirs d) { if (!System.IO.Directory.Exists(p)) { return []; } try { return d.Paths(p); } catch (System.IO.IOException) { return []; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public interface IDirs { System.Collections.Generic.IReadOnlyList<string> Paths(string p); } public static System.Collections.Generic.IReadOnlyList<string> M(string p, IDirs d) { if (p == null) { return []; } return d.Paths(p); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static System.Collections.Generic.IReadOnlyList<string> M(string p) { if (!System.IO.Directory.Exists(p)) { return []; } return new string[] { p }; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public enum K { A, B } public static K[] M(int x) { switch (x) { case 1: return [K.A]; default: return []; } }",
        "(lowers exactly)"
    )]
    [TestCase("public enum K { A, B } public static K[] M(int x) { if (x == 1) { return [K.A]; } return []; }", "(lowers exactly)")]
    [TestCase("public static K[] M(int x) { return []; } public enum K { A, B }", "(lowers exactly)")]
    [TestCase("public static string[] M(int x) { return []; }", "(lowers exactly)")]
    [TestCase(
        "public static System.Collections.Generic.IReadOnlyList<string> M(string p) { if (p == null) { return []; } return new string[] { p }; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "static System.Collections.Generic.IReadOnlyList<string> G(string p) => new string[] { p }; public static System.Collections.Generic.IReadOnlyList<string> M(string p) { if (p == null) { return []; } try { return G(p); } catch (System.IO.IOException) { return []; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Bag : System.Collections.Generic.List<int> { } public static Bag M() => [];",
        "(lowers exactly)"
    )]
    [TestCase("public static System.Collections.Generic.ICollection<int> M() => [];", "(lowers exactly)")]
    [TestCase("public static System.Collections.Generic.IEnumerable<int> M(int[] a) => [..a, 1];", "(lowers exactly)")]
    [TestCase(
        "public static int Use(System.Linq.Expressions.Expression<System.Func<int, bool>> e) => 0; public static int M() => Use(x => x > 0);",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static int Use(System.Linq.Expressions.Expression<System.Func<int, bool>> e) => 0; public static int M(int y) => Use(x => x > y);",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static int Use(System.Linq.Expressions.Expression<System.Func<int, bool>> e) => 0; public static int M() => Use(x => System.Linq.Enumerable.Any(new[] { 1 }, z => z > x));",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static int Use(System.Linq.Expressions.Expression<System.Func<int, bool>> e) => 0; public static int M(int[] a) { Use(x => x > a[0]); return a.Length; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static int Use(System.Linq.Expressions.Expression<System.Func<int, bool>> e) => 0; public static int M(string s) { Use(x => x > s.Length); return s.Length; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static void Use(System.Func<int> f) { } public static async System.Threading.Tasks.Task M(int[] a) { Use(() => a[0]); await System.Threading.Tasks.Task.Yield(); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static void Use(System.Func<int> f) { } public static async System.Threading.Tasks.Task<int> M(int[] a) { Use(() => a[0]); await System.Threading.Tasks.Task.Yield(); return a.Length; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed partial class C { public partial int V { get; } public partial int V => 1; public static int T(C c) => c.V; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed partial class C { int _v; public partial int V { get; set; } public partial int V { get => _v; set => _v = value; } public static void T(C c) => c.V = 2; }",
        "(lowers exactly)"
    )]
    [TestCase("public ref struct R { public int V { get; } public int M() => V; }", "(lowers exactly)")]
    [TestCase(
        "public ref struct R { public System.Span<int> S; public int V { get; } public static int M(R r) => r.V; }",
        "(lowers exactly)"
    )]
    [TestCase("public class C { public C(params string[] names) { } public static C M(string s) => new C(s, s); }", "(lowers exactly)")]
    [TestCase("public static int M(System.Threading.Lock g) { lock (g) { return 1; } }", "(lowers exactly)")]
    [TestCase("public static int M(System.Threading.Lock g) { lock (g) { static int F() => 1; return F(); } }", "(lowers exactly)")]
    [TestCase("public static string M(string[] labels, uint n) => labels[n % labels.Length];", "(lowers exactly)")]
    [TestCase(
        "public static int M(int[] table, ulong value) { ulong slot = unchecked((ulong)((long)value & -(long)value) * 0x022fdd63cc95386d); return table[slot >> 58]; }",
        "(lowers exactly)"
    )]
    [TestCase("public static int M(byte[] table, uint n) => table[(((ulong)n & (0 - (ulong)n)) * 3UL) >> 58];", "(lowers exactly)")]
    [TestCase(
        "public class Composite { public Composite(System.IDisposable[] items) { } } public static Composite M(System.IDisposable a, System.IDisposable b) => new Composite(new[] { a, b });",
        "(lowers exactly)"
    )]
    [TestCase("public static int M(nint? x) => (int)x;", "(lowers exactly)")]
    [TestCase("public static long M(nint? x) => checked((long)x);", "(lowers exactly)")]
    [TestCase("public static uint M(nuint? x) => (uint)x;", "(lowers exactly)")]
    [TestCase("public static ulong M(nuint? x) => checked((ulong)x);", "(lowers exactly)")]
    [TestCase("public enum Kind : byte { A } public static Kind M(nint? x) => (Kind)x;", "(lowers exactly)")]
    [TestCase("public static nint M(double x) => checked((nint)x);", "(lowers exactly)")]
    [TestCase("public static double M(nint x) => (double)x;", "(lowers exactly)")]
    [TestCase("public static bool? M<T>(T value) => value as bool?;", "(lowers exactly)")]
    [TestCase("public static ulong? M<T>(T value) => value as ulong?;", "(lowers exactly)")]
    [TestCase("public static T M<T>(int value) => (T)(object)value;", "(lowers exactly)")]
    [TestCase(
        "public class Base { public static implicit operator bool(Base b) => b != null; public static explicit operator int(Base b) => 1; } "
            + "public sealed class Derived : Base { } public sealed class Holder { public Derived Item { get; } } "
            + "public static bool M(Holder h) => h.Item;",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Base { public static explicit operator int(Base b) => 1; } public sealed class Derived : Base { } "
            + "public static int M(Derived d) => (int)d;",
        "(lowers exactly)"
    )]
    [TestCase(
        "public readonly struct Token { public static implicit operator uint(Token t) => 1u; } "
            + "public static ulong M(Token t) => (ulong)t;",
        "(lowers exactly)"
    )]
    [TestCase(
        "public readonly struct Value { public static implicit operator bool(in Value v) => false; } "
            + "public static bool M(Value v) { var local = v; return local && v; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public readonly struct Flag { public static implicit operator bool(in Flag f) => true; } "
            + "public static bool M(Flag? f) => (bool)f;",
        "(lowers exactly)"
    )]
    [TestCase("public static System.TimeSpan M(System.TimeSpan t) => -t;", "(lowers exactly)")]
    [TestCase("public static System.Numerics.BigInteger M(System.Numerics.BigInteger x) => ~x;", "(lowers exactly)")]
    [TestCase(
        "public readonly struct Flag { public static bool operator true(Flag x) => true; public static bool operator false(Flag x) => false; public static Flag operator &(Flag x, Flag y) => x; } "
            + "public static Flag M(Flag a, Flag b) => a && b;",
        "(lowers exactly)"
    )]
    public void LabelsNameTheBlockingConstruct(string member, string label)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile("public static class C { " + member + " }");
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { label }), string.Join(" ; ", labels));
    }

    [TestCase("int F() => n; return F();", "(lowers exactly)")]
    [TestCase("int y = n; int F(int value) { y += value; return y + n; } return F(1);", "(lowers exactly)")]
    [TestCase("int F() { n++; return n; } return F();", "(lowers exactly)")]
    [TestCase("double y = n; double F() { y++; return y; } return (int)F();", "(lowers exactly)")]
    [TestCase("float y = n; float F() { y++; return y; } return (int)F();", "(lowers exactly)")]
    [TestCase("decimal y = n; decimal F() { y++; return y; } return (int)F();", "(lowers exactly)")]
    [TestCase("string s = \"a\"; int F() { s += \"b\"; return s.Length; } return F();", "(lowers exactly)")]
    [TestCase("string s = \"a\"; int F() { s = \"bc\"; return s.Length; } return F();", "(lowers exactly)")]
    [TestCase("object o = n; int F() { o = null; return o == null ? 1 : 0; } return F();", "(lowers exactly)")]
    [TestCase("decimal y = n; decimal F() { y += 1.5m; return y; } return (int)F();", "(lowers exactly)")]
    [TestCase("int[] a = new int[1]; int F() { a = null; return a == null ? 1 : 0; } return F();", "(lowers exactly)")]
    [TestCase(
        "int y = n; int F() { y++; return y; } System.Func<int> f = F; return f();",
        "UnsupportedCallable: captures state or nests a function"
    )]
    [TestCase("int F() => n; System.Func<int> f = () => n; return F();", "(lowers exactly)")]
    [TestCase("string y = \"a\"; int F() => y.Length; return F();", "(lowers exactly)")]
    [TestCase("int F(ref int z) => z + n; return F(ref n);", "UnsupportedCallable: captures state or nests a function")]
    [TestCase(
        "int F() { void Inner() { n++; } Inner(); return n; } return F();",
        "(lowers exactly)"
    )]
    [TestCase(
        "async System.Threading.Tasks.Task<int> F() { await System.Threading.Tasks.Task.Yield(); return n++; } return 0;",
        "UnsupportedCallable: captures state or nests a function"
    )]
    [TestCase(
        "System.Collections.Generic.IEnumerable<int> F() { yield return n; } return 0;",
        "UnsupportedCallable: captures state or nests a function"
    )]
    [TestCase("int F() => n; System.Action mutate = () => n++; return F();", "UnsupportedCallable: captures state or nests a function")]
    [TestCase("int[] data = new int[2]; int F() => data[n]; return F();", "(lowers exactly)")]
    [TestCase("int F() => n; System.Func<int> f = F; return f();", "(lowers exactly)")]
    [TestCase("int F() { static int Helper(int x) => x + 1; return Helper(n); } return F();", "(lowers exactly)")]
    [TestCase("int F() { System.Func<int, int> g = y => y + 1; return g(n); } return F();", "(lowers exactly)")]
    [TestCase(
        "var values = new System.Collections.Generic.List<byte>(); void F(int v) { values.AddRange(System.BitConverter.GetBytes((ushort)System.Net.IPAddress.HostToNetworkOrder((short)v))); } F(n); return values.Count;",
        "(lowers exactly)"
    )]
    public void AuditBindsStableLocalFunctionInputsAndDirectScalarStorage(string body, string expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        var (compilation, declaration) = Compile("public static class C { public static int M(int n) { " + body + " } }");
        var local = declaration.DescendantNodes().OfType<LocalFunctionStatementSyntax>().Single(node => node.Identifier.ValueText == "F");
        var labels = BlockerCensus.Blockers(compilation, local, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { expected }), string.Join(", ", labels));
    }

    [TestCase(
        "public static class C { public static System.Func<int, int> M(System.Threading.CancellationToken ct) => x => ct.IsCancellationRequested ? 0 : x; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static System.Func<int, int> M(int a) => x => ((System.Func<int, int>)(y => a + x + y))(1); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static System.Func<int, int> M(object o) { if (o is string s) { return x => s.Length + x; } return x => x; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static System.Func<int, int> M(string text) { if (int.TryParse(text, out var parsed)) { return x => parsed + x; } return x => x; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static System.Func<int, int> M() { try { return x => x; } catch (System.Exception ex) { return x => ex.HResult + x; } } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static System.Func<int, int> M<T>(T item) => x => item == null ? 0 : x; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class B { public B(int x) { } } public class C : B { public System.Func<int> F; public C(int k) : base(k) { F = () => k; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class C(string prefix) { public System.Func<string, bool> M() => s => s.StartsWith(prefix); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static System.Func<int> M(int[] items) => () => System.Linq.Enumerable.Count(items, y => y > 0); }",
        "(lowers exactly)",
        true
    )]
    [TestCase(
        "public static class C { public static void M(string text) { while (int.TryParse(text, out var parsed)) { System.Func<int> f = () => parsed; System.GC.KeepAlive(f); break; } } }",
        "UnsupportedCallable: captures state or nests a function"
    )]
    [TestCase(
        "public static class C { public static void M(string text) { if (int.TryParse(text, out var parsed)) { System.Func<int> f = () => parsed; System.GC.KeepAlive(f); } } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static void M(string text) { if (int.TryParse(text, out var parsed)) { System.Func<int> f = () => ++parsed; System.GC.KeepAlive(f); } } }",
        "UnsupportedCallable: captures state or nests a function"
    )]
    [TestCase(
        "public static class C { public static void M(int[] items) { foreach (var x in items) { System.Func<int> f = () => x; System.GC.KeepAlive(f); } } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static void M() { for (int i = 0; i < 3; i++) { System.Func<int> f = () => i; System.GC.KeepAlive(f); } } }",
        "UnsupportedCallable: captures state or nests a function"
    )]
    public void AuditBindsExpandedStableLambdaCaptures(string source, string expected, bool first = false)
    {
        ArgumentNullException.ThrowIfNull(source);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview), cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "StableLambdaAudit",
            [tree],
            TrustedPlatformAssemblyPaths.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var lambdas = tree.GetRoot(token).DescendantNodes().OfType<LambdaExpressionSyntax>();
        var lambda = first ? lambdas.First() : lambdas.Last();
        var labels = BlockerCensus.Blockers(compilation, lambda, token);

        Assert.That(labels, Is.EqualTo(new[] { expected }), string.Join(", ", labels));
    }

    [Test]
    public void AnIncompleteScanRetainsOnlyARefusalKnownToPrecedeExhaustion()
    {
        const string budget = "(lowering work budget exhausted)";
        const string unsupported = "var value = __refvalue(__makeref(x), int); ";
        var work = string.Concat(Enumerable.Repeat("x = x + 1; ", 1200));
        var token = TestContext.CurrentContext.CancellationToken;
        foreach (var body in new[] { unsupported + work, work + unsupported, string.Concat(Enumerable.Repeat(work, 4)) })
        {
            var (compilation, declaration) = Compile("public static class C { public static int M(int x) { " + body + "return x; } }");
            var labels = BlockerCensus.Blockers(compilation, declaration, token);
            Assert.That(
                labels,
                Is.EqualTo(
                    body.Contains(unsupported, StringComparison.Ordinal)
                        ? new[] { budget, "InvalidOperation: None of System_Int32" }
                        : new[] { budget }
                ),
                string.Join(", ", labels)
            );
        }
    }

    [Test]
    public void ForeachImplicitConversionIsNotReportedAsVariableDeclarator()
    {
        var (compilation, declaration) = Compile(
            """
            public readonly struct EagerIndex
            {
                private static readonly int Seed = System.Environment.TickCount;
                public static implicit operator EagerIndex(int value) => default;
            }
            public static class C
            {
                public static int M(System.Collections.Generic.IEnumerable<int?> values)
                {
                    foreach (EagerIndex? value in values)
                    {
                        if (value == null) return 1;
                    }
                    return 0;
                }
            }
            """
        );
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Does.Contain("UnsupportedType: conversion to nullable"), string.Join(" ; ", labels));
        Assert.That(labels, Does.Not.Contain("UnsupportedType: VariableDeclarator"), string.Join(" ; ", labels));
        Assert.That(labels, Does.Not.Contain("UnsupportedOperationKind: VariableDeclarator"), string.Join(" ; ", labels));
    }

    [Test]
    public void ForeachEnumeratorEffectIsNotReportedAsVariableDeclarator()
    {
        var (compilation, declaration) = Compile(
            """
            public static class C
            {
                public static int M(System.Collections.Generic.IEnumerable<int> values)
                {
                    foreach (var value in values)
                    {
                    }
                    return 0;
                }
            }
            """
        );
        var sites = BlockerCensus.EffectSites(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(
            sites.Any(static site => site.Contains("VariableDeclarator", StringComparison.Ordinal)),
            Is.False,
            string.Join(" ; ", sites)
        );
        Assert.That(
            sites.Any(static site => site.EndsWith("foreach enumerator", StringComparison.Ordinal)),
            Is.True,
            string.Join(" ; ", sites)
        );
    }

    [TestCase("public static int M(System.IDisposable resource) { using var held = resource; return 0; }", "using declaration dispose")]
    [TestCase("public static int M(System.IDisposable resource) { using (var held = resource) { return 0; } }", "using statement dispose")]
    public void UsingDisposeIsNotReportedAsVariableDeclarator(string member, string label)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile("public static class C { " + member + " }");
        var sites = BlockerCensus.EffectSites(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(
            sites.Any(static site => site.Contains("VariableDeclarator", StringComparison.Ordinal)),
            Is.False,
            string.Join(" ; ", sites)
        );
        Assert.That(sites.Any(site => site.EndsWith(label, StringComparison.Ordinal)), Is.True, string.Join(" ; ", sites));
    }

    [TestCase(
        """
        public static class D
        {
            private static readonly int Seed = System.Environment.ProcessorCount;
            public static int Leaf(int x) { return x + Seed; }
        }
        public static class C { public static int M(int[] a, object o) { return System.Math.Max(a[0], D.Leaf(o.GetHashCode())); } }
        """,
        "(callee type initializer)"
    )]
    public void SourceCallBlockersAreChargedToTheirRootCause(string source, string cause)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, declaration) = Compile(source);
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        var labels = BlockerCensus.Blockers(compilation, declaration, cancellationToken);

        Assert.That(labels.Single(), Does.Contain(": call source "), string.Join(" ; ", labels));
        Assert.That(BlockerCensus.RootCause(compilation, declaration, cancellationToken), Is.EqualTo(cause));
    }

    // The extension-block member's declaring type is the synthesized
    // extension type nested in Guard. Its admission is type-local, but the
    // call still takes Guard's explicit initializer unchecked: lowering is
    // exact with SourceInitializationEffectsComplete == false, so initializer
    // effects are modeled as unknown rather than hidden (verified against
    // the runtime, where the Guard constructor does run, and at Worker
    // level, where a claim that its effects are absent is Unknown).
    [TestCase("static Guard() { System.Console.WriteLine(); }", "(lowers exactly)")]
    [TestCase("public static readonly int Seed = System.Environment.ProcessorCount;", "(lowers exactly)")]
    [TestCase("public static readonly int Seed = 7;", "(lowers exactly)")]
    [TestCase("public const int Seed = 7;", "(lowers exactly)")]
    public void AnExtensionBlockMemberIsTaggedWithTheInitializerOfItsClass(string field, string label)
    {
        ArgumentNullException.ThrowIfNull(field);

        var (compilation, declaration) = Compile(
            "public static class Guard { "
                + field
                + " extension(string) { public static int Id(int x) { return x; } } }"
                + " public static class C { public static int M(int x) { return string.Id(x); } }",
            LanguageVersion.Preview
        );
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { label }), string.Join(" ; ", labels));
    }

    [TestCase(
        "public sealed class Box { public int N; } public static class E { extension(Box b) { public int Get() => b.N; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Box { public int N; } public static class E { extension(Box b) { public bool IsNull() { return b == null; } } }",
        "(lowers exactly)"
    )]
    [TestCase("public static class E { extension(string s) { public int Len(int x) { return s.Length + x; } } }", "(lowers exactly)")]
    [TestCase(
        "public static class E { extension(System.Collections.Generic.IEnumerable<int> xs) { public bool Has() => xs != null; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct Pt { public int X; } public static class E { extension(Pt p) { public int Get() => p.X; } }",
        "(lowers exactly)"
    )]
    [TestCase("public static class E { extension(int i) { public static int Id(int x) { return x; } } }", "(lowers exactly)")]
    [TestCase(
        "public struct Pt { public int X; } public static class E { extension(in Pt p) { public int Get() => p.X; } }",
        "UnsupportedOperationKind: ParameterReference of struct"
    )]
    [TestCase(
        "public static class E { extension<T>(System.Collections.Generic.IEnumerable<T> xs) { public bool Has() => xs != null; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public interface I<out T> { T Get(); } public static class E { extension<T>(I<T> source) { public T Read() => source.Get(); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class E { extension<T>(T value) where T : class { public bool Has() { return value != null; } } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class E { extension<T>(System.Collections.Generic.IEnumerable<T> xs) { public bool Is<U>(U other) => xs != null; } }",
        "(lowers exactly)"
    )]
    public void AnExtensionBlockReceiverIsAnInputOfItsMember(string source, string label)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, declaration) = Compile(source, LanguageVersion.Preview);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { label }), string.Join(" ; ", labels));
    }

    [TestCase(
        "public readonly struct Stamp(System.DateTime? ts) { public override string ToString() => ts?.ToString(\"o\") ?? \"none\"; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Restore((System.TimeSpan Timeout, System.TimeSpan Delay)? previous) { public static readonly System.Threading.AsyncLocal<(System.TimeSpan Timeout, System.TimeSpan Delay)?> Timing = new(); public void Dispose() => Timing.Value = previous; }",
        "(lowers exactly)"
    )]
    [TestCase("public sealed class Box(int? limit) { public int Read() => limit ?? 0; }", "(lowers exactly)")]
    [TestCase("public readonly struct Box(int? limit) { public int Read() => limit.GetValueOrDefault(); }", "(lowers exactly)")]
    [TestCase(
        "public sealed class Scope(bool? previous) { public static readonly System.Threading.AsyncLocal<bool?> Setting = new(); public void Dispose() => Setting.Value = previous; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Reader(byte[] data) { public int Position { get; set; } public byte Read() => data[Position++]; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Reader(byte[] data) { public System.ReadOnlySpan<byte> Read(int offset, int count) => System.MemoryExtensions.AsSpan(data, offset, count); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Detectors(params object[] items) { public bool Available() => System.Linq.Enumerable.Any(items, item => item != null); }",
        "(lowers exactly)"
    )]
    [TestCase("public sealed class Buffer(int[] values) { public void Set(int n) { values[0] = n; } }", "(lowers exactly)")]
    [TestCase(
        "public sealed class State(int period, double decay) { public double Rate(long age) => decay == 0 ? 0 : 1 - System.Math.Exp(-(decay * .1) * age / period); }",
        "(lowers exactly)"
    )]
    [TestCase("public readonly struct Box(float factor) { public float Read() => factor; }", "(lowers exactly)")]
    [TestCase("public sealed class Box(decimal factor) { public decimal Read() => factor; }", "(lowers exactly)")]
    [TestCase(
        "public sealed class StreamItem(System.Func<System.Threading.Tasks.Task<System.IO.Stream>> open, long? size) { public async System.Threading.Tasks.Task<long?> SaveAsync() { await using var stream = await open(); return size; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Dep { public int Value; } public struct Box(Dep dep) { public int Read() { return dep.Value; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Dep { public int Value; } public readonly struct Box(Dep dep) { public int Read() => dep.Value; }",
        "(lowers exactly)"
    )]
    [TestCase("public struct Box(string name) { public int Len() { return name.Length; } }", "(lowers exactly)")]
    [TestCase("public struct Box(int limit) { public int Clamp(int x) { return x < limit ? x : limit; } }", "(lowers exactly)")]
    [TestCase(
        "public struct Box<T>(System.Collections.Generic.IEnumerable<int> items, T value) { public bool Any() { return items != null; } }",
        "(lowers exactly)"
    )]
    [TestCase("public sealed class Box<T>(T value) { public T Get() => value; }", "(lowers exactly)")]
    [TestCase("public sealed class Box<T>(T value) { public bool Has() => value is not null; }", "(lowers exactly)")]
    [TestCase("public readonly struct Box<T>(T value) { public T Get() => value; }", "(lowers exactly)")]
    [TestCase(
        "public sealed class Box<T>(T value, System.Action<T> callback) { public void Run() => callback(value); }",
        "(lowers exactly)"
    )]
    [TestCase("public sealed class Box<T>(T value) where T : class { public bool Has() => value != null; }", "(lowers exactly)")]
    [TestCase(
        "public sealed class History<V>(long width, V zero) { private readonly System.Collections.Generic.Queue<V> values = new(); public V Delayed(V current) => width == 0 ? current : values.Count == width ? values.Peek() : zero; }",
        "(lowers exactly)"
    )]
    [TestCase("public sealed class Box(System.Func<int> source) { public int Call() { return source(); } }", "(lowers exactly)")]
    [TestCase("public sealed class Box(System.Action? action) { public void Run() { action?.Invoke(); } }", "(lowers exactly)")]
    [TestCase(
        "public readonly struct Box(System.Func<int, int> source) { public int Call(int x) { return source(x); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Box(System.Action action) { public void Reset() { action = null; } }",
        "UnsupportedOperationKind: SimpleAssignment of delegate to parameter"
    )]
    [TestCase(
        "public struct Box(int limit) { public void Bump() { limit++; } }",
        "UnsupportedOperationKind: Increment of System_Int32 to parameter"
    )]
    [TestCase(
        "public sealed class Dep { } public struct Box(Dep dep) { public void Reset() { dep = null; } }",
        "UnsupportedOperationKind: SimpleAssignment of class to parameter"
    )]
    [TestCase(
        "public struct Pt { public int X; } public struct Box(Pt point) { public int Read() { return point.X; } }",
        "(lowers exactly)"
    )]
    public void AStructPrimaryConstructorParameterIsReadAsAnUnconstrainedValue(string source, string label)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, declaration) = Compile(source, LanguageVersion.Preview);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { label }), string.Join(" ; ", labels));
    }

    [Test]
    public void AwaitedStructCallsKeepTheResultOfAGenericTask()
    {
        var (compilation, declaration) = Compile(
            """
            using System;
            using System.Threading.Tasks;
            public readonly record struct Item<T>(T Value)
            {
                public async Task<U> Transform<U>(Func<T, Task<U>> callback) => await callback(Value);
            }
            public static class Pipeline
            {
                public static async Task<U> Run<T,U>(Task<Item<T>> input, Func<T,Task<U>> callback)
                {
                    var item = await input.ConfigureAwait(false);
                    return await item.Transform(callback).ConfigureAwait(false);
                }
            }
            """
        );
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);
        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("public struct S { public int N; public async System.Threading.Tasks.Task<int> T() { N++; return N; } }", "(lowers exactly)")]
    [TestCase(
        "public struct S { public int N; public async System.Threading.Tasks.ValueTask<int> T() { await System.Threading.Tasks.ValueTask.CompletedTask; return ++N; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public readonly struct S { public readonly int N; public async System.Threading.Tasks.Task<int> T() => N; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct S<T> { public T N; public async System.Threading.Tasks.Task Run() { await System.Threading.Tasks.Task.CompletedTask; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public readonly struct S<T> { public readonly int N; public async System.Threading.Tasks.ValueTask<int> Read() => N; }",
        "(lowers exactly)"
    )]
    [TestCase(
        """
        using System;
        using System.Threading.Tasks;
        public readonly record struct Result<T>(bool IsSuccess, T Value, Exception Error)
        {
            public async Task Handle(Func<T, Task> consume, Func<Exception, Task> fail)
            {
                if (IsSuccess)
                    await consume(Value).ConfigureAwait(false);
                else
                    await fail(Error).ConfigureAwait(false);
            }
        }
        """,
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct S : System.IAsyncDisposable { int n; async System.Threading.Tasks.ValueTask System.IAsyncDisposable.DisposeAsync() { n++; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct S { public int N; public async void Fire() { await System.Threading.Tasks.Task.CompletedTask; ++N; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct S : System.IAsyncDisposable { int n; [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))] async System.Threading.Tasks.ValueTask System.IAsyncDisposable.DisposeAsync() { n++; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct S { [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.AsyncTaskMethodBuilder))] public async System.Threading.Tasks.Task Run() { } }",
        "(lowers exactly)"
    )]
    [TestCase(
        """
        using System;
        using System.Threading.Tasks;
        public readonly record struct Result<T>(T Value)
        {
            public async Task<Result<T>> Inspect(Func<T, Task> inspect)
            {
                await inspect(Value).ConfigureAwait(false);
                return this;
            }
        }
        """,
        "(lowers exactly)"
    )]
    public void AsyncStructMembersUseTheirStateMachineReceiver(string source, string label)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, declaration) = Compile(source);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { label }), string.Join(" ; ", labels));
    }

    [TestCase(
        "public struct S { public void Run() { async System.Threading.Tasks.Task Core() { await System.Threading.Tasks.Task.CompletedTask; } _ = Core(); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct S { public void Run() { async void Core() { await System.Threading.Tasks.Task.CompletedTask; } Core(); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public ref struct S { public void Run() { async System.Threading.Tasks.Task Core() { await System.Threading.Tasks.Task.CompletedTask; } _ = Core(); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct S { public void Run() { async System.Threading.Tasks.Task<int[][]> Core() { await System.Threading.Tasks.Task.CompletedTask; return null!; } _ = Core(); } }",
        "(lowers exactly)"
    )]
    public void AsyncLocalFunctionsInsideStructsLowerExactly(string source, string label)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, _) = Compile(source);
        var local = compilation
            .SyntaxTrees.Single()
            .GetRoot(TestContext.CurrentContext.CancellationToken)
            .DescendantNodes()
            .OfType<LocalFunctionStatementSyntax>()
            .Single();
        var labels = BlockerCensus.Blockers(compilation, local, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { label }), string.Join(" ; ", labels));
    }

    [TestCase(
        "public struct S { public System.Func<System.Threading.Tasks.Task> Make() => async () => { await System.Threading.Tasks.Task.CompletedTask; }; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct S { public System.Action Make() => async () => { await System.Threading.Tasks.Task.CompletedTask; }; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct S { public System.Func<System.Threading.Tasks.Task<int[][]>> Make() => async () => { await System.Threading.Tasks.Task.CompletedTask; return null!; }; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public ref struct S { public System.Func<System.Threading.Tasks.Task> Make() => async () => { await System.Threading.Tasks.Task.CompletedTask; }; }",
        "(lowers exactly)"
    )]
    public void AsyncAnonymousFunctionsInsideStructsLowerExactly(string source, string label)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, _) = Compile(source);
        var lambda = compilation
            .SyntaxTrees.Single()
            .GetRoot(TestContext.CurrentContext.CancellationToken)
            .DescendantNodes()
            .OfType<AnonymousFunctionExpressionSyntax>()
            .Single();
        var labels = BlockerCensus.Blockers(compilation, lambda, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { label }), string.Join(" ; ", labels));
    }

    [TestCase(
        "public interface IReader { System.Threading.Tasks.Task<int[][]> ReadAsync(); } public sealed class Reader : IReader { async System.Threading.Tasks.Task<int[][]> IReader.ReadAsync() { await System.Threading.Tasks.Task.CompletedTask; return null!; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public interface IReader { System.Threading.Tasks.Task<int[][][]> ReadAsync(); } public sealed class Reader : IReader { async System.Threading.Tasks.Task<int[][][]> IReader.ReadAsync() { await System.Threading.Tasks.Task.CompletedTask; return null!; } }",
        "(lowers exactly)"
    )]
    public void ExplicitInterfaceAsyncJaggedResultsMatchOrdinaryBoundary(string source, string label)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, declaration) = Compile(source);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { label }), string.Join(" ; ", labels));
    }

    [TestCase(
        "public sealed class C { public async System.Collections.Generic.IAsyncEnumerable<int> T(int n) { await System.Threading.Tasks.Task.Yield(); yield return n; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static async System.Collections.Generic.IAsyncEnumerator<int> T() { yield return 1; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static async System.Collections.Generic.IAsyncEnumerable<int> T(int n, [System.Runtime.CompilerServices.EnumeratorCancellation] System.Threading.CancellationToken token = default) { yield return n; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static async System.Collections.Generic.IAsyncEnumerable<T> T<T>(this System.Collections.Generic.IAsyncEnumerable<T> source, System.Func<T, bool> predicate) { await foreach (var x in source) { if (predicate(x)) { yield return x; } } } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct S { public int N; public async System.Collections.Generic.IAsyncEnumerable<int> T() { yield return N; } }",
        "(lowers exactly)"
    )]
    public void AnAsyncIteratorLowersAsTheCreationOfItsObject(string source, string label)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, declaration) = Compile(source, LanguageVersion.Preview);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { label }), string.Join(" ; ", labels));
    }

    [TestCase(
        "public static class C { static int F(int x) => x; static int G(System.Func<int,int> f) => f(1); public static int T() => G(F); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class U { public static int F(int x) => x; } public static class C { static int G(System.Func<int,int> f) => f(1); public static int T() => G(U.F); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { static int F(int x) => x; public static int T(int[] a) { return System.Linq.Enumerable.Count(System.Linq.Enumerable.Select(a, F)); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { static int F(int x) => x; public static int T() { System.Func<int,int> f = F; return f == null ? 0 : 1; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { static readonly object O = new object(); static int F(int x) => x; static int G(System.Func<int,int> f) => f(1); public static int T() => G(F); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class C { int F(int x) => x; static int G(System.Func<int,int> f) => f(1); public int T() => G(F); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class C { int F(int x) => x; static int G(System.Func<int,int> f) => f(1); public int T() => G(this.F); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class C { public virtual int F(int x) => x; static int G(System.Func<int,int> f) => f(1); public int T() => G(F); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct C { int F(int x) => x; static int G(System.Func<int,int> f) => f(1); public int T() => G(F); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class C { public int F(int x) => x; static int G(System.Func<int,int> f) => f(1); public static int T(C c) => G(c.F); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { static int F<T>(T x) => 1; static int G(System.Func<int,int> f) => f(1); public static int T() => G(F); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { static int G(System.Func<int,int> f) => f(1); public static int T() => G(System.Math.Abs); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class C<T> { static int F(int x) => x; static int G(System.Func<int,int> f) => f(1); public static int M() => G(F); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { static int G(System.Func<int,int> f) => f(1); public static int T() { int Local(int y) => y; return G(Local); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { static int G(System.Func<int,int> f) => f(1); public static int T(object o) { int Local(int y) => o == null ? y : 0; return G(Local); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { static int G(System.Func<int,int> f) => f(1); public static int T() { static int Local(int y) => y; return G(Local); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { static int X = Init(); static int Init() { System.Console.WriteLine(); return 1; } static int F(int x) => x; static int G(System.Func<int,int> f) => f(1); public static int T() => G(F); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { static int Len(object o) => 1; static int G<U>(System.Func<U,int> f) => 1; public static int T<U>() where U : class => G<U>(Len); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { static int Len(object[] o) => 1; static int G<U>(System.Func<U[],int> f) => 1; public static int T<U>() where U : class => G<U>(Len); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public interface IOp<T> { static abstract int Apply(int x); } public static class C { static int G(System.Func<int,int> f) => f(1); public static int T<T>() where T : IOp<T> => G(T.Apply); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static int Ext(this string s) => 1; static int G(System.Func<int> f) => f(); public static int T(string s) => G(s.Ext); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static int Ext(this string s) => 1; static int G(System.Func<int> f) => f(); public static int T(string s) => G((s ?? string.Empty).Ext); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { static void G(System.Action f) => f(); public static void T(System.Action d) => G(d.Invoke); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { static double G(System.Func<double, double> f) => f(1.0); public static double T() => G(System.Math.Sin); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "using System.Linq; public static class C { static int G(System.Func<int> f) => f(); public static int T(int[] items) => G(items.Count); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { static void G(System.Action f) => f(); public static async System.Threading.Tasks.Task<int> T(string s) { G(() => System.GC.KeepAlive(s)); await System.Threading.Tasks.Task.Yield(); return s.Length; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { static int G(System.Func<int, int> f) => f(1); public static int T() { int Helper(int x) => x + 1; return G(y => Helper(y)); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { static void G(System.Action f) => f(); public static object T(object item) { object found = null; G(() => { found = item; }); return found; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class C { public static int Ext(this string s) => 1; static int G(System.Func<string,int> f) => f(null); public static int T() => G(Ext); }",
        "(lowers exactly)"
    )]
    public void AStaticMethodGroupConvertsToAnUnknownDelegateReference(string source, string label)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, declaration) = Compile(source, LanguageVersion.Preview);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { label }), string.Join(" ; ", labels));
    }

    [TestCase(
        "public static class Shared { public static volatile int Flag; } public class K { public static readonly int Seed = System.Environment.ProcessorCount; static int Leaf(ref int x, ref int y) { x = 1; return y; } public static int M(int a) { return Leaf(ref a, ref Shared.Flag); } }",
        "UnsupportedOperationKind: call source class static ref/out [same-type]"
    )]
    [TestCase(
        "public static class Shared { public static volatile int Flag; } public class Outer { public static readonly int Seed = System.Environment.ProcessorCount; public static int Leaf(ref int x, ref int y) { x = 1; return y; } public class Inner { public static int M(int a) { return Leaf(ref a, ref Shared.Flag); } } }",
        "UnsupportedOperationKind: call source class static ref/out [type-initializer] [same-type]"
    )]
    [TestCase(
        "public static class Shared { public static volatile int Flag; } public class Outer { public static readonly int Seed = System.Environment.ProcessorCount; public class Inner { public static int Leaf(ref int x, ref int y) { x = 1; return y; } public static int M(int a) { return Leaf(ref a, ref Shared.Flag); } } }",
        "UnsupportedOperationKind: call source class static ref/out [same-type]"
    )]
    [TestCase(
        "public static class Shared { public static volatile int Flag; } public class Outer { public static readonly int Seed = System.Environment.ProcessorCount; public class Inner { public static int Leaf(ref int x, ref int y) { x = 1; return y; } } public static int M(int a) { return Inner.Leaf(ref a, ref Shared.Flag); } }",
        "UnsupportedOperationKind: call source class static ref/out [type-initializer]"
    )]
    public void ATypeInitializerIsNamedOnlyWhereTheVerifierChecksIt(string source, string label)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, declaration) = Compile(source);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(new[] { label }), string.Join(" ; ", labels));
    }

    private static (CSharpCompilation Compilation, MethodDeclarationSyntax Declaration) Compile(string source)
    {
        return Compile(source, LanguageVersion.Default);
    }

    private static (CSharpCompilation Compilation, MethodDeclarationSyntax Declaration) Compile(
        string source,
        LanguageVersion languageVersion
    )
    {
        ArgumentNullException.ThrowIfNull(source);
        var compilation = CSharpCompilation.Create(
            "census",
            [
                CSharpSyntaxTree.ParseText(
                    source,
                    new CSharpParseOptions(languageVersion),
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            ],
            TrustedPlatformAssemblyPaths.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        var declaration = compilation
            .SyntaxTrees[0]
            .GetRoot(TestContext.CurrentContext.CancellationToken)
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Last();
        return (compilation, declaration);
    }

    [TestCase("public static string M(string s) => s!;")]
    [TestCase("public static string M(string? s) => (s!);")]
    [TestCase("public static int M(string? s) => checked((s!).Length)!;")]
    public void WrappedExpressionBodiesLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile("public static class C { " + member + " }");
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void AwaitedGenericTupleCanWidenAResponseToItsBaseType()
    {
        var (compilation, declaration) = Compile(
            """
            using System;
            using System.Threading.Tasks;
            public class Model { }
            public sealed class Response : Model { }
            public class Wrapper
            {
                private async Task<(T Result, string Error)> Try<T>(Func<Task<T>> get, bool report = true)
                {
                    try { return (await get(), default); }
                    catch (Exception error) { return (default, error.Message); }
                }
                public async Task<(Model Value, string Error)> Get(Task<Response> source)
                {
                    return await Try(async () => await source);
                }
            }
            """
        );
        CompilationAssert.NoErrors(compilation);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void ExplicitDelegateCopiesCanWrapAnAsyncCallback()
    {
        var (compilation, declaration) = Compile(
            "public static class C { public static void Pass(System.AsyncCallback input) { "
                + "System.GC.KeepAlive(new System.AsyncCallback(input)); } }"
        );
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void AwaitedLocalResponseCanFollowAMissingValue()
    {
        var (compilation, declaration) = Compile(
            """
            using System.Threading.Tasks;
            public sealed class Response
            {
                public string Content { get; set; }
                public static async Task<Response> Get(Response existing, string[] parts)
                {
                    return existing ?? await Read().ConfigureAwait(false);
                    async Task<Response> Read()
                    {
                        await Task.Yield();
                        return new Response { Content = parts[0] };
                    }
                }
            }
            """
        );
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void AValueCopyAfterAnAsyncDelegateArgumentPrecedesItsInvocation()
    {
        var (compilation, declaration) = Compile(
            """
            using System;
            using System.Threading.Tasks;
            public struct Counter { public int Value; public void Bump() { Value++; } }
            public static class C
            {
                static Task Run(Func<Task> action, Counter copy) => action();
                public static async Task M(Counter counter)
                {
                    await Run(async () => { await Task.Yield(); counter.Bump(); }, counter);
                }
            }
            """
        );
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void AsyncExtensionBlocksCanAwaitAGenericOverload()
    {
        var (compilation, declaration) = Compile(
            """
            using System;
            using System.Collections.Generic;
            using System.Threading.Tasks;
            public static class Extensions
            {
                extension<T>(IAsyncEnumerable<T> source)
                {
                    public async ValueTask<U> ReadAsync<U>(Func<T, int, ValueTask<U>> read)
                    {
                        await Task.Yield();
                        return default(U);
                    }
                    public async ValueTask<U> ReadAsync<U>(Func<T, U> read) =>
                        await source.ReadAsync((item, _) => new ValueTask<U>(read(item))).ConfigureAwait(false);
                }
            }
            """,
            LanguageVersion.Preview
        );
        CompilationAssert.NoErrors(compilation);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void AwaitedLocalReadsAnInitializedReferenceLocal()
    {
        var (compilation, declaration) = Compile(
            """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            public sealed class Response
            {
                public string Value { get; set; }
                public static async Task<IReadOnlyList<Response>> Get(string[] input)
                {
                    var items = input;
                    return await Read().ConfigureAwait(false);
                    async Task<IReadOnlyList<Response>> Read()
                    {
                        await Task.Yield();
                        return new[] { new Response { Value = items[0] } };
                    }
                }
            }
            """
        );
        CompilationAssert.NoErrors(compilation);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void AwaitedLocalReadsValueBindingsUpdatedInItsCaller()
    {
        var (compilation, declaration) = Compile(
            """
            using System.Threading.Tasks;
            public sealed class Result
            {
                public int Value { get; set; }
                private static void Advance(ref int position) => position++;
                public static async ValueTask<Result[]> Get(int position)
                {
                    Advance(ref position);
                    int offset = 1;
                    return await Read().ConfigureAwait(false);
                    async ValueTask<Result[]> Read()
                    {
                        await Task.Yield();
                        return new[] { new Result { Value = position + offset } };
                    }
                }
            }
            """
        );
        CompilationAssert.NoErrors(compilation);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void FirstAwaitCanCallAFactoryReadingAnImplicitlyInitializedField()
    {
        var (compilation, declaration) = Compile(
            """
            using System;
            using System.Threading.Tasks;
            public enum Mode { Normal, Special }
            public static class Factory
            {
                private static readonly Guid Id = new Guid("b7729a58-aa8c-436e-81b2-d481950c71ff");
                public static async Task<object> Create(uint key, Mode mode)
                {
                    await Task.Yield();
                    return new { Id, key, mode };
                }
            }
            public sealed class Wrapper
            {
                public static async Task<object> Get(uint key, Mode mode)
                {
                    var value = await Factory.Create(key, mode).ConfigureAwait(false);
                    return value;
                }
            }
            """
        );
        CompilationAssert.NoErrors(compilation);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void AwaitedFactoryCanHaveAnUnrelatedStaticInitializer()
    {
        var (compilation, declaration) = Compile(
            """
            using System;
            using System.Threading.Tasks;
            public static class Helpers
            {
                private static readonly int Delay = Environment.TickCount;
                public static async ValueTask<T> Create<T>(Func<T> factory) where T : class
                {
                    await Task.Yield();
                    T result = null;
                    Refresh();
                    return result;

                    void Refresh() { result = factory(); }
                }
            }
            public interface IFactory { ValueTask<object> Create(); }
            public sealed class Factory : IFactory
            {
                private object Build() => new object();
                async ValueTask<object> IFactory.Create() => await Helpers.Create(Build).ConfigureAwait(false);
            }
            """
        );
        CompilationAssert.NoErrors(compilation);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("class C { ~C() { } }", "(lowers exactly)")]
    [TestCase("class B { } class C : B { int value; ~C() => value = 1; }", "(lowers exactly)")]
    [TestCase("class C { ~C() { throw new System.Exception(); } }", "(lowers exactly)")]
    [TestCase("class C { int value; ~C() { var saved = value; value = __refvalue(__makeref(saved), int); } }", "InvalidOperation")]
    [TestCase(
        "class B { static int value; ~B() { value = 1; } } class I : B { } class C : I { ~C() { } }",
        "(lowers exactly)"
    )]
    [TestCase("class C : System.IO.MemoryStream { ~C() { } }", "(lowers exactly)")]
    [TestCase("class B { protected new virtual void Finalize() { } } class C : B { ~C() { } }", "(lowers exactly)")]
    public async Task DestructorCensusAccountsForImplicitBaseFinalization(string source, string label)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "FinalizerCensus",
            [tree],
            TrustedPlatformAssemblyPaths.References.Append(
                MetadataReference.CreateFromFile(typeof(SharpProof.Attributes.Contract).Assembly.Location)
            ),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var finalizer = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<DestructorDeclarationSyntax>()
            .Single(static syntax => syntax.Identifier.ValueText == "C");

        Assert.That(
            compilation.GetDiagnostics(token).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
            Is.Empty
        );
        Assert.That(BlockerCensus.NonCallableKind(finalizer), Is.EqualTo("destructor"));

        var labels = BlockerCensus.Blockers(compilation, finalizer, token);

        Assert.That(labels, Has.Some.StartsWith(label));
    }

    [TestCase(
        "public static System.TimeSpan Seconds(double s) => System.TimeSpan.FromSeconds(s); public static System.TimeSpan M(int s) { return Seconds((double)s); }"
    )]
    [TestCase("public static decimal M(long x) { return x; }")]
    [TestCase("public sealed class Box { public double Value; } public static void M(Box b, int v) { b.Value = v; }")]
    public void FloatingValuesLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile("public static class C { " + member + " }");
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("double total = 0; for (int i = 0; i < Count; i++) total += this[i]; return total;", "(lowers exactly)")]
    [TestCase("return this[0] + this[1];", "(lowers exactly)")]
    [TestCase("return this[^1];", "UnsupportedOperationKind: InlineArrayAccess of System_Double")]
    [TestCase("this[0] = 1; return 0;", "UnsupportedOperationKind: SimpleAssignment of System_Double to InlineArrayAccess")]
    public void InlineArrayAccessorReadsFloatingPointElements(string body, string label)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(label);

        var (compilation, declaration) = Compile(
            """
            using System.Runtime.CompilerServices;
            public static class C
            {
                private const int Count = 6;
                [InlineArray(Count)]
                public struct Samples
                {
                    private double first;
                    public double Total { get {
            """
                + body
                + " } } public static void Marker() { } } }",
            LanguageVersion.CSharp12
        );
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var getter = declaration.Parent!.DescendantNodes().OfType<AccessorDeclarationSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, getter, token);

        Assert.That(labels, Is.EqualTo(new[] { label }), string.Join(" ; ", labels));
    }

    [TestCase("public static class C { static C() { } }", "(lowers exactly)")]
    [TestCase("public struct C { static C() => System.Console.WriteLine(1); }", "(lowers exactly)")]
    [TestCase("public class C { public const int N = 1; public int Value = N; static C() { } }", "(lowers exactly)")]
    [TestCase("public class C { private static int value; static C() { value = 42; } }", "(lowers exactly)")]
    [TestCase("public static class C { private static readonly object Value; static C() { Value = new object(); } }", "(lowers exactly)")]
    [TestCase("public static class C { private static readonly int[] Values; static C() { Values = new int[2]; } }", "(lowers exactly)")]
    [TestCase(
        "public static class C<T> { internal static readonly System.Collections.Generic.IEnumerable<T> Value; "
            + "static C() { Value = Lookup.Get(typeof(T)) as System.Collections.Generic.IEnumerable<T>; } } "
            + "public static class Lookup { public static object Get(System.Type type) => null; }",
        "(lowers exactly)"
    )]
    [TestCase("public class C { public static int Value = 1; static C() { } }", "(lowers exactly)")]
    [TestCase("public class C { public static int Value { get; } = 1; static C() { } }", "(lowers exactly)")]
    [TestCase("public class C<T> { static readonly object Lock = new(); static C() { } }", "(lowers exactly)")]
    [TestCase("public class C { static readonly int X = 1, Y = X + 2; static C() { } }", "(lowers exactly)")]
    [TestCase(
        "public class C { public static event System.Action Handler = delegate { }; static C() { } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public partial class C { static C() { } } public partial class C { private static int x = 3; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public partial class C { static C() { } public static partial int X { get; } "
            + "public static partial int X { get => field; } = 1; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public partial class C { private static int a = 1; static C() { } } public partial class C { private static int b = 2; }",
        "(lowers exactly)"
    )]
    public async Task StaticConstructorsRequireTheEntireInitializerBody(string source, string expected)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(expected);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "census",
            [tree],
            TrustedPlatformAssemblyPaths.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var declaration = (await tree.GetRootAsync(token)).DescendantNodes().OfType<ConstructorDeclarationSyntax>().Single();

        Assert.That(BlockerCensus.Blockers(compilation, declaration, token), Is.EqualTo(new[] { expected }));
    }

    [TestCase(
        """
        public struct Duration
        {
            public static readonly Duration Zero = new Duration();
            public int Months { get; private set; }
            public int Days { get; private set; }
            public long Nanoseconds { get; private set; }
            public Duration(int months, int days, long nanoseconds) : this()
            {
                Months = months;
                Days = days;
                Nanoseconds = nanoseconds;
            }
        }
        """
    )]
    [TestCase(
        """
        public readonly struct ReaderContext
        {
            public object Reader { get; }
            public bool IsBigTiff { get; }
            private readonly System.Collections.Generic.HashSet<Identity> visited = [];
            public ReaderContext(object reader, bool isBigTiff) : this()
            {
                Reader = reader;
                IsBigTiff = isBigTiff;
            }
        }
        public readonly struct Identity { public int Offset { get; } }
        """
    )]
    public async Task StructConstructorsChainingToTheirImplicitDefaultLowerExactly(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "census",
            [tree],
            TrustedPlatformAssemblyPaths.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        Assert.That(
            compilation.GetDiagnostics(token).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
            Is.Empty
        );

        var declaration = (await tree.GetRootAsync(token)).DescendantNodes().OfType<ConstructorDeclarationSyntax>().Single();

        Assert.That(BlockerCensus.Blockers(compilation, declaration, token), Is.EqualTo(ExactRow));
    }

    [TestCase("public sealed class Derived : System.EventArgs { public Derived() { } }")]
    [TestCase("""
        public class Derived : System.Exception
        {
            public Derived() : base() { }
            public Derived(string message) : base(message) { }
            public Derived(string message, System.Exception inner) : base(message, inner) { }
            protected Derived(System.Runtime.Serialization.SerializationInfo info, System.Runtime.Serialization.StreamingContext context)
                : base(info, context) { }
        }
        """)]
    [TestCase("public class Derived : System.Collections.Generic.List<int> { public Derived(int n) : base(n) { } }")]
    [TestCase("public class Derived : System.EventArgs { private int n = 1; public Derived() : this(2) { } private Derived(int m) { n = m; } }")]
    [TestCase("public class Parent : System.EventArgs { public Parent() { } } public class Derived : Parent { public Derived() { } }")]
    public void ConstructorsWithAnExternalBaseRetainTheBaseCall(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var compilation = CSharpCompilation.Create(
            "derived",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.CurrentContext.CancellationToken)],
            TrustedPlatformAssemblyPaths.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var constructors = BlockerCensus.NonMethodEntries(compilation, TestContext.CurrentContext.CancellationToken)
            .Where(static entry => entry.Kind == "constructor").ToArray();

        Assert.That(constructors, Is.Not.Empty);
        foreach (var constructor in constructors)
        {
            Assert.That(constructor.Labels, Is.EqualTo(ExactRow), string.Join(", ", constructor.Labels));
        }
    }

    [Test]
    public void NonMethodCallablesAreClassifiedOrNamedAsRefused()
    {
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        const string source = """
            public sealed class Box
            {
                public int N;
                public Box(int n) { N = n; }
                public int Twice { get { return N * 2; } }
                public int Auto { get; set; }
                public int Next => N + 1;
                public int this[int i] => N + i;
                public System.Func<int, int> Free() => y => y + 1;
                public System.Func<int, int> Anonymous() => delegate (int y) { return y; };
                public System.Func<int, Box> Initialized() => y => new Box(y) { N = y };
                public System.Func<int, int> Add() => y => y + N;
                public System.Action<int> Set() => delegate (int y) { this.N = y; };
                public System.Func<int, int> Mixed(int k) => y => N + k + y;
                public System.Func<int, int> Captured(int k) => y => y + k;
                public System.Linq.Expressions.Expression<System.Func<int, int>> Tree() => y => y + 1;
                public System.Func<System.Threading.Tasks.Task<int>> Later() => async () => 1;
                public System.Action Fire() => async () => { await System.Threading.Tasks.Task.Yield(); };
                public System.Func<System.Threading.Tasks.Task> Wait() => async delegate { await System.Threading.Tasks.Task.CompletedTask; };
                public System.Func<System.Threading.Tasks.Task<int>> Capture(int k) => async () => k;
                public delegate void Change(ref int value);
                public Change Writer() => (ref int value) => value++;
                public delegate bool Sample(ref System.ArraySegment<byte> options);
                public Sample Read() => (ref System.ArraySegment<byte> options) => true;
                public delegate void Create(out System.DateTime value);
                public Create Factory() => (out System.DateTime value) => value = default;
            }
            public interface IBox { int Size { get; } }
            public sealed class Initial { private int n = 1; public Initial() { n++; } }
            public sealed class Derived : System.EventArgs { public Derived() { } }
            public class Base { protected int value = 1; protected Base() { value++; } }
            public sealed class Child : Base { public Child() { value++; } }
            public sealed class InitializedChild : Base
            {
                private int field = 1;
                public InitializedChild() : this(2) { field++; }
                public InitializedChild(int n) { field = n; }
            }
            public sealed class Chained { public Chained(int n) { } public Chained() : this(1) { } }
            public readonly struct Value { private readonly int n; public Value(int n) { this.n = n; } public Value() : this(1) { } }
            """;
        var compilation = CSharpCompilation.Create(
            "census",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: cancellationToken)],
            TrustedPlatformAssemblyPaths.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );

        var entries = BlockerCensus
            .NonMethodEntries(compilation, cancellationToken)
            .Select(static entry => entry.Kind + " = " + string.Join(" ; ", entry.Labels))
            .ToArray();

        Assert.That(entries, Is.EqualTo(NonMethodRows), string.Join(Environment.NewLine, entries));
    }

    [TestCase("in")]
    [TestCase("ref readonly")]
    public void LambdaReadsStructByReadOnlyReference(string modifier)
    {
        var source = $$"""
            public struct Cell { public int Value; }
            public delegate int Reader({{modifier}} Cell cell);
            public static class C
            {
                public static Reader M() => ({{modifier}} Cell cell) => cell.Value;
            }
            """;
        var (compilation, declaration) = Compile(source);
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var lambda = declaration.DescendantNodes().OfType<ParenthesizedLambdaExpressionSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, lambda, token);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void LambdaPassesItsOwnValueParameterByReference()
    {
        const string source = """
            public struct Input { public int Number; }
            public class C
            {
                private static void Process(ref Input value) => value.Number++;
                public static System.Action<Input> Create() => value => Process(ref value);
            }
            """;
        var (compilation, declaration) = Compile(source);
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var lambda = declaration.DescendantNodes().OfType<SimpleLambdaExpressionSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, lambda, token);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void LambdaForwardsCallerStateToAnInterface()
    {
        const string source = """
            public ref struct State { public int Count; }
            public delegate void Writer<T>(ref State state, T item);
            public interface ISink { void Write(ref State state, object item); }
            public static class C
            {
                public static Writer<T> Create<T>(ISink sink) =>
                    (ref State state, T item) => sink.Write(ref state, item);
            }
            """;
        var (compilation, declaration) = Compile(source);
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var lambda = declaration.DescendantNodes().OfType<ParenthesizedLambdaExpressionSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, lambda, token);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void SelectLambdaUsesSourceConversionToDouble()
    {
        const string source = """
            using System.Linq;
            public sealed class Reply
            {
                private double? number;
                public static implicit operator double(Reply value) =>
                    value.number ?? throw new System.InvalidCastException();
                public static double[] Convert(Reply[] entries) => entries.Select(d => (double)d).ToArray();
            }
            """;
        var (compilation, declaration) = Compile(source);
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var lambda = declaration.DescendantNodes().OfType<SimpleLambdaExpressionSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, lambda, token);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("s => new[] { \"--set\", s.Title }")]
    [TestCase("s => new[] { s.Display?.Title, s.Display?.Description, s.ScopeDisplay?.Title, s.ScopeDisplay?.Description }")]
    public void SelectManyLambdaReturnsItsFreshStringArrayAsAnEnumerable(string lambdaSource)
    {
        ArgumentNullException.ThrowIfNull(lambdaSource);

        var source = $$"""
            using System.Linq;
            public class Display
            {
                public string Title { get; set; }
                public string Description { get; set; }
            }
            public class Policy
            {
                public string Title { get; set; }
                public Display Display { get; set; }
                public Display ScopeDisplay { get; set; }
            }
            public static class C
            {
                public static string[] M(Policy[] data) => data.SelectMany({{lambdaSource}}).ToArray();
            }
            """;
        var (compilation, declaration) = Compile(source);
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var lambda = declaration.DescendantNodes().OfType<SimpleLambdaExpressionSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, lambda, token);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("states.SelectMany(s => new[] { s.Entry, s.Exit })")]
    [TestCase("keys.SelectMany(k => new[] { new Request(k, 1), new Request(k, 2) })")]
    public void SelectManyLambdaReturnsItsFreshReferenceArrayAsAnEnumerable(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var source = $$"""
            using System.Linq;
            public interface IActivity { }
            public class State
            {
                public IActivity Entry { get; set; }
                public IActivity Exit { get; set; }
            }
            public class Request
            {
                public Request(int key, int number) { }
            }
            public static class C
            {
                public static object M(State[] states, int[] keys) => {{expression}};
            }
            """;
        var (compilation, declaration) = Compile(source);
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var lambda = declaration.DescendantNodes().OfType<SimpleLambdaExpressionSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, lambda, token);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void SelectManyLambdaReturnsFreshEncodedByteRows()
    {
        const string source = """
            using System.Linq;
            using System.Text;
            public static class C
            {
                public static byte[][] M(string[] names) =>
                    names.SelectMany(n => new[] { Encoding.ASCII.GetBytes(n), Encoding.Unicode.GetBytes(n) }).ToArray();
            }
            """;
        var (compilation, declaration) = Compile(source);
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var lambda = declaration.DescendantNodes().OfType<SimpleLambdaExpressionSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, lambda, token);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void SelectManyLambdaReturnsItsFreshByteArrayAsAnEnumerable()
    {
        const string source = """
            using System.Linq;
            public static class C
            {
                public static byte[] M(byte[] data) => data.SelectMany(b => new byte[] { b, 0 }).ToArray();
            }
            """;
        var (compilation, declaration) = Compile(source);
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var lambda = declaration.DescendantNodes().OfType<SimpleLambdaExpressionSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, lambda, token);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("new[] { 1, 2, 4, 8 }")]
    [TestCase("new[] { -10, 0, 10 }")]
    public void LambdaEnumeratesItsFreshScalarArray(string sourceArray)
    {
        ArgumentNullException.ThrowIfNull(sourceArray);

        var (compilation, declaration) = Compile(
            "public class Column { public void Add(int value) { } "
                + "public static System.Action<Column> Draw() => column => { foreach (var value in "
                + sourceArray
                + ") column.Add(value); }; }"
        );
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var lambda = declaration.DescendantNodes().OfType<SimpleLambdaExpressionSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, lambda, token);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase(
        "public static partial class C { private static partial int Generated(); private static partial int Generated() => 1; public static int M() => Generated(); }"
    )]
    [TestCase(
        "public static partial class C { private static partial int Check(int n); private static partial int Check(int n) => n; public static int M() => Check(1); }"
    )]
    public void ImplementedPartialMethodsLowerExactly(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, declaration) = Compile(source);
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var labels = BlockerCensus.Blockers(compilation, declaration, token);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("public abstract class C { public abstract void M(); }")]
    [TestCase("public interface I { void M(ref int x, out int y); }")]
    [TestCase("public interface I { ref int M(); }")]
    [TestCase("public abstract class C { public abstract int[][] M(out int x); }")]
    [TestCase("public static class C { public static extern void M(int[][] values); }")]
    public void BodylessDeclarationIsNamedAsSuch(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, declaration) = Compile(source);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Does.Contain("ContractBinding: UnsupportedTarget: declaration has no body"), string.Join(" ; ", labels));
    }

    [TestCase("public static class C { static int F; public static ref readonly int M() => ref F; }", true)]
    [TestCase("public sealed class C { readonly int F; public ref readonly int M() { return ref this.F; } }", true)]
    [TestCase(
        "public sealed class C { public readonly struct Area { public readonly long Size; } readonly Area F; public ref readonly Area M() => ref F; }",
        true
    )]
    [TestCase("public static class C { static int F; public static ref int M() => ref F; }", true)]
    [TestCase("public static class C { static int F; public static ref readonly int M() { F++; return ref F; } }", true)]
    [TestCase("public static class C { public static ref readonly int M(in int n) => ref n; }", true)]
    [TestCase("public static class C { static int[] F = new int[1]; public static ref readonly int M() => ref F[0]; }", true)]
    [TestCase("public sealed class C { int F; public ref readonly int M(C other) => ref other.F; }", true)]
    [TestCase("public struct C { static int F; public static ref readonly int M() => ref F; }", true)]
    [TestCase("public sealed class C<T> { static T F; public static ref readonly T M() => ref F; }", true)]
    [TestCase("public sealed class C<T> { readonly T F; public ref readonly T M() => ref F; }", true)]
    [TestCase("public readonly struct C<T> { static readonly T F; public static ref readonly T M() => ref F; }", true)]
    [TestCase("public sealed class C<T> { static int F; public static ref readonly int M() => ref C<int>.F; }", true)]
    [TestCase("public static class C { public static ref int M(bool c, ref int a, ref int b) => ref (c ? ref a : ref b); }", true)]
    [TestCase("public static class C { public static ref dynamic M(ref dynamic x) => ref x; }", true)]
    [TestCase("public static class C { public static ref int[][] M(ref int[][] x) => ref x; }", true)]
    [TestCase("public static class C { public static ref readonly int[][] M(int[][][] a, int i) => ref a[i]; }", true)]
    [TestCase("public static class C { public static ref int M(ref dynamic d, ref int x) => ref x; }", true)]
    public void ReferenceReturnsProjectSupportedAddresses(string source, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, declaration) = Compile(source);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(
            labels,
            Is.EqualTo(admitted ? ExactRow : ["ContractBinding: UnsupportedTarget: ref return"]),
            string.Join(" ; ", labels)
        );
    }

    [TestCase("public static void M(ref dynamic value) { }")]
    [TestCase("public static void M(in dynamic value) { }")]
    public void ByReferenceDynamicParametersLowerExact(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile("public static unsafe class C { " + member + " }");
        compilation = compilation.WithOptions(compilation.Options.WithAllowUnsafe(true));
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }


    [TestCase("public static void M(int* value) { }")]
    [TestCase("public static int* M(int* value) => value;")]
    [TestCase("public static int* M(ref int x) => null;")]
    [TestCase("public static int* M() => default;")]
    [TestCase("public static void M(ref int* value, int* other) { value = other; }")]
    [TestCase("public static void M(out int* value) { value = null; }")]
    [TestCase("public static bool M(in int* value) => value != null;")]
    [TestCase("public static void M(delegate*<int> callback) { }")]
    [TestCase("public static delegate*<int> M(delegate*<int> callback) => callback;")]
    [TestCase("public static delegate* unmanaged[Cdecl]<void*, int> M() => null;")]
    [TestCase("public static void M(ref delegate*<int> callback, delegate*<int> other) { callback = other; }")]
    [TestCase("public static void M(out delegate*<int> callback) { callback = null; }")]
    [TestCase("public static void* M(int* value) => value;")]
    [TestCase("public static bool M(int* a, byte* b) => a == b;")]
    [TestCase("public static int M(int* value) => *value;")]
    [TestCase("public static int* M(int* value) => value + 1;")]
    [TestCase("public static long M(int* a, int* b) => a - b;")]
    [TestCase("public static bool M(int* a, int* b) => a < b;")]
    [TestCase("public static long M(int* value) => (long)value;")]
    [TestCase("public static int M(delegate*<int> callback) => callback();")]
    public void PointerAndFunctionPointerSignaturesLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile("public static unsafe class C { " + member + " }");
        compilation = compilation.WithOptions(compilation.Options.WithAllowUnsafe(true));
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("public static int* M() { int* p = stackalloc int[4]; return p; }")]
    public void UnsafePointerBodyOperationsStillFailClosedWithoutSignatureBlocking(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile("public static unsafe class C { " + member + " }");
        compilation = compilation.WithOptions(compilation.Options.WithAllowUnsafe(true));
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.Not.EqualTo(ExactRow));
        Assert.That(labels.All(static label => !label.StartsWith("ContractBinding:", StringComparison.Ordinal)), Is.True, string.Join(" ; ", labels));
    }

    [Test]
    public void AwaitedAllocatorWithATypeDependentMessageLowers()
    {
        var (compilation, declaration) = Compile(
            """
            using System.Runtime.InteropServices;
            using System.Threading.Tasks;
            [StructLayout(LayoutKind.Explicit, Size = 64)]
            public unsafe struct Bucket
            {
                [FieldOffset(0)] public fixed long Entries[8];
            }
            public sealed class Allocator<T>
            {
                private static readonly string Message = typeof(T) != typeof(Bucket) ? string.Empty : "Full";
                public async ValueTask<ulong> RecoverAsync()
                {
                    await Task.Yield();
                    return (ulong)Message.Length;
                }
            }
            public class Index
            {
                public async ValueTask Recover(Allocator<Bucket> allocator)
                {
                    await allocator.RecoverAsync().ConfigureAwait(false);
                }
            }
            """
        );
        compilation = compilation.WithOptions(compilation.Options.WithAllowUnsafe(true));
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var labels = BlockerCensus.Blockers(compilation, declaration, token);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("public static decimal? M(decimal? x) { x++; return x; }")]
    public void LiftedDecimalIncrementLowersExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile("public static class C { " + member + " }");

        Assert.That(
            BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken),
            Is.EqualTo(ExactRow)
        );
    }

    [TestCase("public Span Plus(Span other) => this + other;")]
    [TestCase(
        "private static Span Max(in Span a, in Span b) => a.ticks < b.ticks ? b : a; " +
            "public static Span High(in Span a, in Span b, in Span c) => Max(a, Max(b, c));"
    )]
    [TestCase("public bool Same(Span other) => this == other;")]
    [TestCase("public static bool Same(Span? first, Span? second) => first == second;")]
    [TestCase(
        "public static bool operator <(in Span a, in Span b) => a.ticks < b.ticks; " +
            "public static bool operator >(in Span a, in Span b) => a.ticks > b.ticks; public bool Before(Span other) => this < other;"
    )]
    [TestCase("public static Span FromTicks(long ticks) => new(ticks * 100);")]
    [TestCase("public static Span Sum(long a, long b) { return new(a, b); }")]
    [TestCase("public static Span Narrow(int ticks) => new Span(ticks, true);")]
    [TestCase("public static Span Zero { get; } = new Span(0L); public long Low => Zero.ticks;")]
    [TestCase("public static readonly Span One = new Span(1L); public static bool IsOne(Span s) => s == One;")]
    public async Task StructMembersLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var source =
            """
                public readonly struct Span
                {
                    private readonly long ticks;
                    public Span(long ticks) { this.ticks = ticks; }
                    internal Span(long a, long b) { ticks = a + b; }
                    internal Span(int ticks, bool scaled) : this(scaled ? ticks * 100L : ticks) { }
                    public static Span operator +(Span left, Span right) => new Span(left.ticks + right.ticks);
                    public static bool operator ==(Span left, Span right) => left.ticks == right.ticks;
                    public static bool operator !=(Span left, Span right) => left.ticks != right.ticks;
                    public override bool Equals(object? other) => false;
                    public override int GetHashCode() => 0;
                """
            + "\n"
            + member
            + "\n}";
        var compilation = CSharpCompilation.Create(
            "census",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.CurrentContext.CancellationToken)],
            TrustedPlatformAssemblyPaths.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        var declaration = (await compilation.SyntaxTrees[0].GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Last();

        Assert.That(BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken), Is.EqualTo(ExactRow));
    }

    [TestCase("public static System.Func<int,int> M() { return x => x + 1; }")]
    [TestCase(
        "public static System.Func<int,int> M(int k) { if (k < 0) { throw new System.ArgumentOutOfRangeException(nameof(k)); } return x => x + k; }"
    )]
    [TestCase("public static System.Func<T,int> M<T>(System.Func<T,int> g) { return t => g(t) + 1; }")]
    [TestCase("public static System.Func<int,System.Func<int>> M() { return x => { int c = x * 2; return () => c; }; }")]
    [TestCase("public static System.Func<int,int> M(int k) => x => x + k;")]
    [TestCase("public static int M(System.Collections.Generic.List<int> l) { System.Predicate<int> p = x => x > 0; return l.Count; }")]
    [TestCase("public static int M(int[] a) { int Local() => a.Length; System.Func<int> f = () => 1; return Local() + a.Length; }")]
    public void LambdaFactoriesLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile("public static class C { " + member + " }");
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [Test]
    public void OwnTypeReadOfAnEffectfulStaticPropertyLowersExactly()
    {
        var (compilation, declaration) = Compile(
            """
            public static class C
            {
                public static int Count { get; } = Bump();
                private static int Bump() { System.Console.WriteLine(); return 1; }
                public static int M() => Count;
            }
            """
        );
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("return Count;", true)]
    [TestCase("System.Console.WriteLine(); return Count;", true)]
    public void AStaticPropertyWithAnEffectfulInitializerLowersAfterAnObservation(string body, bool admitted)
    {
        var (compilation, declaration) = Compile(
            $$"""
            public static class C
            {
                public static int Count { get; } = Bump();
                private static int Bump() { System.Console.WriteLine(); return 1; }
                public sealed class Reader { public static int M() { {{body}} } }
            }
            """
        );
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(admitted ? ExactRow : StaticPropertyRow), string.Join(" ; ", labels));
    }

    [TestCase("return D.Seed;", true)]
    [TestCase("return 1 + D.Seed;", true)]
    [TestCase("System.Console.WriteLine(); return D.Seed;", true)]
    [TestCase("System.Console.WriteLine(); System.Console.WriteLine(); return D.Seed;", true)]
    // The initializer may run before the observation, and must have run by the
    // read in the arm. The path that skips the read does not require it.
    [TestCase("if (System.Environment.UserInteractive) return D.Seed; return 0;", true)]
    [TestCase("if (System.Environment.UserInteractive) return 0; return D.Seed;", true)]
    // Reads on both paths would each have to complete the one planned initialization.
    [TestCase("if (System.Environment.UserInteractive) return D.Seed; return D.Seed + 1;", false)]
    [TestCase("int x = System.Environment.UserInteractive ? D.Seed : 0; return x + D.Seed;", false)]
    public void ImplicitInitializerCanRunBeforeAFieldReadAfterAnObservation(string body, bool admitted)
    {
        var (compilation, declaration) = Compile(
            "public static class D { public static int Seed = System.Environment.ProcessorCount; } public class C { public static int M() { "
                + body + " } }",
            LanguageVersion.Preview
        );

        Assert.That(
            BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken),
            Is.EqualTo(admitted ? ExactRow : StaticFieldRow)
        );
    }

    [TestCase("public static int M() { Helper.Touch(); return D.Seed; }")]
    [TestCase("public static int M(Box box) { box.Touch(); return D.Seed; }")]
    [TestCase("public static int M() { D.Touch(); return D.Seed; }")]
    [TestCase("public static int M() { return Helper.Get() + D.Seed; }")]
    [TestCase("public static int M(int[] a) { System.Console.WriteLine(a[0]); return D.Seed; }")]
    public void FieldReadAfterACallLowersExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        const string prefix = """
            public static class D
            {
                public static int Seed = System.Environment.ProcessorCount;
                public static void Touch() { System.Console.WriteLine(); }
            }
            public static class Helper
            {
                public static void Touch() { System.Console.WriteLine(); }
                public static int Get() { System.Console.WriteLine(); return 1; }
            }
            public sealed class Box { public void Touch() { System.Console.WriteLine(); } }
            """;
        var (compilation, declaration) = Compile(
            prefix + " public class C { " + member + " }",
            LanguageVersion.Preview
        );

        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("object", true)]
    [TestCase("Parent", false)]
    public void ConstructorCanReadStaticDefaultsBeforeItsFirstPropertyStore(string parent, bool admitted)
    {
        var (compilation, marker) = Compile(
            $$"""
            public static class Defaults { public static readonly string Value = System.Environment.MachineName; }
            public class Parent { public Parent() { System.Console.WriteLine(); } }
            public sealed class Item : {{parent}}
            {
                public string Value { get; set; }
                public Item() { Value = Defaults.Value; }
                public void Marker() { }
            }
            """
        );
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var constructor = marker.Parent!.ChildNodes().OfType<ConstructorDeclarationSyntax>().Single();
        var labels = BlockerCensus.Blockers(compilation, constructor, token);
        Assert.That(labels, Is.EqualTo(admitted ? ExactRow : StaticFieldRow), string.Join(", ", labels));
    }

    [TestCase("bool M(string key) => D.Names.TryGetValue(key, out var value);")]
    [TestCase("string M(string key) => Format(Format(key, D.Options), D.Options);")]
    public void LeadingCacheAccessMayBeAReceiverOrArgument(string member)
    {
        var (compilation, declaration) = Compile(
            """
            public static class D {
                public static readonly System.Collections.Generic.Dictionary<string, int> Names = new() { ["one"] = 1 };
                public static readonly object Options = Create();
                private static object Create() { System.Console.WriteLine(); return new object(); }
            }
            public class C {
                static string Format(string value, object options) => value;
                public static
            """ + " " + member + " }",
            LanguageVersion.Preview
        );

        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);
        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase(
        "public static class D { public static int Seed; static D() { System.Console.WriteLine(); } }",
        "public static int M() => D.Seed;",
        "field source class static [type initializer: static constructor]"
    )]
    [TestCase(
        "",
        "private static int s = System.Environment.ProcessorCount; public static int M() => s;",
        "field source class static [type initializer: static member initializers, own type]"
    )]
    [TestCase("", "private static volatile int s; public static int M() => s;", "field source class static [volatile]")]
    [TestCase(
        "",
        "private readonly System.Threading.Lock gate = new(); private int n; public void M() { lock (gate) { n++; } }",
        "field source class [lock statement on System.Threading.Lock]"
    )]
    [TestCase(
        "public class D { private static int s = System.Environment.ProcessorCount; public int X => 1; }",
        "public static int M(D d) => d.X;",
        "property source class [type initializer: static member initializers]"
    )]
    [TestCase(
        "public partial class D { private int x; public partial int X { get; } public partial int X => x + 1; }",
        "public static int M(D d) => d.X;",
        "property source class [partial]"
    )]
    [TestCase(
        "public readonly ref struct D { public D(int x) { X = x; } public int X { get; } }",
        "public static int M(D d) => d.X;",
        "property source struct [auto-property not read as its field, ref struct, readonly getter]"
    )]
    [TestCase(
        "public class D { public D(params object[] values) { } }",
        "public static D M() => new D(1, 2);",
        "new source class [params argument]"
    )]
    public void DescribingAMemberPreservesExactLowering(string other, string member, string label)
    {
        ArgumentNullException.ThrowIfNull(other);
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, declaration) = Compile(other + " public class C { " + member + " }", LanguageVersion.Preview);
        var token = TestContext.CurrentContext.CancellationToken;
        var model = compilation.GetSemanticModel(declaration.SyntaxTree);
        var operation = declaration
            .DescendantNodes()
            .Select(node => model.GetOperation(node, token))
            .First(static op =>
                op?.Kind is OperationKind.FieldReference or OperationKind.PropertyReference or OperationKind.ObjectCreation
            );

        Assert.That(BlockerCensus.Describe(operation!, compilation, token), Is.EqualTo(label));
        Assert.That(BlockerCensus.Blockers(compilation, declaration, token), Is.EqualTo(ExactRow));
    }

    [TestCase("[System.ThreadStatic] private static int _value;", false)]
    [TestCase("private static int _value;", true)]
    public void ThreadStaticFieldsAreNotReadAfterInitialization(string field, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(field);

        var (compilation, _) = Compile("public static class C { " + field + " public static int M() => _value; }");
        var symbol = compilation.GetTypeByMetadataName("C")!.GetMembers("_value").OfType<IFieldSymbol>().Single();

        Assert.That(CSharpOperationSemantics.IsStaticFieldReadAfterInitialization(symbol), Is.EqualTo(admitted));
    }

    [TestCase("public Box(dynamic value) { object stored = value; }")]
    [TestCase("private readonly dynamic _value; public Box(object value) => _value = value;")]
    [TestCase("public dynamic Value { get; } public Box(object value) => Value = value;")]
    [TestCase("public dynamic Value { get; set; }")]
    [TestCase("public dynamic this[dynamic value] => value;")]
    [TestCase("public System.Func<dynamic, object> Identity() => value => value;")]
    [TestCase("public System.Func<object, dynamic> Identity() => value => value;")]
    [TestCase("public void Outer() { static dynamic Identity(dynamic value) => value; }")]
    public void DynamicSignatureStorageLowersAcrossCallableKinds(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var (compilation, _) = Compile("public sealed class Box { " + member + " public void Marker() { } }");
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var entries = BlockerCensus.NonMethodEntries(compilation, token);
        Assert.That(entries, Is.Not.Empty);
        foreach (var entry in entries)
        {
            Assert.That(entry.Labels, Is.EqualTo(ExactRow), entry.Kind + " " + string.Join(", ", entry.Labels));
        }
    }

    [TestCase("sealed record")]
    [TestCase("readonly record struct")]
    public void ForwardingConstructorUsesThePositionalRecordProperties(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);
        var (compilation, _) = Compile(
            $$"""
            public {{kind}} Point(int X, int Y)
            {
                public Point(int n) : this(n, n + 1) { }
                public int Difference() => Y - X;
            }
            """
        );
        var entries = BlockerCensus.NonMethodEntries(compilation, TestContext.CurrentContext.CancellationToken);

        Assert.That(entries.Single(static entry => entry.Kind == "constructor").Labels, Is.EqualTo(ExactRow));
    }

    [TestCase("public Leaf() { }")]
    [TestCase("public Leaf(byte first, byte second) : base(first, second) { }")]
    public void AConstructedIntermediateBaseWithNoOwnInitializersKeepsItsBaseCall(string constructor)
    {
        ArgumentNullException.ThrowIfNull(constructor);
        var token = TestContext.CurrentContext.CancellationToken;
        var (compilation, _) = Compile(
            """
            public abstract class Root
            {
                public int Input;
                public int GetInput() => Input;
                internal Root() { Input = 1; }
                internal Root(byte first, byte second) { Input = first + second; }
            }
            public abstract class Middle<T> : Root
            {
                internal Middle() { }
                internal Middle(byte first, byte second) : base(first, second) { }
            }
            public sealed class Leaf : Middle<string> {
            """ + constructor + " }"
        );
        var constructors = BlockerCensus.NonMethodEntries(compilation, token).Where(static entry => entry.Kind == "constructor").ToArray();
        Assert.That(constructors, Has.Length.EqualTo(5));
        foreach (var entry in constructors)
        {
            Assert.That(entry.Labels, Is.EqualTo(ExactRow), string.Join(", ", entry.Labels));
        }
    }

    [Test]
    public void ARecordCanChainToABaseWithAnUnexpandableInitializer()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var (compilation, marker) = Compile(
            """
            public static class Defaults { public static readonly string Value = System.Environment.MachineName; }
            public abstract record Base
            {
                public string Value { get; set; } = Defaults.Value;
                public string Name { get; }
                protected Base(string name) { Name = name; }
            }
            public sealed record Derived : Base
            {
                public Derived(string name) : base(name ?? throw new System.ArgumentNullException()) { }
                public void Marker() { }
            }
            """
        );
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var constructor = marker.Parent!.ChildNodes().OfType<ConstructorDeclarationSyntax>().Single();
        var blockers = BlockerCensus.Blockers(compilation, constructor, token);
        Assert.That(blockers, Is.EqualTo(ExactRow), string.Join(", ", blockers));
    }

    [Test]
    public void RecordConstructorsLowerInstanceInitializersAndChainedCalls()
    {
        var (compilation, _) = Compile(
            """
            public record Base
            {
                protected int value = 1;
                protected Base(int initial) { value += initial; }
            }
            public sealed record Box : Base
            {
                public Box() : this(2) { value++; }
                private Box(int n) : base(n) { }
                public int GetValue() => value;
            }
            """
        );
        var entries = BlockerCensus.NonMethodEntries(compilation, TestContext.CurrentContext.CancellationToken);
        var constructors = entries.Where(static entry => entry.Kind == "constructor").ToArray();

        Assert.That(constructors, Has.Length.EqualTo(3));
        foreach (var constructor in constructors)
        {
            Assert.That(constructor.Labels, Is.EqualTo(ExactRow));
        }
    }

    [Test]
    public void ARecordStructConstructorInitializesItsGetOnlyProperties()
    {
        var (compilation, _) = Compile(
            """
            public enum Category { Data, Validation }
            public readonly record struct Issue
            {
                public string Message { get; }
                public Category Kind { get; }
                public int Code { get; }
                public Issue(string message, Category kind)
                {
                    Message = message;
                    Kind = kind;
                    Code = (int)kind;
                }
                public int GetCode() => Code;
            }
            """
        );
        var entries = BlockerCensus.NonMethodEntries(compilation, TestContext.CurrentContext.CancellationToken);

        Assert.That(entries.Single(static entry => entry.Kind == "constructor").Labels, Is.EqualTo(ExactRow));
    }

    [TestCase("public class C(int n) { public C() : this(3) { } public int Value = n; }")]
    [TestCase("public class C(string msg, System.Exception? inner) : System.Exception(msg, inner) { public C(string msg) : this(msg, null) { } }")]
    [TestCase("public class Parent(string value) { } public class C(string text) : Parent(text) { public C() : this(string.Empty) { } }")]
    [TestCase("public class C<T>(string s, System.StringComparison kind, System.Func<T, int> f) { public C(string s, System.Func<T, int> f) : this(s, System.StringComparison.Ordinal, f) { } }")]
    [TestCase("public class C(int n) { int v = n; public C() : this(true) { v = 3; } public C(bool b) : this(b ? 1 : 2) { } }")]
    [TestCase("public abstract class Parent(string value) { protected string Value { get; } = value; } public class C : Parent { public C(string s) : base(s) { } }")]
    [TestCase("public class Parent<T>(T value) { public T Value = value; } public class C : Parent<string> { public C() : base(string.Empty) { } }")]
    [TestCase("public class Grand(int value) { public int Value = value; } public class Mid : Grand { public Mid(int value) : base(value) { } } public class C : Mid { public C() : base(1) { } }")]
    [TestCase("public class Grand(int value) { public int Value = value; } public class Mid(int value) : Grand(value) { } public class C : Mid { public C() : base(1) { } }")]
    [TestCase("public class Mid : System.EventArgs { int seed = 1; } public class C : Mid { public C() { } }")]
    [TestCase("public class Base { protected Base() { Init(); } protected virtual void Init() { } } public class C : Base { public C() { } }")]
    [TestCase("public class C<T> : System.EventArgs { private double scale = 1.5; private T? value = default; public C() { } }")]
    [TestCase("public record C(int Seed) { public C() : this(1) { } }")]
    [TestCase("public record Base(int Seed); public record C(int Seed, int Extra) : Base(Seed) { public C(int seed) : this(seed, 0) { } }")]
    [TestCase("public record Base(int Seed); public record C : Base { public C() : base(1) { } }")]
    [TestCase("public record Base(int Seed); public record C(int Seed, int Extra) : Base(Seed) { protected C(C other) : base(other) { } }")]
    [TestCase("public record Base { public int Seed { get; init; } } public record C : Base { protected C(C other) : base(other) { } }")]
    [TestCase("public record C<T> { public T? Value { get; } = default; public double Weight { get; } = 1.0; public C() { } }")]
    [TestCase("public readonly struct S(int n) { public readonly int Value = n; public S() : this(3) { } }")]
    [TestCase("public record R(int Value) { public R() : this(3) { } }")]
    [TestCase("public record R(int Value) { protected R(R other) { Value = other.Value; } }")]
    [TestCase("public record Base(int X); public record Derived(int X, int Y) : Base(X) { public Derived(int x) : this(x, 0) { } }")]
    [TestCase("public record Base(int X); public record Derived : Base { public Derived(int x) : base(x) { } }")]
    public void SecondaryClassConstructorsLowerWithThePrimaryCall(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "primary",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: token)],
            TrustedPlatformAssemblyPaths.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        var constructors = BlockerCensus.NonMethodEntries(compilation, token).Where(static entry => entry.Kind == "constructor").ToArray();
        Assert.That(constructors, Is.Not.Empty);
        foreach (var constructor in constructors)
        {
            Assert.That(constructor.Labels, Is.EqualTo(ExactRow), string.Join(", ", constructor.Labels));
        }
    }

    [TestCase("System.Threading.Tasks.Task.Run((System.Func<System.Threading.Tasks.Task>)RunAsync)")]
    [TestCase("System.Threading.Tasks.Task.Run(RunAsync)")]
    [TestCase("System.Threading.Tasks.Task.Run((System.Func<System.Threading.Tasks.Task>)this.RunAsync)")]
    public void ConstructorCanPassAMethodGroupToAnExternalCall(string creation)
    {
        ArgumentNullException.ThrowIfNull(creation);
        var (compilation, _) = Compile(
            "using System; using System.Threading.Tasks; public sealed class C { readonly Task work; public C() { work = " +
            creation + "; } Task RunAsync() => Task.CompletedTask; }"
        );
        var entries = BlockerCensus.NonMethodEntries(compilation, TestContext.CurrentContext.CancellationToken);
        var constructor = entries.Single(static entry => entry.Kind == "constructor");
        Assert.That(constructor.Labels, Is.EqualTo(ExactRow), string.Join(", ", constructor.Labels));
    }

    [Test]
    public void ConstructorCanPassALocalFactoryOrInvokeItDirectly()
    {
        var (compilation, _) = Compile(
            """
            public sealed class Item
            {
                public object Value { get; }
                public Item(object options, bool cached)
                {
                    if (cached) Value = GetOrAdd(Create);
                    else Value = Create();
                    object Create() => options;
                }
                static object GetOrAdd(System.Func<object> factory) => factory();
            }
            """
        );
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);
        var constructor = BlockerCensus.NonMethodEntries(compilation, token).Single(static entry => entry.Kind == "constructor");
        Assert.That(constructor.Labels, Is.EqualTo(ExactRow), string.Join(", ", constructor.Labels));
    }

    [Test]
    public void DelegatingStructConstructorRetainsOpaqueValueArguments()
    {
        var (compilation, _) = Compile(
            """
            public record struct TimeSlot(System.DateTimeOffset Start, int Duration)
            {
                public TimeSlot(System.DateTime value) : this(new System.DateTimeOffset(value), 5) { }
                public int Minutes() => Duration;
            }
            """
        );
        var entries = BlockerCensus.NonMethodEntries(compilation, TestContext.CurrentContext.CancellationToken);

        Assert.That(entries.Single(static entry => entry.Kind == "constructor").Labels, Is.EqualTo(ExactRow));
    }

    [Test]
    public void GenericReadonlyStructConstructorsRetainConditionalStores()
    {
        var (compilation, _) = Compile(
            """
            using System.Collections.Generic;
            public readonly partial record struct Option<T>
            {
                private readonly T _value = default;
                private readonly List<string> _errors = null;
                public Option(T value) => _value = value;
                public Option(string issue) => _errors = [issue];
                public Option(List<string> issues) => _errors = issues?.Count == 0 ? null : issues;
            }
            public readonly partial record struct Option<T> { public T Get() => _value; }
            """
        );
        var constructors = BlockerCensus.NonMethodEntries(compilation, TestContext.CurrentContext.CancellationToken)
            .Where(static entry => entry.Kind == "constructor").ToArray();

        Assert.That(constructors, Has.Length.EqualTo(3));
        foreach (var constructor in constructors)
        {
            Assert.That(constructor.Labels, Is.EqualTo(ExactRow), string.Join(", ", constructor.Labels));
        }
    }

    [Test]
    public void ARecordConstructorWithOnlyItsOwnBodyLowersExactly()
    {
        var (compilation, _) = Compile(
            """
            public sealed record Box
            {
                private readonly int value;
                public Box(int value) { this.value = value; }
                public int GetValue() => value;
            }
            """
        );
        var entries = BlockerCensus.NonMethodEntries(compilation, TestContext.CurrentContext.CancellationToken);

        Assert.That(entries.Single(static entry => entry.Kind == "constructor").Labels, Is.EqualTo(ExactRow));
    }

    [Test]
    public void EventAccessorBodiesAreLoweredIndividually()
    {
        var (compilation, _) = Compile(
            """
            public sealed class E
            {
                private System.Action? handlers;
                public event System.Action Changed
                {
                    add { handlers = value; }
                    remove => handlers = null;
                }
                public bool HasHandlers() => handlers != null;
            }
            """
        );
        var entries = BlockerCensus.NonMethodEntries(compilation, TestContext.CurrentContext.CancellationToken)
            .Where(static entry => entry.Kind == "accessor").ToArray();
        Assert.That(entries, Has.Length.EqualTo(2));
        foreach (var entry in entries)
        {
            Assert.That(entry.Labels, Is.EqualTo(ExactRow));
        }
    }

    [Test]
    public void NonMethodEntriesAreClassifiedByKind()
    {
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        const string source = """
            public sealed class Box
            {
                private int n;
                public Box(int n) { this.n = n; }
                public int Twice { get { return n * 2; } }
                public static int operator -(Box a, Box b) => a.n - b.n;
                public static explicit operator int(Box b) => b.n;
                public System.Func<int, int> Lambda() => y => y + 1;
                public int Local(int x) { int F(int y) => y + 1; return F(x); }
                public int Method(int x) => x;
                public int Next => n + 1;
                public int this[int i] => i;
            }
            """;
        var compilation = CSharpCompilation.Create(
            "census",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: cancellationToken)],
            TrustedPlatformAssemblyPaths.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );

        var entries = BlockerCensus.NonMethodEntries(compilation, cancellationToken);

        Assert.That(
            entries.Select(static entry => entry.Kind).OrderBy(static kind => kind, StringComparer.Ordinal).ToArray(),
            Is.EqualTo(EntryKinds)
        );
        Assert.That(entries.Single(static entry => entry.Kind == "constructor").Labels, Is.EqualTo(ExactRow));
        Assert.That(entries.Single(static entry => entry.Kind == "accessor").Labels, Is.EqualTo(ExactRow));
        Assert.That(entries.Single(static entry => entry.Kind == "lambda").Labels, Is.EqualTo(ExactRow));
    }

    [TestCase("public static Expression<Func<Row, string>> M() => row => row.Name;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, int>> M() => row => row.Parent.Count;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, Guid>> M() => row => row.Tag;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, object>> M() => row => row.Tag;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Uri, string>> M() => u => u.Host;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, object>> M() => row => new { row.Count, row.Name };", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, Row>> M() => row => new Row { Name = row.Name, Count = row.Count };", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, object>> M(int k) => row => new { row.Count, k };", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, bool>> M() => row => row.Count > 0;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, long>> M() => row => row.Count;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, string>> M() => row => row.Count > 0 ? row.Name : \"\";", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, bool>> M() => row => row.Parent != null;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, string>> M(Row owner) => row => owner.Name;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, int>> M() => row => row.Mutating;", "UnsupportedCallable: expression tree")]
    [TestCase(
        "public static Expression<Func<Row, bool>> M(System.Collections.Generic.List<Guid> skip) => x => !skip.Contains(x.Tag);",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static Expression<Func<Row, System.Text.StringBuilder>> M() => x => new System.Text.StringBuilder { Capacity = x.Count };",
        "(lowers exactly)"
    )]
    [TestCase("public static Expression<Func<int, bool>> M() => x => Probe(x);", "UnsupportedCallable: expression tree")]
    [TestCase("public static Expression<Func<int, bool>> M(int n) => x => x > n;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<int, bool>> M() => x => x != 0 && 100 / x > 1;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, bool>> M(Guid key) => row => row.Tag == key;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<Row, bool>> M() { int n = 3; return row => row.Count > n; }", "(lowers exactly)")]
    [TestCase(
        "public static Expression<Func<int, bool>> M(int n) { n++; return x => x > n; }",
        "UnsupportedCallable: captures state or nests a function"
    )]
    [TestCase("public static Expression<Func<int, bool>> M() => x => !(x > 0);", "(lowers exactly)")]
    [TestCase("public static Expression<Func<int, int>> M() => x => checked(x + 1);", "(lowers exactly)")]
    [TestCase("public static Expression<Func<long, long>> M() => x => -x;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<int, long>> M() => x => x;", "(lowers exactly)")]
    [TestCase("public static Expression<Func<decimal, bool>> M() => x => x > 0;", "(lowers exactly)")]
    // Built-in lifted relational operators in quoted bodies lower through
    // the same core lifted-comparison semantics as ordinary code (null
    // operand yields false), so this shape lowers exactly instead of
    // abstaining as an unsupported expression tree.
    [TestCase("public static Expression<Func<int?, bool>> M() => x => x > 0;", "(lowers exactly)")]
    [TestCase(
        "public static int M(string s) { Expression<Func<int, bool>> e = x => x > s.Length; return s.Length; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static int M() { Expression<Func<int, bool>> e = x => x > 1; return __refvalue(__makeref(e), int); }",
        "UnsupportedCallable: expression tree"
    )]
    [TestCase("public static Expression<Func<int, bool>> M() => (Expression<Func<int, bool>>)(x => x > 0);", "(lowers exactly)")]
    [TestCase("public static Expression<Func<int, int>> M(Func<int, int> map) => x => map(x);", "(lowers exactly)")]
    [TestCase("public static Expression<Func<int, int>> M(Func<int, int> map) => x => map.Invoke(x);", "(lowers exactly)")]
    [TestCase("public static Expression<Action<int>> M(Action<int> action) => x => action(x);", "(lowers exactly)")]
    [TestCase(
        "public static Expression<Func<int, int>> M(Func<int, int> map) { map = null!; return x => map(x); }",
        "UnsupportedCallable: captures state or nests a function"
    )]
    public void ExpressionTreeEntryRequiresItsOwnConversionInTheOwner(string member, string expected)
    {
        var (compilation, declaration) = Compile(
            "using System; using System.Linq.Expressions; public static class C { "
                + "public sealed class Row { public string Name { get; set; } public int Count; public Guid Tag; public Row Parent { get; set; } public int Mutating => Count++; } "
                + "static bool Probe(int x) { throw new Exception(); } "
                + member
                + " }"
        );
        var token = TestContext.CurrentContext.CancellationToken;

        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var tree = declaration.DescendantNodes().OfType<LambdaExpressionSyntax>().Single();

        var labels = BlockerCensus.Blockers(compilation, tree, token);
        Assert.That(labels, Is.EqualTo(new[] { expected }), string.Join(", ", labels));
    }

    [Test]
    public void QuotedLambdaInsideAnExpressionTreeHasNoIndependentConstruction()
    {
        var (compilation, declaration) = Compile(
            """
            using System;
            using System.Linq.Expressions;
            using System.Linq;
            public static class C
            {
                public static Expression<Func<int, bool>> M() => x => new[] { 1 }.Any(y => x > y);
            }
            """
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var trees = declaration.DescendantNodes().OfType<LambdaExpressionSyntax>().ToArray();
        foreach (var tree in trees)
        {
            Assert.That(BlockerCensus.Blockers(compilation, tree, token), Is.EqualTo(UnsupportedTreeRow));
        }
    }

    [Test]
    public void OneTreeConversionCannotAccountForAnUnreachableSibling()
    {
        var (compilation, declaration) = Compile(
            """
            using System;
            using System.Linq.Expressions;
            public static class C
            {
                public static Expression<Func<int>> M()
                {
                    if (false) { return () => 1; }
                    return () => 2;
                }
            }
            """
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var trees = declaration.DescendantNodes().OfType<LambdaExpressionSyntax>().ToArray();

        Assert.That(BlockerCensus.Blockers(compilation, trees[0], token), Is.EqualTo(UnsupportedTreeRow));
        Assert.That(BlockerCensus.Blockers(compilation, trees[1], token), Is.EqualTo(ExactRow));
    }

    [TestCase("public struct S<T> { public T X; public string M() => ToString(); }")]
    [TestCase("public struct S { public double X; public string M() => base.ToString(); }")]
    [TestCase("public struct S { public double X; public int M() => base.GetHashCode(); }")]
    [TestCase("public struct S { public double X; public bool M(object? o) => base.Equals(o); }")]
    [TestCase("public struct S { public double X; public System.Type M() => GetType(); }")]
    [TestCase("public ref struct S { public int X; public S M() => this; }")]
    [TestCase("public static class C { public static (int, int)? M(int a, int b) => (a, b); }")]
    [TestCase("public static class C { public static bool M((int, int, int, int, int, int, int, int) t) => t is (1, 2, 3, 4, 5, 6, 7, 8); }")]
    public void StructInstanceReferencesAndExtendedTuplesLowerExactlyInCensus(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var (compilation, declaration) = Compile(source);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);

        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("public sealed class C { int x = 1; public C() { Keep(this); x = 2; } static void Keep(C c) { } }")]
    [TestCase("public sealed class C { System.Action a; public C() { a = H; } void H() { } }")]
    [TestCase("public sealed class C { public C? Parent; public C(C other) { other.Parent = this; } }")]
    [TestCase("public sealed class C { public bool Same; public C(C? other) { Same = this == other; } }")]
    public void ClassConstructorsUsingThisLowerExactlyInCensus(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var token = TestContext.CurrentContext.CancellationToken;
        var compilation = CSharpCompilation.Create(
            "ctor-this",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: token)],
            TrustedPlatformAssemblyPaths.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        var constructors = BlockerCensus.NonMethodEntries(compilation, token).Where(static entry => entry.Kind == "constructor").ToArray();

        Assert.That(constructors, Is.Not.Empty);
        foreach (var constructor in constructors)
        {
            Assert.That(constructor.Labels, Is.EqualTo(ExactRow), string.Join(", ", constructor.Labels));
        }
    }

    [TestCase(
        "public static class D { static readonly int Seed = System.Environment.ProcessorCount; public static int Compute(int x) => x + Seed; } public static class C { public static int M(int x) => D.Compute(x + 1); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class D { static readonly int Seed = System.Environment.ProcessorCount; public static T Echo<T>(T x) { _ = Seed; return x; } } public static class C { public static int M(int x) => D.Echo(x); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class D { static D() { System.Console.WriteLine(); } public static T Echo<T>(T x) => x; } public static class C { public static int M(int[] a, int x) { int n = a[0]; return n + D.Echo(x); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class D { static readonly int Seed = System.Environment.ProcessorCount; public static int Checked(int x) { if (x < Seed) throw new System.InvalidOperationException(); return x; } } public static class C { public static int M(int x) { int y = D.Checked(x); if (y == 0) throw new System.ArgumentException(); return y; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Cache<T> { static readonly int Seed = System.Console.Read(); public int Read<U>() => Seed; } public class C { public static int M(Cache<int> a, Cache<int> b) => a.Read<string>() + b.Read<int>(); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Cache<T> { static readonly int Seed = System.Console.Read(); public int Read<U>() => Seed; } public class C { public static int M(Cache<int> a, Cache<string> b) => a.Read<string>() + b.Read<int>(); }",
        "UnsupportedOperationKind: call source class instance generic [type-initializer]"
    )]
    [TestCase(
        "public sealed class Opt { static readonly int Seed = System.Environment.ProcessorCount; public int Value { get; } public Opt(int v) { Value = v; } public Opt With(int v) => v == Value ? this : new Opt(v); } public static class C { public static Opt M(int[] a, Opt o, int v) { int n = a[0]; return o.With(v + n); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public readonly struct Token { static readonly int Seed = System.Environment.ProcessorCount; public int Value { get; } public Token(int v) { Value = v; } public int Read() => Value + Seed; } public static class C { public static int M(Token t) => t.Read(); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public readonly struct UnmodeledToken { static UnmodeledToken() { System.Console.WriteLine(); } public System.Guid Id { get; } public int Read() => Id.GetHashCode(); } public static class C { public static int M(int[] a, UnmodeledToken t) { int n = a[0]; return n + t.Read(); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class D { static readonly int Len = \"hello\".Length; static readonly System.DateTime MaxDate = System.DateTime.MaxValue.Date; static readonly System.Threading.Tasks.TaskScheduler Sched = System.Threading.Tasks.TaskScheduler.Default; public static int Read(int x) => x + Len; } public static class C { public static int M(int[] a, int x) { int n = a[0]; return n + D.Read(x); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class D { static readonly System.Collections.Generic.Dictionary<char, System.Func<int, int>> Map = new() { { 'a', Make(n => n + 1) } }; static System.Func<int, int> Make(System.Func<int, int> f) { return x => f(x); } public static int Read(int x) => Map['a'](x); } public static class C { public static int M(int[] a, int x) { int n = a[0]; return n + D.Read(x); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class D { static readonly int Seed = System.Environment.ProcessorCount; public static int Compute(int x) => x + Seed; } public static class C { public static int M(int[] a, int x) { int n = a[0]; return n + D.Compute(x); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public readonly struct Token { static readonly int Seed = System.Environment.ProcessorCount; public int Value { get; } public Token(int v) { Value = v; } public int Read() => Value + Seed; } public static class C { public static int M(int[] a, Token t) { int n = a[0]; return n + t.Read(); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public readonly record struct Pair(System.Type First, System.Type Second) { public bool ContainsGenericParameters => First.ContainsGenericParameters || Second.ContainsGenericParameters; } "
            + "public ref struct Plan(object configuration, Map owner) { static readonly object Info = System.Console.Out; public object Build() => Info; } "
            + "public sealed class Map { public Pair Types; public object M(object config) => Types.ContainsGenericParameters ? null : new Plan(config, this).Build(); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class Cache<T> { static readonly int Seed = System.Console.Read(); public static int Read<U>() => Seed; } public class C { private int _result; public void M() { _result = Cache<int>.Read<string>(); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class Cache<T> { static readonly int Seed = System.Console.Read(); public static int Read<U>() => Seed; } public class C { private int _result; public void M(C other) { other._result = Cache<int>.Read<string>(); } }",
        "UnsupportedOperationKind: call source class static generic [type-initializer]"
    )]
    [TestCase(
        "public static class D { static readonly int Seed = System.Console.Read(); public static int Read(int x) => x + Seed; } public static class C { static int Local(System.DateTime value) => 1; public static int M(System.DateTime? input, int x) { if (input.HasValue) return Local(input.Value); return D.Read(x); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class D { static readonly int Seed = System.Console.Read(); public static int Read(int x) => x + Seed; } public static class C { public static int M(int?[] input, int x) { if (input[0].HasValue) return x; return D.Read(x); } }",
        "UnsupportedOperationKind: call source class static [type-initializer]"
    )]
    [TestCase(
        "public class Encoder { static readonly int Seed = System.Console.Read(); static int Measure<T>(T value) where T : unmanaged { System.Span<T> data = stackalloc T[1]; data[0] = value; return Seed + data.Length; } public class Reader<T> where T : unmanaged { public int M(T value) => Measure(value); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Encoder { static readonly int Seed = System.Console.Read(); static int Measure<T>(T value) where T : unmanaged { System.Span<T> data = stackalloc T[1]; data[0] = value; return Seed + data.Length; } public class Reader { public int M(int value) => Measure(value); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Encoder { static readonly int Seed = System.Console.Read(); static int Measure<T>(T value) { int count = 1; return Seed + count; } public class Reader { public int M(int value) => Measure(value); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Encoder { static readonly int Seed = System.Console.Read(); static int Measure<T>(T value) { int count = 1; return Seed + count; } public class Reader { public int M(int[] values) => values[0] + Measure(1); } }",
        "UnsupportedOperationKind: call source class static generic [type-initializer] [same-type]"
    )]
    [TestCase(
        "public class Encoder { static readonly int Seed = System.Console.Read(); static int Measure<T>(T value) => Measure(value); public class Reader { public int M(int value) => Measure(value); } }",
        "UnsupportedOperationKind: call source class static generic [type-initializer] [same-type]"
    )]
    [TestCase(
        "public class Encoder { static readonly int Seed = System.Console.Read(); static int Measure<T>(T value) { int count = Seed; return count + Measure(value); } public class Reader { public int M(int value) => Measure(value); } }",
        "UnsupportedOperationKind: call source class static generic [type-initializer] [same-type]"
    )]
    [TestCase(
        "public class Other { public static readonly int Seed = System.Console.Read(); } public class Encoder { static readonly int Seed = System.Console.Read(); static int Measure<T>(T value) { int count = 1; return Other.Seed + count; } public class Reader { public int M(int value) => Measure(value); } }",
        "UnsupportedOperationKind: call source class static generic [type-initializer] [same-type]"
    )]
    [TestCase(
        "public static class Lookup { static readonly int Seed = System.Console.Read(); public static int Read(string key, string culture) => Seed; } public class C { private readonly string culture = \"x\"; protected virtual string Key(string key) => key; public int M(string key) { var value = Lookup.Read(Key(key), culture); return value; } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class Lookup { static readonly int Seed = System.Console.Read(); public static int Read(string key, string culture) => Seed; } public class C { private readonly string culture = \"x\"; protected virtual string Key(string key) => key; public int M(string key, int[] data) { _ = data[0]; return Lookup.Read(Key(key), culture); } }",
        "UnsupportedOperationKind: call source class static [type-initializer]"
    )]
    [TestCase(
        "public class Outer { static readonly int Seed = System.Console.Read(); static int Header(int n) => Seed + n; public class Segment { public static int M(int n) => Header(n); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Outer { static readonly int Seed = System.Console.Read(); static int Header(int n) => n + Seed; public class Segment { public static int M(int n) => Header(n) + Header(n); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Outer { static readonly int Seed = System.Console.Read(); static int Header(int n) => Seed + n; public class Segment { public static int M(int[] data) => data[0] + Header(1); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class Outer { static readonly int Seed = System.Console.Read(); static int Header(int n) => n == 0 ? 0 : Header(n - 1); public class Segment { public static int M(int n) => Header(n); } }",
        "UnsupportedOperationKind: call source class static [type-initializer] [same-type]"
    )]
    [TestCase(
        "public static class Outer { static readonly int Seed = System.Console.Read(); static int Header(int n) => Seed + n; extension(int value) { public int M() => Header(value); } }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static class Outer { static readonly int Seed = System.Console.Read(); extension(int value) { public int Header(int n) => Seed + n; public int M() => Header(value, 1); } }",
        "(lowers exactly)"
    )]
    public void TypeInitializerCallsFollowLeadingConstructorAndAdmissionRules(string source, string expected)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(expected);

        var (compilation, declaration) = Compile(source);
        var token = TestContext.CurrentContext.CancellationToken;
        CompilationAssert.NoErrors(compilation);
        var labels = BlockerCensus.Blockers(compilation, declaration, token);

        Assert.That(labels, Is.EqualTo(new[] { expected }), string.Join(" ; ", labels));
    }
}
