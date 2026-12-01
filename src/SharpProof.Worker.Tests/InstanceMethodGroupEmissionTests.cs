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
    public void VirtualAndInterfaceBindingPreserveDispatchAndNullBehavior(bool release)
    {
        const string source = "public interface IReceiver { void Callback(); } " +
            "public class Base { public int Calls; public virtual void Callback() { Calls++; } } " +
            "public sealed class Receiver : Base, IReceiver { public override void Callback() { Calls += 10; } } " +
            "public static class Subject { public static int Evaluations; public static IReceiver Current; public static Base CurrentBase; public static Receiver CurrentSealed; " +
            "public static IReceiver Get() { Evaluations++; return Current; } " +
            "public static System.Action MakeInterface() => Get().Callback; " +
            "public static void DiscardInterface() { System.Action unused = Get().Callback; } " +
            "public static System.Action MakeVirtual() => CurrentBase.Callback; " +
            "public static System.Action MakeSealed() => CurrentSealed.Callback; }";
        var compilation = TestCompilation.CreateExact("VirtualMethodGroupOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("VirtualMethodGroupOracle", isCollectible: true);
        try
        {
            var assembly = runtime.LoadFromStream(image);
            var receiverType = assembly.GetType("Receiver")!;
            var receiver = Activator.CreateInstance(receiverType)!;
            var subject = assembly.GetType("Subject")!;
            var current = subject.GetField("Current")!;
            var currentBase = subject.GetField("CurrentBase")!;
            var currentSealed = subject.GetField("CurrentSealed")!;
            current.SetValue(null, receiver);
            currentBase.SetValue(null, receiver);
            currentSealed.SetValue(null, receiver);
            var fromInterface = (Action)subject.GetMethod("MakeInterface")!.Invoke(null, null)!;
            var fromVirtual = (Action)subject.GetMethod("MakeVirtual")!.Invoke(null, null)!;
            var fromSealed = (Action)subject.GetMethod("MakeSealed")!.Invoke(null, null)!;
            Assert.That((object?)fromInterface.Target, Is.SameAs(receiver));
            Assert.That((object?)fromVirtual.Target, Is.SameAs(receiver));
            Assert.That((object?)fromSealed.Target, Is.SameAs(receiver));
            Assert.That(receiverType.GetField("Calls")!.GetValue(receiver), Is.EqualTo(0));
            fromInterface();
            fromVirtual();
            fromSealed();
            Assert.That(receiverType.GetField("Calls")!.GetValue(receiver), Is.EqualTo(30));
            current.SetValue(null, null);
            currentBase.SetValue(null, null);
            currentSealed.SetValue(null, null);
            var interfaceError = Assert.Throws<TargetInvocationException>((Action)(() => subject.GetMethod("MakeInterface")!.Invoke(null, null)))!;
            var virtualError = Assert.Throws<TargetInvocationException>((Action)(() => subject.GetMethod("MakeVirtual")!.Invoke(null, null)))!;
            var sealedError = Assert.Throws<TargetInvocationException>((Action)(() => subject.GetMethod("MakeSealed")!.Invoke(null, null)))!;
            Assert.That(interfaceError.InnerException, Is.TypeOf<NullReferenceException>());
            Assert.That(virtualError.InnerException, Is.TypeOf<NullReferenceException>());
            Assert.That(sealedError.InnerException, Is.TypeOf<NullReferenceException>());
            string discarded;
            try
            { subject.GetMethod("DiscardInterface")!.Invoke(null, null); discarded = "no exception"; }
            catch (TargetInvocationException error)
            { discarded = error.InnerException!.GetType().FullName!; }
            Assert.That(discarded, Is.EqualTo(release ? "no exception" : "System.NullReferenceException"));
            Assert.That(subject.GetField("Evaluations")!.GetValue(null), Is.EqualTo(3));
        }
        finally { runtime.Unload(); }
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void InterfaceBindingCanRunAndThrowFromDynamicDispatch(bool release, bool fail)
    {
        const string source = "using System; using System.Runtime.InteropServices; " +
            "public static class Tracker { public static int Casts; public static int Bindings; public static int Calls; public static bool Fail; } " +
            "public interface IReceiver { void Callback(); } " +
            "[DynamicInterfaceCastableImplementation] public interface IReceiverImplementation : IReceiver { " +
            "void IReceiver.Callback() { Tracker.Calls++; } } " +
            "public sealed class Receiver : IDynamicInterfaceCastable { " +
            "public bool IsInterfaceImplemented(RuntimeTypeHandle type, bool throwIfNotImplemented) { Tracker.Casts++; return type.Equals(typeof(IReceiver).TypeHandle); } " +
            "public RuntimeTypeHandle GetInterfaceImplementation(RuntimeTypeHandle type) { Tracker.Bindings++; if (Tracker.Fail) throw new InvalidOperationException(); return typeof(IReceiverImplementation).TypeHandle; } } " +
            "public static class Subject { public static IReceiver Current; public static void Prepare() { Current = (IReceiver)(object)new Receiver(); } " +
            "public static System.Action Make() => Current.Callback; }";
        var compilation = TestCompilation.CreateExact("DynamicInterfaceDelegateOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("DynamicInterfaceDelegateOracle", isCollectible: true);
        try
        {
            var assembly = runtime.LoadFromStream(image);
            var subject = assembly.GetType("Subject")!;
            var tracker = assembly.GetType("Tracker")!;
            subject.GetMethod("Prepare")!.Invoke(null, null);
            tracker.GetField("Fail")!.SetValue(null, fail);
            var bindings = tracker.GetField("Bindings")!;
            if (fail)
            {
                var error = Assert.Throws<TargetInvocationException>((Action)(() => subject.GetMethod("Make")!.Invoke(null, null)))!;
                Assert.That(error.InnerException, Is.TypeOf<InvalidOperationException>());
                Assert.That(bindings.GetValue(null), Is.GreaterThan(0));
                Assert.That(tracker.GetField("Calls")!.GetValue(null), Is.EqualTo(0));
                return;
            }
            var callback = (Action)subject.GetMethod("Make")!.Invoke(null, null)!;
            Assert.That(bindings.GetValue(null), Is.GreaterThan(0));
            Assert.That(tracker.GetField("Calls")!.GetValue(null), Is.EqualTo(0));
            callback();
            Assert.That(tracker.GetField("Calls")!.GetValue(null), Is.EqualTo(1));
        }
        finally { runtime.Unload(); }
    }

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
