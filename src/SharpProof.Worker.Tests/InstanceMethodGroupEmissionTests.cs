using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class InstanceMethodGroupEmissionTests
{
    [TestCase(false)]
    [TestCase(true)]
    public async Task ObserveImplicitInstanceConversions(bool release)
    {
        const string source = "public sealed class Receiver { public int Calls; public void Callback() { Calls++; } } " +
            "public static class Subject { public static int Evaluations; public static Receiver Current; " +
            "public static Receiver Get() { Evaluations++; return Current; } " +
            "public static System.Action Make() => Get().Callback; " +
            "public static void Discard() { System.Action unused = Get().Callback; } }";
        var compilation = TestCompilation.CreateExact("InstanceMethodGroupProbe", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("InstanceMethodGroupProbe", isCollectible: true);
        try
        {
            var assembly = runtime.LoadFromStream(image);
            var receiverType = assembly.GetType("Receiver")!;
            var receiver = Activator.CreateInstance(receiverType)!;
            var subject = assembly.GetType("Subject")!;
            var current = subject.GetField("Current")!;
            var evaluations = subject.GetField("Evaluations")!;
            var make = subject.GetMethod("Make")!;
            var discard = subject.GetMethod("Discard")!;
            current.SetValue(null, receiver);
            var first = (Action)make.Invoke(null, null)!;
            var second = (Action)make.Invoke(null, null)!;
            Assert.That(evaluations.GetValue(null), Is.EqualTo(2));
            Assert.That(receiverType.GetField("Calls")!.GetValue(receiver), Is.EqualTo(0));
            first();
            Assert.That(receiverType.GetField("Calls")!.GetValue(receiver), Is.EqualTo(1));
            current.SetValue(null, null);
            var exception = Assert.Throws<TargetInvocationException>((Action)(() => make.Invoke(null, null)))!;
            string discardResult;
            try
            {
                discard.Invoke(null, null);
                discardResult = "no exception";
            }
            catch (TargetInvocationException error)
            { discardResult = error.InnerException!.GetType().FullName!; }
            Assert.That(evaluations.GetValue(null), Is.EqualTo(4));
            await TestContext.Out.WriteLineAsync($"release={release}; reused={ReferenceEquals(first, second)}; " +
                $"null={exception.InnerException!.GetType().FullName}; discarded-null={discardResult}; " +
                $"make-il={Convert.ToHexString(make.GetMethodBody()!.GetILAsByteArray()!)}; " +
                $"discard-il={Convert.ToHexString(discard.GetMethodBody()!.GetILAsByteArray()!)}");
            Assert.That(exception.InnerException, Is.TypeOf<ArgumentException>());
            Assert.That(discardResult, Is.EqualTo(release ? "no exception" : "System.ArgumentException"));
        }
        finally { runtime.Unload(); }
    }
}
