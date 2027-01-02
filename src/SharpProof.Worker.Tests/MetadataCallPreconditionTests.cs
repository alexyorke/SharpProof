using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class MetadataCallPreconditionTests
{
    private const string LibrarySource = """
        using SharpProof.Attributes;
        public static class Remote
        {
            public static int Count([Positive] int n) => n;
            public static int Record([Positive] int count, params int[] samples) => count;
            public static int Length([NonNull] string text) => text.Length;
            public static int Pick([InRange(0, 9)] int index, [Positive] int weight) => index * weight;
            public static int Plain(int n) => n;
            public static int Describe([NonNull] object value) => 0;
        }
        public sealed class Box
        {
            public Box([Positive] int size) { Size = size; }
            public int Size { get; }
            public int Scale([InRange(1, 4)] int factor) => Size * factor;
            public static int operator +(Box box, [Positive] int n) => n;
            public static int operator -([NonNull] Box left, Box right) => 0;
        }
        public class Shape
        {
            public virtual int Area([Positive] int side) => side * side;
        }
        """;

    private static CSharpCompilation Compile(string name, string path, string source, params MetadataReference[] references)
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

    private static PortableExecutableReference Library(
        TempDirectory directory,
        string source = LibrarySource,
        bool referenceAssembly = false
    )
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(source);
        var path = Path.Combine(directory.FullName, referenceAssembly ? "RemoteLibrary.ref.dll" : "RemoteLibrary.dll");
        var options = referenceAssembly ? new EmitOptions(metadataOnly: true) : new EmitOptions();
        using (var stream = File.Create(path))
        {
            var library = referenceAssembly
                ? source.Replace(
                    "using SharpProof.Attributes;",
                    "using SharpProof.Attributes;\n[assembly: System.Runtime.CompilerServices.ReferenceAssembly]",
                    StringComparison.Ordinal
                )
                : source;
            Assert.That(Compile("RemoteLibrary", "Library.cs", library).Emit(stream, options: options).Success, Is.True);
        }
        return MetadataReference.CreateFromFile(path);
    }

    private static CompilerManifestArtifact Artifact(string source, MetadataReference library)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(library);
        var compilation = Compile("Consumer", "Consumer.cs", source, library);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        return CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net9.0",
            WorkerFeatureSet.All,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
    }

    private static async Task<WorkerVerifyResponse> VerifyAsync(CompilerManifestArtifact artifact)
    {
        ArgumentNullException.ThrowIfNull(artifact);
        using var project = await ShadowTestProject.CreateAsync(artifact);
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
                .Select(claim => (claim, response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId))),
        ];
    }

    private static string Consumer(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        return "using SharpProof.Attributes;\npublic static class Consumer {\n    " + members + "\n}\n";
    }

    [TestCase("public static int Caller() { return Remote.Count(0); }", "Remote.Count(0)", "Positive", 0)]
    [TestCase("public static int Caller() { int n = 0; return Remote.Record(n++, ++n); }", "Remote.Record(n++, ++n)", "Positive", 0)]
    [TestCase("public static int Caller() { return Remote.Length(null); }", "Remote.Length(null)", "NonNull", 0)]
    [TestCase("public static int Caller() { return Remote.Pick(10, 1); }", "Remote.Pick(10, 1)", "InRange(0, 9)", 0)]
    [TestCase("public static int Caller() { return new Box(-1).Size; }", "new Box(-1)", "Positive", 0)]
    [TestCase("public static int Caller(Box box) { return box.Scale(5); }", "box.Scale(5)", "InRange(1, 4)", 0)]
    [TestCase("public static int Caller(Box box) { return box + 0; }", "box + 0", "Positive", 1)]
    [TestCase("public static int Caller() { return Remote.Describe(null); }", "Remote.Describe(null)", "NonNull", 0)]
    public async Task ViolatedAttributeIsRefutedAtTheCall(string caller, string call, string attribute, int parameter)
    {
        ArgumentNullException.ThrowIfNull(caller);
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(attribute);

        using var directory = new TempDirectory("sharpproof-metadata-call-");
        var source = Consumer(caller);
        var artifact = Artifact(source, Library(directory));
        var response = await VerifyAsync(artifact);
        var refuted = CallClaims(response, "Consumer.Caller")
            .Where(static row => row.Result.Outcome == WorkerClaimOutcome.Refuted)
            .ToImmutableArray();

        Assert.That(refuted, Has.Length.EqualTo(1), () =>
            string.Join("; ", CallClaims(response, "Consumer.Caller").Select(static row => row.Result.Outcome + "/" + row.Result.Reason))
        );
        var (claim, _) = refuted[0];

        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.Substring(claim.Location.Start, claim.Location.Length), Is.EqualTo(call));
            Assert.That(claim.CallPrecondition!.ClauseLocation, Is.Null);
            Assert.That(claim.CallPrecondition.CallerDeclared, Is.False);
            Assert.That(claim.CallPrecondition.MetadataClause!.Attribute, Is.EqualTo(attribute));
            Assert.That(claim.CallPrecondition.MetadataClause.Parameter, Is.EqualTo(parameter));
            Assert.That(claim.CallPrecondition.MetadataClause.Assembly, Does.StartWith("RemoteLibrary, "));
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
        }
    }

    [TestCase("public static int Caller() { return Remote.Count(3); }")]
    [TestCase("public static int Caller() { return Remote.Record(2, 10, 20); }")]
    [TestCase("public static int Caller() { int n = 0; return Remote.Record(samples: new[] { n++ }, count: n); }")]
    [TestCase("public static int Caller(int n) { Contract.Requires(n > 0); return Remote.Count(n); }")]
    [TestCase("public static int Caller(string s) { return s == null ? 0 : Remote.Length(s); }")]
    [TestCase("public static int Caller(int i) { return i >= 0 && i <= 9 ? Remote.Pick(i, 2) : 0; }")]
    [TestCase("public static int Caller() { return new Box(2).Scale(4); }")]
    [TestCase("public static int Caller(Box box) { Contract.Requires(box != null); return box - (box = null); }")]
    [TestCase(
        "public static int Caller() { return Remote.Describe(\"text\") + Remote.Describe(new Box(1)) + Remote.Describe(new int[0]); }"
    )]
    public async Task SatisfiedAttributeIsProven(string caller)
    {
        ArgumentNullException.ThrowIfNull(caller);

        using var directory = new TempDirectory("sharpproof-metadata-call-");
        var artifact = Artifact(Consumer(caller), Library(directory));
        var claims = CallClaims(await VerifyAsync(artifact), "Consumer.Caller");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(claims, Is.Not.Empty);
            Assert.That(claims.Select(static row => row.Result.Outcome), Is.All.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
        }
    }

    [TestCase("Remote.Record(2, 1, -1)", true)]
    [TestCase("Remote.Record(2, -1, 1)", false)]
    [TestCase("Remote.Record(2)", false)]
    public async Task CompanionSeesTheExpandedArray(string call, bool valid)
    {
        using var directory = new TempDirectory("sharpproof-metadata-call-");
        var artifact = Artifact($$"""
            using SharpProof.Attributes;
            [ContractFor(typeof(Remote))]
            public static class RemoteContracts
            {
                public static int Record(int count, params int[] samples)
                {
                    Contract.Requires(samples.Length > 0 && samples[0] > 0);
                    return 0;
                }
            }
            public static class Consumer { public static int Caller() => {{call}}; }
            """, Library(directory));
        var claims = CallClaims(await VerifyAsync(artifact), "Consumer.Caller");

        var expected = valid ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Refuted;
        Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
        Assert.That(claims.Select(static row => (row.Claim.CallPrecondition!.CallerDeclared, row.Result.Outcome)),
            Is.EquivalentTo(new[] { (true, expected), (false, WorkerClaimOutcome.Proven) }));
    }

    [Test]
    public async Task EachAttributeIsItsOwnClaim()
    {
        using var directory = new TempDirectory("sharpproof-metadata-call-");
        var claims = CallClaims(
            await VerifyAsync(Artifact(Consumer("public static int Caller() { return Remote.Pick(3, 0); }"), Library(directory))),
            "Consumer.Caller"
        );

        Assert.That(
            claims.Select(static row => (row.Claim.CallPrecondition!.MetadataClause!.Attribute, row.Result.Outcome)),
            Is.EquivalentTo(new[] { ("InRange(0, 9)", WorkerClaimOutcome.Proven), ("Positive", WorkerClaimOutcome.Refuted) })
        );
    }

    [Test]
    public async Task ReferenceAssemblyAttributesAreChecked()
    {
        using var directory = new TempDirectory("sharpproof-metadata-call-");
        var artifact = Artifact(
            Consumer("public static int Caller() { return Remote.Count(0); }"),
            Library(directory, referenceAssembly: true)
        );
        var claims = CallClaims(await VerifyAsync(artifact), "Consumer.Caller");

        Assert.That(claims.Select(static row => row.Result.Outcome), Is.EqualTo(new[] { WorkerClaimOutcome.Refuted }));
    }

    [Test]
    public void LiftedOperatorRemainsUnchecked()
    {
        using var directory = new TempDirectory("sharpproof-metadata-operator-");
        var library = Library(
            directory,
            """
            using SharpProof.Attributes;
            public struct Offset {
                public static int operator +(Offset value, [Positive] int n) => n;
            }
            """
        );
        var artifact = Artifact(Consumer("public static int? Caller(Offset? value) => value + 0;"), library);

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
        Assert.That(artifact.Manifest.Claims.Select(static claim => claim.Kind), Has.None.EqualTo(WorkerClaimKind.CallPrecondition));
    }

    [Test]
    public void DispatchedCallIsCountedNotChecked()
    {
        using var directory = new TempDirectory("sharpproof-metadata-call-");
        var artifact = Artifact(Consumer("public static int Caller(Shape shape) { return shape.Area(0); }"), Library(directory));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
            Assert.That(artifact.Manifest.Claims.Select(static claim => claim.Kind), Has.None.EqualTo(WorkerClaimKind.CallPrecondition));
        }
    }

    [TestCase("public static System.Func<int> Caller() { return () => Remote.Count(0); }", TestName = "Lambda")]
    [TestCase(
        "public static int Caller(int[] values) { return Remote.Count(values.Length > 0 ? values[0] : 1) + Remote.Count(2); }",
        TestName = "OneOfTwo"
    )]
    public void UncheckedCallIsCounted(string caller)
    {
        ArgumentNullException.ThrowIfNull(caller);

        using var directory = new TempDirectory("sharpproof-metadata-call-");
        var artifact = Artifact(Consumer(caller), Library(directory));
        var checkedSites = artifact
            .Manifest.Claims.Where(static claim => claim.Kind == WorkerClaimKind.CallPrecondition)
            .Select(static claim => claim.Location)
            .Distinct()
            .Count();
        var sites = caller.Split("Remote.Count(").Length - 1;

        Assert.That(artifact.Manifest.UncheckedCallSites + checkedSites, Is.EqualTo(sites));
    }

    [Test]
    public async Task CalleeAttributeIsNotAssumedAfterTheCall()
    {
        using var directory = new TempDirectory("sharpproof-metadata-call-");
        var response = await VerifyAsync(
            Artifact(
                Consumer(
                    """
                    public static int Caller(int n) {
                        Contract.Ensures(Contract.Result<int>() > 0);
                        Remote.Count(n);
                        return n;
                    }
                    """
                ),
                Library(directory)
            )
        );
        var postcondition = response.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                response.ClaimResults.Single(result => result.ClaimId == postcondition.ClaimId).Outcome,
                Is.Not.EqualTo(WorkerClaimOutcome.Proven)
            );
            Assert.That(CallClaims(response, "Consumer.Caller").Single().Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
        }
    }

    [Test]
    public async Task OperatorPreconditionDoesNotConstrainTheCallerAfterTheCall()
    {
        using var directory = new TempDirectory("sharpproof-metadata-operator-");
        var source = Consumer(
            """
            public static int Caller(Box box, int n) {
                Contract.Ensures(Contract.Result<int>() > 0);
                _ = box + n;
                return n;
            }
            """
        );
        var response = await VerifyAsync(Artifact(source, Library(directory, referenceAssembly: true)));
        var postcondition = response.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);

        Assert.That(CallClaims(response, "Consumer.Caller").Single().Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
        Assert.That(
            response.ClaimResults.Single(result => result.ClaimId == postcondition.ClaimId).Outcome,
            Is.Not.EqualTo(WorkerClaimOutcome.Proven)
        );
    }

    [Test]
    public async Task InlinedHelperAnswersForItsOwnCall()
    {
        using var directory = new TempDirectory("sharpproof-metadata-call-");
        var response = await VerifyAsync(
            Artifact(
                Consumer(
                    """
                    public static int Helper(int n) { return Remote.Count(n); }
                    public static int Caller() { return Helper(0); }
                    """
                ),
                Library(directory)
            )
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                CallClaims(response, "Consumer.Helper").Select(static row => row.Result.Outcome),
                Is.EqualTo(new[] { WorkerClaimOutcome.Refuted })
            );
            Assert.That(CallClaims(response, "Consumer.Caller"), Is.Empty);
        }
    }

    [Test]
    public async Task ModeledFrameworkCallsStillCheckCallerDeclaredCompanions()
    {
        using var directory = new TempDirectory("sharpproof-modeled-call-");
        const string source = """
            #nullable enable
            using SharpProof.Attributes;
            [ContractFor(typeof(System.ArgumentException))]
            public static class GuardContracts {
                public static void ThrowIfNullOrEmpty(string? argument, string? paramName = null) { Contract.Requires(false); }
            }
            [ContractFor(typeof(System.Math))]
            public static class MathContracts {
                public static int Abs(int value) { Contract.Requires(value >= 0); return 0; }
            }
            [ContractFor(typeof(System.Convert))]
            public static class ConvertContracts {
                public static long ToInt64(int value) { Contract.Requires(value >= 0); return 0; }
            }
            [ContractFor(typeof(object))]
            public static class ObjectContracts {
                public static new bool ReferenceEquals(object? objA, object? objB) { Contract.Requires(false); return false; }
            }
            public static class Consumer {
                public static bool Identity() {
                    Contract.Ensures(Contract.Result<bool>());
                    return object.ReferenceEquals(null, null);
                }
                public static long ConvertValue() {
                    Contract.Ensures(Contract.Result<long>() == -1);
                    return System.Convert.ToInt64(-1);
                }
                public static int Guard() {
                    Contract.Ensures(Contract.Result<int>() == 0);
                    System.ArgumentException.ThrowIfNullOrEmpty("x");
                    return 0;
                }
                public static int Scalar() {
                    Contract.Ensures(Contract.Result<int>() == 1);
                    return System.Math.Abs(-1);
                }
                public static int Correct() {
                    Contract.Ensures(Contract.Result<int>() == 1);
                    return System.Math.Abs(1);
                }
            }
            """;
        var artifact = Artifact(source, Library(directory));

        Assert.That(
            artifact.Manifest.Claims.Count(static claim => claim.CallPrecondition?.CallerDeclared == true),
            Is.EqualTo(5),
            string.Join(", ", artifact.Manifest.Claims.Select(static claim => claim.CallableId + "/" + claim.Kind))
        );
        Assert.That(
            WorkerProtocolJson.ValidateManifest(artifact.Manifest).Errors.Select(static error => error.Code),
            Is.Empty,
            string.Join(
                ", ",
                artifact.Manifest.Callables.Where(static entry => entry.Location.Path.Length == 0).Select(static entry => entry.CallableId)
            )
        );

        var response = await VerifyAsync(artifact);

        using (Assert.EnterMultipleScope())
        {
            foreach (var method in new[] { "Guard", "Scalar", "Correct", "ConvertValue", "Identity" })
            {
                var calls = CallClaims(response, "Consumer." + method);
                Assert.That(calls, Has.Length.EqualTo(1), method);
                if (calls.Length == 1)
                {
                    Assert.That(calls[0].Claim.CallPrecondition!.CallerDeclared, Is.True);
                    Assert.That(
                        calls[0].Result.Outcome,
                        Is.EqualTo(method == "Correct" ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Refuted)
                    );
                }
            }
        }
    }

    [Test]
    public async Task CallerDeclaredCompanionIsChecked()
    {
        using var directory = new TempDirectory("sharpproof-metadata-call-");
        var source = """
            using SharpProof.Attributes;
            [ContractFor(typeof(Remote))]
            public static class RemoteContracts {
                public static int Plain(int n) { Contract.Requires(n > 0); return 0; }
            }
            public static class Consumer {
                public static int Bad() { return Remote.Plain(0); }
                public static int Good() { return Remote.Plain(1); }
            }
            """;
        var artifact = Artifact(source, Library(directory));
        var response = await VerifyAsync(artifact);
        var (bad, badResult) = CallClaims(response, "Consumer.Bad").Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(badResult.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
            Assert.That(bad.CallPrecondition!.CallerDeclared, Is.True);
            Assert.That(bad.CallPrecondition.MetadataClause, Is.Null);
            Assert.That(
                source.Substring(bad.CallPrecondition.ClauseLocation!.Start, bad.CallPrecondition.ClauseLocation.Length),
                Does.Contain("n > 0")
            );
            Assert.That(CallClaims(response, "Consumer.Good").Single().Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
            Assert.That(
                SharpProof.Worker.Launcher.LauncherPresentation.CallPreconditionDetail(bad),
                Does.Contain("declared by the calling project")
            );
        }
    }

    [Test]
    public async Task PartialCompanionKeepsAttributeChecksOnOtherMembers()
    {
        using var directory = new TempDirectory("sharpproof-metadata-call-");
        var artifact = Artifact(
            """
            using SharpProof.Attributes;
            [ContractFor(typeof(Remote))]
            public static class RemoteContracts {
                public static int Plain(int n) { Contract.Requires(n > 0); return 0; }
            }
            public static class Consumer { public static int Caller() { return Remote.Count(0); } }
            """,
            Library(directory)
        );
        var (claim, result) = CallClaims(await VerifyAsync(artifact), "Consumer.Caller").Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
            Assert.That(claim.CallPrecondition!.MetadataClause!.Attribute, Is.EqualTo("Positive"));
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
        }
    }

    [Test]
    public void CompanionAndAttributesAreCheckedTogether()
    {
        using var directory = new TempDirectory("sharpproof-metadata-call-");
        var artifact = Artifact(
            """
            using SharpProof.Attributes;
            [ContractFor(typeof(Remote))]
            public static class RemoteContracts {
                public static int Count(int n) { Contract.Requires(n < 100); return 0; }
            }
            public static class Consumer { public static int Caller(int n) { return Remote.Count(n); } }
            """,
            Library(directory)
        );
        var targets = artifact
            .Manifest.Claims.Where(static claim => claim.Kind == WorkerClaimKind.CallPrecondition)
            .Select(static claim => claim.CallPrecondition!)
            .ToImmutableArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                targets.Select(static target => (target.ClauseOrdinal, target.CallerDeclared, target.MetadataClause?.Attribute)),
                Is.EqualTo(new (int, bool, string?)[] { (0, true, null), (1, false, "Positive") })
            );
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
        }
    }

    [TestCase("public static int Takes<T>([Positive] int n, T value) => n;", "", "Remote.Takes(0, \"x\")")]
    [TestCase("public static int Takes([Positive] string text) => 0;", "", "Remote.Takes(\"x\")")]
    [TestCase(
        "public static int Takes([Positive] int n) => n;",
        "[ContractFor(typeof(Remote))] public static class RemoteContracts { public static long Takes(int n) { Contract.Requires(n > 1); return 0; } }",
        "Remote.Takes(0)"
    )]
    public void ACalleeWithAClauseThatCannotBeBoundIsCounted(string member, string companion, string call)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(companion);
        ArgumentNullException.ThrowIfNull(call);

        using var directory = new TempDirectory("sharpproof-metadata-call-");
        var library = Library(directory, "using SharpProof.Attributes;\npublic static class Remote { " + member + " }");
        var artifact = Artifact(
            "using SharpProof.Attributes;\n"
                + companion
                + "\npublic static class Consumer { public static int Caller() { return "
                + call
                + "; } }\n",
            library
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
            Assert.That(artifact.Manifest.Claims.Select(static claim => claim.Kind), Has.None.EqualTo(WorkerClaimKind.CallPrecondition));
        }
    }

    [TestCase("assembly")]
    [TestCase("attribute")]
    [TestCase("member")]
    [TestCase("parameter")]
    public void ArtifactRejectsAForgedMetadataTarget(string field)
    {
        ArgumentNullException.ThrowIfNull(field);

        using var directory = new TempDirectory("sharpproof-metadata-call-");
        var artifact = Artifact(Consumer("public static int Caller() { return Remote.Pick(10, 1); }"), Library(directory));
        var claim = artifact.Manifest.Claims.Single(static claim =>
            claim.Kind == WorkerClaimKind.CallPrecondition
            && claim.CallPrecondition!.MetadataClause!.Attribute.StartsWith("InRange", StringComparison.Ordinal)
        );
        var metadata = claim.CallPrecondition!.MetadataClause!;
        var forged = claim with
        {
            CallPrecondition = claim.CallPrecondition with
            {
                MetadataClause = field switch
                {
                    "assembly" => metadata with { Assembly = "Other, Version=1.0.0.0, Culture=neutral, PublicKeyToken=null" },
                    "attribute" => metadata with { Attribute = "Positive" },
                    "member" => metadata with { Member = metadata.Member.Replace("Pick", "Count", StringComparison.Ordinal) },
                    _ => metadata with { Parameter = 1 },
                },
            },
        };

        Assert.That(forged.CallPrecondition!.MetadataClause, Is.Not.EqualTo(metadata));

        var manifest = artifact.Manifest with { Claims = artifact.Manifest.Claims.Replace(claim, forged) };
        WorkerProtocolJson.SealManifest(manifest);
        var json = CompilerManifestArtifactJson.SerializeProducerValidated(
            artifact with
            {
                Manifest = manifest,
            },
            TestContext.CurrentContext.CancellationToken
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

    [TestCase("source-and-metadata")]
    [TestCase("neither")]
    [TestCase("caller-declared-metadata")]
    public void ManifestRejectsAMalformedMetadataTarget(string mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);

        using var directory = new TempDirectory("sharpproof-metadata-call-");
        var artifact = Artifact(Consumer("public static int Caller() { return Remote.Count(0); }"), Library(directory));
        var claim = artifact.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.CallPrecondition);
        var target = claim.CallPrecondition!;
        var changed = claim with
        {
            CallPrecondition = mutation switch
            {
                "source-and-metadata" => target with { ClauseLocation = claim.Location },
                "neither" => target with { MetadataClause = null },
                _ => target with { CallerDeclared = true },
            },
        };
        var manifest = artifact.Manifest with { Claims = artifact.Manifest.Claims.Replace(claim, changed) };
        manifest.Hash = string.Empty;

        Assert.That(
            WorkerProtocolJson.ValidateManifest(manifest).Errors.Select(static error => error.Code),
            Has.Member("manifest.claim_call_precondition")
        );
    }
}
