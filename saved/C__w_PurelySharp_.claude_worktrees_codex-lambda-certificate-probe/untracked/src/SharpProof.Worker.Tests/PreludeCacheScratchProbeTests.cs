using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class PreludeCacheScratchProbeTests
{
    internal const string Body = "System.Func<System.Func<int>> f = () => { static void Local() { } Local(); return () => n; }; return () => n;";

    [TestCase(false)]
    [TestCase(true)]
    public async Task RuntimeFrameAndAllocations(bool release)
    {
        var source = "public static class C { " +
            "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.NoOptimization)] " +
            "public static System.Func<int> Target(int n) { " + Body + " } }";
        var compilation = TestCompilation.Create("PreludeCacheScratch", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        Assert.That(emitted.Success, Is.True, string.Join("; ", emitted.Diagnostics));
        image.Position = 0;
        var runtime = new AssemblyLoadContext("PreludeCacheScratch", isCollectible: true);
        try
        {
            var method = runtime.LoadFromStream(image).GetType("C")!.GetMethod("Target")!;
            var target = method.CreateDelegate<Func<int, Func<int>>>();
            var sample = target(3);
            var fields = sample.Target!.GetType().GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance);
            var frame = "PRELUDE runtime release=" + release + " frame=" + sample.Target.GetType().FullName +
                " fields=" + string.Join(",", fields.Select(field => field.Name + ":" + field.FieldType.FullName));
            for (var i = 0; i < 32; i++)
            { GC.KeepAlive(target(i)); }
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var i = 0; i < 1000; i++)
            { GC.KeepAlive(target(i)); }
            var allocated = GC.GetAllocatedBytesForCurrentThread() - before;
            await WriteEvidenceAsync("runtime-" + release + ".txt", frame + "\nPRELUDE allocation release=" + release + " bytes=" + allocated + " calls=1000");
            Assert.That(sample(), Is.EqualTo(3));
        }
        finally { runtime.Unload(); }
    }

    internal static async Task WriteEvidenceAsync(string name, string contents)
    {
        var root = Environment.GetEnvironmentVariable("SHARPPROOF_REPO_ROOT")!;
        var directory = Path.Combine(root, "artifacts", "prelude-cache-probe");
        Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(Path.Combine(directory, name), contents, TestContext.CurrentContext.CancellationToken);
    }
}

internal sealed partial class NativeResourceContractTests
{
    [TestCase(4, 88)]
    [TestCase(4, 96)]
    [TestCase(4, 160)]
    [TestCase(6, 88)]
    [TestCase(6, 96)]
    public async Task PreludeCacheResourceScratch(int metric, int bound)
    {
        var source = "using SharpProof.Attributes; public static class C { " +
            $"[ResourceUpperBound((ResourceMetric){metric},{bound})] public static System.Func<int> Target(int n) {{ " +
            PreludeCacheScratchProbeTests.Body + " } }";
        var target = Read(CreateArtifact(source, reviewedRuntime: true, x64: true));
        var results = await NativeEffectClaims.VerifyAsync(target, CallableEntryFeasibility.Feasible, new WorkerBudgets(), TestContext.CurrentContext.CancellationToken);
        Assert.That(results, Has.Length.EqualTo(1));
        var result = results.Single();
        await PreludeCacheScratchProbeTests.WriteEvidenceAsync("proof-" + metric + "-" + bound + ".txt", "PRELUDE proof metric=" + metric + " bound=" + bound + " outcome=" + result.Outcome +
            " reason=" + result.Reason + " inferred=" + result.ResourceBound?.InferredUpperBound +
            " observed=" + result.ResourceBound?.ObservedLowerBound + " unknown=" + result.ResourceBound?.UnknownReason +
            " preparation=" + target.ResourceUnknownReason);
    }
}
