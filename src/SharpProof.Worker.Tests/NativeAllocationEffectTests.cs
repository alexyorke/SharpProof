using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
internal sealed class NativeAllocationEffectTests
{
    [Test]
    public void DelegateNullEmissionDistinguishesEscapingAndErasedConstruction()
    {
        foreach (
            var optimization in ImmutableArray.Create(
                Microsoft.CodeAnalysis.OptimizationLevel.Debug,
                Microsoft.CodeAnalysis.OptimizationLevel.Release
            )
        )
        {
            foreach (var framework in ImmutableArray.Create(false, true))
            {
                foreach (var escapes in ImmutableArray.Create(false, true))
                {
                    var source =
                        "public class Receiver { public void Sink() {} } public static class C { public static object Target() { "
                        + (
                            framework
                                ? "System.Func<string> action = new System.Func<string>(((string)null).Trim); "
                                : "Receiver receiver = null; System.Action action = new System.Action(receiver.Sink); "
                        )
                        + (escapes ? "return action;" : "return null;")
                        + " } }";
                    var compilation = TestCompilation.Create("DelegateNullEmission", source);
                    using var image = new MemoryStream();
                    Assert.That(
                        compilation.WithOptions(compilation.Options.WithOptimizationLevel(optimization)).Emit(image).Success,
                        Is.True
                    );
                    image.Position = 0;
                    var runtime = new System.Runtime.Loader.AssemblyLoadContext("DelegateNullEmission", isCollectible: true);
                    try
                    {
                        var method = runtime.LoadFromStream(image).GetType("C")!.GetMethod("Target")!;
                        string observed;
                        try
                        {
                            observed = method.Invoke(null, null) == null ? "returned-null" : "returned-delegate";
                        }
                        catch (System.Reflection.TargetInvocationException exception)
                        {
                            observed = exception.InnerException!.GetType().Name;
                        }
                        Assert.That(
                            observed,
                            Is.EqualTo(
                                optimization == Microsoft.CodeAnalysis.OptimizationLevel.Release && !escapes
                                    ? "returned-null"
                                    : "ArgumentException"
                            ),
                            optimization + " framework=" + framework + " escapes=" + escapes
                        );
                    }
                    finally
                    {
                        runtime.Unload();
                    }
                }
            }
        }
    }

    [TestCase("return x;", true)]
    [TestCase("State = x; return x;", true)]
    [TestCase("new object(); return x;", false)]
    [TestCase("System.Action action = new System.Action(Sink); return x;", false)]
    [TestCase("System.Action action = new System.Action(Generic<int>); return x;", false)]
    [TestCase("System.Action action = new(Sink); return x;", false)]
    [TestCase("Contract.Requires(x != 0); if (x == 0) { System.Action action = new(Sink); } return x;", true)]
    [TestCase("static void Local() {} System.Action action = new System.Action(Local); return x;", false)]
    [TestCase("Contract.Requires(x != 0); static void Local() {} if (x == 0) { System.Action action = new System.Action(Local); } return x;", true)]
    [TestCase("if (x == 0) { System.Action action = new System.Action(Sink); } return x;", false)]
    [TestCase("Contract.Requires(x != 0); if (x == 0) { System.Action action = new System.Action(Sink); } return x;", true)]
    [TestCase("while (x > 0) { System.Action action = new System.Action(Sink); x--; } return x;", false)]
    [TestCase("object value = x; return x;", false)]
    [TestCase("object value = (object)(x > 0); return x;", false)]
    [TestCase("object value = new object(); return x;", false)]
    [TestCase("if (x == 0) { object value = x; } return x;", false)]
    [TestCase("Contract.Requires(x != 0); if (x == 0) { object value = x; } return x;", true)]
    [TestCase("while (x > 0) { object value = x; x--; } return x;", false)]
    [TestCase("if (x == 0) new object(); return x;", false)]
    [TestCase("Contract.Requires(x != 0); if (x == 0) new object(); return x;", true)]
    [TestCase("new object(); throw null;", false)]
    [TestCase("while (x > 0) { new object(); x--; } return x;", false)]
    [TestCase("int[] values = new int[0]; return values.Length;", false)]
    [TestCase("int[] values = new int[2]; return values.Length;", false)]
    [TestCase("int[] values = new int[] { }; return values.Length;", false)]
    [TestCase("int[] values = new int[] { 1, -2 }; return values[0] + values[1];", false)]
    [TestCase("int[] values = [1, -2]; return values[0] + values[1];", false)]
    [TestCase("short[] values = [1, -2]; return values[0] + values[1];", false)]
    [TestCase("string[] values = [\"a\", null]; return values.Length;", false)]
    [TestCase("bool[] values = new bool[] { true, false }; return values[0] && !values[1] ? 1 : 0;", false)]
    [TestCase("long[] values = new long[] { 1L, -2L }; return (int)(values[0] + values[1]);", false)]
    [TestCase("string[] values = new string[] { \"a\", null }; return values.Length;", false)]
    [TestCase("object[] values = new object[] { null }; return values.Length;", false)]
    [TestCase("Contract.Requires(x >= 0); int[] values = new int[x]; return x;", false)]
    [TestCase("Contract.Requires(x != 0); if (x == 0) { int[] values = new int[x]; } return x;", true)]
    [TestCase("new System.Text.StringBuilder(); return x;", false)]
    [TestCase("Contract.Requires(x != 0); if (x == 0) { new System.Text.StringBuilder(); } return x;", true)]
    [TestCase("while (x > 0) { int[] values = new int[x]; x--; } return x;", false)]
    [TestCase("while (x > 0) { int[] values = new int[] { 1, -2 }; x--; } return x;", false)]
    [TestCase("return string.Concat(x == 0 ? \"\" : \"a\", \"b\").Length;", false)]
    [TestCase("return string.Concat(\"\", x == 0 ? \"a\" : \"b\").Length;", true)]
    [TestCase("return string.Concat((string)null, x == 0 ? \"a\" : \"b\").Length;", true)]
    [TestCase("return ((x == 0 ? \"a\" : \"b\") + \"c\").Length;", false)]
    [TestCase("return (\"\" + (x == 0 ? \"a\" : \"b\")).Length;", true)]
    [TestCase("return (\"a\" + \"b\").Length;", true)]
    [TestCase("Contract.Requires(x == 0); return ((x == 0 ? \"\" : \"a\") + \"b\").Length;", true)]
    [TestCase("return ((x == 0 ? \"a\" : \"b\") + \"c\" + (x == 0 ? \"d\" : \"e\")).Length;", false)]
    [TestCase("Contract.Requires(x == 0); return ((x == 0 ? \"\" : \"x\") + \"a\" + \"b\").Length;", true)]
    [TestCase("return ((x == 0 ? \"\" : \"x\") + \"a\" + \"b\").Length;", false)]
    [TestCase("Contract.Requires(x == 0); return ((x == 0 ? \"\" : \"x\") + \"a\" + null + \"b\").Length;", true)]
    [TestCase("return ((string)null + (x == 0 ? \"\" : \"x\")).Length;", true)]
    public async Task CapturedAllocationSitesQualifyAndMatchCompiledRuntime(string body, bool proven)
    {
        ArgumentNullException.ThrowIfNull(body);

        var source =
            "using SharpProof.Attributes; public static class C { public static int State; private static void Sink() {} private static void Generic<T>() {} "
            + "[ZeroAllocations, System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoInlining | System.Runtime.CompilerServices.MethodImplOptions.NoOptimization)] "
            + "public static int Target(int x) { "
            + body
            + " } }";
        var preparation = Prepare(source);
        var native = await NativeEffectSiteVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(native.Outcome, proven ? Is.TypeOf<ProvenOutcome>() : Is.TypeOf<RefutedOutcome>(), native.Reason.ToString());
        Assert.That(native.AllocationWitness.HasValue, Is.EqualTo(!proven));
        if (!proven)
        {
            Assert.That(
                preparation
                    .Total!.Program.Blocks.SelectMany(block => block.Instructions)
                    .OfType<IrAllocationInstruction>()
                    .Any(allocation => allocation.Operation == native.AllocationWitness),
                Is.True
            );
        }
        var input = (int)native.EntryModel.Values.Single().IntegerNumericValue;

        Assert.That(AllocatedBytes(source, input), proven ? Is.Zero : Is.GreaterThan(0));
    }

    [TestCase("public static object State = new object();", "return x;")]
    [TestCase(
        "[System.Runtime.CompilerServices.ModuleInitializer] public static void Initialize() { State = new object(); } public static object State;",
        "return x;"
    )]
    [TestCase("", "return (\"x\" + x.ToString()).Length;")]
    [TestCase("", "return ((x == 0 ? \"a\" : \"b\") + x.ToString()).Length;")]
    [TestCase(
        "",
        "return ((x == 0 ? \"a\" : \"b\") + (x == 0 ? \"c\" : \"d\") + (x == 0 ? \"e\" : \"f\") + (x == 0 ? \"g\" : \"h\") + (x == 0 ? \"i\" : \"j\")).Length;"
    )]
    [TestCase("", "throw null;")]
    [TestCase("", "try { return 10 / x; } catch (System.DivideByZeroException) { return x; }")]
    public async Task MissingImplicitAllocationOrInitializationRowsAbstain(string members, string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(members);

        var preparation = Prepare(
            "using SharpProof.Attributes; public static class C { "
                + members
                + " [ZeroAllocations] public static int Target(int x) { "
                + body
                + " } }"
        );
        var native = await NativeEffectSiteVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(native.Outcome, Is.Not.TypeOf<ProvenOutcome>());
        Assert.That(native.AllocationWitness, Is.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ConcatenationAllocationOrderMatchesCompiledControlFlow(bool conditionalOperand)
    {
        var source =
            "using SharpProof.Attributes; public static class C { private static string Pass(string text, int value) => text; "
            + "[ZeroAllocations] public static int Target(int x) => ((x == 0 ? \"a\" : \"b\") + \"c\" + "
            + (conditionalOperand ? "(x == 0 ? Pass(\"d\", 10 / x) : \"e\")" : "Pass(\"d\", 10 / x)")
            + ").Length; }";
        var total = Prepare(source).Total!;
        var factory = total.Program.Factory;
        var count = 0;
        var execution = new IrProgramInterpreter(factory).Execute(
            total.Program,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
                total.Parameters.Single().Entry,
                factory.CreateIntegerValue(factory.IntegerType, 0L)
            ),
            1000,
            new IrProgramReplayOptions(_ => null) { AllocationObserver = _ => count++ }
        );

        Assert.That(execution.Exception?.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));

        var runtimeSource = source
            .Replace("10 / x", "Fault(x)", StringComparison.Ordinal)
            .Replace(
                "private static string Pass",
                "public static long Before; public static long After; "
                    + "private static int Fault(int x) { After = System.GC.GetAllocatedBytesForCurrentThread(); return 10 / x; } private static string Pass",
                StringComparison.Ordinal
            )
            .Replace(
                "public static int Target(int x) =>",
                "public static int Target(int x) { Before = System.GC.GetAllocatedBytesForCurrentThread(); return",
                StringComparison.Ordinal
            )
            .Replace(").Length; }", ").Length; } }", StringComparison.Ordinal);
        using var image = new MemoryStream();

        Assert.That(TestCompilation.Create("ConcatFaultRuntime", runtimeSource).Emit(image).Success, Is.True);
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("ConcatFaultRuntime", isCollectible: true);
        try
        {
            var subject = context.LoadFromStream(image).GetType("C")!;
            var run = subject.GetMethod("Target")!.CreateDelegate<Func<int, int>>();
            for (var iteration = 0; iteration < 4; iteration++)
            {
                Assert.Throws<DivideByZeroException>(new Action(() => run(0)));
            }
            var before = (long)subject.GetField("Before")!.GetValue(null)!;
            var after = (long)subject.GetField("After")!.GetValue(null)!;
            Assert.That(after > before, Is.EqualTo(count > 0));
        }
        finally
        {
            context.Unload();
        }
    }

    [Test]
    public async Task MissingStringAllocationSiteCannotProveZeroAllocations()
    {
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(
            "using SharpProof.Attributes; public static class C { "
                + "[ZeroAllocations] public static int Target(int x) => string.Concat(\"\", x == 0 ? \"a\" : \"b\").Length; }"
        );
        foreach (
            var allocation in artifact
                .Callables.Single()
                .Total!.Graph.Blocks.SelectMany(block => block.Instructions)
                .Where(row => row.Kind == IrInstructionKind.Allocate)
        )
        {
            var total = artifact.Callables.Single().Total!;
            {
                total = total with
                {
                    Graph = total.Graph.ReplaceRow(
                        allocation,
                        allocation with
                        {
                            Kind = IrInstructionKind.Write,
                            A = (int)IrWriteRegion.Local,
                        }
                    ),
                };
                artifact = artifact with
                {
                    Callables = artifact.Callables.ReplaceReference(
                        artifact.Callables.Single(),
                        artifact.Callables.Single() with
                        {
                            Total = total,
                        }
                    ),
                };
            }
        }
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var result = await NativeEffectSiteVerifier.VerifyAsync(
            preparations.Single(),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.Null);
        Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [Test]
    public async Task FreshEmptyArraysKeepDistinctIdentitiesAndNativeEffectGoals()
    {
        var preparation = Prepare(
            "using SharpProof.Attributes; public static class C { "
                + "[ZeroAllocations, DoesNotThrow, EnforcePure] public static bool Target(int x) { "
                + "Contract.Ensures(!Contract.Result<bool>()); int[] first = new int[0]; int[] second = new int[0]; return first == second; } }"
        );

        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                PassiveCallableArtifactAdapter.Enroll(preparation)!,
                out var plan,
                out var failure,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            failure.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);

        Assert.That(
            (await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken)).Outcome,
            Is.TypeOf<ProvenOutcome>()
        );
        Assert.That(
            (
                await NativeExceptionEffectVerifier.VerifyAsync(
                    preparation,
                    new WorkerBudgets(),
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            ).Outcome,
            Is.TypeOf<ProvenOutcome>()
        );
        Assert.That(
            (
                await NativeEffectSiteVerifier.VerifyPurityAsync(
                    preparation,
                    new WorkerBudgets(),
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            ).Outcome,
            Is.TypeOf<ProvenOutcome>()
        );

        var total = preparation.Total!;
        var execution = new IrProgramInterpreter(total.Program.Factory).Execute(
            total.Program,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
                total.Parameters.Single().Entry,
                total.Program.Factory.CreateIntegerValue(0)
            )
        );

        Assert.That(execution.ReturnValue!.Boolean, Is.False);
    }

    [TestCase(0, IrExceptionKind.DivideByZero)]
    [TestCase(-1, IrExceptionKind.Overflow)]
    public void ArrayDimensionFaultPrecedesAllocation(int input, IrExceptionKind expected)
    {
        const string source =
            "using SharpProof.Attributes; public static class C { [ZeroAllocations] "
            + "public static int Target(int x) { int[] values = new int[10 / x]; return values.Length; } }";
        var total = Prepare(source).Total!;
        var count = 0;
        var execution = new IrProgramInterpreter(total.Program.Factory).Execute(
            total.Program,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
                total.Parameters.Single().Entry,
                total.Program.Factory.CreateIntegerValue(input)
            ),
            1000,
            new IrProgramReplayOptions(_ => null) { AllocationObserver = _ => count++ }
        );

        Assert.That(execution.Exception?.Kind, Is.EqualTo(expected));
        Assert.That(count, Is.Zero);

        using var image = new MemoryStream();

        Assert.That(TestCompilation.Create("ArrayFaultRuntime", source).Emit(image).Success, Is.True);
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("ArrayFaultRuntime", isCollectible: true);
        try
        {
            var run = context.LoadFromStream(image).GetType("C")!.GetMethod("Target")!.CreateDelegate<Func<int, int>>();
            var fault = Assert.Catch<Exception>(new Action(() => run(input)));
            Assert.That(
                fault!.GetType(),
                Is.EqualTo(expected == IrExceptionKind.DivideByZero ? typeof(DivideByZeroException) : typeof(OverflowException))
            );
        }
        finally
        {
            context.Unload();
        }
    }

    [TestCase("missing-length")]
    [TestCase("missing-target")]
    [TestCase("invalid-length")]
    [TestCase("wrong-length-type")]
    public void ArrayAllocationDecoderRejectsMalformedStorageAndDimensions(string mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);

        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(
            "using SharpProof.Attributes; public static class C { "
                + "[ZeroAllocations] public static int Target(int x) { int[] values = new int[x]; return values.Length; } }"
        );
        var graph = artifact.Callables.Single().Total!.Graph;
        var allocation = graph.Blocks.SelectMany(block => block.Instructions).Single(row => row.Kind == IrInstructionKind.Allocate);
        switch (mutation)
        {
            case "missing-length":
                {
                    (allocation, graph) = graph.ChangeRow(allocation, allocation with { C = -1 });
                    {
                        artifact = artifact with
                        {
                            Callables = artifact.Callables.ReplaceReference(
                                artifact.Callables.Single(),
                                artifact.Callables.Single() with
                                {
                                    Total = artifact.Callables.Single().Total! with { Graph = graph },
                                }
                            ),
                        };
                    }
                }
                break;
            case "missing-target":
                {
                    (allocation, graph) = graph.ChangeRow(allocation, allocation with { B = -1 });
                    {
                        artifact = artifact with
                        {
                            Callables = artifact.Callables.ReplaceReference(
                                artifact.Callables.Single(),
                                artifact.Callables.Single() with
                                {
                                    Total = artifact.Callables.Single().Total! with { Graph = graph },
                                }
                            ),
                        };
                    }
                }
                break;
            case "invalid-length":
                {
                    (allocation, graph) = graph.ChangeRow(allocation, allocation with { C = int.MaxValue });
                    {
                        artifact = artifact with
                        {
                            Callables = artifact.Callables.ReplaceReference(
                                artifact.Callables.Single(),
                                artifact.Callables.Single() with
                                {
                                    Total = artifact.Callables.Single().Total! with { Graph = graph },
                                }
                            ),
                        };
                    }
                }
                break;
            case "wrong-length-type":
                {
                    (allocation, graph) = graph.ChangeRow(
                        allocation,
                        allocation with
                        {
                            C = PortableGraphChanges.FindIndex(graph.Terms, term => graph.Types[term.Type].Kind == IrTypeKind.Boolean),
                        }
                    );
                    {
                        artifact = artifact with
                        {
                            Callables = artifact.Callables.ReplaceReference(
                                artifact.Callables.Single(),
                                artifact.Callables.Single() with
                                {
                                    Total = artifact.Callables.Single().Total! with { Graph = graph },
                                }
                            ),
                        };
                    }
                }
                break;
        }

        Assert.Throws<System.Text.Json.JsonException>(
            new Action(() =>
                CompilerManifestArtifactJson.DeserializePrepared(
                    CompilerManifestArtifactJson.SerializeProducerValidated(
                        artifact,
                        cancellationToken: TestContext.CurrentContext.CancellationToken
                    ),
                    out _,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            )
        );
    }

    [TestCase("count")]
    [TestCase("type")]
    [TestCase("expression")]
    public void ArrayInitializerDecoderRejectsMalformedConstants(string mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);

        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(
            "using SharpProof.Attributes; public static class C { "
                + "[ZeroAllocations] public static int Target(int x) { int[] values = new int[] { 1, -2 }; return values[0]; } }"
        );
        var graph = artifact.Callables.Single().Total!.Graph;
        var allocation = graph.Blocks.SelectMany(block => block.Instructions).Single(row => row.Kind == IrInstructionKind.Allocate);
        (allocation, graph) = graph.ChangeRow(
            allocation,
            allocation with
            {
                Items = (
                    mutation == "count"
                        ? ImmutableArray.Create(allocation.Items[0])
                        : ImmutableArray.Create(
                            PortableGraphChanges.FindIndex(graph.Terms, term =>
                                mutation == "type" ? graph.Types[term.Type].Kind == IrTypeKind.Boolean : term.Kind == IrTermKind.Variable
                            ),
                            allocation.Items[1]
                        )
                ),
            }
        );
        {
            artifact = artifact with
            {
                Callables = artifact.Callables.ReplaceReference(
                    artifact.Callables.Single(),
                    artifact.Callables.Single() with
                    {
                        Total = artifact.Callables.Single().Total! with { Graph = graph },
                    }
                ),
            };
        }

        Assert.Throws<System.Text.Json.JsonException>(
            new Action(() =>
                CompilerManifestArtifactJson.DeserializePrepared(
                    CompilerManifestArtifactJson.SerializeProducerValidated(
                        artifact,
                        cancellationToken: TestContext.CurrentContext.CancellationToken
                    ),
                    out _,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            )
        );
    }

    [TestCase("System.Action action = Sink;")]
    [TestCase("System.Action action = () => {};")]
    [TestCase("System.Action action = new System.Action(() => {});")]
    [TestCase("System.Action action = new System.Action(instance.VirtualSink);")]
    [TestCase("System.Action action = Generic<int>;")]
    public async Task CachedCapturingAndReceiverDependentDelegatesStayUnmodeled(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var preparation = Prepare(
            "using SharpProof.Attributes; public class Receiver { public virtual void VirtualSink() {} } public static class C { "
                + "public static int State; private static void Sink() {} private static void Generic<T>() {} "
                + "[ZeroAllocations] public static int Target(int x, Receiver instance) { "
                + body
                + " return x; } }"
        );
        var result = await NativeEffectSiteVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.Not.TypeOf<ProvenOutcome>());
        Assert.That(result.AllocationWitness, Is.Null);
    }

    [Test]
    public async Task CapturingLambdasAllocateTheirDelegate()
    {
        var preparation = Prepare(
            "using SharpProof.Attributes; public static class C { public static int State; "
                + "[ZeroAllocations] public static int Target(int x) { System.Action action = () => { State = x; }; return x; } }"
        );
        var result = await NativeEffectSiteVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.Not.TypeOf<ProvenOutcome>());
        Assert.That(result.AllocationWitness, Is.Not.Null);
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task OverriddenDelegateTargetsFaultOnANullReceiver(bool sealedOverride)
    {
        var source =
            "using SharpProof.Attributes; public class Base { public virtual void Sink() {} } "
            + "public class Receiver : Base { public "
            + (sealedOverride ? "sealed " : "")
            + "override void Sink() {} } "
            + "public static class C { [DoesNotThrow] public static System.Action Target(Receiver receiver) => new System.Action(receiver.Sink); }";
        using var image = new MemoryStream();
        var compilation = TestCompilation.Create("OverrideDelegateRuntime", source);

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("OverrideDelegateOracle", isCollectible: true);
        try
        {
            var target = context.LoadFromStream(image).GetType("C")!.GetMethod("Target")!;
            var fault = Assert.Throws<System.Reflection.TargetInvocationException>(
                new Action(() => target.Invoke(null, new object?[] { null }))
            );
            Assert.That(fault!.InnerException, Is.TypeOf<NullReferenceException>());
        }
        finally
        {
            context.Unload();
        }
        var native = await NativeExceptionEffectVerifier.VerifyAsync(
            Prepare(source),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(native.Outcome, Is.TypeOf<RefutedOutcome>(), native.Reason.ToString());
    }

    [Test]
    public async Task ValidGenericReferenceClaimSurvivesLegacyLanguageAdmission()
    {
        var preparation = Prepare(
            "using SharpProof.Attributes; public class Node<T> {} public static class C { "
                + "[ZeroAllocations] public static bool Target<T>(Node<T> node) => node == null; }"
        );

        Assert.That(preparation.Total!.ValidEffectClaimIds, Does.Contain(preparation.EffectClaims.Single().ClaimId));

        var native = await NativeEffectSiteVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(native.Outcome, Is.TypeOf<ProvenOutcome>(), native.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task InstanceDelegateChecksReceiverAndPreservesNativeEffectGoals(bool requireNonnull)
    {
        var source =
            "using SharpProof.Attributes; public class Receiver { public static int State; public void Sink() { State++; } } "
            + "public static class C { [ZeroAllocations, DoesNotThrow, EnforcePure] public static int Target(Receiver instance, int x) { "
            + (requireNonnull ? "Contract.Requires(instance != null); " : "")
            + "System.Action action = new System.Action(instance.Sink); return x; } }";
        var preparation = Prepare(source);
        var exception = await NativeExceptionEffectVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        if (requireNonnull)
        {
            Assert.That(exception.Outcome, Is.TypeOf<ProvenOutcome>(), exception.Reason.ToString());
        }
        else
        {
            Assert.That(exception.Outcome, Is.Not.TypeOf<RefutedOutcome>());
            Assert.That(exception.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
            Assert.That(exception.ExceptionWitness, Is.Null);
        }

        Assert.That(
            (
                await NativeEffectSiteVerifier.VerifyPurityAsync(
                    preparation,
                    new WorkerBudgets(),
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            ).Outcome,
            Is.TypeOf<ProvenOutcome>()
        );
        if (requireNonnull)
        {
            Assert.That(
                (
                    await NativeEffectSiteVerifier.VerifyAsync(
                        preparation,
                        new WorkerBudgets(),
                        cancellationToken: TestContext.CurrentContext.CancellationToken
                    )
                ).Outcome,
                Is.TypeOf<RefutedOutcome>()
            );
        }

        Assert.That(
            preparation.Total!.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrAllocationInstruction>().Single().Target,
            Is.Not.Null
        );

        using var image = new MemoryStream();

        Assert.That(TestCompilation.Create("InstanceDelegateRuntime", source).Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new System.Runtime.Loader.AssemblyLoadContext("InstanceDelegateRuntime", isCollectible: true);
        try
        {
            var assembly = runtime.LoadFromStream(image);
            var receiverType = assembly.GetType("Receiver")!;
            var method = assembly.GetType("C")!.GetMethod("Target")!;
            Assert.That(method.Invoke(null, [Activator.CreateInstance(receiverType), 7]), Is.EqualTo(7));
            Assert.That(receiverType.GetField("State")!.GetValue(null), Is.Zero);
            if (!requireNonnull)
            {
                var failure = Assert.Throws<System.Reflection.TargetInvocationException>(new Action(() => method.Invoke(null, [null, 7])));
                Assert.That(failure!.InnerException, Is.TypeOf<ArgumentException>());
            }
        }
        finally
        {
            runtime.Unload();
        }
    }

    [TestCase(0, IrExceptionKind.DivideByZero)]
    [TestCase(1, IrExceptionKind.Argument)]
    public void InstanceDelegateEvaluatesReceiverBeforeNullCheckAndAllocation(int x, IrExceptionKind expected)
    {
        const string source =
            "using SharpProof.Attributes; public class Receiver { public void Sink() {} } public static class C { "
            + "private static Receiver Pass(Receiver receiver, int value) { return receiver; } "
            + "[ZeroAllocations] public static System.Action Target(Receiver instance, int x) { "
            + "return new System.Action(Pass(instance, 10 / x).Sink); } }";
        var total = Prepare(source).Total!;
        var factory = total.Program.Factory;
        var initial = global::System
            .Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
                total.Parameters[0].Entry,
                factory.CreateNullValue(factory.GetVariableInfo(total.Parameters[0].Entry).Type)
            )
            .SetItem(total.Parameters[1].Entry, factory.CreateIntegerValue(factory.IntegerType, x));
        var allocations = 0;
        var replay = new IrProgramInterpreter(factory).Execute(
            total.Program,
            initial,
            10000,
            new IrProgramReplayOptions(_ => null) { AllocationObserver = _ => allocations++ }
        );

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(replay.Exception!.Kind, Is.EqualTo(expected));
        Assert.That(allocations, Is.Zero);

        using var image = new MemoryStream();

        Assert.That(TestCompilation.Create("InstanceDelegateFaultRuntime", source).Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new System.Runtime.Loader.AssemblyLoadContext("InstanceDelegateFaultRuntime", isCollectible: true);
        try
        {
            var method = runtime.LoadFromStream(image).GetType("C")!.GetMethod("Target")!;
            var failure = Assert.Throws<System.Reflection.TargetInvocationException>(new Action(() => method.Invoke(null, [null, x])));
            Assert.That(
                failure!.InnerException!.GetType(),
                Is.EqualTo(expected == IrExceptionKind.Argument ? typeof(ArgumentException) : typeof(DivideByZeroException))
            );
        }
        finally
        {
            runtime.Unload();
        }
    }

    [TestCase("input-origin")]
    [TestCase("spec-origin")]
    [TestCase("memory")]
    [TestCase("duplicate")]
    [TestCase("entry")]
    [TestCase("current")]
    [TestCase("old")]
    [TestCase("result")]
    public void ConditionalDelegateChoicesCannotReplaceParametersOrResult(string mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);

        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(
            "using SharpProof.Attributes; public class Receiver { public void Sink() {} } "
                + "public static class C { [ZeroAllocations] public static bool Target(Receiver receiver, bool flag) { "
                + "System.Action action = new System.Action(receiver.Sink); return flag; } }"
        );
        var total = artifact.Callables.Single().Total!;
        var row = total
            .Graph.Blocks.SelectMany(block => block.Instructions)
            .Single(instruction => instruction.Kind == IrInstructionKind.Havoc);
        switch (mutation)
        {
            case "input-origin":
                {
                    {
                        var changedFixture = total.Graph.ChangeRow(row, row with { Origin = IrHavocOrigin.Input });
                        row = changedFixture.Item1;
                        total = total with { Graph = changedFixture.Item2 };
                        artifact = artifact with
                        {
                            Callables = artifact.Callables.ReplaceReference(
                                artifact.Callables.Single(),
                                artifact.Callables.Single() with
                                {
                                    Total = total,
                                }
                            ),
                        };
                    }
                }
                break;
            case "spec-origin":
                {
                    {
                        var changedFixture = total.Graph.ChangeRow(row, row with { Origin = IrHavocOrigin.SpecResult });
                        row = changedFixture.Item1;
                        total = total with { Graph = changedFixture.Item2 };
                        artifact = artifact with
                        {
                            Callables = artifact.Callables.ReplaceReference(
                                artifact.Callables.Single(),
                                artifact.Callables.Single() with
                                {
                                    Total = total,
                                }
                            ),
                        };
                    }
                }
                break;
            case "memory":
                {
                    {
                        var changedFixture = total.Graph.ChangeRow(row, row with { A = (int)IrHavocKind.VariablesAndMemory });
                        row = changedFixture.Item1;
                        total = total with { Graph = changedFixture.Item2 };
                        artifact = artifact with
                        {
                            Callables = artifact.Callables.ReplaceReference(
                                artifact.Callables.Single(),
                                artifact.Callables.Single() with
                                {
                                    Total = total,
                                }
                            ),
                        };
                    }
                }
                break;
            case "duplicate":
                {
                    {
                        var changedFixture = total.Graph.ChangeRow(row, row with { Items = [row.Items.Single(), row.Items.Single()] });
                        row = changedFixture.Item1;
                        total = total with { Graph = changedFixture.Item2 };
                        artifact = artifact with
                        {
                            Callables = artifact.Callables.ReplaceReference(
                                artifact.Callables.Single(),
                                artifact.Callables.Single() with
                                {
                                    Total = total,
                                }
                            ),
                        };
                    }
                }
                break;
            case "entry":
                {
                    {
                        var changedFixture = total.Graph.ChangeRow(row, row with { Items = [total.Parameters[1].Entry] });
                        row = changedFixture.Item1;
                        total = total with { Graph = changedFixture.Item2 };
                        artifact = artifact with
                        {
                            Callables = artifact.Callables.ReplaceReference(
                                artifact.Callables.Single(),
                                artifact.Callables.Single() with
                                {
                                    Total = total,
                                }
                            ),
                        };
                    }
                }
                break;
            case "current":
                {
                    {
                        var changedFixture = total.Graph.ChangeRow(row, row with { Items = [total.Parameters[1].Current] });
                        row = changedFixture.Item1;
                        total = total with { Graph = changedFixture.Item2 };
                        artifact = artifact with
                        {
                            Callables = artifact.Callables.ReplaceReference(
                                artifact.Callables.Single(),
                                artifact.Callables.Single() with
                                {
                                    Total = total,
                                }
                            ),
                        };
                    }
                }
                break;
            case "old":
                {
                    {
                        var changedFixture = total.Graph.ChangeRow(row, row with { Items = [total.Parameters[1].Old] });
                        row = changedFixture.Item1;
                        total = total with { Graph = changedFixture.Item2 };
                        artifact = artifact with
                        {
                            Callables = artifact.Callables.ReplaceReference(
                                artifact.Callables.Single(),
                                artifact.Callables.Single() with
                                {
                                    Total = total,
                                }
                            ),
                        };
                    }
                }
                break;
            case "result":
                {
                    {
                        var changedFixture = total.Graph.ChangeRow(row, row with { Items = [total.Result] });
                        row = changedFixture.Item1;
                        total = total with { Graph = changedFixture.Item2 };
                        artifact = artifact with
                        {
                            Callables = artifact.Callables.ReplaceReference(
                                artifact.Callables.Single(),
                                artifact.Callables.Single() with
                                {
                                    Total = total,
                                }
                            ),
                        };
                    }
                }
                break;
        }
        var json = CompilerManifestArtifactJson.SerializeProducerValidated(
            artifact,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.Throws<System.Text.Json.JsonException>(
            new Action(() =>
                CompilerManifestArtifactJson.DeserializePrepared(
                    json,
                    out _,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            )
        );
    }

    [TestCase("foreign-claim")]
    [TestCase("duplicate-claim")]
    [TestCase("null-claims")]
    [TestCase("unused-slot")]
    [TestCase("invalid-type")]
    [TestCase("scalar-type")]
    public void AllocationDecoderRejectsUnownedClaimsAndMalformedEvents(string mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);

        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(
            "using SharpProof.Attributes; public static class C { "
                + "[ZeroAllocations] public static int Target(int x) { new object(); return x; } }"
        );
        var total = artifact.Callables.Single().Total!;
        var allocation = total.Graph.Blocks.SelectMany(block => block.Instructions).Single(row => row.Kind == IrInstructionKind.Allocate);
        switch (mutation)
        {
            case "foreign-claim":
                {
                    total = total with { ValidEffectClaimIds = ["foreign"] };
                    artifact = artifact with
                    {
                        Callables = artifact.Callables.ReplaceReference(
                            artifact.Callables.Single(),
                            artifact.Callables.Single() with
                            {
                                Total = total,
                            }
                        ),
                    };
                }
                break;
            case "duplicate-claim":
                {
                    total = total with { ValidEffectClaimIds = [total.ValidEffectClaimIds.Single(), total.ValidEffectClaimIds.Single()] };
                    artifact = artifact with
                    {
                        Callables = artifact.Callables.ReplaceReference(
                            artifact.Callables.Single(),
                            artifact.Callables.Single() with
                            {
                                Total = total,
                            }
                        ),
                    };
                }
                break;
            case "null-claims":
                {
                    total = total with { ValidEffectClaimIds = default };
                    artifact = artifact with
                    {
                        Callables = artifact.Callables.ReplaceReference(
                            artifact.Callables.Single(),
                            artifact.Callables.Single() with
                            {
                                Total = total,
                            }
                        ),
                    };
                }
                break;
            case "unused-slot":
                {
                    {
                        var changedFixture = total.Graph.ChangeRow(allocation, allocation with { C = 0 });
                        allocation = changedFixture.Item1;
                        total = total with { Graph = changedFixture.Item2 };
                        artifact = artifact with
                        {
                            Callables = artifact.Callables.ReplaceReference(
                                artifact.Callables.Single(),
                                artifact.Callables.Single() with
                                {
                                    Total = total,
                                }
                            ),
                        };
                    }
                }
                break;
            case "invalid-type":
                {
                    {
                        var changedFixture = total.Graph.ChangeRow(allocation, allocation with { A = -1 });
                        allocation = changedFixture.Item1;
                        total = total with { Graph = changedFixture.Item2 };
                        artifact = artifact with
                        {
                            Callables = artifact.Callables.ReplaceReference(
                                artifact.Callables.Single(),
                                artifact.Callables.Single() with
                                {
                                    Total = total,
                                }
                            ),
                        };
                    }
                }
                break;
            case "scalar-type":
                {
                    {
                        var changedFixture = total.Graph.ChangeRow(allocation, allocation with { A = 0 });
                        allocation = changedFixture.Item1;
                        total = total with { Graph = changedFixture.Item2 };
                        artifact = artifact with
                        {
                            Callables = artifact.Callables.ReplaceReference(
                                artifact.Callables.Single(),
                                artifact.Callables.Single() with
                                {
                                    Total = total,
                                }
                            ),
                        };
                    }
                }
                break;
        }
        var json = CompilerManifestArtifactJson.SerializeProducerValidated(
            artifact,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.Throws<System.Text.Json.JsonException>(
            new Action(() =>
                CompilerManifestArtifactJson.DeserializePrepared(
                    json,
                    out _,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            )
        );
    }

    [TestCase("invalid-index")]
    [TestCase("wrong-type")]
    [TestCase("unused-slot")]
    public void AllocationValueDecoderRejectsMalformedTargets(string mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);

        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(
            "using SharpProof.Attributes; public static class C { "
                + "[ZeroAllocations] public static object Target(int x) { return (object)x; } }"
        );
        var graph = artifact.Callables.Single().Total!.Graph;
        var allocation = graph.Blocks.SelectMany(block => block.Instructions).Single(row => row.Kind == IrInstructionKind.Allocate);
        if (mutation == "invalid-index")
        {
            (allocation, graph) = graph.ChangeRow(allocation, allocation with { B = int.MaxValue });
            {
                artifact = artifact with
                {
                    Callables = artifact.Callables.ReplaceReference(
                        artifact.Callables.Single(),
                        artifact.Callables.Single() with
                        {
                            Total = artifact.Callables.Single().Total! with { Graph = graph },
                        }
                    ),
                };
            }
        }
        else if (mutation == "wrong-type")
        {
            (allocation, graph) = graph.ChangeRow(allocation, allocation with { B = 0 });
            {
                artifact = artifact with
                {
                    Callables = artifact.Callables.ReplaceReference(
                        artifact.Callables.Single(),
                        artifact.Callables.Single() with
                        {
                            Total = artifact.Callables.Single().Total! with { Graph = graph },
                        }
                    ),
                };
            }
        }
        else
        {
            (allocation, graph) = graph.ChangeRow(allocation, allocation with { C = 0 });
            {
                artifact = artifact with
                {
                    Callables = artifact.Callables.ReplaceReference(
                        artifact.Callables.Single(),
                        artifact.Callables.Single() with
                        {
                            Total = artifact.Callables.Single().Total! with { Graph = graph },
                        }
                    ),
                };
            }
        }
        var json = CompilerManifestArtifactJson.SerializeProducerValidated(
            artifact,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.Throws<System.Text.Json.JsonException>(
            new Action(() =>
                CompilerManifestArtifactJson.DeserializePrepared(
                    json,
                    out _,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            )
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MissingAllocationAdmissionAbstainsEvenAtContradictoryEntry(bool initialization)
    {
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(
            "using SharpProof.Attributes; public static class C { "
                + "[ZeroAllocations] public static int Target(int x) { Contract.Requires(false); new object(); return x; } }"
        );
        var total = artifact.Callables.Single().Total!;
        if (initialization)
        {
            {
                total = total with { EffectsCompleteAtEntry = false };
                artifact = artifact with
                {
                    Callables = artifact.Callables.ReplaceReference(
                        artifact.Callables.Single(),
                        artifact.Callables.Single() with
                        {
                            Total = total,
                        }
                    ),
                };
            }
        }
        else
        {
            {
                total = total with { ValidEffectClaimIds = [] };
                artifact = artifact with
                {
                    Callables = artifact.Callables.ReplaceReference(
                        artifact.Callables.Single(),
                        artifact.Callables.Single() with
                        {
                            Total = total,
                        }
                    ),
                };
            }
        }
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var native = await NativeEffectSiteVerifier.VerifyAsync(
            preparations.Single(),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(native.Outcome, Is.Null);
        Assert.That(native.Reason, Is.EqualTo(initialization ? WorkerClaimReason.UnsupportedBody : WorkerClaimReason.UnsupportedContract));
    }

    [Test]
    public async Task CaughtFaultAllocationIsConfirmedByCompiledCSharp()
    {
        const string source =
            "using SharpProof.Attributes; public static class C { "
            + "[ZeroAllocations, System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoOptimization)] "
            + "public static int Target(int x) { try { return 10 / x; } catch (System.DivideByZeroException) { return x; } } }";
        var native = await NativeEffectSiteVerifier.VerifyAsync(
            Prepare(source),
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(native.Outcome, Is.Not.TypeOf<ProvenOutcome>());
        Assert.That(AllocatedBytes(source, 0), Is.GreaterThan(0));
    }

    [TestCase("scalar-type")]
    [TestCase("foreign-type")]
    [TestCase("foreign-site")]
    public void AllocationEventsRequireAnOwnedReferenceTypeAndSite(string mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);

        var factory = new IrFactory();
        var foreign = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var block = builder.CreateBlock();
        var type =
            mutation == "scalar-type" ? factory.IntegerType
            : mutation == "foreign-type" ? foreign.ObjectType
            : factory.ObjectType;
        var site = mutation == "foreign-site" ? foreign.CreateOperation("foreign") : factory.CreateOperation("owned");

        Assert.Throws<ArgumentException>(new Action(() => builder.Allocate(block, site, type)));
    }

    private static long AllocatedBytes(string source, int input)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var image = new MemoryStream();
        Assert.That(TestCompilation.Create("NativeAllocationRuntime", source).Emit(image).Success, Is.True);
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("NativeAllocationOracle", isCollectible: true);
        try
        {
            var method = context.LoadFromStream(image).GetType("C")!.GetMethod("Target")!;
            var run = method.CreateDelegate<Func<int, int>>();
            for (var repeat = 0; repeat < 3; repeat++)
            {
                try
                {
                    run(input);
                }
                catch (NullReferenceException) { }
            }
            var before = GC.GetAllocatedBytesForCurrentThread();
            for (var repeat = 0; repeat < 32; repeat++)
            {
                try
                {
                    run(input);
                }
                catch (NullReferenceException) { }
            }
            return GC.GetAllocatedBytesForCurrentThread() - before;
        }
        finally
        {
            context.Unload();
        }
    }

    [TestCase("x")]
    [TestCase("new object()")]
    public async Task AllocationValuesHaveFreshNonnullIdentitiesAndMatchRuntime(string value)
    {
        ArgumentNullException.ThrowIfNull(value);

        var source =
            "using SharpProof.Attributes; public static class C { [EnforcePure, ZeroAllocations] "
            + "public static bool Target(object input, int x) { Contract.Ensures(Contract.Result<bool>()); "
            + "object first = "
            + value
            + "; object second = "
            + value
            + "; return first != null && first != input && first != second; } }";
        var preparation = Prepare(source);

        Assert.That(
            (
                await NativeEffectSiteVerifier.VerifyAsync(
                    preparation,
                    new WorkerBudgets(),
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            ).Outcome,
            Is.TypeOf<RefutedOutcome>()
        );
        Assert.That(
            (
                await NativeEffectSiteVerifier.VerifyPurityAsync(
                    preparation,
                    new WorkerBudgets(),
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            ).Outcome,
            Is.TypeOf<ProvenOutcome>()
        );
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                PassiveCallableArtifactAdapter.Enroll(preparation)!,
                out var plan,
                out var failure,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            failure.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);

        Assert.That(
            (await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken)).Outcome,
            Is.TypeOf<ProvenOutcome>()
        );
        Assert.That(
            preparation
                .Total!.Program.Blocks.SelectMany(block => block.Instructions)
                .OfType<IrAllocationInstruction>()
                .All(allocation => allocation.Target != null),
            Is.True
        );

        using var image = new MemoryStream();
        var runtimeSource = source.Replace("Contract.Ensures(Contract.Result<bool>()); ", "", StringComparison.Ordinal);

        Assert.That(TestCompilation.Create("AllocationIdentityRuntime", runtimeSource).Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new System.Runtime.Loader.AssemblyLoadContext("AllocationIdentityRuntime", isCollectible: true);
        try
        {
            var run = runtime.LoadFromStream(image).GetType("C")!.GetMethod("Target")!.CreateDelegate<Func<object, int, bool>>();
            Assert.That(run(new object(), 1), Is.True);
            Assert.That(run(null!, 0), Is.True);
        }
        finally
        {
            runtime.Unload();
        }
    }

    [Test]
    public void BoxingEvaluatesFaultingOperandBeforeAllocation()
    {
        var preparation = Prepare(
            "using SharpProof.Attributes; public static class C { [ZeroAllocations] "
                + "public static object Target(int x) { return (object)(10 / x); } }"
        );
        var total = preparation.Total!;
        var allocations = 0;
        var execution = new IrProgramInterpreter(total.Program.Factory).Execute(
            total.Program,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
                total.Parameters.Single().Entry,
                total.Program.Factory.CreateIntegerValue(total.Program.Factory.IntegerType, 0L)
            ),
            10000,
            new IrProgramReplayOptions(_ => null) { AllocationObserver = _ => allocations++ }
        );

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(execution.Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
        Assert.That(allocations, Is.Zero);
    }

    [Test]
    public void AllocationTargetsRequireMatchingOwnedReferenceStorage()
    {
        var factory = new IrFactory();
        var foreign = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var block = builder.CreateBlock();
        var site = factory.CreateOperation("allocation");

        Assert.Throws<ArgumentException>(
            new Action(() => builder.Allocate(block, site, factory.ObjectType, factory.CreateVariable("wrong", factory.IntegerType)))
        );
        Assert.Throws<ArgumentException>(
            new Action(() => builder.Allocate(block, site, factory.ObjectType, foreign.CreateVariable("foreign", foreign.ObjectType)))
        );
    }

    [TestCase("new object();")]
    [TestCase("System.Action action = new System.Action(Sink);")]
    [TestCase("string text = string.Concat(value == 0 ? \"a\" : \"b\", \"c\");")]
    [TestCase("int[] values = new int[2];")]
    [TestCase("int[] values = new int[] { 1, -2 };")]
    public async Task SourceHelperAllocationSurvivesExpansionAndMatchesRuntime(string allocation)
    {
        ArgumentNullException.ThrowIfNull(allocation);

        var source =
            "using SharpProof.Attributes; public static class C { "
            + "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.NoOptimization)] "
            + "private static int Helper(int value) { "
            + allocation
            + " value++; return value; } private static void Sink() {} "
            + "[ZeroAllocations] public static int Target(int x) { return Helper(x); } }";
        var preparation = Prepare(source);
        var result = await NativeEffectSiteVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.TypeOf<RefutedOutcome>(), result.Reason.ToString());
        Assert.That(result.AllocationWitness, Is.Not.Null);
        Assert.That(AllocatedBytes(source, (int)result.EntryModel.Values.Single().IntegerNumericValue), Is.GreaterThan(0));
    }

    [TestCase("return Count();", true, 0)]
    [TestCase("return Count(1, 2);", false, 2)]
    [TestCase("return First(1, 2);", false, 1)]
    [TestCase("return Count(new int[0]);", false, 0)]
    [TestCase("return Capture() == Capture() ? 1 : 0;", true, 1)]
    [TestCase("return Capture() == new int[0] ? 1 : 0;", false, 0)]
    public async Task ParamsArraysMatchCompiledAllocationsAndContents(string body, bool cachedEmpty, int expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        var ensures = "Contract.Ensures(Contract.Result<int>() == " + expected + "); ";
        var source =
            "using SharpProof.Attributes; public static class C { "
            + "static int Count(params int[] values) => values.Length; static int First(params int[] values) => values[0]; "
            + "static int[] Capture(params int[] values) => values; [ZeroAllocations] public static int Target(int x) { "
            + ensures
            + body
            + " } }";
        var preparation = Prepare(source);
        var native = await NativeEffectSiteVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        if (cachedEmpty)
        {
            Assert.That(native.Outcome, Is.Null);
            Assert.That(native.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
            Assert.That(native.AllocationWitness, Is.Null);
        }
        else
        {
            Assert.That(native.Outcome, Is.TypeOf<RefutedOutcome>(), native.Reason.ToString());
        }

        Assert.That(
            AllocatedBytes(
                source.Replace(ensures, "", StringComparison.Ordinal),
                cachedEmpty ? 0 : (int)native.EntryModel.Values.Single().IntegerNumericValue
            ),
            cachedEmpty ? Is.Zero : Is.GreaterThan(0)
        );
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                PassiveCallableArtifactAdapter.Enroll(preparation)!,
                out var plan,
                out var failure,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            failure.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);

        Assert.That(
            (await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken)).Outcome,
            Is.TypeOf<ProvenOutcome>()
        );
    }

    private static CompilerCallablePreparation Prepare(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var json = CompilerManifestArtifactJson.SerializeProducerValidated(
            CompilerTotalCallableArtifactTests.CreateArtifact(source),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        CompilerManifestArtifactJson.DeserializePrepared(
            json,
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        return preparations.Single();
    }
}
