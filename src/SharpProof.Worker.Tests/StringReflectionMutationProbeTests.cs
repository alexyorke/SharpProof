using System.Reflection;
using System.Runtime;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Worker.Test;

[TestFixture, NonParallelizable]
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
            "character" =>
                "typeof(string).GetField(\"_firstChar\",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(value,'X');",
            "length" =>
                "typeof(string).GetField(\"_stringLength\",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(value,1);",
            _ => "ref char first=ref System.Runtime.InteropServices.MemoryMarshal.GetReference(value.AsSpan()); first='X';",
        };
        var source =
            "using System; public static class Subject { public static string Run() { string x=new string('a',4); string copy=x; "
            + "Action callback=()=>GC.KeepAlive(x); Mutate(callback); return copy; } static void Mutate(Action callback) { "
            + "var target=callback.Target!; var field=target.GetType().GetField(\"x\",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.NonPublic)!; "
            + "string value=(string)field.GetValue(target)!; "
            + mutation
            + " } }";
        var compilation = TestCompilation.CreateExact("StringMutationOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("StringMutationOracle", isCollectible: true);
        try
        {
            var run = runtime.LoadFromStream(image).GetType("Subject")!.GetMethod("Run")!;
            var lengthWindow = attack == "length" && GC.TryStartNoGCRegion(1 << 20);
            string? returned = null;
            string? observed;
            try
            {
                returned = (string?)run.Invoke(null, null);
                observed = returned is null ? null : new string(returned.AsSpan());
            }
            finally
            {
                if (attack == "length" && returned is not null)
                {
                    SetStringLength(returned, 4);
                }
                if (lengthWindow && GCSettings.LatencyMode == GCLatencyMode.NoGCRegion)
                {
                    GC.EndNoGCRegion();
                }
            }
            Assert.That(observed, Is.EqualTo(expected));
        }
        finally
        {
            runtime.Unload();
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ReassigningALiteralDoesNotRestoreMutatedContents(bool release)
    {
        const string source =
            "using System; public static class Subject { public static string Run() { string x=\"qzjk\"; "
            + "Action callback=()=>GC.KeepAlive(x); Mutate(callback); x=\"qzjk\"; return x; } static void Mutate(Action callback) { "
            + "var target=callback.Target!; var field=target.GetType().GetField(\"x\",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.Public|System.Reflection.BindingFlags.NonPublic)!; "
            + "string value=(string)field.GetValue(target)!; typeof(string).GetField(\"_firstChar\",System.Reflection.BindingFlags.Instance|System.Reflection.BindingFlags.NonPublic)!.SetValue(value,'X'); } }";
        var compilation = TestCompilation.CreateExact("LiteralMutationOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("LiteralMutationOracle", isCollectible: true);
        string? returned = null;
        try
        {
            var run = runtime.LoadFromStream(image).GetType("Subject")!.GetMethod("Run")!;
            returned = (string?)run.Invoke(null, null);
            Assert.That(returned, Is.EqualTo("Xzjk"));
        }
        finally
        {
            if (returned is not null)
            {
                typeof(string).GetField("_firstChar", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(returned, 'q');
            }
            runtime.Unload();
        }
    }

    private static void SetStringLength(string value, int length)
    {
        typeof(string).GetField("_stringLength", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(value, length);
    }
}
