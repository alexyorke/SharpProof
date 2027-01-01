using System.Numerics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class LocalFunctionSessionApiCoverageTests
{
    [Test]
    public async Task ALocalFunctionCanReadItsOwnArgumentsAndStableEnclosingReferences()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int value) { string name = \"a\"; int Read(int step) => name.Length + value * 10 + step; return Read(2); }"
        );
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var token = TestContext.CurrentContext.CancellationToken;
        var function = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LocalFunctionStatementSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(function, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method);

        Assert.That(SourceBodyGraphs.CreateGraph(function, method, model, token), Is.Null);
        var graph = SourceBodyGraphs.CreateGraph(function, method, model, token, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);
        Assert.That(context.EntryVariables.Distinct().Count(), Is.EqualTo(3));
        var lowering = RoslynProgramLowering.LowerCandidate(graph!, context);
        Assert.That(lowering.IsExact, Is.True);
        Assert.That(subject.Invoke([3]), Is.EqualTo(33));
    }

    [TestCase("", true)]
    [TestCase("offset++;", false)]
    [TestCase("void Bump() { offset++; }", false)]
    [TestCase("System.Action bump = () => offset++;", false)]
    [TestCase("int other = 0; (offset, other) = (other, offset);", false)]
    [TestCase("ref int alias = ref offset; alias = 0;", false)]
    public async Task LoopInitializerCaptureRequiresAStableCell(string extra, bool stable)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int n) { for (int offset = n; ; ) { int Read(int step) => offset + step; " + extra + " return Read(2); } }"
        );
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var token = TestContext.CurrentContext.CancellationToken;
        var function = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LocalFunctionStatementSyntax>()
            .Single(local => local.Identifier.ValueText == "Read");
        var method = SourceBodyGraphs.BodySymbol(function, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method);
        var graph = SourceBodyGraphs.CreateGraph(function, method, model, token, standaloneContext: context);

        Assert.That(graph != null, Is.EqualTo(stable));
        if (graph != null)
        {
            Assert.That(context.EntryVariables.Distinct().Count(), Is.EqualTo(2));
            Assert.That(RoslynProgramLowering.LowerCandidate(graph, context).IsExact, Is.True);
        }
    }

    [TestCase("step => step * 100 + value * 10 + y")]
    [TestCase("delegate(int step) { return step * 100 + value * 10 + y; }")]
    public async Task StandaloneDelegateDistinguishesArgumentAndEnclosingInputs(string expression)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int value) { int y = 4; System.Func<int, int> f = " + expression + "; return f(2); }"
        );
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var token = TestContext.CurrentContext.CancellationToken;
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<AnonymousFunctionExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, standaloneContext: context);

        Assert.That(graph, Is.Not.Null);
        var lowering = RoslynProgramLowering.LowerCandidate(graph!, context);
        Assert.That(lowering.IsExact, Is.True);
        Assert.That(context.EntryVariables.Distinct().Count(), Is.EqualTo(3));
        var inputs = ImmutableDictionaryCapture.Create(
            context.Inputs,
            binding => binding.Entry,
            binding => subject.Value(binding.Entry, binding == context.Inputs[0] ? 2 : binding == context.Inputs[1] ? 3 : 4)
        );
        var replay = new IrProgramInterpreter(subject.Factory).Execute(lowering.Program, inputs);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(234)));
        Assert.That(subject.Invoke([3]), Is.EqualTo(234));
    }

    [TestCase("int value", "value")]
    [TestCase("string value", "value.Length")]
    [TestCase("int[] value", "value.Length")]
    public async Task ACallbackMayReplaceAnEnclosingCellBetweenReads(string declaration, string read)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(" + declaration + ") { System.Func<System.Action, int> f = hook => { int before = " +
            read + "; hook(); return before - " + read + "; }; return 0; }"
        );
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var token = TestContext.CurrentContext.CancellationToken;
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsAnonymousFunction = true, Compilation = subject.Compilation };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, standaloneContext: context);
        Assert.That(graph, Is.Not.Null);

        var lowering = RoslynProgramLowering.LowerCandidate(graph!, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var callback = instructions.OfType<IrCallInstruction>().Single();
        var capture = context.Inputs[1];
        var updates = instructions.OfType<IrAssignInstruction>().Where(item => item.Operation == callback.Operation).ToArray();
        Assert.That(updates.Any(item => item.Target == capture.Current && item.Value is IrVariableTerm variable &&
            instructions.OfType<IrHavocInstruction>().Any(havoc => havoc.Variables.Contains(variable.Variable))), Is.True);
        Assert.That(updates.Any(item => item.Target == capture.Entry || item.Target == capture.PreState), Is.False);
    }

    [Test]
    public async Task StandaloneAuditKeepsDistinctInputsForTheArgumentAndBothCapturedCells()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int value) { int y = 4; int F(int step) { y += step; value++; return y * 10 + value; } return F(2); }"
        );
        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var local = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<LocalFunctionStatementSyntax>()
            .Single();
        var method = (IMethodSymbol)model.GetDeclaredSymbol(local)!;
        var owner = subject.Context.Target;
        var captures = SourceBodyGraphs.SharedOwnerStorage(local, method, owner, model, default).Captures;
        var context = new TotalLoweringContext(subject.Factory, method);
        context.ModelCaptureInputs(owner, captures);
        var graph = SourceBodyGraphs.CreateGraph(local, method, model, default, shareOwnerStorage: true)!;
        var lowering = RoslynProgramLowering.LowerCandidate(graph, context);

        Assert.That(lowering.IsExact, Is.True);
        Assert.That(context.Inputs, Has.Length.EqualTo(3));
        Assert.That(context.EntryVariables.Distinct().Count(), Is.EqualTo(3));
        Assert.That(context.Inputs.Select(binding => binding.Current).Distinct().Count(), Is.EqualTo(3));

        var inputs = ImmutableDictionaryCapture.Create(
            context.Inputs,
            binding => binding.Entry,
            binding =>
                subject.Value(
                    binding.Entry,
                    binding == context.Inputs[0] ? 2
                        : binding == context.Inputs[1] ? 3
                        : 4
                )
        );
        var replay = new IrProgramInterpreter(subject.Factory).Execute(lowering.Program, inputs);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(64)));
        Assert.That(subject.Invoke([3]), Is.EqualTo(64));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    public async Task GenuineLocalFunctionGraphPreparationKeepsCaptureAdmission(bool isStatic, bool captures)
    {
        var modifier = isStatic ? "static " : "";
        var expression = captures ? "value + item" : "item + 1";
        using var subject = TypedProgramSubject.Create(
            "int Target(int value) { " + modifier + "int Helper(int item) => " + expression + "; return Helper(1); }"
        );

        Assert.That(subject.Invoke([8]), Is.EqualTo(captures ? 9 : 2));

        var tree = subject.Compilation.SyntaxTrees.Single();

        Assert.That(subject.Compilation.References.OfType<CompilationReference>(), Is.Empty);

        var model = subject.Compilation.GetSemanticModel(tree);
        var local = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<LocalFunctionStatementSyntax>()
            .Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single();
        var invocation = (IInvocationOperation)model.GetOperation(syntax)!;

        Assert.That(invocation.TargetMethod.MethodKind, Is.EqualTo(MethodKind.LocalFunction));
        Assert.That(invocation.TargetMethod.IsStatic, Is.EqualTo(isStatic));
        Assert.That(invocation.Instance, Is.Null);
        Assert.That(invocation.Arguments, Has.Length.EqualTo(1));
        Assert.That(invocation.Arguments[0].ArgumentKind, Is.EqualTo(ArgumentKind.Explicit));
        Assert.That(invocation.Arguments[0].Value.ConstantValue.Value, Is.EqualTo(1));
        Assert.That(SymbolEqualityComparer.Default.Equals(model.GetDeclaredSymbol(local), invocation.TargetMethod), Is.True);
        Assert.That(SourceBodyGraphs.CreateGraph(local, invocation.TargetMethod, model, default) == null, Is.EqualTo(captures));
        Assert.That(
            !SourceBodyGraphs.SharedOwnerStorage(local, invocation.TargetMethod, subject.Context.Target, model, default).Captures.IsDefault,
            Is.EqualTo(captures)
        );

        var localGraph = SourceBodyGraphs.CreateGraph(local, invocation.TargetMethod, model, default, shareOwnerStorage: captures);
        var preparations = 0;
        bool PrepareCallee(TotalLoweringContext candidate)
        {
            ArgumentNullException.ThrowIfNull(candidate);
            preparations++;
            Assert.That(localGraph, Is.Not.Null);
            Assert.That(candidate.CaptureOwner, captures ? Is.SameAs(subject.Context) : Is.Null);
            Assert.That(candidate.Factory, Is.SameAs(subject.Factory));
            Assert.That(SymbolEqualityComparer.Default.Equals(candidate.Target, invocation.TargetMethod), Is.True);
            Assert.That(SymbolEqualityComparer.Default.Equals(candidate.Target.ContainingAssembly, subject.Compilation.Assembly), Is.True);
            Assert.That(candidate.Compilation, Is.Null);
            Assert.That(localGraph!.OriginalOperation.SemanticModel!.Compilation, Is.SameAs(subject.Compilation));
            var prepared = RoslynProgramLowering.LowerCandidate(localGraph, candidate);
            Assert.That(candidate.Compilation, Is.SameAs(subject.Compilation));
            Assert.That(prepared.IsExact, Is.True);
            Assert.That(prepared.ConstructionLimitExceeded, Is.False);
            return prepared.IsExact;
        }
        var session = new TotalSourceCallSession(subject.Compilation, PrepareCallee, null, default);

        Assert.That(
            session.TryPrepare(
                subject.Context,
                invocation.TargetMethod,
                invocation.Instance,
                invocation.Arguments,
                out var frame,
                out var graph
            ),
            Is.True
        );
        Assert.That(preparations, Is.EqualTo(1));
        Assert.That(frame, Is.Not.Null);
        Assert.That(graph, Is.Not.Null);
        Assert.That(session.ConstructionLimitExceeded, Is.False);
        Assert.That(session.IsActive(invocation.TargetMethod), Is.False);
        {
            Assert.That(SymbolEqualityComparer.Default.Equals(frame!.Target, invocation.TargetMethod), Is.True);
            Assert.That(graph!.OriginalOperation.SemanticModel!.Compilation, Is.SameAs(subject.Compilation));
            var lowering = new RoslynTotalProgramLowerer(subject.Context, default, session).Lower(subject.Graph);
            Assert.That(lowering.IsExact, Is.True);
            Assert.That(lowering.ConstructionLimitExceeded, Is.False);
            var replay = subject.Execute(lowering, [8]);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(captures ? 9 : 2)));
        }
    }
}
