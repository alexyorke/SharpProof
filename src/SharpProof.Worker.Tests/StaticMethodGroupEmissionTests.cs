using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class StaticMethodGroupEmissionTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task ConversionDoesNotInvokeTheTargetInEitherCompilerConfiguration(bool release)
    {
        const string source = "public static class Tracker { public static int Calls; public static int Initializations; } " +
            "public static class TargetType { static TargetType() { Tracker.Initializations++; } " +
            "public static void Callback() { Tracker.Calls++; } } " +
            "public static class Subject { public static System.Action Make() => TargetType.Callback; }";
        var compilation = TestCompilation.CreateExact("StaticMethodGroupOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(
            release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("StaticMethodGroupOracle", isCollectible: true);
        try
        {
            var assembly = runtime.LoadFromStream(image);
            var tracker = assembly.GetType("Tracker")!;
            var calls = tracker.GetField("Calls")!;
            var initializations = tracker.GetField("Initializations")!;
            var make = assembly.GetType("Subject")!.GetMethod("Make")!;
            var first = (Action)make.Invoke(null, null)!;
            var second = (Action)make.Invoke(null, null)!;
            Assert.That(calls.GetValue(null), Is.EqualTo(0));
            var initializedAtCreation = (int)initializations.GetValue(null)!;
            first();
            Assert.That(calls.GetValue(null), Is.EqualTo(1));
            Assert.That(initializations.GetValue(null), Is.EqualTo(1));
            await TestContext.Out.WriteLineAsync($"release={release}; reused={ReferenceEquals(first, second)}; " +
                $"initialized-at-creation={initializedAtCreation}; IL={Convert.ToHexString(make.GetMethodBody()!.GetILAsByteArray()!)}");
        }
        finally { runtime.Unload(); }
    }
}
