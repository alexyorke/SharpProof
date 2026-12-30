using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class AwaitClassAndVoidWorkerTests
{
    private const string SupportTypes = """
        using System.Threading.Tasks;
        using SharpProof.Attributes;
        public class BaseItem { public string Name = ""; }
        public sealed class DerivedItem : BaseItem { }
        public static class SideEffects { public static int State; }
        public partial class PartialService
        {
            public partial Task<DerivedItem> FetchAsync(int id);
            public partial Task NotifyAsync(int id);
        }
        public partial class PartialService
        {
            public partial async Task<DerivedItem> FetchAsync(int id)
            {
                await Task.Yield();
                SideEffects.State = id;
                return new DerivedItem();
            }
            public partial async Task NotifyAsync(int id)
            {
                await Task.Yield();
                SideEffects.State = id;
            }
        }
        public struct StructService
        {
            public int Value;
            public async Task<DerivedItem> LoadAsync()
            {
                await Task.Yield();
                SideEffects.State = Value;
                return new DerivedItem[,] { { new DerivedItem() } }[0, 0];
            }
            public static async Task StaticRunAsync(int x)
            {
                await Task.Yield();
                SideEffects.State = x;
                _ = new int[,] { { x } };
            }
        }
        public interface IStaticService
        {
            static async Task<DerivedItem> LoadAsync(int x)
            {
                await Task.Yield();
                SideEffects.State = x;
                return new DerivedItem[,] { { new DerivedItem() } }[0, 0];
            }
            static async Task RunAsync(int x)
            {
                await Task.Yield();
                SideEffects.State = x;
                _ = new int[,] { { x } };
            }
        }
        public static class DynamicAndJaggedService
        {
            public static async Task<DerivedItem> SendDynamicAsync(dynamic payload)
            {
                await Task.Yield();
                SideEffects.State = 1;
                return new DerivedItem();
            }
            public static async Task<DerivedItem> ProcessJaggedAsync(byte[][] chunks)
            {
                await Task.Yield();
                SideEffects.State = chunks.Length;
                return new DerivedItem[,] { { new DerivedItem() } }[0, 0];
            }
        }
        public static class InitializedHelper
        {
            private static readonly int Seed = int.Parse(System.Environment.MachineName);
            public static async Task<DerivedItem> ReadDerivedAsync(int key)
            {
                await Task.Yield();
                return new DerivedItem { Name = (Seed + key).ToString() };
            }
        }
        public struct CustomClassAwaitable
        {
            public CustomClassAwaiter GetAwaiter() => default;
        }
        public struct CustomClassAwaiter : System.Runtime.CompilerServices.INotifyCompletion
        {
            public bool IsCompleted => true;
            public DerivedItem GetResult() { SideEffects.State = 1; return new DerivedItem(); }
            public void OnCompleted(System.Action continuation) { }
        }
        public struct CustomVoidAwaitable
        {
            public CustomVoidAwaiter GetAwaiter() => default;
        }
        public struct CustomVoidAwaiter : System.Runtime.CompilerServices.INotifyCompletion
        {
            public bool IsCompleted => true;
            public void GetResult() { SideEffects.State = 1; }
            public void OnCompleted(System.Action continuation) { }
        }
        """;

    [TestCase("[EnforcePure] public static async ValueTask M() { await default(ValueTask); }")]
    [TestCase("[EnforcePure] public static async ValueTask M() { await new ValueTask(); }")]
    [TestCase("[DoesNotThrow] public static async ValueTask M() { await default(ValueTask); }")]
    [TestCase("[DoesNotThrow] public static async Task M() { await new ValueTask().ConfigureAwait(false); }")]
    public async Task DefaultAndParameterlessValueTaskAwaitsAreProvenPureAndNonThrowing(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member, requireTotal: true);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static async ValueTask M() { await default(ValueTask); SideEffects.State = 1; }")]
    [TestCase("[EnforcePure] public static async Task M() { await new ValueTask(); SideEffects.State = 1; }")]
    public async Task StaticWriteAfterDefaultValueTaskAwaitIsRefuted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member, requireTotal: true);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [TestCase("[EnforcePure] public static async Task<DerivedItem> M(PartialService s, int id) => await s.FetchAsync(id);")]
    [TestCase("[DoesNotThrow] public static async Task M(PartialService s, int id) { await s.NotifyAsync(id); }")]
    [TestCase("[EnforcePure] public static async Task<DerivedItem> M(StructService s) => await s.LoadAsync();")]
    [TestCase("[DoesNotThrow] public static async Task M(int x) { await StructService.StaticRunAsync(x); }")]
    [TestCase("[EnforcePure] public static async Task<DerivedItem> M(int x) => await IStaticService.LoadAsync(x);")]
    [TestCase("[DoesNotThrow] public static async Task M(int x) { await IStaticService.RunAsync(x); }")]
    [TestCase("[EnforcePure] public static async Task<DerivedItem> M(StructService s, bool flag) => await s.LoadAsync().ConfigureAwait(flag);")]
    [TestCase("[DoesNotThrow] public static async Task<DerivedItem> M(StructService s, bool cond) => await (cond ? s.LoadAsync() : IStaticService.LoadAsync(1));")]
    [TestCase("[EnforcePure] public static async Task<DerivedItem> M(DerivedItem item) => await DynamicAndJaggedService.SendDynamicAsync(item);")]
    [TestCase("[DoesNotThrow] public static async Task<DerivedItem> M(byte[][] chunks) => await DynamicAndJaggedService.ProcessJaggedAsync(chunks);")]
    [TestCase("[EnforcePure] public static async Task<BaseItem> M(int key) => await InitializedHelper.ReadDerivedAsync(key);")]
    [TestCase("[DoesNotThrow] public static async Task<BaseItem> M(int key) => await InitializedHelper.ReadDerivedAsync(key);")]
    [TestCase("[EnforcePure] public static async Task<DerivedItem> M(CustomClassAwaitable a) => await a;")]
    [TestCase("[DoesNotThrow] public static async Task M(CustomVoidAwaitable a) { await a; }")]
    public async Task NewlyAdmittedOpaqueAwaitsKeepEffectsAndFaultsUnknown(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var result = await ResultAsync(member, requireTotal: true);

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
    }

    [Test]
    public async Task PartialAsyncCalleeWithPreconditionIsNotLowered()
    {
        using var project = await ShadowTestProject.CreateAsync(
            SupportTypes
                + """
                public partial class Guarded
                {
                    public partial Task<DerivedItem> FetchAsync(int id);
                }
                public partial class Guarded
                {
                    public partial async Task<DerivedItem> FetchAsync(int id)
                    {
                        Contract.Requires(id > 0);
                        await Task.Yield();
                        return new DerivedItem();
                    }
                }
                public sealed class C
                {
                    [EnforcePure]
                    public static async Task<DerivedItem> M(Guarded g, int id) => await g.FetchAsync(id);
                }
                """
        );
        var target = project.Snapshot.Callables.Single(callable => callable.Entry.CallableId.Contains("C.M", StringComparison.Ordinal));

        Assert.That(target.Total, Is.Null);
    }

    private static async Task<WorkerClaimResult> ResultAsync(string member, bool requireTotal = false)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var project = await ShadowTestProject.CreateAsync(SupportTypes + "\npublic sealed class C { " + member + " }\n");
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
