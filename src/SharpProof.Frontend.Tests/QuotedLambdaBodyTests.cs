using System.Linq.Expressions;
using System.Numerics;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class QuotedLambdaBodyTests
{
    [TestCase("x * 100 + y * 10 + offset / y")]
    [TestCase("Evaluate(x, offset, y)")]
    public async Task NestedQuotesBindEachEnclosingInputAtTheRightInvocation(string projection)
    {
        ArgumentNullException.ThrowIfNull(projection);
        using var subject = TypedProgramSubject.Create(
            "System.Linq.Expressions.Expression<System.Func<int, System.Linq.Expressions.Expression<System.Func<int, int>>>> " +
            "Target(int offset) => x => y => " + projection + "; " +
            "static int Evaluate(int x, int offset, int y) => x * 100 + y * 10 + offset / y;"
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambdas = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().ToArray();
        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(owner.IsExact, Is.True, owner.Classification.Abstention.ToString());
        Assert.That(owner.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrThrowInstruction>()
            .Any(fault => fault.ExceptionKind == IrExceptionKind.DivideByZero), Is.False);
        var outer = Lower(lambdas[0], out var outerContext);
        Assert.That(outerContext.CaptureInputs.Length, Is.EqualTo(1));
        var construction = outer.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>()
            .Single(call => IrOperationSites.Describe(subject.Factory, call.Operation) ==
                IrOpaqueCallSite.Describe(IrOpaqueCallEffects.All, "expression-tree"));
        Assert.That(subject.Factory.GetOperationInfo(construction.Operation).SourceSpan!.Start, Is.EqualTo(lambdas[1].SpanStart));
        var outerFaults = outer.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrThrowInstruction>();
        Assert.That(outerFaults.Any(fault => fault.ExceptionKind == IrExceptionKind.DivideByZero), Is.False);

        var inner = Lower(lambdas[1], out var innerContext);
        Assert.That(innerContext.CaptureInputs.Length, Is.EqualTo(2));
        // The invocation parameter precedes captures in declaration order.
        var interpreter = new IrProgramInterpreter(subject.Factory);
        var result = interpreter.Execute(inner.Program, Inputs(3));
        var compiled = ((Expression<Func<int, Expression<Func<int, int>>>>)subject.Invoke([7])!).Compile()(2).Compile();
        Assert.That(result.ConsumedApproximation, Is.False);
        Assert.That(result.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(compiled(3))));
        Assert.That(interpreter.Execute(inner.Program, Inputs(0)).Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
        Assert.Throws<DivideByZeroException>(() => compiled(0));

        System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue> Inputs(int y) =>
            ImmutableDictionaryCapture.Create(innerContext.Inputs, binding => binding.Entry,
                binding => subject.Value(binding.Entry, binding == innerContext.Inputs[0] ? y : binding == innerContext.Inputs[1] ? 7 : 2));

        FrontendProgramLoweringResult Lower(LambdaExpressionSyntax lambda, out TotalLoweringContext context)
        {
            var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
            context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
            Assert.That(SourceBodyGraphs.CreateGraph(lambda, method, model, token, standaloneContext: context), Is.Null);
            var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context);
            Assert.That(graph, Is.Not.Null);
            var lowered = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
            Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
            return lowered;
        }
    }

    [Test]
    public async Task AQuotedProjectionReceivesItsEnclosingInputWhenInvoked()
    {
        using var subject = TypedProgramSubject.Create(
            "System.Linq.Expressions.Expression<System.Func<int, int>> Target(int offset) => value => value * 10 + offset;"
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };

        Assert.That(SourceBodyGraphs.CreateGraph(lambda, method, model, token, standaloneContext: context), Is.Null);
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        Assert.That(context.EntryVariables.Distinct().Count(), Is.EqualTo(2));
        var projection = RoslynProgramLowering.LowerCandidate(graph!, context);
        Assert.That(projection.IsExact, Is.True);
        var inputs = ImmutableDictionaryCapture.Create(context.Inputs, binding => binding.Entry,
            binding => subject.Value(binding.Entry, binding == context.Inputs[0] ? 3 : 7));
        var result = new IrProgramInterpreter(subject.Factory).Execute(projection.Program, inputs);
        var compiled = ((Expression<Func<int, int>>)subject.Invoke([7])!).Compile();
        Assert.That(result.ConsumedApproximation, Is.False);
        Assert.That(result.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(compiled(3))));
    }

    [TestCase("Count")]
    [TestCase("this.Count")]
    [TestCase("Threshold")]
    [TestCase("this.Threshold")]
    public async Task QuotedMemberReadsUseTheEnclosingReceiverAtInvocation(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(
            "System.Linq.Expressions.Expression<System.Func<int, int>> Target(int offset) { " +
            "var row = new Row { Count = 2, Threshold = 2 }; var result = row.Filter(offset); " +
            "row.Count = 7; row.Threshold = 7; return result; }",
            "public class Row { public int Count; public int Threshold { get; set; } " +
            "public System.Linq.Expressions.Expression<System.Func<int, int>> Filter(int offset) => x => x + offset + " + member + "; }"
        );
        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(owner.IsExact, Is.True, owner.Classification.Abstention.ToString());
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        Assert.That(SourceBodyGraphs.CreateGraph(lambda, method, model, token, standaloneContext: context), Is.Null);
        Assert.That(context.Receiver, Is.Null);
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        Assert.That(context.Inputs, Has.Length.EqualTo(3));
        Assert.That(context.Inputs[1], Is.EqualTo(context.Receiver));
        Assert.That(context.CaptureInputs, Has.Length.EqualTo(1));
        var projection = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(projection.IsExact, Is.True, projection.Classification.Abstention.ToString());

        // Seed the receiver with the values written after the tree was built.
        var state = new IrObjectState();
        foreach (var write in owner.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>())
        {
            if (write.Field is { } field)
            { state.WithField(field, subject.Value(context.Inputs[0].Entry, 7)); }
        }
        var receiver = subject.Factory.CreateReferenceValue(context.ReceiverValue()!.Type, state);
        var inputs = ImmutableDictionaryCapture.Create(context.Inputs, binding => binding.Entry,
            binding => binding == context.Receiver ? receiver : subject.Value(binding.Entry, binding == context.Inputs[0] ? 3 : 5));
        var result = new IrProgramInterpreter(subject.Factory).Execute(projection.Program, inputs);
        var compiled = ((Expression<Func<int, int>>)subject.Invoke([5])!).Compile();
        Assert.That(result.ConsumedApproximation, Is.False);
        Assert.That(result.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(compiled(3))));
    }

    [Test]
    public async Task CapturedDivisionCanFaultOnlyWhenTheTreeIsInvoked()
    {
        using var subject = TypedProgramSubject.Create(
            "System.Linq.Expressions.Expression<System.Func<int, int>> Target(int numerator) => divisor => numerator / divisor;"
        );
        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(owner.IsExact, Is.True);
        var ownerFaults = owner.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrThrowInstruction>();
        Assert.That(ownerFaults.Any(static fault => fault.ExceptionKind == IrExceptionKind.DivideByZero), Is.False);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        var projection = RoslynProgramLowering.LowerCandidate(graph!, context);
        Assert.That(projection.IsExact, Is.True);
        var inputs = ImmutableDictionaryCapture.Create(context.Inputs, binding => binding.Entry,
            binding => subject.Value(binding.Entry, binding == context.Inputs[0] ? 0 : 7));
        var result = new IrProgramInterpreter(subject.Factory).Execute(projection.Program, inputs);
        var compiled = ((Expression<Func<int, int>>)subject.Invoke([7])!).Compile();
        Assert.That(result.Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
        Assert.Throws<DivideByZeroException>(() => compiled(0));
    }

    [TestCase("limit++;")]
    [TestCase("System.Action change = () => limit++; change();")]
    [TestCase("System.Threading.Interlocked.Increment(ref limit);")]
    public async Task AQuotedPredicateCannotSnapshotAMutableCell(string write)
    {
        ArgumentNullException.ThrowIfNull(write);
        using var subject = TypedProgramSubject.Create(
            "System.Linq.Expressions.Expression<System.Func<int, bool>> Target(int limit) { " +
            "System.Linq.Expressions.Expression<System.Func<int, bool>> test = value => value > limit; " + write + " return test; }"
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().First();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context);
        Assert.That(graph, Is.Null);
        Assert.That(context.CaptureInputs, Is.Empty);
    }

    [TestCase("System.Collections.Generic.List<int>", "values => values.Contains(3)")]
    [TestCase("string", "value => value.StartsWith(\"v\")")]
    public async Task QuotedLibraryCallsRemainOpaqueAndDeferred(string input, string predicate)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(predicate);
        using var subject = TypedProgramSubject.Create(
            "System.Linq.Expressions.Expression<System.Func<" + input + ", bool>> Target() => " + predicate + ";"
        );
        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(owner.IsExact, Is.True);
        var construction = owner.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOperationSites.Describe(subject.Factory, construction.Operation),
            Is.EqualTo(IrOpaqueCallSite.Describe(IrOpaqueCallEffects.All, "expression-tree")));

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false);
        Assert.That(graph, Is.Not.Null);
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        var projection = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(projection.IsExact, Is.True);
        var call = projection.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("callback(20 / x)")]
    [TestCase("callback.Invoke(20 / x)")]
    public async Task QuotedCapturedDelegatesKeepCallEffectsAndArgumentOrder(string invocation)
    {
        ArgumentNullException.ThrowIfNull(invocation);
        using var subject = TypedProgramSubject.Create(
            "System.Linq.Expressions.Expression<System.Func<int, int>> Target(System.Func<int, int> callback) => x => " + invocation + ";"
        );
        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(owner.IsExact, Is.True, owner.Classification.Abstention.ToString());
        var instructions = owner.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>().Select(call => IrOperationSites.Describe(subject.Factory, call.Operation));
        Assert.That(calls, Does.Contain(IrOpaqueCallSite.Describe(IrOpaqueCallEffects.All, "expression-tree")));
        Assert.That(instructions.OfType<IrThrowInstruction>().Any(fault => fault.ExceptionKind == IrExceptionKind.DivideByZero), Is.False);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        Assert.That(context.CaptureInputs, Has.Length.EqualTo(1));
        var projection = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(projection.IsExact, Is.True, projection.Classification.Abstention.ToString());
        var call = projection.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);

        var compiled = ((Expression<Func<int, int>>)subject.Invoke([null!])!).Compile();
        Assert.Throws<DivideByZeroException>(() => compiled(0));
        Assert.Throws<NullReferenceException>(() => compiled(2));
        var interpreter = new IrProgramInterpreter(subject.Factory);
        Assert.That(interpreter.Execute(projection.Program, Inputs(0)).Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
        Assert.That(interpreter.Execute(projection.Program, Inputs(2)).Exception!.Kind, Is.EqualTo(IrExceptionKind.NullReference));

        System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue> Inputs(int x) =>
            ImmutableDictionaryCapture.Create(context.Inputs, binding => binding.Entry,
                binding => binding == context.Inputs[0] ? subject.Value(binding.Entry, x)
                    : subject.Factory.CreateNullValue(subject.Factory.GetVariableInfo(binding.Entry).Type));
    }

    [Test]
    public async Task ReadingTheProjectedMemberIsDeferredUntilInvocation()
    {
        using var subject = TypedProgramSubject.Create("System.Linq.Expressions.Expression<System.Func<string, int>> Target() => text => text.Length;");
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;

        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(owner.IsExact, Is.True);
        var instructions = owner.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var construction = instructions.OfType<IrCallInstruction>().Single();
        var outcome = instructions.OfType<IrHavocInstruction>().Single(static havoc => havoc.Variables.Length == 2);
        var treeType = subject.Factory.GetMemberInfo(construction.Member).ReturnType;
        Assert.That(treeType, Is.Not.EqualTo(subject.Factory.BooleanType));
        Assert.That(subject.Factory.GetVariableInfo(outcome.Variables[0]).Type, Is.EqualTo(subject.Factory.BooleanType));
        Assert.That(subject.Factory.GetVariableInfo(outcome.Variables[1]).Type, Is.EqualTo(treeType));
        Assert.That(IrOperationSites.Describe(subject.Factory, construction.Operation),
            Is.EqualTo(IrOpaqueCallSite.Describe(IrOpaqueCallEffects.All, "expression-tree")));
        Assert.That(instructions.OfType<IrThrowInstruction>().Any(static item => item.ExceptionKind == IrExceptionKind.NullReference), Is.False);
        Assert.That(SourceBodyGraphs.CreateGraph(lambda, method, model, token), Is.Null);

        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false);
        Assert.That(graph, Is.Not.Null);
        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsAnonymousFunction = true };
        var projection = RoslynProgramLowering.LowerCandidate(graph!, context);
        Assert.That(projection.IsExact, Is.True);

        var compiled = ((Expression<Func<string, int>>)subject.Invoke([])!).Compile();
        var interpreter = new IrProgramInterpreter(subject.Factory);
        var input = context.EntryVariables.Single();
        var text = ImmutableDictionaryCapture.Create(context.Inputs, static binding => binding.Entry,
            _ => subject.Factory.CreateStringValue("word"));
        var value = interpreter.Execute(projection.Program, text);
        Assert.That(value.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(compiled("word"))));
        Assert.That(value.ConsumedApproximation, Is.False);

        var missing = ImmutableDictionaryCapture.Create(context.Inputs, static binding => binding.Entry,
            _ => subject.Factory.CreateNullValue(subject.Factory.GetVariableInfo(input).Type));
        Assert.That(interpreter.Execute(projection.Program, missing).Exception!.Kind, Is.EqualTo(IrExceptionKind.NullReference));
        Assert.Throws<NullReferenceException>(() => compiled(null!));
    }

    [TestCase("public Child Child = new Child();")]
    [TestCase("public Child Child { get; } = new Child();")]
    public async Task QuotedMemberInitializersDeferCapturedValueEvaluation(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(
            "System.Linq.Expressions.Expression<System.Func<int, int>> Target(int numerator) => " +
            "x => new Parent { Child = { Number = numerator / x } }.Child.Number;",
            "public sealed class Parent { " + member + " } public sealed class Child { public int Number; }"
        );
        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(owner.IsExact, Is.True, owner.Classification.Abstention.ToString());
        var ownerInstructions = owner.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        Assert.That(ownerInstructions.OfType<IrWriteInstruction>(), Is.Empty);
        Assert.That(ownerInstructions.OfType<IrThrowInstruction>().Any(fault => fault.ExceptionKind == IrExceptionKind.DivideByZero), Is.False);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        Assert.That(context.CaptureInputs, Has.Length.EqualTo(1));
        var projection = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(projection.IsExact, Is.True, projection.Classification.Abstention.ToString());
        var interpreter = new IrProgramInterpreter(subject.Factory);
        var compiled = ((Expression<Func<int, int>>)subject.Invoke([20])!).Compile();
        var assignment = lambda.DescendantNodes().OfType<AssignmentExpressionSyntax>().Single(node => node.Left.ToString() == "Number");
        var writes = projection.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>();
        Assert.That(writes.Any(write => subject.Factory.GetOperationInfo(write.Operation).SourceSpan?.Start == assignment.SpanStart), Is.True);
        Assert.That(compiled(4), Is.EqualTo(5));
        Assert.That(interpreter.Execute(projection.Program, Inputs(0)).Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
        Assert.Throws<DivideByZeroException>(() => compiled(0));

        System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue> Inputs(int x) =>
            ImmutableDictionaryCapture.Create(context.Inputs, binding => binding.Entry,
                binding => subject.Value(binding.Entry, binding == context.Inputs[0] ? x : 20));
    }

    [Test]
    public void IndependentSelectorsInLargeOwnersNeedNoClosureStorage()
    {
        var chain = string.Concat(Enumerable.Repeat(".Parent", 20));
        var selectors = string.Concat(Enumerable.Repeat($"selector = row => row{chain}.Name; ", 100));
        using var subject = TypedProgramSubject.Create(
            "System.Linq.Expressions.Expression<System.Func<Row, string>> Target() { " +
            "System.Linq.Expressions.Expression<System.Func<Row, string>> selector; " + selectors + "return selector; }",
            "public sealed class Row { public string Name { get; set; } public Row Parent { get; set; } }"
        );

        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(owner.IsExact, Is.True, owner.Classification.Abstention.ToString());
        var sites = owner.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Where(call => IrOperationSites.Describe(subject.Factory, call.Operation) ==
                IrOpaqueCallSite.Describe(IrOpaqueCallEffects.All, "expression-tree"));
        Assert.That(sites.Count(), Is.EqualTo(100));
    }

    [Test]
    public async Task AProjectedExternalGetterRetainsItsUnknownEffectsOnlyInTheBody()
    {
        using var subject = TypedProgramSubject.Create("System.Linq.Expressions.Expression<System.Func<System.Uri, string>> Target() => uri => uri.Host;");
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(owner.IsExact, Is.True);
        var construction = owner.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOperationSites.Describe(subject.Factory, construction.Operation),
            Is.EqualTo(IrOpaqueCallSite.Describe(IrOpaqueCallEffects.All, "expression-tree")));

        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false);
        Assert.That(graph, Is.Not.Null);
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        var projection = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(projection.IsExact, Is.True);
        var getter = projection.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, getter.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("value ?? this")]
    [TestCase("value != null ? value : this")]
    public async Task QuotedSourceCallsEvaluateOnlyTheSelectedReceiver(string receiver)
    {
        ArgumentNullException.ThrowIfNull(receiver);
        using var subject = TypedProgramSubject.Create(
            "System.Linq.Expressions.Expression<System.Func<Row, int>> Target() => new Row { Offset = 7 }.Filter();",
            "public sealed class Row { public int Offset; public int Read(int n) => n + Offset; " +
            "public System.Linq.Expressions.Expression<System.Func<Row, int>> Filter() => value => (" + receiver + ").Read(3); }"
        );
        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(owner.IsExact, Is.True, owner.Classification.Abstention.ToString());
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        Assert.That(context.Receiver, Is.Not.Null);
        Assert.That(context.Inputs, Has.Length.EqualTo(2));
        var projection = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(projection.IsExact, Is.True, projection.Classification.Abstention.ToString());
        var interpreter = new IrProgramInterpreter(subject.Factory);
        var field = owner.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>()
            .First(write => write.IsFieldStore).Field!.Value;
        var lambdaTree = (LambdaExpression)subject.Invoke([])!;
        var compiled = lambdaTree.Compile();
        foreach (var present in new[] { true, false })
        {
            var result = interpreter.Execute(projection.Program, Inputs(present));
            Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), result.Unsupported?.Detail);
            var argument = present ? Activator.CreateInstance(lambdaTree.Parameters.Single().Type) : null;
            Assert.That(result.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)compiled.DynamicInvoke(argument)!)));
        }

        System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue> Inputs(bool present) =>
            ImmutableDictionaryCapture.Create(context.Inputs, binding => binding.Entry, binding =>
            {
                var type = subject.Factory.GetVariableInfo(binding.Entry).Type;
                if (!present && binding != context.Receiver)
                { return subject.Factory.CreateNullValue(type); }
                var offset = subject.Factory.CreateIntegerValue(subject.Factory.GetMemberInfo(field).ReturnType,
                    binding == context.Receiver ? 7L : 0L);
                return subject.Factory.CreateReferenceValue(type, new IrObjectState().WithField(field, offset));
            });
    }

    [Test]
    public async Task QuotedVoidActionRetainsDeferredMetadataCallEffects()
    {
        using var subject = TypedProgramSubject.Create(
            "System.Linq.Expressions.Expression<System.Action<System.Collections.Generic.List<int>>> Target() => values => values.Clear();"
        );
        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(owner.IsExact, Is.True);
        var construction = owner.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOperationSites.Describe(subject.Factory, construction.Operation),
            Is.EqualTo(IrOpaqueCallSite.Describe(IrOpaqueCallEffects.All, "expression-tree")));

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false);
        Assert.That(graph, Is.Not.Null);
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        var projection = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(projection.IsExact, Is.True);
        var call = projection.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("=> 60 / index;")]
    [TestCase("{ get { int denominator = index; return 60 / denominator; } }")]
    public async Task QuotedSourceIndexersBindTheCapturedIndexAtInvocation(string getter)
    {
        ArgumentNullException.ThrowIfNull(getter);
        using var subject = TypedProgramSubject.Create(
            "System.Linq.Expressions.Expression<System.Func<int, int>> Target(int offset) => n => new Row()[n + offset];",
            "public sealed class Row { public int this[int index] " + getter + " }"
        );
        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(owner.IsExact, Is.True, owner.Classification.Abstention.ToString());
        var ownerFaults = owner.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrThrowInstruction>();
        Assert.That(ownerFaults.Any(fault => fault.ExceptionKind == IrExceptionKind.DivideByZero), Is.False);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        Assert.That(context.CaptureInputs, Has.Length.EqualTo(1));
        var projection = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(projection.IsExact, Is.True, projection.Classification.Abstention.ToString());
        var interpreter = new IrProgramInterpreter(subject.Factory);
        var compiled = ((Expression<Func<int, int>>)subject.Invoke([2])!).Compile();
        var result = interpreter.Execute(projection.Program, Inputs(3));
        Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), result.Unsupported?.Detail);
        Assert.That(result.ConsumedApproximation, Is.False);
        Assert.That(result.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(compiled(3))));
        Assert.That(interpreter.Execute(projection.Program, Inputs(-2)).Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
        Assert.Throws<DivideByZeroException>(() => compiled(-2));

        System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue> Inputs(int n) =>
            ImmutableDictionaryCapture.Create(context.Inputs, binding => binding.Entry,
                binding => subject.Value(binding.Entry, binding == context.Inputs[0] ? n : 2));
    }

    [TestCase("System.Func<Row, bool>", "row => row.Kind == Kind.Active")]
    [TestCase("System.Func<Row, bool>", "row => row.Name == string.Empty")]
    [TestCase("System.Func<Row, bool>", "row => row.Tag == System.Guid.Empty")]
    [TestCase("System.Func<Row, bool>", "row => row.Created < System.DateTime.UtcNow")]
    [TestCase("System.Func<Row, string>", "row => row.Name ?? \"fallback\"")]
    [TestCase("System.Func<Row, bool>", "row => row.NullableCount == null")]
    [TestCase("System.Func<Row, bool>", "row => row.NullableCount != 5")]
    [TestCase("System.Func<Row, System.Collections.Generic.KeyValuePair<string, int>>", "row => new System.Collections.Generic.KeyValuePair<string, int>(row.Name, row.Number)")]
    [TestCase("System.Func<Row, int>", "row => row.Items[0]")]
    [TestCase("System.Func<Row, int>", "row => row.Scores[0]")]
    [TestCase("System.Func<Row, int[]>", "row => new[] { row.Number, 1 }")]
    [TestCase("System.Func<Row, bool>", "row => row.Tag == default")]
    [TestCase("System.Func<Row, System.Type>", "row => typeof(Row)")]
    [TestCase("System.Func<object, bool>", "item => item is Row")]
    [TestCase("System.Func<Row, bool>", "row => row.Name == nameof(Row)")]
    [TestCase("System.Func<Row, decimal>", "row => -(decimal)row.Number")]
    public async Task CommonQuotedProjectionsAndPredicatesLowerExactly(string delegateType, string body)
    {
        ArgumentNullException.ThrowIfNull(delegateType);
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create(
            $"System.Linq.Expressions.Expression<{delegateType}> Target() => {body};",
            "public enum Kind { None, Active } " +
            "public sealed class Row { public string Name; public int Number; public int? NullableCount; public System.Guid Tag; " +
            "public System.DateTime Created; public Kind Kind; public System.Collections.Generic.List<int> Items; public int[] Scores; }"
        );
        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(owner.IsExact, Is.True, owner.Classification.Abstention.ToString());

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        var projection = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(projection.IsExact, Is.True, projection.Classification.Abstention.ToString());
    }

    [TestCase("(int Key, string Name)", "row.Key")]
    [TestCase("Row<int>", "row.Value")]
    [TestCase("Row<int>", "row.Count")]
    [TestCase("Row<int>", "row.Alias")]
    [TestCase("Row<int>[]", "row[0].Value")]
    public async Task QuotedStructReadsKeepTheOrdinaryValueBoundaryAtInvocation(string input, string member)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(
            "System.Linq.Expressions.Expression<System.Func<" + input + ", int>> Target() => row => " + member + ";",
            "public readonly struct Row<T> { public readonly T Value; public int Count { get; } public T Alias => Value; }"
        );
        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(owner.IsExact, Is.True, owner.Classification.Abstention.ToString());
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        var projection = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(projection.IsExact, Is.True, projection.Classification.Abstention.ToString());

        // The enclosing call also has unknown effects. Only the independently
        // invoked projection should read the member at the body expression.
        Assert.That(MemberReads(owner.Program), Is.Empty);
        Assert.That(MemberReads(projection.Program), Has.Length.EqualTo(1));
        if (input.EndsWith("[]", StringComparison.Ordinal))
        {
            var faults = projection.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrThrowInstruction>()
                .Select(fault => fault.ExceptionKind);
            Assert.That(faults, Does.Contain(IrExceptionKind.NullReference));
            Assert.That(faults, Does.Contain(IrExceptionKind.IndexOutOfRange));
        }

        IrHavocInstruction[] MemberReads(IrProgram program) =>
            program.Blocks.SelectMany(block => block.Instructions).OfType<IrHavocInstruction>()
                .Where(havoc => havoc.Origin == IrHavocOrigin.Approximation &&
                    subject.Factory.GetOperationInfo(havoc.Operation).SourceSpan is { } span &&
                    span.Start == lambda.Body.SpanStart && span.Length == lambda.Body.Span.Length).ToArray();
    }

    [TestCase("row => row.Change")]
    [TestCase("row => row.Number + captured")]
    [TestCase("row => row.Refresh()")]
    [TestCase("row => row.WrappedRefresh()")]
    [TestCase("row => row.VirtualRead()")]
    [TestCase("row => row.RecursiveRead()")]
    public async Task EffectfulOrCapturedSelectorsStayUnavailable(string selector)
    {
        using var subject = TypedProgramSubject.Create(
            "System.Linq.Expressions.Expression<System.Func<Row, int>> Target(int captured) => " + selector + ";",
            "public class Row { public int Number; public int Change => Number++; public int Refresh() => Number++; " +
            "public int WrappedRefresh() => Refresh(); public virtual int VirtualRead() => Number; " +
            "public int RecursiveRead() => RecursiveRead(); }"
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        Assert.That(SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false), Is.Null);
    }

    [TestCase("System.Func<Row, int>", "value => (value ?? this).Count")]
    [TestCase("System.Func<Row, int>", "value => (value != null ? value : this).Count")]
    [TestCase("System.Func<Row, int>", "value => (value ?? this).Double")]
    [TestCase("System.Func<Row, string>", "value => (value ?? this).ToString()")]
    [TestCase("System.Func<Row, bool>", "value => value == this")]
    [TestCase("System.Func<Row, bool>", "value => ReferenceEquals(value, this)")]
    [TestCase("System.Func<Row, int>", "value => Read(this)")]
    public async Task QuotedEnclosingReceiverIsAdmittedInAnyExpressionPosition(string delegateType, string body)
    {
        ArgumentNullException.ThrowIfNull(delegateType);
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create(
            $"System.Linq.Expressions.Expression<{delegateType}> Target() => new Row {{ Count = 7 }}.Filter();",
            "public sealed class Row { public int Count; public int Double => Count * 2; " +
            "static int Read(Row row) => row.Count + 1; " +
            $"public System.Linq.Expressions.Expression<{delegateType}> Filter() => {body}; }}"
        );
        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(owner.IsExact, Is.True, owner.Classification.Abstention.ToString());
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        Assert.That(context.Receiver, Is.Not.Null);
        var projection = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(projection.IsExact, Is.True, projection.Classification.Abstention.ToString());
    }

    [TestCase("row => row.Double", 3, 6)]
    [TestCase("row => row.Inverted", 4, 15)]
    [TestCase("row => row.Number + Config.Offset", 3, 13)]
    public async Task QuotedSourceGettersLowerWithDeferredEvaluation(string body, int number, int expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create(
            $"System.Linq.Expressions.Expression<System.Func<Row, int>> Target() => {body};",
            "public static class Config { public static int Offset => 10; } " +
            "public sealed class Row { public int Number; public int Double => Number * 2; public int Inverted => 60 / Number; }"
        );
        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(owner.IsExact, Is.True, owner.Classification.Abstention.ToString());
        var ownerFaults = owner.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrThrowInstruction>();
        Assert.That(ownerFaults.Any(static fault => fault.ExceptionKind == IrExceptionKind.DivideByZero), Is.False);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        var projection = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(projection.IsExact, Is.True, projection.Classification.Abstention.ToString());

        var compiled = (LambdaExpression)subject.Invoke([])!;
        var rowType = compiled.Parameters.Single().Type;
        var row = Activator.CreateInstance(rowType)!;
        rowType.GetField("Number")!.SetValue(row, number);
        Assert.That(compiled.Compile().DynamicInvoke(row), Is.EqualTo(expected));
        if (body == "row => row.Inverted")
        {
            var zeroRow = Activator.CreateInstance(rowType)!;
            var thrown = Assert.Throws<System.Reflection.TargetInvocationException>(() => compiled.Compile().DynamicInvoke(zeroRow));
            Assert.That(thrown!.InnerException, Is.InstanceOf<DivideByZeroException>());
            var faults = projection.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrThrowInstruction>();
            Assert.That(faults.Any(static fault => fault.ExceptionKind == IrExceptionKind.DivideByZero), Is.True);
        }
    }

    [TestCase("row => row.Mutating")]
    [TestCase("row => Config.Next")]
    [TestCase("row => Config.FieldValue")]
    [TestCase("row => row.Synced")]
    [TestCase("row => row.VirtualValue")]
    [TestCase("row => row.Loop")]
    [TestCase("value => Mutate(this)")]
    [TestCase("value => (value ?? this).Refresh()")]
    [TestCase("value => value.BaseCount")]
    [TestCase("value => value.BaseRefresh()")]
    public async Task GeneralisedQuotedRulesStillRejectUnsafeReceiversAndGetters(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create(
            "System.Linq.Expressions.Expression<System.Func<Sub, int>> Target() => new Sub().Filter();",
            "public static class Config { static int s_counter; public static int Next => ++s_counter; public static int FieldValue => s_counter; } " +
            "public class Row { public int Count; public int Refresh() => Count++; } " +
            "public class Sub : Row { public int BaseCount => base.Count; public int BaseRefresh() => base.Refresh(); " +
            "public int Mutating => Count++; public virtual int VirtualValue => Count; public int Loop => Loop; " +
            "public int Synced { [System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] get => Count; } " +
            "static int Mutate(Sub row) => row.Count++; " +
            $"public System.Linq.Expressions.Expression<System.Func<Sub, int>> Filter() => {body}; }}"
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        Assert.That(SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context), Is.Null);
    }

    [Test]
    public async Task ConstructorEnclosingReceiverIsNotAdmittedByOwnerLowering()
    {
        using var subject = TypedProgramSubject.Create(
            "System.Linq.Expressions.Expression<System.Func<Box, int>> Target() => new Box().Filter;",
            "public sealed class Box { public int Count; public readonly System.Linq.Expressions.Expression<System.Func<Box, int>> Filter; " +
            "public Box() { Filter = value => (value ?? this).Count; } }"
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var conversion = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var op = model.GetOperation(conversion, token)!;
        Assert.That(AnonymousFunctionCreation.Captures((Microsoft.CodeAnalysis.Operations.IConversionOperation)op.Parent!, subject.Compilation, token), Is.Null);
    }

    [TestCase("System.Func<Amount, int>", "value => (int)value")]
    [TestCase("System.Func<Amount, Amount, bool>", "(left, right) => left == right")]
    [TestCase("System.Func<Amount, Amount, int>", "(left, right) => (left + right).Cents")]
    [TestCase("System.Func<Amount, int>", "value => (-value).Cents")]
    public async Task QuotedSourceOperatorsAndConversionsLowerWithDeferredEvaluation(string delegateType, string body)
    {
        ArgumentNullException.ThrowIfNull(delegateType);
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create(
            $"System.Linq.Expressions.Expression<{delegateType}> Target() => {body};",
            "public sealed class Amount { public int Cents; " +
            "public static explicit operator int(Amount value) => value.Cents; " +
            "public static bool operator ==(Amount left, Amount right) => left.Cents == right.Cents; " +
            "public static bool operator !=(Amount left, Amount right) => left.Cents != right.Cents; " +
            "public static Amount operator +(Amount left, Amount right) => new Amount { Cents = left.Cents + right.Cents }; " +
            "public static Amount operator -(Amount value) => new Amount { Cents = -value.Cents }; " +
            "public override bool Equals(object? obj) => obj is Amount other && Cents == other.Cents; " +
            "public override int GetHashCode() => Cents; }"
        );
        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(owner.IsExact, Is.True, owner.Classification.Abstention.ToString());
        var ownerFaults = owner.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrThrowInstruction>();
        Assert.That(ownerFaults.Any(static fault => fault.ExceptionKind == IrExceptionKind.NullReference), Is.False);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        var projection = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(projection.IsExact, Is.True, projection.Classification.Abstention.ToString());
    }

    [TestCase("System.Func<BadAmount, int>", "value => (int)value")]
    [TestCase("System.Func<BadAmount, BadAmount, int>", "(left, right) => (left + right).Cents")]
    [TestCase("System.Func<BadAmount, int>", "value => (-value).Cents")]
    [TestCase("System.Func<BadAmount, int>", "value => (~value).Cents")]
    [TestCase("System.Func<BadAmount, int>", "value => value.SyncedMethod()")]
    public async Task QuotedUnsafeSourceOperatorsAndSynchronizedMethodsStayRejected(string delegateType, string body)
    {
        ArgumentNullException.ThrowIfNull(delegateType);
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create(
            $"System.Linq.Expressions.Expression<{delegateType}> Target() => {body};",
            "public sealed class BadAmount { public int Cents; static int s_calls; " +
            "public static explicit operator int(BadAmount value) => ++s_calls; " +
            "public static BadAmount operator +(BadAmount left, BadAmount right) => left + right; " +
            "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] " +
            "public static BadAmount operator -(BadAmount value) => value; " +
            "public static BadAmount operator ~(BadAmount value) { s_calls++; return value; } " +
            "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] " +
            "public int SyncedMethod() => Cents; }"
        );
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        Assert.That(SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context), Is.Null);
    }

    [TestCase("System.Func<int?, int?, bool>", "(a, b) => a < b", "")]
    [TestCase("System.Func<int?, int?>", "a => -a", "")]
    [TestCase("System.Func<int?, int?>", "a => a + 1", "")]
    [TestCase("System.Action<int>", "a => Foo(a)", "static void Foo(int v) {}")]
    public async Task QuotedLiftedOperatorsAndVoidSourceCallsLowerWithDeferredEvaluation(string delegateType, string body, string helper)
    {
        ArgumentNullException.ThrowIfNull(delegateType);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(helper);
        using var subject = TypedProgramSubject.Create(
            $"System.Linq.Expressions.Expression<{delegateType}> Target() => {body}; {helper}");
        var owner = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(owner.IsExact, Is.True, owner.Classification.Abstention.ToString());

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { Compilation = subject.Compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        var projection = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(projection.IsExact, Is.True, projection.Classification.Abstention.ToString());
    }
}
