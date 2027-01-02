using System.Collections.Immutable;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Analyzer;
using SharpProof.Gates.Corpus;
using SharpProof.Ir;

namespace SharpProof.Gates.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class CorpusGateTests
{
    private static readonly string SharedRoot = RepositoryLayout.FindRoot();
    private static readonly Lazy<Task<OpenSourceCorpusDocument>> SharedCorpus = new(
        () => OpenSourceCorpusCatalog.LoadAsync(SharedRoot, CancellationToken.None),
        LazyThreadSafetyMode.ExecutionAndPublication);
    private static readonly Lazy<Task<string>> SharedCorpusJson = new(
        async () => JsonSerializer.Serialize(await SharedCorpus.Value.ConfigureAwait(false)),
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static Task<OpenSourceCorpusDocument> LoadSharedCorpusAsync() => SharedCorpus.Value;

    private static readonly Lazy<Task> SharedRoundTripValidation = new(
        async () =>
        {
            var document = await SharedCorpus.Value.ConfigureAwait(false);
            var serialized = await SharedCorpusJson.Value.ConfigureAwait(false);
            using var temporary = new TempDirectory("SharpProof.Gates.Test-catalog-roundtrip-");
            var corpus = Path.Combine(temporary.FullName, "tests/SharpProof.Gates", "Corpus");
            Directory.CreateDirectory(corpus);
            foreach (
                var copied in document.Sources.SelectMany(static source =>
                    source.NoticeFiles.Select(static notice => notice.File).Prepend(source.LicenseFile)
                )
            )
            {
                var destination = Path.Combine(corpus, copied);
                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                File.Copy(Path.Combine(SharedRoot, "tests/SharpProof.Gates", "Corpus", copied), destination);
            }
            var manifestPath = Path.Combine(corpus, "oss-methods.json");
            await File.WriteAllTextAsync(manifestPath, serialized, CancellationToken.None).ConfigureAwait(false);
            Assert.That(
                JsonSerializer.Serialize(await OpenSourceCorpusCatalog.LoadAsync(temporary.FullName, CancellationToken.None).ConfigureAwait(false)),
                Is.EqualTo(serialized)
            );
        },
        LazyThreadSafetyMode.ExecutionAndPublication);

    private static Task EnsureSharedRoundTripValidatedAsync() => SharedRoundTripValidation.Value;
    [Test]
    [NonParallelizable]
    public async Task ResourceCallbackCorrectionRetainsPinnedGreatestCommonDivisorSource()
    {
        var document = await OpenSourceCorpusCatalog.LoadAsync(RepositoryLayout.FindRoot(), TestContext.CurrentContext.CancellationToken);
        var method = document.Methods.Single(static item => item.Id == "OSS0015");
        var file = document.Files.Single(item => item.Path == method.Path);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(method.Support, Is.EqualTo(CorpusSupport.IntentionallyUnsupported));
            Assert.That(method.ExpectedVerdict, Is.EqualTo(CorpusVerdict.Unknown));
            Assert.That(method.DeclarationSha256, Has.Length.EqualTo(64));
            Assert.That(file.ContentSha256, Has.Length.EqualTo(64));
            Assert.That(OpenSourceCorpusCatalog.ComputeNormalizedSha256(file.Content), Is.EqualTo(file.ContentSha256));
        }

        var compilation = AnalyzerGateHost.CreateCompilation(
            file.Content,
            "PinnedGcdResourceWitness",
            includeExternalEffectsFixture: false
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var context = new System.Runtime.Loader.AssemblyLoadContext("PinnedGcdResourceWitness", isCollectible: true);
        var previous = System.Globalization.CultureInfo.CurrentUICulture;
        var culture = new GcdCallbackCulture();
        var normalResult = 0;
        var normalReads = 0;
        var faultReads = 0;
        OverflowException? observed = null;
        try
        {
            var target = context
                .LoadFromStream(image)
                .GetType("Algorithms.Numeric.GreatestCommonDivisor")!
                .GetMethod("FindGCDEuclidean")!
                .CreateDelegate<Func<int, int, int>>();
            System.Globalization.CultureInfo.CurrentUICulture = culture;
            culture.Armed = true;
            normalResult = target(24, 18);
            normalReads = culture.Reads;
            try
            {
                _ = target(int.MinValue, 1);
            }
            catch (OverflowException exception)
            {
                observed = exception;
            }
            faultReads = culture.Reads;
        }
        finally
        {
            culture.Armed = false;
            System.Globalization.CultureInfo.CurrentUICulture = previous;
            context.Unload();
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(normalResult, Is.EqualTo(6));
            Assert.That(normalReads, Is.Zero);
            Assert.That(observed, Is.Not.Null);
            Assert.That(
                faultReads,
                Is.GreaterThan(0),
                "The pinned method mutates the caller's ambient culture object on its exceptional path."
            );
        }
    }

    private sealed class GcdCallbackCulture() : System.Globalization.CultureInfo("en-US")
    {
        internal bool Armed { get; set; }
        internal int Reads { get; private set; }

        public override string Name
        {
            get
            {
                if (Armed)
                {
                    Reads++;
                }
                return base.Name;
            }
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void NativeContractCoverageUsesCompanionTreeIdentity(bool collidingPaths)
    {
        var options = new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp12);
        var implementation = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
            """
            public static class Helper { public static int Target(int value) => value; }
            public static class Caller { public static int Root(int value) => Helper.Target(value); }
            """,
            options,
            "Implementation.cs"
        );
        var companion = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
            """
            #undef SHARPPROOF_CONTRACTS
            using SharpProof.Attributes;
            [ContractFor(typeof(Helper))]
            public static class HelperContracts {
                public static int Target(int value) { Contract.Requires(value > 0); return value; }
            }
            """,
            options,
            collidingPaths ? "Implementation.cs" : "Companion.cs"
        );
        var occupiedSuffix = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
            "internal class Unused {}",
            options,
            "Implementation.cs#1"
        );
        var compilation = AnalyzerGateHost
            .CreateCompilation("", "CompanionCoverage")
            .RemoveAllSyntaxTrees()
            .AddSyntaxTrees(implementation, companion, occupiedSuffix);

        CompilationAssert.NoErrors(compilation);

        var batch = SharpProof.CompilerCollector.CompilerTotalCallableLowerer.PrepareShadowCallers(
            compilation,
            SharpProof.Worker.Protocol.WorkerFeatureSet.All,
            SharpProof
                .CompilerCollector.CompilerCompilationCapture.CaptureTrees(compilation, TestContext.CurrentContext.CancellationToken)
                .ToImmutableArray(),
            null,
            SharpProof.CompilerCollector.CompilerSpecificationPackProvider.ResolveConfiguration([]),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(batch.Gaps.All(static gap => gap.Reason == "UnsupportedOwnContracts"), Is.True);

        var body = batch.Callers.Single().Body;
        var detached = SharpProof.CompilerArtifact.CompilerTotalCallableArtifactCodec.DecodeShadowBody(
            body.CallableId,
            SharpProof.CompilerArtifact.CompilerTotalCallableArtifactCodec.Encode(body)!,
            TestContext.CurrentContext.CancellationToken
        );
        var match = CorpusGate.MatchNativeContractCalls(compilation, [detached.Body], TestContext.CurrentContext.CancellationToken);

        Assert.That(match.Expected, Is.EqualTo(1));
        Assert.That(match.Matched, Is.EqualTo(1));
        Assert.That(match.Failures, Is.Empty);

        var missing = CorpusGate.MatchNativeContractCalls(
            compilation,
            [detached.Body with { CallPreconditions = [] }],
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(missing.Expected, Is.EqualTo(1));
        Assert.That(missing.Matched, Is.Zero);
        Assert.That(missing.Failures, Has.Some.StartsWith("MissingNativeObligation:"));

        var row = detached.Body.CallPreconditions.Single();
        var factory = detached.Body.Program.Factory;
        var span = factory.GetOperationInfo(row.ClauseSite).SourceSpan!;
        var wrongSite = factory.CreateOperation(
            "coverage-negative",
            new SharpProof.Ir.IrSourceSpan(span.Document, span.Start + 1, span.Length)
        );
        var substituted = CorpusGate.MatchNativeContractCalls(
            compilation,
            [detached.Body with { CallPreconditions = [row with { ClauseSite = wrongSite }] }],
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(substituted.Expected, Is.EqualTo(1));
        Assert.That(substituted.Matched, Is.Zero);
        Assert.That(substituted.Failures, Has.Some.StartsWith("UnexpectedNativeObligation:"));
        Assert.That(substituted.Failures, Has.Some.StartsWith("MissingNativeObligation:"));
    }

    [Test]
    public async Task NativeShadowCallersQualifyEveryContractCorpusVariantWithOriginalReplay()
    {
        await SharpProof.Host.ContainerNativeLibrary.InstallZ3ResolverRequiredAsync(typeof(Microsoft.Z3.Context).Assembly, TestContext.CurrentContext.CancellationToken);
        var root = RepositoryLayout.FindRoot();
        var snapshotPath = Path.Combine(root, "tests/SharpProof.Gates", "Corpus", "expected.canonical.snapshot");
        var snapshotBefore = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(snapshotPath, TestContext.CurrentContext.CancellationToken)));
        var frozen = ImmutableDictionaryCapture.Create(
            (await File.ReadAllLinesAsync(snapshotPath, TestContext.CurrentContext.CancellationToken)).Where(static line =>
                line.StartsWith('C') && line.Contains('|', StringComparison.Ordinal)
            ),
            static line => line.Split('|')[0],
            static line => line,
            StringComparer.Ordinal
        );
        var cases = CorpusCatalog.CreateSyntheticCases().Where(static item => item.Mode == "contracts").ToImmutableArray();

        Assert.That(cases, Has.Length.EqualTo(100));
        Assert.That(cases.Select(static item => item.SeedId).Distinct().Count(), Is.EqualTo(10));
        Assert.That(frozen.Keys, Is.EquivalentTo(cases.Select(static item => item.Id)));
        foreach (var seed in cases.GroupBy(static item => item.SeedId, StringComparer.Ordinal))
        {
            Assert.That(seed.Select(static item => item.Variant), Is.EquivalentTo(Enum.GetValues<CorpusVariant>()), seed.Key);
        }
        var rows = new (string Seed, string Outcome, string Reason)[cases.Length];
        var maxConcurrency = Math.Clamp(Environment.ProcessorCount, 2, 8);
        await Parallel.ForAsync(
            0,
            cases.Length,
            new ParallelOptions { MaxDegreeOfParallelism = maxConcurrency, CancellationToken = TestContext.CurrentContext.CancellationToken },
            async (index, ct) =>
            {
                var item = cases[index];
                var compilation = AnalyzerGateHost.CreateCompilation(item.Source, "ShadowCorpus_" + item.SeedId);
                var census = CorpusGate.CensusContractCalls(compilation);
                using (Assert.EnterMultipleScope())
                {
                    Assert.That(census.PublicOwners, Is.EqualTo(1), item.Id);
                    Assert.That(census.PotentialCalls, Is.EqualTo(1), item.Id);
                    Assert.That(census.BoundRequires, Is.EqualTo(1), item.Id);
                    Assert.That(census.Complete, Is.True, item.Id);
                    Assert.That(census.Unpublished, Is.True, item.Id);
                    Assert.That(census.ManifestUnchanged, Is.True, item.Id);
                    Assert.That(census.Failures, Is.Empty, item.Id);
                }
                var originalManifest = System.Text.Json.JsonSerializer.Serialize(
                    new SharpProof.CompilerCollector.ClaimManifestBuilder(compilation).Build().Manifest
                );
                var batch = SharpProof.CompilerCollector.CompilerTotalCallableLowerer.PrepareShadowCallers(
                    compilation,
                    SharpProof.Worker.Protocol.WorkerFeatureSet.All,
                    SharpProof
                        .CompilerCollector.CompilerCompilationCapture.CaptureTrees(compilation, ct)
                        .ToImmutableArray(),
                    null,
                    SharpProof.CompilerCollector.CompilerSpecificationPackProvider.ResolveConfiguration([]),
                    ct
                );
                Assert.That(
                    System.Text.Json.JsonSerializer.Serialize(
                        new SharpProof.CompilerCollector.ClaimManifestBuilder(compilation).Build().Manifest
                    ),
                    Is.EqualTo(originalManifest),
                    item.Id
                );
                Assert.That(batch.Gaps, Is.Empty, item.Id);
                Assert.That(batch.Callers, Has.Length.EqualTo(1), item.Id);
                var body = batch.Callers.Single().Body;
                Assert.That(body.Clauses, Is.Empty, item.Id);
                Assert.That(body.IsBodyAbstraction, Is.False, item.Id);
                Assert.That(body.ValidEffectClaimIds, Is.Empty, item.Id);
                Assert.That(body.ExceptionConstraints, Is.Empty, item.Id);
                Assert.That(body.CallPreconditions, Has.Length.EqualTo(1), item.Id);
                var encoded = SharpProof.CompilerArtifact.CompilerTotalCallableArtifactCodec.Encode(body)!;
                var detached = SharpProof.CompilerArtifact.CompilerTotalCallableArtifactCodec.DecodeShadowBody(
                    body.CallableId,
                    encoded,
                    ct
                );
                Assert.That(detached.Body.Program.Factory, Is.Not.SameAs(body.Program.Factory), item.Id);
                var coverage = CorpusGate.MatchNativeContractCalls(compilation, [detached.Body], ct);
                Assert.That(coverage.Expected, Is.EqualTo(1), item.Id);
                Assert.That(coverage.Matched, Is.EqualTo(1), item.Id);
                Assert.That(coverage.Failures, Is.Empty, item.Id);
                var nativeClause = detached.Body.CallPreconditions.Single();
                var marker = detached
                    .Body.Program.Blocks.SelectMany(static block => block.Instructions)
                    .Single(instruction => instruction.Id == nativeClause.Instruction);
                var callSpan = detached.Body.Program.Factory.GetOperationInfo(marker.Operation).SourceSpan!;
                var clauseSpan = detached.Body.Program.Factory.GetOperationInfo(nativeClause.ClauseSite).SourceSpan!;
                var nativeKey = new ContractCoverageKey(
                    body.CallableId,
                    nativeClause.CalleeIdentity,
                    nativeClause.ClauseOrdinal,
                    new(callSpan.Document, callSpan.Start, callSpan.Length),
                    new(clauseSpan.Document, clauseSpan.Start, clauseSpan.Length)
                );
                Assert.That(coverage.Matched, Is.EqualTo(1), nativeKey.ToString());
                var candidate = SharpProof.Worker.PassiveCallableArtifactAdapter.EnrollShadow(detached);
                Assert.That(
                    SharpProof.Worker.PassiveCallableVcBuilder.TryBuild(
                        candidate,
                        out var plan,
                        out var reason,
                        cancellationToken: ct
                    ),
                    Is.True,
                    item.Id + ":" + reason
                );
                using var solver = new SharpProof.Worker.PassiveCallableSolver(plan!);
                var result = await solver.VerifyCallPreconditionAsync(0, cancellationToken: ct);
                Assert.That(result.Reason, Is.EqualTo(SharpProof.Worker.Protocol.WorkerClaimReason.None), item.Id);
                var outcome = result.Outcome switch
                {
                    SharpProof.Smt.ProvenOutcome => "Proven",
                    SharpProof.Smt.RefutedOutcome => "Refuted",
                    _ => "Unknown",
                };
                rows[index] = (item.SeedId, outcome, result.Reason.ToString());
                var expected = item.SeedId is "C01" or "C03" or "C09" ? "Proven" : "Refuted";
                Assert.That(outcome, Is.EqualTo(expected), item.Id + ":" + result.Reason);
                if (outcome == "Refuted")
                {
                    var replay = plan!.ReplayCallPrecondition(0, result.EntryModel, ct);
                    Assert.That(replay, Is.Not.Null, item.Id);
                    Assert.That(result.CallPreconditionWitness, Is.EqualTo(replay), item.Id);
                }
                var legacy = await CorpusGate.ObserveCaseAsync(item, ct);
                Assert.That(legacy.ToCanonicalLine(), Is.EqualTo(frozen[item.Id]), item.Id + ": legacy changed");
            });

        Assert.That(rows.Count(static row => row.Outcome == "Proven"), Is.EqualTo(30));
        Assert.That(rows.Count(static row => row.Outcome == "Refuted"), Is.EqualTo(70));

        var snapshotAfter = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(await File.ReadAllBytesAsync(snapshotPath, TestContext.CurrentContext.CancellationToken)));

        Assert.That(snapshotAfter, Is.EqualTo(snapshotBefore));
    }

    private const string CorpusSnapshotHeader =
        "# SharpProof analyzer corpus snapshot schema 3\n# case-id|verdict|semantic-outcome|sorted-diagnostics\n# diagnostic=id@effective-severity@normalized-location@base64-invariant-message\n";

    [Test]
    public async Task OssImporterRejectsLicensesWithAppendedRestrictions()
    {
        var repositoryRoot = RepositoryLayout.FindRoot();
        var configuration = await OpenSourceCorpusImporter.LoadSourcesAsync(repositoryRoot, TestContext.CurrentContext.CancellationToken);
        foreach (var source in configuration.Sources.Where(static source => !source.CensusOnly))
        {
            foreach (var reviewed in source.Notices.Prepend(source.License))
            {
                var copy = await File.ReadAllTextAsync(
                    Path.Combine(OpenSourceCorpusCatalog.GetCorpusDirectory(repositoryRoot), "third-party", source.Id, reviewed.Path),
                    TestContext.CurrentContext.CancellationToken
                );
                Assert.That(
                    OpenSourceCorpusImporter.ValidateReviewedUpstreamFile(
                        source.Id,
                        reviewed,
                        copy.Replace("\n", "\r\n", StringComparison.Ordinal)
                    ),
                    Is.EqualTo(copy)
                );
                Assert.Throws<InvalidDataException>(
                    () =>
                            OpenSourceCorpusImporter.ValidateReviewedUpstreamFile(
                                source.Id,
                                reviewed,
                                copy + "\nAdditional restriction: no commercial use.\n"
                            )
                );
            }
        }
    }

    [TestCase("https://github.com/aalhour/C-Sharp-Algorithms.git", "https://github.com/aalhour/C-Sharp-Algorithms")]
    [TestCase("git@github.com:aalhour/C-Sharp-Algorithms.git", "https://github.com/aalhour/C-Sharp-Algorithms")]
    [TestCase("https://github.com/aalhour/C-Sharp-Algorithms.git-mirror", "https://github.com/aalhour/C-Sharp-Algorithms.git-mirror")]
    public void OssImporterRepositoryUrlNormalizationOnlyRemovesTerminalGitSuffix(string input, string expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(input);

        Assert.That(OpenSourceCorpusImporter.NormalizeRepositoryUrl(input), Is.EqualTo(expected));
    }

    [Test]
    public void UnknownReasonRatchetRejectsStaleCeilings()
    {
        var ratchet = new CorpusUnknownReasonRatchet(
            0,
            0,
            1,
            ImmutableDictionaryCapture.Create(
                ImmutableArray.Create(new KeyValuePair<string, int>("SP0002", 1), new KeyValuePair<string, int>("SP0047", 1)),
                static pair => pair.Key,
                static pair => pair.Value,
                StringComparer.Ordinal
            )
        );
        var actual = ImmutableArray.Create(new CorpusUnknownReasonCount("SP0002", 1));
        var failures = ImmutableArray.CreateBuilder<string>();

        CorpusGate.ValidateUnknownReasonRatchet(ratchet, actual, 1, 0, 0, failures);

        Assert.That(failures, Has.Some.Contains("SP0047"));
        Assert.That(failures, Has.Some.Contains("stale ratchet ceiling"));
    }

    [Test]
    public void UnknownReasonRatchetEnforcesSupportAndEveryUnknownCeiling()
    {
        var ratchet = new CorpusUnknownReasonRatchet(
            5,
            3,
            2,
            ImmutableDictionaryCapture.Create(
                ImmutableArray.Create(new KeyValuePair<string, int>("known", 1)),
                static pair => pair.Key,
                static pair => pair.Value,
                StringComparer.Ordinal
            )
        );
        var failures = ImmutableArray.CreateBuilder<string>();
        CorpusGate.ValidateUnknownReasonRatchet(
            ratchet,
            [new CorpusUnknownReasonCount("known", 2), new CorpusUnknownReasonCount("new", 1)],
            3,
            4,
            2,
            failures
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(failures, Has.Count.EqualTo(5));
            Assert.That(failures, Has.Some.Contains("minimum of 5 cases to 4"));
            Assert.That(failures, Has.Some.Contains("minimum of 3 methods to 2"));
            Assert.That(failures, Has.Some.Contains("maximum 2 to 3"));
            Assert.That(failures, Has.Some.Contains("'known' regressed"));
            Assert.That(failures, Has.Some.Contains("new unreviewed Unknown reason 'new'"));
        }
        failures.Clear();
        CorpusGate.ValidateUnknownReasonRatchet(ratchet, [new CorpusUnknownReasonCount("known", 1)], 2, 5, 3, failures);

        Assert.That(failures, Is.Empty);
    }

    [TestCase("schema", "Unsupported OSS corpus schema")]
    [TestCase("sources", "at least one upstream source")]
    [TestCase("files", "pinned upstream source files")]
    [TestCase("count", "methods;")]
    [TestCase("source-id", "refers to unknown source")]
    [TestCase("duplicate-file", "Duplicate OSS corpus source file")]
    [TestCase("content-hash", "source file hash does not match")]
    [TestCase("method-id", "contiguous and sorted")]
    [TestCase("method-file", "refers to missing source")]
    [TestCase("range", "invalid line range")]
    [TestCase("location", "Duplicate OSS corpus source location")]
    [TestCase("declaration", "declaration hash does not match")]
    [TestCase("name", "name does not match")]
    [TestCase("mode", "must run in effects mode")]
    [TestCase("support", "explicit support classification")]
    [TestCase("url", "invalid repository URL")]
    [TestCase("commit", "pin a full Git commit")]
    [TestCase("license", "unsupported license")]
    [TestCase("missing-license", "license file is missing")]
    [TestCase("license-hash", "license hash does not match")]
    public async Task OssCatalogRejectsIndividuallyCorruptedPinnedEvidence(string field, string message)
    {
        ArgumentNullException.ThrowIfNull(message);

        var document = await LoadSharedCorpusAsync();
        using var temporary = new TempDirectory("SharpProof.Gates.Test-catalog-");
        var corpus = Path.Combine(temporary.FullName, "tests/SharpProof.Gates", "Corpus");
        Directory.CreateDirectory(corpus);
        foreach (
            var copied in document.Sources.SelectMany(static source =>
                source.NoticeFiles.Select(static notice => notice.File).Prepend(source.LicenseFile)
            )
        )
        {
            var destination = Path.Combine(corpus, copied);
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(Path.Combine(SharedRoot, "tests/SharpProof.Gates", "Corpus", copied), destination);
        }
        var manifestPath = Path.Combine(corpus, "oss-methods.json");
        await EnsureSharedRoundTripValidatedAsync();

        var sourceEntry = document.Sources[0];
        var file = document.Files[0];
        var method = document.Methods[0];
        document = field switch
        {
            "schema" => document with { SchemaVersion = 0 },
            "sources" => document with { Sources = [] },
            "files" => document with { Files = [] },
            "count" => document with { Methods = [] },
            "source-id" => document with { Files = document.Files.SetItem(0, file with { SourceId = "missing" }) },
            "duplicate-file" => document with { Files = document.Files.Add(file) },
            "content-hash" => document with { Files = document.Files.SetItem(0, file with { ContentSha256 = new string('0', 64) }) },
            "method-id" => document with { Methods = document.Methods.SetItem(0, method with { Id = "OSS9999" }) },
            "method-file" => document with { Methods = document.Methods.SetItem(0, method with { Path = "missing.cs" }) },
            "range" => document with { Methods = document.Methods.SetItem(0, method with { StartLine = 0 }) },
            "location" => document with { Methods = document.Methods.SetItem(1, method with { Id = document.Methods[1].Id }) },
            "declaration" => document with
            {
                Methods = document.Methods.SetItem(0, method with { DeclarationSha256 = new string('0', 64) }),
            },
            "name" => document with { Methods = document.Methods.SetItem(0, method with { MethodName = "WrongName" }) },
            "mode" => document with { Methods = document.Methods.SetItem(0, method with { Mode = "contracts" }) },
            "support" => document with { Methods = document.Methods.SetItem(0, method with { Support = (CorpusSupport)int.MaxValue }) },
            "url" => document with { Sources = document.Sources.SetItem(0, sourceEntry with { Repository = "http://example.com/source" }) },
            "commit" => document with { Sources = document.Sources.SetItem(0, sourceEntry with { Commit = "short" }) },
            "license" => document with { Sources = document.Sources.SetItem(0, sourceEntry with { LicenseSpdx = "unreviewed" }) },
            "missing-license" => document with { Sources = document.Sources.SetItem(0, sourceEntry with { LicenseFile = "missing.txt" }) },
            "license-hash" => document with
            {
                Sources = document.Sources.SetItem(0, sourceEntry with { LicenseSha256 = new string('0', 64) }),
            },
            _ => throw new ArgumentOutOfRangeException(nameof(field)),
        };
        await File.WriteAllTextAsync(manifestPath, JsonSerializer.Serialize(document), TestContext.CurrentContext.CancellationToken);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            async () => await OpenSourceCorpusCatalog.LoadAsync(temporary.FullName, TestContext.CurrentContext.CancellationToken)
        );
        Assert.That(error!.Message, Does.Contain(message));
    }

    [Test]
    public void CorpusFileCountIncludesSourceIdentity()
    {
        var methods = ImmutableArray.Create(
            new OpenSourceCorpusMethod(
                "OSS0001",
                "one",
                "shared.cs",
                1,
                1,
                "hash-one",
                "A",
                "effects",
                CorpusVerdict.Proven,
                CorpusSupport.Supported
            ),
            new OpenSourceCorpusMethod(
                "OSS0002",
                "two",
                "shared.cs",
                1,
                1,
                "hash-two",
                "B",
                "effects",
                CorpusVerdict.Proven,
                CorpusSupport.Supported
            )
        );

        Assert.That(OpenSourceCorpusCatalog.CountSourceFiles(methods), Is.EqualTo(2));
    }

    [Test]
    public void CorpusSourceIdsRejectDuplicatesDeterministically()
    {
        var source = new OpenSourceCorpusSource(
            "shared",
            "https://example.invalid",
            new string('a', 40),
            "MIT",
            "LICENSE",
            new string('b', 64)
        );

        var exception = Assert.Throws<InvalidDataException>(() => OpenSourceCorpusCatalog.ValidateSourceIds([source, source]));

        Assert.That(exception!.Message, Is.EqualTo("Duplicate OSS corpus source ID: shared."));
    }

    [Test]
    public void CorpusSourceIdsRejectEmptyValuesDeterministically()
    {
        var source = new OpenSourceCorpusSource(" ", "https://example.invalid", new string('a', 40), "MIT", "LICENSE", new string('b', 64));

        var exception = Assert.Throws<InvalidDataException>(() => OpenSourceCorpusCatalog.ValidateSourceIds([source]));

        Assert.That(exception!.Message, Is.EqualTo("OSS corpus source IDs must not be empty."));
    }

    [Test]
    public void CorpusContainmentRejectsLexicalEscapes()
    {
        using var temporary = new TempDirectory("SharpProof.Gates.Test-");
        var root = temporary.FullName;

        var exception = Assert.Throws<InvalidDataException>(
            () => OpenSourceCorpusCatalog.EnsureContained(root, Path.Combine(root, "..", "outside.txt"))
        );

        Assert.That(exception!.Message, Does.Contain("escaped its directory"));
    }

    [Test]
    [Platform("Linux")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task CorpusContainmentRejectsSymlinkTargetsOutsideRoot()
    {
        using var outsideTemporary = new TempDirectory("SharpProof.Gates.Test-outside-");
        using var rootTemporary = new TempDirectory("SharpProof.Gates.Test-root-");
        var root = rootTemporary.FullName;
        var outside = outsideTemporary.FullName;
        var target = Path.Combine(outside, "license.txt");
        var link = Path.Combine(root, "license.txt");
        await File.WriteAllTextAsync(target, "outside\n", TestContext.CurrentContext.CancellationToken);
        File.CreateSymbolicLink(link, target);

        var exception = Assert.Throws<InvalidDataException>(() => OpenSourceCorpusCatalog.EnsureContained(root, link));

        Assert.That(exception!.Message, Does.Contain("follows a link outside its directory"));
    }

    [Test]
    public void UnassignedCorpusDiagnosticFailsTheGate()
    {
        var descriptor = new DiagnosticDescriptor(
            "SPTEST",
            "Test diagnostic",
            "Test diagnostic",
            "Test",
            DiagnosticSeverity.Warning,
            isEnabledByDefault: true
        );
        var diagnostic = Diagnostic.Create(descriptor, Location.None);

        Assert.That(
            (Action)(() => OpenSourceCorpusRunner.RequireCompleteDiagnosticAssignment([diagnostic], [0])),
            Throws.TypeOf<InvalidDataException>()
        );
        Assert.DoesNotThrow(() => OpenSourceCorpusRunner.RequireCompleteDiagnosticAssignment([diagnostic], [1]));
        Assert.That(
            (Action)(() => OpenSourceCorpusRunner.RequireCompleteDiagnosticAssignment([diagnostic], [2])),
            Throws.TypeOf<InvalidDataException>()
        );
    }

    [Test]
    public async Task CorpusBatchRollsBackACommitFailure()
    {
        using var temporary = new TempDirectory("SharpProof.Gates.Test-");
        var root = temporary.FullName;
        var first = Path.Combine(root, "first.txt");
        var second = Path.Combine(root, "second.txt");
        await File.WriteAllTextAsync(first, "old-first\n", TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(second, "old-second\n", TestContext.CurrentContext.CancellationToken);
        Func<Task> write = () =>
            CorpusFileTransaction.WriteAllAsync(
                root,
                [new CorpusFileUpdate(first, "new-first\n"), new CorpusFileUpdate(second, "new-second\n")],
                TestContext.CurrentContext.CancellationToken,
                index =>
                {
                    if (index == 1)
                    {
                        throw new IOException("injected failure");
                    }
                }
            );

        await Assert.ThatAsync(write, Throws.TypeOf<IOException>());
        using (Assert.EnterMultipleScope())
        {
            Assert.That(await File.ReadAllTextAsync(first, TestContext.CurrentContext.CancellationToken), Is.EqualTo("old-first\n"));
            Assert.That(await File.ReadAllTextAsync(second, TestContext.CurrentContext.CancellationToken), Is.EqualTo("old-second\n"));
            Assert.That(File.Exists(Path.Combine(root, ".sharpproof-corpus-transaction.json")), Is.False);
        }
    }

    [Test]
    public async Task CorpusCatalogRecoveryRollsBackAnInterruptedBatch()
    {
        using var temporary = new TempDirectory("SharpProof.Gates.Test-");
        var root = temporary.FullName;
        var first = Path.Combine(root, "first.txt");
        var second = Path.Combine(root, "second.txt");
        var firstStage = Path.Combine(root, "first.new");
        var secondStage = Path.Combine(root, "second.new");
        var firstBackup = Path.Combine(root, "first.old");
        var secondBackup = Path.Combine(root, "second.old");
        var marker = Path.Combine(root, ".sharpproof-corpus-transaction.json");
        await File.WriteAllTextAsync(first, "new-first\n", TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(second, "old-second\n", TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(secondStage, "new-second\n", TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(firstBackup, "old-first\n", TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(secondBackup, "old-second\n", TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(
            marker,
            JsonSerializer.Serialize(
                new
                {
                    SchemaVersion = 1,
                    Entries = ImmutableArray.Create(
                        new
                        {
                            DestinationPath = first,
                            StagedPath = firstStage,
                            BackupPath = firstBackup,
                            DestinationExisted = true,
                        },
                        new
                        {
                            DestinationPath = second,
                            StagedPath = secondStage,
                            BackupPath = secondBackup,
                            DestinationExisted = true,
                        }
                    ),
                }
            )
, TestContext.CurrentContext.CancellationToken        );
        await CorpusFileTransaction.RecoverAsync(root, TestContext.CurrentContext.CancellationToken);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await File.ReadAllTextAsync(first, TestContext.CurrentContext.CancellationToken), Is.EqualTo("old-first\n"));
            Assert.That(await File.ReadAllTextAsync(second, TestContext.CurrentContext.CancellationToken), Is.EqualTo("old-second\n"));
            Assert.That(File.Exists(marker), Is.False);
            Assert.That(File.Exists(secondStage), Is.False);
            Assert.That(File.Exists(firstBackup), Is.False);
            Assert.That(File.Exists(secondBackup), Is.False);
        }
    }

    [TestCase("destination")]
    [TestCase("staged")]
    [TestCase("backup")]
    [TestCase("symlink")]
    [TestCase("alias")]
    [TestCase("null-entry")]
    [TestCase("null-path")]
    [TestCase("missing-backup")]
    [TestCase("missing-existed")]
    public async Task CorpusRecoveryPreflightsEveryPathBeforeMutation(string corruption)
    {
        ArgumentNullException.ThrowIfNull(corruption);

        using var temporary = new TempDirectory("SharpProof.Gates.Test-");
        var root = Path.Combine(temporary.FullName, "transaction");
        Directory.CreateDirectory(root);
        var outside = Path.Combine(temporary.FullName, "outside.txt");
        await File.WriteAllTextAsync(outside, "outside", TestContext.CurrentContext.CancellationToken);
        var destination = Path.Combine(root, "first.txt");
        var backup = Path.Combine(root, "first.old");
        var staged = Path.Combine(root, "first.new");
        await File.WriteAllTextAsync(destination, "published", TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(backup, "original", TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(staged, "staged", TestContext.CurrentContext.CancellationToken);
        var second = ImmutableDictionary.CreateBuilder<string, object?>(StringComparer.Ordinal);
        second["DestinationPath"] = Path.Combine(root, "second.txt");
        second["StagedPath"] = Path.Combine(root, "second.new");
        second["BackupPath"] = Path.Combine(root, "second.old");
        second["DestinationExisted"] = false;
        switch (corruption)
        {
            case "destination":
                second["DestinationPath"] = outside;
                break;
            case "staged":
                second["StagedPath"] = outside;
                break;
            case "backup":
                second["BackupPath"] = outside;
                break;
            case "null-path":
                second["StagedPath"] = null;
                break;
            case "missing-backup":
                second["DestinationExisted"] = true;
                break;
            case "missing-existed":
                second.Remove("DestinationExisted");
                break;
            case "alias":
                second["StagedPath"] = Path.Combine(root, ".", "first.txt");
                break;
            case "symlink":
                var link = Path.Combine(root, "link");
                Directory.CreateSymbolicLink(link, temporary.FullName);
                second["StagedPath"] = Path.Combine(link, "outside.txt");
                break;
        }
        var marker = Path.Combine(root, ".sharpproof-corpus-transaction.json");
        var json = JsonSerializer.Serialize(
            new
            {
                SchemaVersion = 1,
                Entries = ImmutableArray.Create<object?>(
                    new
                    {
                        DestinationPath = destination,
                        StagedPath = staged,
                        BackupPath = backup,
                        DestinationExisted = true,
                    },
                    corruption == "null-entry" ? null : second.ToImmutable()
                ),
            }
        );
        await File.WriteAllTextAsync(marker, json, TestContext.CurrentContext.CancellationToken);
        if (corruption == "missing-existed")
        {
            await Assert.ThrowsAsync<JsonException>(async () => await CorpusFileTransaction.RecoverAsync(root, TestContext.CurrentContext.CancellationToken));
        }
        else
        {
            await Assert.ThrowsAsync<InvalidDataException>(async () => await CorpusFileTransaction.RecoverAsync(root, TestContext.CurrentContext.CancellationToken));
        }

        using (Assert.EnterMultipleScope())
        {
            Assert.That(await File.ReadAllTextAsync(outside, TestContext.CurrentContext.CancellationToken), Is.EqualTo("outside"));
            Assert.That(await File.ReadAllTextAsync(destination, TestContext.CurrentContext.CancellationToken), Is.EqualTo("published"));
            Assert.That(await File.ReadAllTextAsync(backup, TestContext.CurrentContext.CancellationToken), Is.EqualTo("original"));
            Assert.That(await File.ReadAllTextAsync(staged, TestContext.CurrentContext.CancellationToken), Is.EqualTo("staged"));
            Assert.That(await File.ReadAllTextAsync(marker, TestContext.CurrentContext.CancellationToken), Is.EqualTo(json));
        }
    }

    [Test]
    public async Task CorpusStagingFailureCleansTheCurrentEntryBackup()
    {
        using var temporary = new TempDirectory("SharpProof.Gates.Test-");
        var destination = Path.Combine(temporary.FullName, "existing.txt");
        await File.WriteAllTextAsync(destination, "original", TestContext.CurrentContext.CancellationToken);
        Func<Task> write = () =>
            CorpusFileTransaction.WriteAllAsync(
                temporary.FullName,
                [new CorpusFileUpdate(destination, null!)],
                TestContext.CurrentContext.CancellationToken
            );

        await Assert.ThatAsync(write, Throws.TypeOf<ArgumentNullException>());
        Assert.That(await File.ReadAllTextAsync(destination, TestContext.CurrentContext.CancellationToken), Is.EqualTo("original"));
        Assert.That(Directory.GetFiles(temporary.FullName), Is.EqualTo(ImmutableArray.Create(destination)));
    }

    [Test]
    [Platform("Linux")]
    [System.Runtime.Versioning.SupportedOSPlatform("linux")]
    public async Task CanceledGitReadTerminatesTheChildProcess()
    {
        using var temporary = new TempDirectory("SharpProof.Gates.Test-");
        var root = temporary.FullName;
        var executable = Path.Combine(root, "git-probe.sh");
        var pidPath = Path.Combine(root, "child.pid");
        await File.WriteAllTextAsync(executable, "#!/bin/sh\nprintf '%s\\n' \"$$\" > child.pid\n" + "while :; do sleep 1; done\n", TestContext.CurrentContext.CancellationToken);
        File.SetUnixFileMode(executable, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        var processId = -1;
        try
        {
            using var cancellation = new CancellationTokenSource();
            var read = OpenSourceCorpusImporter.ReadGitAsync(root, ["status", "--porcelain"], cancellation.Token, executable);
            // The shell creates the file before it writes the process ID, so wait for the whole line.
            var pidText = string.Empty;
            for (var attempt = 0; attempt < 100 && !pidText.EndsWith('\n'); attempt++)
            {
                await Task.Delay(10, TestContext.CurrentContext.CancellationToken);
                if (File.Exists(pidPath))
                {
                    pidText = await File.ReadAllTextAsync(pidPath, TestContext.CurrentContext.CancellationToken);
                }
            }
            Assert.That(pidText, Does.EndWith("\n"));
            processId = int.Parse(pidText, System.Globalization.CultureInfo.InvariantCulture);

            await cancellation.CancelAsync();
            var canceled = false;
            try
            {
                _ = await read;
            }
            catch (OperationCanceledException)
            {
                canceled = true;
            }

            for (var attempt = 0; attempt < 100 && ProcessExists(processId); attempt++)
            {
                await Task.Delay(10, TestContext.CurrentContext.CancellationToken);
            }
            using (Assert.EnterMultipleScope())
            {
                Assert.That(canceled, Is.True);
                Assert.That(ProcessExists(processId), Is.False);
            }
        }
        finally
        {
            if (processId > 0 && ProcessExists(processId))
            {
                using var process = System.Diagnostics.Process.GetProcessById(processId);
                process.Kill(entireProcessTree: true);
                await process.WaitForExitAsync(TestContext.CurrentContext.CancellationToken);
            }
        }
    }

    [Test]
    public void CorpusSnapshotFormatRequiresExactSchemaThreeBytes()
    {
        const string data = "case|Proven|Proven|";
        var canonical = Encoding.UTF8.GetBytes(CorpusSnapshotHeader + data + "\n").ToImmutableArray();
        ImmutableArray<string>? parsed = null;
        try
        {
            parsed = CorpusSnapshotFormat.Parse(canonical.ToArray());
        }
        catch (InvalidDataException)
        {
            Assert.Fail("The canonical schema-three snapshot must be accepted.");
        }

        Assert.That(parsed, Is.EqualTo(ImmutableArray.Create(data)));
        Assert.That(CorpusSnapshotFormat.Render(ImmutableArray.Create(data)), Is.EqualTo(CorpusSnapshotHeader + data + "\n"));

        var invalid = ImmutableArray.Create(
            Encoding.UTF8.GetBytes(data + "\n").ToImmutableArray(),
            Encoding.UTF8.GetBytes(CorpusSnapshotHeader.Split('\n')[0] + "\n" + data + "\n").ToImmutableArray(),
            Encoding.UTF8.GetBytes(CorpusSnapshotHeader + CorpusSnapshotHeader + data + "\n").ToImmutableArray(),
            Encoding
                .UTF8.GetBytes((CorpusSnapshotHeader + data + "\n").Replace("schema 3", "schema 2", StringComparison.Ordinal))
                .ToImmutableArray(),
            Encoding
                .UTF8.GetBytes((CorpusSnapshotHeader + data + "\n").Replace("schema 3", "schema 999", StringComparison.Ordinal))
                .ToImmutableArray(),
            Encoding
                .UTF8.GetBytes((CorpusSnapshotHeader + data + "\n").Replace("SharpProof", "sharpproof", StringComparison.Ordinal))
                .ToImmutableArray(),
            Encoding
                .UTF8.GetBytes((CorpusSnapshotHeader + data + "\n").Replace("schema 3", "schema  3", StringComparison.Ordinal))
                .ToImmutableArray(),
            Encoding
                .UTF8.GetBytes(
                    "# case-id|verdict|semantic-outcome|sorted-diagnostics\n# SharpProof analyzer corpus snapshot schema 3\n# diagnostic=id@effective-severity@normalized-location@base64-invariant-message\n"
                        + data
                        + "\n"
                )
                .ToImmutableArray(),
            Encoding.UTF8.GetBytes(CorpusSnapshotHeader + "# extra\n" + data + "\n").ToImmutableArray(),
            Encoding.UTF8.GetBytes(CorpusSnapshotHeader + "\n" + data + "\n").ToImmutableArray(),
            Encoding.UTF8.GetBytes((CorpusSnapshotHeader + data + "\n").Replace("\n", "\r\n", StringComparison.Ordinal)).ToImmutableArray(),
            Encoding.UTF8.GetBytes(CorpusSnapshotHeader + data).ToImmutableArray(),
            Encoding.UTF8.GetBytes(CorpusSnapshotHeader + data + "\n\n").ToImmutableArray(),
            ImmutableArray.Create<byte>(0xEF, 0xBB, 0xBF).Concat(canonical).ToImmutableArray(),
            canonical[..^1].Concat(ImmutableArray.Create<byte>(0xFF, (byte)'\n')).ToImmutableArray()
        );
        foreach (var bytes in invalid)
        {
            Assert.Throws<InvalidDataException>(() => CorpusSnapshotFormat.Parse(bytes.ToArray()));
        }
    }

    [Test]
    public void CorpusSnapshotFormatRequiresCanonicalRowOrdering()
    {
        const string first = "a|Proven|Proven|";
        const string second = "b|Proven|Proven|";

        Assert.That(
            CorpusSnapshotFormat.Parse(Encoding.UTF8.GetBytes(CorpusSnapshotHeader + first + "\n" + second + "\n")),
            Is.EqualTo(ImmutableArray.Create(first, second))
        );
        Assert.Throws<InvalidDataException>(
            () => CorpusSnapshotFormat.Parse(Encoding.UTF8.GetBytes(CorpusSnapshotHeader + second + "\n" + first + "\n"))
        );
        Assert.Throws<InvalidDataException>(() => CorpusSnapshotFormat.Render([second, first]));
    }

    [Test]
    public void CorpusSnapshotFormatRequiresCanonicalEnumNames()
    {
        static ImmutableArray<byte> Snapshot(string header, string data)
        {
            ArgumentNullException.ThrowIfNull(data);
            ArgumentNullException.ThrowIfNull(header);
            return Encoding.UTF8.GetBytes(header + data + "\n").ToImmutableArray();
        }
        static void AssertAccepted(string header, string data)
        {
            ArgumentNullException.ThrowIfNull(data);
            ArgumentNullException.ThrowIfNull(header);
            Assert.That(CorpusSnapshotFormat.Render([data]), Is.EqualTo(header + data + "\n"));
            Assert.That(CorpusSnapshotFormat.Parse(Snapshot(header, data).ToArray()), Is.EqualTo(ImmutableArray.Create(data)));
        }

        foreach (var verdict in ImmutableArray.Create("Proven", "Refuted", "Unknown", "SilentUnknown"))
        {
            AssertAccepted(CorpusSnapshotHeader, $"case|{verdict}|Proven|");
        }
        foreach (var semanticOutcome in ImmutableArray.Create("NotApplicable", "Proven", "Suppressed", "Abstained", "Unknown", "Refuted"))
        {
            AssertAccepted(CorpusSnapshotHeader, $"case|Proven|{semanticOutcome}|");
        }

        foreach (
            var noncanonical in ImmutableArray.Create(
                "case|0|Proven|",
                "case| Proven|Proven|",
                "case|Proven |Proven|",
                "case|Proven|1|",
                "case|Proven| Proven|",
                "case|Proven|Proven |"
            )
        )
        {
            Assert.Throws<InvalidDataException>(
                () => CorpusSnapshotFormat.Parse(Snapshot(CorpusSnapshotHeader, noncanonical).ToArray())
            );
            Assert.Throws<InvalidDataException>(() => CorpusSnapshotFormat.Render([noncanonical]));
        }
    }

    private static bool ProcessExists(int processId)
    {
        try
        {
            using var process = System.Diagnostics.Process.GetProcessById(processId);
            return !process.HasExited;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    [Test]
    public async Task GeneratorHasDocumentedMetamorphicCoverage()
    {
        var cases = await CorpusCatalog.CreateCasesAsync(TestContext.CurrentContext.CancellationToken);
        var synthetic = cases.Where(static item => item.Origin == CorpusOrigin.SyntheticMetamorphic).ToImmutableArray();
        var openSource = cases.Where(static item => item.Origin == CorpusOrigin.OpenSource).ToImmutableArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(synthetic, Has.Length.EqualTo(262));
            Assert.That(synthetic.Select(static item => item.SeedId).Distinct().Count(), Is.EqualTo(28));
            Assert.That(synthetic.Select(static item => item.Variant).Distinct(), Is.EquivalentTo(Enum.GetValues<CorpusVariant>()));
            Assert.That(synthetic.Select(static item => item.Support), Has.None.EqualTo(CorpusSupport.Unspecified));
            Assert.That(
                openSource.Length,
                Is.InRange(OpenSourceCorpusCatalog.MinimumMethodCount, OpenSourceCorpusCatalog.MaximumMethodCount)
            );
            Assert.That(
                openSource.Select(static item => item.ProvenanceId).Distinct(StringComparer.Ordinal).Count(),
                Is.EqualTo(openSource.Length)
            );
            Assert.That(cases.Select(static item => item.Id).Distinct().Count(), Is.EqualTo(cases.Length));
        }
    }

    [Test]
    public async Task OpenSourceManifestHasPinnedLicensedProvenance()
    {
        var root = RepositoryLayout.FindRoot();
        var document = await LoadSharedCorpusAsync();
        var configuration = await OpenSourceCorpusImporter.LoadSourcesAsync(root, TestContext.CurrentContext.CancellationToken);
        var gateSources = configuration.Sources.Where(static source => !source.CensusOnly).ToImmutableArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(document.SchemaVersion, Is.EqualTo(OpenSourceCorpusCatalog.SchemaVersion));
            Assert.That(document.Sources.Select(static source => source.Id), Is.EqualTo(gateSources.Select(static source => source.Id)));
            Assert.That(
                document.Sources.Select(static source => source.LicenseSpdx).Distinct(),
                Is.EquivalentTo(OpenSourceCorpusCatalog.AllowedLicenses)
            );
            foreach (var (pinned, reviewed) in document.Sources.Zip(gateSources))
            {
                Assert.That(pinned.Repository, Is.EqualTo(reviewed.Repository));
                Assert.That(pinned.Commit, Is.EqualTo(reviewed.Commit));
                Assert.That(pinned.LicenseSpdx, Is.EqualTo(reviewed.LicenseSpdx));
                Assert.That(pinned.LicenseSha256, Is.EqualTo(reviewed.License.Sha256));
                Assert.That(
                    pinned.NoticeFiles.Select(static notice => notice.Sha256),
                    Is.EqualTo(reviewed.Notices.Select(static notice => notice.Sha256))
                );
                Assert.That(pinned.Compilation.Nullable, Is.EqualTo(reviewed.Compilation.Nullable));
                Assert.That(pinned.Compilation.CheckOverflow, Is.EqualTo(reviewed.Compilation.CheckOverflow));
                Assert.That(pinned.Compilation.GlobalUsings, Is.EqualTo(reviewed.Compilation.GlobalUsings));
                Assert.That(pinned.Compilation.PreprocessorSymbols, Is.EqualTo(reviewed.Compilation.PreprocessorSymbols));
                var methods = document.Methods.Where(method => method.SourceId == pinned.Id).ToImmutableArray();
                Assert.That(methods, Has.Length.EqualTo(reviewed.MethodQuota), pinned.Id);
                Assert.That(
                    methods.Select(static method => method.Path).Distinct(StringComparer.Ordinal).Count(),
                    Is.GreaterThanOrEqualTo(OpenSourceCorpusCatalog.MinimumSourceFileCount),
                    pinned.Id
                );
            }
            Assert.That(document.Methods, Has.Length.EqualTo(gateSources.Sum(static source => source.MethodQuota)));
            Assert.That(document.Methods.Count(static method => method.Support == CorpusSupport.Supported), Is.EqualTo(114));
            Assert.That(document.Methods.Select(static method => method.Support), Has.None.EqualTo(CorpusSupport.Unspecified));
            Assert.That(
                document.Methods.Select(static method => method.DeclarationSha256).Distinct(StringComparer.Ordinal).Count(),
                Is.EqualTo(document.Methods.Length)
            );
        }
    }

    [Test]
    [Category("Corpus")]
    public async Task AnalyzerMatchesCanonicalCorpusAndReplayModes()
    {
        var root = RepositoryLayout.FindRoot();

        CorpusGateResult result;
        try
        {
            result = OperatingSystem.IsLinux()
                ? await GatesCommandWorkflowTests.RunDefaultCorpusCommandAsync()
                : await CorpusGate.RunAsync(root, cancellationToken: TestContext.CurrentContext.CancellationToken);
        }
        catch (InvalidOperationException exception) when (exception.Data["SharpProof.Corpus.WorkerFailure"] is string diagnostics)
        {
            await TestContext.Out.WriteLineAsync("corpus-worker-failure: " + diagnostics);
            throw;
        }

        Assert.That(result.Failures, Is.Empty, string.Join(Environment.NewLine, result.Failures));

        var document = await LoadSharedCorpusAsync();
        var syntheticCases = CorpusCatalog.CreateSyntheticCases();
        var supportedOpenSource = document.Methods.Count(static method => method.Support == CorpusSupport.Supported);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Passed, Is.True);
            Assert.That(result.CaseCount, Is.EqualTo(syntheticCases.Length + document.Methods.Length));
            Assert.That(result.BaseCaseCount, Is.EqualTo(CorpusCatalog.Seeds.Length + document.Methods.Length));
            Assert.That(result.OpenSourceMethodCount, Is.EqualTo(document.Methods.Length));
            Assert.That(result.SupportedOpenSourceMethodCount, Is.EqualTo(supportedOpenSource));
            Assert.That(result.OpenSourceFileCount, Is.EqualTo(OpenSourceCorpusCatalog.CountSourceFiles(document.Methods)));
            Assert.That(result.SyntheticSeedCount, Is.EqualTo(28));
            Assert.That(
                result.SupportedCaseCount,
                Is.EqualTo(syntheticCases.Count(static item => item.Support == CorpusSupport.Supported) + supportedOpenSource)
            );
            Assert.That(result.IntentionallyUnsupportedCaseCount, Is.EqualTo(result.CaseCount - result.SupportedCaseCount));
            Assert.That(
                result.OpenSourceCoverage,
                Is.EqualTo(
                    document.Sources.Select(source =>
                    {
                        var methods = document.Methods.Where(method => method.SourceId == source.Id).ToImmutableArray();
                        return new CorpusSourceCoverage(
                            source.Id,
                            methods.Length,
                            methods.Count(static method => method.Support == CorpusSupport.Supported),
                            methods.Count(static method => method.ExpectedVerdict == CorpusVerdict.Proven),
                            methods.Count(static method => method.ExpectedVerdict == CorpusVerdict.Refuted),
                            methods.Count(static method => method.ExpectedVerdict is CorpusVerdict.Unknown or CorpusVerdict.SilentUnknown)
                        );
                    })
                )
            );
            Assert.That(result.SupportedUnknownCount, Is.Zero);
            Assert.That(result.UnknownCount, Is.EqualTo(422));
            Assert.That(result.SilentUnknownCount, Is.Zero);
            Assert.That(result.TotalUnknownCount, Is.EqualTo(422));
            Assert.That(
                ImmutableDictionaryCapture.Create(result.UnknownReasons, static item => item.Reason, static item => item.Count),
                Is.EquivalentTo(
                    ImmutableDictionaryCapture.Create(
                        ImmutableArray.Create(
                            new KeyValuePair<string, int>("SP0002", 342),
                            new KeyValuePair<string, int>("SP0016", 18),
                            new KeyValuePair<string, int>("SP0045", 9),
                            new KeyValuePair<string, int>("SP0046", 9),
                            new KeyValuePair<string, int>("SP0047", 44)
                        ),
                        static pair => pair.Key,
                        static pair => pair.Value,
                        StringComparer.Ordinal
                    )
                )
            );
            Assert.That(result.UnknownRate, Is.EqualTo(result.UnknownCount / (double)result.CaseCount));
            Assert.That(result.SilentUnknownRate, Is.EqualTo(result.SilentUnknownCount / (double)result.CaseCount));
            Assert.That(result.TotalUnknownRate, Is.EqualTo(result.TotalUnknownCount / (double)result.CaseCount));
            Assert.That(result.CacheReplayCount, Is.GreaterThan(0));
            Assert.That(result.FreshReplayCount, Is.GreaterThan(0));
        }
    }

    [Test]
    public void SupportedUnknownFailsIndependentlyOfExpectedVerdict()
    {
        var item = new CorpusCase(
            "explicit-supported",
            "explicit-supported",
            CorpusVariant.Baseline,
            "effects",
            CorpusVerdict.Unknown,
            CorpusSupport.Supported,
            "public static int Value() => 1;"
        );
        var failures = CorpusGate.ValidateSupportedOutcomes([item], [(item.Id, CorpusVerdict.Unknown)]);

        Assert.That(
            failures,
            Is.EqualTo([
                "1 supported corpus cases produced Unknown; supported cases " + "must have an accountable Proven or Refuted result.",
            ])
        );
    }

    [Test]
    public void AlphaRenameDoesNotEmitDuplicateEffectSources()
    {
        var cases = CorpusCatalog.CreateSyntheticCases();

        Assert.That(cases.Any(item => item.SeedId.StartsWith('E') && item.Variant == CorpusVariant.AlphaRenameContractFormals), Is.False);
        Assert.That(cases.Any(item => item.SeedId == "C07" && item.Variant == CorpusVariant.AlphaRenameContractFormals), Is.True);
    }

    [Test]
    public async Task MetamorphicVariantsMustRetainSeedOutcomeAndDiagnosticClasses()
    {
        var catalog = CorpusCatalog.CreateSyntheticCases();
        var baseline = catalog.Single(static item => item.Id == "C02.baseline") with { Id = "seed.baseline", SeedId = "seed" };
        var renamed = catalog.Single(static item => item.Id == "C02.rename") with { Id = "seed.rename", SeedId = "seed" };
        var temporary = catalog.Single(static item => item.Id == "C01.temporary") with { Id = "seed.temporary", SeedId = "seed" };
        var trivia = catalog.Single(static item => item.Id == "E02.trivia") with { Id = "seed.trivia", SeedId = "seed" };
        var cases = ImmutableArray.Create(baseline, renamed, temporary, trivia);
        var observations = ImmutableArray.CreateBuilder<CorpusObservation>(cases.Length);
        foreach (var item in cases)
        {
            observations.Add(await CorpusGate.ObserveCaseAsync(item, TestContext.CurrentContext.CancellationToken));
        }
        var failures = CorpusGate.ValidateMetamorphicConsistency(cases, observations.MoveToImmutable());

        Assert.That(
            failures,
            Is.EqualTo([
                "Metamorphic variant seed.trivia changed semantic outcome " + "from Refuted to Unknown relative to seed.baseline.",
                "Metamorphic variant seed.trivia changed diagnostic classes "
                    + "from [SP0027@Warning] to [SP0002@Warning] relative to "
                    + "seed.baseline.",
                "Metamorphic variant seed.temporary changed semantic outcome " + "from Refuted to Unknown relative to seed.baseline.",
                "Metamorphic variant seed.temporary changed diagnostic classes " + "from [SP0027@Warning] to [] relative to seed.baseline.",
            ])
        );
    }

    [Test]
    public async Task SnapshotCapturesSemanticOutcomeAndCanonicalDiagnostics()
    {
        var root = RepositoryLayout.FindRoot();
        var lines = (
            await File.ReadAllLinesAsync(
                Path.Combine(root, "tests/SharpProof.Gates", "Corpus", "expected.canonical.snapshot"),
                TestContext.CurrentContext.CancellationToken
            )
        ).ToImmutableArray();
        var refuted = lines.Single(static line => line.StartsWith("C02.baseline|", StringComparison.Ordinal));
        var refutedParts = refuted.Split('|').ToImmutableArray();
        var diagnosticParts = refutedParts[3].Split('@').ToImmutableArray();
        var message = Encoding.UTF8.GetString(Convert.FromBase64String(diagnosticParts[3]));
        var unsupportedInitialization = lines
            .Single(static line => line.StartsWith("OSS0139.baseline|", StringComparison.Ordinal))
            .Split('|')
            .ToImmutableArray();
        var openSource = lines
            .Single(static line => line.StartsWith("OSS0003.baseline|", StringComparison.Ordinal))
            .Split('|')
            .ToImmutableArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(refutedParts, Has.Length.EqualTo(4));
            Assert.That(refutedParts[1], Is.EqualTo("Refuted"));
            Assert.That(refutedParts[2], Is.EqualTo("Refuted"));
            Assert.That(diagnosticParts, Has.Length.EqualTo(4));
            Assert.That(diagnosticParts[0], Is.EqualTo("SP0027"));
            Assert.That(diagnosticParts[1], Is.EqualTo("Warning"));
            Assert.That(diagnosticParts[2], Does.StartWith("input.cs:"));
            Assert.That(message, Is.EqualTo("Call to 'Positive' violates precondition 'value > 0'"));
            Assert.That(unsupportedInitialization[1], Is.EqualTo("Unknown"));
            Assert.That(unsupportedInitialization[2], Is.EqualTo("Unknown"));
            Assert.That(unsupportedInitialization[3], Does.StartWith("SP0002@Warning@"));
            Assert.That(openSource, Has.Length.EqualTo(4));
            Assert.That(openSource[1], Is.EqualTo("Unknown"));
            Assert.That(openSource[2], Is.EqualTo("Unknown"));
            Assert.That(openSource[3], Does.StartWith("SP0002@Warning@"));
        }
    }
}

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class IndependentPinnedRequiresCensusTests
{
    private sealed record Row(
        string Owner,
        string Callee,
        int ClauseOrdinal,
        int CallStart,
        int CallLength,
        int ClauseStart,
        int ClauseLength
    )
    {
        public string Owner { get; init; } = Owner ?? throw new System.ArgumentNullException(nameof(Owner));
        public string Callee { get; init; } = Callee ?? throw new System.ArgumentNullException(nameof(Callee));
    }

    private static ImmutableArray<Row> Census(
        Microsoft.CodeAnalysis.CSharp.CSharpCompilation compilation,
        out int declarations,
        out int declaredRequires
    )
    {
        ArgumentNullException.ThrowIfNull(compilation);
        CompilationAssert.NoErrors(compilation);
        var api = compilation.GetTypeByMetadataName("SharpProof.Attributes.Contract")!;
        Assert.That(api, Is.Not.Null);
        Assert.That(api.Locations.Any(static location => location.IsInSource), Is.False);
        Assert.That(api.ContainingAssembly.Identity.Name, Is.EqualTo(typeof(SharpProof.Attributes.Contract).Assembly.GetName().Name));
        var clauses = ImmutableDictionary.CreateBuilder<
            IMethodSymbol,
            ImmutableArray<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>.Builder
        >(SymbolEqualityComparer.Default);
        var calls = ImmutableArray.CreateBuilder<(
            IMethodSymbol Owner,
            IMethodSymbol Target,
            Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax Syntax
        )>();
        declarations = 0;
        foreach (var tree in compilation.SyntaxTrees)
        {
            var model = compilation.GetSemanticModel(tree);
            var root = tree.GetRoot();
            declarations += root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>().Count();
            foreach (var invocation in root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>())
            {
                if (Microsoft.CodeAnalysis.CSharp.CSharpExtensions.GetSymbolInfo(model, invocation).Symbol is not IMethodSymbol target)
                {
                    continue;
                }
                if (model.GetEnclosingSymbol(invocation.SpanStart) is not IMethodSymbol owner)
                {
                    continue;
                }
                if (SymbolEqualityComparer.Default.Equals(target.ContainingType, api))
                {
                    if (target.Name == "Requires")
                    {
                        Assert.That(
                            target.IsStatic
                                && target.ReturnsVoid
                                && target.Arity == 0
                                && target.Parameters.Length == 1
                                && target.Parameters[0].Type.SpecialType == SpecialType.System_Boolean,
                            Is.True
                        );
                        if (!clauses.TryGetValue(owner.OriginalDefinition, out var owned))
                        {
                            clauses.Add(
                                owner.OriginalDefinition,
                                owned = ImmutableArray.CreateBuilder<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>()
                            );
                        }
                        owned.Add(invocation);
                    }
                    continue;
                }
                calls.Add((owner, target.OriginalDefinition, invocation));
            }
        }
        declaredRequires = clauses.Values.Sum(static owned => owned.Count);
        var rows = ImmutableArray.CreateBuilder<Row>();
        foreach (var call in calls)
        {
            if (!clauses.TryGetValue(call.Target, out var required))
            {
                continue;
            }
            var ordinal = 0;
            foreach (var clause in required.OrderBy(static clause => clause.SpanStart))
            {
                rows.Add(
                    new(
                        call.Owner.GetDocumentationCommentId()!,
                        call.Target.GetDocumentationCommentId()!,
                        ordinal++,
                        call.Syntax.SpanStart,
                        call.Syntax.Span.Length,
                        clause.SpanStart,
                        clause.Span.Length
                    )
                );
            }
        }
        return rows.ToImmutable();
    }

    [Test]
    public async Task AllPinnedSourcesHaveAnIndependentDirectRequiresCensus()
    {
        var root = RepositoryLayout.FindRoot();
        var synthetic = CorpusCatalog.CreateSyntheticCases();

        Assert.That(synthetic, Has.Length.EqualTo(262));

        var declarations = 0;
        var obligations = 0;
        var contractIds = ImmutableHashSet.CreateBuilder<string>(StringComparer.Ordinal);
        foreach (var item in synthetic)
        {
            var compilation = AnalyzerGateHost.CreateCompilation(item.Source, "Independent_" + item.SeedId);
            var rows = Census(compilation, out var count, out var clauseDeclarations);
            declarations += count;
            Assert.That(clauseDeclarations, Is.EqualTo(item.Mode == "contracts" ? 1 : 0), item.Id);
            Assert.That(rows, Has.Length.EqualTo(item.Mode == "contracts" ? 1 : 0), item.Id);
            if (item.Mode != "contracts")
            {
                continue;
            }
            Assert.That(contractIds.Add(item.Id), Is.True);
            obligations += rows.Length;
            var row = rows.Single();
            Assert.That(row.ClauseOrdinal, Is.Zero, item.Id);
            var tree = compilation.SyntaxTrees.Single();
            var model = compilation.GetSemanticModel(tree);
            var syntax = (await tree.GetRootAsync())
                .DescendantNodes()
                .OfType<Microsoft.CodeAnalysis.CSharp.Syntax.InvocationExpressionSyntax>()
                .Single(invocation => invocation.SpanStart == row.CallStart && invocation.Span.Length == row.CallLength);
            var owner = (IMethodSymbol)model.GetEnclosingSymbol(syntax.SpanStart)!;
            Assert.That(
                owner.IsStatic && owner.MethodKind == MethodKind.Ordinary && owner.DeclaredAccessibility == Accessibility.Public,
                Is.True,
                item.Id
            );
            Assert.That(
                syntax
                    .Ancestors()
                    .Any(static node =>
                        node
                            is Microsoft.CodeAnalysis.CSharp.Syntax.LocalFunctionStatementSyntax
                                or Microsoft.CodeAnalysis.CSharp.Syntax.AnonymousFunctionExpressionSyntax
                    ),
                Is.False,
                item.Id
            );
            var existing = CorpusGate.CensusContractCalls(compilation);
            Assert.That(existing.PublicOwners, Is.EqualTo(1), item.Id);
            Assert.That(existing.PotentialCalls, Is.EqualTo(rows.Length), item.Id);
            Assert.That(existing.BoundRequires, Is.EqualTo(rows.Length), item.Id);
            Assert.That(existing.Complete && existing.Unpublished && existing.ManifestUnchanged, Is.True, item.Id);
            Assert.That(existing.Failures, Is.Empty, item.Id);
        }

        Assert.That(obligations, Is.EqualTo(100));

        var snapshot = (
            await File.ReadAllLinesAsync(Path.Combine(root, "tests/SharpProof.Gates", "Corpus", "expected.canonical.snapshot"), TestContext.CurrentContext.CancellationToken)
        ).ToImmutableArray();
        var pinnedContractIds = snapshot
            .Where(static line => line.StartsWith('C') && line.Contains('|', StringComparison.Ordinal))
            .Select(static line => line.Split('|')[0])
            .ToImmutableArray();

        Assert.That(contractIds, Is.EquivalentTo(pinnedContractIds));

        var document = await OpenSourceCorpusCatalog.LoadAsync(root, TestContext.CurrentContext.CancellationToken);

        Assert.That(document.Methods, Has.Length.EqualTo(500));

        var probes = OpenSourceCorpusRunner.PrepareExceptionProbes(document, TestContext.CurrentContext.CancellationToken, purity: true);

        Assert.That(probes, Has.Length.EqualTo(document.Sources.Length));

        var ossRows = ImmutableArray<Row>.Empty;
        var ossDeclarations = 0;
        var ossTrees = 0;
        foreach (var (oss, _) in probes)
        {
            ossRows = ossRows.AddRange(Census(oss, out var declared, out var ossDeclaredRequires));
            Assert.That(ossDeclaredRequires, Is.Zero);
            ossDeclarations += declared;
            ossTrees += oss.SyntaxTrees.Length;
        }

        Assert.That(ossRows, Is.Empty);
        await TestContext.Out.WriteLineAsync(
            $"independent-census synthetic={synthetic.Length} methodDeclarations={declarations} requiresObligations={obligations} "
                + $"ossSelected={document.Methods.Length} ossTrees={ossTrees} ossMethodDeclarations={ossDeclarations} ossRequiresObligations={ossRows.Length}"
        );
    }
}
