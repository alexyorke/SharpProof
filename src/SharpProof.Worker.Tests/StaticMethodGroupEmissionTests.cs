using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class StaticMethodGroupEmissionTests
{
    [TestCase(false)]
    [TestCase(true)]
    public void CallbackCanMutateLambdaCaptureBesideStaticLocal(bool release)
    {
        const string source = "public static class Subject { " +
            "public static int M(int value, System.Action<System.Action, System.Action> attack) { " +
            "int x = value; System.Action captured = () => System.GC.KeepAlive(x); " +
            "static void Local() { } attack(captured, Local); return x; } }";
        var compilation = TestCompilation.CreateExact("StaticLocalCaptureOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(
            release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("StaticLocalCaptureOracle", isCollectible: true);
        try
        {
            var assembly = runtime.LoadFromStream(image);
            var method = assembly.GetType("Subject")!.GetMethod("M")!;
            var call = method.CreateDelegate<Func<int, Action<Action, Action>, int>>();
            var value = call(5, static (captured, _) =>
            {
                var target = captured.Target!;
                var fields = target.GetType().GetFields(System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                fields.Single(static field => field.FieldType == typeof(int)).SetValue(target, 7);
            });
            Assert.That(value, Is.EqualTo(7));
        }
        finally { runtime.Unload(); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CallbackCanReplaceLambdaReferenceCaptureBesideStaticLocal(bool release)
    {
        const string source = "public static class Subject { " +
            "public static object M(object value, System.Action<System.Action, System.Action> attack) { " +
            "object x = value; System.Action captured = () => System.GC.KeepAlive(x); " +
            "static void Local() { } attack(captured, Local); return x; } }";
        var compilation = TestCompilation.CreateExact("StaticLocalReferenceCaptureOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(
            release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("StaticLocalReferenceCaptureOracle", isCollectible: true);
        try
        {
            var assembly = runtime.LoadFromStream(image);
            var method = assembly.GetType("Subject")!.GetMethod("M")!;
            var call = method.CreateDelegate<Func<object, Action<Action, Action>, object>>();
            var original = new object();
            var replacement = new object();
            var value = call(original, (captured, _) =>
            {
                var target = captured.Target!;
                var fields = target.GetType().GetFields(System.Reflection.BindingFlags.Instance |
                    System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.NonPublic);
                fields.Single(static field => field.FieldType == typeof(object)).SetValue(target, replacement);
            });
            Assert.That(value, Is.SameAs(replacement));
        }
        finally { runtime.Unload(); }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void StaticLocalBindingDoesNotRunTheBody(bool release)
    {
        const string source = "public static class Tracker { public static int Calls; } " +
            "public static class Subject { public static System.Action Make() { " +
            "static void Local() { Tracker.Calls++; } return Local; } }";
        var compilation = TestCompilation.CreateExact("StaticLocalMethodGroupOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(
            release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("StaticLocalMethodGroupOracle", isCollectible: true);
        try
        {
            var assembly = runtime.LoadFromStream(image);
            var calls = assembly.GetType("Tracker")!.GetField("Calls")!;
            var make = assembly.GetType("Subject")!.GetMethod("Make")!;
            var value = (Action)make.Invoke(null, null)!;
            Assert.That(calls.GetValue(null), Is.EqualTo(0));
            value();
            Assert.That(calls.GetValue(null), Is.EqualTo(1));
        }
        finally { runtime.Unload(); }
    }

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

    [TestCase(false)]
    [TestCase(true)]
    public void ClosedGenericConversionDoesNotInitializeItsTypeArgumentsOrInvokeTheTarget(bool release)
    {
        const string source = "public static class Tracker { public static int Calls; public static int Enclosing; public static int Argument; } " +
            "public class Outer<T> { static Outer() { Tracker.Enclosing++; } public delegate int D<U>(); } " +
            "public class Argument { static Argument() { Tracker.Argument++; } } " +
            "public static class TargetType { public static int Callback() { Tracker.Calls++; return 17; } } " +
            "public static class Subject { public static Outer<Argument>.D<string> Make() => TargetType.Callback; }";
        var compilation = TestCompilation.CreateExact("ClosedGenericMethodGroupOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(
            release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("ClosedGenericMethodGroupOracle", isCollectible: true);
        try
        {
            var assembly = runtime.LoadFromStream(image);
            var tracker = assembly.GetType("Tracker")!;
            var calls = tracker.GetField("Calls")!;
            var enclosing = tracker.GetField("Enclosing")!;
            var argument = tracker.GetField("Argument")!;
            var make = assembly.GetType("Subject")!.GetMethod("Make")!;
            var value = (Delegate)make.Invoke(null, null)!;
            Assert.That(calls.GetValue(null), Is.EqualTo(0));
            Assert.That(enclosing.GetValue(null), Is.EqualTo(0));
            Assert.That(argument.GetValue(null), Is.EqualTo(0));
            Assert.That(value.DynamicInvoke(), Is.EqualTo(17));
            Assert.That(calls.GetValue(null), Is.EqualTo(1));
            Assert.That(enclosing.GetValue(null), Is.EqualTo(0));
            Assert.That(argument.GetValue(null), Is.EqualTo(0));
        }
        finally { runtime.Unload(); }
    }
}
