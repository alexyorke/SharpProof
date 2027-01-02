using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
internal sealed class WorkerVcLoopTests
{
    internal const string AssumeLoopSource = """
        using SharpProof.Attributes;
        public static class Subject { public static int Target(int x) {
            Contract.Assume(x >= 0); Contract.Ensures(Contract.Result<int>() == x);
            while (x < 3) x++; return x;
        } }
        """;

    [TestCase(false)]
    [TestCase(true)]
    public void CyclicArtifactCannotReenterTheSourcePrologue(bool initialization)
    {
        Assert.That(PrologueReentryRejected(initialization), Is.True);
    }

    internal static bool PrologueReentryRejected(bool initialization, string source = AssumeLoopSource)
    {
        ArgumentNullException.ThrowIfNull(source);
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            ),
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var total = preparations.Single().Total!;
        var builder = new IrProgramBuilder(total.Program.Factory);
        var blocks = ImmutableDictionaryCapture.Create(total.Program.Blocks, block => block.Id, block => builder.CreateBlock());
        var pointBlock = total.Program.Blocks.Single(block =>
            block.Instructions.Any(instruction =>
                instruction is null ? throw new System.ArgumentNullException(nameof(instruction)) : (instruction is IrAssumeInstruction)
            )
        );
        builder.SetEntry(blocks[total.Program.Entry]);
        foreach (var block in total.Program.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                var destination = blocks[block.Id];
                switch (instruction)
                {
                    case IrAllocationInstruction allocation:
                        builder.Allocate(
                            destination,
                            allocation.Operation,
                            allocation.AllocatedType,
                            allocation.Target,
                            allocation.Length,
                            allocation.InitialValues
                        );
                        break;
                    case IrLockInstruction synchronization:
                        builder.Lock(destination, synchronization.Operation, synchronization.Receiver);
                        break;
                    case IrWriteInstruction write:
                        builder.Write(destination, write.Operation, write.Region);
                        break;
                    case IrAssignInstruction assign:
                        builder.Assign(destination, assign.Operation, assign.Target, assign.Value);
                        break;
                    case IrAssumeInstruction assume:
                        builder.Assume(destination, assume.Operation, assume.Condition);
                        break;
                    case IrGotoInstruction go:
                        builder.Goto(destination, go.Operation, blocks[go.Target]);
                        break;
                    case IrBranchInstruction branch:
                        builder.Branch(destination, branch.Operation, branch.Condition, blocks[branch.WhenTrue], blocks[branch.WhenFalse]);
                        break;
                    case IrExceptionalExitInstruction exit:
                        builder.ExceptionalExit(destination, exit.Operation);
                        break;
                    case IrReturnInstruction returned:
                        var exitBlock = builder.CreateBlock();
                        builder.Return(exitBlock, returned.Operation, returned.Value);
                        builder.Branch(
                            destination,
                            returned.Operation,
                            total.Program.Factory.Boolean(false),
                            blocks[initialization ? total.Program.Entry : pointBlock.Id],
                            exitBlock
                        );
                        break;
                    default:
                        Assert.Fail("Unexpected loop fixture instruction.");
                        break;
                }
            }
        }
        {
            artifact = artifact with
            {
                Callables = artifact.Callables.ReplaceReference(
                    artifact.Callables.Single(),
                    artifact.Callables.Single() with
                    {
                        Total = CompilerTotalCallableArtifactCodec.Encode(total with { Program = builder.Build() }),
                    }
                ),
            };
        }
        try
        {
            CompilerManifestArtifactJson.DeserializePrepared(
                CompilerManifestArtifactJson.SerializeProducerValidated(
                    artifact,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
                out _,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            );
            return false;
        }
        catch (System.Text.Json.JsonException)
        {
            return true;
        }
    }

    internal const string LoopSource = """
        using SharpProof.Attributes;
        public static class Subject { public static int Target(int x) {
            Contract.Ensures(Contract.Result<int>() == x);
            Contract.Ensures(Contract.Result<int>() == Contract.Old(x));
            while (x < 3) x++; return x;
        } }
        """;

    internal const string BeyondSearchSource = """
        using SharpProof.Attributes;
        public static class Subject { public static int Target(int x) {
            Contract.Requires(x == 0);
            Contract.Ensures(Contract.Result<int>() == x);
            Contract.Ensures(Contract.Result<int>() == 0);
            while (x < 6) x++; return x;
        } }
        """;

    [TestCase("zero-trip")]
    [TestCase("do-entry-mutation")]
    [TestCase("continue-break")]
    [TestCase("nested-shared")]
    [TestCase("ulong-wrap")]
    [TestCase("long-wrap")]
    public async Task SourceLoopNativeAndCachePreserveOriginalWitness(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);

        var (type, requirement, body) = kind switch
        {
            "zero-trip" => ("int", "x == 8", "while (x < 3) x++; return x;"),
            "do-entry-mutation" => ("int", "x == 0", "do { x++; } while (x < 3); return x;"),
            "continue-break" => ("int", "x == 0", "while (x < 3) { x++; if (x == 1) continue; break; } return x;"),
            "nested-shared" => ("int", "x == 0", "for (int i = 0; i < 1; i++) { for (int j = 0; j < 2; j++) x++; } return x;"),
            "ulong-wrap" => ("ulong", "x == ulong.MaxValue", "do { unchecked { x++; } } while (x != 0UL); return x;"),
            _ => ("long", "x == long.MaxValue", "do { unchecked { x++; } } while (x > 0L); return x;"),
        };
        var falseGoal = kind == "zero-trip" ? "Contract.Result<int>() == 0" : $"Contract.Result<{type}>() == Contract.Old(x)";
        using var project = await ShadowTestProject.CreateAsync(
            $$"""
            using SharpProof.Attributes;
            public static class Subject { public static {{type}} Target({{type}} x) {
                Contract.Requires({{requirement}});
                Contract.Ensures(Contract.Result<{{type}}>() == x);
                Contract.Ensures({{falseGoal}});
                {{body}}
            } }
            """,
            cacheEnabled: true
        );
        var preparation = project.Snapshot.Callables.Single();

        Assert.That(preparation.Total, Is.Not.Null, kind);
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
        Assert.That(plan!.LoopSearch, Is.Not.Null);
        Assert.Throws<ArgumentException>(new Action(() => new PassiveCallableSolver(plan.LoopSearch!)));
        using (var boundedBackend = new NativeCallableBackend(new SharpProof.Smt.IrSmtBackendOptions(WorkerBudgets.DefaultQueryRlimit)))
        {
            var budget = new MethodResourceBudget(
                () => boundedBackend.ConsumedResourceCount,
                WorkerBudgets.DefaultQueryRlimit,
                WorkerBudgets.DefaultMethodRlimit
            );
            Assert.Throws<ArgumentException>(
                new Action(() =>
                    new PassiveCallableSolver(plan.LoopSearch!, boundedBackend, budget, () => boundedBackend.ConsumedResourceCount)
                )
            );
            Assert.That(boundedBackend.ConsumedResourceCount, Is.Zero);
        }

        Assert.That(plan.EnsuresQuery(0).Assumptions.All(assumption => assumption.Justification is not UserAssumedJustification), Is.True);

        using var solver = new PassiveCallableSolver(plan);

        Assert.That(
            (await solver.VerifyFeasibilityAsync(cancellationToken: TestContext.CurrentContext.CancellationToken)).Kind,
            Is.EqualTo(PassiveCallableFeasibilityKind.Feasible),
            kind
        );
        Assert.That(
            (await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken)).Outcome,
            Is.TypeOf<ProvenOutcome>(),
            kind
        );

        var refuted = await solver.VerifyEnsuresAsync(1, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(refuted.Outcome, Is.TypeOf<RefutedOutcome>(), kind + ": " + refuted.Reason);
        Assert.That(refuted.EntryModel.Keys, Is.EquivalentTo(preparation.Total!.Parameters.Select(parameter => parameter.Entry)));

        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        for (var invocation = 0; invocation < 2; invocation++)
        {
            var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
            Assert.That(WorkerProtocolJson.Validate(response, project.Bind().InputHash, response.Manifest).IsValid, Is.True);
            if (invocation == 1)
            {
                Assert.That(response.Summary.CacheStatus, Is.EqualTo(WorkerCacheStatus.Hit));
            }
            var posts = Postconditions(response);
            Assert.That(
                posts.Select(result => result.Outcome),
                Is.EqualTo(ImmutableArray.Create(WorkerClaimOutcome.Proven, WorkerClaimOutcome.Refuted)),
                kind
            );
            Assert.That(posts.SelectMany(result => result.Assumptions).Any(assumption => assumption.Used), Is.False);
            Assert.That(posts[1].Model, Is.Not.Empty, kind);
        }
    }

    [Test]
    public async Task FiniteReturnBeyondSearchCannotProveFalseOrInventVacuity()
    {
        using var project = await ShadowTestProject.CreateAsync(BeyondSearchSource);
        var preparation = project.Snapshot.Callables.Single();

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
            (await solver.VerifyFeasibilityAsync(cancellationToken: TestContext.CurrentContext.CancellationToken)).Kind,
            Is.EqualTo(PassiveCallableFeasibilityKind.Unknown)
        );

        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var posts = Postconditions(response);

        Assert.That(
            posts.Select(result => result.Outcome),
            Is.EqualTo(ImmutableArray.Create(WorkerClaimOutcome.Proven, WorkerClaimOutcome.Unknown))
        );
        Assert.That(posts[1].Reason, Is.EqualTo(WorkerClaimReason.SolverIncomplete));
        Assert.That(posts.All(result => result.Vacuity == WorkerVacuityKind.None), Is.True);
    }

    [TestCase("assume", WorkerVacuityKind.NoModeledNormalReturn, true)]
    [TestCase("entry", WorkerVacuityKind.ContradictoryPreconditions, false)]
    [TestCase("infinite", WorkerVacuityKind.NoModeledNormalReturn, false)]
    public async Task AbstractNormalVacuityRetainsItsOriginalProvenance(string kind, WorkerVacuityKind expected, bool conditional)
    {
        ArgumentNullException.ThrowIfNull(kind);

        var prologue =
            kind == "assume" ? "Contract.Assume(false);"
            : kind == "entry" ? "Contract.Requires(x > 0); Contract.Requires(x < 0);"
            : "";
        var body = kind == "infinite" ? "while (true) { x++; }" : "while (x < 3) x++; return x;";
        using var project = await ShadowTestProject.CreateAsync(
            $$"""
            using SharpProof.Attributes;
            public static class Subject { public static int Target(int x) {
                {{prologue}} Contract.Ensures(false); {{body}}
            } }
            """
        );
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var post = Postconditions(response).Single();

        Assert.That(post.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(post.Vacuity, Is.EqualTo(expected));
        Assert.That(post.Assumptions.Any(assumption => assumption.Kind == WorkerAssumptionKind.UserAssume && assumption.Used), Is.EqualTo(conditional));
    }

    [TestCase("while (true) { }")]
    [TestCase("for (;;) { }")]
    [TestCase("L: goto L;")]
    public async Task EmptyInfiniteLoopAfterAssumeRoundTripsAndVerifies(string loop)
    {
        var source = $$"""
            using SharpProof.Attributes;
            public static class Subject { public static int Target(int x) {
                Contract.Assume(x >= 0);
                Contract.Ensures(false);
                {{loop}}
            } }
            """;
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        var json = CompilerManifestArtifactJson.SerializeProducerValidated(
            artifact, cancellationToken: TestContext.CurrentContext.CancellationToken);
        CompilerManifestArtifactJson.DeserializePrepared(
            json, out var preparations, cancellationToken: TestContext.CurrentContext.CancellationToken);
        var preparation = preparations.Single();
        Assert.That(preparation.Total, Is.Not.Null);
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var post = Postconditions(response).Single();
        Assert.That(post.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(post.Vacuity, Is.EqualTo(WorkerVacuityKind.NoModeledNormalReturn));
    }

    [Test]
    public async Task EmptyInfiniteLoopWithReachableReturnIsRefuted()
    {
        var source = """
            using SharpProof.Attributes;
            public static class Subject { public static int Target(int x) {
                Contract.Assume(x >= 0);
                Contract.Ensures(false);
                if (x == 0) return 0;
                for (;;) { }
            } }
            """;
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);
        var json = CompilerManifestArtifactJson.SerializeProducerValidated(
            artifact, cancellationToken: TestContext.CurrentContext.CancellationToken);
        CompilerManifestArtifactJson.DeserializePrepared(
            json, out var preparations, cancellationToken: TestContext.CurrentContext.CancellationToken);
        Assert.That(preparations.Single().Total, Is.Not.Null);
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var post = Postconditions(response).Single();
        Assert.That(post.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
    }

    [Test]
    public void NonVoidReachableReturnWithoutValueIsRejected()
    {
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(
            """
            using SharpProof.Attributes;
            public static class Subject { public static int Target(int x) {
                Contract.Ensures(Contract.Result<int>() == x);
                return x;
            } }
            """);
        CompilerManifestArtifactJson.DeserializePrepared(
            CompilerManifestArtifactJson.SerializeProducerValidated(
                artifact, cancellationToken: TestContext.CurrentContext.CancellationToken),
            out var preparations, cancellationToken: TestContext.CurrentContext.CancellationToken);
        var total = preparations.Single().Total!;
        var builder = new IrProgramBuilder(total.Program.Factory);
        var blocks = ImmutableDictionaryCapture.Create(total.Program.Blocks, block => block.Id, block => builder.CreateBlock());
        builder.SetEntry(blocks[total.Program.Entry]);
        foreach (var block in total.Program.Blocks)
        {
            foreach (var instruction in block.Instructions)
            {
                var destination = blocks[block.Id];
                switch (instruction)
                {
                    case IrAssignInstruction assign:
                        builder.Assign(destination, assign.Operation, assign.Target, assign.Value);
                        break;
                    case IrGotoInstruction go:
                        builder.Goto(destination, go.Operation, blocks[go.Target]);
                        break;
                    case IrBranchInstruction branch:
                        builder.Branch(destination, branch.Operation, branch.Condition, blocks[branch.WhenTrue], blocks[branch.WhenFalse]);
                        break;
                    case IrReturnInstruction returned:
                        builder.Return(destination, returned.Operation);
                        break;
                    case IrExceptionalExitInstruction exit:
                        builder.ExceptionalExit(destination, exit.Operation);
                        break;
                    default:
                        Assert.Fail($"Unexpected instruction: {instruction.GetType().Name}");
                        break;
                }
            }
        }
        var mutated = artifact with
        {
            Callables = artifact.Callables.ReplaceReference(
                artifact.Callables.Single(),
                artifact.Callables.Single() with { Total = CompilerTotalCallableArtifactCodec.Encode(total with { Program = builder.Build() }) })
        };
        var json = CompilerManifestArtifactJson.SerializeProducerValidated(
            mutated, cancellationToken: TestContext.CurrentContext.CancellationToken);
        Assert.Throws<System.Text.Json.JsonException>(new Action(() =>
            CompilerManifestArtifactJson.DeserializePrepared(json, out _, cancellationToken: TestContext.CurrentContext.CancellationToken)));
    }

    [Test]
    public async Task ActualSourceLoopProvesCutAndRefutesOnlyOriginalReplay()
    {
        using var project = await ShadowTestProject.CreateAsync(LoopSource);
        var preparation = project.Snapshot.Callables.Single();

        Assert.That(preparation.Total, Is.Not.Null);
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
            (await solver.VerifyFeasibilityAsync(cancellationToken: TestContext.CurrentContext.CancellationToken)).Kind,
            Is.EqualTo(PassiveCallableFeasibilityKind.Feasible)
        );
        Assert.That(
            (await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken)).Outcome,
            Is.TypeOf<ProvenOutcome>()
        );

        var refuted = await solver.VerifyEnsuresAsync(1, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(refuted.Outcome, Is.TypeOf<RefutedOutcome>(), refuted.Reason.ToString());
        Assert.That(refuted.EntryModel.Keys, Is.EquivalentTo(preparation.Total!.Parameters.Select(parameter => parameter.Entry)));

        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var posts = Postconditions(response);

        Assert.That(
            posts.Select(result => result.Outcome),
            Is.EqualTo(ImmutableArray.Create(WorkerClaimOutcome.Proven, WorkerClaimOutcome.Refuted))
        );
        Assert.That(posts[1].Model, Is.Not.Empty);
    }

    [Test]
    public async Task InvariantProtectedNonTerminatingLoopReportsNoModeledNormalReturn()
    {
        using var project = await ShadowTestProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public static class Subject { public static int Target(int x) {
                Contract.Requires(x >= 0);
                Contract.Ensures(false);
                while (x >= 0) { if (x < int.MaxValue) x++; }
                return x;
            } }
            """
        );
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var post = Postconditions(response).Single();

        Assert.That(post.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(post.Vacuity, Is.EqualTo(WorkerVacuityKind.NoModeledNormalReturn));
    }

    [Test]
    public async Task LongTerminatingLoopDoesNotReportNoModeledNormalReturnFromBoundedSearch()
    {
        using var project = await ShadowTestProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public static class Subject { public static int Target(int x) {
                Contract.Requires(x >= 0);
                Contract.Ensures(false);
                int i = 0;
                while (i < 1000) { i++; }
                return i;
            } }
            """
        );
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var post = Postconditions(response).Single();

        Assert.That(post.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
        Assert.That(post.Vacuity, Is.Not.EqualTo(WorkerVacuityKind.NoModeledNormalReturn));
    }

    private static ImmutableArray<WorkerClaimResult> Postconditions(WorkerVerifyResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        Assert.That(response.Errors, Is.Empty);
        var ids = response
            .Manifest.Claims.Where(claim => claim.Kind == WorkerClaimKind.Postcondition)
            .Select(claim => claim.ClaimId)
            .ToImmutableHashSet(StringComparer.Ordinal);
        return response.ClaimResults.Where(result => ids.Contains(result.ClaimId)).ToImmutableArray();
    }
}
