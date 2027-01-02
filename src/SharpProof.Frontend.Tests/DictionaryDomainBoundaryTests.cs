using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DictionaryDomainBoundaryTests
{
    [TestCase("((System.Collections.Generic.Dictionary<int, int>)data).Count", true)]
    [TestCase("((System.Collections.Generic.Dictionary<int, int>)(object)data).Count", false)]
    public async Task DictionaryConstructorOriginCrossesIdentityCastsButRequiresEvidenceForReferenceCasts(string expression, bool expected)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var (model, syntax, graph, context) = await PrepareAsync(
            "",
            "var data = new System.Collections.Generic.Dictionary<int, int>(); return " + expression + ";"
        );
        context.TrackDefaultDictionaries(graph);
        var property = (Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation)
            model.GetOperation(syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!)!;

        Assert.That(context.IsDefaultDictionaryOrigin(property.Instance!), Is.EqualTo(expected));
    }

    [TestCase("System.Collections.Generic.IReadOnlyDictionary<int, int> view = data; return view[1];", true)]
    [TestCase("System.Collections.Generic.IReadOnlyDictionary<int, int> view = data; return view.ContainsKey(1) ? 1 : 0;", true)]
    [TestCase("System.Collections.Generic.IDictionary<int, int> edit = data; edit.Add(1, 17); return 17;", true)]
    [TestCase("System.Collections.Generic.IDictionary<int, int> edit = data; edit[1] = 17; return 17;", true)]
    [TestCase("System.Collections.Generic.IDictionary<int, int> view = incoming; return view[1];", false)]
    [TestCase("System.Collections.Generic.IDictionary<int, int> edit = data; edit = incoming; return edit[1];", false)]
    [TestCase("System.Collections.Generic.IDictionary<int, int> edit = new Other(); return edit.ContainsKey(1) ? 1 : 0;", false)]
    [TestCase(
        "System.Collections.Generic.IDictionary<int, int> edit = new System.Collections.Generic.Dictionary<int, int>(comparer); return edit[1];",
        false
    )]
    [TestCase(
        "System.Collections.Generic.IDictionary<int, int> edit = data; ref var alias = ref edit; alias = incoming; return edit[1];",
        false
    )]
    public void DictionaryViewsRequireProvenMapStorage(string body, bool expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target(System.Collections.Generic.IDictionary<int, int> incoming, System.Collections.Generic.IEqualityComparer<int> comparer) "
                + "{ var data = new System.Collections.Generic.Dictionary<int, int>(); " + body + " } "
                + "sealed class Other : System.Collections.Generic.Dictionary<int, int>, System.Collections.Generic.IDictionary<int, int> "
                + "{ bool System.Collections.Generic.IDictionary<int, int>.ContainsKey(int key) => false; }"
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(
            lowered.IsExact && lowered.Program.Blocks.SelectMany(block => block.Instructions)
                .Any(instruction => IrOpaqueCallSite.DictionaryInitializationPrimitive(subject.Factory, instruction.Operation) == "System_Int32"),
            Is.EqualTo(expected)
        );
    }

    [TestCase("receiver", 255)]
    [TestCase("argument", 254)]
    [TestCase("value", 254)]
    [TestCase("unsupported-member", 0)]
    [TestCase("capacity", 254)]
    public async Task UnsupportedOrOverDeepAccessNeverEmitsDictionaryStores(string shape, int depth)
    {
        ArgumentNullException.ThrowIfNull(shape);

        var body = shape switch
        {
            "receiver" => "return data.Count;",
            "capacity" => "return new System.Collections.Generic.Dictionary<int, int>(key + 0).Count;",
            "argument" => "return data.ContainsKey(key + 0) ? 1 : 0;",
            "value" => "data[0] = value + 0; return 0;",
            "unsupported-member" => "data.Clear(); return 0;",
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
        var (model, syntax, graph, context) = await PrepareAsync(
            "int key, int value",
            "var data = new System.Collections.Generic.Dictionary<int, int>(); " + body
        );
        context.TrackDefaultDictionaries(graph);
        SyntaxNode expression = shape switch
        {
            "receiver" => syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!,
            "argument" or "unsupported-member" => syntax.DescendantNodes().OfType<InvocationExpressionSyntax>().Single(),
            "value" => syntax.DescendantNodes().OfType<AssignmentExpressionSyntax>().Single(),
            "capacity" => syntax.DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Last(),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
        var builder = new IrProgramBuilder(context.Factory);
        var entry = builder.CreateBlock();
        var exceptional = builder.CreateBlock();
        var site = context.Factory.CreateOperation();
        builder.ExceptionalExit(exceptional, site);
        var lowered = new RoslynTotalExpressionLowerer(context, builder, exceptional).LowerBodyValue(
            model.GetOperation(expression)!,
            entry,
            depth
        );

        Assert.That(lowered.Classification.IsExact, Is.False);
        if (depth != 0)
        {
            Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.ExpressionDepthLimit));
        }
        builder.Return(lowered.Continuation, site, context.Factory.Integer(0));

        Assert.That(
            builder.Build().Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>().Where(write => write.IsStore),
            Is.Empty
        );
    }

    [TestCase("var alias = data;", true)]
    [TestCase("publish(data);", true)]
    [TestCase("var alias = data; publish(alias);", true)]
    [TestCase("var (alias, _) = (data, 0); publish(alias);", true)]
    [TestCase("System.Collections.Generic.Dictionary<int, int> alias = null; alias ??= data; publish(alias);", true)]
    [TestCase("var holder = new object[1]; holder[0] ??= data;", true)]
    [TestCase("var first = data; var second = first; publish(second);", true)]
    [TestCase("var alias = choose ? data : new System.Collections.Generic.Dictionary<int, int>(); publish(alias);", true)]
    public async Task EscapeProvenanceIncludesAllAliasesAndCapturedJoins(string body, bool expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        var (model, syntax, graph, context) = await PrepareAsync(
            "bool choose, System.Action<System.Collections.Generic.Dictionary<int, int>> publish",
            "var data = new System.Collections.Generic.Dictionary<int, int>(); " + body + " return data.Count;"
        );
        context.TrackDefaultDictionaries(graph);
        var property = (Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation)
            model.GetOperation(syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!)!;

        Assert.That(context.IsDefaultDictionaryOrigin(property.Instance!), Is.EqualTo(expected));
    }

    [TestCase("publish(data[17]);", true)]
    [TestCase("var value = data[17]; publish(value);", true)]
    [TestCase("var (value, _) = (data[17], 0); publish(value);", true)]
    [TestCase("var value = data[17]; System.Action callback = () => publish(value);", true)]
    [TestCase("publish(new object[] { data[17] });", true)]
    [TestCase("var alias = data; publish(alias[17]);", true)]
    [TestCase("publish(data);", true)]
    [TestCase("data[17] = data;", true)]
    [TestCase("var alias = data; data[17] = alias;", true)]
    [TestCase("System.Action callback = () => publish(data[17]);", false)]
    [TestCase("var alias = data; System.Action callback = () => publish(alias[17]);", false)]
    [TestCase("var holder = new object[] { data }; publish(holder);", true)]
    public async Task ReferenceValuePublicationDoesNotPublishOwnerButCapturesStillDo(string body, bool expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        var (model, syntax, graph, context) = await PrepareAsync(
            "System.Action<object> publish",
            "var data = new System.Collections.Generic.Dictionary<int, object>(); data[17] = null; " + body + " return data.Count;"
        );
        context.TrackDefaultDictionaries(graph);
        var property = (Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation)
            model.GetOperation(syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!)!;

        Assert.That(context.IsDefaultDictionaryOrigin(property.Instance!), Is.EqualTo(expected));
    }

    [TestCase("int", "T", "", true, true)]
    [TestCase("int", "T", "where T : class", true, true)]
    [TestCase("int", "T", "where T : struct", true, true)]
    [TestCase("int", "T", "where T : unmanaged", true, true)]
    [TestCase("int", "T", "where T : notnull", true, true)]
    [TestCase("int", "T", "where T : System.IDisposable", true, true)]
    [TestCase("int", "T", "where T : class, System.IDisposable", true, true)]
    [TestCase("int", "T", "where T : System.Exception", true, true)]
    [TestCase("string", "object", "", false, false)]
    [TestCase("T", "int", "where T : System.IComparable<T>", false, false)]
    [TestCase("int", "decimal", "", true, true)]
    [TestCase("int", "object[][]", "", true, false)]
    [TestCase("int", "object[]", "", true, true)]
    [TestCase("int", "int[,]", "", true, true)]
    public async Task DictionaryValueDomainsLimitContentsRatherThanEmptyState(
        string key,
        string value,
        string constraints,
        bool emptyState,
        bool contents
    )
    {
        ArgumentNullException.ThrowIfNull(key);
        ArgumentNullException.ThrowIfNull(value);
        ArgumentNullException.ThrowIfNull(constraints);

        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static void Target<T>() "
                + constraints
                + " { var data = new System.Collections.Generic.Dictionary<"
                + key
                + ", "
                + value
                + ">(); } }"
        );
        var compilation = CSharpCompilation.Create(
            "DictionaryValueDomains",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var creation = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ObjectCreationExpressionSyntax>()
            .Single();
        var constructor = (IMethodSymbol)compilation.GetSemanticModel(tree).GetSymbolInfo(creation).Symbol!;
        var type = constructor.ContainingType;
        var count = type.GetMembers("Count").OfType<IPropertySymbol>().Single();
        var contains = type.GetMembers("ContainsKey").OfType<IMethodSymbol>().Single();
        var add = type.GetMembers("Add").OfType<IMethodSymbol>().Single();
        var indexer = type.GetMembers().OfType<IPropertySymbol>().Single(property => property.IsIndexer);

        Assert.That(CSharpOperationSemantics.IsDefaultDictionaryStateMember(constructor), Is.True);
        Assert.That(CSharpOperationSemantics.IsDefaultDictionaryStateMember(count.GetMethod!), Is.True);
        Assert.That(CSharpOperationSemantics.IsDefaultDictionaryStateMember(contains), Is.EqualTo(emptyState));
        Assert.That(CSharpOperationSemantics.IsDefaultDictionaryStateMember(add), Is.EqualTo(contents));
        Assert.That(CSharpOperationSemantics.IsDefaultDictionaryStateMember(indexer.GetMethod!), Is.EqualTo(contents));
        Assert.That(CSharpOperationSemantics.IsDefaultDictionaryStateMember(indexer.SetMethod!), Is.EqualTo(contents));
    }

    [TestCase("new System.Collections.Generic.Dictionary<int, decimal>()", true, true)]
    [TestCase("new System.Collections.Generic.Dictionary<int, decimal>(3)", true, true)]
    [TestCase(
        "new System.Collections.Generic.Dictionary<int, decimal>((System.Collections.Generic.IEqualityComparer<int>)null)",
        false,
        false
    )]
    [TestCase("new System.Collections.Generic.Dictionary<int, decimal> { }", false, true)]
    public async Task OpaqueValueEmptyCreationAndDefaultReceiverAreDistinctFacts(
        string expression,
        bool syntaxEmpty,
        bool trackedDefaultComparer
    )
    {
        ArgumentNullException.ThrowIfNull(expression);

        var (model, syntax, graph, context) = await PrepareAsync("", "var data = " + expression + "; return data.Count;");
        var creation = syntax.DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Single();

        Assert.That(CSharpOperationSemantics.IsEmptyDefaultDictionaryCreation(model.GetOperation(creation)!), Is.EqualTo(syntaxEmpty));
        context.TrackDefaultDictionaries(graph);
        var property = (Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation)
            model.GetOperation(syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!)!;

        Assert.That(context.IsDefaultDictionaryOrigin(property.Instance!), Is.EqualTo(trackedDefaultComparer));
    }

    [TestCase("((System.Collections.Generic.HashSet<int>)data).Count")]
    [TestCase("(data = new System.Collections.Generic.HashSet<int>()).Count")]
    public async Task HashSetOriginIncludesIdentityConversionsAndAssignmentValues(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var (model, syntax, graph, context) = await PrepareAsync(
            "",
            "var data = new System.Collections.Generic.HashSet<int>(); return " + expression + ";"
        );
        context.TrackDefaultHashSets(graph);
        var property = (Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation)
            model.GetOperation(syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!)!;

        Assert.That(context.IsDefaultHashSetOrigin(property.Instance!), Is.True);
    }

    [TestCase("new System.Collections.Generic.List<int>()", false)]
    [TestCase("new int[1]", false)]
    [TestCase("incoming", false)]
    [TestCase("new System.Collections.Generic.HashSet<int>()", true)]
    public async Task CoalescingAssignmentMustAccountForEveryPossibleCollectionImplementation(string fallback, bool expected)
    {
        ArgumentNullException.ThrowIfNull(fallback);

        var (model, syntax, graph, context) = await PrepareAsync(
            "bool choose, System.Collections.Generic.ICollection<int> incoming",
            "System.Collections.Generic.ICollection<int> data = choose ? new System.Collections.Generic.HashSet<int>() : null; "
                + "data ??= "
                + fallback
                + "; var alias = data; return alias.Count;"
        );
        context.TrackDefaultHashSets(graph);
        var property = (Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation)
            model.GetOperation(syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!)!;

        Assert.That(context.IsDefaultHashSetOrigin(property.Instance!), Is.EqualTo(expected));
    }

    [TestCase("System.Collections.Generic.ISet<int> ids = data; return ids.Add(17) ? 1 : 0;")]
    [TestCase("System.Collections.Generic.IReadOnlySet<int> ids = data; return ids.Contains(17) ? 1 : 0;")]
    public void HashSetViewsUseTheTrackedMembershipState(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create(
            "int Target() { var data = new System.Collections.Generic.HashSet<int>(); " + body + " }"
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(
            lowered.Program.Blocks.Any(block => block.Name is { } name && subject.Factory.GetString(name) == "hash-set:default-comparer"),
            Is.True
        );
    }

    [Test]
    public async Task HashSetClauseDoesNotHideReceiverAllocation()
    {
        var (model, syntax, _, context) = await PrepareAsync("", "return new System.Collections.Generic.HashSet<int>().Count;");
        var expression = syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!;
        var lowered = new RoslynTotalExpressionLowerer(context).LowerClause(model.GetOperation(expression)!);

        Assert.That(lowered.Classification.IsExact, Is.False);
        Assert.That(new IrInterpreter(context.Factory).Evaluate(lowered.SafeCondition).Value!.Boolean, Is.False);
    }

    [TestCase("return data.Count;", 255)]
    [TestCase("return data.Contains(key + 0) ? 1 : 0;", 254)]
    public async Task HashSetBodyRejectsOverDeepReceiverAndArgumentWithoutStores(string body, int depth)
    {
        ArgumentNullException.ThrowIfNull(body);

        var (model, syntax, graph, context) = await PrepareAsync(
            "int key",
            "var data = new System.Collections.Generic.HashSet<int>(); " + body
        );
        context.TrackDefaultHashSets(graph);
        SyntaxNode expression = syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!;
        if (expression is ConditionalExpressionSyntax conditional)
        {
            expression = conditional.Condition;
        }
        var builder = new IrProgramBuilder(context.Factory);
        var entry = builder.CreateBlock();
        var exceptional = builder.CreateBlock();
        var site = context.Factory.CreateOperation();
        builder.ExceptionalExit(exceptional, site);
        var lowered = new RoslynTotalExpressionLowerer(context, builder, exceptional).LowerBodyValue(
            model.GetOperation(expression)!,
            entry,
            depth
        );

        Assert.That(lowered.Classification.IsExact, Is.False);
        Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.ExpressionDepthLimit));
        builder.Return(lowered.Continuation, site, context.Factory.Integer(0));

        Assert.That(
            builder.Build().Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>().Where(write => write.IsStore),
            Is.Empty
        );
    }

    [TestCase("List", true)]
    [TestCase("Queue", true)]
    [TestCase("Stack", true)]
    [TestCase("HashSet", false)]
    public async Task OpaqueCountFallbackPreservesOnlyCertifiedNonnegativeDomains(string collection, bool nonnegative)
    {
        ArgumentNullException.ThrowIfNull(collection);

        var (model, syntax, _, context) = await PrepareAsync(
            "System.Collections.Generic." + collection + "<int> data",
            "return data.Count;"
        );
        var expression = syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!;
        var operation = (Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation)model.GetOperation(expression)!;
        var builder = new IrProgramBuilder(context.Factory);
        var entry = builder.CreateBlock();
        var exceptional = builder.CreateBlock();
        builder.ExceptionalExit(exceptional, context.Factory.CreateOperation());
        var lowered = new RoslynTotalExpressionLowerer(context, builder, exceptional).EmitOpaqueCall(
            operation,
            operation.Property.GetMethod!,
            [],
            entry,
            null,
            default
        );

        Assert.That(lowered.Classification.IsExact, Is.True);
        builder.Return(lowered.Continuation, context.Site(operation), lowered.Value);
        var masks = builder
            .Build()
            .Blocks.SelectMany(block => block.Instructions)
            .OfType<IrAssignInstruction>()
            .Select(assignment => assignment.Value)
            .OfType<IrBinaryTerm>()
            .Where(term => term.Operator == IrBinaryOperator.BitwiseAnd)
            .ToImmutableArray();

        Assert.That(masks.Length, Is.EqualTo(nonnegative ? 1 : 0));
        if (nonnegative)
        {
            Assert.That(
                new IrInterpreter(context.Factory).Evaluate(masks.Single().Right).Value!.IntegerNumericValue,
                Is.EqualTo(new System.Numerics.BigInteger(int.MaxValue))
            );
        }
    }

    [TestCase("list", "new System.Collections.Generic.List<int>()", true)]
    [TestCase("list", "incoming", false)]
    [TestCase("dict", "new System.Collections.Generic.Dictionary<int, int>()", true)]
    [TestCase("dict", "incoming", false)]
    [TestCase("set", "new System.Collections.Generic.HashSet<int>()", true)]
    [TestCase("set", "incoming", false)]
    public async Task NullableCoalescingAssignmentUsesUnifiedOriginRule(string kind, string fallback, bool expected)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(fallback);

        var (interfaceType, creation) = kind switch
        {
            "list" => ("System.Collections.Generic.IList<int>", "new System.Collections.Generic.List<int>()"),
            "dict" => ("System.Collections.Generic.IDictionary<int, int>", "new System.Collections.Generic.Dictionary<int, int>()"),
            "set" => ("System.Collections.Generic.ICollection<int>", "new System.Collections.Generic.HashSet<int>()"),
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var (model, syntax, graph, context) = await PrepareAsync(
            "bool choose, " + interfaceType + " incoming",
            interfaceType + " data = choose ? " + creation + " : null; data ??= " + fallback + "; return data.Count;"
        );
        context.TrackFreshLists(graph);
        context.TrackDefaultDictionaries(graph);
        context.TrackDefaultHashSets(graph);
        var property = (Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation)
            model.GetOperation(syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!)!;
        var tracked = kind switch
        {
            "list" => context.IsExactList(property.Instance!),
            "dict" => context.IsDefaultDictionaryOrigin(property.Instance!),
            _ => context.IsDefaultHashSetOrigin(property.Instance!),
        };

        Assert.That(tracked, Is.EqualTo(expected));
    }

    [TestCase("list", "choose ? new System.Collections.Generic.List<int>() : new System.Collections.Generic.List<int>()", true)]
    [TestCase("list", "choose ? new System.Collections.Generic.List<int>() : incoming", false)]
    [TestCase("list", "(choose ? new System.Collections.Generic.List<int>() : null) ?? new System.Collections.Generic.List<int>()", true)]
    [TestCase("list", "(choose ? new System.Collections.Generic.List<int>() : null) ?? incoming", false)]
    [TestCase("dict", "choose ? new System.Collections.Generic.Dictionary<int, int>() : new System.Collections.Generic.Dictionary<int, int>()", true)]
    [TestCase("dict", "choose ? new System.Collections.Generic.Dictionary<int, int>() : incoming", false)]
    [TestCase("dict", "(choose ? new System.Collections.Generic.Dictionary<int, int>() : null) ?? new System.Collections.Generic.Dictionary<int, int>()", true)]
    [TestCase("dict", "(choose ? new System.Collections.Generic.Dictionary<int, int>() : null) ?? incoming", false)]
    [TestCase("set", "choose ? new System.Collections.Generic.HashSet<int>() : new System.Collections.Generic.HashSet<int>()", true)]
    [TestCase("set", "choose ? new System.Collections.Generic.HashSet<int>() : incoming", false)]
    [TestCase("set", "(choose ? new System.Collections.Generic.HashSet<int>() : null) ?? new System.Collections.Generic.HashSet<int>()", true)]
    [TestCase("set", "(choose ? new System.Collections.Generic.HashSet<int>() : null) ?? incoming", false)]
    public async Task AssignedConditionalAndCoalesceExpressionsUseUnifiedOriginRule(string kind, string expression, bool expected)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(expression);

        var interfaceType = kind switch
        {
            "list" => "System.Collections.Generic.IList<int>",
            "dict" => "System.Collections.Generic.IDictionary<int, int>",
            "set" => "System.Collections.Generic.ICollection<int>",
            _ => throw new ArgumentOutOfRangeException(nameof(kind)),
        };
        var (model, syntax, graph, context) = await PrepareAsync(
            "bool choose, " + interfaceType + " incoming",
            interfaceType + " data; data = " + expression + "; return data.Count;"
        );
        context.TrackFreshLists(graph);
        context.TrackDefaultDictionaries(graph);
        context.TrackDefaultHashSets(graph);
        var property = (Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation)
            model.GetOperation(syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!)!;
        var tracked = kind switch
        {
            "list" => context.IsExactList(property.Instance!),
            "dict" => context.IsDefaultDictionaryOrigin(property.Instance!),
            _ => context.IsDefaultHashSetOrigin(property.Instance!),
        };

        Assert.That(tracked, Is.EqualTo(expected));
    }

    [TestCase("publish(data); data[17] = 23; return data[17];", true, false)]
    [TestCase("var alias = (data = new System.Collections.Generic.Dictionary<int, int>()); return alias.ContainsKey(17) ? 1 : 0;", true, false)]
    [TestCase("data = new System.Collections.Generic.Dictionary<int, int>(comparer); data[17] = 23; return data[17];", false, false)]
    public void UnifiedDefaultMapOriginOmitsComparerBranchOnlyWhenProven(string body, bool expectsModeled, bool expectsUnknownBranch)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target(System.Action<System.Collections.Generic.Dictionary<int, int>> publish, System.Collections.Generic.IEqualityComparer<int> comparer) "
                + "{ var data = new System.Collections.Generic.Dictionary<int, int>(); " + body + " }"
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(
            lowered.Program.Blocks.SelectMany(block => block.Instructions)
                .Any(instruction => IrOpaqueCallSite.DictionaryInitializationPrimitive(subject.Factory, instruction.Operation) == "System_Int32"),
            Is.EqualTo(expectsModeled)
        );
        Assert.That(
            lowered.Program.Blocks.Any(block => block.Name is { } name && subject.Factory.GetString(name) == "dictionary:unknown-comparer"),
            Is.EqualTo(expectsUnknownBranch)
        );
    }

    [TestCase("System.Collections.Generic.IReadOnlyDictionary<int, int>")]
    [TestCase("System.Collections.Generic.IDictionary<int, int>")]
    public async Task DictionaryInterfaceCountClauseUsesTrackedReceiver(string viewType)
    {
        ArgumentNullException.ThrowIfNull(viewType);

        var (model, syntax, graph, context) = await PrepareAsync(
            "",
            "var data = new System.Collections.Generic.Dictionary<int, int>(); " + viewType + " view = data; return view.Count;"
        );
        context.TrackDefaultDictionaries(graph);
        var property = (Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation)
            model.GetOperation(syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!)!;

        Assert.That(context.IsDefaultDictionaryOrigin(property.Instance!), Is.True);
        Assert.That(new RoslynTotalExpressionLowerer(context).LowerClause(property).Classification.IsExact, Is.True);
    }

    [TestCase("System.Collections.Generic.IReadOnlyDictionary<int, int>")]
    [TestCase("System.Collections.Generic.IDictionary<int, int>")]
    public async Task DictionaryInterfaceCountClauseRequiresProvenReceiver(string viewType)
    {
        ArgumentNullException.ThrowIfNull(viewType);

        var (model, syntax, _, context) = await PrepareAsync(viewType + " view", "return view.Count;");
        var property = (Microsoft.CodeAnalysis.Operations.IPropertyReferenceOperation)
            model.GetOperation(syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!)!;

        Assert.That(new RoslynTotalExpressionLowerer(context).LowerClause(property).Classification.IsExact, Is.False);
    }

    [Test]
    public void DictionaryInterfaceCountAfterModeledAddReadsStoredCount()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() { var data = new System.Collections.Generic.Dictionary<int, int>(); data.Add(1, 17); "
                + "System.Collections.Generic.IReadOnlyDictionary<int, int> view = data; return view.Count; }"
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(UsesDictionaryCount(subject, lowered.Program), Is.True);
        var options = new IrProgramReplayOptions(request =>
            subject.Factory.GetVariableInfo(request.Variable).Type == subject.Factory.BooleanType
                ? subject.Factory.CreateBooleanValue(false)
                : null
        );
        var replay = new IrProgramInterpreter(subject.Factory).Execute(lowered.Program, null, 5000, options);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(1));
    }

    [Test]
    public void DictionaryInterfaceCountAfterOpaqueAddDoesNotReadModeledCount()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(System.Collections.Generic.IDictionary<int, int> incoming) { var edit = incoming; edit.Add(1, 17); return edit.Count; }"
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(UsesDictionaryCount(subject, lowered.Program), Is.False);
    }

    private static bool UsesDictionaryCount(TypedProgramSubject subject, IrProgram program)
    {
        var terms = program.Blocks.SelectMany(static block => block.Instructions).OfType<IrAssignInstruction>()
            .Select(static instruction => instruction.Value)
            .Concat(
                program.Blocks.SelectMany(static block => block.Instructions).OfType<IrReturnInstruction>()
                    .Select(static instruction => instruction.Value!)
            );
        return terms.OfType<IrOpaqueTerm>()
            .Any(term => subject.Factory.GetString(subject.Factory.GetMemberInfo(term.Member).Name)
                .EndsWith("dictionary:count", StringComparison.Ordinal));
    }

    private static async Task<(
        SemanticModel Model,
        MethodDeclarationSyntax Syntax,
        ControlFlowGraph Graph,
        TotalLoweringContext Context
    )> PrepareAsync(string parameters, string body)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static int Target(" + parameters + ") { " + body + " } }"
        );
        var compilation = CSharpCompilation.Create(
            "DictionaryDomainBoundary",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!);
        return (model, syntax, ControlFlowGraph.Create(syntax, model)!, context);
    }
}
