using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Analyzer;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Ir;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class ResourceForkJoinProjectionTests
{
    [TestCase("for(int i=0;i<count;i++){}")]
    [TestCase("for(int i=0;i<count;i++){var value=new int[2];}")]
    [TestCase("Leaf(count);", "static void Leaf(int n) {for(int i=0;i<n;i++) {}}")]
    public async Task EveryChildHasSeparateExactTypedAndCostOwnership(string body, string extra = "")
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(extra);

        var (compilation, method) = await CreateAsync(body, extra);
        var result = CompilerForkJoinResourceLowering.Lower(method, compilation, "root", TestContext.CurrentContext.CancellationToken);

        Assert.That(result.UnknownReason, Is.Null);
        Assert.That(result.Projection, Is.Not.Null);

        var projection = result.Projection!;

        Assert.That(projection.RootCallableId, Is.EqualTo("root"));
        Assert.That(projection.FrameworkAssemblyIdentity, Does.Contain("System.Private.CoreLib"));
        Assert.That(projection.Children.Length, Is.EqualTo(2));
        Assert.That(projection.Children[0].Owner.CallableId, Is.EqualTo("root:fork-child:0"));
        Assert.That(projection.Children[1].Owner.CallableId, Is.EqualTo("root:fork-child:1"));
        Assert.That(projection.Children[0].Owner.Program.Factory, Is.Not.SameAs(projection.Children[1].Owner.Program.Factory));
        foreach (var child in projection.Children)
        {
            Assert.That(child.Owner.IsBodyAbstraction, Is.False);
            Assert.That(child.Owner.Result, Is.Null);
            Assert.That(child.Owner.Clauses, Is.Empty);
            Assert.That(child.Owner.ValidEffectClaimIds, Is.Empty);
            Assert.That(child.Owner.EffectsCompleteAtEntry, Is.True);
            Assert.That(child.Cost, Is.Not.Null);
            Assert.That(
                child.Owner.Program.Blocks.SelectMany(static block => block.Instructions),
                Has.Some.Matches<IrInstruction>(instruction =>
                    instruction is IrBranchInstruction
                    && child.Owner.Program.Factory.GetOperationInfo(instruction.Operation).Description is { } description
                    && child.Owner.Program.Factory.GetString(description) == IrSourceLoopEntry.GuardMarker
                )
            );
        }
    }

    [Test]
    public async Task NamedArgumentsPreserveFormalOrdinalsAndRootIdentity()
    {
        var source =
            "using System.Threading.Tasks; public static class C { "
            + "public static Task Root(int n,int m) => Task.WhenAll(Task.Run(()=>Child(right:m,left:n)),Task.Run(()=>Child(-3,n))); "
            + "static void Child(int left,int right) {for(int i=0;i<left;i++) {}} }";
        var (compilation, method) = await CompileAsync(source);
        var projection = CompilerForkJoinResourceLowering
            .Lower(method, compilation, "root", TestContext.CurrentContext.CancellationToken)
            .Projection!;

        Assert.That(projection, Is.Not.Null);
        Assert.That(
            projection.Children[0].Arguments,
            Is.EqualTo(new[] { new CompilerForkJoinArgument(1, 1, null), new CompilerForkJoinArgument(0, 0, null) })
        );
        Assert.That(
            projection.Children[1].Arguments,
            Is.EqualTo(new[] { new CompilerForkJoinArgument(0, null, -3), new CompilerForkJoinArgument(1, 0, null) })
        );
    }

    [TestCase("while(true) {}")]
    [TestCase("System.Console.WriteLine(count);")]
    [TestCase("Shared=count;", "static int Shared;")]
    [TestCase("for(int i=0;i<Shared;i++) {}", "static int Shared;")]
    [TestCase("Contract.Requires(count>=0); for(int i=0;i<count;i++) {}", "", "using SharpProof.Attributes;")]
    [TestCase("for(int i=0;i<count;i++) {}", "[System.Runtime.CompilerServices.ModuleInitializer] public static void Initialize() {}")]
    [TestCase("Leaf(count);", "static void Leaf(int n) {Contract.Requires(n>=0); for(int i=0;i<n;i++) {}}", "using SharpProof.Attributes;")]
    public async Task UnsupportedChildLeavesNoPartialProjection(string body, string extra = "", string imports = "")
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(extra);
        ArgumentNullException.ThrowIfNull(imports);

        var (compilation, method) = await CreateAsync(body, extra, imports);
        var result = CompilerForkJoinResourceLowering.Lower(method, compilation, "root", TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Projection, Is.Null);
        Assert.That(result.UnknownReason, Is.Not.Null.And.Not.Empty);
    }

    [Test]
    public async Task OneUnsupportedLaterChildCannotPublishTheFirstChild()
    {
        var (compilation, method) = await CompileAsync(
            "using System.Threading.Tasks; public static class C { public static Task Root(int n) => Task.WhenAll(Task.Run(()=>Good(n)),Task.Run(()=>Bad(n))); static void Good(int n) {for(int i=0;i<n;i++){}} static void Bad(int n) {while(true){}} }"
        );
        var result = CompilerForkJoinResourceLowering.Lower(method, compilation, "root", TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Projection, Is.Null);
        Assert.That(result.UnknownReason, Does.StartWith("ForkJoinChildCostUnknown:"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task EnclosingChildInitializerRejectsTheWholeProjection(bool initializeOuter)
    {
        var initializer = initializeOuter ? "static Outer() { var allocated = new int[3]; }" : "";
        var (compilation, method) = await CompileAsync(
            """
            using System.Threading.Tasks;
            public static class C {
                public static Task Root(int n) => Task.WhenAll(
                    Task.Run(()=>Good(n)), Task.Run(()=>Outer.Nested.Child(n)));
                static void Good(int count) { for(int i=0;i<count;i++) {} }
            }
            public static class Outer {
            """
                + initializer
                + """
                    public static class Nested {
                        public static void Child(int count) { for(int i=0;i<count;i++) {} }
                    }
                }
                """
        );
        var result = CompilerForkJoinResourceLowering.Lower(method, compilation, "root", TestContext.CurrentContext.CancellationToken);
        if (initializeOuter)
        {
            Assert.That(
                result.Projection,
                Is.Null,
                "The clean first child cannot survive an unknown enclosing initializer on the second child."
            );
            Assert.That(result.UnknownReason, Is.EqualTo("ForkJoinEntryInitializationUnknown"));
            return;
        }

        Assert.That(result.UnknownReason, Is.Null);
        Assert.That(result.Projection, Is.Not.Null);
        Assert.That(result.Projection!.Children.Length, Is.EqualTo(2));
        Assert.That(result.Projection.Children[1].Owner.CallableId, Is.EqualTo("root:fork-child:1"));
    }

    [Test]
    public async Task AggregateChildWorkHasAFiniteProjectionBudget()
    {
        var body = "int value=count;" + string.Concat(Enumerable.Repeat("value++;", 300));
        var calls = string.Join(",", Enumerable.Repeat("Task.Run(()=>Child(n))", 16));
        var (compilation, method) = await CompileAsync(
            "using System.Threading.Tasks; public static class C {public static Task Root(int n)=>Task.WhenAll("
                + calls
                + "); static void Child(int count) {"
                + body
                + "}} "
        );
        var result = CompilerForkJoinResourceLowering.Lower(method, compilation, "root", TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Projection, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo("ForkJoinProjectionBudgetExceeded"));
    }

    [Test]
    public async Task CancellationAndForeignOwnershipAreNotConvertedIntoChildren()
    {
        var (compilation, method) = await CreateAsync("for(int i=0;i<count;i++){}");
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        Action lower = () =>
        {
            _ = CompilerForkJoinResourceLowering.Lower(method, compilation, "root", cancellation.Token);
        };

        Assert.Throws<OperationCanceledException>(lower);

        var result = CompilerForkJoinResourceLowering.Lower(
            method,
            compilation.RemoveAllSyntaxTrees(),
            "root",
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Projection, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo("ForkJoinShapeUnsupported"));
    }

    [TestCase(OptimizationLevel.Debug, false)]
    [TestCase(OptimizationLevel.Release, false)]
    [TestCase(OptimizationLevel.Debug, true)]
    [TestCase(OptimizationLevel.Release, true)]
    public async Task CarrierCaptureUsesEmittedFields(OptimizationLevel optimization, bool configured)
    {
        var (initial, _) = await CompileAsync(
            "using System.Threading.Tasks; public static class C { public static "
                + (configured ? "async Task" : "Task")
                + " Root(int n) => "
                + (configured ? "await " : "")
                + "Task.WhenAll(Task.Run(()=>Child(n)),Task.Run(()=>Child(3)))"
                + (configured ? ".ConfigureAwait(false)" : "")
                + "; static void Child(int n) {} }"
        );
        var compilation = initial.WithOptions(initial.Options.WithOptimizationLevel(optimization));
        var method = compilation.GetTypeByMetadataName("C")!.GetMembers("Root").OfType<IMethodSymbol>().Single();
        var capture = new CompilerTaskCarrierCollector(compilation).Capture(method, "root", TestContext.CurrentContext.CancellationToken);

        Assert.That(capture.UnknownReason, Is.Null);
        Assert.That(capture.Shapes, Is.Not.Null);
        Assert.That(capture.Shapes!.RootCallableId, Is.EqualTo("root"));
        Assert.That(capture.Shapes.ModuleSha256, Has.Length.EqualTo(64));
        Assert.That(capture.Shapes.CompilerIdentity, Does.Contain("Microsoft.CodeAnalysis.CSharp"));
        Assert.That(capture.Shapes.MatchedCallbacks, Is.EqualTo(2));
        Assert.That(capture.Shapes.CallbackFrames.SelectMany(static frame => frame.Fields), Does.Contain(ResourceStorageKind.Word32));
        Assert.That(capture.Shapes.StateMachine != null, Is.EqualTo(configured));
        if (configured)
        {
            Assert.That(capture.Shapes.StateMachine!.IsValueType, Is.EqualTo(optimization == OptimizationLevel.Release));
            Assert.That(capture.Shapes.StateMachine.Fields, Does.Contain(ResourceStorageKind.Reference));
        }
    }

    [Test]
    public async Task CarrierCapturePreservesCancellationAndRejectsEmissionErrors()
    {
        var (compilation, method) = await CreateAsync("");
        var collector = new CompilerTaskCarrierCollector(compilation);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();
        Action capture = () =>
        {
            _ = collector.Capture(method, "root", cancellation.Token);
        };

        Assert.Throws<OperationCanceledException>(capture);
        Assert.That(collector.Capture(method, "root", TestContext.CurrentContext.CancellationToken).Shapes, Is.Not.Null);

        var broken = compilation.AddSyntaxTrees(
            CSharpSyntaxTree.ParseText(
                "public class Broken { Missing value; }",
                (CSharpParseOptions)compilation.SyntaxTrees.First().Options
            )
        );
        var brokenMethod = broken.GetTypeByMetadataName("C")!.GetMembers("Root").OfType<IMethodSymbol>().Single();
        var failure = new CompilerTaskCarrierCollector(broken).Capture(brokenMethod, "root", TestContext.CurrentContext.CancellationToken);

        Assert.That(failure.Shapes, Is.Null);
        Assert.That(failure.UnknownReason, Is.EqualTo("TaskCarrierEmissionFailed"));
    }

    [Test]
    public async Task CarrierCaptureReturnsUnknownBeforeOversizedEmission()
    {
        var (initial, _) = await CreateAsync("");
        var compilation = initial.AddSyntaxTrees(
            CSharpSyntaxTree.ParseText("/*" + new string('x', 1024 * 1024) + "*/", (CSharpParseOptions)initial.SyntaxTrees.First().Options)
        );
        var method = compilation.GetTypeByMetadataName("C")!.GetMembers("Root").OfType<IMethodSymbol>().Single();
        var capture = new CompilerTaskCarrierCollector(compilation).Capture(method, "root", TestContext.CurrentContext.CancellationToken);

        Assert.That(capture.Shapes, Is.Null);
        Assert.That(capture.UnknownReason, Is.EqualTo("TaskCarrierEmissionBudgetExceeded"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CarrierEmissionCachePreservesNestedNamespaceOwnership(bool configured)
    {
        var (compilation, method) = await CompileAsync(
            "using System.Threading.Tasks; namespace A.B { public class Outer { public static class Inner { "
                + "public static "
                + (configured ? "async " : "")
                + "Task Root(int n) => "
                + (configured ? "await " : "")
                + "Task.WhenAll(Task.Run(()=>Child(n)),Task.Run(()=>Child(3)))"
                + (configured ? ".ConfigureAwait(false)" : "")
                + "; static void Child(int n) {} } } }"
        );
        var collector = new CompilerTaskCarrierCollector(compilation);
        var first = collector.Capture(method, "first", TestContext.CurrentContext.CancellationToken);
        var second = collector.Capture(method, "second", TestContext.CurrentContext.CancellationToken);

        Assert.That(first.UnknownReason, Is.Null);
        Assert.That(second.UnknownReason, Is.Null);
        Assert.That(first.Shapes!.RootCallableId, Is.EqualTo("first"));
        Assert.That(second.Shapes!.RootCallableId, Is.EqualTo("second"));
        Assert.That(second.Shapes.ModuleSha256, Is.EqualTo(first.Shapes.ModuleSha256));
        Assert.That(second.Shapes.CallbackFrames.Select(static frame => frame.MetadataName), Has.Some.StartsWith("A.B.Outer+Inner+"));
    }

    [Test]
    public async Task CarrierCaptureRejectsUnsupportedRootIdentityBeforeEmission()
    {
        var (compilation, method) = await CreateAsync("");
        var capture = new CompilerTaskCarrierCollector(compilation).Capture(method, " ", TestContext.CurrentContext.CancellationToken);

        Assert.That(capture.Shapes, Is.Null);
        Assert.That(capture.UnknownReason, Is.EqualTo("TaskCarrierRootUnsupported"));
    }

    [Test]
    public async Task CarrierCaptureRejectsAmbiguousEmittedParameterModes()
    {
        var (compilation, method) = await CreateAsync("", "public static Task Root(ref int n) => Task.CompletedTask;");
        var capture = new CompilerTaskCarrierCollector(compilation).Capture(method, "root", TestContext.CurrentContext.CancellationToken);

        Assert.That(capture.Shapes, Is.Null);
        Assert.That(capture.UnknownReason, Is.EqualTo("TaskCarrierRootMetadataAmbiguous"));
    }

    [TestCase("types", "TaskCarrierMetadataBudgetExceeded")]
    [TestCase("callbacks", "TaskCarrierCallbackMetadataUnsupported")]
    [TestCase("fields", "TaskCarrierMetadataBudgetExceeded")]
    public async Task CarrierMetadataBudgetsRejectTheWholeCapture(string budget, string reason)
    {
        ArgumentNullException.ThrowIfNull(budget);
        ArgumentNullException.ThrowIfNull(reason);

        var extra = new System.Text.StringBuilder();
        if (budget == "types")
        {
            for (var index = 0; index < 4100; index++)
            {
                extra.Append("private class Nested").Append(index).Append(" {} ");
            }
        }
        else
        {
            var methods = budget == "callbacks" ? 33 : 8;
            for (var index = 0; index < methods; index++)
            {
                var arity = budget == "callbacks" ? index + 2 : index + 300;
                var parameters = string.Join(",", Enumerable.Range(0, arity).Select(static ordinal => "int p" + ordinal));
                var arguments = string.Join(",", Enumerable.Range(0, arity).Select(static ordinal => "p" + ordinal));
                extra
                    .Append("public static Task Root(")
                    .Append(parameters)
                    .Append(") => Task.WhenAll(Task.Run(()=>Sink(")
                    .Append(arguments)
                    .Append(")),Task.Run(()=>Sink(")
                    .Append(arguments)
                    .Append("))); static void Sink(")
                    .Append(parameters)
                    .Append(") {} ");
            }
        }
        var (compilation, method) = await CreateAsync("", extra.ToString());
        var capture = new CompilerTaskCarrierCollector(compilation).Capture(method, "root", TestContext.CurrentContext.CancellationToken);

        Assert.That(capture.Shapes, Is.Null);
        Assert.That(capture.UnknownReason, Is.EqualTo(reason));
    }

    [TestCase("short", (int)ResourceStorageKind.Word16)]
    [TestCase("char", (int)ResourceStorageKind.Word16)]
    [TestCase("long", (int)ResourceStorageKind.Word64)]
    [TestCase("double", (int)ResourceStorageKind.Word64)]
    [TestCase("nint", (int)ResourceStorageKind.NativeInteger)]
    [TestCase("nuint", (int)ResourceStorageKind.NativeInteger)]
    public async Task CarrierCaptureIncludesPrimitiveFieldsFromUncalledOverloads(string type, int storage)
    {
        ArgumentNullException.ThrowIfNull(type);

        var (compilation, method) = await CreateAsync(
            "",
            "public static Task Root(" + type + " value) => Task.Run(()=>System.GC.KeepAlive(value));"
        );
        var capture = new CompilerTaskCarrierCollector(compilation).Capture(method, "root", TestContext.CurrentContext.CancellationToken);

        Assert.That(capture.UnknownReason, Is.Null);
        Assert.That(capture.Shapes, Is.Not.Null);
        Assert.That(capture.Shapes!.MatchedCallbacks, Is.EqualTo(3));
        Assert.That(capture.Shapes.CallbackFrames.SelectMany(static frame => frame.Fields), Does.Contain((ResourceStorageKind)storage));
    }

    [Test]
    public async Task UnmodeledCapturedValuesInAnOverloadPreventPartialCarrierEvidence()
    {
        var (compilation, method) = await CreateAsync(
            "",
            "public static Task Root(decimal value) => Task.Run(()=>System.GC.KeepAlive(value));"
        );
        var capture = new CompilerTaskCarrierCollector(compilation).Capture(method, "root", TestContext.CurrentContext.CancellationToken);

        Assert.That(capture.Shapes, Is.Null);
        Assert.That(capture.UnknownReason, Is.EqualTo("TaskCarrierCallbackStorageUnsupported"));
    }

    private static async Task<(CSharpCompilation Compilation, IMethodSymbol Method)> CreateAsync(
        string body,
        string extra = "",
        string imports = ""
    )
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(extra);
        ArgumentNullException.ThrowIfNull(imports);
        return await CompileAsync(
            imports
                + " using System.Threading.Tasks; public static class C {public static Task Root(int n) => Task.WhenAll(Task.Run(()=>Child(n)),Task.Run(()=>Child(3))); static void Child(int count) {"
                + body
                + "} "
                + extra
                + "}"
        );
    }

    private static async Task<(CSharpCompilation Compilation, IMethodSymbol Method)> CompileAsync(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var compilation = AnalyzerTestHost.CreateCompilation(source, []);
        CompilationAssert.NoErrors(compilation);
        var tree = compilation.SyntaxTrees.Single();
        var declaration = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Where(static method =>
                method.Identifier.ValueText == "Root"
                && method.ParameterList.Parameters.All(static parameter => parameter.Modifiers.Count == 0)
            )
            .OrderBy(static method => method.ParameterList.Parameters.Count)
            .First();
        return (compilation, (IMethodSymbol)compilation.GetSemanticModel(tree).GetDeclaredSymbol(declaration)!);
    }
}
