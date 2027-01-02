using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Ir;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

internal static class WorkerResponseClaims
{
    internal static ImmutableArray<WorkerClaimResult> DeclaredClaims(this WorkerVerifyResponse response)
    {
        ArgumentNullException.ThrowIfNull(response);
        var calls = response
            .Manifest.Claims.Where(static claim => claim.Kind == WorkerClaimKind.CallPrecondition)
            .Select(static claim => claim.ClaimId)
            .ToImmutableHashSet(StringComparer.Ordinal);
        return [.. response.ClaimResults.Where(result => !calls.Contains(result.ClaimId))];
    }
}

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class CallPreconditionClaimTests
{
    private const string Positive = "public static int F(int x) { Contract.Requires(x > 0); return x; }";

    private static string Subject(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        return "using SharpProof.Attributes;\npublic static class Subject {\n    " + Positive + "\n    " + members + "\n}\n";
    }

    private static async Task<WorkerVerifyResponse> VerifyAsync(string source, bool cacheEnabled = false)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete), () =>
            string.Join("; ", response.Errors.Select(static error => error.Code + ": " + error.Message))
        );
        return response;
    }

    private static ImmutableArray<(WorkerClaimManifestEntry Claim, WorkerClaimResult Result)> CallClaims(
        WorkerVerifyResponse response,
        string caller
    )
    {
        ArgumentNullException.ThrowIfNull(response);
        ArgumentNullException.ThrowIfNull(caller);
        return
        [
            .. response
                .Manifest.Claims.Where(claim =>
                    claim.Kind == WorkerClaimKind.CallPrecondition && claim.CallableId.Contains(caller, StringComparison.Ordinal)
                )
                .Select(claim =>
                    (
                        claim,
                        response.ClaimResults.Single(result =>
                            result is null ? throw new System.ArgumentNullException(nameof(result)) : (result.ClaimId == claim.ClaimId)
                        )
                    )
                ),
        ];
    }

    private static (WorkerClaimManifestEntry Claim, WorkerClaimResult Result) SingleCallClaim(WorkerVerifyResponse response, string caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(response);
        var claims = CallClaims(response, caller);
        Assert.That(claims, Has.Length.EqualTo(1), caller);
        return claims[0];
    }

    [Test]
    public async Task ContractFreeCallerThatViolatesIsRefutedAtTheCall()
    {
        var source = Subject("public static int Caller() { return F(-1); }");
        var response = await VerifyAsync(source);
        var (claim, result) = SingleCallClaim(response, "Subject.Caller");
        var caller = response.Manifest.Callables.Single(callable =>
            callable.CallableId.Contains("Subject.Caller", StringComparison.Ordinal)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
            Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.None));
            Assert.That(claim.Evidence, Is.EqualTo(WorkerClaimEvidence.CallSite));
            Assert.That(source.Substring(claim.Location.Start, claim.Location.Length), Is.EqualTo("F(-1)"));
            Assert.That(claim.Location.Line, Is.EqualTo(4));
            Assert.That(claim.CallPrecondition!.Callee, Does.Contain("Subject.F"));
            Assert.That(claim.CallPrecondition.ClauseOrdinal, Is.Zero);
            Assert.That(
                source.Substring(claim.CallPrecondition.ClauseLocation!.Start, claim.CallPrecondition.ClauseLocation.Length),
                Does.Contain("x > 0")
            );
            Assert.That(caller.SelectionReasons, Is.EqualTo(new[] { WorkerSelectionReason.DiscoveredCallPrecondition }));
            Assert.That(caller.SelectedFeatures, Is.EqualTo(new[] { WorkerSelectedFeature.Contracts }));
        }
    }

    [Test]
    public async Task ForwardingCallerIsRefutedWithItsOwnReplayableInput()
    {
        var response = await VerifyAsync(Subject("private static int Forward(int value) => F(value);"));
        var (_, result) = SingleCallClaim(response, "Subject.Forward");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));

        var input = result.Model.Single(value => value.Variable == "parameter:0");

        Assert.That(long.Parse(input.Value, System.Globalization.CultureInfo.InvariantCulture), Is.LessThanOrEqualTo(0));
    }

    [TestCase("Contract.Ensures(Contract.Result<int>() == -1);", "")]
    [TestCase("", "[DoesNotThrow]")]
    public async Task CallerWithOtherClaimsStillAnswersForTheCall(string clause, string attribute)
    {
        ArgumentNullException.ThrowIfNull(clause);
        ArgumentNullException.ThrowIfNull(attribute);

        var response = await VerifyAsync(Subject(attribute + " public static int Caller() { " + clause + " return F(-1); }"));
        var (_, call) = SingleCallClaim(response, "Subject.Caller");
        var other = response.Manifest.Claims.Single(claim =>
            claim.CallableId.Contains("Subject.Caller", StringComparison.Ordinal) && claim.Kind != WorkerClaimKind.CallPrecondition
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                response.ClaimResults.Single(result => result.ClaimId == other.ClaimId).Outcome,
                Is.EqualTo(WorkerClaimOutcome.Proven)
            );
            Assert.That(call.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
        }
    }

    [TestCase("public static int Caller() { return F(1); }", TestName = "Literal")]
    [TestCase("public static int Caller(int y) { Contract.Requires(y > 1); return F(y); }", TestName = "OwnRequires")]
    [TestCase("public static int Caller(int y) { return y > 0 ? F(y) : 0; }", TestName = "Guard")]
    [TestCase("public static int Caller(int y) { if (y <= 0) { return 0; } return F(y); }", TestName = "EarlyReturn")]
    public async Task SatisfiedCallIsProven(string caller)
    {
        ArgumentNullException.ThrowIfNull(caller);

        var response = await VerifyAsync(Subject(caller));
        var (_, result) = SingleCallClaim(response, "Subject.Caller");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task OwnRequiresThatEstablishesTheCallIsMarkedUsed()
    {
        var response = await VerifyAsync(Subject("public static int Caller(int y) { Contract.Requires(y > 1); return F(y); }"));
        var (_, result) = SingleCallClaim(response, "Subject.Caller");

        Assert.That(result.Assumptions.Single(assumption => assumption.Kind == WorkerAssumptionKind.Precondition).Used, Is.True);
    }

    [Test]
    public async Task CallInALoopIsProvenByTheLoopInvariant()
    {
        var response = await VerifyAsync(
            Subject(
                """
                public static int Caller(int n) {
                    var total = 0;
                    for (var i = 0; i < n; i++) { total = F(i + 1); }
                    return total;
                }
                """
            )
        );
        var (_, result) = SingleCallClaim(response, "Subject.Caller");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task CallInALoopUnderBodyAssumptionsReportsThem()
    {
        var response = await VerifyAsync(
            Subject(
                """
                public static int Caller(int n, int step) {
                    Contract.Assume(step > 0); Contract.Assume(step < 10);
                    var total = 0;
                    for (var i = 0; i < n; i++) { if (i < 100) { total = F(i + step); } }
                    return total;
                }
                """
            )
        );
        var (_, result) = SingleCallClaim(response, "Subject.Caller");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
        Assert.That(result.Assumptions.Count(static assumption => assumption.Used), Is.EqualTo(2));
    }

    [Test]
    public async Task ViolationInALoopIsRefuted()
    {
        var response = await VerifyAsync(
            Subject(
                """
                public static int Caller(int n) {
                    var total = 0;
                    for (var i = 0; i < n; i++) { total = F(i - 1); }
                    return total;
                }
                """
            )
        );
        var (_, result) = SingleCallClaim(response, "Subject.Caller");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted), result.Reason.ToString());
    }

    [Test]
    public async Task LoopCutModelOfAHoldingCallIsNeverARefutation()
    {
        var response = await VerifyAsync(
            Subject(
                """
                public static int Caller() {
                    var state = 1;
                    for (var i = 0; i < 5; i++) { state = (state * 3 + 1) % 7 + 1; }
                    return F(state);
                }
                """
            )
        );

        Assert.That(SingleCallClaim(response, "Subject.Caller").Result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Refuted));
    }

    [Test]
    public async Task EachClauseIsItsOwnClaim()
    {
        var response = await VerifyAsync(
            """
            using SharpProof.Attributes;
            public static class Subject {
                public static int F(int x) { Contract.Requires(x > 0); Contract.Requires(x < 10); return x; }
                public static int Caller() { return F(20); }
            }
            """
        );
        var claims = CallClaims(response, "Subject.Caller");

        Assert.That(
            claims.Select(static row => (row.Claim.CallPrecondition!.ClauseOrdinal, row.Result.Outcome)),
            Is.EqualTo(new[] { (0, WorkerClaimOutcome.Proven), (1, WorkerClaimOutcome.Refuted) })
        );
    }

    [TestCase(
        """
        using SharpProof.Attributes;
        public sealed class C {
            public C(int n) { Contract.Requires(n > 0); }
            public static C Caller() { return new C(0); }
        }
        """,
        TestName = "Constructor"
    )]
    [TestCase(
        """
        using SharpProof.Attributes;
        public sealed class C {
            public int M(int n) { Contract.Requires(n > 0); return n; }
            public static int Caller(C c) { Contract.Requires(c != null); return c.M(0); }
        }
        """,
        TestName = "InstanceMethod"
    )]
    [TestCase(
        """
        using SharpProof.Attributes;
        public static class C {
            public static int M([Positive] int n) { return n; }
            public static int Caller() { return M(0); }
        }
        """,
        TestName = "ClosedParameterAttribute"
    )]
    [TestCase(
        """
        using SharpProof.Attributes;
        public static class C {
            public static int M(ref int n) { Contract.Requires(n > 0); return n; }
            public static int Caller() { var n = 0; return M(ref n); }
        }
        """,
        TestName = "RefLocalArgument"
    )]
    public async Task EveryModeledCallFormIsChecked(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var response = await VerifyAsync(source);

        Assert.That(SingleCallClaim(response, "C.Caller").Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
    }

    [TestCase("public sealed class Limit([Positive] int n) { public int Max => n; }", 1, "Proven")]
    [TestCase("public sealed class Limit([Positive] int n) { public int Max => n; }", 0, "Refuted")]
    [TestCase("public sealed record Limit([InRange(1, 100)] int Max);", 100, "Proven")]
    [TestCase("public sealed record Limit([InRange(1, 100)] int Max);", 101, "Refuted")]
    public async Task PrimaryConstructorCallsCheckParameterAttributes(string declaration, int argument, string outcome)
    {
        var response = await VerifyAsync(
            $$"""
            using SharpProof.Attributes;
            {{declaration}}
            public static class C { public static Limit Caller() => new Limit({{argument}}); }
            """
        );

        var (claim, result) = SingleCallClaim(response, "C.Caller");
        Assert.That(claim.CallPrecondition!.ClauseLocation, Is.Not.Null);
        Assert.That(result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), result.Reason.ToString());
        Assert.That(response.Manifest.UncheckedCallSites, Is.Zero);
    }

    [TestCase("public static int F(int x) => x;")]
    [TestCase("[System.Runtime.InteropServices.DllImport(\"unused\")] public static extern int F(int x);")]
    public async Task CompanionClauseIsAnObligation(string declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);

        var response = await VerifyAsync(
            $$"""
            using SharpProof.Attributes;
            public static class Target { {{declaration}} }
            [ContractFor(typeof(Target))]
            public static class TargetContracts {
                public static int F(int x) { Contract.Requires(x > 0); return 0; }
            }
            public static class Consumer { public static int Caller() { return Target.F(0); } }
            """
        );

        Assert.That(SingleCallClaim(response, "Consumer.Caller").Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
    }

    [Test]
    public async Task UnprovableCallIsUnknownNotRefuted()
    {
        var response = await VerifyAsync(Subject("public static int Caller() { return F(System.Environment.TickCount); }"));
        var (_, result) = SingleCallClaim(response, "Subject.Caller");
        var caller = response.CallableResults.Single(callable => callable.CallableId.Contains("Subject.Caller", StringComparison.Ordinal));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
            Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
            Assert.That(caller.Coverage, Is.EqualTo(WorkerCallableCoverage.Incomplete));
        }
    }

    [Test]
    public async Task ContradictoryCallerIsVacuous()
    {
        var response = await VerifyAsync(
            Subject("public static int Caller(int y) { Contract.Requires(y > 0); Contract.Requires(y < 0); return F(-1); }")
        );
        var (_, result) = SingleCallClaim(response, "Subject.Caller");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(result.Vacuity, Is.EqualTo(WorkerVacuityKind.ContradictoryPreconditions));
        }
    }

    [Test]
    public async Task InlinedCalleeAnswersForItsOwnCalls()
    {
        var response = await VerifyAsync(
            """
            using SharpProof.Attributes;
            public static class Subject {
                public static int Inner(int x) { Contract.Requires(x > 0); return x; }
                public static int Middle(int y) { Contract.Requires(y > 0); return Inner(y); }
                public static int Outer() { return Middle(0); }
            }
            """
        );
        var outer = SingleCallClaim(response, "Subject.Outer");
        var middle = SingleCallClaim(response, "Subject.Middle");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(outer.Claim.CallPrecondition!.Callee, Does.Contain("Subject.Middle"));
            Assert.That(outer.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
            Assert.That(middle.Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        }
    }

    [Test]
    public async Task ContractFreeMiddleCallerDoesNotRepeatItsFailureInItsCallers()
    {
        var response = await VerifyAsync(
            """
            using SharpProof.Attributes;
            public static class Subject {
                public static int Inner(int x) { Contract.Requires(x > 0); return x; }
                public static int Middle(int y) { return Inner(y); }
                public static int Outer() { return Middle(1); }
            }
            """
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SingleCallClaim(response, "Subject.Middle").Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
            Assert.That(CallClaims(response, "Subject.Outer"), Is.Empty);
        }
    }

    [TestCase("public static int Caller(int y) { int Local(int v) => F(v); return Local(y); }", TestName = "LocalFunction")]
    [TestCase(
        "private static int P => F(-1); public static int Caller() { Contract.Ensures(Contract.Result<int>() == -1); return P; }",
        TestName = "Getter"
    )]
    public async Task FrameThatCannotBeARootLeavesTheCallWithItsOwner(string caller)
    {
        ArgumentNullException.ThrowIfNull(caller);

        var response = await VerifyAsync(Subject(caller));

        Assert.That(SingleCallClaim(response, "Subject.Caller").Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
    }

    [Test]
    public async Task EntryInitializerKeepsAWitnessFromBeingARefutation()
    {
        var response = await VerifyAsync(
            """
            using SharpProof.Attributes;
            public static class Target { public static int F(int x) { Contract.Requires(x > 0); return x; } }
            public static class Subject {
                private static readonly int[] Table = new int[4];
                public static int Caller() { return Target.F(-1); }
            }
            """
        );
        var (_, result) = SingleCallClaim(response, "Subject.Caller");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
            Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
        }
    }

    [TestCase("public static System.Func<int> Caller() { return () => F(-1); }", TestName = "Lambda")]
    [TestCase("private static int P => F(-1); public static int Caller() { return P; }", TestName = "AccessorWithoutASelectedCaller")]
    public async Task CallInAnUnmodeledBodyHasNoClaim(string caller)
    {
        ArgumentNullException.ThrowIfNull(caller);

        var response = await VerifyAsync(Subject(caller));

        Assert.That(CallClaims(response, "Subject."), Is.Empty);
    }

    [TestCase(
        """
        using SharpProof.Attributes;
        public class C {
            public virtual int M(int n) { Contract.Requires(n > 0); return n; }
            public static int Caller(C c) { return c.M(0); }
        }
        """,
        TestName = "Virtual"
    )]
    [TestCase(
        """
        using SharpProof.Attributes;
        public static class T {
            private static readonly int Seed = System.Environment.ProcessorCount;
            public static int M(int n) { Contract.Requires(n > 0); return n + Seed; }
        }
        public static class C { public static int Caller() { return T.M(0); } }
        """,
        TestName = "InitializedCalleeType"
    )]
    public async Task CallToAnUnmodeledCalleeHasNoClaim(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var response = await VerifyAsync(source);

        Assert.That(CallClaims(response, "C.Caller"), Is.Empty);
    }

    [Test]
    public async Task StaticHelperThatDoesNotReadItsInitializerStillChecksItsPrecondition()
    {
        var response = await VerifyAsync(
            """
            using SharpProof.Attributes;
            public static class T {
                private static readonly int Seed = System.Environment.ProcessorCount;
                public static int M(int n) { Contract.Requires(n > 0); return n; }
            }
            public static class C { public static int Caller() { return T.M(0); } }
            """
        );
        var claim = SingleCallClaim(response, "C.Caller").Result;

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
        Assert.That(claim.Reason, Is.EqualTo(WorkerClaimReason.CounterexampleNotReplayable));
    }

    [Test]
    public async Task CallToASameTypeCalleeUnderAnInitializerIsChecked()
    {
        var response = await VerifyAsync(
            """
            using SharpProof.Attributes;
            public static class C {
                private static readonly int[] Table = new int[4];
                public static int M(int n) { Contract.Requires(n > 0); return n; }
                public static int Caller() { return M(0); }
                public static int Fine() { return M(1); }
            }
            """
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SingleCallClaim(response, "C.Caller").Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
            Assert.That(SingleCallClaim(response, "C.Fine").Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        }
    }

    [Test]
    public async Task CallToACalleeUnderAFreshValueInitializerIsChecked()
    {
        var response = await VerifyAsync(
            """
            using SharpProof.Attributes;
            public static class T {
                private static readonly int[] Table = new int[4];
                public static int M(int n) { Contract.Requires(n > 0); return n; }
            }
            public static class C {
                public static int Caller() { return T.M(0); }
                public static int Fine() { return T.M(1); }
            }
            """
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(SingleCallClaim(response, "C.Caller").Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Unknown));
            Assert.That(SingleCallClaim(response, "C.Fine").Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
        }
    }

    [Test]
    public async Task MethodsOfAGenericTypeCanBeCallers()
    {
        var response = await VerifyAsync(
            """
            using SharpProof.Attributes;
            public static class Target { public static int F(int x) { Contract.Requires(x > 0); return x; } }
            public sealed class Box<T> { public int Caller() { return Target.F(-1); } }
            """
        );

        Assert.That(SingleCallClaim(response, "Box").Result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task ProjectWithoutRequiresPublishesNothing()
    {
        var response = await VerifyAsync("public static class Subject { public static int F(int x) => x; public static int Caller() => F(1); }");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(response.Manifest.Callables, Is.Empty);
            Assert.That(response.Manifest.Claims, Is.Empty);
        }
    }

    [Test]
    public async Task CallerWithoutACheckedCallIsNotPublished()
    {
        var response = await VerifyAsync(Subject("public static int Caller(int y) { if (false) { return F(-1); } return y; }"));

        Assert.That(response.Manifest.Callables.Select(static callable => callable.CallableId), Has.None.Contains("Subject.Caller"));
    }

    [Test]
    public async Task ClaimIdentitySurvivesAMovedCallAndDistinguishesRepeats()
    {
        const string body = "public static int Caller() { return F(1) + F(2); }";
        var first = CallClaims(await VerifyAsync(Subject(body)), "Subject.Caller");
        var moved = CallClaims(await VerifyAsync(Subject("\n\n" + body)), "Subject.Caller");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first, Has.Length.EqualTo(2));
            Assert.That(first.Select(static row => row.Claim.ClaimId).Distinct().Count(), Is.EqualTo(2));
            Assert.That(moved.Select(static row => row.Claim.ClaimId), Is.EqualTo(first.Select(static row => row.Claim.ClaimId)));
            Assert.That(moved[0].Claim.Location.Line, Is.EqualTo(first[0].Claim.Location.Line + 2));
        }
    }

    [Test]
    public void ClaimIdentitySurvivesAnAssemblyVersionChange()
    {
        static string ClaimId(string version)
        {
            ArgumentNullException.ThrowIfNull(version);
            var source = Subject("public static int Caller() { return F(1); }")
                .Replace(
                    "public static class Subject",
                    "[assembly: System.Reflection.AssemblyVersion(\"" + version + "\")]\npublic static class Subject",
                    StringComparison.Ordinal
                );
            return CompilerTotalCallableArtifactTests
                .CreateArtifact(source)
                .Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.CallPrecondition)
                .ClaimId;
        }

        Assert.That(ClaimId("2.0.0.0"), Is.EqualTo(ClaimId("1.0.0.0")));
    }

    private static CSharpCompilation ConsumerCompilation(string name, string path, string source, params MetadataReference[] references)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(path);
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(references);
        var compilation = CSharpCompilation.Create(
            name,
            [CSharpSyntaxTree.ParseText(source, path: path)],
            TestMetadataReferences.WithSharpProof.AddRange(references),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        return compilation;
    }

    private static (ClaimManifestBuildResult Discovery, CompilerManifestArtifact Artifact) Census(
        string source,
        params MetadataReference[] references
    )
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(references);
        var compilation = ConsumerCompilation("CallCensus", "Subject.cs", source, references);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        return (
            discovery,
            CompilerManifestArtifactProducer.Create(
                compilation,
                "/project",
                "net9.0",
                WorkerFeatureSet.All,
                discovery,
                WorkerBudgets.DefaultMaximumExpressionDepth,
                TestContext.CurrentContext.CancellationToken
            )
        );
    }

    [Test]
    public void BodyThatNamesNoCalleeWithAPreconditionStaysUnbound()
    {
        var (discovery, _) = Census(
            Subject(
                """
                public static int Caller() { return F(1); }
                public static int Unrelated(int x) { var y = x + 1; return System.Math.Max(y, 2); }
                """
            )
        );
        var compilation = discovery.Targets.Keys.First(static method => method.Name == "F").ContainingAssembly;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(compilation.Name, Is.EqualTo("CallCensus"));
            Assert.That(discovery.BoundCallSyntax, Is.Not.Empty);
            Assert.That(discovery.BoundCallSyntax.Select(static node => node.ToString()), Has.None.Contains("Max"));
            Assert.That(
                discovery.BoundCallSyntax.Select(static node =>
                    node.Ancestors().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().First().Identifier.ValueText
                ),
                Has.All.EqualTo("Caller")
            );
        }
    }

    [Test]
    public void ProjectWithoutPreconditionsBindsNothing()
    {
        var (discovery, artifact) = Census(
            "public static class Subject { public static int F(int x) => x; public static int Caller() => F(1); }"
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(discovery.BoundCallSyntax, Is.Empty);
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
        }
    }

    [TestCase(
        "public sealed class C { public C(int n) { Contract.Requires(n > 0); } public static C Caller() { return new(0); } }",
        TestName = "TargetTypedConstruction"
    )]
    [TestCase(
        "using Alias = C; public sealed class C { public C(int n) { Contract.Requires(n > 0); } public static C Caller() { return new Alias(0); } }",
        TestName = "AliasedConstruction"
    )]
    public void CallThatDoesNotSpellItsCalleeIsStillFound(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var usings = body.StartsWith("using ", StringComparison.Ordinal)
            ? "using SharpProof.Attributes; "
            : "using SharpProof.Attributes;\n";
        var (discovery, _) = Census(usings + body);

        Assert.That(discovery.PreconditionCallSites, Has.Length.EqualTo(1));
    }

    [TestCase("public static int Caller() { return F(1); }", 0, TestName = "Checked")]
    [TestCase("public static System.Func<int> Caller() { return () => F(-1); }", 1, TestName = "Lambda")]
    [TestCase(
        "public static async System.Threading.Tasks.Task<int> Caller() { await System.Threading.Tasks.Task.Yield(); return F(1); }",
        0,
        TestName = "AsyncCaller"
    )]
    [TestCase(
        "public static int First() { return F(1); } public static System.Func<int> Second() { return () => F(1) + F(2); }",
        2,
        TestName = "CheckedAndUnchecked"
    )]
    [TestCase("public static System.Func<int, int> Caller() { return F; }", 1, TestName = "MethodGroup")]
    [TestCase(
        "public static System.Func<int, int> Caller() { return new System.Func<int, int>(Subject.F); }",
        1,
        TestName = "ExplicitDelegate"
    )]
    [TestCase(
        "public static int G<T>(int x) { Contract.Requires(x > 0); return x; } public static System.Func<int, int> Caller() { return G<string>; }",
        1,
        TestName = "GenericMethodGroup"
    )]
    [TestCase("public static string Caller() { return nameof(F); }", 0, TestName = "NameOf")]
    [TestCase("public static System.Func<int, int> Caller() { var x = F(1); return F; }", 1, TestName = "CheckedCallBesideAMethodGroup")]
    public void SummaryCountsVisibleCallsNoClaimChecks(string members, int expected)
    {
        ArgumentNullException.ThrowIfNull(members);

        var (_, artifact) = Census(Subject(members));

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(expected));
    }

    [TestCase(
        "public sealed class N { public int V; public static N operator -(N a) { Contract.Requires(a.V > 0); return a; } }",
        "var r = -new N();",
        TestName = "UnaryOperator"
    )]
    [TestCase(
        "public sealed class N { public int V; public static N operator +(N a, N b) { Contract.Requires(b.V > 0); return a; } }",
        "var r = new N() + new N();",
        TestName = "BinaryOperator"
    )]
    [TestCase(
        "public sealed class N { public int V; public static N operator ++(N a) { Contract.Requires(a.V > 0); return a; } }",
        "var n = new N(); n++;",
        TestName = "Increment"
    )]
    [TestCase(
        "public sealed class N { public int V; public static N operator +(N a, int b) { Contract.Requires(b > 0); return a; } }",
        "var n = new N(); n += -1;",
        TestName = "CompoundAssignment"
    )]
    [TestCase(
        "public sealed class N { public int V; public static bool operator true(N a) { Contract.Requires(a.V > 0); return true; } public static bool operator false(N a) => false; }",
        "if (new N()) { }",
        TestName = "TrueOperator"
    )]
    [TestCase(
        "public sealed class N { public int V; public static implicit operator N(int x) { Contract.Requires(x > 0); return new N(); } }",
        "N n = -1;",
        TestName = "ImplicitConversion"
    )]
    [TestCase(
        "public sealed class D : System.IDisposable { public int V; public void Dispose() { Contract.Requires(V > 0); } }",
        "using (var d = new D()) { }",
        TestName = "UsingStatement"
    )]
    [TestCase(
        "public sealed class D : System.IDisposable { public int V; public void Dispose() { Contract.Requires(V > 0); } }",
        "using var d = new D();",
        TestName = "UsingDeclaration"
    )]
    [TestCase(
        "public sealed class D : System.IDisposable { public int V; public void Dispose() { Contract.Requires(V > 0); } }",
        "var d = new D(); using (d) { }",
        TestName = "UsingExpression"
    )]
    [TestCase(
        "public sealed class L : System.Collections.IEnumerable { public void Add(int x) { Contract.Requires(x > 0); } public System.Collections.IEnumerator GetEnumerator() => null!; }",
        "var l = new L { -1 };",
        TestName = "CollectionInitializer"
    )]
    [TestCase(
        "public sealed class L : System.Collections.IEnumerable { public void Add(int x) { Contract.Requires(x > 0); } public System.Collections.IEnumerator GetEnumerator() => null!; }",
        "L l = [-1];",
        TestName = "CollectionExpression"
    )]
    [TestCase(
        "public sealed class P { public int V; public void Deconstruct(out int a, out int b) { Contract.Requires(V > 0); a = 0; b = 0; } }",
        "var (a, b) = new P();",
        TestName = "Deconstruction"
    )]
    [TestCase(
        "public sealed class P { public int V; public void Deconstruct(out int a, out int b) { Contract.Requires(V > 0); a = 0; b = 0; } }",
        "foreach (var (a, b) in new P[0]) { }",
        TestName = "ForEachDeconstruction"
    )]
    [TestCase(
        "public sealed class P { public int V; public void Deconstruct(out int a, out int b) { Contract.Requires(V > 0); a = 0; b = 0; } }",
        "var x = new P() is (1, 2);",
        TestName = "PositionalPattern"
    )]
    [TestCase(
        "public sealed class Q { public int V; public Q Select(System.Func<int, int> f) { Contract.Requires(V > 0); return this; } }",
        "var r = from x in new Q() select x + 1;",
        TestName = "QueryClause"
    )]
    [TestCase(
        "public sealed class S { public int Length => 1; public int this[int i] { get { Contract.Requires(i > 0); return 0; } } }",
        "var x = new S() is [0];",
        TestName = "ListPattern"
    )]
    [TestCase(
        "public sealed class S { public int Length => 1; public int this[int i] { get { Contract.Requires(i > 5); return 0; } } }",
        "var x = new S()[^1];",
        TestName = "IndexFromEnd"
    )]
    [TestCase(
        "public sealed class S { public int Length => 1; public int Slice(int start, int length) { Contract.Requires(length > 5); return 0; } }",
        "var x = new S()[0..1];",
        TestName = "RangeSlice"
    )]
    [TestCase(
        "public sealed class S { public int this[int i] { get { Contract.Requires(i > 0); return 0; } } }",
        "var s = new S(); var v = s?[-1];",
        TestName = "ConditionalElement"
    )]
    [TestCase(
        "public sealed class S { public int V; public int P { get { Contract.Requires(V > 0); return 0; } } }",
        "var s = new S(); var v = s?.P;",
        TestName = "ConditionalProperty"
    )]
    [TestCase(
        "public sealed class S { public int this[int i] { set { Contract.Requires(i > 0); } } }",
        "var s = new S { [-1] = 0 };",
        TestName = "ElementInitializer"
    )]
    [TestCase(
        "public sealed class S { public int Length => 1; public int this[int i] => 0; public S Slice(int start, int length) { Contract.Requires(length > 5); return this; } }",
        "var x = new S() is [.. var rest];",
        TestName = "SlicePattern"
    )]
    public void ACallTheSourceDoesNotSpellIsCheckedOrCounted(string types, string body)
    {
        var (_, artifact) = Census(
            "using SharpProof.Attributes;\n" + types + "\npublic static class C { public static void M() { " + body + " } }\n"
        );
        var claimed = artifact.Manifest.Claims.Count(static claim => claim.Kind == WorkerClaimKind.CallPrecondition);

        Assert.That(
            claimed + artifact.Manifest.UncheckedCallSites,
            Is.EqualTo(1),
            $"claims={claimed} unchecked={artifact.Manifest.UncheckedCallSites}"
        );
    }

    [TestCase(
        "public sealed class E { public bool Done; public int Current => 0; public bool MoveNext() => false; } public sealed class L { public int V; public E GetEnumerator() { Contract.Requires(V > 0); return new E(); } }",
        "foreach (var x in new L()) { }",
        TestName = "ForEachEnumerator"
    )]
    [TestCase(
        "public sealed class E { public int V; public int Current => 0; public bool MoveNext() { Contract.Requires(V > 0); return false; } } public sealed class L { public E GetEnumerator() => new E(); }",
        "foreach (var x in new L()) { }",
        TestName = "ForEachMoveNext"
    )]
    public void AForEachEnumeratorPreconditionIsCountedEvenWhenClaimed(string types, string body)
    {
        var (_, artifact) = Census(
            "using SharpProof.Attributes;\n" + types + "\npublic static class C { public static void M() { " + body + " } }\n"
        );

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
    }

    [Test]
    public void AnInterpolationHandlerConstructorWithAPreconditionIsCounted()
    {
        var (_, artifact) = Census(
            """
            using SharpProof.Attributes;
            [System.Runtime.CompilerServices.InterpolatedStringHandler]
            public ref struct H {
                public H(int literalLength, int formattedCount) { Contract.Requires(literalLength > 5); }
                public void AppendLiteral(string s) { }
            }
            public static class C { static void Take(H h) { } public static void M() { Take($"ab"); } }
            """
        );
        var claimed = artifact.Manifest.Claims.Count(static claim => claim.Kind == WorkerClaimKind.CallPrecondition);

        Assert.That(claimed + artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
    }

    [Test]
    public void AUsingWhoseDisposeHasNoPreconditionIsNotCounted()
    {
        var (_, artifact) = Census(
            """
            using SharpProof.Attributes;
            public sealed class N { public static N operator -(N a) { Contract.Requires(a != null); return a; } }
            public sealed class D : System.IDisposable { public void Dispose() { } }
            public static class C { public static void M() { using (var d = new D()) { } } }
            """
        );

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
    }

    [TestCase("using (var d = new D(-1)) { Check(0); }", 1)]
    [TestCase("using (D first = new D(-1), second = new D(1)) { Check(0); }", 2)]
    public void ImplicitDisposalsKeepSeparateConstructorAndBodyObligations(string body, int resources)
    {
        var source = $$"""
            using SharpProof.Attributes;
            public sealed class D : System.IDisposable {
                public int V;
                public D(int n) { Contract.Requires(n > 0); V = n; }
                public void Dispose() { Contract.Requires(V > 0); }
            }
            public static class C {
                static void Check(int n) { Contract.Requires(n > 0); }
                public static void M() { {{body}} }
            }
            """;
        var (_, artifact) = Census(source);
        var sites = artifact.Manifest.Claims.Where(static claim => claim.Kind == WorkerClaimKind.CallPrecondition)
            .Select(claim => source.Substring(claim.Location.Start, claim.Location.Length)).ToArray();

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
        Assert.That(sites.Count(site => site == body), Is.EqualTo(resources));
        Assert.That(sites.Count(static site => site.StartsWith("new D(", StringComparison.Ordinal)), Is.EqualTo(resources));
        Assert.That(sites, Does.Contain("Check(0)"));
    }

    [Test]
    public void AnAwaiterWithAPreconditionIsCounted()
    {
        var (_, artifact) = Census(
            """
            using SharpProof.Attributes;
            public sealed class A : System.Runtime.CompilerServices.INotifyCompletion {
                public bool IsCompleted => true;
                public void OnCompleted(System.Action a) { }
                public void GetResult() { }
            }
            public sealed class W { public int V; public A GetAwaiter() { Contract.Requires(V > 0); return new A(); } }
            public static class C { public static async System.Threading.Tasks.Task M() { await new W(); } }
            """
        );

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
    }

    [Test]
    public void AnInterpolationHandlerWithAPreconditionIsCounted()
    {
        var (_, artifact) = Census(
            """
            using SharpProof.Attributes;
            [System.Runtime.CompilerServices.InterpolatedStringHandler]
            public ref struct H {
                public H(int literalLength, int formattedCount) { }
                public void AppendLiteral(string s) { Contract.Requires(s.Length > 5); }
            }
            public static class C { static void Take(H h) { } public static void M() { Take($"ab"); } }
            """
        );
        var claimed = artifact.Manifest.Claims.Count(static claim => claim.Kind == WorkerClaimKind.CallPrecondition);

        Assert.That(claimed + artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
    }

    [Test]
    public void AParamsCallWithUnmodeledElementsCannotDropItsPrecondition()
    {
        var (_, artifact) = Census(
            """
            using SharpProof.Attributes;
            public static class C {
                public static void H(int n, params object[] args) { Contract.Requires(n > 0); }
                public static int Caller(int x) { H(0, x); return x; }
            }
            """
        );

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
        Assert.That(artifact.Manifest.Claims.Select(static claim => claim.Kind), Has.None.EqualTo(WorkerClaimKind.CallPrecondition));
    }

    [Test]
    public void AReadonlyCallCannotDiscardARequirementOnAnUnmodeledReceiver()
    {
        var (_, artifact) = Census(
            """
            using SharpProof.Attributes;
            public readonly struct S<T> {
                public readonly int Number;
                public int Read() { Contract.Requires(Number > 0); return Number; }
            }
            public static class C {
                public static int Caller(S<int> s) => s.Read();
            }
            """
        );

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
        Assert.That(artifact.Manifest.Claims.Select(static claim => claim.Kind), Has.None.EqualTo(WorkerClaimKind.CallPrecondition));
    }

    [Test]
    public void CallToAVirtualCalleeIsCountedAsUnchecked()
    {
        var (_, artifact) = Census(
            """
            using SharpProof.Attributes;
            public class C {
                public virtual int M(int n) { Contract.Requires(n > 0); return n; }
                public static int Caller(C c) { return c.M(0); }
            }
            """
        );

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
    }

    [TestCase(0, "Refuted")]
    [TestCase(1, "Proven")]
    public async Task AProtectedCallChecksItsArgumentBeforeForgettingTheOutput(int input, string outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);

        var response = await VerifyAsync(
            $$"""
            using SharpProof.Attributes;
            public class C {
                static void Fill(int arg, out int n) { Contract.Requires(arg > 0); n = 0; }
                public static int Caller() {
                    int n = {{input}};
                    try { Fill(n, out n); } catch { }
                    return n;
                }
            }
            """
        );

        Assert.That(SingleCallClaim(response, "C.Caller").Result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)));
        Assert.That(response.Manifest.UncheckedCallSites, Is.Zero);
    }

    [TestCase("result = F(-1); return true;", "Refuted", TestName = "ScalarOutViolatingLiteral")]
    [TestCase("result = F(value); return true;", "Refuted", TestName = "ScalarOutForwardingParameter")]
    [TestCase("result = -1; result = F(result); return true;", "Refuted", TestName = "ScalarOutWrittenNegative")]
    [TestCase("result = 1; result = F(result); return true;", "Proven", TestName = "ScalarOutWrittenPositive")]
    [TestCase("if (value <= 0) { result = 0; return false; } result = F(value); return true;", "Proven", TestName = "ScalarOutGuarded")]
    public async Task ContractFreeCallerWithScalarOutParameterChecksTheCall(string body, string outcome)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(outcome);

        var response = await VerifyAsync(Subject("public static bool Caller(int value, out int result) { " + body + " }"));
        var (claim, result) = SingleCallClaim(response, "Subject.Caller");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(outcome)), result.Reason.ToString());
            Assert.That(claim.CallPrecondition!.Callee, Does.Contain("Subject.F"));
            Assert.That(response.Manifest.UncheckedCallSites, Is.Zero);
        }
    }

    [Test]
    public async Task ContractFreeCallerWithScalarOutParameterDoesNotUnsoundlyProveStaticState()
    {
        var response = await VerifyAsync(
            Subject(
                """
                static int State;
                public static bool Caller(out int result) {
                    State = 0;
                    result = F(State);
                    return true;
                }
                """
            )
        );

        using (Assert.EnterMultipleScope())
        {
            var result = SingleCallClaim(response, "Subject.Caller").Result;
            Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(response.Manifest.UncheckedCallSites, Is.Zero);
        }
    }

    [TestCase("public static void Caller(out int a, out int b) { a = F(-1); b = 0; }", TestName = "MultipleOutParameters")]
    [TestCase("public static void Caller(out string text) { text = F(-1).ToString(); }", TestName = "NonScalarOutParameter")]
    [TestCase("public static void Caller(ref int value) { value = F(value); }", TestName = "RefParameter")]
    public void ContractFreeCallerWithByRefParametersIsChecked(string caller)
    {
        ArgumentNullException.ThrowIfNull(caller);
        var (_, artifact) = Census(Subject(caller));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
            Assert.That(artifact.Manifest.Claims.Select(static claim => claim.Kind), Has.One.EqualTo(WorkerClaimKind.CallPrecondition));
        }
    }

    [TestCase(1, true)]
    [TestCase(0, false)]
    public async Task OverloadedBuildersPreserveBodyPreconditionsAndPublicationEffects(int seed, bool proven)
    {
        var builders = TaskLikeClassFixture.Source.Replace(
            "public void SetResult(T value) { }",
            "public static T Published; public void SetResult(T value) { Published = value; } "
                + "public void Start(int id) { } public void SetResult(T value, int id) { }",
            StringComparison.Ordinal
        );
        var source = Subject($$"""
            [EnforcePure] public static async Work<int> Caller() {
                int seed = {{seed}};
                return F(seed);
            }
            """) + builders;
        using var project = await ShadowTestProject.CreateAsync(source);
        var caller = project.Snapshot.Callables.Single(callable => callable.Entry.CallableId.Contains("Subject.Caller", StringComparison.Ordinal));
        Assert.That(caller.Total, Is.Not.Null);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var result = SingleCallClaim(response, "Subject.Caller").Result;
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
        var effect = response.Manifest.Claims.Single(claim =>
            claim.Kind == WorkerClaimKind.Effect && claim.CallableId.Contains("Subject.Caller", StringComparison.Ordinal));
        Assert.That(response.ClaimResults.Single(claim => claim.ClaimId == effect.ClaimId).Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [TestCase("", true)]
    [TestCase("seed = 0;", false)]
    public async Task DiscardedDynamicCommandsPreserveAnIndependentArgument(string mutation, bool proven)
    {
        ArgumentNullException.ThrowIfNull(mutation);
        using var project = await ShadowTestProject.CreateAsync(Subject($$"""
            public static class Commands { public static System.Threading.Tasks.Task Execute(string item) => System.Threading.Tasks.Task.CompletedTask; }
            [EnforcePure] public static async System.Threading.Tasks.Task<int> Caller(object input) {
                int seed = 1;
                await Commands.Execute((dynamic)input);
                {{mutation}}
                return F(seed);
            }
            """));
        var caller = project.Snapshot.Callables.Single(callable => callable.Entry.CallableId.Contains("Subject.Caller", StringComparison.Ordinal));
        Assert.That(caller.Total, Is.Not.Null);
        var program = caller.Total!.Program;
        var fullEffects = program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>()
            .Where(call => IrOpaqueCallSite.Effects(program.Factory, call.Operation) == IrOpaqueCallEffects.All)
            .Select(call => program.Factory.GetString(program.Factory.GetMemberInfo(call.Member).Name));
        Assert.That(fullEffects, Does.Contain("opaque-call:dynamic-dispatch").And.Contain("opaque-call:await"));

        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var result = SingleCallClaim(response, "Subject.Caller").Result;
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), result.Reason.ToString());
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedBody));
    }

    [Test]
    public void TheValueTaskRetryDoesNotDropAPrecondition()
    {
        var (_, artifact) = Census(
            """
            using SharpProof.Attributes;
            public class C {
                static async System.Threading.Tasks.ValueTask<T> Make<T>(T value, int n) {
                    Contract.Requires(n > 0);
                    await System.Threading.Tasks.Task.Yield();
                    return value;
                }
                public static System.Threading.Tasks.ValueTask<int> Caller() => Make(1, 0);
            }
            """
        );

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
        Assert.That(artifact.Manifest.Claims.Select(static claim => claim.Kind), Has.None.EqualTo(WorkerClaimKind.CallPrecondition));
    }

    [Test]
    public async Task ALocalFunctionThatWritesACaptureChecksItsPrecondition()
    {
        var response = await VerifyAsync(
            """
            using SharpProof.Attributes;
            public class C {
                public static void Caller(int x) {
                    void Local(int n) { Contract.Requires(n > 0); x = n; }
                    Local(0);
                }
            }
            """
        );

        Assert.That(SingleCallClaim(response, "C.Caller").Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
    }

    [Test]
    public async Task ALocalFunctionWithANestedCaptureChecksItsPrecondition()
    {
        var response = await VerifyAsync(
            """
            using SharpProof.Attributes;
            public class C {
                public static void Caller(int x) {
                    void Local(int n) { Contract.Requires(n > 0); void Assign() { x = n; } Assign(); }
                    Local(0);
                }
            }
            """
        );

        // The nested Assign denotes the same captured x cell, so Local is
        // expanded and its entry precondition is checked (not unchecked):
        // Local(0) violates Requires(n > 0) at entry, before Assign runs.
        Assert.That(SingleCallClaim(response, "C.Caller").Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
    }

    [TestCase("a[0]")]
    [TestCase("n.Next")]
    public void AHeapAddressDoesNotSupplyAStalePreconditionInput(string place)
    {
        ArgumentNullException.ThrowIfNull(place);

        var (_, artifact) = Census(
            $$"""
            using SharpProof.Attributes;
            public class C {
                public class Node { public Node Next; }
                static void Write(ref Node x, Node later) { Contract.Requires(x != null); x = later; }
                public static void Caller(Node[] a, Node n) { Write(ref {{place}}, {{place}} = null); }
            }
            """
        );

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
        Assert.That(artifact.Manifest.Claims.Select(static claim => claim.Kind), Has.None.EqualTo(WorkerClaimKind.CallPrecondition));
    }

    [Test]
    public void AForwardedGenericOutputWithAContractStaysUnchecked()
    {
        var (_, artifact) = Census(
            """
            using SharpProof.Attributes;
            public class C {
                public class Item<T> { }
                public class TryRead<T> {
                    public void Read(out Item<T> item, int n) { Contract.Requires(n > 0); item = null; }
                }
                public static void Caller<U>(TryRead<U> r, out Item<U> x) { r.Read(out x, 0); }
            }
            """
        );

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
        Assert.That(artifact.Manifest.Claims.Select(static claim => claim.Kind), Has.None.EqualTo(WorkerClaimKind.CallPrecondition));
    }

    [Test]
    public void AnUnrepresentableRefStructWithAContractStaysUnchecked()
    {
        var (_, artifact) = Census(
            """
            using SharpProof.Attributes;
            public class C {
                public ref struct Reader<T> { public int N; }
                static int Read<T>(ref Reader<T> r, int n) { Contract.Requires(n > 0); return r.N; }
                public static int Caller(ref Reader<int> r) => Read(ref r, 0);
            }
            """
        );

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
        Assert.That(artifact.Manifest.Claims.Select(static claim => claim.Kind), Has.None.EqualTo(WorkerClaimKind.CallPrecondition));
    }

    [Test]
    public void AsyncIteratorPreconditionsAreNotCheckedAtCreation()
    {
        var (_, artifact) = Census(
            """
            using SharpProof.Attributes;
            public class C {
                static async System.Collections.Generic.IAsyncEnumerable<int> Values(int n) {
                    Contract.Requires(n > 0);
                    await System.Threading.Tasks.Task.Yield();
                    yield return n;
                }
                public static System.Collections.Generic.IAsyncEnumerable<int> Caller() => Values(0);
            }
            """
        );

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
        Assert.That(artifact.Manifest.Claims.Select(static claim => claim.Kind), Has.None.EqualTo(WorkerClaimKind.CallPrecondition));
    }

    [Test]
    public async Task AnUnknownReadOnlyCallStillChecksItsPrecondition()
    {
        var response = await VerifyAsync(
            """
            using SharpProof.Attributes;
            public class C {
                public struct S { public int X; }
                static int Read(in S s, int n) { Contract.Requires(n > 0); return s.X; }
                public static int Caller(S s) => Read(in s, 0);
            }
            """
        );

        Assert.That(SingleCallClaim(response, "C.Caller").Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
        Assert.That(response.Manifest.UncheckedCallSites, Is.Zero);
    }

    [Test]
    public void VirtualReadOnlyCallsStayUnchecked()
    {
        var (_, artifact) = Census(
            """
            using SharpProof.Attributes;
            public class C {
                public virtual int Read(in int n) { Contract.Requires(n > 0); return n; }
                public static int Caller(C c) => c.Read(0);
            }
            """
        );

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
        Assert.That(artifact.Manifest.Claims.Select(static claim => claim.Kind), Has.None.EqualTo(WorkerClaimKind.CallPrecondition));
    }

    [Test]
    public async Task AForwardingRefLikeCallerIsDiscoveredWithoutItsOwnContract()
    {
        var response = await VerifyAsync(
            """
            using SharpProof.Attributes;
            public class C {
                public ref struct State { public int N; }
                static void CheckState(ref State state, int n) { Contract.Requires(n > 0); state.N = n; }
                public static void Caller(ref State state) { CheckState(ref state, 0); }
            }
            """
        );

        Assert.That(SingleCallClaim(response, "C.Caller").Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
        Assert.That(response.Manifest.UncheckedCallSites, Is.Zero);
    }

    [Test]
    public void AnUnrepresentableArgumentNeverSilentlyDropsARequires()
    {
        var (_, artifact) = Census(
            """
            using SharpProof.Attributes;
            public class C {
                static int Read<T>(T[] data, int n) { Contract.Requires(n > 0); return n; }
                public static int Caller(string[] data) => Read(data, 0);
            }
            """
        );

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
        Assert.That(artifact.Manifest.Claims.Select(static claim => claim.Kind), Has.None.EqualTo(WorkerClaimKind.CallPrecondition));
    }

    [TestCase(0, "Refuted")]
    [TestCase(1, "Proven")]
    public async Task AConstructedValueArgumentPreservesItsCallPrecondition(int n, string expected)
    {
        ArgumentNullException.ThrowIfNull(expected);

        var call = $"Read(data, {n})";
        var source = $$"""
            using SharpProof.Attributes;
            public class C {
                static int Read<T>(System.ArraySegment<T> data, int n) { Contract.Requires(n > 0); return n; }
                public static int Caller(System.ArraySegment<int> data) => {{call}};
            }
            """;
        var response = await VerifyAsync(source);
        var (claim, result) = SingleCallClaim(response, "C.Caller");
        var condition = claim.CallPrecondition!;
        var clause = condition.ClauseLocation!;

        Assert.That(response.Manifest.UncheckedCallSites, Is.Zero);
        Assert.That(source.Substring(claim.Location.Start, claim.Location.Length), Is.EqualTo(call));
        Assert.That(condition.Callee, Does.Contain("C.Read"));
        Assert.That(condition.ClauseOrdinal, Is.Zero);
        Assert.That(source.Substring(clause.Start, clause.Length), Does.Contain("n > 0"));
        Assert.That(result.Outcome, Is.EqualTo(Enum.Parse<WorkerClaimOutcome>(expected)), result.Reason.ToString());
    }

    [Test]
    public void ScopedRefLikeCallerStillCountsAsUnchecked()
    {
        var (_, artifact) = Census(
            """
            using SharpProof.Attributes;
            public class C {
                public ref struct State { public int N; }
                static void CheckState(ref State state, int n) { Contract.Requires(n > 0); state.N = n; }
                public static void Caller(scoped ref State state) { CheckState(ref state, 0); }
            }
            """
        );

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
        Assert.That(artifact.Manifest.Claims.Select(static claim => claim.Kind), Has.None.EqualTo(WorkerClaimKind.CallPrecondition));
    }

    [Test]
    public void ADispatchedCallWithWritableArgumentsStillCountsAsUnchecked()
    {
        var (_, artifact) = Census(
            """
            using SharpProof.Attributes;
            public class C {
                public virtual int M(int n, ref int x) { Contract.Requires(n > 0); return ++x; }
                public static int Caller(C c, int x) { return c.M(0, ref x); }
            }
            """
        );

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
        Assert.That(artifact.Manifest.Claims.Select(static claim => claim.Kind), Has.None.EqualTo(WorkerClaimKind.CallPrecondition));
    }

    [Test]
    public void SameNameWithoutAPreconditionIsNotCounted()
    {
        var (_, artifact) = Census(
            """
            using SharpProof.Attributes;
            public static class Own { public static int Add(int n) { Contract.Requires(n > 0); return n; } }
            public static class Consumer {
                public static void Fill(System.Collections.Generic.List<int> list) { list.Add(1); }
            }
            """
        );

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
    }

    private static PortableExecutableReference Library(TempDirectory directory, string source)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(source);
        var path = Path.Combine(directory.FullName, "CallLibrary.dll");
        Assert.That(ConsumerCompilation("CallLibrary", "Library.cs", source).Emit(path).Success, Is.True);
        return MetadataReference.CreateFromFile(path);
    }

    [Test]
    public void ClosedAttributeInAnotherAssemblyIsChecked()
    {
        using var directory = new TempDirectory("sharpproof-call-library-");
        var library = Library(
            directory,
            """
            using SharpProof.Attributes;
            public static class Remote { public static int M([Positive] int n) => n; }
            """
        );
        var (_, artifact) = Census("public static class Consumer { public static int Caller() => Remote.M(0); }", library);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
            Assert.That(artifact.Manifest.Claims.Single().CallPrecondition!.MetadataClause!.Attribute, Is.EqualTo("Positive"));
        }
    }

    [Test]
    public void ContractRequiresInAnotherAssemblyIsInvisible()
    {
        using var directory = new TempDirectory("sharpproof-call-library-");
        var library = Library(
            directory,
            """
            using SharpProof.Attributes;
            public static class Remote { public static int M(int n) { Contract.Requires(n > 0); return n; } }
            """
        );
        var (_, artifact) = Census("public static class Consumer { public static int Caller() => Remote.M(0); }", library);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
            Assert.That(artifact.Manifest.Claims, Is.Empty);
        }
    }

    [Test]
    public void CompanionForAnotherAssemblyIsChecked()
    {
        using var directory = new TempDirectory("sharpproof-call-library-");
        var library = Library(directory, "public static class Remote { public static int M(int n) => n; }");
        var (_, artifact) = Census(
            """
            using SharpProof.Attributes;
            [ContractFor(typeof(Remote))]
            public static class RemoteContracts {
                public static int M(int n) { Contract.Requires(n > 0); return 0; }
            }
            public static class Consumer { public static int Caller() => Remote.M(0); }
            """,
            library
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
            Assert.That(
                artifact
                    .Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.CallPrecondition)
                    .CallPrecondition!.CallerDeclared,
                Is.True
            );
        }
    }

    [Test]
    public async Task DeclaredClaimsRunBeforeCallersSelectedOnlyForTheirCalls()
    {
        using var project = await ShadowTestProject.CreateAsync(
            """
            using SharpProof.Attributes;
            public static class A { public static int Caller() { return Z.F(1); } }
            public static class B { public static int Declared(int x) { Contract.Ensures(Contract.Result<int>() == x); return x; } }
            public static class Z { public static int F(int x) { Contract.Requires(x > 0); return x; } }
            """
        );
        ImmutableArray<CompilerCallablePreparation> targets =
        [
            .. project.Snapshot.Callables.OrderBy(static target => target.Entry.CallableId, StringComparer.Ordinal),
        ];

        Assert.That(targets[0].Entry.CallableId, Does.Contain("A.Caller"));
        Assert.That(targets[SharpProofWorker.VerificationOrder(targets)[^1]].Entry.CallableId, Does.Contain("A.Caller"));
    }

    [Test]
    public void EffectsOnlyFeaturesPublishNoCallClaim()
    {
        var compilation = TestCompilation.CreateExact(
            "EffectsOnly",
            [("Subject.cs", Subject("[DoesNotThrow] public static int Caller() { return F(-1); }"))]
        );
        CompilationAssert.NoErrors(compilation);
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net9.0",
            WorkerFeatureSet.Effects,
            new ClaimManifestBuilder(compilation, WorkerFeatureSet.Effects).Build(),
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(artifact.Manifest.Claims.Select(static claim => claim.Kind), Has.None.EqualTo(WorkerClaimKind.CallPrecondition));
    }

    [Test]
    public async Task CachedResponseKeepsTheCallClaims()
    {
        using var project = await ShadowTestProject.CreateAsync(
            Subject("public static int Caller() { return F(-1); }"),
            cacheEnabled: true
        );
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var first = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var second = await worker.VerifyAsync(project.Request, project.Bind(), TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Summary.CacheHit, Is.True);
            Assert.That(SingleCallClaim(second, "Subject.Caller").Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
            Assert.That(second.Manifest.Hash, Is.EqualTo(first.Manifest.Hash));
        }
    }

    private static CompilerManifestArtifact CallArtifact()
    {
        return CompilerTotalCallableArtifactTests.CreateArtifact(Subject("public static int Caller() { return F(-1); }"));
    }

    private static CompilerManifestArtifact WithCallRow(
        CompilerManifestArtifact artifact,
        Func<CompilerTotalCallPreconditionArtifact, CompilerTotalCallPreconditionArtifact> change
    )
    {
        ArgumentNullException.ThrowIfNull(artifact);
        ArgumentNullException.ThrowIfNull(change);
        var caller = artifact.Callables.Single(static callable => callable.Total is { CallPreconditions.Length: 1 });
        var total = caller.Total! with { CallPreconditions = [change(caller.Total.CallPreconditions[0])] };
        return artifact with { Callables = artifact.Callables.Replace(caller, caller with { Total = total }) };
    }

    [Test]
    public void ArtifactBindsEachClaimToItsRow()
    {
        var artifact = CallArtifact();
        var row = artifact.Callables.Single(static callable => callable.Total is { CallPreconditions.Length: 1 }).Total!.CallPreconditions[
            0
        ];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(row.ClaimId, Is.Not.Null);
            Assert.That(
                artifact.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.CallPrecondition).ClaimId,
                Is.EqualTo(row.ClaimId)
            );
        }
    }

    [TestCase("missing")]
    [TestCase("foreign")]
    [TestCase("callee")]
    [TestCase("clause")]
    public void ArtifactRejectsAClaimRowThatDoesNotMatchTheManifest(string mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);

        var artifact = WithCallRow(CallArtifact(), row =>
            mutation switch
            {
                "missing" => row with { ClaimId = null },
                "foreign" => row with { ClaimId = "spc1:foreign" },
                "callee" => row with { CalleeIdentity = "unrelated::M:Other.Helper" },
                _ => row with { ClauseOrdinal = row.ClauseOrdinal + 1 },
            }
        );
        var json = CompilerManifestArtifactJson.SerializeProducerValidated(artifact, TestContext.CurrentContext.CancellationToken);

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

    private static WorkerClaimManifest Resealed(
        WorkerClaimManifest manifest,
        Func<WorkerClaimManifestEntry, WorkerClaimManifestEntry> change
    )
    {
        ArgumentNullException.ThrowIfNull(change);
        ArgumentNullException.ThrowIfNull(manifest);
        var claim = manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.CallPrecondition);
        var changed = manifest with { Claims = manifest.Claims.Replace(claim, change(claim)) };
        changed.Hash = string.Empty;
        return changed;
    }

    [TestCase("missing-target", "manifest.claim_call_precondition")]
    [TestCase("blank-callee", "manifest.claim_call_precondition")]
    [TestCase("negative-clause", "manifest.claim_call_precondition")]
    [TestCase("wrong-evidence", "manifest.claim_shape")]
    public void ManifestRejectsMalformedCallClaims(string mutation, string expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(mutation);

        var manifest = Resealed(CallArtifact().Manifest, claim =>
            mutation switch
            {
                "missing-target" => claim with { CallPrecondition = null },
                "blank-callee" => claim with { CallPrecondition = claim.CallPrecondition! with { Callee = " " } },
                "negative-clause" => claim with { CallPrecondition = claim.CallPrecondition! with { ClauseOrdinal = -1 } },
                _ => claim with { Evidence = WorkerClaimEvidence.Attribute },
            }
        );

        Assert.That(WorkerProtocolJson.ValidateManifest(manifest).Errors.Select(static error => error.Code), Has.Member(expected));
    }

    [Test]
    public void ManifestRejectsATargetOnAnotherClaimKind()
    {
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(
            Subject("public static int Caller() { Contract.Ensures(Contract.Result<int>() == -1); return F(-1); }")
        );
        var ensures = artifact.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);
        var call = artifact.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.CallPrecondition);
        var changed = artifact.Manifest with
        {
            Claims = artifact.Manifest.Claims.Replace(ensures, ensures with { CallPrecondition = call.CallPrecondition }),
        };

        Assert.That(
            WorkerProtocolJson.ValidateManifest(changed).Errors.Select(static error => error.Code),
            Has.Member("manifest.claim_call_precondition")
        );
    }

    [Test]
    public void ManifestRejectsACallClaimOrderedBeforeAPostcondition()
    {
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(
            Subject("public static int Caller() { Contract.Ensures(Contract.Result<int>() == -1); return F(-1); }")
        );
        var ensures = artifact.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);
        var call = artifact.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.CallPrecondition);
        var changed = artifact.Manifest with
        {
            Claims = artifact
                .Manifest.Claims.Replace(ensures, ensures with { Ordinal = call.Ordinal })
                .Replace(call, call with { Ordinal = ensures.Ordinal }),
        };

        Assert.That(
            WorkerProtocolJson.ValidateManifest(changed).Errors.Select(static error => error.Code),
            Has.Member("manifest.claim_order")
        );
    }

    [Test]
    public async Task VacuousResultIsAcceptedOnlyForAProvenCallClaim()
    {
        var response = await VerifyAsync(Subject("public static int Caller() { return F(-1); }"));
        var (_, result) = SingleCallClaim(response, "Subject.Caller");
        var changed = response with
        {
            ClaimResults = response.ClaimResults.Replace(
                result,
                result with
                {
                    Vacuity = WorkerVacuityKind.NoModeledNormalReturn,
                    ProofCore = ["core"],
                }
            ),
        };

        Assert.That(
            WorkerProtocolJson.Validate(changed, response.InputHash, response.Manifest).Errors.Select(static error => error.Code),
            Has.Member("response.vacuity")
        );
    }

    [TestCase("public static int Caller(ref int value) => F(value);", "Refuted", TestName = "RefParameterUnchecked")]
    [TestCase("public static int Caller(ref int value) => value > 0 ? F(value) : 0;", "Proven", TestName = "RefParameterGuarded")]
    [TestCase("public static int Caller(in int value) => F(value);", "Refuted", TestName = "InParameterUnchecked")]
    [TestCase("public static int Caller(in int value) => value > 0 ? F(value) : 0;", "Proven", TestName = "InParameterGuarded")]
    [TestCase(
        "public static void Caller(int value, out int first, out int second) { first = F(value); second = value; }",
        "Refuted",
        TestName = "MultipleOutParametersUnchecked"
    )]
    [TestCase(
        "public static void Caller(int value, out int first, out int second) { first = value > 0 ? F(value) : 0; second = value; }",
        "Proven",
        TestName = "MultipleOutParametersGuarded"
    )]
    public async Task ByRefCallersAreDiscoveredAndChecked(string caller, string expected)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(expected);

        var response = await VerifyAsync(Subject(caller));
        var (_, result) = SingleCallClaim(response, "Subject.Caller");

        Assert.That(result.Outcome.ToString(), Is.EqualTo(expected));
    }

    [TestCase(
        "public static int operator +(Subject left, int right) => F(right);",
        "op_Addition",
        "Refuted",
        TestName = "UserDefinedOperatorUnchecked"
    )]
    [TestCase(
        "public static int operator +(Subject left, int right) => right > 0 ? F(right) : 0;",
        "op_Addition",
        "Proven",
        TestName = "UserDefinedOperatorGuarded"
    )]
    [TestCase(
        "public static implicit operator int(Subject value) => F(0);",
        "op_Implicit",
        "Refuted",
        TestName = "ConversionOperatorUnchecked"
    )]
    [TestCase(
        "public static implicit operator int(Subject value) => F(1);",
        "op_Implicit",
        "Proven",
        TestName = "ConversionOperatorGuarded"
    )]
    public async Task OperatorAndConversionCallersAreDiscoveredAndChecked(string caller, string methodName, string expected)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(methodName);
        ArgumentNullException.ThrowIfNull(expected);

        var source = $$"""
            using SharpProof.Attributes;
            public sealed class Subject {
                public static int F(int n) { Contract.Requires(n > 0); return n; }
                {{caller}}
            }
            """;

        var response = await VerifyAsync(source);
        var (_, result) = SingleCallClaim(response, "Subject." + methodName);

        Assert.That(result.Outcome.ToString(), Is.EqualTo(expected));
    }

    [TestCase("NeedPositive(-1)", "Refuted", TestName = "ViolatingCallRefuted")]
    [TestCase("NeedPositive(1)", "Proven", TestName = "SatisfiedCallProven")]
    public async Task DeepSyntaxChainDoesNotDropUnrelatedPreconditionCalls(string call, string expected)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(expected);

        var deep = string.Join(" + ", Enumerable.Repeat("a", 135));
        var source = $$"""
            using SharpProof.Attributes;
            public static class Repro {
                public static int NeedPositive(int x) { Contract.Requires(x > 0); return x; }
                public static int Deep(int a) => {{deep}};
                public static int Caller() => {{call}};
            }
            """;

        var (discovery, _) = Census(source);
        var response = await VerifyAsync(source);
        var (claim, result) = SingleCallClaim(response, "Repro.Caller");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(discovery.PreconditionCallSites, Has.Length.EqualTo(1));
            Assert.That(discovery.ContractCallers.Any(static caller => caller.Method.Name == "Caller"), Is.True);
            Assert.That(source.Substring(claim.Location.Start, claim.Location.Length), Is.EqualTo(call));
            Assert.That(result.Outcome.ToString(), Is.EqualTo(expected));
        }
    }
}
