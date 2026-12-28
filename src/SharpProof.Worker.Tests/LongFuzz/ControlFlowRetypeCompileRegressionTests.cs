using System.Collections.Immutable;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;

namespace SharpProof.Worker.Test.LongFuzz;

[TestFixture]
public sealed class ControlFlowRetypeCompileRegressionTests
{
    [Test]
    public async Task Seed251224RetypingKeepsNestedIntFunctionValid()
    {
        const int seed = 251224;
        var random = new Random(seed);

        Assert.That(random.Next(9), Is.EqualTo(4), "seed must select dnt-bool");

        var body = ControlFlowLongFuzzTests.Body(seed, random).Body;

        Assert.That(body, Does.Contain("int L1()"));

        var original = await CompileForTypeAsync(body + " Out: return x;", "int");

        Assert.That(
            original,
            Is.Empty,
            $"seed {seed} must compile before retyping: {string.Join(" | ", original.Select(diagnostic => diagnostic.ToString()))}"
        );

        var errors = await CompileForTypeAsync(body + " Out: return x;", "bool");

        Assert.That(errors, Is.Empty, $"seed {seed}: {string.Join(" | ", errors.Select(diagnostic => diagnostic.ToString()))}");
    }

    [TestCase(251270, "bool", 4)]
    [TestCase(251365, "void", 1)]
    [TestCase(251446, "bool", 4)]
    [TestCase(251557, "bool", 4)]
    public async Task AdditionalNestedLocalFunctionSeedsCompile(int seed, string type, int modeIndex)
    {
        System.ArgumentNullException.ThrowIfNull(type);

        var random = new Random(seed);

        Assert.That(random.Next(9), Is.EqualTo(modeIndex), "seed must select its pinned mode");

        var body = ControlFlowLongFuzzTests.Body(seed, random).Body;

        Assert.That(body, Does.Contain("int L1()"));

        var original = await CompileForTypeAsync(body + " Out: return x;", "int");

        Assert.That(
            original,
            Is.Empty,
            $"seed {seed} must compile before retyping: {string.Join(" | ", original.Select(diagnostic => diagnostic.ToString()))}"
        );

        var errors = await CompileForTypeAsync(body + " Out: return x;", type);

        Assert.That(errors, Is.Empty, $"seed {seed}: {string.Join(" | ", errors.Select(diagnostic => diagnostic.ToString()))}");
    }

    [Test]
    public async Task NearbyTopLevelBoolReturnStillCompiles()
    {
        var errors = await CompileForTypeAsync("x++; Out: return x;", "bool");

        Assert.That(errors, Is.Empty, string.Join(" | ", errors.Select(diagnostic => diagnostic.ToString())));
    }

    [Test]
    public async Task NearbyTopLevelVoidReturnStillCompiles()
    {
        var errors = await CompileForTypeAsync("if (x == 0) return x++; Out: return x;", "void");

        Assert.That(errors, Is.Empty, string.Join(" | ", errors.Select(diagnostic => diagnostic.ToString())));
    }

    [Test]
    public async Task NestedReturnAndTopLevelBoolReturnKeepRuntimeValues()
    {
        const string body = "int L1() { return x + 1; } x = L1(); Out: return x;";
        var original = await ExecuteAsync(body, "int", -1);
        var retyped = await ExecuteAsync(body, "bool", -1);

        Assert.That(original.Result, Is.EqualTo(0));
        Assert.That(retyped.Result, Is.EqualTo(false));

        original = await ExecuteAsync(body, "int", 0);
        retyped = await ExecuteAsync(body, "bool", 0);

        Assert.That(original.Result, Is.EqualTo(1));
        Assert.That(retyped.Result, Is.EqualTo(true));
    }

    [Test]
    public async Task NestedReturnAndTopLevelVoidReturnKeepRuntimeEffects()
    {
        const string body = "int L1() { return x + 1; } x = L1(); State = x; Out: return State++;";
        var original = await ExecuteAsync(body, "int", 0);
        var retyped = await ExecuteAsync(body, "void", 0);

        Assert.That(original.Result, Is.EqualTo(1));
        Assert.That(original.State, Is.EqualTo(2));
        Assert.That(retyped.Result, Is.Null);
        Assert.That(retyped.State, Is.EqualTo(original.State));
    }

    private static async Task<(object? Result, int State)> ExecuteAsync(string body, string type, int input)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        System.ArgumentNullException.ThrowIfNull(type);
        var retyped = await ControlFlowLongFuzzTests.RetypeAsync(body, type);
        var source = $"public static class C {{ public static int State; public static {type} Target(int x) {{ {retyped} }} }}";
        var compilation = ControlFlowLongFuzzTests.Compile(source);
        var errors = compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToImmutableArray();
        Assert.That(errors, Is.Empty, string.Join(" | ", errors.Select(diagnostic => diagnostic.ToString())));

        using var stream = new MemoryStream();
        var emission = compilation.Emit(stream);
        Assert.That(emission.Success, Is.True, string.Join(" | ", emission.Diagnostics.Select(diagnostic => diagnostic.ToString())));
        stream.Position = 0;
        var context = new AssemblyLoadContext("retype-regression", isCollectible: true);
        try
        {
            var subject = context.LoadFromStream(stream).GetType("C")!;
            var result = subject.GetMethod("Target")!.Invoke(null, [input]);
            return (result, (int)subject.GetField("State")!.GetValue(null)!);
        }
        finally
        {
            context.Unload();
        }
    }

    private static async Task<ImmutableArray<Diagnostic>> CompileForTypeAsync(string body, string type)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        System.ArgumentNullException.ThrowIfNull(type);
        var retyped = await ControlFlowLongFuzzTests.RetypeAsync(body, type);
        var source = ControlFlowLongFuzzTests.Source(
            ControlFlowLongFuzzTests.RuntimeState,
            $"public static {type} Target(int x) {{ ",
            ControlFlowLongFuzzTests.Runtime(retyped)
        );
        var compilation = ControlFlowLongFuzzTests.Compile(source);
        return compilation.GetDiagnostics().Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error).ToImmutableArray();
    }
}
