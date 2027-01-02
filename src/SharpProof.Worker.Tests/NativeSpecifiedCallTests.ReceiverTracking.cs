using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Frontend;
using SharpProof.Ir;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

internal sealed partial class NativeSpecifiedCallTests
{
    [TestCase("IList<int>", "List<int>", "data.Add(7); return data[0];", 7)]
    [TestCase("ICollection<int>", "HashSet<int>", "data.Add(7); return data.Count;", 1)]
    [TestCase("Dictionary<int, int>", "Dictionary<int, int>", "data[1] = 7; return data[1];", 7)]
    public async Task SourceHelpersKeepTheReceiverImplementationAcrossFreshReplacements(
        string view,
        string implementation,
        string read,
        int expected
    )
    {
        await CheckInterfaceArrayContractAsync(
            "bool reset",
            $"Contract.Ensures(Contract.Result<int>() == {expected}); return Read(new System.Collections.Generic.{implementation}(), reset);",
            WorkerClaimOutcome.Proven,
            members: $$"""
                static int Read(System.Collections.Generic.{{view}} data, bool reset)
                {
                    if (reset) data = new System.Collections.Generic.{{implementation}}();
                    {{read}}
                }
                """
        );
    }

    [TestCase("data = incoming;")]
    [TestCase("Replace(ref data, incoming);")]
    public async Task UnknownReceiverReplacementsDoNotInheritTheEntryImplementation(string replacement)
    {
        await CheckInterfaceArrayContractAsync(
            "System.Collections.Generic.IList<int> incoming",
            "Contract.Ensures(Contract.Result<int>() == 7); return Read(new System.Collections.Generic.List<int>(), incoming);",
            WorkerClaimOutcome.Unknown,
            members: $$"""
                static int Read(System.Collections.Generic.IList<int> data, System.Collections.Generic.IList<int> incoming)
                {
                    {{replacement}}
                    return data[0];
                }
                static void Replace(ref System.Collections.Generic.IList<int> data, System.Collections.Generic.IList<int> incoming) =>
                    data = incoming;
                """
        );
    }

    [TestCase("System.Collections.Generic.IList<int> alias = values; return alias[0];")]
    [TestCase(
        "System.Collections.Generic.IList<int> alias = values; System.Collections.Generic.IList<int> second = alias; return second[0];"
    )]
    [TestCase("System.Collections.Generic.IList<int> alias = values; values = new int[1]; return alias[0];")]
    [TestCase("System.Collections.Generic.IList<int> alias; if (choose) alias = values; else alias = other; return alias[0];")]
    [TestCase("System.Collections.Generic.IList<int> alias = choose ? values : other; return alias[0];")]
    [TestCase("System.Collections.Generic.IList<int> a = values; System.Collections.Generic.IList<int> b = other; System.Collections.Generic.IList<int> alias = values; alias = choose ? a : b; return alias[0];")]
    [TestCase("System.Collections.Generic.IList<int> a = values; System.Collections.Generic.IList<int> b = other; System.Collections.Generic.IList<int> alias = values; alias = a ?? b; return alias[0];")]
    [TestCase("System.Collections.Generic.IList<int> alias = values; alias = other; return alias[0];")]
    public async Task TrackedArrayAliasesPreserveConcreteIdentity(string body)
    {
        await CheckInterfaceArrayContractAsync(
            "int[] values, int[] other, bool choose",
            "Contract.Requires(values != null && other != null && values.Length > 0 && other.Length > 0 && values[0] == 17 && other[0] == 17); "
                + "Contract.Ensures(Contract.Result<int>() == 17); "
                + body,
            WorkerClaimOutcome.Proven
        );
    }

    [Test]
    public async Task TrackedArrayCountAndStoreUseTheSameReceiver()
    {
        await CheckInterfaceArrayContractAsync(
            "int[] values",
            "Contract.Requires(values != null && values.Length > 0); Contract.Ensures(Contract.Result<int>() == 37); "
                + "System.Collections.Generic.IList<int> list = values; System.Collections.Generic.ICollection<int> collection = list; "
                + "list[collection.Count - 1] = 37; return values[values.Length - 1];",
            WorkerClaimOutcome.Proven
        );
    }

    [TestCase(
        "return Read(values); static int Read(System.Collections.Generic.IList<int> list) { System.Collections.Generic.IList<int> alias = list; return alias[0]; }"
    )]
    [TestCase("return Read(values); static int Read(System.Collections.Generic.IList<int> list) => list[0];")]
    [TestCase(
        "System.Collections.Generic.IList<int> alias = values; return Read(alias); static int Read(System.Collections.Generic.IList<int> list) => list[0];"
    )]
    [TestCase(
        "return Read(values); static int Read(System.Collections.Generic.IList<int> list) { return Next(list); } static int Next(System.Collections.Generic.IList<int> list) => list[0];"
    )]
    [TestCase("return Read(values); static int Read(System.Collections.Generic.IList<int> list) { list[0] = 17; return list[0]; }")]
    [TestCase("return Read(values); static T Read<T>(System.Collections.Generic.IReadOnlyList<T> list) => list[0];")]
    public async Task ConcreteArrayArgumentsSpecializeSourceHelpers(string body)
    {
        await CheckInterfaceArrayContractAsync(
            "int[] values",
            "Contract.Requires(values != null && values.Length > 0 && values[0] == 17); "
                + "Contract.Ensures(Contract.Result<int>() == 17); "
                + body,
            WorkerClaimOutcome.Proven
        );
    }

    [TestCase(37, WorkerClaimOutcome.Proven)]
    [TestCase(17, WorkerClaimOutcome.Refuted)]
    public async Task ReadOnlyArrayViewsObserveWritesThroughTheArray(int expected, WorkerClaimOutcome outcome)
    {
        await CheckInterfaceArrayContractAsync(
            "int[] values",
            "Contract.Requires(values != null && values.Length > 0 && values[0] == 17); "
                + "Contract.Ensures(Contract.Result<int>() == " + expected + "); "
                + "System.Collections.Generic.IReadOnlyList<int> view = values; values[0] = 37; return view[0];",
            outcome
        );
    }

    [Test]
    public async Task ReassignedReadOnlyArrayViewsDoNotInheritTheFirstArray()
    {
        await CheckInterfaceArrayContractAsync(
            "int[] values, System.Collections.Generic.IReadOnlyList<int> other",
            "Contract.Requires(values != null && values.Length > 0 && values[0] == 17); "
                + "Contract.Ensures(Contract.Result<int>() == 17); "
                + "System.Collections.Generic.IReadOnlyList<int> view = values; view = other; return view[0];",
            WorkerClaimOutcome.Unknown
        );
    }

    [TestCase("System.Collections.Generic.IList<int> alias = values; alias = choose ? values : unknown; return alias[0];")]
    [TestCase("System.Collections.Generic.IList<int> alias = values; (alias, choose) = (unknown, false); return alias[0];")]
    [TestCase("System.Collections.Generic.IList<int> alias = values; alias = unknown; return alias[0];")]
    [TestCase("System.Collections.Generic.IList<int> alias = choose ? values : unknown; return alias[0];")]
    [TestCase("System.Collections.Generic.IList<int> a = values; System.Collections.Generic.IList<int> alias = values; alias = choose ? a : unknown; return alias[0];")]
    [TestCase("System.Collections.Generic.IList<int> a = values; System.Collections.Generic.IList<int> alias = values; alias = a ?? unknown; return alias[0];")]
    [TestCase(
        "System.Collections.Generic.IList<int> alias = values; Change(ref alias, unknown); return alias[0]; static void Change(ref System.Collections.Generic.IList<int> list, System.Collections.Generic.IList<int> other) { list = other; }"
    )]
    [TestCase(
        "System.Collections.Generic.IList<int> alias = values; System.Action change = () => alias = unknown; change(); return alias[0];"
    )]
    [TestCase(
        "return Read(values, unknown); static int Read(System.Collections.Generic.IList<int> list, System.Collections.Generic.IList<int> other) { System.Action change = () => list = other; change(); return list[0]; }"
    )]
    [TestCase(
        "return Read(values, unknown); static int Read(System.Collections.Generic.IList<int> list, System.Collections.Generic.IList<int> other) { (list, other) = (other, list); return list[0]; }"
    )]
    [TestCase(
        "return Read(values, unknown); static int Read(System.Collections.Generic.IList<int> list, System.Collections.Generic.IList<int> other) { list = other; return list[0]; }"
    )]
    public async Task UncertainArrayReceiverProvenanceDoesNotProveAResult(string body)
    {
        await CheckInterfaceArrayContractAsync(
            "int[] values, System.Collections.Generic.IList<int> unknown, bool choose",
            "Contract.Requires(values != null && values.Length > 0 && values[0] == 17); "
                + "Contract.Ensures(Contract.Result<int>() == 17); "
                + body,
            WorkerClaimOutcome.Unknown
        );
    }

    [Test]
    public async Task TrackedCountRetainsEffectGuaranteesAndArrayCastFaults()
    {
        await CheckInterfaceArrayContractAsync(
            "int[] values",
            "Contract.Requires(values != null); Contract.Ensures(Contract.Result<int>() == values.Length); " + "return Count<int>(values);",
            WorkerClaimOutcome.Proven,
            members: "private static int Count<T>(System.Collections.Generic.ICollection<T> list) => list.Count;"
        );
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow, ZeroAllocations, EnforcePure]",
            "int[] values",
            "Contract.Requires(values != null); System.Collections.Generic.IList<int> alias = values; return alias.Count;",
            true,
            true,
            true
        );
        await CheckInterfaceArrayEffectsAsync(
            "[DoesNotThrow]",
            "object value",
            "return ((System.Collections.Generic.IList<int>)(int[])value).Count;",
            false,
            null,
            null
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task CorpusSwapRetainsConcreteArrayReceiverAcrossItsGenericHelper(bool local)
    {
        var declaration = await CorpusSwapDeclarationAsync();
        if (local)
        {
            declaration = declaration.Replace("public static void Swap<T>(this ", "static void Swap<T>(", StringComparison.Ordinal);
        }
        using var project = await WorkerTests.TestProject.CreateAsync(
            "using System.Collections.Generic; public static class C { "
                + "public static int Target(int[] values, int first, int second, int read) { "
                + (local ? "Swap<int>" : "C.Swap<int>")
                + "(values, first, second); return values[read]; "
                + (local ? declaration : "")
                + " } "
                + (local ? "" : declaration)
                + " }"
        );
        project.UseNetCoreReferencePack();
        var compilation = await project.CreateCompilationAsync();
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var target = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(syntax => syntax.Identifier.ValueText == "Target");
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(target)!);
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(target, model)!,
            context,
            frame =>
            {
                ArgumentNullException.ThrowIfNull(frame);
                var binding = new SharpProof.Compiler.Semantics.TotalContractBinder(compilation, factory).BindTotalRequires(
                    frame,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                );
                Assert.That(binding.IsSuccess, Is.True, binding.Failure.ToString());
                return binding.IsSuccess;
            },
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true,
            pinElementReads: true
        );

        Assert.That(lowered.IsExact, Is.True);
        Assert.That(
            lowered
                .Program.Blocks.SelectMany(block => block.Instructions)
                .OfType<IrCallInstruction>()
                .All(call =>
                    factory.GetOperationInfo(call.Operation).Description is { } description
                    && factory.GetString(description).Contains(":bounds", StringComparison.Ordinal)
                ),
            Is.True,
            "The generic Swap body must inline; its collection calls cannot fall back to opaque dispatch."
        );

        using var emitted = new MemoryStream();
        var emission = compilation.Emit(emitted, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(emission.Success, Is.True, string.Join("\n", emission.Diagnostics));
        emitted.Position = 0;
        var load = new System.Runtime.Loader.AssemblyLoadContext("corpus-array-receiver", isCollectible: true);
        try
        {
            var assembly = load.LoadFromStream(emitted);
            var runtime = assembly.GetType("C")!.GetMethod("Target")!.CreateDelegate<Func<int[]?, int, int, int, int>>();
            foreach (var values in ImmutableArray.Create<int[]?>(null, [], [17], [11, 23], [-1, 0, 7]))
            {
                foreach (var first in ImmutableArray.Create(-1, 0, 1, values?.Length ?? 0))
                {
                    foreach (var second in ImmutableArray.Create(-1, 0, 1, values?.Length ?? 0))
                    {
                        for (var read = 0; read < Math.Max(1, values?.Length ?? 0); read++)
                        {
                            Exception? fault = null;
                            var expected = 0;
                            try
                            {
                                expected = runtime(values?.ToArray(), first, second, read);
                            }
                            catch (Exception exception)
                                when (exception is NullReferenceException or ArgumentOutOfRangeException or IndexOutOfRangeException)
                            {
                                fault = exception;
                            }
                            var parameters = context.Parameters;
                            var type = factory.GetVariableInfo(parameters[0].Entry).Type;
                            var replay = new IrProgramInterpreter(factory).Execute(
                                lowered.Program,
                                ImmutableDictionary<ScopedIrId<IrVariableTag>, IrValue>
                                    .Empty.SetItem(
                                        parameters[0].Entry,
                                        values == null
                                            ? factory.CreateNullValue(type)
                                            : factory.CreateSequenceValue(type, values.Select(value => factory.CreateIntegerValue(value)))
                                    )
                                    .SetItem(parameters[1].Entry, factory.CreateIntegerValue(first))
                                    .SetItem(parameters[2].Entry, factory.CreateIntegerValue(second))
                                    .SetItem(parameters[3].Entry, factory.CreateIntegerValue(read)),
                                100000,
                                new IrProgramReplayOptions(_ => factory.CreateBooleanValue(false))
                            );
                            Assert.That(
                                replay.Status,
                                Is.EqualTo(fault == null ? IrProgramExecutionStatus.Returned : IrProgramExecutionStatus.Exception)
                            );
                            if (fault == null)
                            {
                                Assert.That(replay.ConsumedApproximation, Is.False);
                                Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(expected));
                            }
                            else
                            {
                                Assert.That(
                                    replay.Exception!.Kind,
                                    Is.EqualTo(
                                        fault is NullReferenceException ? IrExceptionKind.NullReference
                                        : fault is IndexOutOfRangeException ? IrExceptionKind.IndexOutOfRange
                                        : IrExceptionKind.ArgumentOutOfRange
                                    )
                                );
                            }
                        }
                    }
                }
            }
        }
        finally
        {
            load.Unload();
        }
    }

    [TestCase("bool", true, false)]
    [TestCase("char", true, false)]
    [TestCase("sbyte", true, false)]
    [TestCase("byte", true, false)]
    [TestCase("short", true, false)]
    [TestCase("ushort", true, false)]
    [TestCase("int", true, false)]
    [TestCase("uint", true, false)]
    [TestCase("long", true, false)]
    [TestCase("ulong", true, false)]
    [TestCase("bool", false, false)]
    [TestCase("char", false, false)]
    [TestCase("sbyte", false, false)]
    [TestCase("byte", false, false)]
    [TestCase("short", false, false)]
    [TestCase("ushort", false, false)]
    [TestCase("int", false, false)]
    [TestCase("uint", false, false)]
    [TestCase("long", false, false)]
    [TestCase("ulong", false, false)]
    [TestCase("bool", true, true)]
    [TestCase("char", true, true)]
    [TestCase("sbyte", true, true)]
    [TestCase("byte", true, true)]
    [TestCase("short", true, true)]
    [TestCase("ushort", true, true)]
    [TestCase("int", true, true)]
    [TestCase("uint", true, true)]
    [TestCase("long", true, true)]
    [TestCase("ulong", true, true)]
    [TestCase("bool", false, true)]
    [TestCase("char", false, true)]
    [TestCase("sbyte", false, true)]
    [TestCase("byte", false, true)]
    [TestCase("short", false, true)]
    [TestCase("ushort", false, true)]
    [TestCase("int", false, true)]
    [TestCase("uint", false, true)]
    [TestCase("long", false, true)]
    [TestCase("ulong", false, true)]
    public async Task CorpusArraySwapProvesItsFullContentsPostcondition(string elementType, bool correct, bool local)
    {
        ArgumentNullException.ThrowIfNull(elementType);

        var declaration = (await CorpusSwapDeclarationAsync()).Replace(
            "IList<T>",
            "System.Collections.Generic.IList<T>",
            StringComparison.Ordinal
        );
        var expected = correct
            ? "(read == first ? Contract.Old(values[second]) : read == second ? Contract.Old(values[first]) : Contract.Old(values[read]))"
            : "Contract.Old(values[read])";
        var body =
            "Contract.Requires(values != null && first >= 0 && first < values.Length && second >= 0 && second < values.Length && read >= 0 && read < values.Length); "
            + "Contract.Ensures(Contract.Result<"
            + elementType
            + ">() == "
            + expected
            + "); "
            + "Swap<"
            + elementType
            + ">(values, first, second); return values[read];";
        if (local)
        {
            body += declaration.Replace("public static void Swap<T>(this ", "static void Swap<T>(", StringComparison.Ordinal);
        }
        await CheckInterfaceArrayContractAsync(
            elementType + "[] values, int first, int second, int read",
            body,
            correct ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Refuted,
            result: elementType,
            members: local ? "" : declaration
        );
    }

    private static async Task<string> CorpusSwapDeclarationAsync()
    {
        using var document = System.Text.Json.JsonDocument.Parse(
            await File.ReadAllTextAsync(
                Path.Combine(TestRepository.FindRoot(), "tests/SharpProof.Gates/Corpus/oss-methods.json"),
                TestContext.CurrentContext.CancellationToken
            )
        );
        var method = document
            .RootElement.GetProperty("methods")
            .EnumerateArray()
            .Single(item => item.GetProperty("id").GetString() == "OSS0002");
        var file = document
            .RootElement.GetProperty("files")
            .EnumerateArray()
            .Single(item =>
                item.GetProperty("sourceId").GetString() == method.GetProperty("sourceId").GetString()
                && item.GetProperty("path").GetString() == method.GetProperty("path").GetString()
            );
        var declaration = string.Join(
            "\n",
            file.GetProperty("content")
                .GetString()!
                .Split('\n')
                .Skip(method.GetProperty("startLine").GetInt32() - 1)
                .Take(method.GetProperty("endLine").GetInt32() - method.GetProperty("startLine").GetInt32() + 1)
        );
        return declaration;
    }
}
