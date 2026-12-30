using System.Collections.Immutable;
using System.Text;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;
using NUnit.Framework;
using SharpProof.Attributes;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class CompilerTotalCallRetirementTests
{
    private static readonly CSharpCompilation ClosedFormsCompilation = CreateCompilation(
        """
        using SharpProof.Attributes;

        internal static class Outer<T> {
            internal static class Inner {
                internal static int F(int value) => value;
            }
        }

        internal static class Subject {
            internal static int VerifyInt(int value) {
                Contract.Ensures(Contract.Result<int>() == value);
                return Outer<int>.Inner.F(value);
            }

            internal static int VerifyLong(int value) {
                Contract.Ensures(Contract.Result<int>() == value);
                return Outer<long>.Inner.F(value);
            }
        }
        """
    );

    [Test]
    public async Task ClosedGenericSourceFramesRemainIndependent()
    {
        var targets = new ClaimManifestBuilder(ClosedFormsCompilation).Build().Targets.Values.ToImmutableArray();

        Assert.That(targets, Has.Length.EqualTo(2));
        foreach (var target in targets)
        {
            var preparation = new CompilerCallableLowerer(ClosedFormsCompilation).Prepare(
                target,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            );
            await AssertProvesAsync(preparation);
        }
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public async Task ElidedAndEmittedContractsDoNotRequireRelationalSummaries(bool emitted, bool resultPlaceholder)
    {
        var source = $$"""
            using SharpProof.Attributes;
            internal static class Subject {
                private static int Read(int value) {
                    Contract.Requires(value >= 0);
                    Contract.Ensures({{(resultPlaceholder ? "Contract.Result<int>() == value" : "value >= 0")}});
                    Contract.Assume(value >= 0);
                    return value;
                }
                internal static int Verify(int value) {
                    Contract.Requires(value >= 0);
                    Contract.Ensures(Contract.Result<int>() == value);
                    return Read(value);
                }
            }
            """;
        var parse = new CSharpParseOptions(LanguageVersion.CSharp12, preprocessorSymbols: emitted ? ["SHARPPROOF_CONTRACTS"] : []);
        var compilation = CSharpCompilation.Create(
            "TotalContractCallTests",
            [CSharpSyntaxTree.ParseText(source, parse, "Subject.cs")],
            TestMetadataReferences.WithSharpProof,
            TestCompilation.CreateOptions(OutputKind.DynamicallyLinkedLibrary, NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        var target = new ClaimManifestBuilder(compilation).Build().Targets.Values.Single(target => target.Method.Name == "Verify");
        var preparation = new CompilerCallableLowerer(compilation).Prepare(
            target,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        await AssertProvesAsync(preparation, emitted && resultPlaceholder ? WorkerClaimOutcome.Unknown : WorkerClaimOutcome.Proven);
    }

    [Test]
    public async Task DeepSourceExpansionCannotProveFromAnApproximation()
    {
        var methods = string.Join(
            Environment.NewLine,
            Enumerable
                .Range(0, 65)
                .Select(index =>
                    index == 64
                        ? $"private static int Dependency{index}(int value) => value;"
                        : $"private static int Dependency{index}(int value) => Dependency{index + 1}(value);"
                )
        );
        var compilation = CreateCompilation(
            $$"""
            using SharpProof.Attributes;
            internal static class Subject {
                {{methods}}
                internal static int Verify(int value) {
                    Contract.Ensures(Contract.Result<int>() == value);
                    return Dependency0(value);
                }
            }
            """
        );
        var target = new ClaimManifestBuilder(compilation).Build().Targets.Values.Single();
        var preparation = new CompilerCallableLowerer(compilation).Prepare(
            target,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var resultBuilder = ImmutableArray.CreateBuilder<WorkerClaimResult>();
        await TotalCallableVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            check =>
            {
                ArgumentNullException.ThrowIfNull(check);
                resultBuilder.Add(CallableClaimResultAssembler.FromTotal(preparation, check));
            },
            TestContext.CurrentContext.CancellationToken
        );
        var results = resultBuilder.ToImmutable();
        if (results.Length == 0)
        {
            Assert.That(preparation.Total, Is.Null, "Published nothing despite an admitted Total body.");
        }

        Assert.That(results.All(result => result.Outcome != WorkerClaimOutcome.Proven), Is.True);
    }

    // Windows and Alpine give compiler threads 1.5 MB of stack, and running out ends the process.
    [TestCase("=> Dependency{0}(value);")]
    [TestCase("{{ var kept = value; if (value < 0) {{ kept = -1; }} return System.Math.Max(kept, Dependency{0}(kept)); }}")]
    public void DeepSourceExpansionFitsTheStackOfACompilerThread(string body)
    {
        const int depth = 200;
        var methods = string.Join(
            Environment.NewLine,
            Enumerable
                .Range(0, depth)
                .Select(index =>
                    $"private static int Dependency{index}(int value) "
                    + string.Format(System.Globalization.CultureInfo.InvariantCulture, body, index + 1)
                )
        );
        var compilation = CreateCompilation(
            $$"""
            using SharpProof.Attributes;
            internal static class Subject {
                {{methods}}
                private static int Dependency{{depth}}(int value) => value;
                internal static int Verify(int value) {
                    Contract.Ensures(Contract.Result<int>() == value);
                    return Dependency0(value);
                }
            }
            """
        );
        var target = new ClaimManifestBuilder(compilation).Build().Targets.Values.Single();
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        CompilerCallablePreparation? preparation = null;
        var thread = new Thread(
            () => preparation = new CompilerCallableLowerer(compilation).Prepare(target, cancellationToken: cancellationToken),
            maxStackSize: 1536 * 1024
        );
        thread.Start();
        thread.Join();
        Assert.That(preparation, Is.Not.Null);
    }

    private static async Task AssertProvesAsync(
        CompilerCallablePreparation preparation,
        WorkerClaimOutcome expected = WorkerClaimOutcome.Proven
    )
    {
        ArgumentNullException.ThrowIfNull(preparation);
        Assert.That(preparation.Total, Is.Not.Null);
        var resultBuilder = ImmutableDictionary.CreateBuilder<string, WorkerClaimResult>(StringComparer.Ordinal);
        await TotalCallableVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            check =>
            {
                ArgumentNullException.ThrowIfNull(check);
                resultBuilder[check.ClaimId] = CallableClaimResultAssembler.FromTotal(preparation, check);
            },
            TestContext.CurrentContext.CancellationToken
        );
        var results = resultBuilder.ToImmutable();
        Assert.That(results, Has.Count.EqualTo(1));
        Assert.That(results.Values.Single().Outcome, Is.EqualTo(expected), results.Values.Single().Reason.ToString());
    }

    [Test]
    public async Task DuplicateImplementationReferenceUsesTotalIlEvidence()
    {
        using var temporary = new TempDirectory("SharpProof.CompilerRelationalSummaryProvider-duplicate-");
        var implementationPath = Path.Combine(temporary.FullName, "Lib.dll");
        var duplicatePath = Path.Combine(temporary.FullName, "Lib-copy.dll");
        var implementation = TestCompilation.Create(
            "DuplicateImplementationIlLibrary",
            """
            public static class Lib
            {
                public static int Identity(int value) => value;
            }
            """,
            includeSharpProofReference: false
        );
        using (var stream = new FileStream(implementationPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            var emit = implementation.Emit(stream);
            Assert.That(
                emit.Success,
                Is.True,
                string.Join(Environment.NewLine, emit.Diagnostics.Select(static diagnostic => diagnostic.ToString()))
            );
        }
        File.Copy(implementationPath, duplicatePath);
        var firstReference = MetadataReference.CreateFromFile(implementationPath, new MetadataReferenceProperties(aliases: ["first"]));
        var secondReference = MetadataReference.CreateFromFile(duplicatePath, new MetadataReferenceProperties(aliases: ["second"]));

        var compilation = CreateCompilationWithReferences(
            """
            #undef SHARPPROOF_CONTRACTS
            extern alias first;
            extern alias second;
            using SharpProof.Attributes;

            public static class Subject
            {
                public static int Verify(int value)
                {
                    Contract.Ensures(Contract.Result<int>() == value);
                    return first::Lib.Identity(value);
                }
                public static int VerifySecond(int value)
                {
                    Contract.Ensures(Contract.Result<int>() == value);
                    return second::Lib.Identity(value);
                }
            }
            """,
            Path.Combine(temporary.FullName, "Subject.cs"),
            [firstReference, secondReference]
        );
        var method = await GetCallAsync(compilation, "Verify", "Identity");
        var resolution = new CompilerMetadataResolution.MetadataResolutionContext(compilation);
        for (var lookup = 0; lookup < 2; lookup++)
        {
            Assert.That(
                resolution.TryFindReference(
                    method.ContainingAssembly.Identity,
                    method.ContainingModule.Name,
                    TestContext.CurrentContext.CancellationToken,
                    out _,
                    out _,
                    out var selectedPath
                ),
                Is.True
            );
            Assert.That(ImmutableArray.Create(implementationPath, duplicatePath), Does.Contain(selectedPath));
        }
        var discovery = new ClaimManifestBuilder(compilation).Build();

        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            temporary.FullName,
            "net8.0",
            WorkerFeatureSet.All,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );

        var decoded = CompilerManifestArtifactJson.DecodeCallables(
            artifact,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(decoded, Has.Length.EqualTo(2));
        foreach (var preparation in decoded)
        {
            Assert.That(preparation.Total, Is.Not.Null);
            await AssertProvesAsync(preparation);
        }
    }

    private static async Task<IMethodSymbol> GetCallAsync(CSharpCompilation compilation, string callerName, string calledMethodName)
    {
        ArgumentNullException.ThrowIfNull(calledMethodName);
        ArgumentNullException.ThrowIfNull(callerName);
        ArgumentNullException.ThrowIfNull(compilation);
        var tree = compilation.SyntaxTrees.Single();
        var declaration = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == callerName);
        var syntax = declaration
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single(invocation => invocation.Expression.ToString().EndsWith(calledMethodName, StringComparison.Ordinal));
        var model = SharpProof.Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, tree);
        return ((IInvocationOperation)model.GetOperation(syntax)!).TargetMethod;
    }

    private static CSharpCompilation CreateCompilation(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return TestCompilation.CreateExact("CompilerRelationalSummaryProviderTests", [("Subject.cs", source)]);
    }

    private static CSharpCompilation CreateCompilationWithReferences(
        string source,
        string sourcePath,
        ImmutableArray<MetadataReference> additionalReferences
    )
    {
        if (additionalReferences.IsDefault)
        {
            throw new ArgumentNullException(nameof(additionalReferences));
        }
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(sourcePath);
        var compilation = CSharpCompilation.Create(
            "CompilerRelationalSummaryProviderTests",
            [
                CSharpSyntaxTree.ParseText(
                    SourceText.From(source, Encoding.UTF8, SourceHashAlgorithm.Sha256),
                    new CSharpParseOptions(LanguageVersion.CSharp12, preprocessorSymbols: [Contract.ConditionalSymbol]),
                    sourcePath
                ),
            ],
            TestMetadataReferences.WithSharpProof.AddRange(additionalReferences),
            TestCompilation.CreateOptions(OutputKind.DynamicallyLinkedLibrary, NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        return compilation;
    }
}
