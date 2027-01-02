using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class AsyncTaskLikeClassLoweringTests
{
    [TestCase("async Work Target() { await System.Threading.Tasks.Task.Yield(); }", false)]
    [TestCase("async Work<int> Target(int x) => x + 1;", true)]
    [TestCase("async Work<string> Target(string text) { await System.Threading.Tasks.Task.Yield(); return text; }", true)]
    [TestCase("async Work<int> Target(int x) { if (x < 0) throw new System.Exception(); return x; }", true)]
    [TestCase("async Work<int> Target(int x) { try { return x; } finally { System.Console.WriteLine(x); } }", true)]
    public void CustomBuildersAreAdmittedOnlyAtTheRoot(string member, bool hasResult)
    {
        using var subject = TypedProgramSubject.Create(member, TaskLikeClassFixture.Source, admitsAsync: true, admitsUnknownCalls: true);
        var method = subject.Context.Target;
        Assert.That(TotalLoweringContext.IsAdmittedAsync(method, allowRootBuilders: true), Is.True);
        Assert.That(TotalLoweringContext.IsAdmittedAsync(method), Is.False);
        Assert.That(TotalLoweringContext.IsTaskType(method.ReturnType), Is.False);
        Assert.That(subject.Context.Result.HasValue, Is.EqualTo(hasResult));
        if (hasResult)
        {
            Assert.That(TotalLoweringContext.ReturnedType(method), Is.EqualTo(((INamedTypeSymbol)method.ReturnType).TypeArguments[0]));
        }

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static site => site.Reason)));
        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Where(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)
                .StartsWith("opaque-call:async-builder-", StringComparison.Ordinal)).ToArray();
        Assert.That(calls.Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)),
            Is.SupersetOf(new[] { "opaque-call:async-builder-start", "opaque-call:async-builder-result", "opaque-call:async-builder-fault" }));
        Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
        Assert.That(lowering.Program.Blocks.Count(static block => block.Terminator is IrThrowInstruction { ExceptionKind: IrExceptionKind.Unknown }),
            Is.GreaterThanOrEqualTo(3));
        if (subject.Context.Result is { } result)
        {
            var completions = lowering.Program.Blocks.Where(static block => block.Terminator is IrReturnInstruction { Value: not null });
            Assert.That(completions.Any(block =>
                block.Instructions.OfType<IrAssignInstruction>().Any(assignment => assignment.Target == result &&
                    assignment.Value is IrVariableTerm published &&
                    block.Instructions.OfType<IrHavocInstruction>().Any(havoc => havoc.Variables.Contains(published.Variable)))), Is.True);
        }
    }

    [TestCase("public void Start(int id) => throw new System.InvalidOperationException();")]
    [TestCase("public void SetResult(T value, int id) => throw new System.InvalidOperationException();")]
    [TestCase(
        "public void Start(int id) => throw new System.InvalidOperationException(); "
            + "public void SetResult(T value, int id) => throw new System.InvalidOperationException();"
    )]
    public void BuilderOverloadsOutsideTheCallShapeKeepTheCompilerBindingAndEffects(string overloads)
    {
        ArgumentNullException.ThrowIfNull(overloads);
        var source = TaskLikeClassFixture.Source.Replace(
            "public void SetResult(T value) { }",
            "public static T Published; public void SetResult(T value) { Published = value; } " + overloads,
            StringComparison.Ordinal
        );
        using var subject = TypedProgramSubject.Create("async Work<int> Target(int x) => x + 1;", source, admitsAsync: true);
        var token = subject.Invoke([6])!;
        var builder = token.GetType().Assembly.GetType("Builder`1")!.MakeGenericType(typeof(int));
        Assert.That(builder.GetField("Published")!.GetValue(null), Is.EqualTo(7));

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Where(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All)
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name));
        Assert.That(calls, Is.SupersetOf(new[] { "opaque-call:async-builder-start", "opaque-call:async-builder-result", "opaque-call:async-builder-fault" }));
    }

    [TestCase("")]
    [TestCase("machine = default;")]
    [TestCase("machine.MoveNext(); machine.MoveNext();")]
    public void BuildersWithArbitraryStartupStayUnsupported(string start)
    {
        using var subject = TypedProgramSubject.Create(
            "async Work Target() { }", TaskLikeClassFixture.Source.Replace("machine.MoveNext(); }", start + " }", StringComparison.Ordinal),
            admitsAsync: true);
        Assert.That(subject.Context.HasScalarSignature, Is.False);
        Assert.That(subject.Lower().IsExact, Is.False);
    }

    [Test]
    public void AnUnrelatedOverloadCannotHideAStartThatSkipsTheBody()
    {
        var source = TaskLikeClassFixture.Source.Replace(
            "machine.MoveNext(); }",
            "} public void Start(int id) { }",
            StringComparison.Ordinal
        );
        using var subject = TypedProgramSubject.Create("async Work Target() { }", source, admitsAsync: true);
        Assert.That(subject.Context.HasScalarSignature, Is.False);
        Assert.That(subject.Lower().IsExact, Is.False);
    }

    [Test]
    public void ABuilderWithVirtualStartCanSkipTheStateMachine()
    {
        var source = TaskLikeClassFixture.Source
            .Replace("public struct Builder\n", "public class Builder\n", StringComparison.Ordinal)
            .Replace("public void Start<T>", "public virtual void Start<T>", StringComparison.Ordinal);
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source);
        var builder = subject.Compilation.GetTypeByMetadataName("Builder")!;
        Assert.That(TotalLoweringContext.HasDirectTaskLikeStart(builder), Is.False);
    }

    [Test]
    public void ACustomAwaitUsesTheAwaiterResultInsteadOfTheBuilderInput()
    {
        var source = TaskLikeClassFixture.Source
            .Replace("TaskAwaiter<T>", "TaskAwaiter<string>", StringComparison.Ordinal)
            .Replace("default(T)!", "string.Empty", StringComparison.Ordinal)
            + "public static class Helper { public static async Work<int> Read() => 1; }";
        using var subject = TypedProgramSubject.Create(
            "async Work<string> Target() => await Helper.Read();", source, admitsAsync: true, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static site => site.Reason)));
        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)).ToArray();
        Assert.That(calls.Any(name => name.Contains("Helper.Read", StringComparison.Ordinal)), Is.True);
        Assert.That(calls, Does.Contain("opaque-call:await"));
    }

    [Test]
    public void TheMethodBuilderOverridesTheTypeBuilder()
    {
        var source = TaskLikeClassFixture.Source.Replace("typeof(Builder<>)", "typeof(OtherBuilder<>)", StringComparison.Ordinal)
            + "public struct OtherBuilder<T> { }";
        using var subject = TypedProgramSubject.Create(
            "int First() => 0; [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Builder<>))] public static async Work<int> Target() => 1;",
            source, admitsAsync: true);
        Assert.That(TotalLoweringContext.TryGetTaskLikeBuilder(subject.Context.Target, out var builder), Is.True);
        Assert.That(builder!.Name, Is.EqualTo("Builder"));
        Assert.That(builder.TypeArguments[0].SpecialType, Is.EqualTo(SpecialType.System_Int32));
        Assert.That(subject.Lower().IsExact, Is.True);
    }

    [Test]
    public void BuilderWithUnrelatedRefStartOverloadStillLowers()
    {
        var source = TaskLikeClassFixture.Source.Replace(
            "public void Start<S>(ref S machine) where S : System.Runtime.CompilerServices.IAsyncStateMachine => machine.MoveNext();",
            "public void Start<S>(ref S machine) where S : System.Runtime.CompilerServices.IAsyncStateMachine => machine.MoveNext();\n        public void Start(ref int slot) { slot = 0; }",
            StringComparison.Ordinal);
        using var subject = TypedProgramSubject.Create("async Work<int> Target(int x) => x + 1;", source, admitsAsync: true, admitsUnknownCalls: true);

        Assert.That(TotalLoweringContext.IsAdmittedAsync(subject.Context.Target, allowRootBuilders: true), Is.True);
        Assert.That(subject.Context.HasScalarSignature, Is.True);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.True);
    }

    [TestCase("public sealed class Builder<T>", true)]
    [TestCase("public class Builder<T>", false)]
    public void SealedOverrideStartIsDirectAndUnsealedOverrideIsNot(string declaration, bool direct)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        var source = """
            public abstract class BaseBuilder<T>
            {
                public abstract void Start<S>(ref S machine) where S : System.Runtime.CompilerServices.IAsyncStateMachine;
            }
            DECLARATION : BaseBuilder<T>
            {
                public override void Start<S>(ref S machine) => machine.MoveNext();
            }
            """.Replace("DECLARATION", declaration, StringComparison.Ordinal);
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source);
        var builder = subject.Compilation.GetTypeByMetadataName("Builder`1")!;

        Assert.That(TotalLoweringContext.HasDirectTaskLikeStart(builder), Is.EqualTo(direct));
    }
}
