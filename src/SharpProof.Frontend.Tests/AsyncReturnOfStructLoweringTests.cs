using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A generic fieldless struct task-like return (async Completion<T>) has the
// same builder-mediated completion as the admitted class Work<T> and the
// arity-0 fieldless struct Completion: the builder's SetResult publishes the
// value and the completion havoc covers it, so the token needs no instance
// data. Stateful tokens and builders that do not start the state machine
// directly remain refused.
[TestFixture]
public sealed class AsyncReturnOfStructLoweringTests
{
    private const string Source = """
        [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(Builder<>))]
        public struct Completion<T> : System.Runtime.CompilerServices.ICriticalNotifyCompletion
        {
            public bool IsCompleted => true;
            public void OnCompleted(System.Action continuation) { }
            public void UnsafeOnCompleted(System.Action continuation) { }
        }

        public struct Point
        {
            public int X;
            public int Y;
        }

        public enum Colour { Red = 1, Green = 2 }

        public struct Builder<T>
        {
            public static Builder<T> Create() => default;
            public Completion<T> Task => default;
            public void Start<S>(ref S machine) where S : System.Runtime.CompilerServices.IAsyncStateMachine => machine.MoveNext();
            public void SetStateMachine(System.Runtime.CompilerServices.IAsyncStateMachine machine) { }
            public void SetException(System.Exception error) { }
            public void SetResult(T value) { }
            public void AwaitOnCompleted<TAwaiter, TMachine>(ref TAwaiter awaiter, ref TMachine machine)
                where TAwaiter : System.Runtime.CompilerServices.INotifyCompletion where TMachine : System.Runtime.CompilerServices.IAsyncStateMachine
                => awaiter.OnCompleted(machine.MoveNext);
            public void AwaitUnsafeOnCompleted<TAwaiter, TMachine>(ref TAwaiter awaiter, ref TMachine machine)
                where TAwaiter : System.Runtime.CompilerServices.ICriticalNotifyCompletion where TMachine : System.Runtime.CompilerServices.IAsyncStateMachine
                => awaiter.UnsafeOnCompleted(machine.MoveNext);
        }
        """;

    [TestCase("async Completion<int> Target(int x) => x + 1;")]
    [TestCase("async Completion<string> Target(string text) { await System.Threading.Tasks.Task.Yield(); return text; }")]
    [TestCase("async Completion<Point> Target(Point p) => p;")]
    [TestCase("async Completion<int> Target(int x) { if (x < 0) throw new System.Exception(); return x; }")]
    [TestCase("async Completion<long> Target(long x) { await System.Threading.Tasks.Task.CompletedTask; return x; }")]
    [TestCase("async Completion<Colour> Target(Colour c) => c == Colour.Red ? Colour.Green : Colour.Red;")]
    [TestCase("async Completion<int> Target(int x) { try { return x; } catch { return -1; } }")]
    public void AGenericStructTaskLikeReturnLowersExactlyAtTheRoot(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Source, admitsAsync: true, admitsUnknownCalls: true);
        var method = subject.Context.Target;
        Assert.That(method.ReturnType.TypeKind, Is.EqualTo(TypeKind.Struct));
        Assert.That(TotalLoweringContext.IsAdmittedAsync(method, allowRootBuilders: true), Is.True);
        Assert.That(subject.Context.HasScalarSignature, Is.True);
        Assert.That(subject.Context.Result.HasValue, Is.True);
        Assert.That(
            TotalLoweringContext.ReturnedType(method),
            Is.EqualTo(((INamedTypeSymbol)method.ReturnType).TypeArguments[0]));

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static abstention => abstention.Reason)));
        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)).ToArray();
        Assert.That(
            calls,
            Is.SupersetOf(new[] { "opaque-call:async-builder-start", "opaque-call:async-builder-result", "opaque-call:async-builder-fault" }));
    }

    [TestCase("public T Result; public bool IsCompleted", "public bool IsCompleted")]
    [TestCase("public T Result { get; set; } public bool IsCompleted", "public bool IsCompleted")]
    [TestCase("{ }", "=> machine.MoveNext();")]
    public void StatefulTokensAndIndirectBuildersRemainRefused(string replacement, string original)
    {
        ArgumentNullException.ThrowIfNull(replacement);
        ArgumentNullException.ThrowIfNull(original);

        using var subject = TypedProgramSubject.Create(
            "async Completion<int> Target(int x) => x + 1;",
            Source.Replace(original, replacement, StringComparison.Ordinal),
            admitsAsync: true,
            admitsUnknownCalls: true);

        Assert.That(TotalLoweringContext.IsAdmittedAsync(subject.Context.Target, allowRootBuilders: true), Is.False);
        Assert.That(subject.Context.HasScalarSignature, Is.False);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }
}
