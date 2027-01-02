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
    public void ForwardedArgumentsRunBeforeTheFilterAndFinally()
    {
        using var subject = TypedProgramSubject.Create(
            """
            int Target(int x)
            {
                try
                {
                    try { throw new Failure<int>(name: (x = 1) == 1 ? "key" : "other", detail: (x = 2) == 2 ? "bad" : "other"); }
                    finally { x = x * 10 + 4; }
                }
                catch (Failure<int>) when ((x = x * 10 + 3) == 23) { return x; }
            }
            """,
            """
            public sealed class Failure<T> : System.ArgumentException
            {
                public Failure(string detail, string name) : base(paramName: name, message: detail) { }
            }
            """
        );
        var lowered = subject.Lower();

        Assert.That(subject.Invoke([0]), Is.EqualTo(234));
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var replay = subject.Execute(lowered, [0]);
        Assert.That(replay.Status, Is.EqualTo(SharpProof.Ir.IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(234)));
    }

    [Test]
    public void CustomExceptionWithSideEffectFreeMembersLowersExactly()
    {
        using var subject = TypedProgramSubject.Create(
            """
            int Target(int x)
            {
                if (x < 0)
                {
                    throw new Failure("negative");
                }
                return x + Failure.Code;
            }
            """,
            """
            public sealed class Failure : System.InvalidOperationException
            {
                public const int Code = 1;
                public int Tag { get; }
                public static int Helper(int x) => x + 1;
                public Failure(string text) : base(text) { }
            }
            """
        );
        var lowered = subject.Lower();

        Assert.That(subject.Invoke([5]), Is.EqualTo(6));
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var replay = subject.Execute(lowered, [5]);
        Assert.That(replay.Status, Is.EqualTo(SharpProof.Ir.IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(6)));
        var thrown = subject.Execute(lowered, [-1]);
        Assert.That(thrown.Status, Is.EqualTo(SharpProof.Ir.IrProgramExecutionStatus.Exception));
    }

    [Test]
    public void CustomExceptionWithFieldInitializerIsNotForwarded()
    {
        using var subject = TypedProgramSubject.Create(
            """
            int Target(int x)
            {
                if (x < 0)
                {
                    throw new InitializedFailure("negative");
                }
                return x;
            }
            """,
            """
            public sealed class InitializedFailure : System.InvalidOperationException
            {
                public int Tag = Trigger();
                public static int Trigger() => throw new System.Exception("init");
                public InitializedFailure(string text) : base(text) { }
            }
            """
        );
        var lowered = subject.Lower();

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public void CustomExceptionWithOverrideAndPlainStaticFieldLowersExactly()
    {
        using var subject = TypedProgramSubject.Create(
            """
            int Target(int x)
            {
                if (x < 0)
                {
                    throw new Failure("negative");
                }
                return x + Failure.Code;
            }
            """,
            """
            public sealed class Failure : System.InvalidOperationException
            {
                public const int Code = 1;
                public static int Count;
                public override string ToString() => "Failure";
                public Failure(string text) : base(text) { }
            }
            """
        );
        var lowered = subject.Lower();

        Assert.That(subject.Invoke([5]), Is.EqualTo(6));
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var replay = subject.Execute(lowered, [5]);
        Assert.That(replay.Status, Is.EqualTo(SharpProof.Ir.IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(6)));
        var thrown = subject.Execute(lowered, [-1]);
        Assert.That(thrown.Status, Is.EqualTo(SharpProof.Ir.IrProgramExecutionStatus.Exception));
    }

    [Test]
    public void SwappedForwardedArgumentsRunBeforeTheFilterAndFinally()
    {
        using var subject = TypedProgramSubject.Create(
            """
            int Target(int x)
            {
                try
                {
                    try { throw new Failure(paramName: (x = 1) == 1 ? "key" : "other", message: (x = 2) == 2 ? "bad" : "other"); }
                    finally { x = x * 10 + 4; }
                }
                catch (Failure) when ((x = x * 10 + 3) == 23) { return x; }
            }
            """,
            """
            public sealed class Failure : System.ArgumentException
            {
                public Failure(string paramName, string message) : base(message, paramName) { }
            }
            """
        );
        var lowered = subject.Lower();

        Assert.That(subject.Invoke([0]), Is.EqualTo(234));
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var replay = subject.Execute(lowered, [0]);
        Assert.That(replay.Status, Is.EqualTo(SharpProof.Ir.IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(234)));
    }

    [Test]
    public void CustomExceptionWithStaticFieldInitializerIsNotForwarded()
    {
        using var subject = TypedProgramSubject.Create(
            """
            int Target(int x)
            {
                if (x < 0)
                {
                    throw new InitializedFailure("negative");
                }
                return x;
            }
            """,
            """
            public sealed class InitializedFailure : System.InvalidOperationException
            {
                public static int Count = 1;
                public InitializedFailure(string text) : base(text) { }
            }
            """
        );
        var lowered = subject.Lower();

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase(
        "public sealed class Failure<T> : System.Exception { public Failure(string detail = \"bad\") : base(message: detail) { } }",
        "new Failure<int>()",
        true
    )]
    [TestCase(
        "public static class Group { public sealed class Failure : System.Exception { public Failure(string text) : base(text) { } } }",
        "new Group.Failure(\"bad\")",
        true
    )]
    [TestCase(
        "public sealed partial class Failure : System.Exception { public Failure(string text) : base(text) { } } public sealed partial class Failure { }",
        "new Failure(\"bad\")",
        true
    )]
    [TestCase(
        "public sealed class Failure : System.ArgumentNullException { public Failure(string key, string detail) : base(message: detail, paramName: key) { } }",
        "new Failure(detail: \"bad\", key: \"item\")",
        true
    )]
    [TestCase(
        "public sealed class Failure : System.ArgumentNullException { public Failure(string key, string detail) : base(message: key, paramName: detail) { } }",
        "new Failure(detail: \"bad\", key: null!)",
        false
    )]
    [TestCase(
        "public sealed class Failure<T> : System.AggregateException { public Failure(string text, System.Exception inner) : base(innerException: inner, message: text) { } }",
        "new Failure<int>(\"bad\", null!)",
        false
    )]
    [TestCase(
        "public static class Group { public sealed class Failure : System.Exception { static Failure() { throw new System.Exception(); } public Failure(string text) : base(text) { } } }",
        "new Group.Failure(\"bad\")",
        false
    )]
    [TestCase(
        "public class Parent<T> : System.Exception { public Parent(string text) : base(text) { throw new System.Exception(); } } "
            + "public sealed class Failure<T> : Parent<T> { public Failure(string text) : base(text) { } }",
        "new Failure<int>(\"bad\")",
        false
    )]
    [TestCase(
        "public sealed class Failure : System.InvalidOperationException { public const int Code = 1; public int Tag { get; } public static int Helper(int x) => x + 1; public Failure(string text) : base(text) { } }",
        "new Failure(\"bad\")",
        true
    )]
    [TestCase(
        "public sealed class Failure : System.InvalidOperationException { public int Tag; public int Read() => Tag; public Failure(string text) : base(text) { } }",
        "new Failure(\"bad\")",
        true
    )]
    [TestCase(
        "public sealed class Failure : System.InvalidOperationException { public int Tag = 1; public Failure(string text) : base(text) { } }",
        "new Failure(\"bad\")",
        false
    )]
    [TestCase(
        "public sealed class Failure : System.InvalidOperationException { public int Tag { get; } = 1; public Failure(string text) : base(text) { } }",
        "new Failure(\"bad\")",
        false
    )]
    [TestCase(
        "public sealed class Failure : System.InvalidOperationException { public static int Count; public Failure(string text) : base(text) { } }",
        "new Failure(\"bad\")",
        true
    )]
    [TestCase(
        "public sealed class Failure : System.InvalidOperationException { public static int Count = 1; public Failure(string text) : base(text) { } }",
        "new Failure(\"bad\")",
        false
    )]
    [TestCase(
        "public sealed class Failure : System.InvalidOperationException { public override string ToString() => \"Failure\"; public Failure(string text) : base(text) { } }",
        "new Failure(\"bad\")",
        true
    )]
    [TestCase(
        "public sealed class Failure : System.InvalidOperationException { public override string Message => \"Failure\"; public Failure(string text) : base(text) { } }",
        "new Failure(\"bad\")",
        false
    )]
    [TestCase(
        "public sealed class Failure : System.ArgumentException { public Failure(string paramName, string message) : base(message, paramName) { } }",
        "new Failure(\"parameter\", \"bad\")",
        true
    )]
    [TestCase(
        "public sealed class Failure : System.Exception { public Failure(string text, string suffix = \"!\") : base(text) { } }",
        "new Failure(\"bad\")",
        true
    )]
    [TestCase(
        "public sealed class Failure : System.ArgumentNullException { public Failure(string message, string paramName) : base(paramName: paramName, message: message) { } }",
        "new Failure(\"bad\", \"item\")",
        false
    )]
    [TestCase(
        "public sealed class Failure : System.InvalidOperationException { public Failure(string text, string suffix = \"!\") : base(text) { } }",
        "new Failure(\"bad\")",
        false
    )]
    [TestCase(
        "public sealed class Failure : System.InvalidOperationException { public static event System.Action? E = Trigger; private static void Trigger() { } public Failure(string text) : base(text) { } }",
        "new Failure(\"bad\")",
        false
    )]
    [TestCase(
        "public sealed class Failure : System.InvalidOperationException { public event System.Action? E = Trigger(); public static System.Action? Trigger() => throw new System.Exception(\"init\"); public Failure(string text) : base(text) { } }",
        "new Failure(\"bad\")",
        false
    )]
    [TestCase(
        "public sealed class Failure : System.InvalidOperationException { ~Failure() { System.Console.WriteLine(); } public Failure(string text) : base(text) { } }",
        "new Failure(\"bad\")",
        false
    )]
    [TestCase(
        "public sealed class Failure : System.InvalidOperationException { public static event System.Action? E; public Failure(string text) : base(text) { } }",
        "new Failure(\"bad\")",
        true
    )]
    public async Task ExceptionForwardingRequiresCorrespondingBoundArguments(string declarations, string expression, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        ArgumentNullException.ThrowIfNull(expression);
        var compilation = Compile(declarations + " public static class C { public static object Make() => " + expression + "; }");
        CompilationAssert.NoErrors(compilation);
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.Text == "Make")
            .ExpressionBody!.Expression;
        var creation = (IObjectCreationOperation)compilation.GetSemanticModel(tree).GetOperation(syntax, token)!;
        var target = CSharpOperationSemantics.ForwardedCoreExceptionConstructor(creation, compilation, token);

        Assert.That(target != null, Is.EqualTo(admitted));
        if (target != null)
        {
            Assert.That(SymbolEqualityComparer.Default.Equals(target.ContainingType, creation.Constructor!.ContainingType.BaseType), Is.True);
        }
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
