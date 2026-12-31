using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class InitializerBoundaryTests
{
    [TestCase("", true)]
    [TestCase(
        "private static int s_value; private Held(ref int other) { _value = other; } public Held(char c) : this(ref s_value) { }",
        false
    )]
    public void ARefArgumentInACachedTypeLeavesItMutable(string members, bool immutable)
    {
        var compilation = Compile(
            "public static class Owner { private static readonly Held Cache = new Held(1); } "
                + "public sealed class Held { private readonly int _value; public Held(int value) { _value = value; } "
                + members
                + " }"
        );
        var field = compilation.GetTypeByMetadataName("Owner")!.GetMembers("Cache").OfType<IFieldSymbol>().Single();

        Assert.That(
            TypeInitialization.HoldsImmutableValue(compilation, field, TestContext.CurrentContext.CancellationToken),
            Is.EqualTo(immutable)
        );
    }

    [Test]
    public async Task ABaseCallThatDoesNotBindForwardsNothing()
    {
        var compilation = Compile(
            "public sealed class E : System.InvalidOperationException { public E(int x) : base(x) { } } "
                + "public static class C { public static object Make() => new E(1); }"
        );
        var tree = compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ObjectCreationExpressionSyntax>()
            .Single();
        var creation = (IObjectCreationOperation)compilation.GetSemanticModel(tree).GetOperation(syntax)!;

        Assert.That(
            CSharpOperationSemantics.ForwardedCoreExceptionConstructor(creation, compilation, TestContext.CurrentContext.CancellationToken),
            Is.Null
        );
    }

    [Test]
    public async Task APrimaryConstructorCaptureHasNoBodyToScan()
    {
        var compilation = Compile("public sealed class C(int x) { public System.Func<int> F = () => x; }");
        var tree = compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ParenthesizedLambdaExpressionSyntax>()
            .Single();
        var lambda = compilation.GetSemanticModel(tree).GetOperation(syntax)!;
        var creation = (IDelegateCreationOperation)lambda.Parent!;

        Assert.That(AnonymousFunctionCreation.Captures(creation, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [Test]
    public void AConstructorChainIsFollowedToItsEndPastTheFormerDepthBound()
    {
        var chain = string.Concat(
            Enumerable
                .Range(1, 17)
                .Select(static count =>
                    "public C("
                    + string.Join(", ", Enumerable.Range(0, count).Select(static index => "int p" + index))
                    + ") : this("
                    + string.Join(", ", Enumerable.Range(0, count - 1).Select(static index => "p" + index))
                    + ") { } "
                )
        );
        var compilation = Compile("public sealed class C { public C() { } " + chain + "}");
        var longest = compilation
            .GetTypeByMetadataName("C")!
            .InstanceConstructors.OrderByDescending(static constructor => constructor.Parameters.Length)
            .First();

        // The 16-hop chain ends at the empty parameterless constructor,
        // which does not dispatch; the former depth bound assumed dispatch.
        Assert.That(
            CSharpOperationSemantics.ConstructorDispatchesOnThis(longest, compilation, TestContext.CurrentContext.CancellationToken),
            Is.False
        );
    }

    [Test]
    public async Task ABodyWrittenTwiceIsNotLowered()
    {
        var compilation = Compile("public static class C { public static int Target(int x) { return x; } => 0; }");
        var tree = compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var model = compilation.GetSemanticModel(tree);
        var graph = ControlFlowGraph.Create(syntax, model, TestContext.CurrentContext.CancellationToken)!;
        var context = new TotalLoweringContext(new SharpProof.Ir.IrFactory(), model.GetDeclaredSymbol(syntax)!);

        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, resolveIl: null, cancellationToken: default);

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public async Task AnIdentityCastDoesNotHideAnInterpolationHole()
    {
        var compilation = Compile("public static class C { public static string Make(string a, string b) => $\"{(string)(a + b)}{a}\"; }");
        var tree = compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<BinaryExpressionSyntax>()
            .Single();

        Assert.That(
            CSharpOperationSemantics.IsStringOnlyInterpolationHole(compilation.GetSemanticModel(tree).GetOperation(syntax)!),
            Is.True
        );
    }

    [TestCase("public static System.Func<int> Target(object o) { var found = o is var seen; return () => seen is null ? 0 : 1; }")]
    [TestCase(
        "public static System.Func<int> Target(int x) { var start = x; return () => start.Read(); } public static int Read(this in int value) => value;"
    )]
    public void AClosureFrameOutsideTheRootShapeIsNotPlanned(string members)
    {
        var compilation = Compile("public static class Subject { " + members + " }");
        var method = compilation.GetTypeByMetadataName("Subject")!.GetMembers("Target").OfType<IMethodSymbol>().Single();

        Assert.That(RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [TestCase(6, false)]
    [TestCase(1000, true)]
    public void AClosureBodyPastTheWorkAllowanceIsNotPlanned(int terms, bool refused)
    {
        var prelude = string.Join(" + ", Enumerable.Repeat("a", terms));
        var lambda = string.Join(" + ", Enumerable.Repeat("b", terms));
        var compilation = Compile(
            "public static class Subject { public static System.Func<int> Target(int a) { var b = "
                + prelude
                + "; return () => "
                + lambda
                + "; } }"
        );
        var method = compilation.GetTypeByMetadataName("Subject")!.GetMembers("Target").OfType<IMethodSymbol>().Single();

        Assert.That(
            RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken) == null,
            Is.EqualTo(refused)
        );
    }

    [Test]
    public async Task ALargeBodyOfCallsIsExactWithEveryCalleeUnexpanded()
    {
        const int count = 400;
        var calls = string.Concat(Enumerable.Repeat("x = Big(x); ", count));
        var body = string.Concat(Enumerable.Repeat("v++; ", 300));
        var compilation = Compile(
            "public static class C { public static int Target(int x) { "
                + calls
                + "return x; } static int Big(int v) { "
                + body
                + "return v; } }"
        );
        var tree = compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .First();
        var model = compilation.GetSemanticModel(tree);
        var graph = ControlFlowGraph.Create(syntax, model, TestContext.CurrentContext.CancellationToken)!;
        var context = new TotalLoweringContext(new SharpProof.Ir.IrFactory(), model.GetDeclaredSymbol(syntax)!)
        {
            AdmitsUnknownInitializerCalls = true,
            Compilation = compilation,
        };

        var lowered = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(
            lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<SharpProof.Ir.IrCallInstruction>().Count(),
            Is.EqualTo(count)
        );
    }

    [Test]
    public void TheBuiltInTypesIncludeBoolean()
    {
        var factory = new SharpProof.Ir.IrFactory();

        Assert.That(CSharpOperationSemantics.TryGetBuiltInType(factory, SpecialType.System_Boolean), Is.EqualTo(factory.BooleanType));
    }

    private static CSharpCompilation Compile(string source)
    {
        return CSharpCompilation.Create(
            "Boundaries",
            [CSharpSyntaxTree.ParseText(source)],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
    }
}
