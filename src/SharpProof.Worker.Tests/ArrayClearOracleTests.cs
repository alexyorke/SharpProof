using System.Collections.Immutable;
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
public sealed class ArrayClearOracleTests
{
    [Test]
    public void ArrayClearOwnerHasNoStaticTypeInitializer()
    {
        Assert.That(typeof(Array).TypeInitializer, Is.Null, typeof(Array).Assembly.FullName);
    }

    [TestCase(
        "int[] data = null; var state = 0; var value = int.MaxValue; try { System.Array.Clear(data, checked(value + 1), state = 7); return -1; } catch (System.OverflowException) { return state; } catch (System.Exception) { return state + 10; }"
    )]
    [TestCase(
        "var data = new int[] { 3, 5, 7, 11 }; var alias = data; System.Array.Clear(data, 1, 2); return alias[0] + alias[1] + alias[2] + alias[3];"
    )]
    [TestCase("var data = new int[] { 3, 5, 7, 11 }; System.Array.Clear(data); return data[0] + data[3];")]
    [TestCase("var data = new int[] { 3, 5, 7, 11 }; System.Array.Clear(data, data.Length, 0); return data[0] + data[3];")]
    [TestCase(
        "var data = new int[] { 3, 5, 7, 11 }; var alias = data; var other = new int[] { 17, 19, 23, 29 }; System.Array.Clear(data, (data = other).Length - 3, 2); return alias[0] + alias[1] + alias[2] + alias[3] + data[1];"
    )]
    [TestCase(
        "var data = new int[] { 3, 5, 7, 11 }; var i = 0; System.Array.Clear(length: ++i, array: data, index: ++i); return i + data[0] + data[1] + data[2] + data[3];"
    )]
    [TestCase(
        "var data = new int[] { 3, 5, 7, 11 }; System.Array.Clear(data, 0, 4); data[1] = 13; System.Array.Clear(data, 2, 2); return data[0] + data[1] + data[2] + data[3];"
    )]
    public async Task ArrayClearStateAndArgumentOrderAgreeWithClr(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        await CheckArrayClearClrAndIrAsync(body, null);
    }

    [TestCase("int[][][]", "var alias = data; System.Array.Clear(data, 1, 1); return alias.Length;")]
    [TestCase("int[][][]", "var alias = data; System.Array.Clear(alias); return data.Length;")]
    [TestCase("dynamic[]", "object[] alias = data; System.Array.Clear(data); return alias.Length;")]
    public async Task ArrayClearReferenceStoresMatchClr(string arrayType, string body)
    {
        object[] data = arrayType == "int[][][]"
            ? new int[][][] { new int[0][], new int[0][] }
            : new object[] { new object(), new object() };
        await CheckArrayClearClrAndIrAsync(body, data, arrayType);
    }

    [Test]
    public async Task ArrayClearSafeCovariantCastPreservesArgumentOrder()
    {
        string[] data = ["first", "second"];
        await CheckArrayClearClrAndIrAsync("var i = 0; System.Array.Clear((object[])data, i++, ++i - 1); return i;", data);

        Assert.That(data[0], Is.Null);
        Assert.That(data[1], Is.EqualTo("second"));
    }

    private static async Task CheckArrayClearClrAndIrAsync(string body, object[]? data, string arrayType = "string[]")
    {
        ArgumentNullException.ThrowIfNull(body);
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static int Target(" + (data == null ? "" : arrayType + " data") + ") { " + body + " } }"
        );
        var compilation = CSharpCompilation.Create(
            "ArrayClearOracle",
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
            .Single();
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
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.ToString());
        var runtime = new AssemblyLoadContext("ArrayClearOracle", isCollectible: true);
        try
        {
            image.Position = 0;
            ImmutableDictionary<ScopedIrId<IrVariableTag>, IrValue>? inputs = null;
            if (data != null)
            {
                var entry = context.Parameters[0].Entry;
                var type = factory.GetVariableInfo(entry).Type;
                var element = factory.GetTypeInfo(type).ElementType!.Value;
                var values = data.Select(value => value switch
                {
                    string text => factory.CreateStringValue(text),
                    int[][] => factory.CreateSequenceValue(element, []),
                    _ => factory.CreateReferenceValue(element, value)
                });
                inputs = ImmutableDictionary<ScopedIrId<IrVariableTag>, IrValue>.Empty.Add(
                    entry,
                    factory.CreateSequenceValue(type, values)
                );
            }
            var actual = runtime.LoadFromStream(image).GetType("Probe")!.GetMethod("Target")!.Invoke(null, data == null ? null : [data]);
            var result = new IrProgramInterpreter(factory).Execute(lowered.Program, inputs, 5000);
            Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), result.Unsupported?.Detail);
            Assert.That(result.ConsumedApproximation, Is.False);
            Assert.That(result.ReturnValue!.Integer, Is.EqualTo(actual));
            if (data != null)
            {
                var sequence = inputs![context.Parameters[0].Entry];
                for (var index = 0; index < data.Length; index++)
                {
                    Assert.That(result.Heap!.TryReadElement(sequence, index, out var stored), Is.True);
                    Assert.That(stored.Kind == IrValueKind.Null, Is.EqualTo(data[index] == null));
                    if (data[index] != null)
                    {
                        Assert.That(stored, Is.SameAs(sequence.Elements[index]));
                    }
                }
            }
        }
        finally
        {
            runtime.Unload();
        }
    }
}
