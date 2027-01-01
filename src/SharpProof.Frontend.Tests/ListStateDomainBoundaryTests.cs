using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ListStateDomainBoundaryTests
{
    [TestCase(
        "void Target(System.Collections.Generic.List<Item> data, Item value) { data[^1] = value; } public sealed class Item { }",
        true
    )]
    [TestCase(
        "void Target(System.Collections.Generic.List<Item> data, Item value) { data[^1] = value; } public struct Item { public int Value; }",
        true
    )]
    [TestCase(
        "void Target(System.Collections.Generic.List<System.Numerics.Vector3> points, System.Numerics.Vector3 value) { points[^1] = value; }",
        true
    )]
    [TestCase("void Target(System.Collections.Generic.List<object> data, object value) { data[^2] = value; }", true)]
    [TestCase("void Target(System.Collections.Generic.List<int> data, int n) { data[^1] = n; }", true)]
    [TestCase("void Target(System.Collections.Generic.List<Item> data, Item value) { data[^1] = value; } public interface Item { }", true)]
    [TestCase("void Target(System.Collections.Generic.IList<object> data, object value) { data[^1] = value; }", true)]
    [TestCase("void Target(System.Collections.Generic.List<object> data, object value, int n) { data[^n] = value; }", true)]
    public void FromEndStoreRequiresModeledListStorage(string member, bool exact)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.EqualTo(exact));
    }

    [TestCase("int Target(System.Collections.Generic.List<int> data) => Last(data); static int Last(System.Collections.Generic.List<int> data) => data[^1];", true, true)]
    [TestCase("int Target(System.Collections.Generic.List<int> data) => Last(data); static int Last(System.Collections.Generic.List<int> data) => data[^1];", false, true)]
    [TestCase("void Target(System.Collections.Generic.List<int> data, int v) => SetLast(data, v); static void SetLast(System.Collections.Generic.List<int> data, int v) => data[^1] = v;", false, true)]
    [TestCase("int Target(System.Collections.Generic.List<int> data) => Last(data); static int Last(System.Collections.Generic.List<int> data) => data[^1]++;", true, true)]
    [TestCase("int Target(System.Collections.Generic.List<int> data) => new Child(data).Value; public class Base { public int Value; public Base(int value) => Value = value; } public class Child : Base { public Child(System.Collections.Generic.List<int> data) : base(data[^1]) { } }", true, true)]
    [TestCase("int Target(System.Collections.Generic.IList<int> data) => Last(data); static int Last(System.Collections.Generic.IList<int> data) => data[^1];", false, false)]
    [TestCase("void Target(System.Collections.Generic.IList<int> data, int v) => SetLast(data, v); static void SetLast(System.Collections.Generic.IList<int> data, int v) => data[^1] = v;", false, false)]
    public void FromEndListAccessInHelpersAndInitializersFollowsListAdmission(string member, bool opaqueCalls, bool exact)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: opaqueCalls);

        Assert.That(lowered.IsExact, Is.EqualTo(exact), lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(System.Collections.Generic.List<int> data) => data[^1]++;", true)]
    [TestCase("int Target(System.Collections.Generic.List<int> data) => --data[^1];", true)]
    [TestCase("int Target(System.Collections.Generic.List<int> data) => checked(++data[^1]);", true)]
    [TestCase("int Target(System.Collections.Generic.List<int> data) => data[^2]++;", true)]
    [TestCase("int Target(System.Collections.Generic.List<int> data, int n) => data[^n]++;", true)]
    [TestCase("int Target(System.Collections.Generic.IList<int> data) => data[^1]++;", false)]
    [TestCase(
        "int Target(int n) { System.Collections.Generic.IList<int> view = new System.Collections.Generic.List<int>(); view.Add(3); return view[^n]++; }",
        true
    )]
    [TestCase("long Target(System.Collections.Generic.List<long> data) => data[^1]++;", true)]
    [TestCase(
        "int Target(System.Collections.Generic.List<int> data) => ((System.Collections.Generic.List<int>)((dynamic)data).GetList(ref data))[^1]++;",
        true
    )]
    public void FromEndIncrementRequiresModeledListStorage(string member, bool exact)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.EqualTo(exact));
    }

    [TestCase("IList<int>", "List<int>", "data.Add(7); return data[0];")]
    [TestCase("ICollection<int>", "HashSet<int>", "data.Add(7); return data.Count;")]
    [TestCase("Dictionary<int, int>", "Dictionary<int, int>", "data[1] = 7; return data[1];")]
    public void SourceHelpersKeepTheReceiverImplementationAcrossFreshReplacements(string view, string implementation, string read)
    {
        using var subject = TypedProgramSubject.Create(
            $$"""
            int Target(bool reset) => Read(new System.Collections.Generic.{{implementation}}(), reset);
            static int Read(System.Collections.Generic.{{view}} data, bool reset)
            {
                if (reset) data = new System.Collections.Generic.{{implementation}}();
                {{read}}
            }
            """
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var stores = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrWriteInstruction>();
        Assert.That(stores.Any(static write => write.IsFieldStore && write.Index != null), Is.True);
    }

    [TestCase("data = incoming;")]
    [TestCase("Replace(ref data, incoming);")]
    public void UnknownReceiverReplacementsDoNotInheritTheEntryImplementation(string replacement)
    {
        using var subject = TypedProgramSubject.Create(
            $$"""
            int Target(System.Collections.Generic.IList<int> incoming) =>
                Read(new System.Collections.Generic.List<int>(), incoming);
            static int Read(System.Collections.Generic.IList<int> data, System.Collections.Generic.IList<int> incoming)
            {
                {{replacement}}
                return data[0];
            }
            static void Replace(ref System.Collections.Generic.IList<int> data, System.Collections.Generic.IList<int> incoming) =>
                data = incoming;
            """
        );

        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }

    [TestCase("var alias = data;", true)]
    [TestCase("var alias = data; alias = data = new System.Collections.Generic.List<int>();", true)]
    [TestCase("System.Collections.Generic.IList<int> alias = data;", true)]
    [TestCase("System.Collections.Generic.ICollection<int> alias = data;", true)]
    [TestCase("System.Collections.Generic.IReadOnlyList<int> alias = data;", true)]
    [TestCase("System.Collections.Generic.IReadOnlyCollection<int> alias = data;", true)]
    [TestCase("var alias = choose ? data : new System.Collections.Generic.List<int>();", true)]
    [TestCase("var alias = choose ? data : incoming;", false)]
    [TestCase("var alias = data; publish(alias);", true)]
    [TestCase("var alias = data; System.Action callback = () => publish(alias);", false)]
    [TestCase("var alias = data; ref var byref = ref alias;", false)]
    [TestCase("System.Collections.Generic.IList<int> alias = data; ((dynamic)publish).Change(ref alias);", false)]
    [TestCase("var alias = data; ((dynamic)publish).Change(out alias);", false)]
    [TestCase("var alias = data; ((dynamic)publish).Change(alias);", true)]
    [TestCase("var alias = data; alias = alias;", false)]
    [TestCase("var alias = data; publish(data);", true)]
    public async Task ExactListAliasesRequireProvenDefinitions(string declarations, bool expected)
    {
        ArgumentNullException.ThrowIfNull(declarations);

        var (model, syntax, graph, context) = await PrepareAsync(
            "bool choose, System.Collections.Generic.IList<int> incoming, System.Action<System.Collections.Generic.IList<int>> publish",
            "var data = new System.Collections.Generic.List<int>(); " + declarations + " return alias.Count;"
        );
        context.TrackFreshLists(graph);
        var property = (IPropertyReferenceOperation)
            model.GetOperation(syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!)!;

        Assert.That(context.IsExactList(property.Instance!), Is.EqualTo(expected));
    }

    [TestCase("var alias = data; publish(alias);", true)]
    [TestCase("System.Collections.Generic.IList<int> alias = data; publish(data);", true)]
    [TestCase("var alias = choose ? data : new System.Collections.Generic.List<int>();", true)]
    [TestCase("var alias = choose ? data : incoming;", false)]
    [TestCase("var alias = data; ref var storage = ref alias;", false)]
    [TestCase("System.Collections.Generic.IList<int> alias = data; System.Action change = () => alias = incoming;", false)]
    [TestCase("var alias = data; alias = alias;", false)]
    public async Task ExactListIdentitySurvivesPublicationButNotUnprovenBindings(string declarations, bool expected)
    {
        ArgumentNullException.ThrowIfNull(declarations);

        var (model, syntax, graph, context) = await PrepareAsync(
            "bool choose, System.Collections.Generic.IList<int> incoming, System.Action<System.Collections.Generic.IList<int>> publish",
            "var data = new System.Collections.Generic.List<int>(); " + declarations + " return alias.Count;"
        );
        context.TrackFreshLists(graph);
        var property = (IPropertyReferenceOperation)
            model.GetOperation(syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!)!;

        Assert.That(context.IsExactList(property.Instance!), Is.EqualTo(expected));
    }

    [TestCase("new System.Collections.Generic.List<int>()", true)]
    [TestCase("incoming", false)]
    public async Task LocalAssignmentReceiverUsesTheAssignedImplementation(string value, bool expected)
    {
        ArgumentNullException.ThrowIfNull(value);

        var (model, syntax, graph, context) = await PrepareAsync(
            "System.Collections.Generic.IList<int> incoming",
            "System.Collections.Generic.IList<int> alias = null; return (alias = " + value + ").Count;"
        );
        context.TrackFreshLists(graph);
        var property = (IPropertyReferenceOperation)
            model.GetOperation(syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!)!;

        Assert.That(context.IsExactList(property.Instance!), Is.EqualTo(expected));
    }

    [TestCase("int", true)]
    [TestCase("long", true)]
    [TestCase("object", true)]
    [TestCase("string", true)]
    [TestCase("int[]", true)]
    [TestCase("decimal", true)]
    [TestCase("System.Guid", true)]
    public async Task ElementStorageAdmitsInterpretedAndOpaqueValueDomains(string element, bool contents)
    {
        ArgumentNullException.ThrowIfNull(element);

        var (model, syntax, _, _) = await PrepareAsync(
            "System.Collections.Generic.List<" + element + "> data",
            "data.Add(default(" + element + ")); var item = data[0]; return data.Count;"
        );
        var invocation = (IInvocationOperation)model.GetOperation(syntax.DescendantNodes().OfType<InvocationExpressionSyntax>().Single())!;
        var properties = syntax
            .DescendantNodes()
            .OfType<ElementAccessExpressionSyntax>()
            .Select(node => (IPropertyReferenceOperation)model.GetOperation(node)!)
            .ToImmutableArray();

        Assert.That(CSharpOperationSemantics.IsListStateMember(invocation.TargetMethod), Is.EqualTo(contents));
        Assert.That(CSharpOperationSemantics.IsConcreteListStateMember(invocation.TargetMethod), Is.EqualTo(contents));
        Assert.That(CSharpOperationSemantics.IsListStateMember(properties.Single().Property.GetMethod!), Is.EqualTo(contents));

        var count = (IPropertyReferenceOperation)
            model.GetOperation(syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!)!;

        Assert.That(CSharpOperationSemantics.IsListStateMember(count.Property.GetMethod!), Is.True);
        Assert.That(CSharpOperationSemantics.IsConcreteListStateMember(count.Property.GetMethod!), Is.True);
    }

    [Test]
    public async Task ReadOnlyListInterfacesAdmitStateMembersOnlyAsNonConcreteViews()
    {
        var (model, syntax, _, _) = await PrepareAsync(
            "System.Collections.Generic.IReadOnlyList<int> list, System.Collections.Generic.IReadOnlyCollection<int> collection",
            "return list[0] + collection.Count;"
        );
        var indexer = syntax.DescendantNodes().OfType<ElementAccessExpressionSyntax>().Single();
        var count = syntax.DescendantNodes().OfType<MemberAccessExpressionSyntax>().Single();
        var indexerGetter = ((IPropertyReferenceOperation)model.GetOperation(indexer)!).Property.GetMethod!;
        var countGetter = ((IPropertyReferenceOperation)model.GetOperation(count)!).Property.GetMethod!;

        Assert.That(CSharpOperationSemantics.IsListStateMember(indexerGetter), Is.True);
        Assert.That(CSharpOperationSemantics.IsListStateMember(countGetter), Is.True);
        Assert.That(CSharpOperationSemantics.IsConcreteListStateMember(indexerGetter), Is.False);
        Assert.That(CSharpOperationSemantics.IsConcreteListStateMember(countGetter), Is.False);
    }

    [TestCase("int Target(System.Collections.Generic.IReadOnlyList<int> data) => data[^1];", false)]
    [TestCase(
        "int Target() { var data = new System.Collections.Generic.List<int>(); data.Add(17); System.Collections.Generic.IReadOnlyList<int> view = data; return view[^1]; }",
        true
    )]
    public void ReadOnlyListFromEndReadUsesListStorageOnlyForTrackedLists(string member, bool usesListModel)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var usesListValue = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrAssignInstruction>()
            .Select(static instruction => instruction.Value)
            .OfType<IrOpaqueTerm>()
            .Any(term => subject.Factory.GetString(subject.Factory.GetMemberInfo(term.Member).Name).EndsWith("list:value", StringComparison.Ordinal));
        Assert.That(usesListValue, Is.EqualTo(usesListModel));
    }

    [TestCase("new System.Collections.Generic.List<int>()", true)]
    [TestCase("new System.Collections.Generic.List<decimal>()", true)]
    [TestCase("new System.Collections.Generic.List<int>(4)", true)]
    [TestCase("new System.Collections.Generic.List<int>(new[] { 17 })", false)]
    [TestCase("new System.Collections.Generic.List<int>() { 17 }", false)]
    public async Task OnlyEmptyListConstructorsEstablishEmptyState(string expression, bool expected)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var (model, syntax, _, _) = await PrepareAsync("", "var data = " + expression + "; return data.Count;");
        var creation = syntax.DescendantNodes().OfType<ObjectCreationExpressionSyntax>().Single();

        Assert.That(CSharpOperationSemantics.IsEmptyListCreation(model.GetOperation(creation)!), Is.EqualTo(expected));
    }

    [TestCase("int Target(int capacity) { var values = new System.Collections.Generic.List<int>(capacity); values.Add(17); return values[0]; }", false)]
    [TestCase("int Target(int n) { System.Collections.Generic.IList<int> items = new System.Collections.Generic.List<int>(capacity: n++); items.Add(n); return items[0]; }", true)]
    [TestCase("int Target(int x) { var data = new System.Collections.Generic.List<int>(4); System.Collections.Generic.IList<int> alias = data; alias.Add(x); return data.Count; }", true)]
    public void CapacityConstructionLowersThroughFreshListStorage(string member, bool opaqueCalls)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: opaqueCalls);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var writes = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>();
        Assert.That(writes.Any(write => write.IsStore && write.Region == IrWriteRegion.Field), Is.True);
    }

    [TestCase("receiver", 255)]
    [TestCase("argument", 254)]
    [TestCase("value", 254)]
    [TestCase("unsupported", 0)]
    public async Task RejectedAccessNeverEmitsLogicalStores(string shape, int depth)
    {
        ArgumentNullException.ThrowIfNull(shape);

        var body = shape switch
        {
            "receiver" => "return data.Count;",
            "argument" => "return data[0 + key];",
            "value" => "data[0] = key + 0; return 0;",
            "unsupported" => "data.Clear(); return 0;",
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
        var (model, syntax, graph, context) = await PrepareAsync(
            "int key",
            "var data = new System.Collections.Generic.List<int>(); " + body
        );
        context.TrackFreshLists(graph);
        SyntaxNode expression = shape switch
        {
            "receiver" or "argument" => syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!,
            "value" => syntax.DescendantNodes().OfType<AssignmentExpressionSyntax>().Single(),
            _ => syntax.DescendantNodes().OfType<InvocationExpressionSyntax>().Single(),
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
        builder.Return(lowered.Continuation, site, context.Factory.Integer(0));

        Assert.That(
            builder.Build().Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>().Where(write => write.IsStore),
            Is.Empty
        );
    }

    [Test]
    public async Task PublishedAssignmentResultRetainsItsAllocatedImplementation()
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static System.Collections.Generic.List<int> Published; public static int Target() { return (Published = new System.Collections.Generic.List<int>()).Count; } }"
        );
        var compilation = CSharpCompilation.Create(
            "ListPublication",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!);
        context.TrackFreshLists(ControlFlowGraph.Create(syntax, model)!);
        var property = (IPropertyReferenceOperation)
            model.GetOperation(syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!)!;

        Assert.That(context.IsExactList(property.Instance!), Is.True);
    }

    [TestCase("data.Count", 255)]
    [TestCase("Get().Count", 0)]
    [TestCase("data[Index()]", 0)]
    [TestCase("Static", 0)]
    public async Task ListClausesDeclineUnsupportedReceiversIndexesAndDepth(string expression, int depth)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static int Target(System.Collections.Generic.List<int> data) { return "
                + expression
                + "; } static System.Collections.Generic.List<int> Get() => null; static int Index() => 0; static int Static => 0; }"
        );
        var compilation = CSharpCompilation.Create(
            "ListClauseBoundary",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .First();
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!);
        var operation = model.GetOperation(syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!)!;
        var lowered = new RoslynTotalExpressionLowerer(context).LowerClause(operation, depth: depth);

        Assert.That(lowered.Classification.IsExact, Is.False);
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
            "ListDomainBoundary",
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
