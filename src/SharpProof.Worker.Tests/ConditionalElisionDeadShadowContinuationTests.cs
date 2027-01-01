using System.Collections.Immutable;
using System.Numerics;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Frontend;
using SharpProof.Ir;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class ConditionalElisionDeadShadowContinuationTests
{
    [TestCase(7)]
    [TestCase(8)]
    public async Task CallerUsesBodyWithElidedInitializerArms(int expected)
    {
        var source = $$"""
            using SharpProof.Attributes;
            using System.Collections.Generic;
            public static class Subject {
                public static int Callee(bool flag) {
                    Contract.Requires(true);
                    Contract.Ensures(flag ? new List<int> { 1 }.Count > 0 : new List<int> { 2 }.Count > 0);
                    return 7;
                }
                public static int Target(bool flag) {
                    Contract.Ensures(Contract.Result<int>() == {{expected}});
                    return Callee(flag);
                }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var callee = response.Manifest.Claims.Single(claim =>
            claim.Kind == WorkerClaimKind.Postcondition && claim.CallableId.Contains("Subject.Callee", StringComparison.Ordinal)
        );
        var result = response.DeclaredClaims().Single(claim => claim.ClaimId == callee.ClaimId);
        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown), result.Reason.ToString());
        var caller = response.DeclaredClaims().Single(claim => claim.ClaimId != callee.ClaimId);
        if (expected == 7)
        {
            Assert.That(caller.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), caller.Reason.ToString());
        }
        else
        {
            Assert.That(caller.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), caller.Reason.ToString());
        }
    }

    [TestCase(8, "value != null && value.Length > 0")]
    [TestCase(7, "value != null && value.Length > 0")]
    [TestCase(8, "value == null ? throw new System.ArgumentException() : throw new System.InvalidOperationException()")]
    [TestCase(7, "value == null ? throw new System.ArgumentException() : throw new System.InvalidOperationException()")]
    public async Task AdjacentElidedCallsPreserveLiveIncrement(int expected, string nextArgument)
    {
        ArgumentNullException.ThrowIfNull(nextArgument);
        var source = $$"""
            using SharpProof.Attributes;
            public sealed class Sink {
                [System.Diagnostics.Conditional("ABSENT")] public void Log(bool value) { }
            }
            public static class Subject {
                [System.Diagnostics.Conditional("ABSENT")] static void Log(bool value) { }
                public static int Target(string value) {
                    Contract.Ensures(Contract.Result<int>() == {{expected}});
                    int result = 7;
                    (value == null ? throw new System.NullReferenceException() : new Sink())?.Log(value.Length > 0);
                    Log({{nextArgument}});
                    result++;
                    return result;
                }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.DeclaredClaims().Single();
        if (expected == 8)
        {
            Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
        }
        else
        {
            Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
        }
    }

    [TestCase(false, false, false)]
    [TestCase(true, false, false)]
    [TestCase(false, true, false)]
    [TestCase(false, false, true)]
    [TestCase(true, false, true)]
    public async Task ConditionalCollectionAddControlsItsWholeArgument(bool emitted, bool throws, bool wrapped)
    {
        var source =
            (emitted ? "#define INCLUDE_ADD\n" : "")
            + $$"""
                using SharpProof.Attributes;
                public sealed class Bag : System.Collections.IEnumerable {
                    [System.Diagnostics.Conditional("INCLUDE_ADD")] public void Add(int value) { }
                    public System.Collections.IEnumerator GetEnumerator() => null;
                }
                public static class Subject {
                    static Bag Keep(Bag bag) => bag;
                    {{(throws ? "[DoesNotThrow]" : "")}}
                    public static int Target() {
                        {{(throws ? "" : "Contract.Ensures(Contract.Result<int>() == 1);")}}
                        int x = 0;
                        var bag = {{(wrapped ? "Keep(" : "")}}new Bag { {{(throws ? "true ? throw null : 1" : "++x > 0 ? 1 : 2")}} }{{(
                    wrapped ? ")" : ""
                )}};
                        return x;
                    }
                }
                """;
        using var image = new MemoryStream();
        var compilation = TestCompilation.Create("ConditionalAdd", "#undef SHARPPROOF_CONTRACTS\n" + source);

        Assert.That(compilation.Emit(image).Success, Is.True);

        var tree = compilation.SyntaxTrees.Single();
        var root = await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken);
        var condition = root.DescendantNodes().OfType<ConditionalExpressionSyntax>().Single().Condition;
        var operation = compilation.GetSemanticModel(tree).GetOperation(condition)!;

        Assert.That(new CSharpInvocationEmissionPolicy(compilation).IsElided(operation), Is.EqualTo(!emitted));
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("collection-add", isCollectible: true);
        try
        {
            var target = context.LoadFromStream(image).GetType("Subject")!.GetMethod("Target")!;
            Assert.That(target.Invoke(null, null), Is.EqualTo(emitted ? 1 : 0));
        }
        finally
        {
            context.Unload();
        }
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);

        var claim = response.DeclaredClaims().Single();

        Assert.That(
            claim.Outcome,
            Is.Not.EqualTo(throws || emitted ? WorkerClaimOutcome.Refuted : WorkerClaimOutcome.Proven),
            claim.Reason.ToString()
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ConditionalMemberAddControlsReceiverEvaluation(bool emitted)
    {
        var source =
            (emitted ? "#define INCLUDE_ADD\n" : "")
            + """
                using SharpProof.Attributes;
                public sealed class Bag : System.Collections.IEnumerable {
                    [System.Diagnostics.Conditional("INCLUDE_ADD")] public void Add(int value) { }
                    public System.Collections.IEnumerator GetEnumerator() => null;
                }
                public sealed class Holder { public Bag Items { get { throw null; } } }
                public static class Subject {
                    [DoesNotThrow] public static int Target(bool flag) {
                        var holder = new Holder { Items = { flag ? 1 : 2 } };
                        return 0;
                    }
                }
                """;
        using var image = new MemoryStream();

        Assert.That(TestCompilation.Create("MemberAdd", source).Emit(image).Success, Is.True);
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("member-add", isCollectible: true);
        try
        {
            var target = context.LoadFromStream(image).GetType("Subject")!.GetMethod("Target")!;
            if (emitted)
            {
                var failure = Assert.Throws<System.Reflection.TargetInvocationException>(new Action(() => target.Invoke(null, [true])));
                Assert.That(failure!.InnerException, Is.TypeOf<NullReferenceException>());
            }
            else
            {
                Assert.That(target.Invoke(null, [true]), Is.Zero);
            }
        }
        finally
        {
            context.Unload();
        }
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);

        Assert.That(response.Errors, Is.Empty);

        var claim = response.DeclaredClaims().Single();
        if (emitted)
        {
            Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), claim.Reason.ToString());
        }
        else
        {
            Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Refuted), claim.Reason.ToString());
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ActualShadowFactoryPreservesOmittedConditionalInsideConstantBranch(bool branchEnabled)
    {
        const string library =
            "using SharpProof.Attributes; public static class Library { "
            + "public static int Target([Positive] int value) => value + 1; }";
        var source =
            "public static class Subject { public static int Target(int value) { if ("
            + (branchEnabled ? "true" : "false")
            + ") { Log(value > 0 ? true : false); } return Library.Target(value); } "
            + "[System.Diagnostics.Conditional(\"ABSENT\")] static void Log(bool argument) { } }";
        using var subject = await MetadataTestSubject.CreateAsync(library, source, includeSharpProofReference: true);

        Assert.That(subject.Method.Invoke(null, [17]), Is.EqualTo(18));
        Assert.That(subject.RootMethod.Invoke(null, [17]), Is.EqualTo(18));

        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Target");
        var graph = ControlFlowGraph.Create(syntax, model)!;

        Assert.That(graph.OriginalOperation.Syntax.SyntaxTree, Is.SameAs(tree));
        Assert.That(graph.OriginalOperation.SemanticModel!.Compilation, Is.SameAs(subject.Compilation));

        var logSyntax = syntax
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single(invocation => invocation.Expression.ToString() == "Log");
        var invocation = (IInvocationOperation)model.GetOperation(logSyntax)!;

        Assert.That(invocation.TargetMethod.IsConditional, Is.True);

        var emission = new CSharpInvocationEmissionPolicy(subject.Compilation);

        Assert.That(emission.IsElided(invocation, requireOwningInvocation: true), Is.True);

        var conditional = graph.Blocks.Single(block =>
            block.ConditionKind != ControlFlowConditionKind.None && block.BranchValue != null && emission.IsElided(block.BranchValue)
        );

        Assert.That(conditional.BranchValue!.Syntax.ToString(), Is.EqualTo("value > 0"));
        Assert.That(conditional.IsReachable, Is.EqualTo(branchEnabled));
        Assert.That(conditional.FallThroughSuccessor!.Destination!.IsReachable, Is.EqualTo(branchEnabled));
        Assert.That(conditional.ConditionalSuccessor!.Destination!.IsReachable, Is.EqualTo(branchEnabled));
        Assert.That(conditional.FallThroughSuccessor.Semantics, Is.EqualTo(ControlFlowBranchSemantics.Regular));
        Assert.That(conditional.ConditionalSuccessor.Semantics, Is.EqualTo(ControlFlowBranchSemantics.Regular));
        Assert.That(conditional.FallThroughSuccessor.FinallyRegions, Is.Empty);
        Assert.That(conditional.ConditionalSuccessor.FinallyRegions, Is.Empty);

        await WriteOwnedGraphAsync(graph, source, "dead-shadow-" + (branchEnabled ? "live" : "dead"), [invocation]);
        var references = CompilerCompilationCapture.CaptureReferences(
            subject.Compilation.References,
            CompilerCompilationCapture.ReferenceCaptureLimits.Default,
            TestContext.CurrentContext.CancellationToken
        );
        var batch = CompilerTotalCallableLowerer.PrepareShadowCallers(
            subject.Compilation,
            WorkerFeatureSet.All,
            CompilerCompilationCapture.CaptureTrees(subject.Compilation, TestContext.CurrentContext.CancellationToken).ToImmutableArray(),
            references,
            CompilerSpecificationPackProvider.ResolveConfiguration([]),
            TestContext.CurrentContext.CancellationToken,
            enableMetadataRequires: true
        );

        Assert.That(batch.Gaps, Is.Empty);
        Assert.That(batch.Callers, Has.Length.EqualTo(1));

        var body = batch.Callers.Single().Body;

        Assert.That(body.Clauses, Is.Empty);
        Assert.That(body.CallPreconditions, Has.Length.EqualTo(1));
        Assert.That(body.CallPreconditions.Single().MetadataClause, Is.Not.Null);

        var factory = body.Program.Factory;
        var entry = body.Parameters.Single().Entry;
        var replay = new IrProgramInterpreter(factory).Execute(
            body.Program,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
                entry,
                factory.CreateIntegerValue(factory.GetVariableInfo(entry).Type, 17)
            )
        );

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(18)));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ApproximationVariables, Is.Empty);
    }

    private static async Task WriteOwnedGraphAsync(
        ControlFlowGraph graph,
        string source,
        string scenario,
        IEnumerable<IInvocationOperation> owningInvocations
    )
    {
        ArgumentNullException.ThrowIfNull(graph);
        ArgumentNullException.ThrowIfNull(owningInvocations);
        ArgumentNullException.ThrowIfNull(scenario);
        ArgumentNullException.ThrowIfNull(source);
        var regionsBuilder = ImmutableArray.CreateBuilder<ControlFlowRegion>();
        var pending = ImmutableStack<ControlFlowRegion>.Empty.Push(graph.Root);
        while (!pending.IsEmpty)
        {
            pending = pending.Pop(out var region);
            regionsBuilder.Add(region);
            foreach (var nested in region.NestedRegions)
            {
                pending = pending.Push(nested);
            }
        }
        var regions = regionsBuilder.ToImmutable();
        var regionIds = ImmutableDictionaryCapture.Create(
            regions.Select((region, id) => region is null ? throw new System.ArgumentNullException(nameof(region)) : ((region, id))),
            item => item.region,
            item => item.id
        );
        var evidence = new
        {
            Source = source,
            Scenario = scenario,
            OriginalOperation = new
            {
                Kind = graph.OriginalOperation.Kind.ToString(),
                Tree = graph.OriginalOperation.Syntax.SyntaxTree.FilePath,
                Start = graph.OriginalOperation.Syntax.SpanStart,
                Length = graph.OriginalOperation.Syntax.Span.Length,
                Syntax = graph.OriginalOperation.Syntax.ToString(),
            },
            OwningInvocations = owningInvocations
                .Select(invocation => new
                {
                    Kind = invocation.Kind.ToString(),
                    Tree = invocation.Syntax.SyntaxTree.FilePath,
                    Start = invocation.Syntax.SpanStart,
                    Length = invocation.Syntax.Span.Length,
                    Syntax = invocation.Syntax.ToString(),
                    Target = invocation.TargetMethod.ToDisplayString(),
                })
                .ToImmutableArray(),
            Regions = regions
                .Select(region => new
                {
                    Id = regionIds[region],
                    Parent = region.EnclosingRegion == null ? (int?)null : regionIds[region.EnclosingRegion],
                    Kind = region.Kind.ToString(),
                    First = region.FirstBlockOrdinal,
                    Last = region.LastBlockOrdinal,
                })
                .ToImmutableArray(),
            Blocks = graph
                .Blocks.Select(block => new
                {
                    block.Ordinal,
                    block.IsReachable,
                    Kind = block.Kind.ToString(),
                    Region = regionIds[block.EnclosingRegion],
                    Condition = block.ConditionKind.ToString(),
                    Operations = block
                        .Operations.SelectMany(operation =>
                            operation is null ? throw new System.ArgumentNullException(nameof(operation)) : (operation.DescendantsAndSelf())
                        )
                        .Select(operation =>
                            operation is null
                                ? throw new System.ArgumentNullException(nameof(operation))
                                : (
                                    new
                                    {
                                        Kind = operation.Kind.ToString(),
                                        operation.IsImplicit,
                                        Tree = operation.Syntax.SyntaxTree.FilePath,
                                        Start = operation.Syntax.SpanStart,
                                        Length = operation.Syntax.Span.Length,
                                        Syntax = operation.Syntax.ToString(),
                                    }
                                )
                        )
                        .ToImmutableArray(),
                    BranchValue = block
                        .BranchValue?.DescendantsAndSelf()
                        .Select(operation =>
                            operation is null
                                ? throw new System.ArgumentNullException(nameof(operation))
                                : (
                                    new
                                    {
                                        Kind = operation.Kind.ToString(),
                                        operation.IsImplicit,
                                        Tree = operation.Syntax.SyntaxTree.FilePath,
                                        Start = operation.Syntax.SpanStart,
                                        Length = operation.Syntax.Span.Length,
                                        Syntax = operation.Syntax.ToString(),
                                    }
                                )
                        )
                        .ToImmutableArray(),
                    Fall = block.FallThroughSuccessor == null
                        ? null
                        : new
                        {
                            Semantics = block.FallThroughSuccessor.Semantics.ToString(),
                            Destination = block.FallThroughSuccessor.Destination?.Ordinal,
                            Finally = block
                                .FallThroughSuccessor.FinallyRegions.Select(region =>
                                    region is null ? throw new System.ArgumentNullException(nameof(region)) : (regionIds[region])
                                )
                                .ToImmutableArray(),
                        },
                    Alternative = block.ConditionalSuccessor == null
                        ? null
                        : new
                        {
                            Semantics = block.ConditionalSuccessor.Semantics.ToString(),
                            Destination = block.ConditionalSuccessor.Destination?.Ordinal,
                            Finally = block
                                .ConditionalSuccessor.FinallyRegions.Select(region =>
                                    region is null ? throw new System.ArgumentNullException(nameof(region)) : (regionIds[region])
                                )
                                .ToImmutableArray(),
                        },
                })
                .ToImmutableArray(),
        };
        var repositoryRoot = Environment.GetEnvironmentVariable("SHARPPROOF_REPO_ROOT") ?? TestContext.CurrentContext.WorkDirectory;
        var directory = Path.Combine(repositoryRoot, "artifacts", "coverage", "semantic", "conditional-elision-cfg");
        Directory.CreateDirectory(directory);
        var path = Path.Combine(directory, scenario + "-" + Guid.NewGuid().ToString("N") + ".json");
        await File.WriteAllTextAsync(
            path,
            System.Text.Json.JsonSerializer.Serialize(evidence),
            TestContext.CurrentContext.CancellationToken
        );
        TestContext.Out.WriteLine("Owned CFG evidence: " + path);
    }
}
