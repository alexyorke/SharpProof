using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class WorkerVcReferenceTests
{
    [TestCase("string", "x != null && x.Length == 3", "return x.Length;", 3)]
    [TestCase("int[]", "x != null && x.Length == 3", "return x.Length;", 3)]
    [TestCase("object", "x != null", "object copy = x; return x == copy ? 1 : 0;", 1)]
    [TestCase("object", "x == null", "object copy = x; return x == copy ? 1 : 0;", 1)]
    [TestCase("int[]", "x != null && x.Length == 3", "int[] copy = x; return x == copy ? 1 : 0;", 1)]
    [TestCase("int[]", "x == null", "int[] copy = x; return x == copy ? 1 : 0;", 1)]
    [TestCase(
        "string",
        "x == null",
        "try { return Length(x); } catch (System.NullReferenceException) when (++seen == 1) { return seen; } finally { seen += 10; }",
        1
    )]
    public async Task ReferenceLengthProofAndRefutationSurviveArtifactAndCache(string type, string requires, string body, int expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(requires);
        ArgumentNullException.ThrowIfNull(type);

        var source = $$"""
            using SharpProof.Attributes;
            public static class Subject {
                public static int Target({{type}} x) {
                    Contract.Requires({{requires}});
                    Contract.Ensures(Contract.Result<int>() == {{expected}});
                    Contract.Ensures(Contract.Result<int>() == {{expected + 1}});
                    int seen = 0;
                    {{body}}
                }
                private static int Length(string value) { return value.Length; }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: true);
        var target = project.Snapshot.Callables.Single(callable =>
            callable.Entry.CallableId.Contains("Subject.Target", StringComparison.Ordinal)
        );

        Assert.That(target.Total, Is.Not.Null);

        var candidate = PassiveCallableArtifactAdapter.Enroll(target)!;

        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);

        Assert.That(
            (await solver.VerifyFeasibilityAsync(cancellationToken: TestContext.CurrentContext.CancellationToken)).Kind,
            Is.EqualTo(PassiveCallableFeasibilityKind.Feasible)
        );
        Assert.That(
            (await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken)).Outcome,
            Is.TypeOf<ProvenOutcome>()
        );

        var refuted = await solver.VerifyEnsuresAsync(1, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(refuted.Outcome, Is.TypeOf<RefutedOutcome>(), refuted.Reason.ToString());
        Assert.That(refuted.EntryModel.Keys, Is.EquivalentTo(target.Total!.Parameters.Select(parameter => parameter.Entry)));

        var replay = new IrProgramInterpreter(candidate.Factory).Execute(candidate.Program, refuted.EntryModel);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(expected));

        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        for (var invocation = 0; invocation < 2; invocation++)
        {
            var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
            Assert.That(WorkerProtocolJson.Validate(response, project.Bind().InputHash, response.Manifest).IsValid, Is.True);
            Assert.That(response.Summary.CacheStatus, Is.EqualTo(invocation == 0 ? WorkerCacheStatus.Written : WorkerCacheStatus.Hit));
            Assert.That(response.Errors, Is.Empty);
            var ordinals = ImmutableDictionaryCapture.Create(
                response.Manifest.Claims.Where(claim =>
                    claim.CallableId == target.Entry.CallableId && claim.Kind == WorkerClaimKind.Postcondition
                ),
                claim => claim.ClaimId,
                claim => claim.Ordinal,
                StringComparer.Ordinal
            );
            var posts = response
                .ClaimResults.Where(result => ordinals.ContainsKey(result.ClaimId))
                .OrderBy(result => ordinals[result.ClaimId])
                .ToImmutableArray();
            Assert.That(
                posts.Select(result => result.Outcome),
                Is.EqualTo(ImmutableArray.Create(WorkerClaimOutcome.Proven, WorkerClaimOutcome.Refuted))
            );
            Assert.That(posts[1].Model, Is.Not.Empty);
        }
    }

    [Test]
    public async Task NullLengthInPostconditionRetainsUndefinednessAbstention()
    {
        var subject = PassiveSourceSubject.Create(
            """
            using SharpProof.Attributes;
            public static class Subject {
                public static int Target(string x) {
                    Contract.Requires(x == null);
                    Contract.Ensures(x.Length == x.Length);
                    return 0;
                }
            }
            """
        );
        var candidate = subject.Enroll();

        Assert.That(candidate, Is.Not.Null);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate!,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);
        var result = await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.TypeOf<UnknownOutcome>());
        Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.PostconditionMayBeUndefined));
    }

    [TestCase("object", "Contract.Result<object>() == Contract.Old(x)")]
    [TestCase("int[]", "Contract.Result<int[]>() == Contract.Old(x)")]
    [TestCase("string", "Contract.Result<string>() != null && Contract.Result<string>().Length == x.Length")]
    public async Task ReferenceResultsCrossFreshSourceFramesWithoutLosingIdentityOrLength(string type, string predicate)
    {
        ArgumentNullException.ThrowIfNull(predicate);
        ArgumentNullException.ThrowIfNull(type);

        using var project = await ShadowTestProject.CreateAsync(
            $$"""
            using SharpProof.Attributes;
            public static class Subject {
                public static {{type}} Target({{type}} x) {
                    Contract.Requires(x != null);
                    Contract.Ensures({{predicate}});
                    Contract.Ensures(Contract.Result<{{type}}>() == null);
                    return Forward(x);
                }
                private static {{type}} Forward({{type}} value) { return Copy(value); }
                private static {{type}} Copy({{type}} value) { return value; }
            }
            """
        );
        var target = project.Snapshot.Callables.Single(callable =>
            callable.Entry.CallableId.Contains("Subject.Target", StringComparison.Ordinal)
        );

        Assert.That(target.Total, Is.Not.Null);

        var candidate = PassiveCallableArtifactAdapter.Enroll(target)!;

        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);

        Assert.That(
            (await solver.VerifyFeasibilityAsync(cancellationToken: TestContext.CurrentContext.CancellationToken)).Kind,
            Is.EqualTo(PassiveCallableFeasibilityKind.Feasible)
        );
        Assert.That(
            (await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken)).Outcome,
            Is.TypeOf<ProvenOutcome>()
        );

        var result = await solver.VerifyEnsuresAsync(1, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.TypeOf<RefutedOutcome>(), result.Reason.ToString());
        Assert.That(result.EntryModel.Keys, Is.EquivalentTo(candidate.Parameters.Select(parameter => parameter.Entry)));

        var replay = new IrProgramInterpreter(candidate.Factory).Execute(candidate.Program, result.EntryModel);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(ReferenceEquals(replay.ReturnValue, result.EntryModel[candidate.Parameters.Single().Entry]), Is.True);
    }

    [TestCase("sbyte", "sbyte.MinValue", 128UL)]
    [TestCase("byte", "byte.MaxValue", 255UL)]
    [TestCase("short", "short.MinValue", 32768UL)]
    [TestCase("ushort", "ushort.MaxValue", 65535UL)]
    [TestCase("int", "int.MinValue", 2147483648UL)]
    [TestCase("uint", "uint.MaxValue", 4294967295UL)]
    [TestCase("long", "long.MinValue", 9223372036854775808UL)]
    [TestCase("ulong", "ulong.MaxValue", ulong.MaxValue)]
    [TestCase("char", "'\\ud800'", 55296UL)]
    [TestCase("bool", "true", 1UL)]
    public async Task ScalarArrayReadsPreserveBitsThroughArtifactAndOriginalReplay(string type, string constant, ulong bits)
    {
        ArgumentNullException.ThrowIfNull(constant);
        ArgumentNullException.ThrowIfNull(type);

        using var project = await ShadowTestProject.CreateAsync(
            $$"""
            using SharpProof.Attributes;
            public static class Subject {
                public static {{type}} Target({{type}}[] x) {
                    Contract.Requires(x != null && x.Length == 1 && x[0] == {{constant}});
                    Contract.Ensures(Contract.Result<{{type}}>() == Contract.Old(x[0]));
                    Contract.Ensures(Contract.Result<{{type}}>() != Contract.Old(x[0]));
                    return Read(x);
                }
                private static {{type}} Read({{type}}[] value) { return value[0]; }
            }
            """
        );
        var target = project.Snapshot.Callables.Single(callable =>
            callable.Entry.CallableId.Contains("Subject.Target", StringComparison.Ordinal)
        );

        Assert.That(target.Total, Is.Not.Null);

        var candidate = PassiveCallableArtifactAdapter.Enroll(target)!;

        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);

        Assert.That(
            (await solver.VerifyFeasibilityAsync(cancellationToken: TestContext.CurrentContext.CancellationToken)).Kind,
            Is.EqualTo(PassiveCallableFeasibilityKind.Feasible)
        );
        Assert.That(
            (await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken)).Outcome,
            Is.TypeOf<ProvenOutcome>()
        );

        var result = await solver.VerifyEnsuresAsync(1, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.TypeOf<RefutedOutcome>(), result.Reason.ToString());
        Assert.That(result.EntryModel.Keys, Is.EquivalentTo(candidate.Parameters.Select(parameter => parameter.Entry)));

        var entry = result.EntryModel[candidate.Parameters.Single().Entry];

        Assert.That(entry.Elements.Length, Is.EqualTo(1));
        Assert.That(
            entry.Elements[0].Kind == IrValueKind.Boolean ? (ulong)(entry.Elements[0].Boolean ? 1 : 0) : entry.Elements[0].IntegerBits,
            Is.EqualTo(bits)
        );

        var replay = new IrProgramInterpreter(candidate.Factory).Execute(candidate.Program, result.EntryModel);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(
            replay.ReturnValue!.Kind == IrValueKind.Boolean ? (ulong)(replay.ReturnValue.Boolean ? 1 : 0) : replay.ReturnValue.IntegerBits,
            Is.EqualTo(bits)
        );
    }

    [TestCase("x == null", 1)]
    [TestCase("x != null && x.Length == 0", 2)]
    [TestCase("x != null && x.Length == 1 && x[0] == 42", 42)]
    public async Task ArrayReadFaultsPreserveArgumentEffectsFilterSelectionAndCapturedReturn(string requires, int expected)
    {
        ArgumentNullException.ThrowIfNull(requires);

        using var project = await ShadowTestProject.CreateAsync(
            $$"""
            using SharpProof.Attributes;
            public static class Subject {
                public static int Target(int[] x, uint index) {
                    Contract.Requires({{requires}} && index == 0);
                    Contract.Ensures(Contract.Result<int>() == {{expected}} && index == 1 && Contract.Old(index) == 0);
                    Contract.Ensures(Contract.Result<int>() == {{expected + 1}});
                    int seen = 0;
                    try { return Read(x, index++); }
                    catch (System.NullReferenceException) when (++seen == 1) { return seen; }
                    catch (System.IndexOutOfRangeException) when (++seen == 1) { return seen + 1; }
                    finally { seen += 10; }
                }
                private static int Read(int[] value, uint index) { return value[index]; }
            }
            """
        );
        var target = project.Snapshot.Callables.Single(callable =>
            callable.Entry.CallableId.Contains("Subject.Target", StringComparison.Ordinal)
        );
        var candidate = PassiveCallableArtifactAdapter.Enroll(target);

        Assert.That(candidate, Is.Not.Null);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate!,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);

        Assert.That(
            (await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken)).Outcome,
            Is.TypeOf<ProvenOutcome>()
        );

        var result = await solver.VerifyEnsuresAsync(1, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.TypeOf<RefutedOutcome>(), result.Reason.ToString());
        Assert.That(result.EntryModel.Keys, Is.EquivalentTo(candidate!.Parameters.Select(parameter => parameter.Entry)));

        var replay = new IrProgramInterpreter(candidate.Factory).Execute(candidate.Program, result.EntryModel);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(expected));
        Assert.That(replay.ConsumedApproximation, Is.False);
    }

    [Test]
    public async Task UndefinedArrayReadPostconditionAbstains()
    {
        var subject = PassiveSourceSubject.Create(
            """
            using SharpProof.Attributes;
            public static class Subject {
                public static int Target(int[] x) {
                    Contract.Requires(x != null && x.Length == 0);
                    Contract.Ensures(x[0] == x[0]);
                    return 0;
                }
            }
            """
        );
        var candidate = subject.Enroll();

        Assert.That(candidate, Is.Not.Null);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate!,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);
        var result = await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.TypeOf<UnknownOutcome>());
        Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.PostconditionMayBeUndefined));
    }

    [TestCase("long")]
    [TestCase("ulong")]
    public async Task WideArrayReadsPreserveElementValues(string type)
    {
        using var project = await ShadowTestProject.CreateAsync(
            $$"""
            using SharpProof.Attributes;
            public static class Subject {
                public static int Target(int[] values, {{type}} index) {
                    Contract.Requires(values != null && values.Length > 0 && index == 0);
                    Contract.Ensures(Contract.Result<int>() == values[0]);
                    Contract.Ensures(Contract.Result<int>() != values[0]);
                    return values[index];
                }
            }
            """
        );
        var candidate = PassiveCallableArtifactAdapter.Enroll(project.Snapshot.Callables.Single());
        Assert.That(candidate, Is.Not.Null);
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(PassiveCallableVcBuilder.TryBuild(candidate!, out var plan, out var reason, token), Is.True, reason.ToString());
        using var solver = new PassiveCallableSolver(plan!);
        var proof = await solver.VerifyEnsuresAsync(0, cancellationToken: token);
        var refutation = await solver.VerifyEnsuresAsync(1, cancellationToken: token);
        Assert.That(proof.Outcome, Is.TypeOf<ProvenOutcome>(), proof.Reason.ToString());
        Assert.That(refutation.Outcome, Is.TypeOf<RefutedOutcome>(), refutation.Reason.ToString());
    }

    [TestCase("int[]")]
    [TestCase("System.Collections.Generic.List<int>")]
    public async Task SpreadFollowedByLengthPreservesTheNullCheckAndOpaqueEffects(string returnType)
    {
        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public static class Subject { public static " + returnType +
            " Target(int[] x) { Contract.Ensures(true); return [..x, x.Length]; } }"
        );
        var total = project.Snapshot.Callables.Single().Total;
        Assert.That(total, Is.Not.Null);
        Assert.That(total!.IsBodyAbstraction, Is.False);
        var instructions = total.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        var spread = instructions.OfType<IrCallInstruction>().Single(call =>
            total.Program.Factory.GetString(total.Program.Factory.GetMemberInfo(call.Member).Name)
                .StartsWith("collection-expression:spread:", StringComparison.Ordinal));
        Assert.That(IrOpaqueCallSite.Effects(total.Program.Factory, spread.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrThrowInstruction>().Select(instruction => instruction.ExceptionKind),
            Does.Contain(IrExceptionKind.NullReference).And.Contain(IrExceptionKind.Unknown));
    }

    [Test]
    public async Task FreshArrayReturnPreservesExactLength()
    {
        var subject = PassiveSourceSubject.Create(
            """
            using SharpProof.Attributes;
            public static class Subject {
                public static int[] Target() {
                    Contract.Ensures(Contract.Result<int[]>() != null && Contract.Result<int[]>().Length == 1);
                    return new int[1];
                }
            }
            """
        );
        var candidate = subject.Enroll();

        Assert.That(candidate, Is.Not.Null);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate!,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);

        Assert.That(
            (await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken)).Outcome,
            Is.TypeOf<ProvenOutcome>()
        );
    }

    [TestCase("int[][][]", "return new int[1][][];", "result != null && result.Length == 1 && result != rows")]
    [TestCase("double[][][]", "return rows;", "result == rows")]
    [TestCase("int[][][][]", "return rows;", "result == rows")]
    public Task NestedVectorContractsPreserveAliasesAndFreshness(string type, string body, string predicate)
    {
        return CheckJaggedResultAsync(type, type + " rows", body, predicate);
    }

    [TestCase("return rows;", "result == rows")]
    [TestCase("var local = new int[1][]; local = rows; return local;", "result == rows")]
    [TestCase("if (flag) return rows; return new int[1][];", "(result == rows) == flag")]
    [TestCase("return flag ? rows : new int[1][];", "(result == rows) == flag")]
    [TestCase("return new int[][] { row };", "result != rows && result.Length == 1")]
    [TestCase("return [row, row];", "result != rows && result.Length == 2")]
    [TestCase("return [];", "result != null && result.Length == 0")]
    [TestCase("return null;", "result == null")]
    public Task JaggedResultsPreserveIdentityThroughTheArtifact(string body, string predicate)
    {
        return CheckJaggedResultAsync("int[][]", "int[][] rows, int[] row, bool flag", body, predicate);
    }

    [TestCase("return rows;", "result == rows")]
    [TestCase("return new int[2][];", "result != null && result != rows && result.Length == 2")]
    public Task JaggedArraySourceCallsPreserveAliasesAndFreshness(string helperBody, string predicate)
    {
        return CheckJaggedResultAsync(
            "int[][]",
            "int[][] rows",
            "return Forward(rows);",
            predicate,
            "private static int[][] Forward(int[][] rows) { " + helperBody + " }"
        );
    }

    [TestCase("return Forward(rows);", "result == rows", "static T[][] Forward<T>(T[][] input) => input;")]
    [TestCase("return Forward<int[]>(rows);", "result == rows", "static T[] Forward<T>(T[] input) => input;")]
    [TestCase("return Forward<int[][]>(rows);", "result == rows", "static T Forward<T>(T input) => input;")]
    [TestCase("return Allocate<int>();", "result != rows && result.Length == 2", "static T[][] Allocate<T>() => new T[2][];")]
    [TestCase("return Missing<int[][]>();", "result == null", "static T Missing<T>() => default(T);")]
    [TestCase("return Wrap(row);", "result != rows && result.Length == 1", "static T[][] Wrap<T>(T[] value) => new T[][] { value };")]
    [TestCase("return Forward(rows); T[][] Forward<T>(T[][] input) => input;", "result == rows", "")]
    [TestCase(
        "return Copy(rows); static T[][] Copy<T>(T[][] input) => new T[input.Length][];",
        "result != rows && result.Length == rows.Length",
        ""
    )]
    public Task GenericJaggedSourceCallsPreserveAliasesAndFreshness(string body, string predicate, string helper)
    {
        return CheckJaggedResultAsync("int[][]", "int[][] rows, int[] row", body, predicate, helper);
    }

    [TestCase("int[][]")]
    [TestCase("string[][][]")]
    public Task ConditionalSequenceContractsPreserveIdentity(string type)
    {
        ArgumentNullException.ThrowIfNull(type);
        return CheckJaggedResultAsync(
            type, $"bool choose, {type} first, {type} backup",
            "return choose ? first : backup;", "result == (choose ? first : backup)"
        );
    }

    private static async Task CheckJaggedResultAsync(string type, string parameters, string body, string predicate, string helper = "")
    {
        var claim = predicate.Replace("result", "Contract.Result<" + type + ">()", StringComparison.Ordinal);
        using var project = await ShadowTestProject.CreateAsync(
            $$"""
            using SharpProof.Attributes;
            public static class Subject {
                public static {{type}} Target({{parameters}}) {
                    Contract.Ensures({{claim}});
                    Contract.Ensures(!({{claim}}));
                    {{body}}
                }
                {{helper}}
            }
            """
        );
        var target = project.Snapshot.Callables.Single(callable =>
            callable.Entry.CallableId.Contains("Subject.Target", StringComparison.Ordinal)
        );
        var candidate = PassiveCallableArtifactAdapter.Enroll(target);
        Assert.That(candidate, Is.Not.Null);
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(PassiveCallableVcBuilder.TryBuild(candidate!, out var plan, out var reason, token), Is.True, reason.ToString());
        using var solver = new PassiveCallableSolver(plan!);
        var proof = await solver.VerifyEnsuresAsync(0, cancellationToken: token);
        var refutation = await solver.VerifyEnsuresAsync(1, cancellationToken: token);
        Assert.That(proof.Outcome, Is.TypeOf<ProvenOutcome>(), proof.Reason.ToString());
        Assert.That(refutation.Outcome, Is.TypeOf<RefutedOutcome>(), refutation.Reason.ToString());
    }

    [TestCase("int[][][]", "int[][][] cube, int[][] slice, bool flag", "return cube;", "result == cube")]
    [TestCase("int[][][]", "int[][][] cube, int[][] slice, bool flag", "return new int[2][][];", "result != cube && result.Length == 2")]
    [TestCase("int[][][]", "int[][][] cube, int[][] slice, bool flag", "return [slice];", "result != null && result.Length == 1")]
    [TestCase("int[][][]", "int[][][] cube, int[][] slice, bool flag", "return [];", "result != null && result.Length == 0")]
    [TestCase("int[][,]", "int[][,] grids, int[,] grid, bool flag", "return grids;", "result == grids")]
    [TestCase("int[][,]", "int[][,] grids, int[,] grid, bool flag", "return new int[3][,];", "result != grids && result.Length == 3")]
    [TestCase("int[,][]", "int[,][] grid, bool flag", "return flag ? grid : null;", "(result == grid) || !flag")]
    [TestCase("dynamic[]", "dynamic[] values, bool flag", "return values;", "result == values")]
    [TestCase("dynamic[]", "dynamic[] values, bool flag", "return new dynamic[2];", "result != values && result.Length == 2")]
    [TestCase("dynamic[]", "dynamic[] values, bool flag", "return [];", "result != null && result.Length == 0")]
    public async Task ExtendedArrayResultsVerifyIdentityAndLengthThroughTheArtifact(
        string returnType,
        string parameters,
        string body,
        string predicate
    )
    {
        ArgumentNullException.ThrowIfNull(returnType);
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(predicate);

        var claim = predicate.Replace("result", $"Contract.Result<{returnType}>()", StringComparison.Ordinal);
        using var project = await ShadowTestProject.CreateAsync(
            $$"""
            using SharpProof.Attributes;
            public static class Subject {
                public static {{returnType}} Target({{parameters}}) {
                    Contract.Ensures({{claim}});
                    Contract.Ensures(!({{claim}}));
                    {{body}}
                }
            }
            """
        );
        var candidate = PassiveCallableArtifactAdapter.Enroll(project.Snapshot.Callables.Single());
        Assert.That(candidate, Is.Not.Null);
        var token = TestContext.CurrentContext.CancellationToken;
        Assert.That(PassiveCallableVcBuilder.TryBuild(candidate!, out var plan, out var reason, token), Is.True, reason.ToString());
        using var solver = new PassiveCallableSolver(plan!);
        var proof = await solver.VerifyEnsuresAsync(0, cancellationToken: token);
        var refutation = await solver.VerifyEnsuresAsync(1, cancellationToken: token);
        Assert.That(proof.Outcome, Is.TypeOf<ProvenOutcome>(), proof.Reason.ToString());
        Assert.That(refutation.Outcome, Is.TypeOf<RefutedOutcome>(), refutation.Reason.ToString());
    }

    [TestCase("int[][,]", "return Keep(rows);", "result == rows", "static T Keep<T>(T input) => input;")]
    [TestCase("int[,][]", "return Keep(rows);", "result == rows", "static T Keep<T>(T input) => input;")]
    [TestCase("int[][,]", "return Keep(rows);", "result == rows", "static T[][,] Keep<T>(T[][,] input) => input;")]
    [TestCase("int[,][]", "return Keep(rows);", "result == rows", "static T[,][] Keep<T>(T[,][] input) => input;")]
    [TestCase("int[][,]", "return Create<int>();", "result != rows && result.Length == 3", "static T[][,] Create<T>() => new T[3][,];")]
    [TestCase("int[,][]", "return Missing<int[,][]>();", "result == null", "static T Missing<T>() => default(T);")]
    [TestCase(
        "int[][,]",
        "return new Reader().Keep(rows);",
        "result == rows",
        "private sealed class Reader { public T[][,] Keep<T>(T[][,] input) => input; }"
    )]
    public Task GenericMixedRankResultsPreserveIdentityAndDefaults(string type, string body, string predicate, string helper)
    {
        return CheckJaggedResultAsync(type, type + " rows", body, predicate, helper);
    }

    [TestCase("int", true)]
    [TestCase("byte", true)]
    [TestCase("object", true)]
    [TestCase("int", false)]
    public async Task FreshJaggedArrayReturnPreservesAllocationAndLength(string element, bool correct)
    {
        ArgumentNullException.ThrowIfNull(element);

        var result = "Contract.Result<" + element + "[][]>()";
        var subject = PassiveSourceSubject.Create(
            "using SharpProof.Attributes; public static class Subject { "
                + "public static "
                + element
                + "[][] Target("
                + element
                + "[][] rows, int n) { "
                + "Contract.Requires(n >= 0 && n < 16); Contract.Ensures("
                + result
                + " != null && "
                + result
                + " != rows && "
                + result
                + ".Length == "
                + (correct ? "n" : "n + 1")
                + "); return new "
                + element
                + "[n][]; } }"
        );
        var candidate = subject.Enroll();

        Assert.That(candidate, Is.Not.Null);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate!,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);
        var outcome = await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome.Outcome, Is.TypeOf(correct ? typeof(ProvenOutcome) : typeof(RefutedOutcome)));
    }

    [TestCase("var rows = new byte[n][]; return rows;")]
    [TestCase("var rows = new byte[n][]; if (n > 0) rows[0] = row; return rows;")]
    public async Task FreshJaggedLocalReturnPreservesAllocationAndLength(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var project = await ShadowTestProject.CreateAsync(
            "using SharpProof.Attributes; public static class Subject { "
                + "public static byte[][] Target(byte[] row, int n) { Contract.Requires(n >= 0 && n < 16); "
                + "Contract.Ensures(Contract.Result<byte[][]>() != null && Contract.Result<byte[][]>().Length == n); "
                + body
                + " } }"
        );
        var candidate = PassiveCallableArtifactAdapter.Enroll(project.Snapshot.Callables.Single());

        Assert.That(candidate, Is.Not.Null);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate!,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);
        var outcome = await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(outcome.Outcome, Is.TypeOf<ProvenOutcome>());
    }

    [TestCase("int[] values = new int[] { 1, -2 }; return values[0] + values[1];", -1)]
    [TestCase("int[] values = [1, -2]; return values[0] + values[1];", -1)]
    [TestCase("short[] values = [1, -2]; return values[0] + values[1];", -1)]
    [TestCase("bool[] values = new bool[] { true, false }; return values[0] && !values[1] ? 1 : 0;", 1)]
    [TestCase("long[] values = new long[] { 1L, -2L }; return (int)(values[0] + values[1]);", -1)]
    public async Task ConstantArrayInitializersPreserveContents(string body, int expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        var subject = PassiveSourceSubject.Create(
            "using SharpProof.Attributes; public static class Subject { "
                + "[DoesNotThrow, EnforcePure] public static int Target() { Contract.Ensures(Contract.Result<int>() == "
                + expected
                + "); "
                + body
                + " } }"
        );
        var candidate = subject.Enroll();

        Assert.That(candidate, Is.Not.Null);
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(
                candidate!,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            Is.True,
            reason.ToString()
        );

        using var solver = new PassiveCallableSolver(plan!);

        Assert.That(
            (await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken)).Outcome,
            Is.TypeOf<ProvenOutcome>()
        );

        var replay = new IrProgramInterpreter(candidate!.Factory).Execute(
            candidate.Program,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty
        );

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(expected));
    }
}
