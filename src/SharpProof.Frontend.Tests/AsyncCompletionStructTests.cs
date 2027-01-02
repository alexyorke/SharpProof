using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class AsyncCompletionStructTests
{
    [TestCase("Signal", "void GetResult() { }")]
    [TestCase("Signal<T>", "T GetResult() => default;")]
    public async Task ACompletionTokenCanAwaitItsOwnReceiver(string owner, string result)
    {
        var source = TaskLikeCompletionStructFixture.Receiver(owner, result);
        using var subject = TypedProgramSubject.Create("int Target() => 0;", "namespace Fixtures { " + source + " }");
        var method = subject.Compilation.GetTypeByMetadataName(owner == "Signal" ? "Fixtures.Signal" : "Fixtures.Signal`1")!
            .GetMembers("Run").OfType<IMethodSymbol>().Single();
        Assert.That(TotalLoweringContext.IsAdmittedAsync(method, allowRootBuilders: true), Is.True);
        Assert.That(TotalLoweringContext.IsAdmittedAsync(method), Is.False);
        Assert.That(TotalLoweringContext.ReturnedType(method), Is.Null);
        var token = TestContext.CurrentContext.CancellationToken;
        var declaration = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var model = subject.Compilation.GetSemanticModel(declaration.SyntaxTree);
        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsAsync = true, AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var graph = SourceBodyGraphs.CreateGraph(declaration, method, model, token)!;
        var lowering = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Where(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)
                .StartsWith("opaque-call:async-builder-", StringComparison.Ordinal))
            .ToArray();
        Assert.That(calls.Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)),
            Is.SupersetOf(new[] { "opaque-call:async-builder-start", "opaque-call:async-builder-result", "opaque-call:async-builder-fault" }));
        Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
        Assert.That(lowering.Program.Blocks.Any(static block => block.Terminator is IrExceptionalExitInstruction), Is.True);
        Assert.That(lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)), Does.Contain("opaque-call:await"));
    }

    [TestCase("void Target() { Fixtures.Producer.Start().Coroutine(); }", false)]
    [TestCase("async System.Threading.Tasks.Task Target() { await Fixtures.Producer.Start(); }", true)]
    public void ACompletionTokenCallRetainsItsOpaqueEffects(string member, bool awaited)
    {
        var source = TaskLikeCompletionStructFixture.Source + "public static class Producer { public static async Completion Start() { } }";
        if (awaited)
        {
            source = source.Replace("public void Coroutine() { }",
                "public TaskAwaiter GetAwaiter() => System.Threading.Tasks.Task.CompletedTask.GetAwaiter();", StringComparison.Ordinal);
        }
        using var subject = TypedProgramSubject.Create(
            member, "namespace Fixtures { " + source + " }", admitsAsync: true, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)).ToArray();
        Assert.That(calls.Count(static name => name.Contains("Producer.Start", StringComparison.Ordinal)), Is.EqualTo(1));
        Assert.That(calls.Contains("opaque-call:await"), Is.EqualTo(awaited));
    }

    [TestCase("public bool IsCompleted", "public int Id; public bool IsCompleted")]
    [TestCase("public bool IsCompleted => true;", "public bool IsCompleted { get; set; }")]
    public void StatefulCompletionStructTokensLowerExactlyWithOpaqueBuilderEffects(string original, string replacement)
    {
        using var subject = TypedProgramSubject.Create(
            "async Fixtures.Completion Target() { }",
            "namespace Fixtures { " + TaskLikeCompletionStructFixture.Source.Replace(original, replacement, StringComparison.Ordinal) + " }",
            admitsAsync: true,
            admitsUnknownCalls: true
        );

        Assert.That(TotalLoweringContext.IsAdmittedAsync(subject.Context.Target, allowRootBuilders: true), Is.True);
        Assert.That(TotalLoweringContext.IsAdmittedAsync(subject.Context.Target), Is.False);
        Assert.That(subject.Context.HasScalarSignature, Is.True);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Where(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)
                .StartsWith("opaque-call:async-builder-", StringComparison.Ordinal)).ToArray();
        Assert.That(calls.Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)),
            Is.SupersetOf(new[] { "opaque-call:async-builder-start", "opaque-call:async-builder-result", "opaque-call:async-builder-fault" }));
        Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
    }

    [TestCase("=> machine.MoveNext();", "{ }")]
    public void BuildersThatSkipTheBodyRemainUnsupported(string original, string replacement)
    {
        using var subject = TypedProgramSubject.Create(
            "async Fixtures.Completion Target() { }",
            "namespace Fixtures { " + TaskLikeCompletionStructFixture.Source.Replace(original, replacement, StringComparison.Ordinal) + " }",
            admitsAsync: true
        );

        Assert.That(subject.Context.HasScalarSignature, Is.False);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }
}
