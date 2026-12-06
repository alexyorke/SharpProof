using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Worker.Test;

// Runtime witnesses: on the tested runtime, private reflection and MemoryMarshal can change the contents and
// length of a non-interned string object. The proof probes that treat string observations as state rely on this.
[TestFixture]
public sealed class StringReflectionMutationProbeTests
{
    [Test]
    public void InstanceReflectionCanChangeTheRuntimeStringContents()
    {
        var text = new string(['a', 'b']);
        var field = typeof(string).GetField("_firstChar", BindingFlags.NonPublic | BindingFlags.Instance);
        Assert.That(field, Is.Not.Null);
        field!.SetValue(text, 'x');
        Assert.That(text, Is.EqualTo("xb"));
    }

    [TestCase(false, "character", "Xaaa")]
    [TestCase(true, "character", "Xaaa")]
    [TestCase(false, "length", "a")]
    [TestCase(true, "length", "a")]
    [TestCase(false, "span", "Xaaa")]
    [TestCase(true, "span", "Xaaa")]
    public void NonInternedCapturedStringContentCanChangeThroughACopy(bool release, string attack, string expected)
    {
        var mutation = attack switch
        {
            "character" => "typeof(string).GetField(\"_firstChar\",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(value,'X');",
            "length" => "typeof(string).GetField(\"_stringLength\",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(value,1);",
            _ => "ref char first=ref System.Runtime.InteropServices.MemoryMarshal.GetReference(value.AsSpan()); first='X';"
        };
        var source = "using System; public static class Subject { public static string Run() { string x=new string('a',4); string copy=x; " +
            "Action callback=()=>GC.KeepAlive(x); Mutate(callback); return copy; } static void Mutate(Action callback) { " +
            "var target=callback.Target!; var field=target.GetType().GetField(\"x\",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.NonPublic)!; " +
            "string value=(string)field.GetValue(target)!; " + mutation + " } }";
        var compilation = TestCompilation.CreateExact("StringMutationOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug));
        using var image = new MemoryStream();
        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("StringMutationOracle", isCollectible: true);
        try
        {
            var actual = runtime.LoadFromStream(image).GetType("Subject")!.GetMethod("Run")!.Invoke(null, null);
            Assert.That(actual, Is.EqualTo(expected));
        }
        finally { runtime.Unload(); }
    }
}
