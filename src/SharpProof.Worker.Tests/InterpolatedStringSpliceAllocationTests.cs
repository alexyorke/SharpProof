using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Worker.Test;

// The compiler splices a string-only interpolation, and a `+` or interpolation
// in its holes, into the enclosing concatenation, so the interpolation
// allocates what its explicit `+` form does. A string or identity-cast
// operand likewise splices, while a formatted interpolation is a standalone
// operand, as a temporary of its own would be. Each pair compares runtime
// allocated bytes and results in Debug and Release.
[TestFixture]
public sealed class InterpolatedStringSpliceAllocationTests
{
    private const string A = "(x == 0 ? \"a\" : \"bb\")";
    private const string E = "(x == 0 ? \"\" : \"c\")";

    [TestCase("return (\"q\" + $\"{a}{e}{a}\").Length;", "return (\"q\" + a + e + a).Length;")]
    [TestCase("return ($\"{a}{e}\" + \"q\" + a).Length;", "return (a + e + \"q\" + a).Length;")]
    [TestCase("return ($\"{a}\" + $\"{e}{a}\").Length;", "return (a + e + a).Length;")]
    [TestCase("return (\"q\" + (string)$\"{a}{e}\").Length;", "return (\"q\" + a + e).Length;")]
    [TestCase("return (\"q\" + $\"{a + e}{a}\").Length;", "return (\"q\" + (a + e) + a).Length;")]
    [TestCase("return $\"{a + e}{a}\".Length;", "return (a + e + a).Length;")]
    [TestCase("return $\"{$\"{a}{e}\"}{a}\".Length;", "return (a + e + a).Length;")]
    [TestCase("return (\"q\" + $\"{$\"{a}{e}\"}{a}\").Length;", "return (\"q\" + a + e + a).Length;")]
    [TestCase("return $\"{(string)(a + e)}{a}\".Length;", "return (a + e + a).Length;")]
    [TestCase("int i = x; return (\"q\" + $\"{i}\").Length;", "int i = x; var t = $\"{i}\"; return (\"q\" + t).Length;")]
    [TestCase("int i = x; return ($\"{i}\" + \"q\" + a).Length;", "int i = x; var t = $\"{i}\"; return (t + \"q\" + a).Length;")]
    [TestCase(
        "int i = x; string s = a; s += $\"{i}\"; return s.Length;",
        "int i = x; string s = a; var t = $\"{i}\"; s += t; return s.Length;"
    )]
    [TestCase("return $\"{$\"{x}\"}{a}\".Length;", "var t = $\"{x}\"; return $\"{t}{a}\".Length;")]
    public void InterpolationAllocatesAndEvaluatesAsItsSplicedForm(string body, string reference)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        System.ArgumentNullException.ThrowIfNull(reference);

        var source = Source(body);
        var explicitSource = Source(reference);
        foreach (var optimization in OptimizationLevels())
        {
            foreach (var input in new[] { 0, 1 })
            {
                var (bytes, value) = Measure(source, optimization, input);
                var (referenceBytes, referenceValue) = Measure(explicitSource, optimization, input);
                Assert.That(value, Is.EqualTo(referenceValue), optimization + " x=" + input);
                Assert.That(bytes, Is.EqualTo(referenceBytes), optimization + " x=" + input);
            }
        }
    }

    // The splice is what makes the explicit forms equal: a separate temporary
    // concatenates twice and allocates more.
    [Test]
    public void SeparateTemporaryAllocatesMoreThanTheSplicedForm()
    {
        var spliced = Source("return (\"q\" + $\"{a}{e}{a}\").Length;");
        var separate = Source("var t = $\"{a}{e}{a}\"; return (\"q\" + t).Length;");
        foreach (var input in new[] { 0, 1 })
        {
            var (splicedBytes, splicedValue) = Measure(spliced, OptimizationLevel.Release, input);
            var (separateBytes, separateValue) = Measure(separate, OptimizationLevel.Release, input);
            Assert.That(separateValue, Is.EqualTo(splicedValue));
            Assert.That(separateBytes, Is.GreaterThan(splicedBytes), "x=" + input);
        }
    }

    private static OptimizationLevel[] OptimizationLevels()
    {
        return [OptimizationLevel.Debug, OptimizationLevel.Release];
    }

    private static string Source(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        return "using SharpProof.Attributes; public static class C { [ZeroAllocations] public static int Target(int x) { "
            + "string a = "
            + A
            + "; string e = "
            + E
            + "; "
            + body
            + " } }";
    }

    private static (long Bytes, int Value) Measure(string source, OptimizationLevel optimization, int input)
    {
        System.ArgumentNullException.ThrowIfNull(source);
        var compilation = TestCompilation.Create("InterpolatedStringSplice", source);
        using var image = new MemoryStream();
        var emission = compilation.WithOptions(compilation.Options.WithOptimizationLevel(optimization)).Emit(image);
        Assert.That(emission.Success, Is.True, string.Join("\n", emission.Diagnostics));
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("InterpolatedStringSplice", isCollectible: true);
        try
        {
            var run = context.LoadFromStream(image).GetType("C")!.GetMethod("Target")!.CreateDelegate<Func<int, int>>();
            var value = 0;
            for (var repeat = 0; repeat < 3; repeat++)
            {
                value = run(input);
            }
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var repeat = 0; repeat < 32; repeat++)
            {
                value = run(input);
            }
            return ((GC.GetAllocatedBytesForCurrentThread() - before) / 32, value);
        }
        finally
        {
            context.Unload();
        }
    }
}
