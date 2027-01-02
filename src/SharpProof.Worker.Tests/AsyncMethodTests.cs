using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class AsyncMethodTests
{
    private const string Types = """
        using System.Threading.Tasks;
        using SharpProof.Attributes;
        public sealed class Box { public int F; public int G; }
        public struct Counter
        {
            public int N;
            public async Task Bump() { N++; }
            public async Task<int> Step() { N++; return N; }
        }
        public struct BoxHolder
        {
            public Box Value;
            public async Task Bump() { Value.F++; }
        }
        public struct Cursor<T>
        {
            public T Item;
            public Box Shared;
            public async Task Advance() { Shared.F++; }
            public async ValueTask<T> Read() { await Task.Yield(); return Item; }
        }
        public static class Inner
        {
            public static int S;
            public static async Task<int> Next(int x) { return x + 1; }
            public static async Task Nothing() { }
            public static async ValueTask<int> Twice(int x) { return x * 2; }
            public static async Task Store() { S = 1; }
            public static async Task<int> Awaits(Task<int> t) { return await t; }
            public static async Task Wait(Task t) { await t; }
            public static async Task Spin(Task t) { try { await t; } catch (System.Exception) { } while (true) { } }
            public static async Task Fail() { throw new System.InvalidOperationException("x"); }
            public static async Task<int> Positive(int x) { Contract.Requires(x > 0); return x - 1; }
            public static async Task Unwinds(Box b) { try { throw new System.InvalidOperationException("x"); } finally { b.F = 1; } }
            public static async Task<int> Caught(int x) { try { throw new System.InvalidOperationException("x"); } catch (System.InvalidOperationException) { return x; } }
            public static bool Observe() => true;
        }
        public struct EvilAwaiter : System.Runtime.CompilerServices.INotifyCompletion
        {
            public EvilAwaiter GetAwaiter() => this;
            public bool IsCompleted => true;
            public int GetResult() => 999;
            public void OnCompleted(System.Action continuation) { }
        }
        public struct Evil
        {
            public EvilAwaiter ConfigureAwait(bool flag) => default;
        }
        """;

    [TestCase("[EnforcePure] public static async Task<int> M(int x) { return x + 1; }")]
    [TestCase(
        "[EnforcePure, System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.AsyncTaskMethodBuilder<>))] public static async Task<int> M(int x) => await Inner.Next(x);"
    )]
    [TestCase(
        "[EnforcePure] public static async Task<int> M(int x) { return await Read(x); [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.AsyncValueTaskMethodBuilder<>))] static async ValueTask<int> Read(int n) => n + 1; }"
    )]
    [TestCase("[EnforcePure] public static async Task M() { }")]
    [TestCase("[EnforcePure] public static async Task<dynamic> M(object value) { await Task.CompletedTask; return value; }")]
    [TestCase("[EnforcePure] public static async Task<dynamic> M(dynamic value) { await Task.CompletedTask; return value; }")]
    [TestCase("[EnforcePure] public static async ValueTask<dynamic> M(string text) => text;")]
    [TestCase("[EnforcePure] public static async Task<dynamic> M(object x) => await Read(x); static async Task<dynamic> Read(object value) => value;")]
    [TestCase("[EnforcePure] public static async Task<byte[][]> M() { await Task.CompletedTask; return null; }")]
    [TestCase(
        "[EnforcePure] public static async Task<bool> M(int[][] rows) { var local = rows; await Task.CompletedTask; return local == rows; }"
    )]
    [TestCase("[EnforcePure] public static async ValueTask<int> M(int x) => x * 2;")]
    [TestCase(
        "[EnforcePure, System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))] public static async ValueTask<int> M(int x) => x * 2;"
    )]
    [TestCase("[EnforcePure] public static async Task<int> M(int x) { Contract.Requires(x > 0); return x - 1; }")]
    [TestCase("[EnforcePure] public static async Task<int> M(int x) { return await Inner.Next(x); }")]
    [TestCase("[EnforcePure] public static async Task<int> M(int x) { return await Inner.Next(x).ConfigureAwait(false); }")]
    [TestCase("[EnforcePure] public static async Task<int> M(int x) { var y = await Inner.Twice(x); return y + await Inner.Next(y); }")]
    [TestCase("[EnforcePure] public static async Task M() { await Inner.Nothing(); await Inner.Nothing().ConfigureAwait(true); }")]
    [TestCase("[EnforcePure] public static async Task<int> M(int x) { Contract.Requires(x > 1); return await Inner.Positive(x); }")]
    [TestCase("[EnforcePure] public async Task<int> M(int x) { return await Inner.Next(x); }")]
    [TestCase("[EnforcePure] public static async Task<int> M(int x) { return await Inner.Caught(x); }")]
    [TestCase(
        "[EnforcePure] public static async Task<int> M(int x) { try { await Inner.Fail(); } catch (System.InvalidOperationException) { } return x; }"
    )]
    [TestCase(
        "[EffectContract(SharpProofEffect.Allocates, Complete = true)] public static async Task<int> M(int x) { return await Inner.Next(x); }"
    )]
    [TestCase(
        "[EnforcePure] public static async Task M() { await Task.CompletedTask; await ValueTask.CompletedTask.ConfigureAwait(false); }"
    )]
    [TestCase("[EnforcePure] public static async Task<int> M(int x) { return await Task.FromResult(x) + await ValueTask.FromResult(1); }")]
    [TestCase("[EnforcePure] public static async Task<int> M(int x) { return await new ValueTask<int>(x).ConfigureAwait(false); }")]
    [TestCase("[EnforcePure] public static async Task<int> M(int x) => await Task.FromResult(x).ConfigureAwait(ConfigureAwaitOptions.None);")]
    [TestCase("[EnforcePure] public static async Task<int> M(int x, bool flag) => await Inner.Next(x).ConfigureAwait(flag);")]
    [TestCase("[EnforcePure] public static async Task<int> M(int x) => await (Task<int>)Task.FromResult(x);")]
    [TestCase(
        "[EnforcePure] public static async Task<int> M(int x) { var y = await Task.FromResult(x).ConfigureAwait(false); return await Inner.Next(y); }"
    )]
    [TestCase("[EnforcePure] public static void M() { _ = Inner.Next(1); }")]
    [TestCase("[EnforcePure] public static Task<int> M(int x) { return Inner.Next(x); }")]
    [TestCase("[EnforcePure] public static async Task<int> M(int x) { var t = Inner.Next(x); return await Inner.Next(x); }")]
    [TestCase("[DoesNotThrow] public static void M() { _ = Inner.Fail(); }")]
    [TestCase("[EnforcePure] public static async Task M(Counter c) { await c.Bump(); }")]
    [TestCase("[EnforcePure] public static async Task<int> M(Counter c) => await c.Step();")]
    [TestCase("[EnforcePure] public static void M(Counter c) { _ = c.Bump(); }")]
    public async Task PureAsyncBodiesAreProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static async Task M() { Inner.S = 2; }")]
    [TestCase(
        "[EnforcePure, System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.AsyncValueTaskMethodBuilder))] public static async ValueTask M() { Inner.S = 2; }"
    )]
    [TestCase(
        "[EnforcePure, System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))] public static async ValueTask M() { Inner.S = 2; }"
    )]
    [TestCase("[EnforcePure] public static async Task<dynamic> M(object value) { Inner.S = 2; return value; }")]
    [TestCase("[EnforcePure] public static async Task<dynamic> M(dynamic value) { Inner.S = 2; return value; }")]
    [TestCase("[EnforcePure] public static async Task<dynamic> M(object x) => await Read(x); static async Task<dynamic> Read(object value) { Inner.S++; return value; }")]
    [TestCase("[EnforcePure] public static async Task<byte[][]> M() { Inner.S = 2; return null; }")]
    [TestCase("[EnforcePure] public static async Task<byte[][]> M() => await Read(); static async Task<byte[][]> Read() { Inner.S++; return null; }")]
    [TestCase(
        "[EnforcePure] public static async Task<bool> M(int[][] rows) { var local = rows; await Task.CompletedTask; Inner.S = 2; return local == rows; }"
    )]
    [TestCase("[EnforcePure] public static async Task M(Box b) { if (b != null) { b.F = 1; } }")]
    [TestCase("[EnforcePure] public static async Task M() { await Inner.Store(); }")]
    [TestCase("[EnforcePure] public static async Task M() { await Inner.Nothing(); Inner.S = 3; }")]
    [TestCase("[ZeroAllocations] public static async Task M() { var o = new object(); }")]
    [TestCase("[EnforcePure] public static void M() { _ = Inner.Store(); }")]
    public async Task ObservableEffectsAreRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static async Task M(Task t) { await t; }")]
    [TestCase("[EnforcePure] public static async Task<int> M(Evil evil) => await evil.ConfigureAwait(false);")]
    [TestCase("[EnforcePure] public static async Task<int> M(int x) => await Task.FromResult(x).ConfigureAwait(Inner.Observe());")]
    [TestCase("[EnforcePure] public static async Task<dynamic> M(object value) => ((dynamic)value).Read();")]
    [TestCase("[EnforcePure] public static async Task<dynamic> M(dynamic value) => value.Read();")]
    [TestCase(
        "[EnforcePure] public static async Task<dynamic> M(string text) { var json = System.Text.Json.JsonSerializer.Deserialize<dynamic>(text, options: null); return json; }"
    )]
    [TestCase("[EnforcePure] public static async Task<dynamic> M(ValueTask<dynamic> t) => await t;")]
    [TestCase("[DoesNotThrow] public static async Task<dynamic> M(Task<dynamic> t) => await t.ConfigureAwait(false);")]
    [TestCase("[EnforcePure] public static async Task<byte[][]> M(Task<byte[][]> t) => await t;")]
    [TestCase(
        "[EnforcePure] public static async Task<int> M(Task<byte[][]> t) { var local = await t; return local.Length; }"
    )]
    [TestCase("[EnforcePure] public static async Task<byte[][]> M(System.Collections.Generic.List<byte[]> rows) => rows.ToArray();")]
    [TestCase("[EnforcePure] public static async Task M(Task t) { await t.ConfigureAwait(false); }")]
    [TestCase("[EnforcePure] public static async Task<int> M(ValueTask<int> t) { return await t; }")]
    [TestCase("[EnforcePure] public static async Task M(System.IO.Stream s) { await s.FlushAsync(); }")]
    [TestCase("[EnforcePure] public static async Task M() { await Task.Yield(); }")]
    [TestCase("[EnforcePure] public static async Task M(Task t) { await Inner.Wait(t); }")]
    [TestCase("[EnforcePure] public static async Task<int> M(Task<int> t) { return await Inner.Awaits(t).ConfigureAwait(false); }")]
    [TestCase(
        "[EnforcePure] public static async Task M(Box b, Task t) { if (b.F != 0) { return; } await Inner.Wait(t); if (b.F != 0) { b.G = 1; } }"
    )]
    [TestCase("[EnforcePure] public static async Task<int> M(int[] a) { return a[0]; }")]
    [TestCase("[EnforcePure] public static async Task M() { throw new System.InvalidOperationException(\"x\"); }")]
    [TestCase("[EnforcePure] public static async Task M() { await Inner.Fail(); }")]
    [TestCase("[EnforcePure] public static async Task M(Task t) { await t; throw new System.InvalidOperationException(\"x\"); }")]
    [TestCase("[EnforcePure] public static async Task M(System.Func<Task> f) { await f(); }")]
    [TestCase("[EnforcePure] public static async Task M() { System.Func<Task> f = async () => { Inner.S = 1; }; await f(); }")]
    [TestCase("[ZeroAllocations] public static async Task M() { }")]
    [TestCase("[ZeroAllocations] public static async Task<int> M(int x) { return await Task.FromResult(x); }")]
    [TestCase("[ZeroAllocations] public static void M() { _ = Inner.Next(1); }")]
    [TestCase("[EnforcePure] public static void M() { _ = Inner.Fail(); }")]
    [TestCase("[EnforcePure] public static void M(Task t) { _ = Inner.Wait(t); }")]
    [TestCase("[EnforcePure] public static async Task<int> M(Task<int> t) { return await Task.FromResult(t).Result; }")]
    [TestCase("[ZeroAllocations] public static async Task<int> M(int x) { return await Inner.Next(x); }")]
    [TestCase("[EffectContract(SharpProofEffect.None, Complete = true)] public static async Task M() { }")]
    [TestCase("public static async Task<int> M(int x) { Contract.Ensures(Contract.Result<Task<int>>() != null); return x; }")]
    [TestCase(
        "[EnforcePure] public static async Task M(System.Collections.Generic.IAsyncEnumerable<int> s) { await foreach (var x in s) { } }"
    )]
    [TestCase("[EnforcePure] public static async Task M(System.IAsyncDisposable d) { await using (d) { } }")]
    [TestCase("[EnforcePure] public static async Task M(System.IAsyncDisposable d) { await using var e = d; }")]
    [TestCase("[DoesNotThrow] public static async Task M(System.IAsyncDisposable d) { await using var e = d; }")]
    [TestCase(
        "[DoesNotThrow] public static async Task M(System.Collections.Generic.IAsyncEnumerable<int> s) { await foreach (var x in s) { } }"
    )]
    [TestCase("[EnforcePure] public static int M() { return Inner.Next(1).Result; }")]
    [TestCase("[EnforcePure] public static async Task M(BoxHolder c) { await c.Bump(); }")]
    [TestCase("[DoesNotThrow] public static Task M(Task t) { return Inner.Wait(t); }")]
    public async Task UnmodeledAsyncBehaviorStaysUnknown(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static async void M() { }")]
    [TestCase("[EnforcePure] public static async void M() { await Task.Yield(); }")]
    [TestCase("[DoesNotThrow] public static async void M() { }")]
    [TestCase("[DoesNotThrow] public static async void M() { throw new System.InvalidOperationException(); }")]
    [TestCase("[AllowedExceptions(typeof(System.InvalidOperationException))] public static async void M() { }")]
    public async Task AsyncVoidBodyEvidenceDoesNotProveBuilderEffects(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member, requireTotal: true);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase(
        "[EnforcePure] public async Task M(object input) { await When((dynamic)input); } private Task When(string value) => Task.CompletedTask;"
    )]
    [TestCase(
        "[DoesNotThrow] public async Task M(object input) { await When((dynamic)input); } private Task When(string value) => Task.CompletedTask;"
    )]
    public async Task DynamicHandlerAndAwaitKeepUnknownEffects(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member, requireTotal: true);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [Test]
    public async Task DynamicHandlerWithAPreconditionIsNotLowered()
    {
        using var project = await ShadowTestProject.CreateAsync(
            Types
                + """
                public sealed class C
                {
                    [EnforcePure] public async Task M(object input) { await When((dynamic)input); }
                    private async Task When(string value) { Contract.Requires(value != null); }
                }
                """
        );
        var target = project.Snapshot.Callables.Single(callable => callable.Entry.CallableId.Contains("C.M", StringComparison.Ordinal));

        Assert.That(target.Total, Is.Null);
    }

    [TestCase("await When((dynamic)input);")]
    [TestCase("await When((dynamic)input).ConfigureAwait(false);")]
    public async Task SimpleNameDynamicAwaitWithInheritedStaticPreconditionIsNotLowered(string call)
    {
        ArgumentNullException.ThrowIfNull(call);
        using var project = await ShadowTestProject.CreateAsync(
            Types
                + $$"""
                public class Base
                {
                    protected static Task When(object input) { Contract.Requires(input != null); return Task.CompletedTask; }
                }
                public sealed class C : Base
                {
                    [EnforcePure] public async Task M(object input) { {{call}} }
                    private Task When(string value) => Task.CompletedTask;
                }
                """
        );
        var target = project.Snapshot.Callables.Single(callable => callable.Entry.CallableId.Contains("C.M", StringComparison.Ordinal));

        Assert.That(target.Total, Is.Null);
    }

    [TestCase("[EnforcePure] public static async Task<dynamic> M(dynamic value) => await value.Read();")]
    [TestCase("[DoesNotThrow] public static async Task<dynamic> M(dynamic value) => await value.Read();")]
    [TestCase("[EnforcePure] public static async Task<dynamic> M(dynamic value) => await value;")]
    [TestCase("[DoesNotThrow] public static async Task<dynamic> M(dynamic value) => await value;")]
    [TestCase("[EnforcePure] public static async Task<object> M(object value) => await (dynamic)value;")]
    [TestCase("[DoesNotThrow] public static async Task<object> M(object value) => await (dynamic)value;")]
    public async Task ValueReturningDynamicAwaitKeepsUnknownEffects(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member, requireTotal: true);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase("await (dynamic)input; return Pos(seed);", true)]
    [TestCase("await (dynamic)input; seed = 0; return Pos(seed);", false)]
    [TestCase("await (dynamic)PassThrough(input, 0); return 1;", false)]
    public async Task DynamicValueAwaitPreservesPreconditionSoundness(string body, bool proven)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var project = await ShadowTestProject.CreateAsync(
            Types
                + $$"""
                public static class C
                {
                    private static int Pos(int n) { Contract.Requires(n > 0); return n; }
                    private static object PassThrough(object value, int n) { Contract.Requires(n > 0); return value; }
                    public static async Task<int> M(object input)
                    {
                        int seed = 1;
                        {{body}}
                    }
                }
                """
        );
        var callable = project.Snapshot.Callables.Single(item => item.Entry.CallableId.Contains("C.M", StringComparison.Ordinal));
        Assert.That(callable.Total, Is.Not.Null);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var entry = response.Manifest.Claims.Single(item =>
            item.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            item.Kind == WorkerClaimKind.CallPrecondition);
        var claim = response.ClaimResults.Single(item => item.ClaimId == entry.ClaimId);
        Assert.That(claim.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), claim.Reason.ToString());
    }

    [TestCase("return Pos(x);", false)]
    [TestCase("return Pos(seed);", true)]
    public async Task DynamicAwaitWithOutArgumentInvalidatesOnlyExposedStorage(string returned, bool proven)
    {
        ArgumentNullException.ThrowIfNull(returned);
        using var project = await ShadowTestProject.CreateAsync(
            Types
                + $$"""
                public interface IService { Task TryRun(string item, out int written); }
                public static class C
                {
                    private static int Pos(int n) { Contract.Requires(n > 0); return n; }
                    public static async Task<int> M(IService service, object input)
                    {
                        int seed = 1;
                        int x = 1;
                        await service.TryRun((dynamic)input, out x);
                        {{returned}}
                    }
                }
                """
        );
        var callable = project.Snapshot.Callables.Single(item => item.Entry.CallableId.Contains("C.M", StringComparison.Ordinal));
        Assert.That(callable.Total, Is.Not.Null);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var entry = response.Manifest.Claims.Single(item =>
            item.CallableId.Contains("C.M", StringComparison.Ordinal) &&
            item.Kind == WorkerClaimKind.CallPrecondition);
        var claim = response.ClaimResults.Single(item => item.ClaimId == entry.ClaimId);
        Assert.That(claim.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), claim.Reason.ToString());
    }

    [TestCase("[EnforcePure] public async Task M(object value) { dynamic command = value; await Commands.Execute(command); }")]
    [TestCase("[DoesNotThrow] public async Task M(object value) { dynamic command = value; await Commands.Execute(command); }")]
    public async Task DynamicCommandAndAwaitKeepUnknownEffects(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(
            member
                + """
                private static class Commands
                {
                    public static Task Execute(string value) => Task.CompletedTask;
                }
                """,
            requireTotal: true
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [Test]
    public async Task DiscardedDynamicCommandCanMutateStaticState()
    {
        var result = await ResultAsync(
            "[EnforcePure] public static async Task<int> M(object input) { await Commands.Execute((dynamic)input); return 1; } "
                + "private static class Commands { public static Task Execute(string item) { Inner.S++; return Task.CompletedTask; } }",
            requireTotal: true
        );
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task DynamicCommandWithAGenericPreconditionIsNotLowered()
    {
        using var project = await ShadowTestProject.CreateAsync(
            Types
                + """
                public interface ICommand<T> { }
                public static class Commands
                {
                    public static Task Execute(object value) => Task.CompletedTask;
                    public static async Task<T> Execute<T>(ICommand<T> value)
                    {
                        Contract.Requires(value != null);
                        return default;
                    }
                }
                public sealed class C
                {
                    [EnforcePure] public async Task M(object value)
                    {
                        dynamic command = value;
                        await Commands.Execute(command);
                    }
                }
                """
        );
        var target = project.Snapshot.Callables.Single(callable => callable.Entry.CallableId.Contains("C.M", StringComparison.Ordinal));

        Assert.That(target.Total, Is.Null);
    }

    [TestCase(
        "[EnforcePure] public static async Task M() { try { await Inner.Fail().ConfigureAwait(System.Threading.Tasks.ConfigureAwaitOptions.SuppressThrowing); Inner.S = 1; } catch (System.InvalidOperationException) { } }"
    )]
    [TestCase(
        "[EnforcePure] public static async Task M() { var b = new Box(); try { await Inner.Unwinds(b); } catch (System.InvalidOperationException) when (b.F == 1) { Inner.S = 5; } catch (System.InvalidOperationException) { } }"
    )]
    [TestCase("[EnforcePure] public static void M(Task t) { _ = Inner.Spin(t); Inner.S = 1; }")]
    public async Task FaultsThatTheAwaitMaySeeDifferentlyAreNotProven(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task UnwoundCalleeFaultRunsTheFilteredHandler()
    {
        const string source =
            Types
            + "public sealed class C { public static async Task M() { var b = new Box(); try { await Inner.Unwinds(b); } "
            + "catch (System.InvalidOperationException) when (b.F == 1) { Inner.S = 5; } catch (System.InvalidOperationException) { } } }";
        using var image = new MemoryStream();

        Assert.That(TestCompilation.Create("AsyncFilterRuntime", source).Emit(image).Success, Is.True);
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("AsyncFilterRuntime", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(image);
            await (Task)assembly.GetType("C")!.GetMethod("M")!.Invoke(null, null)!;
            Assert.That(assembly.GetType("Inner")!.GetField("S")!.GetValue(null), Is.EqualTo(5));
        }
        finally
        {
            context.Unload();
        }
    }

    [TestCase("[DoesNotThrow] public static async Task M() { }", "Proven")]
    [TestCase("[DoesNotThrow] public static async Task<int> M(int x) { return await Inner.Next(x); }", "Proven")]
    [TestCase("[DoesNotThrow] public static async Task<int> M() => (await Read())?.Length ?? 0; static async ValueTask<int[][]> Read() => null;", "Proven")]
    [TestCase("[DoesNotThrow] public static async Task<int> M() { var rows = await Read(); return rows.Length; } static async ValueTask<int[][]> Read() => null;", "Refuted")]
    [TestCase("[DoesNotThrow] public static async Task<int> M(int x) { return await Inner.Caught(x); }", "Proven")]
    [TestCase("[DoesNotThrow] public static async Task<int> M(int x) { return await Task.FromResult(x); }", "Proven")]
    [TestCase("[DoesNotThrow] public static async Task<int> M() => 10 / (1 + await default(ValueTask<int>));", "Proven")]
    [TestCase("[DoesNotThrow] public static async Task<int> M() => 10 / await default(ValueTask<int>);", "Refuted")]
    [TestCase("[DoesNotThrow] public static async Task<int> M() => (await new ValueTask<string>().ConfigureAwait(false))?.Length ?? 0;", "Proven")]
    [TestCase("[DoesNotThrow] public static async Task<int> M(Task<int> task) => await new ValueTask<int>(task);", "Unknown")]
    [TestCase("[DoesNotThrow] public static async Task M() { throw new System.InvalidOperationException(\"x\"); }", "Refuted")]
    [TestCase("[DoesNotThrow] public static async Task M() { await Inner.Fail(); }", "Refuted")]
    [TestCase("[DoesNotThrow] public static async ValueTask<int> M(int[] a) { return a.Length; }", "Refuted")]
    [TestCase(
        "[AllowedExceptions(typeof(System.InvalidOperationException))] public static async Task M() { throw new System.InvalidOperationException(\"x\"); }",
        "Proven"
    )]
    [TestCase("[AllowedExceptions(typeof(System.ArgumentException))] public static async Task M() { await Inner.Fail(); }", "Refuted")]
    [TestCase("[DoesNotThrow] public static async Task M(Task t) { await t; }", "Unknown")]
    [TestCase("[DoesNotThrow] public static async Task M(Task t) { await Inner.Wait(t); }", "Unknown")]
    public async Task ExceptionClaimsDescribeTheReturnedTask(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(outcome);

        var expected = Enum.Parse<WorkerClaimOutcome>(outcome);
        var result = await ResultAsync(member);

        Assert.That(result.Outcome, Is.EqualTo(expected), result.Reason.ToString());
    }

    [TestCase("public int N; [EnforcePure] public async Task M() { N++; }", "Proven")]
    [TestCase("public int N; [EnforcePure] public async ValueTask<int> M() { await ValueTask.CompletedTask; return ++N; }", "Proven")]
    [TestCase("public Box Item; [EnforcePure] public async Task M() { Item.F++; }", "Unknown")]
    [TestCase("public int N; [EnforcePure] public async void M() { N++; }", "Unknown")]
    [TestCase("public int N; [DoesNotThrow] public async void M() { await Task.CompletedTask; N++; }", "Unknown")]
    [TestCase(
        "public int N; [EnforcePure] public async Task<int> M(int x) { return await Core(x); async Task<int> Core(int y) => y + 1; }",
        "Proven"
    )]
    [TestCase(
        "public int N; [EnforcePure] public async Task<int> M(int x) { return await Core(x); async Task<int> Core(int y) { Inner.S = y; return y; } }",
        "Refuted"
    )]
    public async Task AStructRootOwnsItsReceiverButSharesTheObjectsItHolds(string member, string outcome)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(outcome);

        var result = await ResultAsync(member, requireTotal: true, structReceiver: true);

        Assert.That(result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static async Task M(Cursor<int> cursor) { await cursor.Advance(); }")]
    [TestCase("[DoesNotThrow] public static async Task<int> M(Cursor<int> cursor) => await cursor.Read();")]
    public async Task AwaitingAnOpaqueStructMemberKeepsItsUnknownEffects(string member)
    {
        var result = await ResultAsync(member, requireTotal: true);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow]", "return new Box { F = a[0] }.F;")]
    [TestCase("[EnforcePure]", "a[0]++; return new Box { F = 1 }.F;")]
    public async Task AwaitedLocalCallsDoNotHideFaultsOrWrites(string claim, string body)
    {
        var result = await ResultAsync(
            claim + " public static async Task<int> M(int[] a) { return await Read().ConfigureAwait(false); "
                + "async Task<int> Read() { await Task.Yield(); " + body + " } }",
            requireTotal: true
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow]", "return new Box { F = items[0] }.F;")]
    [TestCase("[EnforcePure]", "items[0]++; return new Box { F = 1 }.F;")]
    public async Task StableCapturedLocalBindingsDoNotImplyStableHeapStorage(string claim, string body)
    {
        var result = await ResultAsync(
            claim + " public static async Task<int> M(int[] input) { var items = input; return await Read(); "
                + "async Task<int> Read() { await Task.Yield(); " + body + " } }",
            requireTotal: true
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow]", "return new Box { F = input[position + offset] }.F;")]
    [TestCase("[EnforcePure]", "input[position + offset]++; return new Box { F = 1 }.F;")]
    public async Task CallerUpdatesBeforeAwaitDoNotHideCapturedEffects(string claim, string body)
    {
        var result = await ResultAsync(
            claim + " public static async Task<int> M(int[] input, int position) { position++; int offset = 1; return await Read(); "
                + "async Task<int> Read() { await Task.Yield(); " + body + " } }",
            requireTotal: true
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow]")]
    [TestCase("[EnforcePure]")]
    public async Task FirstAwaitCannotHideImplicitInitializationFaultsOrEffects(string claim)
    {
        var result = await ResultAsync(
            claim + " public static async Task<int> M(int key) => await Helper.Read(key); "
                + "private static class Helper { private static readonly int N = int.Parse(System.Environment.MachineName); "
                + "public static async Task<int> Read(int value) { await Task.Yield(); return N + value; } }",
            requireTotal: true
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase("Task")]
    [TestCase("ValueTask")]
    public async Task AwaitedMethodsWithAnUnrelatedInitializerStillHaveUnknownEffects(string task)
    {
        var result = await ResultAsync(
            "[EnforcePure] public static async Task<int> M(int[] a) => await Helper.Write(a); "
                + "private static class Helper { private static readonly int N = System.Environment.TickCount; public static async "
                + task + "<int> Write(int[] a) { await Task.Yield(); return ++a[0]; } }",
            requireTotal: true
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase("[DoesNotThrow]")]
    [TestCase("[EnforcePure]")]
    public async Task TupleReferenceWideningDoesNotHideAwaitEffects(string claim)
    {
        var result = await ResultAsync(
            claim + " public static async Task<(object Item, string Error)> M(Task<(Box Value, string Error)> source) => await source;",
            requireTotal: true
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static async Fixtures.Completion M() { }")]
    [TestCase("[DoesNotThrow] public static async Fixtures.Completion M() { throw new System.Exception(); }")]
    public async Task CompletionStructBuilderCallbacksKeepUnknownEffects(string member)
    {
        var types = "namespace Fixtures { " + TaskLikeCompletionStructFixture.Source + " }";
        var result = await ResultAsync(member, requireTotal: true, additionalTypes: types);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static async Work<int> M(int value) => value;")]
    [TestCase("[DoesNotThrow] public static async Work M() { }")]
    [TestCase("[ZeroAllocations] public static async Work M() { }")]
    public async Task TaskLikeClassBuilderEffectsAreConservative(string member)
    {
        var result = await ResultAsync(member, requireTotal: true, additionalTypes: TaskLikeClassFixture.Source);
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> ResultAsync(
        string member,
        bool requireTotal = false,
        bool structReceiver = false,
        string additionalTypes = ""
    )
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(additionalTypes);
        var owner = structReceiver ? "struct" : "sealed class";
        using var project = await ShadowTestProject.CreateAsync(Types + "\n" + additionalTypes + "\npublic " + owner + " C { " + member + " }\n");
        if (requireTotal)
        {
            Assert.That(
                project.Snapshot.Callables.Single(callable => callable.Entry.CallableId.Contains("C.M", StringComparison.Ordinal)).Total,
                Is.Not.Null
            );
        }
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal)
            && claim.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
