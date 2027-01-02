using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class AwaitClassAndVoidLoweringTests
{
    private const string SharedTypes = """
        public class BaseItem { public string Name = ""; }
        public sealed class DerivedItem : BaseItem { }
        public struct BoxStruct
        {
            public int Count;
            public async System.Threading.Tasks.Task<DerivedItem> LoadUnexpanded()
            {
                await System.Threading.Tasks.Task.Yield();
                return new DerivedItem[,] { { new DerivedItem() } }[0, 0];
            }
            public async System.Threading.Tasks.Task RunUnexpanded()
            {
                await System.Threading.Tasks.Task.Yield();
                _ = new int[,] { { Count } };
            }
            public static async System.Threading.Tasks.Task<DerivedItem> StaticLoad(int x)
            {
                await System.Threading.Tasks.Task.Yield();
                return new DerivedItem[,] { { new DerivedItem() } }[0, 0];
            }
            public static async System.Threading.Tasks.Task StaticRun(int x)
            {
                await System.Threading.Tasks.Task.Yield();
                _ = new int[,] { { x } };
            }
            [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))]
            public async System.Threading.Tasks.ValueTask<DerivedItem> PooledLoad()
            {
                await System.Threading.Tasks.Task.Yield();
                return new DerivedItem();
            }
            [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))]
            public static async System.Threading.Tasks.ValueTask StaticPooledRun()
            {
                await System.Threading.Tasks.Task.Yield();
            }
        }
        public struct InitializedStruct
        {
            public static readonly int Seed;
            static InitializedStruct() { Seed = System.Environment.TickCount; }
            public async System.Threading.Tasks.Task<DerivedItem> LoadAsync()
            {
                await System.Threading.Tasks.Task.Yield();
                return new DerivedItem[,] { { new DerivedItem() } }[0, 0];
            }
            public async System.Threading.Tasks.Task RunAsync()
            {
                await System.Threading.Tasks.Task.Yield();
                _ = new int[,] { { Seed } };
            }
        }
        public interface IStaticAsync
        {
            static async System.Threading.Tasks.Task<DerivedItem> LoadAsync(int x)
            {
                await System.Threading.Tasks.Task.Yield();
                return new DerivedItem[,] { { new DerivedItem() } }[0, 0];
            }
            static async System.Threading.Tasks.Task RunAsync(int x)
            {
                await System.Threading.Tasks.Task.Yield();
                _ = new int[,] { { x } };
            }
            static async System.Threading.Tasks.ValueTask<DerivedItem> LoadValueAsync(int x)
            {
                await System.Threading.Tasks.Task.Yield();
                return new DerivedItem[,] { { new DerivedItem() } }[0, 0];
            }
            static async System.Threading.Tasks.ValueTask RunValueAsync(int x)
            {
                await System.Threading.Tasks.Task.Yield();
                _ = new int[,] { { x } };
            }
        }
        public partial class PartialClient
        {
            public partial System.Threading.Tasks.Task<DerivedItem> FetchAsync(int id);
            public partial System.Threading.Tasks.Task NotifyAsync(int id);
            public partial System.Threading.Tasks.ValueTask<DerivedItem> FetchValueAsync(int id);
            public partial System.Threading.Tasks.ValueTask NotifyValueAsync(int id);
        }
        public partial class PartialClient
        {
            public partial async System.Threading.Tasks.Task<DerivedItem> FetchAsync(int id)
            {
                await System.Threading.Tasks.Task.Yield();
                return new DerivedItem();
            }
            public partial async System.Threading.Tasks.Task NotifyAsync(int id)
            {
                await System.Threading.Tasks.Task.Yield();
            }
            public partial async System.Threading.Tasks.ValueTask<DerivedItem> FetchValueAsync(int id)
            {
                await System.Threading.Tasks.Task.Yield();
                return new DerivedItem();
            }
            public partial async System.Threading.Tasks.ValueTask NotifyValueAsync(int id)
            {
                await System.Threading.Tasks.Task.Yield();
            }
        }
        public static class DynamicAndJaggedHelper
        {
            public static async System.Threading.Tasks.Task<DerivedItem> SendDynamicAsync(dynamic payload)
            {
                await System.Threading.Tasks.Task.Yield();
                return new DerivedItem();
            }
            public static async System.Threading.Tasks.Task NotifyDynamicAsync(dynamic payload)
            {
                await System.Threading.Tasks.Task.Yield();
            }
            public static async System.Threading.Tasks.Task<DerivedItem> ProcessJaggedAsync(byte[][] chunks)
            {
                await System.Threading.Tasks.Task.Yield();
                return new DerivedItem[,] { { new DerivedItem() } }[0, 0];
            }
            public static async System.Threading.Tasks.Task NotifyJaggedAsync(byte[][] chunks)
            {
                await System.Threading.Tasks.Task.Yield();
                _ = new int[,] { { chunks.Length } };
            }
        }
        public struct CustomClassAwaitable
        {
            public CustomClassAwaiter GetAwaiter() => default;
        }
        public struct CustomClassAwaiter : System.Runtime.CompilerServices.INotifyCompletion
        {
            public bool IsCompleted => true;
            public DerivedItem GetResult() => new DerivedItem();
            public void OnCompleted(System.Action continuation) { }
        }
        public struct CustomVoidAwaitable
        {
            public CustomVoidAwaiter GetAwaiter() => default;
        }
        public struct CustomVoidAwaiter : System.Runtime.CompilerServices.INotifyCompletion
        {
            public bool IsCompleted => true;
            public void GetResult() { }
            public void OnCompleted(System.Action continuation) { }
        }
        """;

    [TestCase("async System.Threading.Tasks.Task Target() { await default(System.Threading.Tasks.ValueTask); }")]
    [TestCase("async System.Threading.Tasks.Task Target() { await new System.Threading.Tasks.ValueTask(); }")]
    [TestCase("async System.Threading.Tasks.ValueTask Target() { await default(System.Threading.Tasks.ValueTask).ConfigureAwait(false); }")]
    [TestCase("async System.Threading.Tasks.ValueTask Target() { await new System.Threading.Tasks.ValueTask().ConfigureAwait(false); }")]
    public void CompletedDefaultAndParameterlessValueTaskAwaitsEmitNoAwaitCall(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsAsync: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(OpaqueMembers(subject, lowering), Has.None.EqualTo("await"));
    }

    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(PartialClient c, int id) => await c.FetchAsync(id);")]
    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(PartialClient c, int id) => await c.FetchAsync(id).ConfigureAwait(false);")]
    [TestCase("async System.Threading.Tasks.Task Target(PartialClient c, int id) { await c.NotifyAsync(id); }")]
    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(PartialClient c, int id) => await c.FetchValueAsync(id);")]
    [TestCase("async System.Threading.Tasks.Task Target(PartialClient c, int id) { await c.NotifyValueAsync(id); }")]
    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(PartialClient c, int id, bool flag) => await c.FetchAsync(id).ConfigureAwait(flag);")]
    public void PartialAsyncSourceMethodsLowerWithOpaqueCallAndAwait(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, SharedTypes, admitsAsync: true, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(OpaqueMembers(subject, lowering), Does.Contain("await"));
    }

    [Test]
    public void PartialAsyncMethodWithPreconditionIsDeclined()
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<DerivedItem> Target(GuardedClient c, int id) => await c.FetchAsync(id);",
            SharedTypes
                + """
                public partial class GuardedClient
                {
                    public partial System.Threading.Tasks.Task<DerivedItem> FetchAsync(int id);
                }
                public partial class GuardedClient
                {
                    public partial async System.Threading.Tasks.Task<DerivedItem> FetchAsync(int id)
                    {
                        SharpProof.Attributes.Contract.Requires(id > 0);
                        await System.Threading.Tasks.Task.Yield();
                        return new DerivedItem();
                    }
                }
                """,
            admitsAsync: true,
            admitsUnknownCalls: true
        );

        var lowering = SharpProof.Compiler.Semantics.TotalBodyLowering.Lower(
            (Microsoft.CodeAnalysis.CSharp.CSharpCompilation)subject.Compilation,
            subject.Graph,
            subject.Context,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        Assert.That(lowering.IsExact, Is.False);
    }

    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(BoxStruct s) => await s.LoadUnexpanded();", true)]
    [TestCase("async System.Threading.Tasks.Task Target(BoxStruct s) { await s.RunUnexpanded(); }", true)]
    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(int x) => await BoxStruct.StaticLoad(x);", false)]
    [TestCase("async System.Threading.Tasks.Task Target(int x) { await BoxStruct.StaticRun(x); }", false)]
    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(BoxStruct s) => await s.PooledLoad();", true)]
    [TestCase("async System.Threading.Tasks.Task Target() { await BoxStruct.StaticPooledRun(); }", false)]
    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(InitializedStruct s) => await s.LoadAsync();", false)]
    [TestCase("async System.Threading.Tasks.Task Target(InitializedStruct s) { await s.RunAsync(); }", false)]
    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(int x) => await IStaticAsync.LoadAsync(x);", false)]
    [TestCase("async System.Threading.Tasks.Task Target(int x) { await IStaticAsync.RunAsync(x); }", false)]
    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(int x) => await IStaticAsync.LoadValueAsync(x);", false)]
    [TestCase("async System.Threading.Tasks.Task Target(int x) { await IStaticAsync.RunValueAsync(x); }", false)]
    public void StructAndStaticInterfaceAsyncCalleesLowerWithOpaqueCallAndAwait(string member, bool checksReceiverUntouched)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, SharedTypes, admitsAsync: true, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(OpaqueMembers(subject, lowering), Does.Contain("await"));
        if (checksReceiverUntouched)
        {
            var storage = subject.Context.Parameters.Single().Current;
            var havocs = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrHavocInstruction>();
            Assert.That(havocs.Any(instruction => instruction.Variables.Contains(storage)), Is.False);
        }
    }

    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(bool flag) => await LoadAsync().ConfigureAwait(flag);")]
    [TestCase("async System.Threading.Tasks.Task Target(bool flag) { await RunAsync().ConfigureAwait(flag); }")]
    [TestCase(
        "async System.Threading.Tasks.Task<DerivedItem> Target() => await LoadAsync().ConfigureAwait(System.Threading.Tasks.ConfigureAwaitOptions.None);"
    )]
    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(bool cond) => await (cond ? LoadAsync() : LoadOtherAsync());")]
    [TestCase("async System.Threading.Tasks.Task Target(bool cond) { await (cond ? RunAsync() : RunOtherAsync()); }")]
    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(System.Threading.Tasks.Task<DerivedItem>? cached) => await (cached ?? LoadAsync());")]
    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target() { var t = LoadAsync(); return await t; }")]
    [TestCase("async System.Threading.Tasks.Task Target() { var t = RunAsync(); await t; }")]
    [TestCase("async System.Threading.Tasks.Task Target() { await System.Threading.Tasks.Task.WhenAll(RunAsync(), RunOtherAsync()); }")]
    [TestCase("async System.Threading.Tasks.Task<DerivedItem[]> Target() => await System.Threading.Tasks.Task.WhenAll(LoadAsync(), LoadOtherAsync());")]
    public void DetachedUnexpandedTaskCallsLowerBeforeAwait(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        const string helpers =
            "static async System.Threading.Tasks.Task<DerivedItem> LoadAsync() { await System.Threading.Tasks.Task.Yield(); return new DerivedItem[,] { { new DerivedItem() } }[0, 0]; } "
            + "static async System.Threading.Tasks.Task<DerivedItem> LoadOtherAsync() { await System.Threading.Tasks.Task.Yield(); return new DerivedItem[,] { { new DerivedItem() } }[0, 0]; } "
            + "static async System.Threading.Tasks.Task RunAsync() { await System.Threading.Tasks.Task.Yield(); _ = new int[,] { { 1 } }; } "
            + "static async System.Threading.Tasks.Task RunOtherAsync() { await System.Threading.Tasks.Task.Yield(); _ = new int[,] { { 2 } }; }";
        using var subject = TypedProgramSubject.Create(member + " " + helpers, SharedTypes, admitsAsync: true, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(OpaqueMembers(subject, lowering), Does.Contain("await"));
    }

    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(DerivedItem item) => await DynamicAndJaggedHelper.SendDynamicAsync(item);", true)]
    [TestCase("async System.Threading.Tasks.Task Target(object item) { await DynamicAndJaggedHelper.NotifyDynamicAsync(item); }", true)]
    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(string item) => await DynamicAndJaggedHelper.SendDynamicAsync(item);", true)]
    [TestCase("async System.Threading.Tasks.Task Target() { await DynamicAndJaggedHelper.NotifyDynamicAsync(null); }", true)]
    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(int value) => await DynamicAndJaggedHelper.SendDynamicAsync(value);", false)]
    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(byte[][] chunks) => await DynamicAndJaggedHelper.ProcessJaggedAsync(chunks);", true)]
    [TestCase("async System.Threading.Tasks.Task Target(byte[][] chunks) { await DynamicAndJaggedHelper.NotifyJaggedAsync(chunks); }", true)]
    public void DynamicReferenceAndJaggedArrayAsyncParametersLowerSoundly(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, SharedTypes, admitsAsync: true, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.EqualTo(admitted), lowering.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(OpaqueMembers(subject, lowering), Does.Contain("await"));
        }
    }

    [TestCase(
        "public interface IWork { System.Threading.Tasks.Task<DerivedItem> LoadAsync(DerivedItem[] items); } "
            + "public sealed class Impl : IWork { async System.Threading.Tasks.Task<DerivedItem> IWork.LoadAsync(DerivedItem[] items) { return await Core(); "
            + "async System.Threading.Tasks.Task<DerivedItem> Core() { await System.Threading.Tasks.Task.Yield(); return new DerivedItem[,] { { items[0] } }[0, 0]; } } }",
        "Impl",
        true
    )]
    [TestCase(
        "public interface IWork { System.Threading.Tasks.Task RunAsync(DerivedItem[] items); } "
            + "public sealed class Impl : IWork { async System.Threading.Tasks.Task IWork.RunAsync(DerivedItem[] items) { await Core(); "
            + "async System.Threading.Tasks.Task Core() { await System.Threading.Tasks.Task.Yield(); _ = new DerivedItem[,] { { items[0] } }; } } }",
        "Impl",
        true
    )]
    [TestCase(
        "public struct Runner { public async System.Threading.Tasks.Task<DerivedItem> LoadAsync(DerivedItem[] items) { return await Core(); "
            + "async System.Threading.Tasks.Task<DerivedItem> Core() { await System.Threading.Tasks.Task.Yield(); return new DerivedItem[,] { { items[0] } }[0, 0]; } } }",
        "Runner",
        true
    )]
    [TestCase(
        "public struct Runner { public async System.Threading.Tasks.Task<DerivedItem> LoadAsync(DerivedItem[] items) { return await Core(); "
            + "async System.Threading.Tasks.Task<DerivedItem> Core() { await System.Threading.Tasks.Task.Yield(); items = null!; return new DerivedItem[,] { { new DerivedItem() } }[0, 0]; } } }",
        "Runner",
        true
    )]
    [TestCase(
        "public sealed class PooledOwner { public async System.Threading.Tasks.Task<DerivedItem> LoadAsync() { return await Core(); "
            + "[System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))] "
            + "static async System.Threading.Tasks.ValueTask<DerivedItem> Core() { await System.Threading.Tasks.Task.Yield(); return new DerivedItem[,] { { new DerivedItem() } }[0, 0]; } } }",
        "PooledOwner",
        true
    )]
    [TestCase(
        "public sealed class PooledOwner { public async System.Threading.Tasks.Task RunAsync() { await Core(); "
            + "[System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder))] "
            + "static async System.Threading.Tasks.ValueTask Core() { await System.Threading.Tasks.Task.Yield(); _ = new int[,] { { 1 } }; } } }",
        "PooledOwner",
        true
    )]
    public async Task ExplicitInterfaceStructAndPooledAsyncLocalFunctionsLowerSoundly(string source, string typeName, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(typeName);

        var token = TestContext.CurrentContext.CancellationToken;
        using var subject = TypedProgramSubject.Create("int Target() => 0;", SharedTypes + "\n" + source);
        var method = subject
            .Compilation.GetTypeByMetadataName(typeName)!
            .GetMembers()
            .OfType<IMethodSymbol>()
            .Single(static candidate => candidate.IsAsync);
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

        Assert.That(lowering.IsExact, Is.EqualTo(admitted), lowering.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(OpaqueMembers(subject, lowering), Does.Contain("await"));
        }
    }

    [TestCase("async System.Threading.Tasks.Task<BaseItem> Target(int key) => await Helper.ReadDerivedAsync(key);")]
    [TestCase("async System.Threading.Tasks.Task<BaseItem> Target(int key) => (BaseItem)(await Helper.ReadDerivedAsync(key));")]
    [TestCase("async System.Threading.Tasks.Task<bool> Target(int key) => !await Helper.CheckAsync(key);")]
    [TestCase("async System.Threading.Tasks.Task<bool> Target(int key) => await Helper.ReadDerivedAsync(key) == null;")]
    [TestCase("async System.Threading.Tasks.Task<bool> Target(int key) => await Helper.ReadDerivedAsync(key) is null;")]
    [TestCase("async System.Threading.Tasks.Task<bool> Target(int key) => await Helper.ReadDerivedAsync(key) is DerivedItem;")]
    [TestCase("async System.Threading.Tasks.Task<bool> Target(int key) => await Helper.ReadDerivedAsync(key) is { Name: \"ok\" };")]
    [TestCase("async System.Threading.Tasks.Task<string> Target(int key) => (await Helper.ReadDerivedAsync(key)).Name;")]
    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(int key) => await Helper.PartialReadAsync(key);")]
    public void WrappedLeadingAwaitedCallsIncludeImplicitTypeInitialization(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            SharedTypes
                + """
                public static partial class Helper
                {
                    private static readonly int Seed = System.Environment.TickCount;
                    public static async System.Threading.Tasks.Task<DerivedItem> ReadDerivedAsync(int key)
                    {
                        await System.Threading.Tasks.Task.Yield();
                        return new DerivedItem { Name = (Seed + key).ToString() };
                    }
                    public static async System.Threading.Tasks.Task<bool> CheckAsync(int key)
                    {
                        await System.Threading.Tasks.Task.Yield();
                        return Seed == key;
                    }
                    public static partial System.Threading.Tasks.Task<DerivedItem> PartialReadAsync(int key);
                }
                public static partial class Helper
                {
                    public static partial async System.Threading.Tasks.Task<DerivedItem> PartialReadAsync(int key)
                    {
                        await System.Threading.Tasks.Task.Yield();
                        return new DerivedItem { Name = (Seed + key).ToString() };
                    }
                }
                """,
            admitsAsync: true,
            admitsUnknownCalls: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(OpaqueMembers(subject, lowering), Does.Contain("await"));
        Assert.That(lowering.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowering.SourceInitializationEffectsComplete, Is.False);
    }

    [TestCase("static async System.Threading.Tasks.Task<DerivedItem> Core() { await System.Threading.Tasks.Task.Yield(); return new DerivedItem(); } return await Core();", true)]
    [TestCase("static int Local(int x) => x + 1; return new DerivedItem { Name = Local(1).ToString() };", true)]
    [TestCase("static async System.Threading.Tasks.Task<DerivedItem> Core() { await System.Threading.Tasks.Task.Yield(); return new DerivedItem { Name = Seed.ToString() }; } return await Core();", false)]
    public void BeforeFieldInitStaticFreeCheckCoversStaticAndAsyncLocalHelpers(string helperBody, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(helperBody);

        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<DerivedItem> Target(int[] a) { a[0]++; return await Helper.LoadAsync(); }",
            SharedTypes
                + "public static class Helper { private static readonly int Seed = System.Environment.TickCount; "
                + "public static async System.Threading.Tasks.Task<DerivedItem> LoadAsync() { await System.Threading.Tasks.Task.Yield(); "
                + helperBody
                + " } }",
            admitsAsync: true,
            admitsUnknownCalls: true
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.EqualTo(admitted), lowering.Classification.Abstention.ToString());
    }

    [TestCase("async System.Threading.Tasks.Task<DerivedItem> Target(CustomClassAwaitable a) => await a;")]
    [TestCase("async System.Threading.Tasks.Task Target(CustomVoidAwaitable a) { await a; }")]
    public void CustomAwaitablesReturningClassOrVoidLowerWithUnknownAwait(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, SharedTypes, admitsAsync: true, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(OpaqueMembers(subject, lowering), Does.Contain("await"));
    }

    [TestCase("async System.Threading.Tasks.Task<int> Target(int x) => await System.Threading.Tasks.Task.FromResult(x).ConfigureAwait(System.Threading.Tasks.ConfigureAwaitOptions.None);")]
    [TestCase("async System.Threading.Tasks.Task<int> Target(int x) => await Inner.Next(x).ConfigureAwait(System.Threading.Tasks.ConfigureAwaitOptions.None);")]
    [TestCase("async System.Threading.Tasks.Task<int> Target(int x, bool flag) => await Inner.Next(x).ConfigureAwait(flag);")]
    [TestCase("async System.Threading.Tasks.Task<int> Target(int x) => await Inner.Next(x).ConfigureAwait(System.Threading.Tasks.ConfigureAwaitOptions.ContinueOnCapturedContext);")]
    [TestCase("async System.Threading.Tasks.Task<int> Target(int x) => await (System.Threading.Tasks.Task<int>)System.Threading.Tasks.Task.FromResult(x);")]
    [TestCase("async System.Threading.Tasks.Task<int> Target(bool flag) => await default(System.Threading.Tasks.ValueTask<int>).ConfigureAwait(flag);")]
    [TestCase("async System.Threading.Tasks.Task Target() { await System.Threading.Tasks.Task.CompletedTask.ConfigureAwait(System.Threading.Tasks.ConfigureAwaitOptions.None); }")]
    public void FrameworkConfigureAwaitAndTransparentConversionsLowerWithoutAwait(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, ConfigureAwaitHelpers, admitsAsync: true, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(OpaqueMembers(subject, lowering), Has.None.EqualTo("await"));
    }

    [TestCase("async System.Threading.Tasks.Task<int> Target(Evil evil) => await evil.ConfigureAwait(false);")]
    [TestCase("async System.Threading.Tasks.Task<int> Target(int x) => await System.Threading.Tasks.Task.FromResult(x).ConfigureAwait(Inner.Observe());")]
    [TestCase("async System.Threading.Tasks.Task<int> Target(int x, System.Threading.Tasks.ConfigureAwaitOptions opts) => await Inner.Next(x).ConfigureAwait(opts);")]
    [TestCase("async System.Threading.Tasks.Task<int> Target(int x) => await System.Threading.Tasks.Task.FromResult(x).ConfigureAwait(System.Threading.Tasks.ConfigureAwaitOptions.SuppressThrowing);")]
    [TestCase("async System.Threading.Tasks.Task<int> Target() => await new System.Threading.Tasks.ValueTask<int>(default(System.Threading.Tasks.Task<int>));")]
    public void NonFrameworkOrEffectfulConfigureAwaitShapesKeepUnknownAwait(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, ConfigureAwaitHelpers, admitsAsync: true, admitsUnknownCalls: true);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(OpaqueMembers(subject, lowering), Does.Contain("await"));
    }

    private const string ConfigureAwaitHelpers = """
        public static class Inner
        {
            public static async System.Threading.Tasks.Task<int> Next(int x) { return x + 1; }
            public static bool Observe() { return true; }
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
