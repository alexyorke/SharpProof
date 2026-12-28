using System.Collections.Immutable;
using System.Numerics;
using System.Reflection;
using Microsoft.Z3;
using IrVarId = SharpProof.Ir.ScopedIrId<SharpProof.Ir.IrVariableTag>;
using Goal = SharpProof.Smt.Goal;

namespace SharpProof.Smt.Test;

[TestFixture]
public sealed class CallableSolverSessionTests
{
    [TestCase(8U, 24U)]
    [TestCase(11U, 53U)]
    public void FloatingPointGuardsExcludeNaNInTheIsolatedTheory(uint exponent, uint significand)
    {
        using var context = new Context();
        using var solver = context.MkSolver("QF_FP");
        using var owner = new Z3ExpressionOwner();
        using var sort = context.MkFPSort(exponent, significand);
        var x = (FPExpr)owner.Own(context.MkConst("x", sort));
        var y = (FPExpr)owner.Own(context.MkConst("y", sort));
        var nan = owner.Own(context.MkFPIsNaN(x));
        var infinity = owner.Own(context.MkFPIsInfinite(x));
        var equal = owner.Own(context.MkFPEq(x, y));
        var negative = owner.Own(context.MkFPIsNegative(x));
        var positive = owner.Own(context.MkFPIsPositive(x));
        var comparisons = new Dictionary<Microsoft.CodeAnalysis.Operations.BinaryOperatorKind, BoolExpr>
        {
            [Microsoft.CodeAnalysis.Operations.BinaryOperatorKind.Equals] = equal,
            [Microsoft.CodeAnalysis.Operations.BinaryOperatorKind.NotEquals] = owner.Own(context.MkNot(equal)),
            [Microsoft.CodeAnalysis.Operations.BinaryOperatorKind.LessThan] = owner.Own(context.MkFPLt(x, y)),
            [Microsoft.CodeAnalysis.Operations.BinaryOperatorKind.LessThanOrEqual] = owner.Own(context.MkFPLEq(x, y)),
            [Microsoft.CodeAnalysis.Operations.BinaryOperatorKind.GreaterThan] = owner.Own(context.MkFPGt(x, y)),
            [Microsoft.CodeAnalysis.Operations.BinaryOperatorKind.GreaterThanOrEqual] = owner.Own(context.MkFPGEq(x, y))
        };
        var predicates = new Dictionary<string, BoolExpr>(StringComparer.Ordinal)
        {
            ["IsNaN"] = nan,
            ["IsFinite"] = owner.Own(context.MkNot(owner.Own(context.MkOr(nan, infinity)))),
            ["IsInfinity"] = infinity,
            ["IsNegativeInfinity"] = owner.Own(context.MkAnd(infinity, negative)),
            ["IsPositiveInfinity"] = owner.Own(context.MkAnd(infinity, positive))
        };
        foreach (var taken in new[] { false, true })
        {
            foreach (var pair in comparisons)
            {
                var branch = taken ? pair.Value : owner.Own(context.MkNot(pair.Value));
                var excludes = SharpProof.Frontend.CSharpOperationSemantics.ExcludesNaN(pair.Key, taken);
                Assert.That(solver.Check(nan, branch), Is.EqualTo(excludes ? Status.UNSATISFIABLE : Status.SATISFIABLE));
                Assert.That(solver.Check(owner.Own(context.MkFPIsNaN(y)), branch), Is.EqualTo(excludes ? Status.UNSATISFIABLE : Status.SATISFIABLE));
            }
            foreach (var pair in predicates)
            {
                var branch = taken ? pair.Value : owner.Own(context.MkNot(pair.Value));
                var excludes = SharpProof.Frontend.CSharpOperationSemantics.ExcludesNaN(pair.Key, taken);
                Assert.That(solver.Check(nan, branch), Is.EqualTo(excludes ? Status.UNSATISFIABLE : Status.SATISFIABLE));
            }
        }
    }

    [TestCase(32, true, 2147483647UL, 2147483648UL)]
    [TestCase(64, false, ulong.MaxValue, 0UL)]
    public async Task ArithmeticWrapsAtTheDeclaredWidth(int width, bool isSigned, ulong input, ulong expected)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(width, isSigned);
        var x = factory.CreateVariable("x", type);
        var term = factory.Binary(IrBinaryOperator.Add, factory.Variable(x), factory.IntegerBits(type, 1));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var outcome = await new ProofKernel(session).VerifyAsync(Query(factory,
            [Assume(factory, Equal(factory, factory.Variable(x), factory.IntegerBits(type, input)))],
            Equal(factory, term, factory.IntegerBits(type, expected))), TestContext.CurrentContext.CancellationToken);
        Assert.That(outcome, Is.TypeOf<ProvenOutcome>());
        Assert.That(session.ConsumedResourceCount, Is.GreaterThan(0));
    }

    [TestCase(true, true)]
    [TestCase(false, false)]
    public async Task SignedAndUnsignedComparisonsUseTheirOwnOrdering(bool isSigned, bool less)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(8, isSigned);
        var x = factory.CreateVariable("x", type);
        var predicate = factory.Binary(IrBinaryOperator.LessThan, factory.Variable(x), factory.IntegerBits(type, 127));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var result = await session.CheckAsync(Query(factory,
            [Assume(factory, Equal(factory, factory.Variable(x), factory.IntegerBits(type, 128)))],
            Equal(factory, predicate, factory.Boolean(less))), TestContext.CurrentContext.CancellationToken);
        Assert.That(result.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
    }

    // A widened sum with a constant is encoded linearly in the widened
    // operand. For every operand it must equal the widening of the wrapped
    // narrow sum, which y names here without a cast over the sum.
    [TestCase(true, false, true)]
    [TestCase(true, true, true)]
    [TestCase(false, false, true)]
    [TestCase(false, true, true)]
    [TestCase(true, false, false)]
    [TestCase(true, true, false)]
    [TestCase(false, false, false)]
    [TestCase(false, true, false)]
    public async Task WidenedConstantSumEqualsTheWidenedWrappedSum(bool isSigned, bool constantFirst, bool normalize)
    {
        foreach (var op in new[] { IrBinaryOperator.Add, IrBinaryOperator.Subtract })
        {
            if (constantFirst && op == IrBinaryOperator.Subtract)
            { continue; }
            foreach (var k in new[] { 0UL, 1UL, 2UL, 127UL, 128UL, 254UL, 255UL })
            {
                var factory = new IrFactory();
                var source = factory.GetOrCreateIntegerType(8, isSigned);
                var target = factory.GetOrCreateIntegerType(16, true);
                var x = factory.CreateVariable("x", source);
                var y = factory.CreateVariable("y", source);
                var constant = factory.IntegerBits(source, k);
                var sum = constantFirst ? factory.Binary(op, constant, factory.Variable(x)) : factory.Binary(op, factory.Variable(x), constant);
                var wrapped = constantFirst ? factory.Binary(op, factory.IntegerBits(source, k), factory.Variable(x))
                    : factory.Binary(op, factory.Variable(x), factory.IntegerBits(source, k));
                using var session = new CallableSolverSession(factory, new IrSmtBackendOptions()) { NormalizeQueries = normalize };
                var outcome = await new ProofKernel(session).VerifyAsync(Query(factory,
                    [Assume(factory, Equal(factory, factory.Variable(y), wrapped))],
                    Equal(factory, factory.Cast(target, sum), factory.Cast(target, factory.Variable(y)))), TestContext.CurrentContext.CancellationToken);
                Assert.That(outcome, Is.TypeOf<ProvenOutcome>(), () => op + " " + k);
            }
        }
    }

    [TestCase(8, true, 255UL, 64, false, ulong.MaxValue)]
    [TestCase(8, false, 255UL, 32, true, 255UL)]
    [TestCase(64, false, ulong.MaxValue, 8, true, 255UL)]
    [TestCase(32, true, 2147483648UL, 32, false, 2147483648UL)]
    public async Task CastsExtendBySourceSignednessAndTruncateBits(int sourceWidth, bool sourceSigned, ulong input,
        int targetWidth, bool targetSigned, ulong expected)
    {
        var factory = new IrFactory();
        var source = factory.GetOrCreateIntegerType(sourceWidth, sourceSigned);
        var target = factory.GetOrCreateIntegerType(targetWidth, targetSigned);
        var x = factory.CreateVariable("x", source);
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var outcome = await new ProofKernel(session).VerifyAsync(Query(factory,
            [Assume(factory, Equal(factory, factory.Variable(x), factory.IntegerBits(source, input)))],
            Equal(factory, factory.Cast(target, factory.Variable(x)), factory.IntegerBits(target, expected))), TestContext.CurrentContext.CancellationToken);
        Assert.That(outcome, Is.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task InactiveBodyAssumptionsAndPreviousGoalsDoNotLeakIntoLaterQueries()
    {
        var factory = new IrFactory();
        var flag = factory.CreateVariable("flag", factory.BooleanType);
        var positive = Assume(factory, factory.Variable(flag));
        var negative = Assume(factory, factory.Unary(IrUnaryOperator.Not, factory.Variable(flag)));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var contradictory = await session.CheckAsync(Query(factory, [positive, negative], factory.Boolean(false)), TestContext.CurrentContext.CancellationToken);
        Assert.That(contradictory.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
        ImmutableArray<int> contradictoryIndices = [0, 1];
        Assert.That(contradictory.UnsatCore, Is.EquivalentTo(contradictoryIndices));
        var feasible = await session.CheckAsync(Query(factory, [positive], factory.Boolean(false)), TestContext.CurrentContext.CancellationToken);
        Assert.That(feasible.Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
        Assert.That(feasible.Model!.Assignments[flag].Boolean, Is.True);
        var first = Query(factory, [], factory.Variable(flag));
        var second = Query(factory, [], factory.Unary(IrUnaryOperator.Not, factory.Variable(flag)));
        foreach (var query in ImmutableArray.Create(first, second, first))
        {
            var result = await session.CheckAsync(query, TestContext.CurrentContext.CancellationToken);
            Assert.That(result.Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
            Assert.That(new IrInterpreter(factory).Evaluate(query.Goal.Predicate, result.Model!.Assignments).Value!.Boolean, Is.False);
        }
    }

    [Test]
    [Explicit("Run on an isolated benchmark host with the pinned solver.")]
    public async Task ScalarNormalizationOverhead()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(32, true);
        var queries = new List<VerificationQuery>();
        for (var i = 1; i <= 128; i++)
        {
            var variable = factory.Variable(factory.CreateVariable("v" + i, type));
            var limit = factory.IntegerBits(type, (ulong)i);
            var bound = factory.Binary(IrBinaryOperator.LessThanOrEqual, variable, limit);
            var exact = Equal(factory, variable, limit);
            var goal = factory.Binary(IrBinaryOperator.GreaterThan, variable, factory.IntegerBits(type, 0));
            queries.Add(Query(factory, [Assume(factory, bound), Assume(factory, exact)], goal));
        }
        var cancellation = TestContext.CurrentContext.CancellationToken;
        async Task<long> Measure(bool normalize)
        {
            using var session = new CallableSolverSession(factory, new IrSmtBackendOptions())
            { NormalizeQueries = normalize, CacheProofs = false };
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var query in queries)
            {
                var result = await session.CheckAsync(query, cancellation);
                if (result.Status != BackendCheckStatus.Unsatisfiable)
                { throw new InvalidOperationException("Benchmark query did not prove its goal."); }
            }
            return System.Diagnostics.Stopwatch.GetTimestamp() - started;
        }
        // Warm both paths before measuring tiered code. Compare each run to
        // its adjacent control so changes in host load affect both samples.
        for (var i = 0; i < 4; i++)
        {
            await Measure(false);
            await Measure(true);
        }
        var overheads = new double[31];
        var normalizationCosts = new double[overheads.Length];
        var meter = new SmtQueryResourceMeter(IrSmtBackendOptions.DefaultQueryRlimit, cancellation);
        for (var i = 0; i < overheads.Length; i++)
        {
            long baseline;
            long normalized;
            if (i % 2 == 0)
            {
                baseline = await Measure(false);
                normalized = await Measure(true);
            }
            else
            {
                normalized = await Measure(true);
                baseline = await Measure(false);
            }
            overheads[i] = (double)normalized / baseline - 1;
            // Measure the work of the normalizer itself even when the
            // normalized query avoids a native check. The end-to-end savings
            // must not hide an expensive canonicalization pass.
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var query in queries)
            {
                if (ScalarQueryNormalizer.Normalize(query, meter) is null)
                { throw new InvalidOperationException("The benchmark query was not normalized."); }
            }
            var direct = System.Diagnostics.Stopwatch.GetTimestamp() - started;
            normalizationCosts[i] = (double)direct / baseline;
            await TestContext.Out.WriteLineAsync($"Pair {i}: baseline={baseline} ticks, normalized={normalized} ticks, direct={direct} ticks".AsMemory(), cancellation);
        }
        Array.Sort(overheads);
        Array.Sort(normalizationCosts);
        var overhead = overheads[overheads.Length / 2];
        var normalizationCost = normalizationCosts[normalizationCosts.Length / 2];
        await TestContext.Out.WriteLineAsync($"Median normalization overhead: {overhead:P3}".AsMemory(), cancellation);
        await TestContext.Out.WriteLineAsync($"Median direct normalization cost: {normalizationCost:P3}".AsMemory(), cancellation);
        await TestContext.Out.WriteLineAsync($"Paired overhead quartiles: {overheads[7]:P3}, {overheads[23]:P3}; direct cost quartiles: {normalizationCosts[7]:P3}, {normalizationCosts[23]:P3}".AsMemory(), cancellation);
        // Keep the cache measurement separate from all 31 uncached pairs.
        using var cached = new CallableSolverSession(factory, new IrSmtBackendOptions());
        async Task<long> MeasureCache()
        {
            var start = System.Diagnostics.Stopwatch.GetTimestamp();
            foreach (var query in queries)
            {
                var result = await cached.CheckAsync(query, cancellation);
                if (result.Status != BackendCheckStatus.Unsatisfiable)
                { throw new InvalidOperationException("Cached verification changed the proof outcome."); }
            }
            return System.Diagnostics.Stopwatch.GetTimestamp() - start;
        }
        var cold = await MeasureCache();
        Assert.That(cached.ProofCacheHits, Is.Zero);
        var warm = await MeasureCache();
        Assert.That(cached.ProofCacheHits, Is.EqualTo(queries.Count));
        await TestContext.Out.WriteLineAsync($"Cache: cold={cold} ticks, warm={warm} ticks, hits={cached.ProofCacheHits}/{queries.Count}, ticks per second={System.Diagnostics.Stopwatch.Frequency}".AsMemory(), cancellation);
        Assert.That(normalizationCost, Is.LessThan(0.008));
        Assert.That(overhead, Is.LessThan(0.008));
    }

    [TestCase(IrBinaryOperator.LessThan, true)]
    [TestCase(IrBinaryOperator.LessThanOrEqual, true)]
    [TestCase(IrBinaryOperator.GreaterThan, false)]
    [TestCase(IrBinaryOperator.GreaterThanOrEqual, false)]
    [TestCase(IrBinaryOperator.Equal, false)]
    [TestCase(IrBinaryOperator.NotEqual, true)]
    public async Task ReversingComparisonOperandsPreservesTheProof(int operation, bool valid)
    {
        var factory = new IrFactory();
        var variable = factory.Variable(factory.CreateVariable("x", factory.Integer(0).Type));
        var value = factory.Integer(2);
        var goal = factory.Binary((IrBinaryOperator)operation, factory.Integer(1), variable);
        var assumption = Assume(factory, Equal(factory, variable, value));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var result = await session.CheckAsync(Query(factory, [assumption], goal), TestContext.CurrentContext.CancellationToken);
        Assert.That(result.Status, Is.EqualTo(valid ? BackendCheckStatus.Unsatisfiable : BackendCheckStatus.Satisfiable));
    }

    [Test]
    public async Task IsolatedLinearSolverPreservesBooleanDependenciesAndProofOnlyResults()
    {
        var factory = new IrFactory();
        var x = factory.Variable(factory.CreateVariable("x", factory.Integer(0).Type));
        var flag = factory.Variable(factory.CreateVariable("flag", factory.BooleanType));
        var goal = factory.Binary(IrBinaryOperator.AndAlso, flag, Equal(factory, x, factory.Integer(1)));
        var query = new VerificationQuery(factory, [], new Goal(factory, goal, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)))
        { RequireModel = false };
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var result = await session.CheckAsync(query, TestContext.CurrentContext.CancellationToken);
        Assert.That(result.FailureReason, Is.EqualTo(BackendFailureReason.Incomplete));
        Assert.That(session.LinearChecks, Is.EqualTo(1));
        var unsupported = Equal(factory, factory.Binary(IrBinaryOperator.BitwiseXor, x, factory.Integer(1)), factory.Integer(0));
        var fallback = await session.CheckAsync(Query(factory, [], unsupported), TestContext.CurrentContext.CancellationToken);
        Assert.That(fallback.Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
        Assert.That(session.LinearChecks, Is.EqualTo(1));
        Assert.That(session.BitVectorChecks, Is.EqualTo(1));
    }

    [Test]
    public async Task BitVectorSlicePreservesDependentFactsAndRechecksIndependentContradictions()
    {
        var factory = new IrFactory();
        var x = factory.Variable(factory.CreateVariable("x", factory.Integer(0).Type));
        var y = factory.Variable(factory.CreateVariable("y", factory.Integer(0).Type));
        var z = factory.Variable(factory.CreateVariable("z", factory.Integer(0).Type));
        var square = factory.Binary(IrBinaryOperator.Multiply, x, y);
        var parity = factory.Binary(IrBinaryOperator.BitwiseAnd, square, factory.Integer(1));
        var odd = Equal(factory, parity, factory.Integer(1));
        var premises = new[]
        {
            Assume(factory, Equal(factory, x, y)),
            Assume(factory, Equal(factory, y, factory.Integer(3))),
            Assume(factory, Equal(factory, z, factory.Integer(0)))
        };
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var proof = await session.CheckAsync(Query(factory, premises, odd), cancellation);
        Assert.That(proof.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
        Assert.That(proof.UnsatCore, Is.EquivalentTo(ImmutableArray.Create(0, 1)));
        var opposite = factory.Unary(IrUnaryOperator.Not, odd);
        var impossible = await session.CheckAsync(Query(factory, [.. premises, Assume(factory, Equal(factory, z, factory.Integer(1)))],
            opposite), cancellation);
        Assert.That(impossible.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
        Assert.That(impossible.UnsatCore, Is.EquivalentTo(ImmutableArray.Create(2, 3)));
        Assert.That(session.BitVectorChecks, Is.EqualTo(3));
        Assert.That(session.LinearChecks, Is.Zero);
    }

    [Test]
    public async Task FlatComparisonKeysSortReorderedBoundsAndRemapEvidence()
    {
        var factory = new IrFactory();
        var x = factory.Variable(factory.CreateVariable("x", factory.Integer(0).Type));
        var bound = Assume(factory, factory.Binary(IrBinaryOperator.LessThanOrEqual, x, factory.Integer(4)));
        var exact = Assume(factory, Equal(factory, x, factory.Integer(1)));
        var goal = factory.Binary(IrBinaryOperator.GreaterThan, x, factory.Integer(0));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var first = await session.CheckAsync(Query(factory, [bound, exact], goal), cancellation);
        var second = await session.CheckAsync(Query(factory, [exact, bound], goal), cancellation);
        Assert.That(first.UnsatCore.Single(), Is.EqualTo(1));
        Assert.That(second.UnsatCore.Single(), Is.Zero);
        Assert.That(session.ProofCacheHits, Is.EqualTo(1));
    }

    [Test]
    public async Task ScalarSliceFollowsTransitiveDependenciesAndRechecksFeasibility()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(32, true);
        var x = factory.Variable(factory.CreateVariable("x", type));
        var y = factory.Variable(factory.CreateVariable("y", type));
        var z = factory.Variable(factory.CreateVariable("z", type));
        var one = factory.IntegerBits(type, 1);
        var zero = factory.IntegerBits(type, 0);
        var assumptions = new[]
        {
            Assume(factory, Equal(factory, z, one)),
            Assume(factory, Equal(factory, y, one)),
            Assume(factory, Equal(factory, x, y))
        };
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var result = await session.CheckAsync(Query(factory, assumptions, Equal(factory, x, one)), cancellation);
        Assert.That(result.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
        Assert.That(result.UnsatCore, Is.EquivalentTo(ImmutableArray.Create(1, 2)));
        Assert.That(session.LinearChecks, Is.EqualTo(1));
        var impossible = await session.CheckAsync(Query(factory, [.. assumptions, Assume(factory, Equal(factory, z, zero))],
            Equal(factory, x, zero)), cancellation);
        Assert.That(impossible.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
        Assert.That(impossible.UnsatCore, Is.EquivalentTo(ImmutableArray.Create(0, 3)));
        Assert.That(session.LinearChecks, Is.EqualTo(3));
    }

    [TestCase(true, 127UL, 128UL)]
    [TestCase(false, 255UL, 0UL)]
    public async Task LinearSolverPreservesWraparoundAndDoesNotLeakAssumptions(bool isSigned, ulong input, ulong expected)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(8, isSigned);
        var variable = factory.Variable(factory.CreateVariable("x", type));
        var sum = factory.Binary(IrBinaryOperator.Add, variable, factory.IntegerBits(type, 1));
        var goal = Equal(factory, sum, factory.IntegerBits(type, expected));
        var assumption = Assume(factory, Equal(factory, variable, factory.IntegerBits(type, input)));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var proof = await session.CheckAsync(Query(factory, [assumption], goal), cancellation);
        Assert.That(proof.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
        Assert.That(proof.UnsatCore.Single(), Is.Zero);
        var witness = await session.CheckAsync(Query(factory, [], goal), cancellation);
        Assert.That(witness.Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
        Assert.That(new IrInterpreter(factory).Evaluate(goal, witness.Model!.Assignments).Value!.Boolean, Is.False);
        Assert.That(session.LinearChecks, Is.EqualTo(2));
        var bitwise = factory.Binary(IrBinaryOperator.BitwiseAnd, variable, factory.IntegerBits(type, 1));
        var bits = await session.CheckAsync(Query(factory, [assumption], Equal(factory, bitwise, factory.IntegerBits(type, 1))), cancellation);
        Assert.That(bits.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
        Assert.That(session.LinearChecks, Is.EqualTo(2));
    }

    [Test]
    public async Task ReorderedSingleVariableComparisonsReturnTheCurrentEvidenceIndex()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(32, true);
        var variable = factory.Variable(factory.CreateVariable("x", type));
        var zero = factory.IntegerBits(type, 0);
        var one = factory.IntegerBits(type, 1);
        var two = factory.IntegerBits(type, 2);
        var exact = Assume(factory, Equal(factory, variable, one));
        var lower = Assume(factory, factory.Binary(IrBinaryOperator.LessThanOrEqual, zero, variable));
        var upper = Assume(factory, factory.Binary(IrBinaryOperator.GreaterThanOrEqual, two, variable));
        var goal = factory.Binary(IrBinaryOperator.LessThan, zero, variable);
        var reversed = factory.Binary(IrBinaryOperator.GreaterThan, variable, zero);
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var original = await session.CheckAsync(Query(factory, [upper, lower, exact], goal), cancellation);
        var reordered = await session.CheckAsync(Query(factory, [exact, lower, upper], reversed), cancellation);
        Assert.That(original.UnsatCore.Single(), Is.EqualTo(2));
        Assert.That(reordered.UnsatCore.Single(), Is.Zero);
        Assert.That(session.ProofCacheHits, Is.EqualTo(1));
        var changed = Assume(factory, Equal(factory, zero, variable));
        var witness = await session.CheckAsync(Query(factory, [changed, lower, upper], reversed), cancellation);
        Assert.That(witness.Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
        Assert.That(session.ProofCacheHits, Is.EqualTo(1));
    }

    [Test]
    public async Task ScalarProofReusePreservesSharingAndRemapsEvidence()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(32, true);
        var x = factory.Variable(factory.CreateVariable("x", type));
        var y = factory.Variable(factory.CreateVariable("y", type));
        var one = factory.IntegerBits(type, 1);
        var zero = factory.IntegerBits(type, 0);
        var irrelevant = Assume(factory, factory.Boolean(true));
        var first = Query(factory, [irrelevant, Assume(factory, Equal(factory, x, one))],
            factory.Binary(IrBinaryOperator.GreaterThan, factory.Binary(IrBinaryOperator.Add, x, one), zero));
        var second = Query(factory, [Assume(factory, Equal(factory, one, y)), irrelevant],
            factory.Binary(IrBinaryOperator.LessThan, zero, factory.Binary(IrBinaryOperator.Add, one, y)));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var original = await session.CheckAsync(first, cancellation);
        var reused = await session.CheckAsync(second, cancellation);
        Assert.That(original.UnsatCore.Single(), Is.EqualTo(1));
        Assert.That(reused.UnsatCore.Single(), Is.EqualTo(0));
        Assert.That(session.ProofCacheHits, Is.EqualTo(1));
        var changed = Query(factory, second.Assumptions, first.Goal.Predicate);
        var counterexample = await session.CheckAsync(changed, cancellation);
        Assert.That(counterexample.Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
        Assert.That(session.ProofCacheHits, Is.EqualTo(1));
    }

    [Test]
    public async Task CoreIndicesReferToCurrentAssumptionOrderAndDistinctEvidence()
    {
        var factory = new IrFactory();
        var flag = factory.CreateVariable("flag", factory.BooleanType);
        var positive = Assume(factory, factory.Variable(flag));
        var otherPositive = Assume(factory, factory.Variable(flag));
        var irrelevant = Assume(factory, factory.Boolean(true));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var first = await session.CheckAsync(Query(factory, [irrelevant, positive], factory.Variable(flag)), TestContext.CurrentContext.CancellationToken);
        ImmutableArray<int> secondIndex = [1];
        ImmutableArray<int> firstIndex = [0];
        Assert.That(first.UnsatCore, Is.EqualTo(secondIndex));
        var reordered = await session.CheckAsync(Query(factory, [positive, irrelevant], factory.Variable(flag)), TestContext.CurrentContext.CancellationToken);
        Assert.That(reordered.UnsatCore, Is.EqualTo(firstIndex));
        var differentEvidence = await session.CheckAsync(Query(factory, [irrelevant, otherPositive], factory.Variable(flag)), TestContext.CurrentContext.CancellationToken);
        Assert.That(differentEvidence.UnsatCore, Is.EqualTo(secondIndex));
        var trueGoal = await session.CheckAsync(Query(factory, [], factory.Boolean(true)), TestContext.CurrentContext.CancellationToken);
        Assert.That(trueGoal.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
        Assert.That(trueGoal.UnsatCore, Is.Empty);
    }

    [Test]
    public async Task ModelProjectionExcludesPreviousVariablesAndCompletesExplicitUnusedInputs()
    {
        var factory = new IrFactory();
        var old = factory.CreateVariable("old", factory.BooleanType);
        var current = factory.CreateVariable("current", factory.GetOrCreateIntegerType(64, false));
        var unusedBoolean = factory.CreateVariable("unused-boolean", factory.BooleanType);
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        await session.CheckAsync(Query(factory, [], factory.Variable(old)), TestContext.CurrentContext.CancellationToken);
        var result = await session.CheckAsync(Query(factory, [], factory.Boolean(false), [current, unusedBoolean]), TestContext.CurrentContext.CancellationToken);
        Assert.That(result.Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
        Assert.That(result.Model!.Assignments.Keys, Is.EquivalentTo(ImmutableArray.Create(current, unusedBoolean)));
        Assert.That(result.Model.Assignments[current].Type, Is.EqualTo(factory.GetVariableInfo(current).Type));
        Assert.That(result.Model.Assignments[unusedBoolean].Kind, Is.EqualTo(IrValueKind.Boolean));
    }

    [Test]
    public async Task Unsigned64ModelReplaysBoundInputThroughTheActualOriginalCall()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(64, false);
        var input = factory.CreateVariable("input", type);
        var bodyInput = factory.CreateVariable("body-input", type);
        var result = factory.CreateVariable("result", type);
        var member = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType, "Identity", type, true, [type]);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        builder.Havoc(entry, factory.CreateOperation(), IrHavocKind.Variables, IrHavocOrigin.Input, bodyInput);
        var callInstruction = builder.Call(entry, factory.CreateOperation(), result, member, null, factory.Variable(bodyInput));
        builder.Return(entry, factory.CreateOperation(), factory.Variable(result));
        var calls = 0;
        var replay = new CallableReplayContext(builder.Build(), false,
            ImmutableDictionary<IrVarId, IrVarId>.Empty.Add(bodyInput, input),
            ImmutableDictionary<IrVarId, IrVarId?>.Empty, [result],
            factory.Binary(IrBinaryOperator.NotEqual, factory.Variable(result), factory.Variable(input)),
            ImmutableDictionary<IrVarId, (BigInteger, BigInteger)>.Empty.Add(input, (0, ulong.MaxValue)), 100, ImmutableHashSet.Create(callInstruction.Id),
            postconditionGuard: factory.Boolean(true),
            replayOptions: new IrProgramReplayOptions(_ => throw new InvalidOperationException("External input substitution is forbidden.")),
            callHost: (call, _, arguments) =>
            {
                System.ArgumentNullException.ThrowIfNull(call);
                Assert.That(call.Member, Is.EqualTo(member));
                Assert.That(arguments.Single().IntegerBits, Is.EqualTo(ulong.MaxValue));
                calls++;
                return arguments[0];
            });
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var outcome = await new ProofKernel(session).VerifyCallableAsync(Query(factory,
            [Assume(factory, Equal(factory, factory.Variable(input), factory.IntegerBits(type, ulong.MaxValue)))],
            factory.Boolean(false), [input]), replay, TestContext.CurrentContext.CancellationToken);
        Assert.That(outcome, Is.TypeOf<RefutedOutcome>());
        Assert.That(((RefutedOutcome)outcome).Model.Assignments[input].IntegerNumericValue, Is.EqualTo(new BigInteger(ulong.MaxValue)));
        Assert.That(calls, Is.EqualTo(1));
    }

    [Test]
    public async Task LinearCounterexamplePreservesBooleanAndNegatedIntegerInputs()
    {
        var factory = new IrFactory();
        var x = factory.CreateVariable("x", factory.IntegerType);
        var flag = factory.CreateVariable("flag", factory.BooleanType);
        var negative = factory.Unary(IrUnaryOperator.Negate, factory.Variable(x));
        var assertion = factory.Binary(IrBinaryOperator.OrElse, factory.Variable(flag), Equal(factory, negative, factory.Integer(1)));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var result = await session.CheckAsync(Query(factory,
            [Assume(factory, Equal(factory, factory.Variable(x), factory.Integer(2)))], assertion, [flag, x]),
            TestContext.CurrentContext.CancellationToken);
        Assert.That(session.LinearChecks, Is.Positive);
        Assert.That(result.Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
        Assert.That(result.Model!.Assignments[flag].Boolean, Is.False);
        Assert.That(result.Model.Assignments[x].IntegerNumericValue, Is.EqualTo(new BigInteger(2)));
    }

    [Test]
    public async Task NegativeLinearWitnessIgnoresTheHostNegativeSign()
    {
        var original = System.Globalization.CultureInfo.CurrentCulture;
        var custom = (System.Globalization.CultureInfo)original.Clone();
        custom.NumberFormat.NegativeSign = "\u2212";
        try
        {
            System.Globalization.CultureInfo.CurrentCulture = custom;
            var factory = new IrFactory();
            var x = factory.CreateVariable("x", factory.IntegerType);
            using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
            var result = await session.CheckAsync(Query(factory,
                [Assume(factory, Equal(factory, factory.Variable(x), factory.Integer(-3)))],
                Equal(factory, factory.Variable(x), factory.Integer(0)), [x]), TestContext.CurrentContext.CancellationToken);
            Assert.That(session.LinearChecks, Is.Positive);
            Assert.That(result.Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
            Assert.That(result.Model!.Assignments[x].IntegerNumericValue, Is.EqualTo(new BigInteger(-3)));
        }
        finally
        {
            System.Globalization.CultureInfo.CurrentCulture = original;
        }
    }

    [Test]
    public void OutOfRangeLinearWitnessCannotWrapIntoACounterexample()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(8, false);
        var x = factory.CreateVariable("x", type);
        var predicate = Equal(factory, factory.Variable(x), factory.IntegerBits(type, 0));
        using var context = new Context();
        using var owner = new Z3ExpressionOwner();
        var meter = new SmtQueryResourceMeter(100U, TestContext.CurrentContext.CancellationToken);
        var encoder = new LinearQueryEncoder(context, factory, owner, meter);
        Assert.That(encoder.Predicate(predicate), Is.Not.Null);
        // Simulate a backend ignoring the encoder's unsigned byte bounds.
        using var solver = context.MkSolver();
        using var variable = context.MkIntConst("l0");
        using var outside = context.MkInt(256);
        using var constraint = context.MkEq(variable, outside);
        solver.Assert(constraint);
        Assert.That(solver.Check(), Is.EqualTo(Status.SATISFIABLE));
        using var model = solver.Model;
        var result = encoder.Decode(Query(factory, [], predicate, [x]), model);
        Assert.That(result.Status, Is.EqualTo(BackendCheckStatus.Unknown));
        Assert.That(result.FailureReason, Is.EqualTo(BackendFailureReason.MalformedResult));
    }

    [Test]
    public void NativeFailuresAndUnsatisfiablePreferencesDoNotProvideEvidence()
    {
        var factory = new IrFactory();
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var meter = new SmtQueryResourceMeter(100U, TestContext.CurrentContext.CancellationToken);
        var missing = session.DecodeModel(Query(factory, [], factory.Boolean(false)), null, meter, null);
        Assert.That(missing.FailureReason, Is.EqualTo(BackendFailureReason.MalformedResult));
        using var context = new Context();
        using var solver = context.MkSolver();
        var active = new Dictionary<string, int>(StringComparer.Ordinal);
        var unknown = CallableSolverSession.DecodeNonSat(Status.UNKNOWN, solver, active, "goal", meter);
        Assert.That(unknown.Status, Is.EqualTo(BackendCheckStatus.Unknown));
        Assert.That(unknown.FailureReason, Is.EqualTo(BackendFailureReason.InfrastructureFailure));
        using var impossible = context.MkFalse();
        solver.Assert(impossible);
        var rejected = CallableSolverSession.DecodeNonSat(solver.Check(), solver, active, null, meter);
        Assert.That(rejected.Status, Is.EqualTo(BackendCheckStatus.Unknown));
        Assert.That(rejected.FailureReason, Is.EqualTo(BackendFailureReason.UnsupportedEncoding));
    }

    [Test]
    public void LinearEncoderRejectsReferenceEqualityWithoutInventingAnInteger()
    {
        var factory = new IrFactory();
        var text = factory.Variable(factory.CreateVariable("s", factory.StringType));
        var other = factory.Variable(factory.CreateVariable("t", factory.StringType));
        using var context = new Context();
        using var owner = new Z3ExpressionOwner();
        var meter = new SmtQueryResourceMeter(100U, TestContext.CurrentContext.CancellationToken);
        var encoder = new LinearQueryEncoder(context, factory, owner, meter);
        Assert.That(encoder.Predicate(Equal(factory, text, other)), Is.Null);
        Assert.That(encoder.Bounds, Is.Empty);
    }

    [Test]
    public async Task UnsupportedFactoriesAndDomainsFailClosed()
    {
        var factory = new IrFactory();
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var foreign = new IrFactory();
        var result = await session.CheckAsync(Query(foreign, [], foreign.Boolean(false)), TestContext.CurrentContext.CancellationToken);
        Assert.That(result.FailureReason, Is.EqualTo(BackendFailureReason.UnsupportedEncoding));
        var text = factory.CreateVariable("text", factory.StringType);
        result = await session.CheckAsync(Query(factory, [], factory.Boolean(false), [text]), TestContext.CurrentContext.CancellationToken);
        Assert.That(result.Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
        Assert.That(result.Model!.Assignments[text].Type, Is.EqualTo(factory.StringType));
    }

    [Test]
    public async Task UnsupportedOpaqueGoalsAndAssumptionsCannotContaminateLaterQueries()
    {
        var factory = new IrFactory();
        var member = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType,
            "Unknown", factory.BooleanType, isStatic: true);
        var opaque = factory.PureOpaque(member, receiver: null);
        var flag = factory.CreateVariable("flag", factory.BooleanType);
        var positive = Assume(factory, factory.Variable(flag));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var goal = await session.CheckAsync(Query(factory, [positive], opaque), TestContext.CurrentContext.CancellationToken);
        Assert.That(goal.FailureReason, Is.EqualTo(BackendFailureReason.UnsupportedEncoding));
        var assumption = await session.CheckAsync(Query(factory, [Assume(factory, opaque)], factory.Boolean(true)), TestContext.CurrentContext.CancellationToken);
        Assert.That(assumption.FailureReason, Is.EqualTo(BackendFailureReason.UnsupportedEncoding));
        var kernel = new ProofKernel(session);
        Assert.That(await kernel.VerifyAsync(Query(factory, [positive], factory.Variable(flag)), TestContext.CurrentContext.CancellationToken), Is.TypeOf<ProvenOutcome>());
        Assert.That(await kernel.VerifyAsync(Query(factory, [], factory.Variable(flag)), TestContext.CurrentContext.CancellationToken), Is.TypeOf<RefutedOutcome>());
    }

    [Test]
    public void CoreDecoderRejectsInactiveSelectorsAndDisposesEveryWrapper()
    {
        var activeBuilder = ImmutableDictionary.CreateBuilder<string, int>(StringComparer.Ordinal);
        activeBuilder["a0"] = 2;
        var active = activeBuilder.ToImmutable();
        using var currentLabel = new CoreLabel("g-current");
        using var activeLabel = new CoreLabel("a0");
        var valid = ImmutableArray.Create(currentLabel, activeLabel);
        var result = CallableSolverSession.DecodeCore(valid, active, "g-current",
            new SmtQueryResourceMeter(100, TestContext.CurrentContext.CancellationToken));
        Assert.That(result.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
        Assert.That(result.UnsatCore.Single(), Is.EqualTo(2));
        Assert.That(valid.All(label => label.IsDisposed), Is.True);
        foreach (var inactive in ImmutableArray.Create("a-inactive", "g-previous"))
        {
            using var inactiveLabel = new CoreLabel(inactive);
            using var selectedLabel = new CoreLabel("a0");
            var malformed = ImmutableArray.Create(inactiveLabel, selectedLabel);
            result = CallableSolverSession.DecodeCore(malformed, active, "g-current",
                new SmtQueryResourceMeter(100, TestContext.CurrentContext.CancellationToken));
            Assert.That(result.FailureReason, Is.EqualTo(BackendFailureReason.MalformedResult));
            Assert.That(malformed.All(label => label.IsDisposed), Is.True);
        }
    }

    [Test]
    public async Task CachedTermsAreStillDepthValidatedBeforeAReusedCheck()
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("deep", factory.BooleanType);
        IrTerm term = factory.Variable(variable);
        for (var index = 0; index < 255; index++)
        {
            term = factory.Unary(IrUnaryOperator.Not, term);
        }
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var valid = Query(factory, [], term);
        Assert.That((await session.CheckAsync(valid, TestContext.CurrentContext.CancellationToken)).Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
        var tooDeep = Query(factory, [], factory.Unary(IrUnaryOperator.Not, term));
        Assert.That((await session.CheckAsync(tooDeep, TestContext.CurrentContext.CancellationToken)).FailureReason,
            Is.EqualTo(BackendFailureReason.UnsupportedEncoding));
        Assert.That((await session.CheckAsync(valid, TestContext.CurrentContext.CancellationToken)).Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
    }

    [Test]
    public async Task BooleanAndConditionalTermsKeepSelectedTypedValues()
    {
        var factory = new IrFactory();
        var flag = factory.CreateVariable("flag", factory.BooleanType);
        var x = factory.CreateVariable("x", factory.IntegerType);
        var condition = factory.Binary(IrBinaryOperator.OrElse,
            factory.Binary(IrBinaryOperator.AndAlso, factory.Variable(flag), factory.Boolean(true)),
            factory.Unary(IrUnaryOperator.Not, factory.Variable(flag)));
        var arithmetic = factory.Binary(IrBinaryOperator.Multiply,
            factory.Unary(IrUnaryOperator.Negate, factory.Variable(x)),
            factory.Binary(IrBinaryOperator.Subtract, factory.Integer(5), factory.Variable(x)));
        var value = factory.Conditional(condition, arithmetic, factory.Integer(99));
        var predicate = factory.Binary(IrBinaryOperator.AndAlso,
            factory.Binary(IrBinaryOperator.LessThanOrEqual, value, factory.Integer(-6)),
            factory.Binary(IrBinaryOperator.GreaterThan, value, factory.Integer(-7)));
        predicate = factory.Binary(IrBinaryOperator.AndAlso, predicate,
            factory.Binary(IrBinaryOperator.GreaterThanOrEqual, value, factory.Integer(-6)));
        predicate = factory.Binary(IrBinaryOperator.AndAlso, predicate,
            factory.Binary(IrBinaryOperator.NotEqual, value, factory.Integer(0)));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var outcome = await new ProofKernel(session).VerifyAsync(Query(factory,
            [Assume(factory, Equal(factory, factory.Variable(x), factory.Integer(2)))], predicate), TestContext.CurrentContext.CancellationToken);
        Assert.That(outcome, Is.TypeOf<ProvenOutcome>());
    }

    [TestCase(true, 1UL)]
    [TestCase(false, ulong.MaxValue)]
    public async Task TypedConditionalCounterexamplesKeepTheActualBooleanModelAndSelectedArm(bool selected, ulong expected)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(64, false);
        var flag = factory.CreateVariable("flag", factory.BooleanType);
        var value = factory.Conditional(factory.Variable(flag), factory.IntegerBits(type, 1), factory.IntegerBits(type, ulong.MaxValue));
        var query = Query(factory, [Assume(factory, Equal(factory, factory.Variable(flag), factory.Boolean(selected)))],
            Equal(factory, value, factory.IntegerBits(type, selected ? ulong.MaxValue : 1)));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var outcome = await new ProofKernel(session).VerifyAsync(query, TestContext.CurrentContext.CancellationToken);
        Assert.That(outcome, Is.TypeOf<RefutedOutcome>());
        var model = ((RefutedOutcome)outcome).Model.Assignments;
        Assert.That(model[flag].Boolean, Is.EqualTo(selected));
        Assert.That(new IrInterpreter(factory).Evaluate(value, model).Value!.IntegerBits, Is.EqualTo(expected));
    }

    [TestCase(1U)]
    [TestCase(3U)]
    public async Task ResourceLimitsChargeSetupAndRepeatedChecksUseTheirOwnToken(uint limit)
    {
        var factory = new IrFactory();
        var query = Query(factory, [], factory.Boolean(false));
        using var limited = new CallableSolverSession(factory, new IrSmtBackendOptions(limit));
        var exhausted = await limited.CheckAsync(query, TestContext.CurrentContext.CancellationToken);
        Assert.That(exhausted.FailureReason, Is.EqualTo(BackendFailureReason.ResourceLimit));
        Assert.That(limited.ConsumedResourceCount, Is.EqualTo(limit));
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        using var cancellation = new CancellationTokenSource();
        Assert.That((await session.CheckAsync(query, cancellation.Token)).Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
        await cancellation.CancelAsync();
        var before = session.ConsumedResourceCount;
        Assert.That((await session.CheckAsync(query, TestContext.CurrentContext.CancellationToken)).Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
        Assert.That(session.ConsumedResourceCount, Is.GreaterThan(before));
    }

    [Test]
    public void WarmEncoderStillChargesEveryExplicitModelVariableVisit()
    {
        var factory = new IrFactory();
        var variables = Enumerable.Range(0, 10).Select(index => factory.CreateVariable("v" + index, factory.BooleanType)).ToImmutableArray();
        var query = Query(factory, [], factory.Boolean(true), variables);
        using var context = new Context();
        using var owner = new Z3ExpressionOwner();
        var encoder = new BvEncoder(context, factory, owner);
        encoder.ValidateQuery(query, new SmtQueryResourceMeter(100, TestContext.CurrentContext.CancellationToken), TestContext.CurrentContext.CancellationToken);
        Assert.Throws<SmtResourceLimitException>((Action)(() => encoder.ValidateQuery(query,
            new SmtQueryResourceMeter(2, TestContext.CurrentContext.CancellationToken), TestContext.CurrentContext.CancellationToken)));
    }

    [Test]
    public async Task QueuedCancellationCannotInterruptOrRetireAnotherActiveQuery()
    {
        var factory = new IrFactory();
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var runner = GetRunner(session);
        var gate = typeof(SmtNativeRunner).GetField("_gate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(runner)!;
        using var cancellation = new CancellationTokenSource();
        Task<BackendCheckResult> active;
        Task<BackendCheckResult> queued;
        Task cancellationTask;
        lock (gate)
        {
            active = session.CheckAsync(Query(factory, [], factory.Boolean(true)), TestContext.CurrentContext.CancellationToken);
            queued = session.CheckAsync(Query(factory, [], factory.Boolean(false)), cancellation.Token);
            cancellationTask = cancellation.CancelAsync();
            Assert.That(SpinWait.SpinUntil(() => queued.IsCompleted, TimeSpan.FromSeconds(5)), Is.True);
            Assert.That(queued.IsCanceled, Is.True);
        }
        await cancellationTask;
        Assert.That((await active).Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
        Assert.That((await session.CheckAsync(Query(factory, [], factory.Boolean(false)), TestContext.CurrentContext.CancellationToken)).Status,
            Is.EqualTo(BackendCheckStatus.Satisfiable));
    }

    [Test]
    public async Task ActiveCancellationRetiresOnlyThatSessionAndDisposalDrainsQueuedChecks()
    {
        var factory = new IrFactory();
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        using var cancellation = new CancellationTokenSource();
        var runner = GetRunner(session);
        using var entered = new ManualResetEventSlim();
        var check = runner.CheckAsync(() =>
        {
            entered.Set();
            Assert.That(cancellation.Token.WaitHandle.WaitOne(TimeSpan.FromSeconds(5)), Is.True);
            cancellation.Token.ThrowIfCancellationRequested();
            return BackendCheckResult.Unsatisfiable([]);
        }, cancellation.Token);
        Assert.That(entered.Wait(TimeSpan.FromSeconds(5)), Is.True);
        await cancellation.CancelAsync();
        Func<Task> canceledCheck = async () => await check;
        Assert.CatchAsync<OperationCanceledException>(canceledCheck);
        Assert.That((await session.CheckAsync(Query(factory, [], factory.Boolean(false)), TestContext.CurrentContext.CancellationToken)).FailureReason,
            Is.EqualTo(BackendFailureReason.Unavailable));
        using var fresh = new CallableSolverSession(factory, new IrSmtBackendOptions());
        Assert.That((await fresh.CheckAsync(Query(factory, [], factory.Boolean(false)), TestContext.CurrentContext.CancellationToken)).Status,
            Is.EqualTo(BackendCheckStatus.Satisfiable));
        var freshRunner = GetRunner(fresh);
        var queryGate = (SemaphoreSlim)typeof(SmtNativeRunner).GetField("_queryGate", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(freshRunner)!;
        var disposeStarted = typeof(SmtNativeRunner).GetField("_disposeStarted", BindingFlags.Instance | BindingFlags.NonPublic)!;
        await queryGate.WaitAsync();
        var queued = fresh.CheckAsync(Query(factory, [], factory.Boolean(false)), TestContext.CurrentContext.CancellationToken);
        var disposal = Task.Run(fresh.Dispose);
        try
        {
            Assert.That(SpinWait.SpinUntil(() => (int)disposeStarted.GetValue(freshRunner)! != 0, TimeSpan.FromSeconds(5)), Is.True);
        }
        finally
        {
            queryGate.Release();
        }
        Assert.That((await queued.WaitAsync(TimeSpan.FromSeconds(5))).FailureReason, Is.EqualTo(BackendFailureReason.Unavailable));
        await disposal.WaitAsync(TimeSpan.FromSeconds(5));
    }

    [Test]
    public async Task DisposalReleasesTheSolverAndAllCachedNativeExpressionsBeforeContextTeardown()
    {
        var factory = new IrFactory();
        var x = factory.CreateVariable("x", factory.IntegerType);
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        Assert.That((await session.CheckAsync(Query(factory,
            [Assume(factory, Equal(factory, factory.Variable(x), factory.Integer(2)))], factory.Boolean(false)),
            TestContext.CurrentContext.CancellationToken)).Status, Is.EqualTo(BackendCheckStatus.Satisfiable));
        var solver = (Solver)typeof(CallableSolverSession).GetField("_solver", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var owner = (Z3ExpressionOwner)typeof(CallableSolverSession).GetField("_owner", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
        var expressions = ((IEnumerable<Expr>)typeof(Z3ExpressionOwner).GetField("_expressions", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(owner)!).ToImmutableArray();
        Assert.That(expressions, Is.Not.Empty);
        Assert.That(NativeObject(solver), Is.Not.EqualTo(IntPtr.Zero));
        Assert.That(expressions.All(expression => NativeObject(expression) != IntPtr.Zero), Is.True);
        session.Dispose();
        Assert.That(NativeObject(solver), Is.EqualTo(IntPtr.Zero));
        Assert.That(expressions.All(expression => NativeObject(expression) == IntPtr.Zero), Is.True);
        Assert.That((await session.CheckAsync(Query(factory, [], factory.Boolean(false)), TestContext.CurrentContext.CancellationToken)).FailureReason,
            Is.EqualTo(BackendFailureReason.Unavailable));
    }

    [Test]
    public async Task NativeFailureAfterAnAssertionRetiresTheSessionButKeepsNonRetiringRunnerReusable()
    {
        foreach (var candidate in ImmutableArray.Create(true, false))
        {
            using var runner = new SmtNativeRunner(static () => new Context(), retireAfterFailure: candidate);
            using var solver = runner.Context.MkSolver();
            var failure = await runner.CheckAsync(() =>
            {
                using var predicate = runner.Context.MkTrue();
                solver.Assert(predicate);
                throw new InvalidOperationException("Native selector bookkeeping did not complete.");
            }, TestContext.CurrentContext.CancellationToken);
            Assert.That(failure.FailureReason, Is.EqualTo(BackendFailureReason.InfrastructureFailure));
            var later = await runner.CheckAsync(() =>
            {
                Assert.That(solver.Check(), Is.EqualTo(Status.SATISFIABLE));
                return BackendCheckResult.Satisfiable(new BackendModel([]));
            }, TestContext.CurrentContext.CancellationToken);
            Assert.That(later.Status, Is.EqualTo(candidate ? BackendCheckStatus.Unknown : BackendCheckStatus.Satisfiable));
            Assert.That(later.FailureReason, Is.EqualTo(candidate ? BackendFailureReason.Unavailable : BackendFailureReason.None));
        }
    }

    [Test]
    public async Task ProofOnlyQueryStillProvesUnsatAndSkipsModelExtractionOnSat()
    {
        var factory = new IrFactory();
        var x = factory.CreateVariable("x", factory.IntegerType);
        var unused = factory.CreateVariable("unused", factory.IntegerType);
        var eq = Equal(factory, factory.Variable(x), factory.Integer(1));
        var assumption = Assume(factory, eq);
        using var session = new CallableSolverSession(factory, new IrSmtBackendOptions());
        var unsat = new VerificationQuery(factory, [assumption],
            new Goal(factory, eq, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)), [unused])
        { RequireModel = false };
        var sat = new VerificationQuery(factory, [assumption],
            new Goal(factory, Equal(factory, factory.Variable(x), factory.Integer(2)),
                ProofDiagnosticKind.Postcondition, new SourceLocationId(0)), [unused])
        { RequireModel = false };

        var proven = await session.CheckAsync(unsat, TestContext.CurrentContext.CancellationToken);
        var incomplete = await session.CheckAsync(sat, TestContext.CurrentContext.CancellationToken);

        Assert.That(proven.Status, Is.EqualTo(BackendCheckStatus.Unsatisfiable));
        Assert.That(proven.UnsatCore, Is.EqualTo(ImmutableArray.Create(0)));
        Assert.That(incomplete.Status, Is.EqualTo(BackendCheckStatus.Unknown));
        Assert.That(incomplete.FailureReason, Is.EqualTo(BackendFailureReason.Incomplete));
        Assert.That(incomplete.Model, Is.Null);
    }

    private static IntPtr NativeObject(Z3Object value)
    {
        System.ArgumentNullException.ThrowIfNull(value);
        return (IntPtr)typeof(Z3Object).GetProperty("NativeObject", BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public)!.GetValue(value)!;
    }

    private static SmtNativeRunner GetRunner(CallableSolverSession session)
    {
        System.ArgumentNullException.ThrowIfNull(session);
        return (SmtNativeRunner)typeof(CallableSolverSession).GetField("_runner", BindingFlags.Instance | BindingFlags.NonPublic)!.GetValue(session)!;
    }

    private static Assumption Assume(IrFactory factory, IrTerm predicate)
    {
        System.ArgumentNullException.ThrowIfNull(factory);
        System.ArgumentNullException.ThrowIfNull(predicate);
        return new(factory, predicate, new LoweredJustification(factory.CreateOperation()));
    }

    private static IrTerm Equal(IrFactory factory, IrTerm left, IrTerm right)
    {
        System.ArgumentNullException.ThrowIfNull(factory);
        System.ArgumentNullException.ThrowIfNull(left);
        System.ArgumentNullException.ThrowIfNull(right);
        return factory.Binary(IrBinaryOperator.Equal, left, right);
    }

    private static VerificationQuery Query(IrFactory factory, IEnumerable<Assumption> assumptions, IrTerm goal,
        ImmutableArray<IrVarId> /* SPINT001: all values valid - default denotes absent optional inputs and is handled downstream */ variables = default)
    {

        System.ArgumentNullException.ThrowIfNull(assumptions);
        System.ArgumentNullException.ThrowIfNull(factory);
        System.ArgumentNullException.ThrowIfNull(goal);
        return new(factory, assumptions,
            new Goal(factory, goal, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)), variables);
    }

    private sealed class CoreLabel(string name) : IDisposable
    {
        private readonly string _guarded_name = name ?? throw new System.ArgumentNullException(nameof(name));
        internal bool IsDisposed { get; private set; }
        public override string ToString() { return _guarded_name; }
        public void Dispose() { IsDisposed = true; }
    }
}
