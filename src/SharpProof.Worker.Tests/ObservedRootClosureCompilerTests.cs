using System.Buffers.Binary;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Frontend;
using SharpProof.Frontend.Host;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ObservedRootClosureCompilerTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void NestedPreludeDelegateAddsRootFrameCache(bool release)
    {
        const string source =
            "public static class Subject { public static System.Func<int> Target(int n) { "
            + "System.Func<System.Func<int>> first=()=>{static void Local(){} Local();return()=>n;}; return()=>n; } }";
        var compilation = TestCompilation.Create("PreludeClosureFrame", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("PreludeClosureFrame", isCollectible: true);
        try
        {
            var method = runtime.LoadFromStream(image).GetType("Subject")!.GetMethod("Target")!;
            var result = (Delegate)method.Invoke(null, [7])!;
            var fields = result.Target!.GetType().GetFields(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
            Assert.That(fields.Count(static field => field.FieldType == typeof(int)), Is.EqualTo(1));
            Assert.That(fields.Count(static field => field.FieldType == typeof(Func<int>)), Is.EqualTo(1));
        }
        finally
        {
            runtime.Unload();
        }
    }

    [TestCase(false, "both-deferred")]
    [TestCase(true, "both-deferred")]
    [TestCase(false, "one-root-one-deferred")]
    [TestCase(true, "one-root-one-deferred")]
    [TestCase(false, "separate-scopes")]
    [TestCase(true, "separate-scopes")]
    [TestCase(false, "root-only-child-under-deferred")]
    [TestCase(true, "root-only-child-under-deferred")]
    public async Task DeferredSiblingTreesMatchEmittedRootFrameFields(bool release, string shape)
    {
        var (resultType, body, expectedCaches) = shape switch
        {
            "both-deferred" => (
                "System.Func<System.Action>",
                "=>()=>{int later=0;System.Action first=()=>System.GC.KeepAlive(value+later);System.Action second=()=>System.GC.KeepAlive(value+later);return first;};",
                0
            ),
            "one-root-one-deferred" => (
                "System.Func<int>",
                "=>()=>{int later=0;System.Func<int> first=()=>value;System.Func<int> second=()=>value+later;return first()+second();};",
                1
            ),
            "separate-scopes" => (
                "System.Func<int>",
                "=>()=>{System.Func<int> first=()=>{int a=0;return((System.Func<int>)(()=>value+a))();};System.Func<int> second=()=>{int b=0;return((System.Func<int>)(()=>value+b))();};return first()+second();};",
                2
            ),
            "root-only-child-under-deferred" => (
                "System.Func<int>",
                "=>()=>{int later=0;System.Func<int> outer=()=>{System.Func<int> inner=()=>value;return inner()+later;};return outer();};",
                1
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
        var source = "public static class Subject { public static " + resultType + " Target(int value) " + body + " }";
        var compilation = TestCompilation.Create("SiblingClosureCompiler", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        var tree = compilation.SyntaxTrees.Single();
        var declaration = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var methodSymbol = (IMethodSymbol)CompilationModelProvider.GetSemanticModel(compilation, tree).GetDeclaredSymbol(declaration)!;
        var plan = RootParameterClosurePlan.TryCreate(methodSymbol, compilation, TestContext.CurrentContext.CancellationToken);

        Assert.That(plan, Is.Not.Null);
        Assert.That(plan!.Fields.Length, Is.EqualTo(1 + expectedCaches));

        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("SiblingClosureCompiler", isCollectible: true);
        try
        {
            var method = runtime.LoadFromStream(image).GetType("Subject")!.GetMethod("Target")!;
            var bytes = method.GetMethodBody()!.GetILAsByteArray()!;
            var first = 0;
            while (bytes[first] == 0)
            {
                first++;
            }
            Assert.That(bytes[first], Is.EqualTo(0x73));
            var token = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(first + 1, 4));
            var constructor = method.Module.ResolveMethod(token)!;
            var fields = constructor.DeclaringType!.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.That(fields.Length, Is.EqualTo(plan.Fields.Length));
            Assert.That(fields.Count(static field => field.FieldType == typeof(int)), Is.EqualTo(1));
            Assert.That(fields.Count(static field => field.FieldType.IsSubclassOf(typeof(Delegate))), Is.EqualTo(expectedCaches));
        }
        finally
        {
            runtime.Unload();
        }
    }

    [TestCase(false, "return")]
    [TestCase(true, "return")]
    [TestCase(false, "zero-loop")]
    [TestCase(true, "zero-loop")]
    [TestCase(false, "early-throw")]
    [TestCase(true, "early-throw")]
    [TestCase(false, "unused-body")]
    [TestCase(true, "unused-body")]
    [TestCase(false, "dead-body")]
    [TestCase(true, "dead-body")]
    [TestCase(false, "nameof")]
    [TestCase(true, "nameof")]
    [TestCase(false, "local")]
    [TestCase(true, "local")]
    [TestCase(false, "local-array")]
    [TestCase(true, "local-array")]
    public async Task RootCaptureFramesPrecedeUserControlFlow(bool release, string shape)
    {
        ArgumentNullException.ThrowIfNull(shape);

        var body = shape switch
        {
            "return" => "return () => value;",
            "local" => "int copied=value; return () => copied;",
            "local-array" => "int[] copied=new int[1]; return () => copied.Length;",
            "zero-loop" => "System.Func<int> last=null; for(int i=0;i<value;i++) { last=() => value; } return last;",
            "early-throw" => "if(value<0) { throw Failure; } return () => value;",
            "nameof" => "return () => nameof(value).Length;",
            "unused-body" => "return () => { int copied=value; };",
            "dead-body" => "return () => { if(false) { System.GC.KeepAlive(value); } };",
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
        var resultType = shape is "unused-body" or "dead-body" ? "System.Action" : "System.Func<int>";
        var source =
            "public static class Subject { static readonly System.Exception Failure=new System.Exception(); "
            + "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.NoOptimization)] "
            + "public static "
            + resultType
            + " Target(int value) { "
            + body
            + " } }";
        var compilation = TestCompilation.Create("RootClosureCompiler", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        var tree = compilation.SyntaxTrees.Single();
        var declaration = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var methodSymbol = (IMethodSymbol)CompilationModelProvider.GetSemanticModel(compilation, tree).GetDeclaredSymbol(declaration)!;
        var plan = RootParameterClosurePlan.TryCreate(methodSymbol, compilation, TestContext.CurrentContext.CancellationToken);
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("RootClosureCompiler", isCollectible: true);
        try
        {
            var method = runtime.LoadFromStream(image).GetType("Subject")!.GetMethod("Target")!;
            var bytes = method.GetMethodBody()!.GetILAsByteArray()!;
            var first = 0;
            while (bytes[first] == 0)
            {
                first++;
            }
            var entryFrame = bytes[first] == 0x73;
            if (shape is "zero-loop" or "early-throw")
            {
                Assert.That(plan, Is.Null);
                Assert.That(entryFrame, Is.True);
            }
            else
            {
                Assert.That(plan is not null, Is.EqualTo(entryFrame));
            }
            if (shape is "return" or "nameof")
            {
                Assert.That(entryFrame, Is.EqualTo(shape == "return"));
            }
            if (entryFrame)
            {
                var token = BinaryPrimitives.ReadInt32LittleEndian(bytes.AsSpan(first + 1, 4));
                var constructor = method.Module.ResolveMethod(token)!;
                Assert.That(constructor.IsConstructor, Is.True);
                Assert.That(constructor.DeclaringType!.IsDefined(typeof(CompilerGeneratedAttribute), inherit: false), Is.True);
                Assert.That(
                    constructor
                        .DeclaringType.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance)
                        .Select(static field => field.FieldType),
                    Is.EquivalentTo(
                        shape == "zero-loop" ? new[] { typeof(int), typeof(Func<int>) }
                        : shape == "local-array" ? new[] { typeof(int[]) }
                        : new[] { typeof(int) }
                    )
                );
            }
            var target = method.CreateDelegate<Func<int, object?>>();
            for (var warm = 0; warm < 16; warm++)
            {
                GC.KeepAlive(target(0));
            }
            var before = GC.GetAllocatedBytesForCurrentThread();
            object? result = null;
            for (var repeat = 0; repeat < 32; repeat++)
            {
                result = target(0);
                GC.KeepAlive(result);
            }
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            Assert.That(
                allocated,
                Is.EqualTo(
                    !entryFrame ? 0
                    : shape == "zero-loop" ? 32 * 32
                    : shape == "local-array" ? 32 * 120
                    : 32 * 88
                )
            );
        }
        finally
        {
            runtime.Unload();
        }
    }
}
