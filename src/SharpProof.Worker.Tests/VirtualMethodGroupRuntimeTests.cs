using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Worker.Test;

// What the emitted code does when a method group is converted to a delegate: which exception a null receiver throws,
// and whether creating the delegate runs any code of the receiver.
[TestFixture]
public sealed class VirtualMethodGroupRuntimeTests
{
    private const string Types = """
        using System;
        using System.Runtime.InteropServices;
        public interface IShape { void Area(); void Fallback() { } sealed void Fixed() { } }
        public abstract class Base { public virtual void Virtual() { } public abstract void Abstract(); public virtual void Sealed() { } }
        public class Derived : Base { public override void Virtual() { } public override void Abstract() { } public sealed override void Sealed() { } }
        public sealed class Closed : Derived { }
        public sealed class Square : IShape { public void Area() { } public void Plain() { } }
        public class Lifted { public void Area() { } public void Plain() { } }
        public sealed class Lifting : Lifted, IShape { }
        public class Open { public void Area() { } }
        public sealed class Castable : IDynamicInterfaceCastable
        {
            public static int Asked;
            public bool IsInterfaceImplemented(RuntimeTypeHandle interfaceType, bool throwIfNotImplemented) => true;
            public RuntimeTypeHandle GetInterfaceImplementation(RuntimeTypeHandle interfaceType)
            {
                Asked++;
                return typeof(IShapeImplementation).TypeHandle;
            }
            [DynamicInterfaceCastableImplementation]
            private interface IShapeImplementation : IShape { void IShape.Area() { } }
        }
        public static class Log { public static bool Ran; }
        public interface ILazy { static ILazy() { Log.Ran = true; } void Act() { } }
        public sealed class Lazy : ILazy { }
        public static class Driver
        {
            static string Run(Func<Delegate> create)
            {
                try { create(); return "none"; }
                catch (Exception e) { return e.GetType().Name; }
            }
        """;

    [TestCase("Base x = null; return Run(() => { Action a = x.Virtual; return a; });", "NullReferenceException")]
    [TestCase("Base x = null; return Run(() => { Action a = x.Abstract; return a; });", "NullReferenceException")]
    [TestCase("Derived x = null; return Run(() => { Action a = x.Virtual; return a; });", "NullReferenceException")]
    [TestCase("Closed x = null; return Run(() => { Action a = x.Sealed; return a; });", "NullReferenceException")]
    [TestCase("Base x = null; return Run(() => new Action(x.Virtual));", "NullReferenceException")]
    [TestCase("IShape x = null; return Run(() => { Action a = x.Area; return a; });", "NullReferenceException")]
    [TestCase("IShape x = null; return Run(() => { Action a = x.Fallback; return a; });", "NullReferenceException")]
    [TestCase("IShape x = null; return Run(() => { Action a = x.Fixed; return a; });", "ArgumentException")]
    [TestCase("object x = null; return Run(() => { Func<string> a = x.ToString; return a; });", "NullReferenceException")]
    // A method of the compilation that only implements an interface is converted with `ldftn`, though its metadata
    // says virtual.
    [TestCase("Square x = null; return Run(() => { Action a = x.Area; return a; });", "ArgumentException")]
    [TestCase("Square x = null; return Run(() => new Action(x.Area));", "ArgumentException")]
    [TestCase("Lifted x = null; return Run(() => { Action a = x.Area; return a; });", "ArgumentException")]
    // The same holds for such a method of another assembly, whose metadata marks it virtual.
    [TestCase("string x = null; return Run(() => new Func<string, bool>(x.Equals));", "ArgumentException")]
    [TestCase("string x = null; return Run(() => new Func<char, int>(x.IndexOf));", "ArgumentException")]
    [TestCase("Square x = null; return Run(() => { Action a = x.Plain; return a; });", "ArgumentException")]
    [TestCase("Lifted x = null; return Run(() => { Action a = x.Plain; return a; });", "ArgumentException")]
    [TestCase("Open x = null; return Run(() => { Action a = x.Area; return a; });", "ArgumentException")]
    // Creating a delegate over an interface method of a castable object asks the object which method to call.
    [TestCase("object o = new Castable(); var x = (IShape)o; Castable.Asked = 0; var thrown = Run(() => { Action a = x.Area; return a; }); return thrown + (Castable.Asked > 0 ? \" asked\" : \" silent\");", "none asked")]
    // A discarded conversion emits nothing for the delegate.
    [TestCase("Base x = null; return Run(() => { _ = (Action)x.Virtual; return null; });", "none")]
    [TestCase("object o = new Castable(); var x = (IShape)o; Castable.Asked = 0; var thrown = Run(() => { _ = (Action)x.Area; return null; }); return thrown + (Castable.Asked > 0 ? \" asked\" : \" silent\");", "none silent")]
    // A local that nothing reads: an optimized build drops the conversion, and a Debug build keeps it. The outcomes
    // are those of Debug and Release.
    [TestCase("Base x = null; return Run(() => { Action a = x.Virtual; return null; });", "NullReferenceException|none")]
    [TestCase("object o = new Castable(); var x = (IShape)o; Castable.Asked = 0; var thrown = Run(() => { Action a = x.Area; return null; }); return thrown + (Castable.Asked > 0 ? \" asked\" : \" silent\");", "none asked|none silent")]
    // Creating a delegate over a default interface method does not run the interface's static constructor.
    [TestCase("ILazy x = new Lazy(); Log.Ran = false; var thrown = Run(() => { Action a = x.Act; return a; }); return thrown + (Log.Ran ? \" ran\" : \" not-run\");", "none not-run")]
    public void DelegateCreationMatchesRuntime(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        foreach (var release in new[] { false, true })
        {
            var source = Types + " public static string M() { " + body + " } }";
            var compilation = TestCompilation.CreateExact("VirtualMethodGroupOracle", [("Subject.cs", source)]);
            compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug));
            using var image = new MemoryStream();
            var emitted = compilation.Emit(image);
            Assert.That(emitted.Success, Is.True, string.Join('\n', emitted.Diagnostics));
            image.Position = 0;
            var runtime = new AssemblyLoadContext("VirtualMethodGroupOracle", isCollectible: true);
            try
            {
                var run = runtime.LoadFromStream(image).GetType("Driver")!.GetMethod("M")!;
                Assert.That(run.Invoke(null, null), Is.EqualTo(outcome.Split('|')[release ? ^1 : 0]), release ? "Release" : "Debug");
            }
            finally { runtime.Unload(); }
        }
    }
}
