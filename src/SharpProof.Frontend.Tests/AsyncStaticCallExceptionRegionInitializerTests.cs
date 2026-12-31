using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// The storage-initializer gate shared by sync and async static calls: a
// beforefieldinit type's implicit initializer is taken at the callee's first
// storage access, including for async callees awaited or detached inside
// protected regions. Unprotected-region calls keep their existing refusal.
[TestFixture]
public sealed class AsyncStaticCallExceptionRegionInitializerTests
{
    private const string Declarations = """
        public static class Side
        {
            public static int Hits;
            public static int Touch() { Hits++; return 1; }
        }
        public static class LookupAsync
        {
            public static readonly int Seed = Side.Touch();
            public static async System.Threading.Tasks.Task<int> ReadAsync() { await System.Threading.Tasks.Task.Yield(); return Seed; }
            public static async System.Threading.Tasks.Task<int> ReadSeedFirstAsync() { var seed = Seed; await System.Threading.Tasks.Task.Yield(); return seed; }
            public static async System.Threading.Tasks.ValueTask<int> ReadValueAsync() { await System.Threading.Tasks.Task.Yield(); return Seed; }
        }
        """;

    [TestCase("async System.Threading.Tasks.Task<int> Target() { try { return await LookupAsync.ReadAsync(); } catch { return 0; } }")]
    [TestCase("async System.Threading.Tasks.Task<int> Target(bool f) { try { if (f) throw new System.Exception(); return 1; } catch { return await LookupAsync.ReadAsync(); } }")]
    [TestCase("async System.Threading.Tasks.ValueTask<int> Target() { try { return await LookupAsync.ReadValueAsync(); } catch { return 0; } }")]
    [TestCase("int Target() { try { return LookupAsync.ReadAsync().Result; } catch { return 0; } }")]
    [TestCase("async System.Threading.Tasks.Task<int> Target() { try { return await LookupAsync.ReadSeedFirstAsync(); } catch { return 0; } }")]
    public void AsyncStaticCallsInExceptionRegionsTakeTheStorageInitializer(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Declarations, admitsAsync: member.Contains("async", StringComparison.Ordinal), admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
    }

    [TestCase("async System.Threading.Tasks.Task<int> Target(int[] a) { var n = a[0]; return await LookupAsync.ReadAsync() + n; }")]
    public void AsyncStaticCallsOutsideProtectedRegionsStayRefused(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Declarations, admitsAsync: true, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }
}
