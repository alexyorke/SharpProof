using System.Collections.Immutable;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Emit;
using Microsoft.CodeAnalysis.Text;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class ExportedCallPreconditionTests
{
    private const string LibrarySource = """
        using SharpProof.Attributes;
        public static class Remote
        {
            public static int Take(int n)
            {
                Contract.Requires(n > 0);
                Contract.Requires(n < 100);
                return n;
            }
            public static int Name(string text)
            {
                Contract.Requires(text != null && text.Length > 0);
                return text.Length;
            }
            public static int Pick([Positive] int weight, int index)
            {
                Contract.Requires(index < 10);
                return weight * index;
            }
            public static int Plain(int n) => n;
        }
        public sealed class Counter
        {
            private int _limit = 10;
            public Counter(int start)
            {
                Contract.Requires(start >= 0);
                Value = start;
            }
            public int Value { get; }
            public int Below(int n)
            {
                Contract.Requires(n < _limit);
                return n;
            }
        }
        public class Shape
        {
            public virtual int Area(int side)
            {
                Contract.Requires(side > 0);
                return side * side;
            }
        }
        """;

    private const string RichSource = """
        using SharpProof.Attributes;
        namespace Outer.Inner
        {
            public static class Rich
            {
                public static int Wide(int n)
                {
                    Contract.Requires((long)n > 0L);
                    return n;
                }
                public static int Pick(bool flag, int n)
                {
                    Contract.Requires(flag ? n > 0 : n < 0);
                    return n;
                }
                public static int Word(string text)
                {
                    Contract.Requires(text == "ok");
                    return 0;
                }
                public static int First(int[] values)
                {
                    Contract.Requires(values != null && values.Length > 0 && values[0] > 0);
                    return 0;
                }
            }
        }
        """;

    private const string CallShapesSource = """
        using SharpProof.Attributes;
        public sealed class Bag
        {
            public int this[int index]
            {
                get
                {
                    Contract.Requires(index >= 0);
                    return index;
                }
            }
            public int Capacity
            {
                set
                {
                    Contract.Requires(value > 0);
                }
            }
            public int Add(int amount)
            {
                Contract.Requires(amount > 0);
                return amount;
            }
            public static int Make(int amount)
            {
                Contract.Requires(amount > 0);
                return amount;
            }
        }
        """;

    private const string OtherSource = """
        using SharpProof.Attributes;
        public static class Other
        {
            public static int Take(int n)
            {
                Contract.Requires(n > 5);
                return n;
            }
        }
        """;

    private sealed record Library(PortableExecutableReference Reference, string Export, string ImagePath);

    private static readonly string[] s_exportedCallables =
    [
        "M:Remote.Take(System.Int32)",
        "M:Remote.Name(System.String)",
        "M:Remote.Pick(System.Int32,System.Int32)",
        "M:Counter.#ctor(System.Int32)",
        "M:Counter.Below(System.Int32)",
        "M:Shape.Area(System.Int32)",
    ];

    private static readonly int[] s_takeClauseLines = [6, 7];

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

    private static async Task<Library> BuildAsync(
        TempDirectory directory,
        string source = LibrarySource,
        string? exportSource = null,
        Func<string, string>? stamp = null,
        string assemblyName = "RemoteLibrary"
    )
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(source);
        var compilation = Compile(assemblyName, Path.Combine(directory.FullName, "Library.cs"), source);
        var implementation = Path.Combine(directory.FullName, assemblyName + ".dll");
        var reference = Path.Combine(directory.FullName, assemblyName + ".ref.dll");
        await using (var stream = File.Create(implementation))
        {
            Assert.That(compilation.Emit(stream).Success, Is.True);
        }
        await using (var stream = File.Create(reference))
        {
            Assert.That(compilation.Emit(stream, options: new EmitOptions(metadataOnly: true)).Success, Is.True);
        }
        var exporting =
            exportSource == null ? compilation : Compile(assemblyName, Path.Combine(directory.FullName, "Library.cs"), exportSource);
        var export = CompilerContractsExportProducer.Create(exporting, "net10.0", TestContext.CurrentContext.CancellationToken);
        var stamped = new CompilerStampedContractsExport
        {
            Schema = CompilerContractsExportVersions.StampedSchema,
            Version = CompilerContractsExportVersions.Current,
            Images = [await ImageAsync("implementation", implementation), await ImageAsync("reference", reference)],
            Export = export,
        };
        var json = JsonSerializer.Serialize(stamped, WorkerProtocolJson.SharedOptions);
        return new(MetadataReference.CreateFromFile(reference), stamp?.Invoke(json) ?? json, reference);
    }

    private static async Task<CompilerContractsExportImage> ImageAsync(string role, string path)
    {
        var bytes = await File.ReadAllBytesAsync(path, TestContext.CurrentContext.CancellationToken);
        using var pe = new PEReader(new MemoryStream(bytes));
        var reader = pe.GetMetadataReader();
        return new()
        {
            Role = role,
            Mvid = reader.GetGuid(reader.GetModuleDefinition().Mvid).ToString("D"),
            Sha256 = Convert.ToHexStringLower(SHA256.HashData(bytes)),
        };
    }

    private static CompilerManifestArtifact Artifact(string source, params Library[] libraries)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(libraries);
        var compilation = Compile("Consumer", "Consumer.cs", source, [.. libraries.Select(static library => library.Reference)]);
        ImmutableArray<AdditionalText> files =
        [
            .. libraries.Select(
                static (library, index) =>
                    (AdditionalText)
                        new MemoryAdditionalText(
                            "/library"
                                + index.ToString(System.Globalization.CultureInfo.InvariantCulture)
                                + "/obj/SharpProof/contracts-export.json",
                            library.Export
                        )
            ),
        ];
        var exports = CompilerContractExports.Load(compilation, files, "/project", TestContext.CurrentContext.CancellationToken);
        var discovery = new ClaimManifestBuilder(compilation) { ContractExports = exports }.Build();
        return CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net10.0",
            WorkerFeatureSet.All,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken,
            files,
            contractExports: exports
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

    private static ImmutableArray<WorkerCallPreconditionTarget> Targets(CompilerManifestArtifact artifact)
    {
        return
        [
            .. artifact
                .Manifest.Claims.Where(static claim => claim.Kind == WorkerClaimKind.CallPrecondition)
                .Select(static claim => claim.CallPrecondition!),
        ];
    }

    [Test]
    public async Task ExportCarriesOnlyParameterClauses()
    {
        using var directory = new TempDirectory("sharpproof-exported-call-");
        var export = CompilerContractsExportJson.TryDeserializeStamped((await BuildAsync(directory)).Export)!.Export;
        var callables = export.Callables.ToDictionary(static callable => callable.DocumentationId);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(export.AssemblyName, Is.EqualTo("RemoteLibrary"));
            Assert.That(callables.Keys, Is.EquivalentTo(s_exportedCallables));
            Assert.That(callables["M:Remote.Take(System.Int32)"].Complete, Is.True);
            Assert.That(
                callables["M:Remote.Take(System.Int32)"].ClauseLocations.Select(static location => location.Line),
                Is.EqualTo(s_takeClauseLines)
            );
            Assert.That(callables["M:Remote.Pick(System.Int32,System.Int32)"].ClauseLocations, Has.Length.EqualTo(1));
            Assert.That(callables["M:Counter.Below(System.Int32)"].Complete, Is.False);
            Assert.That(callables["M:Counter.Below(System.Int32)"].Requires, Is.Null);
        }
    }

    [Test]
    public async Task ViolatingCallIsRefutedAtTheCallSite()
    {
        using var directory = new TempDirectory("sharpproof-exported-call-");
        var source = Consumer("public static int Caller() { return Remote.Take(0); }");
        var artifact = Artifact(source, await BuildAsync(directory));
        var claims = CallClaims(await VerifyAsync(artifact), "Consumer.Caller");
        var refuted = claims.Where(static row => row.Result.Outcome == WorkerClaimOutcome.Refuted).ToImmutableArray();

        Assert.That(refuted, Has.Length.EqualTo(1), () =>
            string.Join("; ", claims.Select(static row => row.Result.Outcome + "/" + row.Result.Reason))
        );

        var target = refuted[0].Claim.CallPrecondition!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(source.Substring(refuted[0].Claim.Location.Start, refuted[0].Claim.Location.Length), Is.EqualTo("Remote.Take(0)"));
            Assert.That(target.ExportedBy, Is.EqualTo("RemoteLibrary"));
            Assert.That(target.MetadataClause, Is.Null);
            Assert.That(target.CallerDeclared, Is.False);
            Assert.That(target.ClauseLocation!.Path, Does.EndWith("Library.cs"));
            Assert.That(target.ClauseLocation.Line, Is.EqualTo(6));
            Assert.That(
                claims.Select(static row => row.Result.Outcome),
                Is.EquivalentTo(new[] { WorkerClaimOutcome.Refuted, WorkerClaimOutcome.Proven })
            );
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
            Assert.That(
                SharpProof.Worker.Launcher.LauncherPresentation.CallPreconditionDetail(refuted[0].Claim),
                Does.Contain("Library.cs").And.Contain("exported by RemoteLibrary")
            );
        }
    }

    [TestCase("public static int Caller() { return Remote.Take(5); }")]
    [TestCase("public static int Caller(int n) { Contract.Requires(n > 0 && n < 50); return Remote.Take(n); }")]
    [TestCase("public static int Caller(string s) { return s != null && s.Length > 0 ? Remote.Name(s) : 0; }")]
    [TestCase("public static int Caller() { return new Counter(3).Value; }")]
    public async Task SatisfiedCallIsProven(string caller)
    {
        ArgumentNullException.ThrowIfNull(caller);

        using var directory = new TempDirectory("sharpproof-exported-call-");
        var artifact = Artifact(Consumer(caller), await BuildAsync(directory));
        var claims = CallClaims(await VerifyAsync(artifact), "Consumer.Caller");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(claims, Is.Not.Empty);
            Assert.That(claims.Select(static row => row.Result.Outcome), Is.All.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(claims.Select(static row => row.Claim.CallPrecondition!.ExportedBy), Is.All.EqualTo("RemoteLibrary"));
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
        }
    }

    [Test]
    public async Task BinaryOperatorChecksExportedRequiresAtItsUse()
    {
        using var directory = new TempDirectory("sharpproof-exported-operator-");
        var library = await BuildAsync(
            directory,
            """
            using SharpProof.Attributes;
            public sealed class Scale {
                public static int operator *(Scale scale, int n) {
                    Contract.Requires(n > 0);
                    return n;
                }
            }
            """
        );
        var source = Consumer("public static int Caller(Scale scale) => scale * 0;");
        var artifact = Artifact(source, library);
        var (claim, result) = CallClaims(await VerifyAsync(artifact), "Consumer.Caller").Single();

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
        Assert.That(claim.CallPrecondition!.ExportedBy, Is.EqualTo("RemoteLibrary"));
        Assert.That(source.Substring(claim.Location.Start, claim.Location.Length), Is.EqualTo("scale * 0"));
        Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
    }

    [Test]
    public async Task CompoundAssignmentThroughAnExportedOperatorIsCounted()
    {
        using var directory = new TempDirectory("sharpproof-exported-compound-");
        var library = await BuildAsync(
            directory,
            """
            using SharpProof.Attributes;
            public sealed class Scale {
                public static Scale operator *(Scale scale, int n) {
                    Contract.Requires(n > 0);
                    return scale;
                }
            }
            """
        );
        var artifact = Artifact(Consumer("public static void Caller(Scale scale) { scale *= 0; }"), library);

        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
    }

    [Test]
    public async Task IncompleteOperatorExportLeavesItsAttributeUnchecked()
    {
        using var directory = new TempDirectory("sharpproof-incomplete-operator-");
        var library = await BuildAsync(
            directory,
            """
            using SharpProof.Attributes;
            public sealed class Scale {
                private int limit = 10;
                public static int operator *(Scale scale, [Positive] int n) {
                    Contract.Requires(n < scale.limit);
                    return n;
                }
                public static int operator *(Scale scale, long n) => 0;
            }
            """
        );
        var source = Consumer(
            """
            public static int Caller(Scale scale) => scale * 0;
            public static int Other(Scale scale) => scale * 0L;
            """
        );
        var artifact = Artifact(source, library);

        Assert.That(Targets(artifact), Is.Empty);
        Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
    }

    [Test]
    public async Task ExportedClausesFollowClosedAttributes()
    {
        using var directory = new TempDirectory("sharpproof-exported-call-");
        var artifact = Artifact(Consumer("public static int Caller() { return Remote.Pick(0, 12); }"), await BuildAsync(directory));
        var claims = CallClaims(await VerifyAsync(artifact), "Consumer.Caller");

        Assert.That(
            claims.Select(static row =>
                (
                    row.Claim.CallPrecondition!.ClauseOrdinal,
                    row.Claim.CallPrecondition.MetadataClause?.Attribute,
                    row.Claim.CallPrecondition.ExportedBy,
                    row.Result.Outcome
                )
            ),
            Is.EqualTo(
                new (int, string?, string?, WorkerClaimOutcome)[]
                {
                    (0, "Positive", null, WorkerClaimOutcome.Refuted),
                    (1, null, "RemoteLibrary", WorkerClaimOutcome.Refuted),
                }
            )
        );
    }

    [Test]
    public async Task CalleeRequiresIsNotAssumedAfterTheCall()
    {
        using var directory = new TempDirectory("sharpproof-exported-call-");
        var response = await VerifyAsync(
            Artifact(
                Consumer(
                    """
                    public static int Caller(int n) {
                        Contract.Ensures(Contract.Result<int>() > 0);
                        Remote.Take(n);
                        return n;
                    }
                    """
                ),
                await BuildAsync(directory)
            )
        );
        var postcondition = response.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                response.ClaimResults.Single(result => result.ClaimId == postcondition.ClaimId).Outcome,
                Is.Not.EqualTo(WorkerClaimOutcome.Proven)
            );
            Assert.That(
                CallClaims(response, "Consumer.Caller").Select(static row => row.Result.Outcome),
                Is.EquivalentTo(new[] { WorkerClaimOutcome.Refuted, WorkerClaimOutcome.Refuted })
            );
        }
    }

    [Test]
    public async Task InlinedHelperAnswersForItsOwnCall()
    {
        using var directory = new TempDirectory("sharpproof-exported-call-");
        var response = await VerifyAsync(
            Artifact(
                Consumer(
                    """
                    public static int Helper(int n) { return Remote.Take(n); }
                    public static int Caller() { return Helper(0); }
                    """
                ),
                await BuildAsync(directory)
            )
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                CallClaims(response, "Consumer.Helper").Select(static row => row.Result.Outcome),
                Is.EquivalentTo(new[] { WorkerClaimOutcome.Refuted, WorkerClaimOutcome.Refuted })
            );
            Assert.That(CallClaims(response, "Consumer.Caller"), Is.Empty);
        }
    }

    [Test]
    public async Task DispatchedCallIsExcludedAndCounted()
    {
        using var directory = new TempDirectory("sharpproof-exported-call-");
        var artifact = Artifact(Consumer("public static int Caller(Shape shape) { return shape.Area(0); }"), await BuildAsync(directory));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Targets(artifact), Is.Empty);
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task ClauseReadingStateIsUncheckedAndCounted()
    {
        using var directory = new TempDirectory("sharpproof-exported-call-");
        var artifact = Artifact(
            Consumer("public static int Caller(Counter counter) { return counter.Below(100) + Remote.Take(1); }"),
            await BuildAsync(directory)
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Targets(artifact).Select(static target => target.Callee), Has.All.Contains("Take"));
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task StaleExportIsUncheckedAndCounted()
    {
        using var directory = new TempDirectory("sharpproof-exported-call-");
        using var previous = new TempDirectory("sharpproof-exported-call-");
        var stale = (await BuildAsync(previous)).Export;
        var current = await BuildAsync(
            directory,
            LibrarySource.Replace(
                "public static int Plain(int n) => n;",
                "public static int Plain(int n) => n + 1;",
                StringComparison.Ordinal
            )
        );
        var artifact = Artifact(Consumer("public static int Caller() { return Remote.Take(0); }"), current with { Export = stale });

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Targets(artifact), Is.Empty);
            Assert.That(artifact.Compilation.ContractExports.IsDefaultOrEmpty, Is.True);
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
        }
    }

    [Test]
    public async Task RejectedExportKeepsAttributeChecksOffTheCall()
    {
        using var directory = new TempDirectory("sharpproof-exported-call-");
        using var previous = new TempDirectory("sharpproof-exported-call-");
        var stale = (await BuildAsync(previous)).Export;
        var artifact = Artifact(
            Consumer("public static int Caller() { return Remote.Pick(1, 12); }"),
            (await BuildAsync(directory)) with
            {
                Export = stale,
            }
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Targets(artifact), Is.Empty);
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
        }
    }

    [TestCase("sha256", 1)]
    [TestCase("mvid", 1)]
    [TestCase("assembly", 0)]
    [TestCase("schema", 0)]
    public async Task ForgedStampIsRejected(string field, int uncheckedSites)
    {
        ArgumentNullException.ThrowIfNull(field);

        using var directory = new TempDirectory("sharpproof-exported-call-");
        var library = await BuildAsync(directory, stamp: json =>
        {
            var stamped = JsonSerializer.Deserialize<CompilerStampedContractsExport>(json, WorkerProtocolJson.SharedOptions)!;
            var images = stamped
                .Images.Select(image =>
                    field switch
                    {
                        "sha256" => image with { Sha256 = new string('0', 64) },
                        "mvid" => image with { Mvid = Guid.NewGuid().ToString("D") },
                        _ => image,
                    }
                )
                .ToImmutableArray();
            stamped = field switch
            {
                "assembly" => stamped with
                {
                    Images = images,
                    Export = stamped.Export with { AssemblyIdentity = "Other, Version=0.0.0.0, Culture=neutral, PublicKeyToken=null" },
                },
                "schema" => stamped with { Images = images, Schema = "SharpProof.ContractsExport.Other" },
                _ => stamped with { Images = images },
            };
            return JsonSerializer.Serialize(stamped, WorkerProtocolJson.SharedOptions);
        });
        var artifact = Artifact(Consumer("public static int Caller() { return Remote.Take(0); }"), library);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Targets(artifact), Is.Empty);
            Assert.That(artifact.Compilation.ContractExports.IsDefaultOrEmpty, Is.True);
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(uncheckedSites));
        }
    }

    [TestCase("export-hash")]
    [TestCase("exporter")]
    [TestCase("location")]
    [TestCase("snapshot")]
    public async Task ArtifactRejectsAForgedExportedRow(string mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);

        using var directory = new TempDirectory("sharpproof-exported-call-");
        var artifact = Artifact(Consumer("public static int Caller() { return Remote.Take(0); }"), await BuildAsync(directory));

        Assert.That(Targets(artifact), Is.Not.Empty);

        CompilerManifestArtifact forged;
        if (mutation is "export-hash" or "snapshot")
        {
            forged = artifact with
            {
                Compilation = artifact.Compilation with
                {
                    ContractExports =
                    [
                        .. artifact.Compilation.ContractExports.Select(export =>
                            mutation == "snapshot"
                                ? export with
                                {
                                    Images = [.. export.Images.Select(static image => image with { Sha256 = new string('1', 64) })],
                                }
                                : export with
                                {
                                    Sha256 = new string('2', 64),
                                }
                        ),
                    ],
                },
            };
        }
        else
        {
            var claim = artifact.Manifest.Claims.First(static claim => claim.Kind == WorkerClaimKind.CallPrecondition);
            var target = claim.CallPrecondition!;
            var changed = claim with
            {
                CallPrecondition =
                    mutation == "exporter"
                        ? target with
                        {
                            ExportedBy = "Other",
                        }
                        : target with
                        {
                            ClauseLocation = target.ClauseLocation! with { Line = target.ClauseLocation.Line + 1 },
                        },
            };
            var manifest = artifact.Manifest with { Claims = artifact.Manifest.Claims.Replace(claim, changed) };
            WorkerProtocolJson.SealManifest(manifest);
            forged = artifact with { Manifest = manifest };
        }
        var json = CompilerManifestArtifactJson.SerializeProducerValidated(forged, TestContext.CurrentContext.CancellationToken);

        Assert.Throws<JsonException>(
            new Action(() =>
                CompilerManifestArtifactJson.DeserializePrepared(
                    json,
                    out _,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            )
        );
    }

    [TestCase("Rich.Wide(0)", false)]
    [TestCase("Rich.Wide(1)", true)]
    [TestCase("Rich.Pick(true, 0)", false)]
    [TestCase("Rich.Pick(true, 1)", true)]
    [TestCase("Rich.Pick(false, -1)", true)]
    [TestCase("Rich.Word(\"no\")", false)]
    [TestCase("Rich.Word(\"ok\")", true)]
    public async Task AnExportedClauseOfEveryTermShapeIsCheckedAtTheCall(string call, bool proven)
    {
        ArgumentNullException.ThrowIfNull(call);

        var outcome = proven ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Refuted;
        using var directory = new TempDirectory("sharpproof-exported-call-");
        var artifact = Artifact(
            "using SharpProof.Attributes;\nusing Outer.Inner;\npublic static class Consumer {\n    public static int Caller() { return "
                + call
                + "; }\n}\n",
            await BuildAsync(directory, RichSource)
        );
        var claims = CallClaims(await VerifyAsync(artifact), "Consumer.Caller");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(claims.Select(static row => row.Result.Outcome), Is.All.EqualTo(outcome), () =>
                string.Join("; ", claims.Select(static row => row.Result.Outcome + "/" + row.Result.Reason))
            );
            Assert.That(claims, Is.Not.Empty);
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
        }
    }

    [TestCase(
        "public static int Caller(int[] values) { Contract.Requires(values != null && values.Length > 0 && values[0] > 0); return Rich.First(values); }",
        true
    )]
    [TestCase(
        "public static int Caller(int[] values) { Contract.Requires(values != null && values.Length > 0); return Rich.First(values); }",
        false
    )]
    public async Task AnExportedClauseOverASequenceReadsItsLengthAndElements(string caller, bool proven)
    {
        ArgumentNullException.ThrowIfNull(caller);

        var outcome = proven ? WorkerClaimOutcome.Proven : WorkerClaimOutcome.Refuted;
        using var directory = new TempDirectory("sharpproof-exported-call-");
        var artifact = Artifact(
            "using SharpProof.Attributes;\nusing Outer.Inner;\npublic static class Consumer {\n    " + caller + "\n}\n",
            await BuildAsync(directory, RichSource)
        );
        var claims = CallClaims(await VerifyAsync(artifact), "Consumer.Caller");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(claims, Is.Not.Empty);
            Assert.That(claims.Select(static row => row.Result.Outcome), Does.Contain(outcome), () =>
                string.Join("; ", claims.Select(static row => row.Result.Outcome + "/" + row.Result.Reason))
            );
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
        }
    }

    [TestCase("public static int Caller(Bag bag) { return bag?.Add(0) ?? 0; }", 1, 0)]
    [TestCase("public static int Caller(Bag bag) { return bag[-1]; }", 1, 0)]
    [TestCase("public static int Caller(Bag bag) { bag.Capacity = 0; return 0; }", 1, 0)]
    [TestCase("public static int Caller(Bag bag) { return bag[1] + bag.Add(1); }", 2, 0)]
    [TestCase("public static int Caller() { System.Func<int, int> make = Bag.Make; return make(0); }", 0, 1)]
    public async Task ACallFoundThroughItsNameHasItsPreconditionChecked(string caller, int clauses, int notChecked)
    {
        ArgumentNullException.ThrowIfNull(caller);

        using var directory = new TempDirectory("sharpproof-exported-call-");
        var artifact = Artifact(Consumer(caller), await BuildAsync(directory, CallShapesSource));
        var claims = CallClaims(await VerifyAsync(artifact), "Consumer.Caller");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(claims, Has.Length.EqualTo(clauses), () =>
                string.Join("; ", claims.Select(static row => row.Result.Outcome + "/" + row.Result.Reason))
            );
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(notChecked));
        }
    }

    [Test]
    public async Task AConstructorNamedThroughTheGlobalAliasIsCheckedAtTheCall()
    {
        using var directory = new TempDirectory("sharpproof-exported-call-");
        var artifact = Artifact(
            Consumer("public static int Caller() { return new global::Counter(-1).Value; }"),
            await BuildAsync(directory)
        );
        var claims = CallClaims(await VerifyAsync(artifact), "Consumer.Caller");

        Assert.That(claims.Select(static row => row.Result.Outcome), Is.EquivalentTo(new[] { WorkerClaimOutcome.Refuted }));
    }

    [Test]
    public async Task TwoIdenticalExportsForOneAssemblyAreAcceptedAndChecked()
    {
        using var directory = new TempDirectory("sharpproof-exported-call-");
        var library = await BuildAsync(directory);
        var artifact = Artifact(Consumer("public static int Caller() { return Remote.Take(0); }"), library, library);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Targets(artifact), Has.Length.EqualTo(2));
            Assert.That(artifact.Compilation.ContractExports.IsDefaultOrEmpty, Is.False);
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
        }
    }

    [Test]
    public async Task ExportsOfTwoAssembliesAreCheckedAtTheirOwnCalls()
    {
        using var first = new TempDirectory("sharpproof-exported-call-");
        using var second = new TempDirectory("sharpproof-exported-call-");
        var artifact = Artifact(
            Consumer("public static int Near() { return Remote.Take(0); }\n    public static int Far() { return Other.Take(3); }"),
            await BuildAsync(first),
            await BuildAsync(second, OtherSource, assemblyName: "OtherLibrary")
        );
        var response = await VerifyAsync(artifact);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(artifact.Compilation.ContractExports, Has.Length.EqualTo(2));
            Assert.That(
                CallClaims(response, "Consumer.Near").Select(static row => (row.Claim.CallPrecondition!.ExportedBy, row.Result.Outcome)),
                Is.EquivalentTo(new[] { ("RemoteLibrary", WorkerClaimOutcome.Refuted), ("RemoteLibrary", WorkerClaimOutcome.Proven) })
            );
            Assert.That(
                CallClaims(response, "Consumer.Far").Select(static row => (row.Claim.CallPrecondition!.ExportedBy, row.Result.Outcome)),
                Is.EquivalentTo(new[] { ("OtherLibrary", WorkerClaimOutcome.Refuted) })
            );
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
        }
    }

    [TestCase("parameters")]
    [TestCase("graph")]
    public async Task AnExportWhoseClauseCannotBeReadBackIsUncheckedAndCounted(string damage)
    {
        ArgumentNullException.ThrowIfNull(damage);

        using var directory = new TempDirectory("sharpproof-exported-call-");
        var library = await BuildAsync(directory, stamp: json =>
        {
            var stamped = JsonSerializer.Deserialize<CompilerStampedContractsExport>(json, WorkerProtocolJson.SharedOptions)!;
            var callables = stamped
                .Export.Callables.Select(callable =>
                    callable.DocumentationId != "M:Remote.Take(System.Int32)"
                        ? callable
                        : callable with
                        {
                            Requires =
                                damage == "parameters"
                                    ? callable.Requires! with
                                    {
                                        Parameters = [],
                                    }
                                    : callable.Requires! with
                                    {
                                        Graph = new PortableIrGraph(),
                                    },
                        }
                )
                .ToImmutableArray();
            return JsonSerializer.Serialize(
                stamped with
                {
                    Export = stamped.Export with { Callables = callables },
                },
                WorkerProtocolJson.SharedOptions
            );
        });
        var artifact = Artifact(Consumer("public static int Caller() { return Remote.Take(0); }"), library);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(Targets(artifact), Is.Empty);
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(1));
        }
    }

    private const string ShapesSource = """
        using SharpProof.Attributes;
        public static class Shapes
        {
            public static int Clock(int n) { Contract.Requires(System.Environment.TickCount > n); return n; }
            public static int Text(int n) { Contract.Requires(n.ToString().Length > 0); return n; }
            public static int Helped(int n) { Contract.Requires(n > 0); Contract.Requires(Helper(n)); return n; }
            private static bool Helper(int n) { return n > 1; }
            public static int OnlyHelped(int n) { Contract.Requires(Helper(n)); return n; }
            public static int Real(double n) { Contract.Requires(n > 0.5); return 0; }
            public static int Money(decimal n) { Contract.Requires(n > 0.5m); return 0; }
            public static int Throws(int n) { if (n < 0) { throw new System.ArgumentException("x"); } Contract.Requires(n > 0); return n; }
            public static int Kind(object o) { Contract.Requires(o is string); return 0; }
            public static int Plain(int n) { Contract.Requires(unchecked(n + 1) > 0); return 0; }
        }
        """;

    [TestCase("Clock(System.Int32)", false)]
    [TestCase("Text(System.Int32)", false)]
    [TestCase("Helped(System.Int32)", false)]
    [TestCase("OnlyHelped(System.Int32)", false)]
    [TestCase("Real(System.Double)", false)]
    [TestCase("Money(System.Decimal)", false)]
    [TestCase("Throws(System.Int32)", false)]
    [TestCase("Kind(System.Object)", false)]
    [TestCase("Plain(System.Int32)", true)]
    public async Task AClauseThatCannotBeExportedLeavesTheCallableIncomplete(string callable, bool complete)
    {
        ArgumentNullException.ThrowIfNull(callable);

        using var directory = new TempDirectory("sharpproof-exported-call-");
        var export = CompilerContractsExportJson.TryDeserializeStamped((await BuildAsync(directory, ShapesSource)).Export)!.Export;
        var exported = export.Callables.Single(row => row.DocumentationId == "M:Shapes." + callable);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exported.Complete, Is.EqualTo(complete));
            Assert.That(exported.Requires is not null, Is.EqualTo(complete));
        }
    }

    [Test]
    public async Task ManifestRejectsACallerDeclaredExportedTarget()
    {
        using var directory = new TempDirectory("sharpproof-exported-call-");
        var artifact = Artifact(Consumer("public static int Caller() { return Remote.Take(0); }"), await BuildAsync(directory));
        var claim = artifact.Manifest.Claims.First(static claim => claim.Kind == WorkerClaimKind.CallPrecondition);
        var changed = claim with { CallPrecondition = claim.CallPrecondition! with { CallerDeclared = true } };
        var manifest = artifact.Manifest with { Claims = artifact.Manifest.Claims.Replace(claim, changed) };
        manifest.Hash = string.Empty;

        Assert.That(
            WorkerProtocolJson.ValidateManifest(manifest).Errors.Select(static error => error.Code),
            Has.Member("manifest.claim_call_precondition")
        );
    }

    [Test]
    public async Task AliasedAssembliesWithSameIdentityDoNotShareExportedPreconditions()
    {
        using var firstDirectory = new TempDirectory("sharpproof-exported-alias-a-");
        using var secondDirectory = new TempDirectory("sharpproof-exported-alias-b-");
        const string firstSource = """
            using SharpProof.Attributes;
            public static class Remote
            {
                public static int Take(int n)
                {
                    Contract.Requires(n > 0);
                    return n;
                }
            }
            """;
        const string secondSource = """
            using SharpProof.Attributes;
            public static class Remote
            {
                public static int Take(int n)
                {
                    Contract.Requires(n > 100);
                    return n;
                }
            }
            """;
        var first = await BuildAsync(firstDirectory, firstSource);
        var second = await BuildAsync(secondDirectory, secondSource);
        var consumerSource = """
            extern alias A;
            extern alias B;
            public static class Consumer
            {
                public static int CallA() => A::Remote.Take(50);
                public static int CallB() => B::Remote.Take(50);
            }
            """;
        var compilation = Compile(
            "Consumer",
            "Consumer.cs",
            consumerSource,
            first.Reference.WithAliases(["A"]),
            second.Reference.WithAliases(["B"])
        );
        ImmutableArray<AdditionalText> files =
        [
            new MemoryAdditionalText("/library0/obj/SharpProof/contracts-export.json", first.Export),
        ];
        var exports = CompilerContractExports.Load(compilation, files, "/project", TestContext.CurrentContext.CancellationToken);
        var discovery = new ClaimManifestBuilder(compilation) { ContractExports = exports }.Build();
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net10.0",
            WorkerFeatureSet.All,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken,
            files,
            contractExports: exports
        );
        var response = await VerifyAsync(artifact);
        var callAClaims = CallClaims(response, "CallA");
        var callBClaims = CallClaims(response, "CallB");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                callAClaims.Any(static pair => pair.Result.Outcome == WorkerClaimOutcome.Proven),
                Is.False,
                "An export for an ambiguous assembly identity must not be accepted."
            );
            Assert.That(
                callBClaims.Any(static pair => pair.Result.Outcome == WorkerClaimOutcome.Proven),
                Is.False,
                "An export stamped for alias A must never prove a call into alias B's distinct binary."
            );
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.EqualTo(2));
        }
    }

    [Test]
    public async Task AliasedIdenticalAssembliesWithSameIdentityRetainExportedPreconditions()
    {
        using var firstDirectory = new TempDirectory("sharpproof-exported-same-a-");
        using var secondDirectory = new TempDirectory("sharpproof-exported-same-b-");
        const string source = """
            using SharpProof.Attributes;
            public static class Remote
            {
                public static int Take(int n)
                {
                    Contract.Requires(n > 0);
                    return n;
                }
            }
            """;
        var first = await BuildAsync(firstDirectory, source);
        var duplicatePath = Path.Combine(secondDirectory.FullName, "RemoteLibrary.ref.dll");
        File.Copy(first.ImagePath, duplicatePath);
        var consumerSource = """
            extern alias A;
            extern alias B;
            public static class Consumer
            {
                public static int CallA() => A::Remote.Take(50);
                public static int CallB() => B::Remote.Take(50);
            }
            """;
        var compilation = Compile(
            "Consumer",
            "Consumer.cs",
            consumerSource,
            first.Reference.WithAliases(["A"]),
            MetadataReference.CreateFromFile(duplicatePath).WithAliases(["B"])
        );
        ImmutableArray<AdditionalText> files =
        [
            new MemoryAdditionalText("/library0/obj/SharpProof/contracts-export.json", first.Export),
        ];
        var exports = CompilerContractExports.Load(compilation, files, "/project", TestContext.CurrentContext.CancellationToken);
        var discovery = new ClaimManifestBuilder(compilation) { ContractExports = exports }.Build();
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net10.0",
            WorkerFeatureSet.All,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken,
            files,
            contractExports: exports
        );
        var response = await VerifyAsync(artifact);
        var callAClaims = CallClaims(response, "CallA");
        var callBClaims = CallClaims(response, "CallB");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(callAClaims, Is.Not.Empty);
            Assert.That(callBClaims, Is.Not.Empty);
            Assert.That(callAClaims.Select(static row => row.Result.Outcome), Is.All.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(callBClaims.Select(static row => row.Result.Outcome), Is.All.EqualTo(WorkerClaimOutcome.Proven));
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.Zero);
        }
    }

    [Test]
    public async Task ExportedUnaryOperatorAndConversionPreconditionsAreExportedLoadedAndAccountedFor()
    {
        using var directory = new TempDirectory("sharpproof-exported-unspelled-");
        const string source = """
            using SharpProof.Attributes;
            public sealed class SignedBox
            {
                private readonly int _value;
                public SignedBox(int value) { _value = value; }
                public static SignedBox operator -(SignedBox box)
                {
                    Contract.Requires(box != null);
                    return new SignedBox(-box._value);
                }
                public static implicit operator int(SignedBox box)
                {
                    Contract.Requires(box != null);
                    return box._value;
                }
            }
            public sealed class UnboundUnary
            {
                private static int s_limit = 10;
                public static UnboundUnary operator +(UnboundUnary box)
                {
                    Contract.Requires(box != null && s_limit > 0);
                    return box;
                }
            }
            """;
        var library = await BuildAsync(directory, source);
        var stamped = JsonSerializer.Deserialize<CompilerStampedContractsExport>(library.Export, WorkerProtocolJson.SharedOptions)!;
        var callables = stamped.Export.Callables.ToDictionary(static callable => callable.DocumentationId, StringComparer.Ordinal);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                callables.Keys,
                Is.EquivalentTo(new[]
                {
                    "M:SignedBox.op_UnaryNegation(SignedBox)",
                    "M:SignedBox.op_Implicit(SignedBox)~System.Int32",
                    "M:UnboundUnary.op_UnaryPlus(UnboundUnary)",
                })
            );
            Assert.That(callables["M:SignedBox.op_UnaryNegation(SignedBox)"].Complete, Is.True);
            Assert.That(callables["M:SignedBox.op_Implicit(SignedBox)~System.Int32"].Complete, Is.True);
            Assert.That(callables["M:UnboundUnary.op_UnaryPlus(UnboundUnary)"].Complete, Is.False);
        }

        var consumerSource = Consumer(
            """
            public static SignedBox UnsafeNegate() => -(SignedBox)null;
            public static int UnsafeConvert() => (SignedBox)null;
            public static UnboundUnary UnsafePlus() => +(UnboundUnary)null;
            """
        );
        var compilation = Compile("Consumer", "Consumer.cs", consumerSource, library.Reference);
        ImmutableArray<AdditionalText> files =
        [
            new MemoryAdditionalText("/library0/obj/SharpProof/contracts-export.json", library.Export),
        ];
        var exports = CompilerContractExports.Load(compilation, files, "/project", TestContext.CurrentContext.CancellationToken);
        var signedBox = compilation.GetTypeByMetadataName("SignedBox")!;
        var unboundUnary = compilation.GetTypeByMetadataName("UnboundUnary")!;
        var opNeg = signedBox.GetMembers("op_UnaryNegation").OfType<IMethodSymbol>().Single();
        var opConv = signedBox.GetMembers("op_Implicit").OfType<IMethodSymbol>().Single();
        var opPlus = unboundUnary.GetMembers("op_UnaryPlus").OfType<IMethodSymbol>().Single();
        var negFrame = new SharpProof.Frontend.TotalLoweringContext(new SharpProof.Ir.IrFactory(), opNeg, static tree => tree.FilePath);
        var convFrame = new SharpProof.Frontend.TotalLoweringContext(new SharpProof.Ir.IrFactory(), opConv, static tree => tree.FilePath);
        var plusFrame = new SharpProof.Frontend.TotalLoweringContext(new SharpProof.Ir.IrFactory(), opPlus, static tree => tree.FilePath);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(exports.Covers(opNeg), Is.True);
            Assert.That(exports.Covers(opConv), Is.True);
            Assert.That(exports.Covers(opPlus), Is.True);
            Assert.That(exports.TryPrepare(negFrame, TestContext.CurrentContext.CancellationToken, out var negClauses), Is.True);
            Assert.That(negClauses, Has.Length.EqualTo(1));
            Assert.That(exports.TryPrepare(convFrame, TestContext.CurrentContext.CancellationToken, out var convClauses), Is.True);
            Assert.That(convClauses, Has.Length.EqualTo(1));
            Assert.That(exports.TryPrepare(plusFrame, TestContext.CurrentContext.CancellationToken, out var plusClauses), Is.False);
            Assert.That(plusClauses, Is.Empty);
        }

        var artifact = Artifact(consumerSource, library);
        var response = await VerifyAsync(artifact);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                response.ClaimResults.Any(static result => result.Outcome == WorkerClaimOutcome.Proven),
                Is.False,
                "Violating unary operator and conversion calls must never become Proven."
            );
            Assert.That(artifact.Manifest.UncheckedCallSites, Is.GreaterThanOrEqualTo(3));
        }
    }

    [Test]
    public async Task ProtectedMethodPreconditionIsExportedAndClaimed()
    {
        using var directory = new TempDirectory("sharpproof-exported-protected-");
        var library = await BuildAsync(
            directory,
            """
            using SharpProof.Attributes;
            public class Base { protected int M(int n) { Contract.Requires(n > 0); return n; } }
            """
        );
        var artifact = Artifact(
            """
            using SharpProof.Attributes;
            public sealed class Consumer : Base { public int Caller() => M(-1); }
            """,
            library
        );

        var response = await VerifyAsync(artifact);
        var (claim, result) = CallClaims(response, "Consumer.Caller").Single();
        var caller = response.Manifest.Callables.Single(callable =>
            callable.CallableId.Contains("Consumer.Caller", StringComparison.Ordinal));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Refuted));
            Assert.That(claim.CallPrecondition!.Callee, Does.Contain("Base.M"));
            Assert.That(caller.SelectionReasons, Is.EqualTo(new[] { WorkerSelectionReason.DiscoveredCallPrecondition }));
        }
    }

    [Test]
    public async Task ProtectedMethodSatisfyingPreconditionIsProven()
    {
        using var directory = new TempDirectory("sharpproof-exported-protected-");
        var library = await BuildAsync(
            directory,
            """
            using SharpProof.Attributes;
            public class Base { protected int M(int n) { Contract.Requires(n > 0); return n; } }
            """
        );
        var artifact = Artifact(
            """
            using SharpProof.Attributes;
            public sealed class Consumer : Base { public int Caller() => M(1); }
            """,
            library
        );

        var response = await VerifyAsync(artifact);

        Assert.That(CallClaims(response, "Consumer.Caller").Single().Result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public async Task ProtectedMethodWithoutPreconditionHasNoClaim()
    {
        using var directory = new TempDirectory("sharpproof-exported-protected-");
        var library = await BuildAsync(
            directory,
            """
            using SharpProof.Attributes;
            public class Base { protected int M(int n) => n; }
            """
        );
        var artifact = Artifact(
            """
            using SharpProof.Attributes;
            public sealed class Consumer : Base { public int Caller() => M(-1); }
            """,
            library
        );

        var response = await VerifyAsync(artifact);

        Assert.That(CallClaims(response, "Consumer.Caller"), Is.Empty);
    }

    [Test]
    public async Task IdenticalDuplicateExportsAreAccepted()
    {
        using var directory = new TempDirectory("sharpproof-exported-duplicate-");
        var library = await BuildAsync(directory);
        var compilation = Compile(
            "Consumer",
            "Consumer.cs",
            """
            using SharpProof.Attributes;
            public static class Consumer { public static int Caller() => Remote.Take(-1); }
            """,
            library.Reference
        );
        ImmutableArray<AdditionalText> files =
        [
            new MemoryAdditionalText("/library0/obj/SharpProof/contracts-export.json", library.Export),
            new MemoryAdditionalText("/library0/other/contracts-export.json", library.Export),
        ];
        var exports = CompilerContractExports.Load(compilation, files, "/project", TestContext.CurrentContext.CancellationToken);
        var discovery = new ClaimManifestBuilder(compilation) { ContractExports = exports }.Build();
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net10.0",
            WorkerFeatureSet.All,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken,
            files,
            contractExports: exports
        );

        var response = await VerifyAsync(artifact);
        var claims = CallClaims(response, "Consumer.Caller");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(claims, Has.Length.EqualTo(2));
            Assert.That(
                claims.Select(static row => row.Result.Outcome),
                Is.EquivalentTo(new[] { WorkerClaimOutcome.Refuted, WorkerClaimOutcome.Proven })
            );
        }
    }

    private sealed class MemoryAdditionalText(string path, string content) : AdditionalText, ICompilerAdditionalTextSnapshot
    {
        private readonly SourceText _text = SourceText.From(
            content ?? throw new System.ArgumentNullException(nameof(content)),
            Encoding.UTF8
        );

        public override string Path { get; } = path ?? throw new System.ArgumentNullException(nameof(path));

        SourceText ICompilerAdditionalTextSnapshot.CapturedText => _text;

        public override SourceText GetText(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return _text;
        }
    }
}
