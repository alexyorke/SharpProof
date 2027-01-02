using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class TranslatedQueryLoweringTests
{
    [TestCase(
        "System.Collections.Generic.IEnumerable<int> Target(System.Collections.Generic.IEnumerable<int> xs) => from x in xs where x > 0 select x + 1;"
    )]
    [TestCase(
        "System.Collections.Generic.IEnumerable<int> Target(System.Collections.Generic.IEnumerable<int> xs, int n) => from x in xs where x > n orderby x descending select x;"
    )]
    [TestCase(
        "System.Collections.Generic.IEnumerable<int> Target(System.Collections.Generic.IEnumerable<int> xs, int n) => from x in xs let y = x + n where y > 0 select y;"
    )]
    [TestCase(
        "System.Collections.Generic.IEnumerable<int> Target(System.Collections.Generic.IEnumerable<int> xs, System.Collections.Generic.IEnumerable<int> ys) => from x in xs join y in ys on x equals y select x + y;"
    )]
    [TestCase(
        "System.Collections.Generic.IEnumerable<int> Target(System.Collections.Generic.IEnumerable<int> xs, System.Collections.Generic.IEnumerable<int> ys) => from x in xs from y in ys select x + y;"
    )]
    [TestCase(
        "System.Collections.Generic.IEnumerable<int> Target(System.Collections.Generic.IEnumerable<int> xs) => from x in xs group x by x % 2 into g select g.Key;"
    )]
    [TestCase(
        "System.Collections.Generic.IEnumerable<string> Target(System.Collections.IEnumerable xs) => from string s in xs where s.Length > 0 select s;"
    )]
    [TestCase(
        "System.Collections.Generic.IEnumerable<int> Target(System.Collections.Generic.IEnumerable<int> xs, int n) => from x in (from y in xs where y > n select y) where x > 0 select x;"
    )]
    [TestCase(
        "System.Collections.Generic.IEnumerable<System.Collections.Generic.IEnumerable<int>> Target(System.Collections.Generic.IEnumerable<int> xs, System.Collections.Generic.IEnumerable<int> ys, int n) => from x in xs select (from y in ys where y == x && y > n select y);"
    )]
    [TestCase(
        "System.Collections.Generic.IEnumerable<int> Target(System.Collections.Generic.IEnumerable<int> xs, System.Collections.Generic.IEnumerable<int> ys, int n) => from x in xs where System.Linq.Enumerable.Any(ys, y => y == x && y > n) select x;"
    )]
    [TestCase("System.Linq.IQueryable<int> Target(System.Linq.IQueryable<int> xs) => from x in xs where x > 0 orderby x select x;")]
    [TestCase("System.Linq.IQueryable<int> Target(System.Linq.IQueryable<int> xs, int n) => from x in xs where x > n select x;")]
    [TestCase(
        "System.Linq.IQueryable<string> Target(System.Linq.IQueryable<string> xs, string name) { if (string.IsNullOrWhiteSpace(name)) return xs; return from x in xs orderby x where x == name select x; }"
    )]
    [TestCase(
        "System.Collections.Generic.IEnumerable<int> Target(System.Collections.Generic.IEnumerable<int> xs, object tag) { var q = from x in xs where tag != null select x; System.GC.KeepAlive(tag); return q; }"
    )]
    [TestCase(
        "System.Collections.Generic.IEnumerable<int> Target(System.Collections.Generic.IEnumerable<int> xs, int n) { var q = from x in xs where ++n > 0 select x; return q; }"
    )]
    public async Task QueryExpressionsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var (compilation, method) = await CompileMethodAsync("using System.Linq; public sealed class Subject { " + member + " }");
        var lowered = await LowerAsync(compilation, method, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("IEnumerable<int>", "0", false)]
    [TestCase("IQueryable<int>", "0", false)]
    [TestCase("IEnumerable<int>", "limit", true)]
    [TestCase("IQueryable<int>", "limit", true)]
    public async Task ALocalFunctionCanBuildAQueryOverItsOwnParameters(string sequence, string threshold, bool captures)
    {
        var (compilation, target) = await CompileMethodAsync(
            "using System.Linq; using System.Collections.Generic; public static class Subject { "
                + $"public static {sequence} Target({sequence} source) {{ "
                + $"static {sequence} Filter({sequence} rows, int limit) => from row in rows where row > {threshold} select row; "
                + "return Filter(source, 3); } }"
        );
        var declaration = await target.DeclaringSyntaxReferences.Single().GetSyntaxAsync(Token);
        var local = declaration.DescendantNodes().OfType<LocalFunctionStatementSyntax>().Single();
        var model = compilation.GetSemanticModel(local.SyntaxTree);
        var method = (IMethodSymbol)model.GetDeclaredSymbol(local, Token)!;
        var graph = SourceBodyGraphs.CreateGraph(local, method, model, Token);
        Assert.That(graph, Is.Not.Null);

        var context = new TotalLoweringContext(new IrFactory(), method) { Compilation = compilation };
        var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, Token, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(context.CaptureInputs, Is.Empty);
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>().ToArray();
        var closure = IrOpaqueCallSite.Describe(IrOpaqueCallEffects.Allocates, "closure-frame");
        Assert.That(calls.Any(call => IrOperationSites.Describe(context.Factory, call.Operation) == closure), Is.EqualTo(captures));
        var callbacks = calls.Where(call => (IrOpaqueCallSite.Effects(context.Factory, call.Operation) & IrOpaqueCallEffects.Writes) != 0)
            .Select(call => call.Operation).ToArray();
        Assert.That(callbacks, Is.Not.Empty);
        var limit = context.Parameters[1].Current;
        var forgotten = instructions.OfType<IrAssignInstruction>().Where(assign => assign.Target == limit)
            .Select(assign => assign.Operation);
        Assert.That(callbacks.All(call => forgotten.Contains(call) == captures), Is.True);
    }

    [Test]
    public async Task QueryCapturingAStringForgetsItsCurrentValueAfterExposure()
    {
        const string source = """
            using System.Linq;
            public sealed class Subject
            {
                public IQueryable<string> Target(IQueryable<string> xs, string name)
                {
                    var query = from x in xs where x == name select x;
                    System.GC.KeepAlive(name);
                    return query;
                }
            }
            """;
        var (compilation, method) = await CompileMethodAsync(source);
        var lowered = await LowerAsync(compilation, method, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var factory = lowered.Program.Factory;
        var assignments = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrAssignInstruction>();
        Assert.That(
            assignments.Any(assign =>
                assign.Value is IrVariableTerm { Variable: var source }
                && factory.GetVariableInfo(assign.Target).Type == factory.StringType
                && factory.GetString(factory.GetVariableInfo(source).Name).StartsWith("reference-alias:", StringComparison.Ordinal)
            ),
            Is.True
        );
    }

    [Test]
    public async Task AStringParameterCanBeCapturedInOneBranchAndReassignedInAnother()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Linq;
            public static class Subject
            {
                public static string Target(string word, int number, IEnumerable<string> endings)
                {
                    if (number <= 10)
                    {
                        foreach (var ending in endings.Where(key => word.EndsWith(key)))
                        {
                            return word.Substring(0, word.Length - ending.Length);
                        }
                    }
                    else if (number < 100)
                    {
                        word = "a" + word;
                    }
                    else
                    {
                        word = "b" + word;
                    }
                    return word;
                }
            }
            """;
        var (compilation, method) = await CompileMethodAsync(source);
        var lowered = await LowerAsync(compilation, method, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("if (pick) hook(() => word); else word = \"other\";", true)]
    [TestCase("if (pick) word = \"other\"; else hook(() => word);", true)]
    [TestCase("if (pick) { hook(() => word); word = \"later\"; } else word = \"other\";", false)]
    [TestCase("if (pick) hook(() => word); else word = \"other\"; word = \"later\";", false)]
    [TestCase("if (pick) hook(() => word = \"later\"); else word = \"other\";", false)]
    [TestCase("if (pick) hook(() => word); else { hook(() => word); word = \"other\"; }", false)]
    [TestCase("while (pick) { if (word != null) hook(() => word); else word = \"other\"; pick = false; }", false)]
    public void OnlySeparateBranchesCanExposeAndReassignAStringParameter(string body, bool expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create(
            "string Target(string word, bool pick, System.Action<System.Func<string>> hook) { " + body + " return word; }"
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.EqualTo(expected), lowered.Classification.Abstention.ToString());
    }

    [TestCase("if (pick) hook(() => word); else word = \"other\";", true)]
    [TestCase("if (pick) word = \"other\"; else hook(() => word);", true)]
    [TestCase("if (pick) { hook(() => word); word = \"later\"; } else word = \"other\";", false)]
    [TestCase("if (pick) hook(() => word); else word = \"other\"; word = \"later\";", false)]
    [TestCase("if (pick) hook(() => word = \"later\"); else word = \"other\";", false)]
    [TestCase("while (pick) { if (word != null) hook(() => word); else word = \"other\"; pick = false; }", false)]
    public void OnlySeparateBranchesCanExposeAndReassignAStringLocal(string body, bool expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create(
            "string Target(string input, bool pick, System.Action<System.Func<string>> hook) { string word = input; " + body + " return word; }"
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.EqualTo(expected), lowered.Classification.Abstention.ToString());
    }

    [TestCase("if (pick) { hook(() => word); await System.Threading.Tasks.Task.Yield(); } else word = \"other\";", true)]
    [TestCase("if (pick) { hook(() => word); word = \"later\"; } else word = \"other\";", false)]
    public void AsyncMethodAllowsSeparateStringCaptureAndAssignmentBranches(string body, bool expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<string> Target(string word, bool pick, System.Action<System.Func<string>> hook) { " + body + " return word; }",
            admitsAsync: true,
            admitsUnknownCalls: true
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.EqualTo(expected), lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task QueryWritingCapturedReferenceReadAfterExposureIsRefused()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Linq;
            public sealed class Subject
            {
                public IEnumerable<string> Target(IEnumerable<string> xs, string name)
                {
                    var query = from x in xs where (name = x) != null select x;
                    System.GC.KeepAlive(name);
                    return query;
                }
            }
            """;
        var (compilation, method) = await CompileMethodAsync(source);
        var lowered = await LowerAsync(compilation, method, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
        Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedOperationKind));
    }

    [Test]
    public async Task QueryCapturingThisInConstructorIsRefused()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Linq;
            public sealed class Subject
            {
                private readonly int _threshold;
                public Subject(IEnumerable<int> xs)
                {
                    var query = from x in xs where x > _threshold select x;
                    System.GC.KeepAlive(query);
                }
            }
            """;
        var (compilation, tree) = Compile(source);
        var model = compilation.GetSemanticModel(tree);
        var ctor = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ConstructorDeclarationSyntax>()
            .Single();
        var symbol = (IMethodSymbol)model.GetDeclaredSymbol(ctor)!;
        var lowered = await LowerAsync(compilation, symbol, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public async Task QueryCapturingPrimaryConstructorParameterLowersExactly()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Linq;
            public sealed class Subject(int threshold)
            {
                public IEnumerable<int> Target(IEnumerable<int> xs) =>
                    from x in xs where x > threshold select x;
            }
            """;
        var (compilation, method) = await CompileMethodAsync(source);
        var lowered = await LowerAsync(compilation, method, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task QueryOnlyOwnerReportsCapturedStorageAndClosureFrame()
    {
        const string capturingSource = """
            using System.Collections.Generic;
            using System.Linq;
            public static class Subject
            {
                public static IEnumerable<int> Target(IEnumerable<int> xs, int n)
                {
                    int local = 1;
                    return from x in xs where x > n + local select x;
                }
            }
            """;
        var (compilation, method) = await CompileMethodAsync(capturingSource);
        var captured = AnonymousFunctionCreation.OwnerCapturedStorage(method, compilation, static () => { }, Token);

        Assert.That(captured.IsDefault, Is.False);
        Assert.That(
            captured.Select(static symbol => symbol.Name).Order(StringComparer.Ordinal).ToArray(),
            Is.EqualTo(ExpectedOwnerCaptures)
        );

        var tree = compilation.SyntaxTrees.Single();
        var body = compilation
            .GetSemanticModel(tree)
            .GetOperation(
                (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
                    .DescendantNodes()
                    .OfType<MethodDeclarationSyntax>()
                    .Single()
                    .Body!
            )!;

        Assert.That(AnonymousFunctionCreation.FrameCapture(body, method, null, Token), Is.Not.Null);
        Assert.That(AnonymousFunctionCreation.FrameCapture(body, method, null, Token, includeAnonymous: false), Is.Null);

        var lowered = await LowerAsync(compilation, method, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True);

        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>();

        Assert.That(
            calls.Any(call =>
                lowered.Program.Factory.GetOperationInfo(call.Operation).Description is { } description
                && lowered.Program.Factory.GetString(description).Contains("closure-frame", StringComparison.Ordinal)
            ),
            Is.True
        );
    }

    [Test]
    public async Task NonCapturingQueryHasNoClosureFrame()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Linq;
            public static class Subject
            {
                public static IEnumerable<int> Target(IEnumerable<int> xs)
                {
                    return from x in xs where x > 0 select x;
                }
            }
            """;
        var (compilation, method) = await CompileMethodAsync(source);
        var captured = AnonymousFunctionCreation.OwnerCapturedStorage(method, compilation, static () => { }, Token);

        Assert.That(captured.IsDefault, Is.False);
        Assert.That(captured, Is.Empty);

        var tree = compilation.SyntaxTrees.Single();
        var body = compilation
            .GetSemanticModel(tree)
            .GetOperation(
                (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
                    .DescendantNodes()
                    .OfType<MethodDeclarationSyntax>()
                    .Single()
                    .Body!
            )!;

        Assert.That(AnonymousFunctionCreation.FrameCapture(body, method, null, Token), Is.Null);
    }

    [Test]
    public async Task QueryCapturesAreDistinguishedPerClauseIncludingThisNameOfAndConst()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Linq;
            public sealed class Subject
            {
                private int _field;
                public IEnumerable<string> Target(IEnumerable<string> xs, string local)
                {
                    const int k = 1;
                    return from x in xs
                           orderby x.Length + k
                           where x == nameof(local)
                           where x.Length > _field
                           select x + local;
                }
            }
            """;
        var (compilation, method) = await CompileMethodAsync(source);
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var declaration = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var graph = ControlFlowGraph.Create(declaration, model)!;
        var creations = graph
            .Blocks.SelectMany(static block => block.BranchValue is { } branch ? block.Operations.Append(branch) : block.Operations)
            .SelectMany(static operation => operation.DescendantsAndSelf())
            .OfType<IDelegateCreationOperation>()
            .ToArray();

        Assert.That(creations, Has.Length.EqualTo(4));

        var results = creations.Select(creation => AnonymousFunctionCreation.Captures(creation, compilation, Token)).ToArray();

        Assert.That(results.Count(static value => value == false), Is.EqualTo(2));
        Assert.That(results.Count(static value => value == true), Is.EqualTo(2));
    }

    [Test]
    public async Task LargeQueryExhaustsFlowAnonymousLookupWorkBudget()
    {
        var clauses = string.Concat(Enumerable.Repeat("where x > 0 ", 700));
        var source =
            "using System.Collections.Generic; using System.Linq; public static class Subject { "
            + "public static IEnumerable<int> Target(IEnumerable<int> xs) => from x in xs "
            + clauses
            + "select x; }";
        var (compilation, method) = await CompileMethodAsync(source);
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var declaration = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var graph = ControlFlowGraph.Create(declaration, model)!;
        var creations = graph
            .Blocks.SelectMany(static block => block.BranchValue is { } branch ? block.Operations.Append(branch) : block.Operations)
            .SelectMany(static operation => operation.DescendantsAndSelf())
            .OfType<IDelegateCreationOperation>()
            .ToArray();

        Assert.That(AnonymousFunctionCreation.Captures(creations[creations.Length - 1], compilation, Token), Is.Null);
    }

    [TestCase("from x in xs where x > 0 select x", false)]
    [TestCase("from x in xs where x > n select x", true)]
    public async Task QueryExpressionTreeOutsideCfgReportsWhetherItCaptures(string queryText, bool expected)
    {
        ArgumentNullException.ThrowIfNull(queryText);

        var source =
            "using System.Linq; public static class Subject { "
            + "public static IQueryable<int> Target(IQueryable<int> xs, int n) => "
            + queryText
            + "; }";
        var (compilation, _) = await CompileMethodAsync(source);
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var query = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<QueryExpressionSyntax>()
            .Single();
        var conversion = model
            .GetOperation(query, Token)!
            .Descendants()
            .OfType<IConversionOperation>()
            .Single(static item => SourceBodyGraphs.IsExpressionType(item.Type));

        Assert.That(conversion.Operand, Is.InstanceOf<IAnonymousFunctionOperation>());
        Assert.That(AnonymousFunctionCreation.Captures(conversion, compilation, Token), Is.EqualTo(expected));
    }

    [Test]
    public void CustomSourceQueryProviderLowersExactlyAndPreservesSourceFaults()
    {
        const string member = """
            int Target(int x)
            {
                var box = new Box(10 / x);
                var result = from v in box select v;
                return result.Value;
            }
            """;
        const string types = """
            public sealed class Box
            {
                public int Value;
                public Box(int value) { Value = value; }
                public Box Select(System.Func<int, int> selector) => new Box(Value + 1);
            }
            """;
        using var subject = TypedProgramSubject.Create(member, types);

        Assert.That(subject.Invoke([5]), Is.EqualTo(3));
        Assert.That(subject.Invoke([0]), Is.TypeOf<DivideByZeroException>());

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(subject.Execute(lowered, [0]).Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
    }

    [Test]
    public async Task QueryExpressionIsRejectedInContractClauses()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Linq;
            public static class Subject
            {
                public static IEnumerable<int> Target(IEnumerable<int> xs) => from x in xs select x;
            }
            """;
        var (compilation, method) = await CompileMethodAsync(source);
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var query = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<QueryExpressionSyntax>()
            .Single();
        var operation = model.GetOperation(query, Token)!;

        Assert.That(operation, Is.InstanceOf<ITranslatedQueryOperation>());

        var context = new TotalLoweringContext(new IrFactory(), method) { Compilation = compilation };
        var clause = new RoslynTotalExpressionLowerer(context).LowerClause(operation);

        Assert.That(clause.Classification.IsExact, Is.False);
        Assert.That(clause.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedOperationKind));
    }

    [Test]
    public async Task InlinedGenericQueryOverWidenedArrayCertifiesBridgedSequenceConversion()
    {
        const string source = """
            using System;
            using System.Collections.Generic;
            using System.Linq;
            public static class Subject
            {
                public static IEnumerable<T> Target<T>(params Func<T>[] functions) =>
                    Evaluate(functions);

                public static IEnumerable<T> Evaluate<T>(IEnumerable<Func<T>> functions) =>
                    from f in functions
                    select f();
            }
            """;
        var (compilation, method) = await CompileMethodAsync(source);
        var lowered = await LowerAsync(compilation, method, opaqueCalls: true, unknownInitializerCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var factory = lowered.Program.Factory;
        var sequenceType = factory.RuntimeTypes.Single(rt => factory.GetTypeInfo(rt).Kind == IrTypeKind.Sequence);

        Assert.That(factory.GetRuntimeConversions(sequenceType).Count(static item => item.Converts), Is.GreaterThanOrEqualTo(2));
    }

    [Test]
    public async Task QueryCallingMetadataWithoutOpaqueCallsIsRejected()
    {
        const string source = """
            using System.Collections.Generic;
            using System.Linq;
            public static class Subject
            {
                public static IEnumerable<int> Target(IEnumerable<int> xs) => from x in xs where x > 0 select x;
            }
            """;
        var (compilation, method) = await CompileMethodAsync(source);
        var lowered = await LowerAsync(compilation, method, opaqueCalls: false);

        Assert.That(lowered.IsExact, Is.False);
    }

    private static readonly string[] ExpectedOwnerCaptures = ["local", "n"];

    private static CancellationToken Token => TestContext.CurrentContext.CancellationToken;

    private static (CSharpCompilation Compilation, SyntaxTree Tree) Compile(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12));
        var compilation = CSharpCompilation.Create(
            "TranslatedQueryTests",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        return (compilation, tree);
    }

    private static async Task<(CSharpCompilation Compilation, IMethodSymbol Method)> CompileMethodAsync(string source)
    {
        var (compilation, tree) = Compile(source);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static item => item.Identifier.ValueText == "Target");
        var symbol = (IMethodSymbol)compilation.GetSemanticModel(tree).GetDeclaredSymbol(method)!;
        return (compilation, symbol);
    }

    private static async Task<FrontendProgramLoweringResult> LowerAsync(
        CSharpCompilation compilation,
        IMethodSymbol method,
        bool opaqueCalls,
        bool unknownInitializerCalls = false
    )
    {
        var declaration = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(Token);
        var model = compilation.GetSemanticModel(declaration.SyntaxTree);
        var graph = ControlFlowGraph.Create(declaration, model, Token)!;
        var context = new TotalLoweringContext(new IrFactory(), method) { Compilation = compilation };
        var session = TotalSourceCallSession.CreatePrepared(
            compilation,
            static _ => true,
            null,
            Token,
            opaqueCalls: opaqueCalls,
            unknownInitializerCalls: unknownInitializerCalls
        );
        return new RoslynTotalProgramLowerer(context, Token, session).Lower(graph);
    }
}
