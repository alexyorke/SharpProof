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
public sealed class StackStateDomainBoundaryTests
{
    [TestCase("int")]
    [TestCase("object")]
    [TestCase("decimal")]
    [TestCase("System.Guid")]
    [TestCase("int[][]")]
    public async Task StackStorageAdmitsScalarReferenceAndOpaqueDomains(string element)
    {
        ArgumentNullException.ThrowIfNull(element);

        var (model, syntax, _) = await PrepareAsync(
            "System.Collections.Generic.Stack<" + element + "> data",
            "data.Push(default(" + element + ")); data.Pop(); return data.Count;"
        );
        foreach (var invocation in syntax.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            Assert.That(
                CSharpOperationSemantics.IsStackStateMember(((IInvocationOperation)model.GetOperation(invocation)!).TargetMethod),
                Is.True
            );
        }
    }

    [Test]
    public async Task LinearMembersAdmitPeekAndClearBySignatureOnly()
    {
        var (model, syntax, _) = await PrepareAsync(
            "System.Collections.Generic.Stack<int> stack, System.Collections.Generic.Queue<int> queue",
            "stack.Peek(); queue.Peek(); stack.Clear(); queue.Clear(); stack.TrimExcess(); queue.TrimExcess();"
                + " return (stack.Contains(1) ? 1 : 0) + (queue.Contains(1) ? 1 : 0) + stack.ToArray().Length + queue.ToArray().Length;"
        );
        var methods = syntax.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(invocation => ((IInvocationOperation)model.GetOperation(invocation)!).TargetMethod)
            .ToArray();
        Assert.That(CSharpOperationSemantics.IsStackStateMember(methods[0]), Is.True);
        Assert.That(CSharpOperationSemantics.IsQueueStateMember(methods[1]), Is.True);
        Assert.That(CSharpOperationSemantics.IsStackStateMember(methods[2]), Is.True);
        Assert.That(CSharpOperationSemantics.IsQueueStateMember(methods[3]), Is.True);
        Assert.That(CSharpOperationSemantics.IsStackStateMember(methods[4]), Is.False);
        Assert.That(CSharpOperationSemantics.IsQueueStateMember(methods[5]), Is.False);
        Assert.That(CSharpOperationSemantics.IsStackStateMember(methods[6]), Is.False);
        Assert.That(CSharpOperationSemantics.IsQueueStateMember(methods[7]), Is.False);
        Assert.That(CSharpOperationSemantics.IsStackStateMember(methods[8]), Is.False);
        Assert.That(CSharpOperationSemantics.IsQueueStateMember(methods[9]), Is.False);
    }

    [Test]
    public async Task LinearCollectionStorageRejectsOverDeepJaggedArrays()
    {
        var element = "int" + string.Concat(Enumerable.Repeat("[]", IrTypeInfo.MaximumDepth + 1));
        var (model, syntax, _) = await PrepareAsync(
            "System.Collections.Generic.Stack<" + element + "> stack, System.Collections.Generic.Queue<" + element + "> queue",
            "stack.Push(default(" + element + ")); queue.Enqueue(default(" + element + ")); return stack.Count + queue.Count;"
        );
        var methods = syntax.DescendantNodes().OfType<InvocationExpressionSyntax>()
            .Select(invocation => ((IInvocationOperation)model.GetOperation(invocation)!).TargetMethod)
            .ToArray();
        Assert.That(CSharpOperationSemantics.IsStackStateMember(methods[0]), Is.False);
        Assert.That(CSharpOperationSemantics.IsQueueStateMember(methods[1]), Is.False);
    }

    [TestCase("data.Count", 255)]
    [TestCase("Get().Count", 0)]
    [TestCase("Static", 0)]
    public async Task StackClausesDeclineUnsupportedReceiversAndDepth(string expression, int depth)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var (model, syntax, context) = await PrepareAsync("System.Collections.Generic.Stack<int> data", "return " + expression + ";");
        var operation = model.GetOperation(syntax.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!)!;
        var lowered = new RoslynTotalExpressionLowerer(context).LowerClause(operation, depth: depth);

        Assert.That(lowered.Classification.IsExact, Is.False);
    }

    [TestCase("data.Push(key + 0)", 254)]
    [TestCase("new System.Collections.Generic.Stack<int>(key + 0)", 254)]
    [TestCase("data.Pop()", 255)]
    [TestCase("data.Clear()", 255)]
    public async Task RejectedStackAccessDoesNotEmitLogicalStores(string expression, int depth)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var (model, syntax, context) = await PrepareAsync(
            "System.Collections.Generic.Stack<int> data, int key",
            expression + "; return 0;"
        );
        var operation = model.GetOperation(syntax.DescendantNodes().OfType<ExpressionStatementSyntax>().Single().Expression)!;
        var builder = new IrProgramBuilder(context.Factory);
        var entry = builder.CreateBlock();
        var exceptional = builder.CreateBlock();
        var site = context.Factory.CreateOperation();
        builder.ExceptionalExit(exceptional, site);
        var lowered = new RoslynTotalExpressionLowerer(context, builder, exceptional).LowerBodyValue(operation, entry, depth);
        builder.Return(lowered.Continuation, site, context.Factory.Integer(0));
        var program = builder.Build();

        Assert.That(
            program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>().Where(write => write.IsStore),
            Is.Empty
        );
    }

    private static async Task<(SemanticModel Model, MethodDeclarationSyntax Syntax, TotalLoweringContext Context)> PrepareAsync(
        string parameters,
        string body
    )
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static int Target("
                + parameters
                + ") { "
                + body
                + " } static System.Collections.Generic.Stack<int> Get() => null; static int Static => 0; }"
        );
        var compilation = CSharpCompilation.Create(
            "StackDomainBoundary",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .First();
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!);
        return (model, syntax, context);
    }
}
