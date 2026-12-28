using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// The lowering of admitted async roots: see RoslynTotalProgramLowerer.Async.cs.
[TestFixture]
public sealed class AsyncLoweringTests
{
    private const string Helpers = """
        public static class Inner
        {
            public static async System.Threading.Tasks.Task<int> Next(int x) { return x + 1; }
            public static async System.Threading.Tasks.Task Wait(System.Threading.Tasks.Task t) { await t; }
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
        public struct GenericCounter<T> { public T N; public async System.Threading.Tasks.Task Bump() { } }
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
        System.ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Helpers, admitsAsync: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions.Select(static abstention => abstention.Reason)));
        // The task may be allocated.
        Assert.That(OpaqueMembers(subject, lowering), Does.Contain("async-task"));
        // An exception that leaves the body first reaches the fault publication.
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
    [TestCase(
        "async System.Threading.Tasks.ValueTask<dynamic> Target(string text) { await System.Threading.Tasks.Task.Yield(); return text; }"
    )]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target() => null;")]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target() => 1;")]
    [TestCase(
        "async System.Threading.Tasks.Task<dynamic> Target(string text) { var result = System.Text.Json.JsonSerializer.Deserialize<dynamic>(text, options: null); return result; }"
    )]
    [TestCase(
        "async System.Threading.Tasks.Task<dynamic> Target(string text) { await System.Threading.Tasks.Task.Yield(); var result = System.Text.Json.JsonSerializer.Deserialize<dynamic>(text, options: null); return result; }"
    )]
    public void AsyncDynamicResultsCarryObjectReferences(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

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

    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(object value) => ((dynamic)value).Read();")]
    [TestCase(
        "async System.Threading.Tasks.Task<dynamic> Target(object value) { dynamic command = value; await Commands.Execute(command); return null; } static class Commands { public static System.Threading.Tasks.Task Execute(object input) => System.Threading.Tasks.Task.CompletedTask; }"
    )]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(object value) { dynamic x = value; return x + 1; }")]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(object value) { dynamic x = value; return (string)x; }")]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(dynamic value) => value;")]
    [TestCase(
        "async System.Threading.Tasks.Task<dynamic> Target(object value) => await Read(value); static async System.Threading.Tasks.Task<dynamic> Read(object value) => value;"
    )]
    public void DynamicResultDoesNotAdmitRuntimeBindingOrAnAwaitedCallee(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsAsync: true);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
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
        true
    )]
    public void AsyncJaggedResultsCarryTheOuterReference(string member, bool awaitsUnknown)
    {
        System.ArgumentNullException.ThrowIfNull(member);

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

    [TestCase(
        "async System.Threading.Tasks.Task<byte[][]> Target(System.Threading.Tasks.Task<byte[][]> task) { var rows = await task; rows[0][0] = 1; return rows; }"
    )]
    [TestCase("async System.Threading.Tasks.Task<byte> Target(System.Threading.Tasks.Task<byte[][]> task) => (await task)[0][0];")]
    [TestCase("async System.Threading.Tasks.Task<byte[][][]> Target() => null;")]
    [TestCase("async System.Threading.Tasks.Task<byte[]> Target(System.Collections.Generic.List<byte[]> rows) => rows.ToArray()[0];")]
    public void JaggedResultsDoNotOpenNestedAccess(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsAsync: true);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    // A call whose task is not awaited runs its callee detached: the callee's
    // exceptions fault that task, and the value is an unknown task.
    [TestCase("System.Threading.Tasks.Task<int> Target(int x) { return Inner.Next(x); }")]
    [TestCase("int Target(int x) { return Inner.Next(x).Result; }")]
    [TestCase(
        "async System.Threading.Tasks.Task Target(int x) { await System.Threading.Tasks.Task.CompletedTask; await System.Threading.Tasks.Task.FromResult(x); }"
    )]
    public void DetachedCallsAndCompletedTasksLowerExactly(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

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

    [TestCase("async void Target(int x) { if (x == 0) return; await System.Threading.Tasks.Task.CompletedTask; }")]
    [TestCase("async void Target(int x) { if (x == 0) throw new System.InvalidOperationException(); }")]
    [TestCase("async void Target(System.Threading.Tasks.Task task) { await task; }")]
    public void AsyncVoidRootsRetainBuilderEffectsAtEntryAndEveryExit(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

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

    // `await using` and `await foreach` call DisposeAsync and MoveNextAsync and await what they return.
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
        System.ArgumentNullException.ThrowIfNull(member);
        System.ArgumentNullException.ThrowIfNull(called);

        using var subject = TypedProgramSubject.Create(member, Helpers, admitsAsync: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, string.Join(";", lowering.Abstentions.Select(static item => item.Reason)));

        var members = OpaqueMembers(subject, lowering);

        Assert.That(members.Any(name => name.Contains(called, StringComparison.Ordinal)), Is.True);
        Assert.That(members, Does.Contain("await"));
    }

    // Inner.Big is an unknown call while its `await using` is refused. Expanding it many times runs out of work,
    // and refusing every extension at once would lose Clock.Out, which only lowers when its type is admitted.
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

    // Without the root's admission, without opaque calls, or for a shape
    // whose builder or receiver differs, the body is not lowered.
    [TestCase("async System.Threading.Tasks.Task<int> Target(int x) { return x + 1; }", false, true)]
    [TestCase("async System.Threading.Tasks.Task Target(System.Threading.Tasks.Task t) { await t; }", true, false)]
    [TestCase("async void Target(int x) { }", false, true)]
    public void UnadmittedAsyncShapesDoNotLowerExactly(string member, bool admitsAsync, bool opaqueCalls)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Helpers, admitsAsync: admitsAsync);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: opaqueCalls).IsExact, Is.False);
    }

    // Calling an async iterator runs none of its body, awaits included: the call allocates the compiler's object and returns it,
    // whether or not the root is admitted as async and whether or not opaque calls are on.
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
        System.ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsAsync: admitsAsync);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: admitsAsync);

        Assert.That(lowering.IsExact, Is.True, string.Join(";", lowering.Abstentions.Select(static item => item.Reason)));

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();

        Assert.That(instructions.OfType<IrAllocationInstruction>().Count(), Is.EqualTo(1));
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrAssumeInstruction>(), Is.Empty);
    }

    // An async method that returns an async iterator's result is not itself one: its body is lowered as an async body, which
    // is not admitted here.
    [TestCase(
        "async System.Threading.Tasks.Task<System.Collections.Generic.IAsyncEnumerable<int>> Target(int x) { await System.Threading.Tasks.Task.Yield(); return Make(x); } static async System.Collections.Generic.IAsyncEnumerable<int> Make(int n) { yield return n; }"
    )]
    public void OtherAsyncShapesAreNotAsyncIterators(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("Bump")]
    [TestCase("Step")]
    [TestCase("Read")]
    [TestCase("StepAfterAwait")]
    public async Task AsyncStructRootsOwnTheirReceiverCopy(string name)
    {
        System.ArgumentNullException.ThrowIfNull(name);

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

        Assert.That(RoslynProgramLowering.LowerCandidate(graph, context).IsExact, Is.True);
    }

    [TestCase("await When((dynamic)input);", true, true)]
    [TestCase("await When((dynamic)input);", false, false)]
    [TestCase("await When((dynamic)input).ConfigureAwait(false);", true, false)]
    [TestCase(
        "await When((dynamic)input);",
        true,
        false,
        "public virtual System.Threading.Tasks.Task When(System.Exception input) => System.Threading.Tasks.Task.CompletedTask;"
    )]
    [TestCase(
        "await When((dynamic)input);",
        true,
        false,
        "public System.Threading.Tasks.Task When(int input) => System.Threading.Tasks.Task.CompletedTask;"
    )]
    public async Task AnAwaitedDynamicHandlerKeepsBothUnknownCalls(string body, bool opaque, bool exact, string additionalMember = "")
    {
        System.ArgumentNullException.ThrowIfNull(body);
        System.ArgumentNullException.ThrowIfNull(additionalMember);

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

    [TestCase("dynamic command = value; await Commands.Execute(command);", true, true)]
    [TestCase("dynamic command = value; await Commands.Execute(command);", false, false)]
    [TestCase("dynamic command = value; await Commands.Execute(command);", true, false, "public static int Execute(string item) => 0;")]
    [TestCase(
        "dynamic command = value; await Commands.Execute(command);",
        true,
        false,
        "public static System.Threading.Tasks.Task Execute(ref string item) => System.Threading.Tasks.Task.CompletedTask;"
    )]
    [TestCase("dynamic command = value; await Commands.Execute(command).ConfigureAwait(false);", true, false)]
    [TestCase("dynamic command = value; await command.Execute();", true, false)]
    [TestCase("dynamic command = value; await Commands.Execute((string)command);", true, false)]
    public void AnAwaitedStaticCommandUsesDynamicObjectStorage(string body, bool opaque, bool exact, string additionalMember = "")
    {
        System.ArgumentNullException.ThrowIfNull(body);
        System.ArgumentNullException.ThrowIfNull(additionalMember);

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
        if (lowering.IsExact)
        {
            Assert.That(OpaqueMembers(subject, lowering), Does.Contain("dynamic-dispatch").And.Contain("await"));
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
        System.ArgumentNullException.ThrowIfNull(body);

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
        // The detached call produces an opaque task that the caller discards.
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

    [TestCase("Counter", "Fire")]
    [TestCase("GenericCounter`1", "Bump")]
    [TestCase("Pooled", "Override")]
    [TestCase("Pooled", "OverrideTask")]
    public void AsyncMembersWithAnotherReceiverOrBuilderAreNotAdmitted(string type, string name)
    {
        System.ArgumentNullException.ThrowIfNull(type);
        System.ArgumentNullException.ThrowIfNull(name);

        using var subject = TypedProgramSubject.Create("int Target() { return 0; }", Helpers);
        var method = subject.Compilation.GetTypeByMetadataName(type)!.GetMembers(name).OfType<IMethodSymbol>().Single();

        Assert.That(TotalLoweringContext.IsAdmittedAsync(method), Is.False);
        Assert.That(new TotalLoweringContext(new IrFactory(), method) { AdmitsAsync = true }.HasScalarSignature, Is.False);
    }

    [TestCase("Run")]
    [TestCase("Read")]
    public async Task APoolingBuilderIsAdmittedOnlyAtItsOwnRoot(string name)
    {
        System.ArgumentNullException.ThrowIfNull(name);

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
