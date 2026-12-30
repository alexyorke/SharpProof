using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

public sealed partial class BlockerCensusTests
{
    [TestCase("Signal", "void GetResult() { }")]
    [TestCase("Signal<T>", "T GetResult() => default;")]
    public void CompletionStructRootsLowerExactlyInCensus(string owner, string result)
    {
        var (compilation, declaration) = Compile(TaskLikeCompletionStructFixture.Receiver(owner, result));
        CompilationAssert.NoErrors(compilation);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);
        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase("public static async Work M() { await System.Threading.Tasks.Task.Yield(); }")]
    [TestCase("public static async Work<int> M(int n) => n + 1;")]
    [TestCase("public async Work<string> M(string text) { await System.Threading.Tasks.Task.Yield(); return text; }")]
    [TestCase("public static async Work Read() { } public static async Work M() { await Read(); }")]
    [TestCase("public static async Work<int> Read(int n) => n + 1; public static async Work<int> M(int n) => await Read(n);")]
    public void TaskLikeClassRootsLowerExactlyInCensus(string member)
    {
        var (compilation, declaration) = Compile(TaskLikeClassFixture.Source + "public sealed class C { " + member + " }");
        CompilationAssert.NoErrors(compilation);
        var labels = BlockerCensus.Blockers(compilation, declaration, TestContext.CurrentContext.CancellationToken);
        Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
    }

    [TestCase(
        "public sealed class Item { } public static async System.Threading.Tasks.Task<Item> M(System.Threading.Tasks.Task<Item> t) => await t;",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Item { } public static async System.Threading.Tasks.Task<Item> M(System.Threading.Tasks.ValueTask<Item> t) => await t.ConfigureAwait(false);",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static async System.Threading.Tasks.Task M(System.Threading.Tasks.Task t, bool capture) { await t.ConfigureAwait(capture); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public static async System.Threading.Tasks.Task M() { await default(System.Threading.Tasks.ValueTask); await new System.Threading.Tasks.ValueTask(); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Item { } public static async System.Threading.Tasks.Task<Item> M(System.Threading.Tasks.Task<Item>[] items) { Item? last = null; foreach (var task in items) { try { last = await task.ConfigureAwait(false); } catch (System.Exception) { } } return last!; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Item { } public partial class Client { public partial System.Threading.Tasks.Task<Item> GetAsync(int id); public partial System.Threading.Tasks.Task SendAsync(int id); } public partial class Client { public partial async System.Threading.Tasks.Task<Item> GetAsync(int id) { await System.Threading.Tasks.Task.Yield(); return new Item(); } public partial async System.Threading.Tasks.Task SendAsync(int id) { await System.Threading.Tasks.Task.Yield(); } } public static async System.Threading.Tasks.Task<Item> M(Client c, int id) { await c.SendAsync(id); return await c.GetAsync(id); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Item { } public struct Worker { public int Id; public async System.Threading.Tasks.Task<Item> LoadAsync() { await System.Threading.Tasks.Task.Yield(); return new Item[,] { { new Item() } }[0, 0]; } public static async System.Threading.Tasks.Task RunAsync() { await System.Threading.Tasks.Task.Yield(); _ = new int[,] { { 1 } }; } } public static async System.Threading.Tasks.Task<Item> M(Worker w) { await Worker.RunAsync(); return await w.LoadAsync(); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Item { } public interface ILoader { static async System.Threading.Tasks.Task<Item> LoadAsync() { await System.Threading.Tasks.Task.Yield(); return new Item[,] { { new Item() } }[0, 0]; } static async System.Threading.Tasks.Task ResetAsync() { await System.Threading.Tasks.Task.Yield(); _ = new int[,] { { 1 } }; } } public static async System.Threading.Tasks.Task<Item> M() { await ILoader.ResetAsync(); return await ILoader.LoadAsync(); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Item { } static async System.Threading.Tasks.Task<Item> LoadAsync() { await System.Threading.Tasks.Task.Yield(); return new Item[,] { { new Item() } }[0, 0]; } static async System.Threading.Tasks.Task RunAsync() { await System.Threading.Tasks.Task.Yield(); _ = new int[,] { { 1 } }; } public static async System.Threading.Tasks.Task<Item> M(bool capture, bool cond) { await RunAsync().ConfigureAwait(capture); return await (cond ? LoadAsync() : LoadAsync()); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Item { } static async System.Threading.Tasks.Task<Item> SendAsync(dynamic payload) { await System.Threading.Tasks.Task.Yield(); return new Item(); } static async System.Threading.Tasks.Task ProcessAsync(byte[][] chunks) { await System.Threading.Tasks.Task.Yield(); _ = new int[,] { { chunks.Length } }; } public static async System.Threading.Tasks.Task<Item> M(Item item, byte[][] chunks) { await ProcessAsync(chunks); return await SendAsync(item); }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public class BaseItem { } public sealed class DerivedItem : BaseItem { } public static class Helper { private static readonly int Seed = System.Environment.TickCount; public static async System.Threading.Tasks.Task<DerivedItem> LoadAsync(int key) { await System.Threading.Tasks.Task.Yield(); return new DerivedItem(); } } public static async System.Threading.Tasks.Task<BaseItem> M(int key) => await Helper.LoadAsync(key);",
        "(lowers exactly)"
    )]
    [TestCase(
        "public sealed class Item { } public struct ClassAwaitable { public ClassAwaiter GetAwaiter() => default; } public struct ClassAwaiter : System.Runtime.CompilerServices.INotifyCompletion { public bool IsCompleted => true; public Item GetResult() => new Item(); public void OnCompleted(System.Action c) { } } public struct VoidAwaitable { public VoidAwaiter GetAwaiter() => default; } public struct VoidAwaiter : System.Runtime.CompilerServices.INotifyCompletion { public bool IsCompleted => true; public void GetResult() { } public void OnCompleted(System.Action c) { } } public static async System.Threading.Tasks.Task<Item> M(ClassAwaitable a, VoidAwaitable v) { await v; return await a; }",
        "(lowers exactly)"
    )]
    [TestCase(
        "public struct AsyncResource : System.IAsyncDisposable { public int N; public async System.Threading.Tasks.ValueTask DisposeAsync() { await System.Threading.Tasks.Task.Yield(); _ = new int[,] { { N } }; } } public static async System.Threading.Tasks.Task M(AsyncResource r) { await using (r) { } }",
        "(lowers exactly)"
    )]
    public void AwaitClassAndVoidScenariosLowerExactlyInCensus(string member, string expected)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(expected);

        var (compilation, declaration) = Compile("public sealed class C { " + member + " }");
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var labels = BlockerCensus.Blockers(compilation, declaration, token);
        Assert.That(labels, Is.EqualTo(new[] { expected }), string.Join(" ; ", labels));
    }

    [Test]
    public void ExplicitInterfaceAsyncLocalFunctionAwaitsLowerExactlyInCensus()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string source = """
            public sealed class Item { }
            public interface IService
            {
                System.Threading.Tasks.Task<Item> LoadAsync(Item[] items);
                System.Threading.Tasks.Task RunAsync(Item[] items);
            }
            public sealed class Service : IService
            {
                async System.Threading.Tasks.Task<Item> IService.LoadAsync(Item[] items)
                {
                    return await Core();
                    async System.Threading.Tasks.Task<Item> Core()
                    {
                        await System.Threading.Tasks.Task.Yield();
                        return new Item[,] { { items[0] } }[0, 0];
                    }
                }
                async System.Threading.Tasks.Task IService.RunAsync(Item[] items)
                {
                    await Core();
                    async System.Threading.Tasks.Task Core()
                    {
                        await System.Threading.Tasks.Task.Yield();
                        _ = new Item[,] { { items[0] } };
                    }
                }
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "census-await",
            [tree],
            TrustedPlatformAssemblyPaths.References,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        Assert.That(compilation.GetDiagnostics(token).Where(static d => d.Severity == DiagnosticSeverity.Error), Is.Empty);

        var methods = tree
            .GetRoot(token)
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Where(static method => method.ExplicitInterfaceSpecifier != null)
            .ToArray();
        Assert.That(methods, Has.Length.EqualTo(2));
        foreach (var method in methods)
        {
            var labels = BlockerCensus.Blockers(compilation, method, token);
            Assert.That(labels, Is.EqualTo(ExactRow), string.Join(" ; ", labels));
        }
    }
}
