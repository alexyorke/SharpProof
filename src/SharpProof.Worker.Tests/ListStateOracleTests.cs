using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Frontend;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ListStateOracleTests
{
    [TestCase("sbyte")]
    [TestCase("byte")]
    [TestCase("short")]
    [TestCase("ushort")]
    [TestCase("char")]
    [TestCase("int")]
    [TestCase("uint")]
    [TestCase("long")]
    [TestCase("ulong")]
    public async Task SharedTypedContentsAgreeWithCompiledRuntimeAtBothBoundaries(string element)
    {
        ArgumentNullException.ThrowIfNull(element);

        await CompareAsync(
            "var data = new System.Collections.Generic.List<"
                + element
                + ">(); data.Add("
                + element
                + ".MinValue); data.Add("
                + element
                + ".MaxValue); "
                + "System.Collections.Generic.IList<"
                + element
                + "> alias = data; alias[0] = "
                + element
                + ".MaxValue; "
                + "return data.Count == 2 && alias[0] == "
                + element
                + ".MaxValue && data[1] == "
                + element
                + ".MaxValue ? 1 : 0;"
        );
    }

    [TestCase(
        "var data = new System.Collections.Generic.List<bool>(); data.Add(false); data.Add(true); data[0] = true; return data.Count == 2 && data[0] && data[1] ? 1 : 0;"
    )]
    [TestCase(
        "var data = new System.Collections.Generic.List<object>(); var value = new object(); data.Add(value); data.Add(null); return object.ReferenceEquals(data[0], value) && data[1] == null && data.Count == 2 ? 1 : 0;"
    )]
    [TestCase(
        "var data = new System.Collections.Generic.List<string>(); data.Add(\"first\"); data.Add(null); data[0] = \"second\"; return data[0] == \"second\" && data[1] == null ? data.Count : -1;"
    )]
    [TestCase(
        "var data = new System.Collections.Generic.List<string>(); data.Add(\"a\"); return (data[^1] += \"b\") == \"ab\" && data[0] == \"ab\" ? 1 : 0;"
    )]
    [TestCase(
        "var data = new System.Collections.Generic.List<string>(); data.Add(\"a\"); data[^1] += data[0] = \"b\"; return data[0] == \"ab\" ? 1 : 0;"
    )]
    [TestCase(
        "var data = new System.Collections.Generic.List<string>(); data.Add(\"a\"); var original = data; var other = new System.Collections.Generic.List<string>(); other.Add(\"b\"); data[^1] += (data = other)[0]; return original[0] == \"ab\" && other[0] == \"b\" ? 1 : 0;"
    )]
    [TestCase("var data = new System.Collections.Generic.List<decimal>(); return data.Count;")]
    [TestCase(
        "var data = new System.Collections.Generic.List<object>(); var value = new object(); data.Add(null); data[^1] = value; return object.ReferenceEquals(data[0], value) ? 1 : 0;"
    )]
    [TestCase("var data = new System.Collections.Generic.List<int>() { 1, 3 }; data[^2] = data[^1]; return data[0] * 10 + data[1];")]
    [TestCase(
        "var data = new System.Collections.Generic.List<object>(); var value = new object(); data.Add(null); var original = data; var other = new System.Collections.Generic.List<object>(); other.Add(value); data[^1] = (data = other)[0]; return object.ReferenceEquals(original[0], value) ? 1 : 0;"
    )]
    [TestCase(
        "var data = new System.Collections.Generic.List<string>(); data.Add(\"a\"); data.Add(\"b\"); return (data[^2] = data[^1]) == \"b\" && data[0] == \"b\" ? 1 : 0;"
    )]
    [TestCase(
        "var data = new System.Collections.Generic.List<string>(); data.Add(\"a\"); var original = data; var other = new System.Collections.Generic.List<string>(); other.Add(\"b\"); data[^1] = (data = other)[0]; return original[0] == \"b\" ? 1 : 0;"
    )]
    [TestCase(
        "var data = new System.Collections.Generic.List<string>(); int zero = 0; try { data[^1] = (1 / zero).ToString(); } catch (System.DivideByZeroException) { return 1; } return 0;"
    )]
    [TestCase(
        "var data = new System.Collections.Generic.List<int>(); var other = new System.Collections.Generic.List<int>(); data.Add(17); other.Add(29); return data[0] + other[0];"
    )]
    [TestCase(
        "var data = new System.Collections.Generic.List<int>(); data.Add(17); var alias = data; data[0] = (data = new System.Collections.Generic.List<int>()).Count; return alias[0];"
    )]
    [TestCase(
        "var data = new System.Collections.Generic.List<int>(); data.Add(17); data.Add(29); int index = 0; data[index++] = (index = 0) + 31; return data[0] * 100 + data[1];"
    )]
    [TestCase("var data = new System.Collections.Generic.List<int>() { 2, 3 }; return data.Count * 100 + data[0] + data[1];")]
    [TestCase("var data = new System.Collections.Generic.List<int>() { 2, 3 }; int i = 0; int r = data[i++] += i++ == 1 ? 4 : 5; return r * 1000 + data[0] * 100 + data[1] * 10 + i;")]
    [TestCase("""var data = new System.Collections.Generic.List<string>() { "a" }; int i = 0; data[data.Count - 1] += (i++ == 0 ? "" : "en") + (i++ == 1 ? "te" : "de"); return data[0] == "ate" ? i : -1;""")]
    [TestCase("var data = new System.Collections.Generic.List<int>() { 2, 3 }; var alias = data; data[0] += (data = new System.Collections.Generic.List<int>()).Count; return alias[0];")]
    [TestCase("var data = new System.Collections.Generic.List<int>() { 2, 3 }; return data[^1]++ * 100 + data[0] * 10 + data[1];")]
    [TestCase("var data = new System.Collections.Generic.List<int>() { 2, 3 }; int n = 2; return data[^n++]++ * 100 + data[0] * 10 + n;")]
    [TestCase("var data = new System.Collections.Generic.List<long>() { 4, 6 }; int n = 2; return (int)(data[^n] += n = 1);")]
    [TestCase("var data = new System.Collections.Generic.List<int>() { 2, 3 }; int n = 2; data[^n] = 8; return data[^n];")]
    [TestCase("var data = new System.Collections.Generic.List<int>() { 2, 3 }; int n = 2; return (data[^n] += data[0] = 8) * 10 + data[0];")]
    [TestCase("var data = new System.Collections.Generic.List<int>() { 2, 3 }; return --data[^1] * 100 + data[0] * 10 + data[1];")]
    [TestCase("var data = new System.Collections.Generic.List<int>() { int.MaxValue }; return unchecked(++data[^1]);")]
    [TestCase(
        "var data = new System.Collections.Generic.List<int>() { int.MaxValue }; try { checked { data[^1]++; } } catch (System.OverflowException) { return data[0]; } return 0;"
    )]
    [TestCase(
        "var data = new System.Collections.Generic.List<int>() { 4 }; int i = 0; var result = (i++ == 0 ? data : null)[^1]++; return result * 100 + i * 10 + data[0];"
    )]
    public async Task NormalStateAndEvaluationOrderAgreeWithCompiledRuntime(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        await CompareAsync(body);
    }

    [Test]
    public async Task NullListFaultsBeforeTheAssignmentValue()
    {
        await CompareAsync(
            "System.Collections.Generic.List<string> data = null; int zero = 0; try { data[^1] = (1 / zero).ToString(); } catch (System.NullReferenceException) { return 1; } return 0;",
            expectsApproximation: false
        );
    }

    [Test]
    public async Task FromEndStoreChecksTheCountAfterGrowth()
    {
        await CompareAsync(
            "var data = new System.Collections.Generic.List<string>(); data.Add(\"a\"); data[^0] = Helper.Add(data); return data[0] == \"a\" && data[1] == \"b\" ? 1 : 0;",
            "public static class Helper { public static string Add(System.Collections.Generic.List<string> data) { data.Add(\"c\"); return \"b\"; } }"
        );
    }

    [Test]
    public async Task LastItemAppendKeepsTheIndexWhenTheListGrows()
    {
        await CompareAsync(
            "var data = new System.Collections.Generic.List<string>(); data.Add(\"a\"); data[^1] += Helper.Add(data); return data[0] == \"ab\" && data[1] == \"c\" ? 1 : 0;",
            "public static class Helper { public static string Add(System.Collections.Generic.List<string> data) { data.Add(\"c\"); return \"b\"; } }"
        );
    }

    [TestCase("return data[-1];")]
    [TestCase("return data[1];")]
    [TestCase("data[-1] = 23; return 0;")]
    [TestCase("data[1] = 23; return 0;")]
    [TestCase("return data[int.MaxValue];")]
    [TestCase("var empty = new System.Collections.Generic.List<object>(); empty[^1] = new object(); return 0;")]
    [TestCase("var empty = new System.Collections.Generic.List<int>(); return empty[^1]++;")]
    [TestCase("var empty = new System.Collections.Generic.List<string>(); int zero = 0; empty[^1] += (1 / zero).ToString(); return 0;")]
    [TestCase("var empty = new System.Collections.Generic.List<string>(); empty[^1] = \"x\"; return 0;")]
    [TestCase("var items = new System.Collections.Generic.List<string>(); items.Add(\"x\"); items[^0] = \"y\"; return 0;")]
    [TestCase("int n = -1; return data[^n];")]
    [TestCase("int n = int.MinValue; return data[^n];")]
    public async Task BoundsFaultKindAgreesWithCompiledRuntime(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        await CompareAsync("var data = new System.Collections.Generic.List<int>(); data.Add(17); " + body);
    }

    [Test]
    public async Task ConstructionAndStorageDoNotInvokeElementCode()
    {
        var data = new List<Observed>();
        var value = new Observed();
        data.Add(value);
        data.Add(value);
        data[0] = value;

        Assert.That(data.Count, Is.EqualTo(2));
        Assert.That(ReferenceEquals(data[0], value), Is.True);
        Assert.That(value.Callbacks, Is.Zero);
        await CompareAsync(
            "return new System.Collections.Generic.List<Uninitializable>().Count;",
            "public sealed class Uninitializable { static Uninitializable() { throw new System.InvalidOperationException(); } public Uninitializable() { throw new System.InvalidOperationException(); } }"
        );
    }

    private sealed class Observed
    {
        public int Callbacks { get; private set; }

        public override bool Equals(object? obj)
        {
            Callbacks++;
            return ReferenceEquals(this, obj);
        }

        public override int GetHashCode()
        {
            Callbacks++;
            return 0;
        }
    }

    private static async Task CompareAsync(string body, string members = "", bool expectsApproximation = true)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(members);
        var tree = CSharpSyntaxTree.ParseText(members + "public static class Probe { public static int Target() { " + body + " } }");
        var compilation = CSharpCompilation.Create(
            "ListStateOracle",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release)
        );
        using var image = new MemoryStream();
        var emitted = compilation.Emit(image);
        Assert.That(emitted.Success, Is.True, string.Join(";", emitted.Diagnostics));
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Target");
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(syntax)!);
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(syntax, model)!,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        Assert.That(lowered.IsExact, Is.True);
        var runtime = new AssemblyLoadContext("ListStateOracle", isCollectible: true);
        try
        {
            image.Position = 0;
            object? actual = null;
            Exception? fault = null;
            try
            {
                actual = runtime.LoadFromStream(image).GetType("Probe")!.GetMethod("Target")!.Invoke(null, null);
            }
            catch (TargetInvocationException exception)
            {
                fault = exception.InnerException;
            }
            var options = new IrProgramReplayOptions(request =>
            {
                ArgumentNullException.ThrowIfNull(request);
                return factory.GetVariableInfo(request.Variable).Type == factory.BooleanType ? factory.CreateBooleanValue(false) : null;
            });
            var result = new IrProgramInterpreter(factory).Execute(
                lowered.Program,
                ImmutableDictionary<ScopedIrId<IrVariableTag>, IrValue>.Empty,
                5000,
                options
            );
            Assert.That(result.ConsumedApproximation, Is.EqualTo(expectsApproximation));
            if (fault != null)
            {
                Assert.That(fault, Is.TypeOf<ArgumentOutOfRangeException>());
                Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Exception), result.Unsupported?.Detail);
                Assert.That(result.Exception!.Kind, Is.EqualTo(IrExceptionKind.ArgumentOutOfRange));
            }
            else
            {
                Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), result.Unsupported?.Detail);
                Assert.That(result.ReturnValue!.Integer, Is.EqualTo(actual));
            }
        }
        finally
        {
            runtime.Unload();
        }
    }
}
