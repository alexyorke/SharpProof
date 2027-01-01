using System.Collections.Immutable;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using SharpProof.Frontend;
using SharpProof.Ir;

namespace SharpProof.Compiler.Semantics.Test;

public sealed partial class DotnetApiInventoryTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void ArrayInterfaceBoundsResourceLookupCanInvokeUserCultureCode(bool throwFromCulture)
    {
        var saved = System.Globalization.CultureInfo.CurrentUICulture;
        var culture = new BoundsProbeCulture();
        try
        {
            System.Globalization.CultureInfo.CurrentUICulture = culture;
            culture.Armed = true;
            culture.ThrowFromName = throwFromCulture;
            var exception = Assert.Catch(() => _ = ((System.Collections.Generic.IList<int>)Array.Empty<int>())[-1]);
            Assert.That(exception, Is.TypeOf(throwFromCulture ? typeof(InvalidOperationException) : typeof(ArgumentOutOfRangeException)));
            Assert.That(culture.Values[0], Is.EqualTo(37));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentUICulture = saved;
        }
    }

    private sealed class BoundsProbeCulture : System.Globalization.CultureInfo
    {
        public BoundsProbeCulture()
            : base("en-US") { }

        public bool Armed;
        public bool ThrowFromName;
        public int[] Values { get; } = [17];
        public override string Name
        {
            get
            {
                if (Armed)
                {
                    Values[0] = 37;
                    if (ThrowFromName)
                    {
                        throw new InvalidOperationException("culture callback");
                    }
                }
                return base.Name;
            }
        }
    }

    [Test]
    public async Task InterfaceArrayAdmissionRejectsDerivedInterfacesAliasesAndReferenceCovariance()
    {
        var tree = CSharpSyntaxTree.ParseText(
            """
            public interface Derived : System.Collections.Generic.IList<int> { }
            public static class GuardProbe {
                public static int A(int[] values) => ((Derived)(System.Collections.Generic.IList<int>)values)[0];
                public static int B(System.Collections.Generic.IList<int> values) => values[0];
                public static int C(string[] values) => ((System.Collections.Generic.ICollection<object>)values).Count;
                public static int D(int[] values) => ((System.Collections.Generic.IList<int>)(object)values)[0];
                public static int E(int[] values) => ((System.Collections.Generic.IList<int>)(values))[0];
                public static int F(int[] values) => (values as System.Collections.Generic.IList<int>)[0];
                public static int G(int[] values) => ((object)values as System.Collections.Generic.IList<uint>).Count;
                public static int H(int[] values) => (values as System.Collections.Generic.ICollection<int>).Count;
                public static int I(int[] values) => ((System.Collections.Generic.IReadOnlyList<int>)values)[0];
                public static int J(int[] values) => ((System.Collections.Generic.IReadOnlyCollection<int>)values).Count;
                public static int K(string[] values) => ((System.Collections.Generic.IReadOnlyList<object>)values).Count;
            }
            """
        );
        var paths = (
            (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
            ?? throw new InvalidOperationException("Runtime references unavailable.")
        )
            .Split(Path.PathSeparator)
            .ToImmutableArray();
        var compilation = CSharpCompilation.Create(
            "InterfaceArrayAdmission",
            [tree],
            paths.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var model = compilation.GetSemanticModel(tree);
        foreach (
            var method in (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
                .DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
        )
        {
            var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(method)!);
            var property = (IPropertyReferenceOperation)model.GetOperation(method.ExpressionBody!.Expression)!;
            Assert.That(
                context.ArrayCollectionReceiver(property) != null,
                Is.EqualTo(method.Identifier.ValueText is "E" or "F" or "H" or "I" or "J"),
                method.Identifier.ValueText
            );
        }
    }

    [Test]
    public async Task SourceDefinedInterfaceNamesDoNotAcquireFrameworkArraySemantics()
    {
        var tree = CSharpSyntaxTree.ParseText(
            """
            namespace System.Collections.Generic { public interface ICollection<T> { int Count { get; } } }
            public static class GuardProbe {
                public static int A(System.Collections.Generic.ICollection<int> values) => values.Count;
            }
            """
        );
        var paths = (
            (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
            ?? throw new InvalidOperationException("Runtime references unavailable.")
        )
            .Split(Path.PathSeparator)
            .ToImmutableArray();
        var compilation = CSharpCompilation.Create(
            "InterfaceArraySpoof",
            [tree],
            paths.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!);
        var property = (IPropertyReferenceOperation)model.GetOperation(syntax.ExpressionBody!.Expression)!;

        Assert.That(CSharpOperationSemantics.IsArrayCollectionDeclaration(property.Property), Is.False);
        Assert.That(context.ArrayCollectionReceiver(property), Is.Null);
    }

    [Test]
    public async Task InterfaceArraySourceSkeletonRetainsBoundsEffectsWithoutOpaqueCalls()
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static int Check(int index) { int[] values = new int[1]; return "
                + "((System.Collections.Generic.IList<int>)values)[index]; } }"
        );
        var paths = (
            (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
            ?? throw new InvalidOperationException("Runtime references unavailable.")
        )
            .Split(Path.PathSeparator)
            .ToImmutableArray();
        var compilation = CSharpCompilation.Create(
            "InterfaceArraySkeleton",
            [tree],
            paths.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(syntax)!);
        var lowered = RoslynProgramLowering.LowerShadowSourceBody(
            ControlFlowGraph.Create(syntax, model)!,
            context,
            static _ => true,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(lowered.Classification.IsExact, Is.True);
        Assert.That(lowered.IsShadowCallSkeleton, Is.True);

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToImmutableArray();

        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(
            instructions
                .OfType<IrHavocInstruction>()
                .Any(havoc =>
                    factory.GetOperationInfo(havoc.Operation).Description is { } description
                    && factory.GetString(description).EndsWith(":interface-array:bounds", StringComparison.Ordinal)
                ),
            Is.True
        );
        Assert.That(instructions.OfType<IrWriteInstruction>().Any(write => write.Region == IrWriteRegion.Static), Is.True);
    }

    [TestCase("receiver")]
    [TestCase("index")]
    [TestCase("value")]
    [TestCase("comparison")]
    [TestCase("comparison-receiver")]
    public async Task UnmodeledOperandsRemainIncompleteThroughInterfaceAndComparisonIntrinsics(string kind)
    {
        global::System.ArgumentNullException.ThrowIfNull(kind);

        var body = kind switch
        {
            "receiver" => "return ((System.Collections.Generic.IList<int>)UnknownValues())[0];",
            "index" => "return ((System.Collections.Generic.IList<int>)values)[UnknownIndex()];",
            "value" => "((System.Collections.Generic.IList<int>)values)[0] = UnknownIndex(); return 0;",
            "comparison-receiver" => "return UnknownIndex().CompareTo(0);",
            _ => "return (0).CompareTo(UnknownIndex());",
        };
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { "
                + "public static int Check(int[] values) { "
                + body
                + " } "
                + "private static int[] UnknownValues() => new int[1]; private static int UnknownIndex() => 0; }"
        );
        var paths = (
            (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
            ?? throw new InvalidOperationException("Runtime references unavailable.")
        )
            .Split(Path.PathSeparator)
            .ToImmutableArray();
        var compilation = CSharpCompilation.Create(
            "IncompleteIntrinsicOperands",
            [tree],
            paths.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Check");
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(syntax)!);
        var lowered = RoslynProgramLowering.LowerCandidate(ControlFlowGraph.Create(syntax, model)!, context);

        Assert.That(lowered.IsExact, Is.False);
        if (kind != "value")
        {
            var expression = syntax.Body!.Statements.OfType<ReturnStatementSyntax>().Single().Expression!;
            var clause = new RoslynTotalExpressionLowerer(context).LowerClause(model.GetOperation(expression)!);
            Assert.That(clause.Classification.IsExact, Is.False);
        }
    }

    [TestCase("System.Collections.Generic.IList<int> list = values; return list.Count;", true)]
    [TestCase("System.Collections.Generic.IList<int> list = values; list = choose ? values : unknown; return list.Count;", false)]
    [TestCase("System.Collections.Generic.IList<int> list = values; (list, choose) = (unknown, false); return list.Count;", false)]
    [TestCase(
        "System.Collections.Generic.IList<int> list = values; Escape(ref list); System.Collections.Generic.IList<int> alias = list; return alias.Count; static void Escape(ref System.Collections.Generic.IList<int> item) { }",
        false
    )]
    [TestCase("System.Collections.Generic.IList<int> list = values; list = unknown; return list.Count;", false)]
    [TestCase(
        "System.Collections.Generic.IList<int> list = values; System.Collections.Generic.IList<int> other = list; list = other; return list.Count;",
        false
    )]
    [TestCase(
        "System.Collections.Generic.IList<int> list = values; Escape(ref list); return list.Count; static void Escape(ref System.Collections.Generic.IList<int> item) { }",
        false
    )]
    [TestCase(
        "System.Collections.Generic.IList<int> list = values; System.Action action = () => list = unknown; return list.Count;",
        false
    )]
    [TestCase("return (choose ? (System.Collections.Generic.IList<int>)values : unknown).Count;", false)]
    [TestCase(
        "return (choose ? (System.Collections.Generic.IList<int>)values : (System.Collections.Generic.IList<int>)values).Count;",
        true
    )]
    [TestCase("System.Collections.Generic.IList<int> list = values as System.Collections.Generic.IList<int>; return list.Count;", true)]
    [TestCase(
        "System.Collections.Generic.IList<long> list = (System.Collections.Generic.IList<long>)(System.Collections.Generic.IList<int>)values; return list.Count;",
        false
    )]
    public async Task ReceiverProvenanceRequiresAllDefinitionsAndRejectsEscapes(string body, bool expected)
    {
        global::System.ArgumentNullException.ThrowIfNull(body);

        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static int Check(int[] values, System.Collections.Generic.IList<int> unknown, bool choose) { "
                + body
                + " } }"
        );
        var paths = (
            (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
            ?? throw new InvalidOperationException("Runtime references unavailable.")
        )
            .Split(Path.PathSeparator)
            .ToImmutableArray();
        var compilation = CSharpCompilation.Create(
            "ReceiverProvenance",
            [tree],
            paths.Select(path => MetadataReference.CreateFromFile(path)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var graph = ControlFlowGraph.Create(syntax, model)!;
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!);
        context.TrackArrayReceivers(graph);
        var property = graph
            .Blocks.SelectMany(block => block.Operations.Concat(block.BranchValue == null ? [] : ImmutableArray.Create(block.BranchValue)))
            .SelectMany(operation => operation.DescendantsAndSelf())
            .OfType<Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation>()
            .Single();

        Assert.That(context.ConcreteArray(property.Instance!) != null, Is.EqualTo(expected));
    }

    [Test]
    public async Task ReceiverProvenanceBoundsDeepInterfaceConversions()
    {
        await ReceiverProvenanceRequiresAllDefinitionsAndRejectsEscapes(
            "return (" + string.Concat(Enumerable.Repeat("(System.Collections.Generic.IList<int>)", 70)) + "values).Count;",
            false
        );
    }

    private static bool CheckInterfaceArrayIntrinsic(CSharpCompilation references, string api, bool wrongClaim)
    {
        global::System.ArgumentNullException.ThrowIfNull(api);
        var readOnly = api.Contains("IReadOnly", StringComparison.Ordinal);
        var list = readOnly ? "System.Collections.Generic.IReadOnlyList<int>" : "System.Collections.Generic.IList<int>";
        var collection = readOnly ? "System.Collections.Generic.IReadOnlyCollection<int>" : "System.Collections.Generic.ICollection<int>";
        var actions = api.EndsWith(".Count", StringComparison.Ordinal)
            ? ImmutableArray.Create("count", "inherited-count", "aliased-count")
            : readOnly ? ImmutableArray.Create("read", "aliased-read", "caught-read", "wrong-catch")
            : ImmutableArray.Create(
                "read",
                "write",
                "aliased-read",
                "aliased-write",
                "caught-read",
                "caught-write",
                "wrong-catch",
                "post-increment",
                "pre-decrement",
                "compound-add",
                "compound-after-write",
                "checked-increment"
            );
        foreach (var action in actions)
        {
            var body = action switch
            {
                "count" => $"return (({collection})values).Count;",
                "inherited-count" => $"return (({list})values).Count;",
                "read" => $"return (({list})values)[index];",
                "aliased-count" => $"{list} list = values; {collection} collection = list; return collection.Count;",
                "aliased-read" => $"{list} list = values; return list[index];",
                "aliased-write" => "System.Collections.Generic.IList<int> list = values; list[index] = replacement; return values[index];",
                "caught-read" =>
                    $"try {{ return (({list})values)[index]; }} catch (System.ArgumentOutOfRangeException) {{ return 37; }}",
                "caught-write" =>
                    "try { ((System.Collections.Generic.IList<int>)values)[index] = replacement; return values[index]; } catch (System.ArgumentException) { return 37; }",
                "post-increment" =>
                    "int before = ((System.Collections.Generic.IList<int>)values)[index]++; return unchecked(before * 31 + values[index]);",
                "pre-decrement" =>
                    "int after = --((System.Collections.Generic.IList<int>)values)[index]; return unchecked(after * 31 + values[index]);",
                "compound-add" => "return unchecked(((System.Collections.Generic.IList<int>)values)[index] += replacement);",
                "compound-after-write" =>
                    "((System.Collections.Generic.IList<int>)values)[index] += (((System.Collections.Generic.IList<int>)values)[index] = replacement); return values[index];",
                "checked-increment" => "return checked(++((System.Collections.Generic.IList<int>)values)[index]);",
                "wrong-catch" =>
                    $"try {{ return (({list})values)[index]; }} catch (System.IndexOutOfRangeException) {{ return 37; }}",
                _ => "((System.Collections.Generic.IList<int>)values)[index] = replacement; return values[index];",
            };
            var tree = CSharpSyntaxTree.ParseText(
                "public static class Probe { public static int Check(int[] values, int index, int replacement) { " + body + " } }"
            );
            var compilation = references.AddSyntaxTrees(tree);
            if (compilation.GetDiagnostics().Any(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error))
            {
                if (!wrongClaim)
                {
                    throw new InvalidOperationException(action + ": compilation error");
                }
                return false;
            }

            var model = compilation.GetSemanticModel(tree);
            var syntax = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
            var factory = new IrFactory();
            var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(syntax)!);
            var lowered = RoslynProgramLowering.LowerCandidate(ControlFlowGraph.Create(syntax, model)!, context);
            if (!lowered.IsExact)
            {
                if (!wrongClaim)
                {
                    throw new InvalidOperationException(action + ": " + lowered.Classification.Abstention);
                }
                return false;
            }

            foreach (var values in ImmutableArray.Create<int[]?>(null, [], [17], [int.MinValue, 0, int.MaxValue]))
            {
                foreach (
                    var index in ImmutableArray.Create(int.MinValue, -1, 0, 1, (values?.Length ?? 1) - 1, values?.Length ?? 0, int.MaxValue)
                )
                {
                    const int replacement = -37;
                    var runtime = values?.ToArray();
                    int expected = 0;
                    Exception? fault = null;
                    var handledBounds = false;
                    try
                    {
                        switch (action)
                        {
                            case "aliased-count":
                            case "count":
                                expected = readOnly ? ((IReadOnlyCollection<int>)runtime!).Count : ((ICollection<int>)runtime!).Count;
                                break;
                            case "inherited-count":
                                expected = readOnly ? ((IReadOnlyList<int>)runtime!).Count : ((IList<int>)runtime!).Count;
                                break;
                            case "caught-read":
                                try
                                {
                                    expected = readOnly ? ((IReadOnlyList<int>)runtime!)[index] : ((IList<int>)runtime!)[index];
                                }
                                catch (ArgumentOutOfRangeException)
                                {
                                    expected = 37;
                                    handledBounds = true;
                                }
                                break;
                            case "caught-write":
                                try
                                {
                                    ((IList<int>)runtime!)[index] = replacement;
                                    expected = runtime![index];
                                }
                                catch (ArgumentException)
                                {
                                    expected = 37;
                                    handledBounds = true;
                                }
                                break;
                            case "post-increment":
                                var before = ((IList<int>)runtime!)[index]++;
                                expected = unchecked(before * 31 + runtime![index]);
                                break;
                            case "pre-decrement":
                                var after = --((IList<int>)runtime!)[index];
                                expected = unchecked(after * 31 + runtime![index]);
                                break;
                            case "compound-add":
                                expected = unchecked(((IList<int>)runtime!)[index] += replacement);
                                break;
                            case "compound-after-write":
                                ((IList<int>)runtime!)[index] += (((IList<int>)runtime!)[index] = replacement);
                                expected = runtime[index];
                                break;
                            case "checked-increment":
                                expected = checked(++((IList<int>)runtime!)[index]);
                                break;
                            case "wrong-catch":
                                try
                                {
                                    expected = readOnly ? ((IReadOnlyList<int>)runtime!)[index] : ((IList<int>)runtime!)[index];
                                }
                                catch (IndexOutOfRangeException)
                                {
                                    expected = 37;
                                }
                                break;
                            case "aliased-read":
                            case "read":
                                expected = readOnly ? ((IReadOnlyList<int>)runtime!)[index] : ((IList<int>)runtime!)[index];
                                break;
                            default:
                                ((IList<int>)runtime!)[index] = replacement;
                                expected = runtime![index];
                                break;
                        }
                    }
                    catch (Exception exception)
                        when (exception is NullReferenceException or ArgumentOutOfRangeException or OverflowException)
                    {
                        fault = exception;
                    }

                    var parameters = context.Parameters;
                    var arrayType = factory.GetVariableInfo(parameters[0].Entry).Type;
                    var arrayValue =
                        values == null
                            ? factory.CreateNullValue(arrayType)
                            : factory.CreateSequenceValue(arrayType, values.Select(value => factory.CreateIntegerValue(value)));
                    var replay = new IrProgramInterpreter(factory).Execute(
                        lowered.Program,
                        global::System
                            .Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(parameters[0].Entry, arrayValue)
                            .SetItem(parameters[1].Entry, factory.CreateIntegerValue(index))
                            .SetItem(parameters[2].Entry, factory.CreateIntegerValue(replacement)),
                        10000,
                        new IrProgramReplayOptions(_ => factory.CreateBooleanValue(false))
                    );
                    if (replay.ConsumedApproximation && !handledBounds && fault is not ArgumentOutOfRangeException)
                    {
                        if (!wrongClaim)
                        {
                            throw new InvalidOperationException(action + ": unexpected approximation at " + index);
                        }
                        return false;
                    }

                    if (fault != null)
                    {
                        if (values != null && !runtime!.SequenceEqual(values))
                        {
                            if (!wrongClaim)
                            {
                                throw new InvalidOperationException(action + ": runtime fault changed array at " + index);
                            }
                            return false;
                        }

                        if (
                            replay.Status != IrProgramExecutionStatus.Exception
                            || replay.Exception?.Kind
                                != (
                                    fault is NullReferenceException ? IrExceptionKind.NullReference
                                    : fault is OverflowException ? IrExceptionKind.Overflow
                                    : IrExceptionKind.ArgumentOutOfRange
                                )
                        )
                        {
                            if (!wrongClaim)
                            {
                                throw new InvalidOperationException(
                                    action
                                        + ": fault index="
                                        + index
                                        + ", expected="
                                        + fault.GetType().Name
                                        + ", status="
                                        + replay.Status
                                        + ", actual="
                                        + replay.Exception?.Kind
                                );
                            }
                            return false;
                        }
                    }
                    else if (
                        replay.Status != IrProgramExecutionStatus.Returned
                        || replay.ReturnValue?.Integer != expected + (wrongClaim ? 1L : 0L)
                    )
                    {
                        if (!wrongClaim)
                        {
                            throw new InvalidOperationException(
                                action
                                    + ": index="
                                    + index
                                    + ", expected="
                                    + expected
                                    + ", status="
                                    + replay.Status
                                    + ", actual="
                                    + replay.ReturnValue?.Integer
                            );
                        }
                        return false;
                    }
                }
            }
        }

        return true;
    }
}
