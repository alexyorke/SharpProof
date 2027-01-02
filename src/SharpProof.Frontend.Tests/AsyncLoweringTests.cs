using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class AsyncLoweringTests
{
    private const string Helpers = """
        public static class Inner
        {
            public static async System.Threading.Tasks.Task<int> Next(int x) { return x + 1; }
            public static async System.Threading.Tasks.Task Wait(System.Threading.Tasks.Task t) { await t; }
        }
        public static class FakeCounter
        {
            public static int Increment(ref int x) => ++x;
        }
        public struct Counter
        {
            public int N;
            public async System.Threading.Tasks.Task Bump() { N++; }
            public async void Fire() { N++; }
            public async System.Threading.Tasks.Task<int> Step(int amount)
            {
                N += amount;
                return N;
            }
            public async System.Threading.Tasks.ValueTask<int> Read() => N;
            public async System.Threading.Tasks.ValueTask<int> StepAfterAwait()
            {
                await System.Threading.Tasks.ValueTask.CompletedTask;
                return ++N;
            }
        }
        public struct GenericCounter<T>
        {
            public T Item;
            public int N;
            public async System.Threading.Tasks.Task<int> Read() => N;
            public async System.Threading.Tasks.Task Bump() { N++; }
        }
        public static class Pooled
        {
            [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
            public static async System.Threading.Tasks.ValueTask Run() { }
            [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
            public static async System.Threading.Tasks.ValueTask<int> Read(int x) => await Inner.Next(x);
            [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.AsyncValueTaskMethodBuilder))]
            public static async System.Threading.Tasks.ValueTask Override() { }
            [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.AsyncTaskMethodBuilder))]
            public static async System.Threading.Tasks.Task OverrideTask() { }
            [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.AsyncTaskMethodBuilder<>))]
            public static async System.Threading.Tasks.Task<int> OverrideTaskResult() => 1;
            [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.AsyncValueTaskMethodBuilder<>))]
            public static async System.Threading.Tasks.ValueTask<int> OverrideValueTaskResult() => 2;
        }
        """;

    [TestCase("async System.Threading.Tasks.Task<int> Target(int x) { return x + 1; }")]
    [TestCase("async System.Threading.Tasks.Task Target(int x) { }")]
    [TestCase("async System.Threading.Tasks.ValueTask<int> Target(int x) => x * 2;")]
    [TestCase("async System.Threading.Tasks.ValueTask Target(int x) { if (x > 0) { return; } }")]
    [TestCase("async System.Threading.Tasks.Task<int> Target(int x) { return await Inner.Next(x); }")]
    [TestCase("async System.Threading.Tasks.Task<int> Target(int x) { return await Inner.Next(x).ConfigureAwait(false); }")]
    [TestCase("async System.Threading.Tasks.Task Target(System.Threading.Tasks.Task t) { await t; }")]
    [TestCase("async System.Threading.Tasks.Task Target(System.Threading.Tasks.Task t) { await Inner.Wait(t); }")]
    [TestCase(
        "async System.Threading.Tasks.Task<int> Target(System.Threading.Tasks.Task<int> t) { return await t.ConfigureAwait(false) + 1; }"
    )]
    [TestCase("async System.Threading.Tasks.Task Target(int x) { if (x == 0) { throw new System.InvalidOperationException(\"x\"); } }")]
    public void AdmittedAsyncRootsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Helpers, admitsAsync: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static abstention => abstention.Reason)));
        Assert.That(OpaqueMembers(subject, lowering), Does.Contain("async-task"));
        Assert.That(
            Reachable(lowering.Program)
                .Select(lowering.Program.GetBlock)
                .Where(static block => block.Terminator is IrExceptionalExitInstruction)
                .All(block =>
                    block
                        .Instructions.OfType<IrCallInstruction>()
                        .Any(call =>
                            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:async-fault"
                        )
                ),
            Is.True
        );
    }

    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(object value) => value;")]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(object value) { dynamic x = value; return x + 1; }")]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(dynamic value) => value;")]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(dynamic value) { await System.Threading.Tasks.Task.Yield(); return value; }")]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(dynamic value) => value + 1;")]
    [TestCase(
        "async System.Threading.Tasks.ValueTask<dynamic> Target(string text) { await System.Threading.Tasks.Task.Yield(); return text; }"
    )]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target() => null;")]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target() => 1;")]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(object value) { dynamic x = value; return (string)x; }")]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(dynamic value) => value.Read();")]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(object value) => ((dynamic)value).Read();")]
    [TestCase(
        "async System.Threading.Tasks.Task<dynamic> Target(string text) { var result = System.Text.Json.JsonSerializer.Deserialize<dynamic>(text, options: null); return result; }"
    )]
    [TestCase(
        "async System.Threading.Tasks.Task<dynamic> Target(string text) { await System.Threading.Tasks.Task.Yield(); var result = System.Text.Json.JsonSerializer.Deserialize<dynamic>(text, options: null); return result; }"
    )]
    public void AsyncDynamicResultsCarryObjectReferences(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsAsync: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static item => item.Reason)));

        var results = lowering
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrReturnInstruction>()
            .Select(static ret => ret.Value)
            .OfType<IrTerm>()
            .ToArray();

        Assert.That(results, Is.Not.Empty);
        Assert.That(results.All(value => value.Type == subject.Factory.ObjectType), Is.True);
        Assert.That(OpaqueMembers(subject, lowering), Does.Contain("async-task"));
        if (member.Contains("Deserialize", StringComparison.Ordinal))
        {
            Assert.That(
                OpaqueMembers(subject, lowering).Any(static name => name.Contains("Deserialize", StringComparison.Ordinal)),
                Is.True
            );
        }
    }

    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(System.Threading.Tasks.Task<dynamic> value) => await value;")]
    [TestCase(
        "async System.Threading.Tasks.Task<dynamic> Target(System.Threading.Tasks.ValueTask<dynamic> value) => await value.ConfigureAwait(false);"
    )]
    [TestCase(
        "async System.Threading.Tasks.Task<object> Target(IRuntime runtime, object element) { var files = await runtime.InvokeAsync<dynamic>(\"scanFiles\", element); return files; }"
    )]
    public void TypedAwaitWithADynamicResultRetainsObjectStorageAndEffects(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            "public interface IRuntime { System.Threading.Tasks.ValueTask<T> InvokeAsync<T>(string name, params object[] args); }",
            admitsAsync: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var awaitCall = lowering.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .Single(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:await");
        Assert.That(subject.Factory.GetMemberInfo(awaitCall.Member).ReturnType, Is.EqualTo(subject.Factory.ObjectType));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, awaitCall.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(OpaqueMembers(subject, lowering), Does.Contain("async-task").And.Contain("async-fault"));
    }

    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(object value) => await Read(value); static async System.Threading.Tasks.Task<dynamic> Read(object value) => value;")]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(string text) => await Read(text).ConfigureAwait(false); static async System.Threading.Tasks.ValueTask<dynamic> Read(string x) => x;")]
    [TestCase("async System.Threading.Tasks.Task<int> Target() => (await Read())?.Length ?? 0; static async System.Threading.Tasks.ValueTask<int[][]> Read() => null;")]
    [TestCase("async System.Threading.Tasks.Task<int> Target() { var rows = await Read(); return rows.Length; } static async System.Threading.Tasks.ValueTask<int[][]> Read() => null;")]
    public void SourceAwaitsUseTheCalleesResultSlot(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsAsync: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(OpaqueMembers(subject, lowering), Has.None.EqualTo("await"));
    }

    [TestCase("async System.Threading.Tasks.Task<int> Target(int[][] rows) { var copy = rows; await System.Threading.Tasks.Task.CompletedTask; return copy.Length; }")]
    [TestCase("async System.Threading.Tasks.Task<int> Target(double[][][] rows) { await System.Threading.Tasks.Task.CompletedTask; var plane = rows[0]; return plane.Length; }")]
    [TestCase("async System.Threading.Tasks.Task<int> Target(int[][] rows) { var values = Collect(rows); return values[0].Length; } static int[][] Collect(int[][] rows) => rows;")]
    [TestCase("async System.Threading.Tasks.Task Target(System.Collections.Generic.List<int[]> rows) { var values = rows.ToArray(); if (values.Length == 0) return; await System.Threading.Tasks.Task.CompletedTask; }")]
    [TestCase("async System.Threading.Tasks.Task<int> Target(int n) { var rows = new int[n][]; return rows.Length; }")]
    public void AsyncBodiesCanCarryTypedNestedVectorLocals(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsAsync: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("async System.Threading.Tasks.Task<byte[][]> Target(Cache cache) => await cache.Read();", true)]
    [TestCase(
        "async System.Threading.Tasks.Task<byte[][]> Target(System.Threading.Tasks.Task<byte[][]> task) => await task.ConfigureAwait(false);",
        true
    )]
    [TestCase("async System.Threading.Tasks.ValueTask<int[][]> Target() => null;", false)]
    [TestCase("async System.Threading.Tasks.Task<byte[][]> Target(byte[][] rows) => rows;", false)]
    [TestCase("async System.Threading.Tasks.Task<byte[][]> Target(System.Collections.Generic.List<byte[]> rows) => rows.ToArray();", false)]
    [TestCase(
        "async System.Threading.Tasks.Task<byte[][]> Target() => await Read(); static async System.Threading.Tasks.Task<byte[][]> Read() => null;",
        false
    )]
    [TestCase(
        "async System.Threading.Tasks.Task<byte[][]> Target(System.Threading.Tasks.Task<byte[][]> task) { var rows = await task; rows[0][0] = 1; return rows; }",
        true
    )]
    public void AsyncJaggedResultsCarryTheOuterReference(string member, bool awaitsUnknown)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            """
            public class Cache
            {
                public virtual async System.Threading.Tasks.Task<byte[][]> Read() => null;
            }
            """,
            admitsAsync: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static item => item.Reason)));

        var results = lowering
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrReturnInstruction>()
            .Select(static ret => ret.Value)
            .OfType<IrTerm>()
            .ToArray();

        Assert.That(results, Is.Not.Empty);
        Assert.That(results.All(value => value.Type == subject.Factory.ObjectType), Is.True);
        Assert.That(OpaqueMembers(subject, lowering).Contains("await"), Is.EqualTo(awaitsUnknown));
        if (member.Contains("ToArray", StringComparison.Ordinal))
        {
            Assert.That(OpaqueMembers(subject, lowering).Any(static name => name.Contains("ToArray", StringComparison.Ordinal)), Is.True);
        }
    }

    [TestCase("async System.Threading.Tasks.Task<byte[][][]> Target() => null;")]
    [TestCase("async System.Threading.Tasks.Task<int[,][]> Target() => null;")]
    [TestCase("async System.Threading.Tasks.Task<int[][,]> Target() => null;")]
    [TestCase("async System.Threading.Tasks.Task<dynamic[]> Target() => null;")]
    public void AsyncExtendedArrayResultsLowerToObjectStorage(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsAsync: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static item => item.Reason)));
    }

    [TestCase("async System.Threading.Tasks.Task<byte[]> Target(System.Collections.Generic.List<byte[]> rows) => rows.ToArray()[0];")]
    public void AsyncBodiesReadARowOfAJaggedCallResult(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsAsync: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static item => item.Reason)));
    }

    [TestCase("System.Threading.Tasks.Task<int> Target(int x) { return Inner.Next(x); }")]
    [TestCase("int Target(int x) { return Inner.Next(x).Result; }")]
    [TestCase(
        "async System.Threading.Tasks.Task Target(int x) { await System.Threading.Tasks.Task.CompletedTask; await System.Threading.Tasks.Task.FromResult(x); }"
    )]
    [TestCase(
        "async System.Threading.Tasks.Task<dynamic> Target(object value) => await System.Threading.Tasks.Task.FromResult<dynamic>(value);"
    )]
    [TestCase(
        "async System.Threading.Tasks.Task<dynamic> Target(object value) => await new System.Threading.Tasks.ValueTask<dynamic>(value);"
    )]
    [TestCase("async System.Threading.Tasks.Task<int> Target() => await default(System.Threading.Tasks.ValueTask<int>);")]
    [TestCase("async System.Threading.Tasks.Task<string> Target() => await new System.Threading.Tasks.ValueTask<string>().ConfigureAwait(false);")]
    [TestCase("async System.Threading.Tasks.Task<bool> Target() => await default(System.Threading.Tasks.ValueTask<bool>).ConfigureAwait(true);")]
    public void DetachedCallsAndCompletedTasksLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Helpers, admitsAsync: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static abstention => abstention.Reason)));
        Assert.That(OpaqueMembers(subject, lowering), Has.None.EqualTo("await"));
    }

    [Test]
    public void AnEscapingExceptionReachesTheFaultPublication()
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task Target(int x) { if (x == 0) { throw new System.InvalidOperationException(\"x\"); } }",
            Helpers,
            admitsAsync: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(OpaqueMembers(subject, lowering), Does.Contain("async-fault"));
    }

    [TestCase("System.Threading.Interlocked.Decrement(ref pending)", true)]
    [TestCase("System.Threading.Interlocked.Increment(ref pending)", true)]
    [TestCase("System.Threading.Interlocked.Add(ref pending, -1)", true)]
    [TestCase("System.Threading.Interlocked.Exchange(ref pending, 0)", true)]
    [TestCase("System.Threading.Interlocked.CompareExchange(ref pending, 0, 1)", true)]
    [TestCase("--pending", false)]
    public void ContinuationsCanCallLocalFunctionsWithAtomicCounters(string update, bool exact)
    {
        ArgumentNullException.ThrowIfNull(update);

        using var subject = TypedProgramSubject.Create(
            $$"""
            async System.Threading.Tasks.Task Target(System.Threading.Tasks.Task task, System.Action onEnd)
            {
                int pending = 1;
                void Finish()
                {
                    if ({{update}} == 0)
                        onEnd();
                }

                await System.Threading.Tasks.Task.CompletedTask;
                _ = task.ContinueWith(t => Finish());
                Finish();
            }
            """,
            admitsAsync: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.EqualTo(exact), lowering.Classification.Abstention.ToString());
        if (exact)
        {
            Assert.That(OpaqueMembers(subject, lowering), Does.Contain("closure-frame"));
            Assert.That(
                lowering.Program.Blocks.SelectMany(static block => block.Instructions)
                    .OfType<IrCallInstruction>()
                    .Any(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)
                            .Contains("ContinueWith", StringComparison.Ordinal) &&
                        IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All),
                Is.True
            );
        }
    }

    [Test]
    public void ContinuationLocalFunctionWithSourceDefinedAtomicLookalikeStaysRefused()
    {
        using var subject = TypedProgramSubject.Create(
            """
            async System.Threading.Tasks.Task Target(System.Threading.Tasks.Task task, System.Action onEnd)
            {
                int pending = 1;
                void Finish()
                {
                    if (FakeCounter.Increment(ref pending) == 0)
                        onEnd();
                }

                await System.Threading.Tasks.Task.CompletedTask;
                _ = task.ContinueWith(t => Finish());
                Finish();
            }
            """,
            Helpers,
            admitsAsync: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.False, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void ContinuationsCanCallLocalFunctionsWithAtomicUIntCounters()
    {
        using var subject = TypedProgramSubject.Create(
            """
            async System.Threading.Tasks.Task Target(System.Threading.Tasks.Task task, System.Action onEnd)
            {
                uint pending = 1;
                void Finish()
                {
                    if (System.Threading.Interlocked.Decrement(ref pending) == 0)
                        onEnd();
                }

                await System.Threading.Tasks.Task.CompletedTask;
                _ = task.ContinueWith(t => Finish());
                Finish();
            }
            """,
            admitsAsync: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("async void Target(int x) { if (x == 0) return; await System.Threading.Tasks.Task.CompletedTask; }")]
    [TestCase("async void Target(int x) { if (x == 0) throw new System.InvalidOperationException(); }")]
    [TestCase("async void Target(System.Threading.Tasks.Task task) { await task; }")]
    public void AsyncVoidRootsRetainBuilderEffectsAtEntryAndEveryExit(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsAsync: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static abstention => abstention.Reason)));
        Assert.That(
            OpaqueMembers(subject, lowering),
            Does.Contain("async-void-start").And.Contain("async-void-complete").And.Not.Contain("async-task")
        );

        var reachable = Reachable(lowering.Program).Select(lowering.Program.GetBlock).ToImmutableArray();

        Assert.That(
            reachable
                .SelectMany(static block => block.Instructions)
                .OfType<IrCallInstruction>()
                .Where(call =>
                    subject
                        .Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)
                        .StartsWith("opaque-call:async-void-", StringComparison.Ordinal)
                )
                .All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All),
            Is.True
        );
        Assert.That(reachable.Any(static block => block.Terminator is IrExceptionalExitInstruction), Is.False);
        Assert.That(
            reachable
                .Where(static block => block.Terminator is IrReturnInstruction)
                .All(block =>
                    block
                        .Instructions.OfType<IrCallInstruction>()
                        .Any(call =>
                            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)
                                is "opaque-call:async-void-complete"
                                    or "opaque-call:async-fault"
                        )
                ),
            Is.True
        );
    }

    [Test]
    public void ASourceDefinedAsyncVoidBuilderDoesNotAdmitTheBody()
    {
        using var subject = TypedProgramSubject.Create(
            "async void Target() { }",
            """
            namespace System.Runtime.CompilerServices
            {
                public struct AsyncVoidMethodBuilder
                {
                    public static AsyncVoidMethodBuilder Create() => default;
                    public void Start<T>(ref T stateMachine) where T : IAsyncStateMachine { }
                    public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine machine)
                        where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine { }
                    public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter awaiter, ref TStateMachine machine)
                        where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine { }
                    public void SetStateMachine(IAsyncStateMachine stateMachine) { }
                    public void SetResult() { }
                    public void SetException(System.Exception exception) { }
                }
            }
            """,
            admitsAsync: true
        );

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void AnAwaitedCalleeThatMaySuspendResumesTheCallerLater()
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task Target(System.Threading.Tasks.Task t) { await Inner.Wait(t); }",
            Helpers,
            admitsAsync: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(OpaqueMembers(subject, lowering), Does.Contain("async-resume").And.Contain("await"));
    }

    [TestCase("async System.Threading.Tasks.Task Target(System.IAsyncDisposable d) { await using (d) { } }", "DisposeAsync")]
    [TestCase("async System.Threading.Tasks.Task Target(System.IAsyncDisposable d) { await using var e = d; }", "DisposeAsync")]
    [TestCase(
        "async System.Threading.Tasks.Task Target(System.Collections.Generic.IAsyncEnumerable<int> s) { await foreach (var x in s) { } }",
        "MoveNextAsync"
    )]
    [TestCase(
        "async System.Threading.Tasks.Task Target(System.Collections.Generic.IAsyncEnumerable<int> s) { await foreach (var x in s) { } }",
        "DisposeAsync"
    )]
    public void AsyncDisposalIsAnUnknownCallThatIsAwaited(string member, string called)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(called);

        using var subject = TypedProgramSubject.Create(member, Helpers, admitsAsync: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, string.Join(";", lowering.Abstentions.Select(static item => item.Reason)));

        var members = OpaqueMembers(subject, lowering);

        Assert.That(members.Any(name => name.Contains(called, StringComparison.Ordinal)), Is.True);
        Assert.That(members, Does.Contain("await"));
    }

    [Test]
    public void ABodyTheAsyncDisposalAdmissionWouldLoseLowersAsBefore()
    {
        var member =
            "async System.Threading.Tasks.Task<int> Target(System.IAsyncDisposable d, int n) { Clock.Out(out var x); "
            + string.Concat(Enumerable.Repeat("n = await Big.Run(d, n); ", 60))
            + "return x + n; } "
            + "public static class Clock { private static readonly System.TimeSpan Wait = System.TimeSpan.FromSeconds(1); "
            + "public static void Out(out int value) { value = 1; } } "
            + "public static class Big { public static async System.Threading.Tasks.Task<int> Run(System.IAsyncDisposable d, int n) { "
            + "await using var e = d; "
            + string.Concat(Enumerable.Repeat("n = n + 1; ", 200))
            + "return n; } }";
        using var subject = TypedProgramSubject.Create(member, admitsAsync: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, string.Join(";", lowering.Abstentions.Select(static item => item.Reason)));
    }

    [TestCase("async System.Threading.Tasks.Task<int> Target(int x) { return x + 1; }", false, true)]
    [TestCase("async System.Threading.Tasks.Task Target(System.Threading.Tasks.Task t) { await t; }", true, false)]
    [TestCase("async void Target(int x) { }", false, true)]
    public void UnadmittedAsyncShapesDoNotLowerExactly(string member, bool admitsAsync, bool opaqueCalls)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Helpers, admitsAsync: admitsAsync);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: opaqueCalls).IsExact, Is.False);
    }

    [TestCase("async System.Collections.Generic.IAsyncEnumerable<int> Target(int x) { yield return x; }", false)]
    [TestCase(
        "async System.Collections.Generic.IAsyncEnumerable<int> Target() { await System.Threading.Tasks.Task.Yield(); yield return 1; }",
        false
    )]
    [TestCase(
        "async System.Collections.Generic.IAsyncEnumerator<int> Target(int[] a) { foreach (var x in a) { await System.Threading.Tasks.Task.Yield(); yield return x; } }",
        false
    )]
    [TestCase("async System.Collections.Generic.IAsyncEnumerable<int> Target(int x) { yield return x; }", true)]
    [TestCase("async System.Collections.Generic.IAsyncEnumerable<T> Target<T>(T x) { yield return x; }", false)]
    public void AnAsyncIteratorLowersAsOneAllocation(string member, bool admitsAsync)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsAsync: admitsAsync);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: admitsAsync);

        Assert.That(lowering.IsExact, Is.True, string.Join(";", lowering.Abstentions.Select(static item => item.Reason)));

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();

        Assert.That(instructions.OfType<IrAllocationInstruction>().Count(), Is.EqualTo(1));
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrAssumeInstruction>(), Is.Empty);
    }

    [TestCase(
        "async System.Threading.Tasks.Task<System.Collections.Generic.IAsyncEnumerable<int>> Target(int x) { await System.Threading.Tasks.Task.Yield(); return Make(x); } static async System.Collections.Generic.IAsyncEnumerable<int> Make(int n) { yield return n; }"
    )]
    public void OtherAsyncShapesAreNotAsyncIterators(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("Bump")]
    [TestCase("Step")]
    [TestCase("Read")]
    [TestCase("StepAfterAwait")]
    [TestCase("Fire")]
    public async Task AsyncStructRootsOwnTheirReceiverCopy(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        using var subject = TypedProgramSubject.Create("int Target() => 0;", Helpers);
        var method = subject.Compilation.GetTypeByMetadataName("Counter")!.GetMembers(name).OfType<IMethodSymbol>().Single();
        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsAsync = true };
        context.ModelReceiver();

        Assert.That(context.HasScalarSignature, Is.True);
        Assert.That(context.CopiesReceiver, Is.True);
        Assert.That(context.MutatesOwnReceiver, Is.True);

        var declaration = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(TestContext.CurrentContext.CancellationToken);
        var model = subject.Compilation.GetSemanticModel(declaration.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(declaration, method, model, default)!;

        var lowering = RoslynProgramLowering.LowerCandidate(graph, context);
        Assert.That(lowering.IsExact, Is.True);
        if (method.ReturnsVoid)
        {
            Assert.That(TotalLoweringContext.IsAdmittedAsync(method), Is.False);
            Assert.That(
                OpaqueMembers(subject, lowering),
                Does.Contain("async-void-start").And.Contain("async-void-complete").And.Not.Contain("async-task")
            );
        }
    }

    [TestCase(
        "async System.Threading.Tasks.Task<Reply> Target(System.Reflection.MethodInfo method, object handler, object[] args) => await (dynamic)method.Invoke(handler, args);"
    )]
    [TestCase(
        "async System.Threading.Tasks.Task<Reply> Target(System.Reflection.MethodInfo method, object handler, object value) { Reply result = await (dynamic)method.Invoke(handler, new object[] { value }); return result; }"
    )]
    public void AwaitingAReflectionResultKeepsInvocationAndAwaitEffects(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, "public sealed class Reply { }", admitsAsync: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        var invocation = calls.Single(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name).Contains("MethodBase.Invoke", StringComparison.Ordinal));
        var awaited = calls.Single(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:await");
        Assert.That(awaited.Arguments.Single().Type, Is.EqualTo(subject.Factory.ObjectType));
        Assert.That(subject.Factory.GetMemberInfo(awaited.Member).ReturnType, Is.EqualTo(subject.Factory.ObjectType));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, invocation.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, awaited.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(OpaqueMembers(subject, lowering), Does.Contain("dynamic-conversion").And.Contain("async-fault"));
    }

    [TestCase("async System.Threading.Tasks.Task<object> Target(dynamic value) => await value;", true)]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(dynamic value) => await value;", true)]
    [TestCase("async System.Threading.Tasks.Task<object> Target(object value) => await (dynamic)value;", true)]
    [TestCase("async System.Threading.Tasks.Task<object> Target(Fake method) => await (dynamic)method.Invoke(null, null);", true)]
    [TestCase("async System.Threading.Tasks.Task Target(dynamic value) { await value; }", false)]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(dynamic value) => await value.Task;", true)]
    public void DynamicValueAwaitsKeepUnknownAwaitEffects(string member, bool returnsValue)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(
            member,
            "public sealed class Fake { public object Invoke(object receiver, object[] args) => null; }",
            admitsAsync: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var awaited = lowering
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .Single(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:await");
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, awaited.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(
            subject.Factory.GetMemberInfo(awaited.Member).ReturnType,
            Is.EqualTo(returnsValue ? subject.Factory.ObjectType : subject.Factory.BooleanType)
        );
    }

    [TestCase("async System.Threading.Tasks.Task<object> Target(dynamic value) => await value;")]
    [TestCase("async System.Threading.Tasks.Task<object> Target(object value) => await (dynamic)value;")]
    [TestCase("async System.Threading.Tasks.Task<object> Target(System.Reflection.MethodInfo method) => await (dynamic)method.Invoke(null, null);")]
    public void DynamicAwaitRequiresOpaqueCalls(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, admitsAsync: true);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }

    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(dynamic value) => await value.Read();", true)]
    [TestCase(
        "async System.Threading.Tasks.Task<dynamic> Target(object value) => await Commands.Fetch((dynamic)value); static class Commands { public static System.Threading.Tasks.Task<string> Fetch(string x) => System.Threading.Tasks.Task.FromResult(x); }",
        true
    )]
    [TestCase(
        "async System.Threading.Tasks.Task Target(IService service, object payload, int count) { await service.Send((dynamic)payload, count); } public interface IService { System.Threading.Tasks.Task Send(string p, int c); }",
        false
    )]
    public void GeneralDynamicAwaitsKeepBothEffects(string member, bool returnsValue)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsAsync: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var calls = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        var dispatched = calls.Single(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:dynamic-dispatch");
        var awaited = calls.Single(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:await");
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, dispatched.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, awaited.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(
            subject.Factory.GetMemberInfo(awaited.Member).ReturnType,
            Is.EqualTo(returnsValue ? subject.Factory.ObjectType : subject.Factory.BooleanType)
        );
    }

    [TestCase("await When((dynamic)input);", true, true)]
    [TestCase("dynamic item = input; await When(item);", true, true)]
    [TestCase("await When((dynamic)input);", false, false)]
    [TestCase("await When((dynamic)input).ConfigureAwait(false);", true, true)]
    [TestCase(
        "await When((dynamic)input);",
        true,
        true,
        "public virtual System.Threading.Tasks.Task When(System.Exception input) => System.Threading.Tasks.Task.CompletedTask;"
    )]
    [TestCase(
        "await When((dynamic)input);",
        true,
        true,
        "public System.Threading.Tasks.Task When(int input) => System.Threading.Tasks.Task.CompletedTask;"
    )]
    public async Task AnAwaitedDynamicHandlerKeepsBothUnknownCalls(string body, bool opaque, bool exact, string additionalMember = "")
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(additionalMember);

        var source =
            """
                public class Base
                {
                    protected static System.Threading.Tasks.Task When(object input) => System.Threading.Tasks.Task.CompletedTask;
                }
                public class Projector : Base
                {
                    private async System.Threading.Tasks.Task When(string input) { }
                    public async System.Threading.Tasks.Task Project(object input) {
                """
            + body
            + "}"
            + additionalMember
            + "}";
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source);
        var method = subject.Compilation.GetTypeByMetadataName("Projector")!.GetMembers("Project").OfType<IMethodSymbol>().Single();
        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsAsync = true, AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var declaration = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(TestContext.CurrentContext.CancellationToken);
        var model = subject.Compilation.GetSemanticModel(declaration.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(declaration, method, model, default)!;
        var lowering = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: opaque
        );

        Assert.That(lowering.IsExact, Is.EqualTo(exact), lowering.Classification.Abstention.ToString());
        if (lowering.IsExact)
        {
            Assert.That(OpaqueMembers(subject, lowering), Does.Contain("dynamic-dispatch").And.Contain("await"));
        }
    }

    [TestCase("dynamic task = When((dynamic)input); await task;", false, false)]
    [TestCase("await (dynamic)(object)When((dynamic)input);", false, false)]
    [TestCase("await (flag ? When((dynamic)input) : System.Threading.Tasks.Task.CompletedTask);", false, false)]
    [TestCase("await When((dynamic)input);", false, false)]
    [TestCase("_ = When((dynamic)input);", false, false)]
    [TestCase("dynamic task = When((dynamic)input); await task;", true, true)]
    [TestCase("await (dynamic)(object)When((dynamic)input);", true, true)]
    [TestCase("await (flag ? When((dynamic)input) : System.Threading.Tasks.Task.CompletedTask);", true, true)]
    [TestCase("await When((dynamic)input);", true, true)]
    [TestCase("_ = When((dynamic)input);", true, true)]
    public async Task UnqualifiedDynamicCallCannotSkipInheritedStaticPrecondition(string body, bool allowBaseStatic, bool expectedExact)
    {
        ArgumentNullException.ThrowIfNull(body);

        var source =
            """
                public class Base
                {
                    protected static System.Threading.Tasks.Task When(object input) => System.Threading.Tasks.Task.CompletedTask;
                }
                public class Projector : Base
                {
                    private async System.Threading.Tasks.Task When(string input) { }
                    public async System.Threading.Tasks.Task Project(object input, bool flag) {
                """
            + body
            + "}}";
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source);
        var method = subject.Compilation.GetTypeByMetadataName("Projector")!.GetMembers("Project").OfType<IMethodSymbol>().Single();
        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsAsync = true, AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var declaration = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(TestContext.CurrentContext.CancellationToken);
        var model = subject.Compilation.GetSemanticModel(declaration.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(declaration, method, model, default)!;
        var lowering = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            c => allowBaseStatic || !(c.Target.IsStatic && c.Target.ContainingType.Name == "Base"),
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.EqualTo(expectedExact), lowering.Classification.Abstention.ToString());
    }

    [TestCase("dynamic command = value; await Commands.Execute(command);", true, true)]
    [TestCase("await Commands.Execute((dynamic)value);", true, true)]
    [TestCase("dynamic command = value; await Commands.Execute(command);", false, false)]
    [TestCase("dynamic command = value; await Commands.Execute(command);", true, true, "public static int Execute(string item) => 0;")]
    [TestCase(
        "dynamic command = value; await Commands.Execute(command);",
        true,
        true,
        "public static System.Threading.Tasks.Task Execute(ref string item) => System.Threading.Tasks.Task.CompletedTask;"
    )]
    [TestCase("dynamic command = value; await Commands.Execute(command).ConfigureAwait(false);", true, true)]
    [TestCase("dynamic command = value; await command.Execute();", true, true)]
    [TestCase("dynamic command = value; await Commands.Execute((string)command);", true, true, "", true)]
    public void AnAwaitedStaticCommandUsesDynamicObjectStorage(
        string body, bool opaque, bool exact, string additionalMember = "", bool convertsArgument = false)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(additionalMember);

        var source =
            """
                public interface ICommand<T> { }
                public static class Commands
                {
                    public static async System.Threading.Tasks.Task Execute(object input) { }
                    public static async System.Threading.Tasks.Task<T> Execute<T>(ICommand<T> input) => default;
                """
            + additionalMember
            + "}";
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task Target(object value) { " + body + " }",
            source,
            admitsAsync: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: opaque);

        Assert.That(lowering.IsExact, Is.EqualTo(exact), string.Join(", ", lowering.Abstentions.Select(static item => item.Reason)));
        if (convertsArgument)
        {
            Assert.That(OpaqueMembers(subject, lowering), Does.Contain("dynamic-conversion").And.Not.Contain("dynamic-dispatch"));
        }
        else if (lowering.IsExact)
        {
            Assert.That(OpaqueMembers(subject, lowering), Does.Contain("dynamic-dispatch").And.Contain("await"));
        }
    }

    [TestCase(
        "async System.Threading.Tasks.Task<int> Target(object value, int seed) { dynamic item = value; await Commands.Execute(item); return seed; } "
            + "static class Commands { public static System.Threading.Tasks.Task Execute(string item) => System.Threading.Tasks.Task.CompletedTask; }"
    )]
    [TestCase(
        "async System.Threading.Tasks.Task<dynamic> Target(object value) { dynamic command = value; await Commands.Execute(command); return null; } static class Commands { public static System.Threading.Tasks.Task Execute(object input) => System.Threading.Tasks.Task.CompletedTask; }"
    )]
    public void DiscardedDynamicCommandsKeepBothEffectsInAValueReturningCaller(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, admitsAsync: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        foreach (var name in new[] { "dynamic-dispatch", "await" })
        {
            var call = calls.Single(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:" + name);
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        }
    }

    [TestCase("var c = new Counter(); c.N = x; await c.Bump(); return c.N;", 3)]
    [TestCase("var c = new Counter(); c.N = x; int n = await c.Step(2); return n * 10 + c.N;", 53)]
    [TestCase("var c = new Counter(); c.N = x; int n = await c.Step(c.N = 5); return n * 10 + c.N;", 105)]
    [TestCase("var c = new Counter(); c.N = x; _ = c.Bump(); return c.N;", 3)]
    [TestCase("var c = new Counter(); c.N = x; try { await c.Bump(); } finally { x = c.N; } return x;", 3)]
    [TestCase("var c = new Counter(); c.N = x; return await c.Read();", 3)]
    public async Task AsyncCallsReadTheReceiverAfterArgumentsAndNeverWriteItBack(string body, int expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<int> Target(int x) { " + body + " }",
            Helpers,
            admitsAsync: true
        );

        Assert.That(await (Task<int>)subject.Invoke([3])!, Is.EqualTo(expected));

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static abstention => abstention.Reason)));

        var inputs = ImmutableDictionaryCapture.Create(
            subject.Context.Parameters,
            binding => binding.Entry,
            binding => subject.Value(binding.Entry, 3)
        );
        var options = new IrProgramReplayOptions(request =>
        {
            var type = subject.Factory.GetVariableInfo(request.Variable).Type;
            Assert.That(type, Is.EqualTo(subject.Context.Type(subject.Compilation.GetTypeByMetadataName("System.Threading.Tasks.Task")!)));
            return subject.Factory.CreateReferenceValue(type, new object());
        });
        var replay = new IrProgramInterpreter(subject.Factory).Execute(
            lowering.Program,
            inputs,
            10000,
            options,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.ToString());
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
    }

    [TestCase("Read", true)]
    [TestCase("Bump", false)]
    public async Task UnmodeledAsyncStructRootsKeepReadsUnknownAndRefuseMutations(string name, bool exact)
    {
        ArgumentNullException.ThrowIfNull(name);
        using var subject = TypedProgramSubject.Create("int Target() => 0;", Helpers);
        var method = subject.Compilation.GetTypeByMetadataName("GenericCounter`1")!.GetMembers(name).OfType<IMethodSymbol>().Single();
        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsAsync = true };
        context.ModelReceiver();
        Assert.That(context.HasScalarSignature, Is.True);
        Assert.That(context.Receiver, Is.Null);
        Assert.That(TotalLoweringContext.IsAdmittedAsync(method), Is.False);

        var token = TestContext.CurrentContext.CancellationToken;
        var declaration = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var model = subject.Compilation.GetSemanticModel(declaration.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(declaration, method, model, token)!;
        var lowering = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.EqualTo(exact), lowering.Classification.Abstention.ToString());
        if (exact)
        {
            var havocs = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrHavocInstruction>();
            Assert.That(havocs.Any(static instruction => instruction.Origin == IrHavocOrigin.Approximation), Is.True);
        }
    }

    [TestCase("Pooled", "Override")]
    [TestCase("Pooled", "OverrideTask")]
    [TestCase("Pooled", "OverrideTaskResult")]
    [TestCase("Pooled", "OverrideValueTaskResult")]
    public void AsyncMembersWithExplicitDefaultBuildersAreAdmitted(string type, string name)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(name);

        using var subject = TypedProgramSubject.Create("int Target() { return 0; }", Helpers);
        var method = subject.Compilation.GetTypeByMetadataName(type)!.GetMembers(name).OfType<IMethodSymbol>().Single();

        Assert.That(TotalLoweringContext.IsAdmittedAsync(method), Is.True);
        Assert.That(new TotalLoweringContext(new IrFactory(), method) { AdmitsAsync = true }.HasScalarSignature, Is.True);
    }

    [TestCase("return await item.Read();", "Read")]
    [TestCase("return await item.Peek().ConfigureAwait(false);", "Peek")]
    [TestCase("await item.Advance(); return 1;", "Advance")]
    [TestCase("try { return await item.Read(); } catch { return 0; }", "Read")]
    public void AnUnmodeledStructAwaitRetainsTheCallAndItsContinuation(string body, string member)
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<int> Target(Cursor<int> item) { " + body + " }",
            """
            public struct Cursor<T>
            {
                public T Value;
                public int Position;
                public async System.Threading.Tasks.Task<int> Read() => ++Position;
                public async System.Threading.Tasks.ValueTask<int> Peek() => Position;
                public async System.Threading.Tasks.Task Advance() { ++Position; }
            }
            """,
            admitsAsync: true,
            admitsUnknownCalls: true
        );
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var calls = OpaqueMembers(subject, lowering);
        Assert.That(calls.Count(name => name.Contains("." + member, StringComparison.Ordinal)), Is.EqualTo(1), string.Join(", ", calls));
        Assert.That(calls.Count(static name => name == "await"), Is.EqualTo(1));
        var storage = subject.Context.Parameters.Single().Current;
        var havocs = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrHavocInstruction>();
        Assert.That(havocs.Any(instruction => instruction.Variables.Contains(storage)), Is.False);
    }

    [Test]
    public void AnUnmodeledReceiverWithAnExplicitDefaultBuilderRetainsTheCallAndAwait()
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<int> Target(Cursor<int> item) => await item.Read();",
            """
            public readonly struct Cursor<T>
            {
                [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.AsyncTaskMethodBuilder<>))]
                public async System.Threading.Tasks.Task<int> Read() => 1;
            }
            """,
            admitsAsync: true,
            admitsUnknownCalls: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var calls = OpaqueMembers(subject, lowering);
        Assert.That(calls.Count(static name => name.Contains(".Read", StringComparison.Ordinal)), Is.EqualTo(1));
        Assert.That(calls.Count(static name => name == "await"), Is.EqualTo(1));
    }

    [TestCase("return await Read();")]
    [TestCase("return await Read().ConfigureAwait(false);")]
    [TestCase("return existing ?? await Read().ConfigureAwait(false);")]
    public void AwaitedLocalCallsRetainTheUnknownCallAndAwait(string body)
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<string> Target(string existing, string[] items) { " + body +
            " async System.Threading.Tasks.Task<string> Read() { await System.Threading.Tasks.Task.Yield(); return new Reply { Text = items[0] }.Text; } }",
            "public sealed class Reply { public string Text { get; set; } }",
            admitsAsync: true,
            admitsUnknownCalls: true
        );
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var calls = OpaqueMembers(subject, lowering);
        Assert.That(calls.Count(name => name.Contains("Read", StringComparison.Ordinal)), Is.EqualTo(1), string.Join(", ", calls));
        Assert.That(calls.Count(static name => name == "await"), Is.EqualTo(1));
    }

    [TestCase("")]
    [TestCase("items = null;")]
    [TestCase("Reset(ref items);")]
    public void AwaitedLocalCallsMayReassignCapturedLocals(string assignment)
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<string> Target(string[] source) { var items = source; return await Read(); "
                + "async System.Threading.Tasks.Task<string> Read() { await System.Threading.Tasks.Task.Yield(); "
                + assignment + " return new Reply { Text = items[0] }.Text; } } "
                + "static void Reset(ref string[] arg) { arg = null; }",
            "public sealed class Reply { public string Text { get; set; } }",
            admitsAsync: true,
            admitsUnknownCalls: true
        );

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(OpaqueMembers(subject, lowering), Does.Contain("await"));
    }

    [TestCase("offset++;", "")]
    [TestCase("Advance(ref offset);", "")]
    [TestCase("", "offset++;")]
    [TestCase("", "index++;")]
    [TestCase("", "Advance(ref index);")]
    public void AwaitedLocalCallsAdmitCallerUpdatesAndNestedWrites(string before, string inside)
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<int> Target(int offset) { " + before
                + " int index = 1; return await Read(); async System.Threading.Tasks.Task<int> Read() { "
                + "await System.Threading.Tasks.Task.Yield(); " + inside
                + " return new Reply { Data = offset + index }.Data; } } static void Advance(ref int x) => x++;",
            "public sealed class Reply { public int Data { get; set; } }",
            admitsAsync: true,
            admitsUnknownCalls: true
        );

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(OpaqueMembers(subject, lowering).Any(name => name.Contains("Read", StringComparison.Ordinal)), Is.True);
    }

    [TestCase("items = null;")]
    [TestCase("Reset();")]
    public void AwaitedLocalCallsMayReassignCapturedParameters(string assignment)
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<string> Target(string[] items) { return await Read(); "
                + "async System.Threading.Tasks.Task<string> Read() { await System.Threading.Tasks.Task.Yield(); "
                + assignment + " return new Reply { Text = items[0] }.Text; } "
                + (assignment == "Reset();" ? "void Reset() => items = null;" : "") + " }",
            "public sealed class Reply { public string Text { get; set; } }",
            admitsAsync: true,
            admitsUnknownCalls: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(OpaqueMembers(subject, lowering), Does.Contain("await"));
    }

    [TestCase("ValueTask", "", true)]
    [TestCase("Task", "", true)]
    [TestCase("ValueTask", "static int N = System.Environment.TickCount;", false)]
    public void AsyncExtensionBlocksKeepAnOpaqueCallAndAwait(string task, string initializer, bool admitted)
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<string> Target(ISource<int> input) { return await input.ReadAsync(\"data\").ConfigureAwait(false); }",
            "public interface ISource<T> { } public static class Extensions { " + initializer
                + " extension<T>(ISource<T> input) { public async System.Threading.Tasks." + task
                + "<U> ReadAsync<U>(U value) { await System.Threading.Tasks.Task.Yield(); return new U[,] { { value } }[0, 0]; } } }",
            admitsAsync: true,
            admitsUnknownCalls: true,
            languageVersion: Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview
        );
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.EqualTo(admitted), lowering.Classification.Abstention.ToString());
        if (admitted)
        {
            var calls = OpaqueMembers(subject, lowering);
            Assert.That(calls.Count(name => name.Contains("ReadAsync", StringComparison.Ordinal)), Is.EqualTo(1), string.Join(", ", calls));
            Assert.That(calls.Count(static name => name == "await"), Is.EqualTo(1));
        }
    }

    [TestCase("Task")]
    [TestCase("ValueTask")]
    public void AsyncExtensionBlocksDoNotIntroduceAnAwaitForTaskForwarding(string task)
    {
        using var subject = TypedProgramSubject.Create(
            "System.Threading.Tasks." + task + "<int> Target(Node n) => n.ReadAsync();",
            "public class Node { } public static class Extensions { extension(Node n) { public async System.Threading.Tasks."
                + task + "<int> ReadAsync() { await System.Threading.Tasks.Task.Yield(); return new int[,] { { 1 } }[0, 0]; } } }",
            admitsAsync: true,
            admitsUnknownCalls: true,
            languageVersion: Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview
        );

        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(OpaqueMembers(subject, lowering), Has.None.EqualTo("await"));
    }

    [TestCase("Task", "", true)]
    [TestCase("ValueTask", "", true)]
    [TestCase("Task", "_ = State;", false)]
    [TestCase("ValueTask", "_ = State;", false)]
    [TestCase("ValueTask", "void Refresh() { _ = factory(); } Refresh();", true)]
    [TestCase("ValueTask", "void Refresh() { _ = State; } Refresh();", false)]
    public void AwaitedStaticMethodsRequireAnIndependentInitializer(string task, string access, bool admitted)
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<string> Target(int[] values, System.Func<string> create) { _ = values[0]; return await Helpers.Use(create).ConfigureAwait(false); }",
            "public static class Helpers { static readonly int State = System.Environment.TickCount; public static async System.Threading.Tasks."
                + task + "<T> Use<T>(System.Func<T> factory) { await System.Threading.Tasks.Task.Yield(); "
                + access + " return factory(); } }",
            admitsAsync: true,
            admitsUnknownCalls: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.EqualTo(admitted), lowering.Classification.Abstention.ToString());
        if (admitted)
        {
            var calls = OpaqueMembers(subject, lowering);
            Assert.That(calls.Any(name => name.Contains("Use", StringComparison.Ordinal)), Is.True);
            Assert.That(calls, Does.Contain("await"));
        }
    }

    [TestCase("return await Helper.Read(key);", true)]
    [TestCase("return await Helper.Read(key + 1);", true)]
    [TestCase("return await Helper.ReadText(text);", true)]
    [TestCase("var item = await Helper.Read(key).ConfigureAwait(false); return item;", true)]
    [TestCase("return await Helper.Read(1);", true)]
    [TestCase("return await Helper.Read(values[0]);", false)]
    [TestCase("values[0]++; return await Helper.Read(key);", false)]
    [TestCase("try { return await Helper.Read(key); } catch { return 0; }", true)]
    public void ALeadingAwaitCanIncludeImplicitInitialization(string body, bool admitted)
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<int> Target(int key, string text, int[] values) { " + body + " }",
            """
            public static class Helper
            {
                private static readonly int State = System.Environment.TickCount;
                public static async System.Threading.Tasks.Task<int> Read(int key)
                {
                    await System.Threading.Tasks.Task.Yield();
                    return State + key;
                }
                public static async System.Threading.Tasks.Task<int> ReadText(string text)
                {
                    await System.Threading.Tasks.Task.Yield();
                    return State + text.Length;
                }
            }
            """,
            admitsAsync: true,
            admitsUnknownCalls: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.EqualTo(admitted), lowering.Classification.Abstention.ToString());
        if (admitted)
        {
            var calls = OpaqueMembers(subject, lowering);
            Assert.That(calls.Any(name => name.Contains("Read", StringComparison.Ordinal)), Is.True);
            Assert.That(calls, Does.Contain("await"));
            Assert.That(lowering.HasUncheckedStaticInitializer, Is.True);
            Assert.That(lowering.SourceInitializationEffectsComplete, Is.False);
        }
    }

    [TestCase("Derived", "Base", true)]
    [TestCase("Derived", "IValue", true)]
    [TestCase("Derived", "object", true)]
    [TestCase("(Derived Item, bool Enabled)", "(Base Data, bool Active)", true)]
    [TestCase("(Derived Item, bool Enabled)", "(Derived Data, bool Active)", true)]
    [TestCase("(Converted Item, bool Enabled)", "(Base Data, bool Active)", true)]
    [TestCase("Converted", "Base", true)]
    [TestCase("int", "object", true)]
    public void TupleElementConversionsPreserveAwaitAndOperatorEffects(string input, string output, bool admitted)
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<(" + output + " Item, string Error)> Target(System.Threading.Tasks.Task<("
                + input + " Value, string Message)> source) => await source;",
            """
            public interface IValue { }
            public class Base { }
            public sealed class Derived : Base, IValue { }
            public sealed class Converted
            {
                public static implicit operator Base(Converted item) => throw new System.Exception();
            }
            """,
            admitsAsync: true,
            admitsUnknownCalls: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.EqualTo(admitted), lowering.Classification.Abstention.ToString());
        if (admitted)
        {
            var members = OpaqueMembers(subject, lowering);
            Assert.That(members.Count(static name => name == "await"), Is.EqualTo(1));
            if (input.Contains("Converted", StringComparison.Ordinal))
            {
                var conversion = members.Single(static name => name.Contains("op_Implicit", StringComparison.Ordinal));
                Assert.That(members.IndexOf("await"), Is.LessThan(members.IndexOf(conversion)));
            }
            if (input == "int")
            {
                Assert.That(members, Does.Contain("boxing"));
            }
        }
    }

    [TestCase("Run")]
    [TestCase("Read")]
    public async Task APoolingBuilderIsAdmittedOnlyAtItsOwnRoot(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        var call = name == "Run" ? "Pooled.Run()" : "Pooled.Read(1)";
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task Target() { await " + call + "; }",
            Helpers,
            admitsAsync: true,
            admitsUnknownCalls: true
        );
        var method = subject.Compilation.GetTypeByMetadataName("Pooled")!.GetMembers(name).OfType<IMethodSymbol>().Single();

        Assert.That(TotalLoweringContext.IsAdmittedAsync(method), Is.False);

        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsAsync = true };
        var declaration = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(TestContext.CurrentContext.CancellationToken);
        var model = subject.Compilation.GetSemanticModel(declaration.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(declaration, method, model, default)!;
        var lowering = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(OpaqueMembers(subject, lowering), Does.Contain("async-task"));

        var caller = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(caller.IsExact, Is.True, caller.Classification.Abstention.ToString());

        var members = OpaqueMembers(subject, caller);

        Assert.That(members, Does.Contain("await"));
        Assert.That(members.Any(member => member.Contains("Pooled." + name, StringComparison.Ordinal)), Is.True);
    }

    [TestCase(
        "public struct S : System.IAsyncDisposable { int n; [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))] async System.Threading.Tasks.ValueTask System.IAsyncDisposable.DisposeAsync() { n++; } }",
        "S",
        true
    )]
    [TestCase(
        "public interface IReader { System.Threading.Tasks.ValueTask<int> ReadAsync(int x); } public struct S : IReader { [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))] async System.Threading.Tasks.ValueTask<int> IReader.ReadAsync(int x) => x + 1; }",
        "S",
        true
    )]
    public async Task PoolingBuildersCoverExplicitInterfaceAsyncRoots(string source, string typeName, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(typeName);

        var token = TestContext.CurrentContext.CancellationToken;
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source);
        var method = subject
            .Compilation.GetTypeByMetadataName(typeName)!
            .GetMembers()
            .OfType<IMethodSymbol>()
            .Single(static candidate => candidate.IsAsync);

        Assert.That(TotalLoweringContext.IsAdmittedAsync(method, allowRootBuilders: true), Is.EqualTo(admitted));
        Assert.That(TotalLoweringContext.IsAdmittedAsync(method, allowRootBuilders: false), Is.False);

        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsAsync = true };
        context.ModelReceiver();
        var declaration = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var model = subject.Compilation.GetSemanticModel(declaration.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(declaration, method, model, token)!;
        var lowering = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.EqualTo(admitted), lowering.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(OpaqueMembers(subject, lowering), Does.Contain("async-task"));
        }
    }

    [TestCase("public struct S { public int N; public void Run() { async System.Threading.Tasks.Task Core() { await System.Threading.Tasks.Task.CompletedTask; } _ = Core(); } }", false)]
    [TestCase("public struct S { public int N; public void Run() { async void Core() { await System.Threading.Tasks.Task.CompletedTask; } Core(); } }", true)]
    [TestCase(
        "public struct S { public void Run() { [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(object))] async void Core() { await System.Threading.Tasks.Task.CompletedTask; } Core(); } }",
        true
    )]
    [TestCase("public ref struct S { public void Run() { async System.Threading.Tasks.Task Core() { await System.Threading.Tasks.Task.CompletedTask; } _ = Core(); } }", false)]
    [TestCase("public ref struct S { public void Run() { async void Core() { await System.Threading.Tasks.Task.CompletedTask; } Core(); } }", true)]
    public async Task AsyncLocalFunctionsInsideStructsLowerWithoutAStructReceiver(string source, bool returnsVoid)
    {
        ArgumentNullException.ThrowIfNull(source);

        var token = TestContext.CurrentContext.CancellationToken;
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source);
        var tree = subject.Compilation.SyntaxTrees.Single();
        var local = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax>()
            .Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var method = (IMethodSymbol)model.GetDeclaredSymbol(local, token)!;

        Assert.That(method.IsStatic, Is.False);
        Assert.That(TotalLoweringContext.IsAdmittedAsync(method, allowRootBuilders: true), Is.True);
        Assert.That(TotalLoweringContext.IsAdmittedAsync(method, allowRootBuilders: false), Is.EqualTo(!returnsVoid));

        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsAsync = true };
        context.ModelReceiver();

        Assert.That(context.Receiver, Is.Null);
        Assert.That(context.HasScalarSignature, Is.True);

        var graph = SourceBodyGraphs.CreateGraph(local, method, model, token)!;
        var lowering = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        if (returnsVoid)
        {
            Assert.That(OpaqueMembers(subject, lowering), Does.Contain("async-void-start").And.Contain("async-void-complete"));
        }
        else
        {
            Assert.That(OpaqueMembers(subject, lowering), Does.Contain("async-task"));
        }
    }

    [TestCase("public struct S { public int N; public async System.Threading.Tasks.Task<int> Run(int x) { return await Core(x); async System.Threading.Tasks.Task<int> Core(int y) => y + 1; } }")]
    public async Task StructAsyncMethodCanAwaitNonCapturingAsyncLocalFunction(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var token = TestContext.CurrentContext.CancellationToken;
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source);
        var method = subject.Compilation.GetTypeByMetadataName("S")!.GetMembers("Run").OfType<IMethodSymbol>().Single();
        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsAsync = true, AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var declaration = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var model = subject.Compilation.GetSemanticModel(declaration.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(declaration, method, model, token)!;
        var lowering = SharpProof.Compiler.Semantics.TotalBodyLowering.Lower(
            (Microsoft.CodeAnalysis.CSharp.CSharpCompilation)subject.Compilation,
            graph,
            context,
            token,
            opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase(
        "public interface IReader { System.Threading.Tasks.Task<byte[][]> ReadAsync(); } public sealed class Reader : IReader { async System.Threading.Tasks.Task<byte[][]> IReader.ReadAsync() { await System.Threading.Tasks.Task.CompletedTask; return null!; } }",
        "Reader"
    )]
    [TestCase(
        "public interface IReader { System.Threading.Tasks.Task<byte[][][]> ReadAsync(); } public sealed class Reader : IReader { async System.Threading.Tasks.Task<byte[][][]> IReader.ReadAsync() { await System.Threading.Tasks.Task.CompletedTask; return null!; } }",
        "Reader"
    )]
    public async Task ExplicitInterfaceAsyncExtendedJaggedResultsAreAdmitted(string source, string typeName)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(typeName);

        var token = TestContext.CurrentContext.CancellationToken;
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source);
        var method = subject
            .Compilation.GetTypeByMetadataName(typeName)!
            .GetMembers()
            .OfType<IMethodSymbol>()
            .Single(static candidate => candidate.IsAsync);
        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsAsync = true };
        context.ModelReceiver();

        Assert.That(context.HasScalarSignature, Is.True);

        var declaration = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var model = subject.Compilation.GetSemanticModel(declaration.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(declaration, method, model, token)!;
        var lowering = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    private static ImmutableHashSet<IrBlockId> Reachable(IrProgram program)
    {
        var seen = ImmutableHashSet.CreateBuilder<IrBlockId>();
        var pending = new Stack<IrBlockId>();
        pending.Push(program.Entry);
        while (pending.Count != 0)
        {
            var block = pending.Pop();
            if (!seen.Add(block))
            {
                continue;
            }
            foreach (
                var next in program.GetBlock(block).Terminator switch
                {
                    IrGotoInstruction go => ImmutableArray.Create(go.Target),
                    IrBranchInstruction branch => ImmutableArray.Create(branch.WhenTrue, branch.WhenFalse),
                    IrThrowInstruction thrown => ImmutableArray.Create(thrown.Target),
                    _ => ImmutableArray<IrBlockId>.Empty,
                }
            )
            {
                pending.Push(next);
            }
        }
        return seen.ToImmutable();
    }

    private static ImmutableArray<string> OpaqueMembers(TypedProgramSubject subject, FrontendProgramLoweringResult lowering)
    {
        return
        [
            .. lowering
                .Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrCallInstruction>()
                .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name))
                .Where(static name => name.StartsWith("opaque-call:", StringComparison.Ordinal))
                .Select(static name => name["opaque-call:".Length..]),
        ];
    }
}
