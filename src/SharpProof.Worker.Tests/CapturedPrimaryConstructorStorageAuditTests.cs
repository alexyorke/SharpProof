using System.Collections.Immutable;
using System.Globalization;
using System.Reflection;
using System.Reflection.Emit;
using System.Reflection.Metadata;
using System.Reflection.Metadata.Ecma335;
using System.Reflection.PortableExecutable;
using System.Runtime.Loader;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Attributes;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;
using Program = SharpProof.Worker.Launcher.Program;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class CapturedPrimaryConstructorStorageAuditTests
{
    private static readonly ImmutableDictionary<ushort, OpCode> s_opCodes = typeof(OpCodes)
        .GetFields(BindingFlags.Public | BindingFlags.Static)
        .Where(field => field.FieldType == typeof(OpCode))
        .Select(field => (OpCode)field.GetValue(null)!)
        .ToImmutableDictionary(opcode => unchecked((ushort)opcode.Value));

    private static readonly ImmutableArray<Case> s_cases =
    [
        new(
            "captured-simple-assignment",
            "using SharpProof.Attributes; public sealed class Counter(int value) { [EnforcePure] public void Reset() { value = 0; } public int Peek() => value; }",
            "Reset",
            0,
            WorkerClaimOutcome.Unknown
        ),
        new(
            "captured-compound-assignment",
            "using SharpProof.Attributes; public sealed class Counter(int value) { [EnforcePure] public void Reset() { value += 1; } public int Peek() => value; }",
            "Reset",
            2,
            WorkerClaimOutcome.Unknown
        ),
        new(
            "captured-increment",
            "using SharpProof.Attributes; public sealed class Counter(int value) { [EnforcePure] public void Reset() { value++; } public int Peek() => value; }",
            "Reset",
            2,
            WorkerClaimOutcome.Unknown
        ),
        new(
            "captured-read-control",
            "using SharpProof.Attributes; public sealed class Counter(int value) { [EnforcePure] public int Read() => value; }",
            "Read",
            1,
            WorkerClaimOutcome.Proven
        ),
        new(
            "owned-method-parameter-control",
            "using SharpProof.Attributes; public sealed class Counter { [EnforcePure] public void Reset(int value) { value = 0; } }",
            "Reset",
            1,
            WorkerClaimOutcome.Proven
        ),
        new(
            "explicit-instance-field-control",
            "using SharpProof.Attributes; public sealed class Counter { private int _value; [EnforcePure] public void Reset() { _value = 0; } public int Peek() => _value; }",
            "Reset",
            0,
            WorkerClaimOutcome.Refuted
        ),
    ];

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(5)]
    public async Task StorageOwnershipPreservesCollectorPublicationAndNativePurity(int caseIndex)
    {
        var subject = s_cases[caseIndex];
        var repository = Environment.GetEnvironmentVariable("SHARPPROOF_REPO_ROOT") ?? TestContext.CurrentContext.WorkDirectory;
        var evidence = Path.Combine(
            repository,
            "artifacts",
            "correctness",
            "captured-primary-constructor-storage-audit",
            subject.Name + "-" + Guid.NewGuid().ToString("N")
        );
        Directory.CreateDirectory(evidence);
        var sourcePath = Path.Combine(evidence, "Subject.cs");
        await File.WriteAllTextAsync(sourcePath, subject.Source, new UTF8Encoding(false), TestContext.CurrentContext.CancellationToken);
        var sourceHash = Hash(Encoding.UTF8.GetBytes(subject.Source));
        var parseOptions = new CSharpParseOptions(LanguageVersion.Preview, preprocessorSymbols: []);
        var tree = CSharpSyntaxTree.ParseText(subject.Source, parseOptions, sourcePath, Encoding.UTF8);
        var compilation = CSharpCompilation.Create(
            "CapturedStorage_" + Guid.NewGuid().ToString("N"),
            [tree],
            TestMetadataReferences.WithSharpProof,
            new CSharpCompilationOptions(
                OutputKind.DynamicallyLinkedLibrary,
                optimizationLevel: OptimizationLevel.Release,
                nullableContextOptions: NullableContextOptions.Enable
            )
        );
        var compilerDiagnostics = compilation.GetDiagnostics();
        using var image = new MemoryStream();
        var emission = compilation.Emit(image);
        await SaveAsync(
            evidence,
            "compilation.json",
            new
            {
                subject.Name,
                SourceSha256 = sourceHash,
                Compiler = typeof(CSharpCompilation).Assembly.FullName,
                CompilerMvid = typeof(CSharpCompilation).Module.ModuleVersionId,
                Language = parseOptions.LanguageVersion.ToString(),
                Symbols = parseOptions.PreprocessorSymbolNames.ToImmutableArray(),
                Optimization = compilation.Options.OptimizationLevel.ToString(),
                Diagnostics = compilerDiagnostics.Select(DiagnosticObservation).ToImmutableArray(),
                EmissionDiagnostics = emission.Diagnostics.Select(DiagnosticObservation).ToImmutableArray(),
                emission.Success,
            }
        );

        Assert.That(sourceHash, Does.Match("^[0-9A-Fa-f]{64}$"));
        Assert.That(parseOptions.PreprocessorSymbolNames, Is.Empty);
        Assert.That(compilerDiagnostics.Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        Assert.That(emission.Success, Is.True, string.Join("\n", emission.Diagnostics));

        var bytes = ImmutableArray.Create<byte>(image.GetBuffer().AsSpan(0, checked((int)image.Length)));
        await File.WriteAllBytesAsync(Path.Combine(evidence, "Subject.dll"), bytes.AsMemory(), TestContext.CurrentContext.CancellationToken);

        var syntax = (await tree.GetRootAsync())
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == subject.Method);
        var model = compilation.GetSemanticModel(tree);
        var target = (IMethodSymbol)model.GetDeclaredSymbol(syntax)!;
        var operation = model.GetOperation(syntax)!;
        var operations = Walk(operation).ToImmutableArray();
        var parameters = operations.OfType<IParameterReferenceOperation>().ToImmutableArray();
        var canonicalAttribute = compilation.GetTypeByMetadataName("SharpProof.Attributes.EnforcePureAttribute")!;
        var attribute = target.GetAttributes().Single();
        var attributeSyntax = (AttributeSyntax)(await attribute.ApplicationSyntaxReference!.GetSyntaxAsync());
        var callableId = DocumentationCommentId.CreateDeclarationId(target)!;
        await SaveAsync(
            evidence,
            "symbol-ownership.json",
            new
            {
                SourceSha256 = sourceHash,
                CallableId = callableId,
                Method = target.ToDisplayString(),
                Kind = target.MethodKind.ToString(),
                target.IsStatic,
                target.ReturnsVoid,
                DeclaredParameterCount = target.Parameters.Length,
                MethodSpan = new { syntax.Span.Start, syntax.Span.Length },
                AttributeSpan = new { attributeSyntax.Span.Start, attributeSyntax.Span.Length },
                AttributeType = attribute.AttributeClass!.ToDisplayString(),
                AttributeAssembly = attribute.AttributeClass.ContainingAssembly.Identity.ToString(),
                CanonicalAttributeBinding = SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, canonicalAttribute),
                ParameterReferences = parameters
                    .Select(reference => new
                    {
                        reference.Parameter.Name,
                        Owner = reference.Parameter.ContainingSymbol.ToDisplayString(),
                        OwnerKind = ((IMethodSymbol)reference.Parameter.ContainingSymbol).MethodKind.ToString(),
                        OwnedByTarget = SymbolEqualityComparer.Default.Equals(reference.Parameter.ContainingSymbol, target),
                        Span = new { reference.Syntax.Span.Start, reference.Syntax.Span.Length },
                    })
                    .ToImmutableArray(),
                StorageOperations = operations
                    .Where(item => item is ISimpleAssignmentOperation or ICompoundAssignmentOperation or IIncrementOrDecrementOperation)
                    .Select(item => item.Kind.ToString())
                    .ToImmutableArray(),
            }
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(target.MethodKind, Is.EqualTo(MethodKind.Ordinary));
            Assert.That(target.IsStatic, Is.False);
            Assert.That(target.Parameters, Has.Length.EqualTo(caseIndex == 4 ? 1 : 0));
            Assert.That(SymbolEqualityComparer.Default.Equals(attribute.AttributeClass, canonicalAttribute), Is.True);
            Assert.That(
                canonicalAttribute.ContainingAssembly.Identity.Name,
                Is.EqualTo(typeof(EnforcePureAttribute).Assembly.GetName().Name)
            );
            Assert.That(SymbolEqualityComparer.Default.Equals(canonicalAttribute.ContainingAssembly, compilation.Assembly), Is.False);
            Assert.That(attributeSyntax.SyntaxTree, Is.SameAs(tree));
            Assert.That(attributeSyntax.Name.ToString(), Is.EqualTo("EnforcePure"));
            Assert.That(parameters, Has.Length.EqualTo(caseIndex == 5 ? 0 : 1));
            if (caseIndex < 4)
            {
                Assert.That(((IMethodSymbol)parameters.Single().Parameter.ContainingSymbol).MethodKind, Is.EqualTo(MethodKind.Constructor));
                Assert.That(SymbolEqualityComparer.Default.Equals(parameters.Single().Parameter.ContainingSymbol, target), Is.False);
            }
            else if (caseIndex == 4)
            {
                Assert.That(SymbolEqualityComparer.Default.Equals(parameters.Single().Parameter.ContainingSymbol, target), Is.True);
                Assert.That(SymbolEqualityComparer.Default.Equals(parameters.Single().Parameter, target.Parameters.Single()), Is.True);
            }
            if (caseIndex is 0 or 4 or 5)
            {
                Assert.That(operations.OfType<ISimpleAssignmentOperation>(), Has.Exactly(1).Items);
            }
            else if (caseIndex == 1)
            {
                Assert.That(operations.OfType<ICompoundAssignmentOperation>(), Has.Exactly(1).Items);
            }
            else if (caseIndex == 2)
            {
                Assert.That(operations.OfType<IIncrementOrDecrementOperation>(), Has.Exactly(1).Items);
            }
        }

        var runtime = ObserveRuntime(bytes, subject.Method, caseIndex);
        await SaveAsync(
            evidence,
            "runtime-observations.json",
            new
            {
                subject.Name,
                SourceSha256 = sourceHash,
                PeSha256 = Hash(bytes.AsSpan()),
                SameReleaseCompilation = true,
                TypedCalls = caseIndex == 4 ? "Closed Action<int>; caller scalar stays unchanged"
                : caseIndex == 3 ? "Closed Func<int> Read"
                : "Closed Action Reset and closed Func<int> Peek",
                ExplicitFieldSeed = caseIndex == 5 ? "Seed only this test-owned private field before typed Reset/Peek calls" : null,
                Observation = runtime,
            }
        );
        QualifyRuntime(runtime, caseIndex, subject.After);

        var manifestPath = Path.Combine(evidence, "public-compiler-manifest.json");

        Assert.That(File.Exists(manifestPath), Is.False);

        ImmutableArray<(string Key, string Value)> optionEntries =
        [
            ("build_property._SharpProofCompilerManifestPath", manifestPath),
            ("build_property._SharpProofCompilationTargetFramework", "net9.0"),
            ("build_property._SharpProofProjectDirectory", evidence),
            (
                "build_property.SharpProofVerifyMaximumExpressionDepth",
                WorkerBudgets.DefaultMaximumExpressionDepth.ToString(CultureInfo.InvariantCulture)
            ),
            ("build_property.SharpProofProfile", "advisory"),
            ("build_property.SharpProofFeatures", "all"),
            ("build_property.SharpProofVerifyPolicy", "advisory"),
            ("build_property.SharpProofAssumptionPolicy", "allow"),
        ];
        var optionsBuilder = ImmutableDictionary.CreateBuilder<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var (key, value) in optionEntries)
        {
            optionsBuilder[key] = value;
        }
        var options = optionsBuilder.ToImmutable();
        await SaveOptionsAsync(evidence, optionEntries);
        var analyzerOptions = new AnalyzerOptions([], new OptionsProvider(options));
        var collectorDiagnostics = await compilation
            .WithAnalyzers([new FinalCompilationCollectorAnalyzer()], analyzerOptions)
            .GetAnalyzerDiagnosticsAsync();
        var outputExists = File.Exists(manifestPath);
        await SaveAsync(
            evidence,
            "collector-observations.json",
            new
            {
                subject.Name,
                SourceSha256 = sourceHash,
                PeSha256 = Hash(bytes.AsSpan()),
                CallableId = callableId,
                FreshRequestedPath = manifestPath,
                OutputExists = outputExists,
                Diagnostics = collectorDiagnostics.Select(DiagnosticObservation).ToImmutableArray(),
                InfrastructureFailures = collectorDiagnostics
                    .Where(diagnostic => diagnostic.Id == "SP0049")
                    .Select(DiagnosticObservation)
                    .ToImmutableArray(),
                DownstreamStarted = outputExists,
            }
        );
        if (!outputExists)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(collectorDiagnostics, Is.Empty, "The public collector must not crash on valid constructor-owned storage.");
                Assert.That(
                    outputExists,
                    Is.True,
                    "A fresh public compiler artifact must be published for the same selected purity claim."
                );
            }
            return;
        }

        var artifact = CompilerManifestArtifactJson.Deserialize(
            await File.ReadAllTextAsync(manifestPath, TestContext.CurrentContext.CancellationToken),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        using var project = await ShadowTestProject.CreateAsync(artifact, cacheEnabled: false);
        artifact = project.Artifact;
        var artifactBytes = Encoding
            .UTF8.GetBytes(
                CompilerManifestArtifactJson.SerializeProducerValidated(
                    artifact,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            )
            .ToImmutableArray();
        await File.WriteAllBytesAsync(Path.Combine(evidence, "worker-compiler-artifact.json"), artifactBytes.AsMemory(), TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(evidence, "worker-request.json"), WorkerProtocolJson.SerializeRequest(project.Request), TestContext.CurrentContext.CancellationToken);
        var preparation = project.Snapshot.Callables.Single(item => item.Entry.CallableId == callableId);
        var native = await NativeEffectSiteVerifier.VerifyPurityAsync(
            preparation,
            project.Request.Budgets,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        using var worker = SharpProofWorker.Create(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        await File.WriteAllTextAsync(Path.Combine(evidence, "worker-response.json"), WorkerProtocolJson.SerializeResponse(response), TestContext.CurrentContext.CancellationToken);
        var validation = WorkerProtocolJson.ValidateForRequest(
            response,
            WorkerProtocolJson.ComputeRequestHash(project.Request),
            await Program.ComputeExpectedInputHashAsync(project.Request, artifactBytes, TestContext.CurrentContext.CancellationToken),
            artifact.Manifest,
            project.Request,
            await Program.ExpectedVersionsAsync(TestContext.CurrentContext.CancellationToken)
        );
        var nativeWrites = preparation
            .Total?.Program.Blocks.SelectMany(block => block.Instructions)
            .OfType<IrWriteInstruction>()
            .Where(write => write.Operation == native.WriteWitness)
            .ToImmutableArray()
            ?? [];
        await SaveAsync(
            evidence,
            "native-observations.json",
            new
            {
                subject.Name,
                SourceSha256 = sourceHash,
                PeSha256 = Hash(bytes.AsSpan()),
                CallableId = callableId,
                ArtifactSha256 = Hash(artifactBytes.AsSpan()),
                project.Request.CompilerManifest.Sha256,
                ArtifactDigest = project.Bind().ArtifactDigest,
                CacheEnabled = project.Request.Cache.Enabled,
                project.Request.Budgets,
                HasTotal = preparation.Total != null,
                BodyAbstraction = preparation.Total?.IsBodyAbstraction,
                EffectsCompleteAtEntry = preparation.Total?.EffectsCompleteAtEntry,
                NativeOutcome = native.Outcome?.GetType().Name ?? "Unknown",
                NativeReason = native.Reason.ToString(),
                native.QueryCompleted,
                native.HasFeasibleEntryWitness,
                NativeWriteWitness = native.WriteWitness?.ToString(),
                NativeWriteInstructions = nativeWrites
                    .Select(write => new
                    {
                        Operation = write.Operation.ToString(),
                        Region = write.Region.ToString(),
                        write.IsFieldStore,
                        write.IsStore,
                        Receiver = write.Target?.ToString(),
                        Field = write.Field?.ToString(),
                        Value = write.Value?.ToString(),
                    })
                    .ToImmutableArray(),
                NativeEntryModel = native
                    .EntryModel.Select(pair => new { Variable = pair.Key.ToString(), Value = pair.Value.ToString() })
                    .ToImmutableArray(),
                ProtocolValid = validation.IsValid,
                ProtocolErrors = validation.Errors,
                RunStatus = response.RunStatus.ToString(),
                FailureReason = response.FailureReason.ToString(),
                response.Errors,
                CallableResults = response
                    .CallableResults.Select(item => new
                    {
                        item.CallableId,
                        Coverage = item.Coverage.ToString(),
                        Reason = item.Reason.ToString(),
                    })
                    .ToImmutableArray(),
                Claims = response
                    .ClaimResults.Select(item => new
                    {
                        item.ClaimId,
                        Outcome = item.Outcome.ToString(),
                        Reason = item.Reason.ToString(),
                        Certainty = item.EffectCertainty.ToString(),
                        Vacuity = item.Vacuity.ToString(),
                        item.EffectWitness,
                    })
                    .ToImmutableArray(),
                ExpectedOutcome = subject.Outcome.ToString(),
            }
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(collectorDiagnostics, Is.Empty);
            Assert.That(Hash(artifactBytes.AsSpan()), Is.EqualTo(project.Request.CompilerManifest.Sha256));
            Assert.That(Hash(artifactBytes.AsSpan()), Is.EqualTo(project.Bind().ArtifactDigest));
            Assert.That(project.Request.Cache.Enabled, Is.False);
            Assert.That(JsonSerializer.Serialize(project.Request.Budgets), Is.EqualTo(JsonSerializer.Serialize(new WorkerBudgets())));
            Assert.That(validation.IsValid, Is.True, JsonSerializer.Serialize(validation.Errors));
            Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
            Assert.That(response.FailureReason, Is.EqualTo(WorkerRunFailureReason.None));
            Assert.That(response.Errors, Is.Empty);
            Assert.That(artifact.Manifest.Claims, Has.Length.EqualTo(1));
            Assert.That(artifact.Manifest.Claims.Single().CallableId, Is.EqualTo(callableId));
            Assert.That(artifact.Manifest.Claims.Single().Kind, Is.EqualTo(WorkerClaimKind.Effect));
            Assert.That(artifact.Manifest.Claims.Single().EffectContractKind, Is.EqualTo(WorkerEffectContractKind.EnforcePure));
            Assert.That(artifact.Manifest.Claims.Single().Location.Path, Is.EqualTo(sourcePath));
            Assert.That(artifact.Manifest.Claims.Single().Location.Start, Is.EqualTo(attributeSyntax.Span.Start));
            Assert.That(artifact.Manifest.Claims.Single().Location.Length, Is.EqualTo(attributeSyntax.Span.Length));
            Assert.That(response.ClaimResults, Has.Length.EqualTo(1));
            Assert.That(response.CallableResults, Has.Length.EqualTo(1));
        }

        var claim = response.ClaimResults.Single();
        var callable = response.CallableResults.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(claim.ClaimId, Is.EqualTo(artifact.Manifest.Claims.Single().ClaimId));
            Assert.That(callable.CallableId, Is.EqualTo(callableId));
            Assert.That(claim.Vacuity, Is.EqualTo(WorkerVacuityKind.None));
            Assert.That(claim.Outcome, Is.EqualTo(subject.Outcome));
            if (subject.Outcome == WorkerClaimOutcome.Unknown)
            {
                Assert.That(
                    preparation.Total == null || preparation.Total.IsBodyAbstraction || !preparation.Total.EffectsCompleteAtEntry,
                    Is.True
                );
                Assert.That(native.Outcome, Is.Null);
                Assert.That(native.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
                Assert.That(claim.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
                Assert.That(claim.EffectCertainty, Is.EqualTo(WorkerEffectEvidenceCertainty.Unavailable));
                Assert.That(claim.EffectWitness, Is.Null);
                Assert.That(native.WriteWitness, Is.Null);
                Assert.That(callable.Coverage, Is.EqualTo(WorkerCallableCoverage.Incomplete));
                Assert.That(callable.Reason, Is.EqualTo(WorkerCallableCoverageReason.SemanticUnknown));
            }
            else
            {
                Assert.That(preparation.Total, Is.Not.Null);
                Assert.That(preparation.Total!.IsBodyAbstraction, Is.False);
                Assert.That(preparation.Total.EffectsCompleteAtEntry, Is.True);
                Assert.That(native.HasFeasibleEntryWitness, Is.True);
                Assert.That(native.Reason, Is.EqualTo(WorkerClaimReason.None));
                Assert.That(claim.Reason, Is.EqualTo(WorkerClaimReason.None));
                Assert.That(callable.Coverage, Is.EqualTo(WorkerCallableCoverage.Complete));
                if (subject.Outcome == WorkerClaimOutcome.Proven)
                {
                    Assert.That(native.Outcome, Is.TypeOf<ProvenOutcome>());
                    Assert.That(native.WriteWitness, Is.Null);
                    Assert.That(claim.EffectWitness, Is.Null);
                    Assert.That(claim.EffectCertainty, Is.EqualTo(WorkerEffectEvidenceCertainty.CompleteMayEffectSummary));
                }
                else
                {
                    Assert.That(native.Outcome, Is.TypeOf<RefutedOutcome>());
                    Assert.That(native.WriteWitness, Is.Not.Null);
                    Assert.That(claim.EffectCertainty, Is.EqualTo(WorkerEffectEvidenceCertainty.DefiniteViolation));
                    Assert.That(claim.EffectWitness, Is.Not.Null);
                    Assert.That(claim.EffectWitness!.Kind, Is.EqualTo("nonlocal-write"));
                    Assert.That(claim.EffectWitness.Effects, Is.EqualTo(WorkerEffectSet.WritesReceiverState));
                    Assert.That(claim.EffectWitness.Location.Path, Is.EqualTo(sourcePath));
                    Assert.That(
                        subject.Source.Substring(claim.EffectWitness.Location.Start, claim.EffectWitness.Location.Length),
                        Is.EqualTo("_value = 0")
                    );
                    Assert.That(nativeWrites, Has.Length.EqualTo(1));
                    var write = nativeWrites.Single();
                    Assert.That(write.Region, Is.EqualTo(IrWriteRegion.Field));
                    Assert.That(write.IsFieldStore, Is.True);
                    Assert.That(write.IsStore, Is.True);
                    Assert.That(write.Target, Is.Not.Null);
                    Assert.That(write.Field, Is.Not.Null);
                    Assert.That(write.Value, Is.Not.Null);
                }
            }
        }
    }

    private static RuntimeObservation ObserveRuntime(ImmutableArray<byte> bytes, string methodName, int caseIndex)
    {
        if (bytes.IsDefault)
        {
            throw new System.ArgumentException("Array must be initialized.", nameof(bytes));
        }
        ArgumentNullException.ThrowIfNull(methodName);
        using var stream = new MemoryStream(bytes.ToArray(), writable: false);
        var context = new AssemblyLoadContext("CapturedStorage_" + Guid.NewGuid().ToString("N"), isCollectible: true);
        try
        {
            var type = context.LoadFromStream(stream).GetType("Counter")!;
            var constructor = type.GetConstructors(BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly).Single();
            var instance = constructor.Invoke(caseIndex < 4 ? [1] : []);
            var method = type.GetMethod(methodName, BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;
            var fields = type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Instance | BindingFlags.DeclaredOnly)
                .ToImmutableArray();
            if (caseIndex == 5)
            {
                fields.Single().SetValue(instance, 1);
            }
            Delegate execute;
            int before;
            int after;
            int? returned = null;
            IlObservation? readIl = null;
            if (caseIndex == 4)
            {
                var reset = method.CreateDelegate<Action<int>>(instance);
                execute = reset;
                const int callerValue = 1;
                before = callerValue;
                reset(callerValue);
                after = callerValue;
            }
            else if (caseIndex == 3)
            {
                var read = method.CreateDelegate<Func<int>>(instance);
                execute = read;
                before = read();
                returned = read();
                after = read();
            }
            else
            {
                var peekMethod = type.GetMethod("Peek", BindingFlags.Public | BindingFlags.Instance | BindingFlags.DeclaredOnly)!;
                var peek = peekMethod.CreateDelegate<Func<int>>(instance);
                var reset = method.CreateDelegate<Action>(instance);
                execute = reset;
                readIl = DecodeIl(peekMethod, bytes);
                before = peek();
                reset();
                after = peek();
            }
            using var pe = new PEReader(bytes);
            var metadata = pe.GetMetadataReader();
            var field = fields.SingleOrDefault();
            return new(
                before,
                after,
                returned,
                type.Module.ModuleVersionId,
                metadata.GetGuid(metadata.GetModuleDefinition().Mvid),
                type.TypeInitializer != null,
                type.GetFields(BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.Static | BindingFlags.DeclaredOnly).Length,
                fields.Length,
                field?.Name,
                field?.MetadataToken,
                field?.IsInitOnly,
                field == null
                    ? null
                    : Convert.ToHexStringLower(
                        metadata.GetBlobBytes(
                            metadata.GetFieldDefinition(MetadataTokens.FieldDefinitionHandle(field.MetadataToken & 0x00ffffff)).Signature
                        )
                    ),
                field?.FieldType.FullName,
                field?.DeclaringType == type,
                method.MetadataToken,
                execute.Method.MetadataToken,
                execute.Method.Module.ModuleVersionId,
                ReferenceEquals(execute.Target, instance),
                execute.Target?.GetType() == type,
                method.CustomAttributes.Count(attribute => attribute.AttributeType == typeof(EnforcePureAttribute)),
                constructor.GetParameters().Length,
                method.GetParameters().Length,
                DecodeIl(constructor, bytes),
                DecodeIl(method, bytes),
                readIl
            );
        }
        finally
        {
            context.Unload();
        }
    }

    private static void QualifyRuntime(RuntimeObservation observation, int caseIndex, int expectedAfter)
    {
        ArgumentNullException.ThrowIfNull(observation);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(observation.Before, Is.EqualTo(1));
            Assert.That(observation.After, Is.EqualTo(expectedAfter));
            Assert.That(observation.LoadedMvid, Is.EqualTo(observation.PeMvid));
            Assert.That(observation.DelegateMvid, Is.EqualTo(observation.PeMvid));
            Assert.That(observation.MethodToken, Is.EqualTo(observation.DelegateMethodToken));
            Assert.That(observation.DelegateTargetIsInstance, Is.True);
            Assert.That(observation.DelegateTargetTypeMatches, Is.True);
            Assert.That(observation.EnforcePureAttributeCount, Is.EqualTo(1));
            Assert.That(observation.HasTypeInitializer, Is.False);
            Assert.That(observation.StaticFieldCount, Is.Zero);
            Assert.That(observation.ConstructorParameterCount, Is.EqualTo(caseIndex < 4 ? 1 : 0));
            Assert.That(observation.MethodParameterCount, Is.EqualTo(caseIndex == 4 ? 1 : 0));
            Assert.That(observation.InstanceFieldCount, Is.EqualTo(caseIndex == 4 ? 0 : 1));
            if (caseIndex == 4)
            {
                Assert.That(observation.Target.Instructions.Where(instruction => instruction.FieldToken != null), Is.Empty);
            }
            else
            {
                Assert.That(observation.FieldType, Is.EqualTo(typeof(int).FullName));
                Assert.That(observation.FieldSignature, Is.EqualTo("0608"));
                Assert.That(observation.FieldOwnerMatches, Is.True);
                var reads = (caseIndex == 3 ? observation.Target : observation.Peek!).Instructions.Where(instruction =>
                    instruction.OpCode == "ldfld"
                );
                Assert.That(reads.Single().FieldToken, Is.EqualTo(observation.FieldToken));
                if (caseIndex < 4)
                {
                    var stores = observation.Constructor.Instructions.Where(instruction => instruction.OpCode == "stfld");
                    Assert.That(stores.Single().FieldToken, Is.EqualTo(observation.FieldToken));
                }
                if (caseIndex == 3)
                {
                    Assert.That(observation.Returned, Is.EqualTo(1));
                    Assert.That(observation.Target.Instructions.Where(instruction => instruction.OpCode == "stfld"), Is.Empty);
                }
                else
                {
                    var store = observation.Target.Instructions.Single(instruction => instruction.OpCode == "stfld");
                    Assert.That(store.FieldToken, Is.EqualTo(observation.FieldToken));
                    Assert.That(store.FieldMvid, Is.EqualTo(observation.PeMvid));
                    if (caseIndex is 1 or 2)
                    {
                        var read = observation.Target.Instructions.Single(instruction => instruction.OpCode == "ldfld");
                        var add = observation.Target.Instructions.Single(instruction => instruction.OpCode == "add");
                        Assert.That(read.FieldToken, Is.EqualTo(store.FieldToken));
                        Assert.That(read.Offset, Is.LessThan(add.Offset));
                        Assert.That(add.Offset, Is.LessThan(store.Offset));
                    }
                    if (caseIndex == 5)
                    {
                        Assert.That(observation.FieldName, Is.EqualTo("_value"));
                    }
                }
            }
        }
    }

    private static IlObservation DecodeIl(MethodBase method, ImmutableArray<byte> bytes)
    {
        if (bytes.IsDefault)
        {
            throw new System.ArgumentException("Array must be initialized.", nameof(bytes));
        }
        ArgumentNullException.ThrowIfNull(method);
        var body = method.GetMethodBody()!.GetILAsByteArray()!.ToImmutableArray();
        using var pe = new PEReader(bytes);
        var metadata = pe.GetMetadataReader();
        var definition = metadata.GetMethodDefinition(MetadataTokens.MethodDefinitionHandle(method.MetadataToken & 0x00ffffff));
        Assert.That(body, Is.EqualTo(pe.GetMethodBody(definition.RelativeVirtualAddress).GetILBytes()));
        var instructions = ImmutableArray.CreateBuilder<IlInstruction>();
        for (var offset = 0; offset < body.Length; )
        {
            var start = offset;
            ushort value = body[offset++];
            if (value == 0xfe)
            {
                value = (ushort)(0xfe00 | body[offset++]);
            }
            var opcode = s_opCodes[value];
            var size = opcode.OperandType switch
            {
                OperandType.InlineNone => 0,
                OperandType.ShortInlineI or OperandType.ShortInlineVar or OperandType.ShortInlineBrTarget => 1,
                OperandType.InlineVar => 2,
                OperandType.InlineI8 or OperandType.InlineR => 8,
                OperandType.InlineSwitch => 4 + 4 * BitConverter.ToInt32(body.AsSpan((offset)..)),
                _ => 4,
            };
            FieldInfo? field =
                opcode.OperandType == OperandType.InlineField
                    ? method.Module.ResolveField(BitConverter.ToInt32(body.AsSpan((offset)..)))
                    : null;
            instructions.Add(
                new(
                    start,
                    opcode.Name!,
                    Convert.ToHexStringLower(body.AsSpan(offset..(offset + size))),
                    field?.MetadataToken,
                    field?.Module.ModuleVersionId,
                    field?.DeclaringType?.FullName,
                    field?.Name
                )
            );
            offset += size;
        }
        return new(method.MetadataToken, Convert.ToHexStringLower(body.AsSpan()), instructions.ToImmutable());
    }

    private static IEnumerable<IOperation> Walk(IOperation operation)
    {
        ArgumentNullException.ThrowIfNull(operation);
        var pending = ImmutableStack<IOperation>.Empty.Push(operation);
        while (!pending.IsEmpty)
        {
            var current = pending.Peek();
            pending = pending.Pop();
            yield return current;
            foreach (var child in current.ChildOperations)
            {
                pending = pending.Push(child);
            }
        }
    }

    private static object DiagnosticObservation(Diagnostic diagnostic)
    {
        ArgumentNullException.ThrowIfNull(diagnostic);
        return new
        {
            diagnostic.Id,
            Severity = diagnostic.Severity.ToString(),
            Message = diagnostic.GetMessage(CultureInfo.InvariantCulture),
            LocationKind = diagnostic.Location.Kind.ToString(),
            Path = diagnostic.Location.SourceTree?.FilePath,
            Span = new { diagnostic.Location.SourceSpan.Start, diagnostic.Location.SourceSpan.Length },
        };
    }

    private static string Hash(ReadOnlySpan<byte> bytes)
    {
        return Convert.ToHexStringLower(SHA256.HashData(bytes));
    }

    private static async Task SaveAsync(string directory, string name, object value)
    {
        ArgumentNullException.ThrowIfNull(directory);
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(value);
        await File.WriteAllTextAsync(Path.Combine(directory, name), JsonSerializer.Serialize(value), TestContext.CurrentContext.CancellationToken);
    }

    private static async Task SaveOptionsAsync(string directory, ImmutableArray<(string Key, string Value)> entries)
    {
        ArgumentNullException.ThrowIfNull(directory);
        if (entries.IsDefault)
        {
            throw new System.ArgumentException("Array must be initialized.", nameof(entries));
        }
        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            foreach (var (key, value) in entries)
            {
                writer.WriteString(key, value);
            }
            writer.WriteEndObject();
        }
        await File.WriteAllBytesAsync(Path.Combine(directory, "collector-options.json"), stream.ToArray(), TestContext.CurrentContext.CancellationToken);
    }

    private sealed class OptionsProvider(ImmutableDictionary<string, string> values) : AnalyzerConfigOptionsProvider
    {
        private readonly AnalyzerConfigOptions _options = new DictionaryOptions(
            (values ?? throw new System.ArgumentNullException(nameof(values)))
        );
        public override AnalyzerConfigOptions GlobalOptions => _options;

        public override AnalyzerConfigOptions GetOptions(SyntaxTree tree)
        {
            ArgumentNullException.ThrowIfNull(tree);
            return _options;
        }

        public override AnalyzerConfigOptions GetOptions(AdditionalText textFile)
        {
            ArgumentNullException.ThrowIfNull(textFile);
            return _options;
        }
    }

    private sealed class DictionaryOptions(ImmutableDictionary<string, string> values) : AnalyzerConfigOptions
    {
        private readonly ImmutableDictionary<string, string> _guarded_values = values
            ?? throw new System.ArgumentNullException(nameof(values));

        public override bool TryGetValue(string key, out string value)
        {
            if (_guarded_values.TryGetValue(key, out var found))
            {
                value = found;
                return true;
            }
            value = string.Empty;
            return false;
        }
    }

    private sealed record Case(string Name, string Source, string Method, int After, WorkerClaimOutcome Outcome)
    {
        public string Name { get; init; } = Name ?? throw new System.ArgumentNullException(nameof(Name));
        public string Source { get; init; } = Source ?? throw new System.ArgumentNullException(nameof(Source));
        public string Method { get; init; } = Method ?? throw new System.ArgumentNullException(nameof(Method));
    }

    private sealed record IlInstruction(
        int Offset,
        string OpCode,
        string RawOperand,
        int? FieldToken,
        Guid? FieldMvid,
        string? FieldOwner,
        string? FieldName
    )
    {
        public string OpCode { get; init; } = OpCode ?? throw new System.ArgumentNullException(nameof(OpCode));
        public string RawOperand { get; init; } = RawOperand ?? throw new System.ArgumentNullException(nameof(RawOperand));
    }

    private sealed record IlObservation(int MethodToken, string Bytes, ImmutableArray<IlInstruction> Instructions)
    {
        public string Bytes { get; init; } = Bytes ?? throw new System.ArgumentNullException(nameof(Bytes));
        public ImmutableArray<IlInstruction> Instructions { get; init; } =
            Instructions.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(Instructions)) : Instructions;
    }

    private sealed record RuntimeObservation(
        int Before,
        int After,
        int? Returned,
        Guid LoadedMvid,
        Guid PeMvid,
        bool HasTypeInitializer,
        int StaticFieldCount,
        int InstanceFieldCount,
        string? FieldName,
        int? FieldToken,
        bool? FieldReadOnly,
        string? FieldSignature,
        string? FieldType,
        bool FieldOwnerMatches,
        int MethodToken,
        int DelegateMethodToken,
        Guid DelegateMvid,
        bool DelegateTargetIsInstance,
        bool DelegateTargetTypeMatches,
        int EnforcePureAttributeCount,
        int ConstructorParameterCount,
        int MethodParameterCount,
        IlObservation Constructor,
        IlObservation Target,
        IlObservation? Peek
    )
    {
        public IlObservation Constructor { get; init; } = Constructor ?? throw new System.ArgumentNullException(nameof(Constructor));
        public IlObservation Target { get; init; } = Target ?? throw new System.ArgumentNullException(nameof(Target));
    }

    [TestCase("public readonly struct RoPt { public readonly int X; } public sealed class Box(RoPt point) { [EnforcePure] public int M() => point.X; }", true)]
    [TestCase("public readonly struct RoPt { public readonly int X; } public readonly struct Box(RoPt point) { [EnforcePure] public int M() => point.X; }", true)]
    [TestCase("public sealed class Box(System.Guid id) { [EnforcePure] public System.Guid M() => id; }", true)]
    [TestCase("public struct Pt { public int X; } public readonly struct Box(Pt point) { [EnforcePure] public int M() => point.X; }", true)]
    [TestCase("public struct Pt { public int X; } public sealed class Box(Pt point) { [EnforcePure] public void M() { point.X = 0; } }", false)]
    [TestCase("public struct Pt { public int X; } public sealed class Box(Pt point) { [EnforcePure] public void M() { point.X++; } }", false)]
    [TestCase("public struct Pt { public int X; public void Inc() { X++; } } public sealed class Box(Pt point) { [EnforcePure] public void M() { point.Inc(); } }", false)]
    [TestCase("public struct Pt { public int X; } public sealed class Box(Pt point) { [EnforcePure] public void M() { point = default; } }", false)]
    [TestCase("public readonly struct RoPt { public readonly int X; } public sealed class Box(RoPt point) { public int M() { Contract.Ensures(Contract.Result<int>() == 0); return point.X; } }", false)]
    [TestCase("public sealed class Dep { public int Value; } public readonly struct Wrap { public readonly Dep Dep; } public sealed class Box(Wrap wrap) { [EnforcePure] public void M() { wrap.Dep.Value = 1; } }", false)]
    public async Task StructPrimaryConstructorParameterSoundness(string source, bool expectProven)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var project = await ShadowTestProject.CreateAsync("using SharpProof.Attributes;\n" + source + "\n");
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("Box.M", StringComparison.Ordinal)
            && item.Kind is WorkerClaimKind.Postcondition or WorkerClaimKind.Effect
        );
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
        Assert.That(result.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(expectProven), $"{result.Outcome}: {result.Reason}");
    }
}
