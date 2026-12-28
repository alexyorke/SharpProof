using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Frontend;
using SharpProof.Fuzz;
using SharpProof.Ir;

namespace SharpProof.Fuzz.Test;

[TestFixture]
public sealed class TotalProgramSourceReplayTests
{
    [Test]
    public async Task OrdinaryIdentityUsesActualCompilerInterpreterAndNativeProofs()
    {
        const string member = "public static long Target0(long value) => value;";
        var reference = await ObserveActualSourceAsync([member], ["Target0"]);

        Assert.That(reference.Values, Is.EqualTo(ImmutableArray.Create<object?>(7L)));
        Assert.That(reference.Classifications[0].Exact, Is.True);

        var replay = new TotalProgramSourceReplay(12345);
        await replay.CompareBatchAsync([new(member, [7L], false)], 0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(replay.Result, Is.EqualTo(new TotalProgramSourceResult(1, 1, 1, 1, 0, ImmutableArray<FuzzFailure>.Empty)));
    }

    [Test]
    public async Task ExistingLoopPostconditionStrategyUsesItsActualCurrentParameter()
    {
        const string member =
            "public static long Target0(long value) { " + "for (int i = 0; i < 2; i++) value = unchecked(value + 1); return value; }";
        var reference = await ObserveActualSourceAsync([member], ["Target0"]);

        Assert.That(reference.Values, Is.EqualTo(ImmutableArray.Create<object?>(9L)));
        Assert.That(reference.Classifications[0].Exact, Is.True);

        var replay = new TotalProgramSourceReplay(12346);
        await replay.CompareBatchAsync([new(member, [7L], true)], 0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(replay.Result, Is.EqualTo(new TotalProgramSourceResult(1, 1, 1, 1, 0, ImmutableArray<FuzzFailure>.Empty)));
    }

    [Test]
    public async Task OrdinaryLockReturnsNormallyAndRetainsItsActualUnsupportedInterpreterExit()
    {
        var member = LockMember(0);
        var reference = await ObserveActualSourceAsync([member], ["Target0"]);

        Assert.That(reference.Values, Is.EqualTo(ImmutableArray.Create<object?>(7L)));
        Assert.That(reference.Classifications[0].Exact, Is.True);
        Assert.That(reference.Classifications[0].Execution, Is.EqualTo(IrProgramExecutionStatus.Unsupported));

        var replay = new TotalProgramSourceReplay(12347);
        await replay.CompareBatchAsync([new(member, [7L], false)], 0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        var result = replay.Result;

        Assert.That(result.Cases, Is.EqualTo(1));
        Assert.That(result.Agreements, Is.Zero);
        Assert.That(result.NativeProofs, Is.Zero);
        Assert.That(result.NativeRefutations, Is.Zero);
        Assert.That(result.ExceptionalExits, Is.Zero);
        Assert.That(result.Failures, Has.Length.EqualTo(1));

        var reproducer = member + "\n// inputs: [7]";

        Assert.That(
            result.Failures[0],
            Is.EqualTo(new FuzzFailure(0, 12347, "total-program", reproducer, reproducer, "Target0: compiled/original disagreement"))
        );
    }

    // A handler's named exception variable lowers as an unconstrained reference, so the program is complete
    // and a path that avoids the handler agrees with the compiled program.
    [Test]
    public async Task ActualCatchVariableLowersCompletely()
    {
        const string member =
            "public static long Target0(long value) { " + "try { return 49L / value; } catch (System.Exception error) { return 0; } }";
        var reference = await ObserveActualSourceAsync([member], ["Target0"]);

        Assert.That(reference.Values, Is.EqualTo(ImmutableArray.Create<object?>(7L)));
        Assert.That(reference.Classifications[0].Exact, Is.True);

        var replay = new TotalProgramSourceReplay(12353);
        await replay.CompareBatchAsync([new(member, [7L], false)], 0, cancellationToken: TestContext.CurrentContext.CancellationToken);
        var result = replay.Result;

        Assert.That(result.Cases, Is.EqualTo(1));
        Assert.That(result.Failures, Is.Empty);
    }

    [Test]
    public async Task ActualLambdaRetainsItsIncompleteProgramClassification()
    {
        const string member =
            "public static long Target0(long value) { " + "System.Func<long, long> divide = x => 49L / x; return divide(value); }";
        var reference = await ObserveActualSourceAsync([member], ["Target0"]);

        Assert.That(reference.Values, Is.EqualTo(ImmutableArray.Create<object?>(7L)));
        Assert.That(reference.Classifications[0].Exact, Is.False);

        var replay = new TotalProgramSourceReplay(12351);
        await replay.CompareBatchAsync([new(member, [7L], false)], 0, cancellationToken: TestContext.CurrentContext.CancellationToken);
        var result = replay.Result;

        Assert.That(result.Cases, Is.EqualTo(1));
        Assert.That(result.Agreements, Is.Zero);
        Assert.That(result.NativeProofs, Is.Zero);
        Assert.That(result.NativeRefutations, Is.Zero);
        Assert.That(result.Failures, Has.Length.EqualTo(1));

        const string reproducer = member + "\n// inputs: [7]";

        Assert.That(
            result.Failures[0],
            Is.EqualTo(
                new FuzzFailure(
                    0,
                    12351,
                    "total-program",
                    reproducer,
                    reproducer,
                    "Target0: incomplete " + reference.Classifications[0].Abstention
                )
            )
        );
    }

    [Test]
    public async Task ActualConstantOverflowReportsItsRealCompilerDiagnostic()
    {
        const string member = "public static long Target0(long value) => long.MaxValue + 1L;";
        var compilation = Compile([member]);
        var emission = GeneratedCompilationEmitter.Emit(compilation, TestContext.CurrentContext.CancellationToken);
        using var image = emission.Image;

        Assert.That(emission.Emit.Success, Is.False);
        Assert.That(
            emission
                .Emit.Diagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Select(diagnostic => diagnostic.Id),
            Does.Contain("CS0220")
        );
        Assert.That(
            compilation
                .GetDiagnostics()
                .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
                .Select(diagnostic => diagnostic.Id),
            Does.Contain("CS0220")
        );

        var replay = new TotalProgramSourceReplay(12348);
        Func<Task> compare = () =>
            replay.CompareBatchAsync([new(member, [7L], false)], 0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        await Assert.ThatAsync(compare, Throws.TypeOf<InvalidOperationException>().With.Message.Contains("CS0220"));
    }

    [Test]
    public async Task ActualExtraTargetFailsTheOwnedCaseUniverseBoundary()
    {
        const string member = "public static long Target0(long value) => value; " + "public static long Target1(long value) => value + 1L;";
        var reference = await ObserveActualSourceAsync([member], ["Target0", "Target1"]);

        Assert.That(reference.Values, Is.EqualTo(ImmutableArray.Create<object?>(7L, 8L)));
        Assert.That(reference.Classifications, Has.Length.EqualTo(2));
        Assert.That(reference.Classifications.All(item => item.Exact), Is.True);

        var replay = new TotalProgramSourceReplay(12349);
        Func<Task> compare = () =>
            replay.CompareBatchAsync([new(member, [7L], false)], 0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        await Assert.ThatAsync(
            compare,
            Throws
                .TypeOf<InvalidOperationException>()
                .With.Message.EqualTo("Generated Total method count does not match its case universe.")
        );
    }

    [Test]
    public async Task ActualUnsupportedCasesKeepTheExistingRetentionCapAcrossBatches()
    {
        var members = Enumerable.Range(0, 65).Select(LockMember).ToImmutableArray();
        var names = Enumerable.Range(0, 65).Select(index => "Target" + index).ToImmutableArray();
        var reference = await ObserveActualSourceAsync(members, names);

        Assert.That(reference.Values, Has.Length.EqualTo(65));
        Assert.That(reference.Values, Is.All.EqualTo(7L));
        Assert.That(reference.Classifications.All(item => item.Exact && item.Execution == IrProgramExecutionStatus.Unsupported), Is.True);

        var replay = new TotalProgramSourceReplay(12350);
        var cases = members.Select(member => new TotalProgramSourceCase(member, [7L], false)).ToImmutableArray();
        await replay.CompareBatchAsync(
            cases.Take(33).ToImmutableArray(),
            0,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        await replay.CompareBatchAsync(
            cases.Skip(33).ToImmutableArray(),
            33,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        var result = replay.Result;

        Assert.That(result.Cases, Is.EqualTo(65));
        Assert.That(result.Agreements, Is.Zero);
        Assert.That(result.NativeProofs, Is.Zero);
        Assert.That(result.NativeRefutations, Is.Zero);
        Assert.That(result.ExceptionalExits, Is.Zero);
        Assert.That(FuzzRunner.MaximumRetainedFailures, Is.EqualTo(64));
        Assert.That(result.Failures, Has.Length.EqualTo(64));
        for (var index = 0; index < result.Failures.Length; index++)
        {
            var reproducer = members[index] + "\n// inputs: [7]";
            Assert.That(
                result.Failures[index],
                Is.EqualTo(
                    new FuzzFailure(
                        index,
                        12350,
                        "total-program",
                        reproducer,
                        reproducer,
                        names[index] + ": compiled/original disagreement"
                    )
                )
            );
        }
    }

    private static string LockMember(int index)
    {
        return "public static long Target" + index + "(long value) { lock (new object()) { return value; } }";
    }

    private static CSharpCompilation Compile(ImmutableArray<string> members)
    {
        if (members.IsDefault)
        {
            throw new ArgumentException("Array must be initialized.", nameof(members));
        }
        var tree = CSharpSyntaxTree.ParseText(
            "public static class TotalGenerated { " + string.Join("\n", members) + " }",
            new CSharpParseOptions(LanguageVersion.CSharp12),
            "total-source-replay-control.cs"
        );
        return CSharpCompilation.Create(
            "TotalSourceReplayControl",
            [tree],
            TestMetadataReferences.SortedDistinctPlatform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, optimizationLevel: OptimizationLevel.Release)
        );
    }

    private static async Task<(
        ImmutableArray<object?> Values,
        ImmutableArray<(bool Exact, string Abstention, IrProgramExecutionStatus? Execution)> Classifications
    )> ObserveActualSourceAsync(ImmutableArray<string> members, ImmutableArray<string> names)
    {
        if (names.IsDefault)
        {
            throw new ArgumentException("Array must be initialized.", nameof(names));
        }
        if (members.IsDefault)
        {
            throw new ArgumentException("Array must be initialized.", nameof(members));
        }
        var compilation = Compile(members);
        var emission = GeneratedCompilationEmitter.Emit(compilation, TestContext.CurrentContext.CancellationToken);
        using var image = emission.Image;
        Assert.That(emission.Emit.Success, Is.True, string.Join("\n", emission.Emit.Diagnostics));
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var methods = ImmutableDictionaryCapture.Create(
            (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
                .DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
                .Where(method => method.Identifier.ValueText.StartsWith("Target", StringComparison.Ordinal)),
            method => method.Identifier.ValueText,
            static item => item
        );
        Assert.That(methods.Keys, Is.EquivalentTo(names));
        var context = new AssemblyLoadContext("TotalSourceReplayControl", isCollectible: true);
        try
        {
            image.Position = 0;
            var runtime = context.LoadFromStream(image).GetType("TotalGenerated")!;
            var values = ImmutableArray.CreateBuilder<object?>(names.Length);
            var classifications = ImmutableArray.CreateBuilder<(bool Exact, string Abstention, IrProgramExecutionStatus? Execution)>(
                names.Length
            );
            for (var index = 0; index < names.Length; index++)
            {
                var name = names[index];
                values.Add(runtime.GetMethod(name, BindingFlags.Public | BindingFlags.Static)!.Invoke(null, [7L]));
                var method = methods[name];
                var factory = new IrFactory();
                var declared = (IMethodSymbol)model.GetDeclaredSymbol(method)!;
                var loweringContext = new TotalLoweringContext(factory, declared);
                var lowering = RoslynProgramLowering.LowerCandidate(
                    ControlFlowGraph.Create(method, model)!,
                    loweringContext,
                    TestContext.CurrentContext.CancellationToken
                );
                IrProgramExecutionStatus? execution = null;
                if (lowering.IsExact)
                {
                    var entries = ImmutableDictionaryCapture.Create(
                        loweringContext.Parameters,
                        binding => binding.Entry,
                        binding => factory.CreateIntegerValue(factory.GetVariableInfo(binding.Entry).Type, 7L)
                    );
                    execution = new IrProgramInterpreter(factory).Execute(lowering.Program, entries).Status;
                }
                classifications.Add((lowering.IsExact, lowering.Classification.Abstention.ToString(), execution));
            }
            return (values.ToImmutable(), classifications.ToImmutable());
        }
        finally
        {
            context.Unload();
        }
    }
}
