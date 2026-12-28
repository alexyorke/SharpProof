using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.VisualBasic;
using NUnit.Framework;
using SharpProof.Compiler.Semantics;
using SharpProof.CompilerCollector;
using SharpProof.Frontend;
using SharpProof.Ir;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class VisualBasicContractCollectionTests
{
    private static VisualBasicCompilation Create(string body, string members = "")
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(members);
        var source = """
            Option Strict On
            Imports SharpProof.Attributes
            Public Class Subject
                Public Shared Function Identity(value As Integer) As Integer
            """ + "\n" + body + "\nReturn value\nEnd Function\n" + members + "\nEnd Class";
        var compilation = VisualBasicCompilation.Create("VisualBasicContracts",
            [VisualBasicSyntaxTree.ParseText(source, path: "/workspace/Subject.vb", encoding: System.Text.Encoding.UTF8)],
            TestMetadataReferences.WithSharpProof, new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var errors = compilation.GetDiagnostics(TestContext.CurrentContext.CancellationToken)
            .Where(diagnostic => diagnostic.Severity == DiagnosticSeverity.Error);
        Assert.That(errors, Is.Empty);
        return compilation;
    }

    [Test]
    public void CaseInsensitiveClausesBindToTheDeclaredMethodAndGraph()
    {
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var compilation = Create("contract.requires(value >= 0)\nCall Contract.ensures(contract.result(Of Integer)() >= 0)");
        var method = compilation.GetTypeByMetadataName("Subject")!.GetMembers("Identity").OfType<IMethodSymbol>().Single();
        var result = new ClaimManifestBuilder(compilation, WorkerFeatureSet.All, cancellation).Build();
        var target = result.Targets[method];
        Assert.That(target.Entry.Assumptions.Single().Kind, Is.EqualTo(WorkerAssumptionKind.Precondition));
        Assert.That(target.Claims.Single().Placement, Is.EqualTo(ContractClausePlacement.ValidPrologue));
        var context = new TotalLoweringContext(new IrFactory(), method);
        var binding = new TotalContractBinder(compilation, context.Factory).BindTotal(context, cancellation);
        Assert.That(binding.Failure, Is.EqualTo(ContractBindingFailure.None));
        Assert.That(binding.Clauses, Has.Length.EqualTo(2));
        var graph = SourceBodyGraphs.CreateGraph(target.Declaration!, method, target.SemanticModel!, cancellation);
        Assert.That(graph, Is.Not.Null);
        var lowering = RoslynProgramLowering.LowerCandidate(graph!, context);
        Assert.That(lowering.IsExact, Is.True, string.Join(", ", lowering.Abstentions));
    }

    [TestCase("Dim x = value\nContract.Ensures(True)", "Late")]
    [TestCase("If value > 0 Then Contract.Ensures(True)", "Conditional")]
    public void InvalidPlacementDoesNotBecomeAnEntryClause(string body, string placement)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(placement);
        var compilation = Create(body);
        var result = new ClaimManifestBuilder(compilation, WorkerFeatureSet.All, TestContext.CurrentContext.CancellationToken).Build();
        Assert.That(result.Targets.Values.Single().Claims.Single().Placement.ToString(), Is.EqualTo(placement));
    }

    [TestCase("Dim a(10) As Integer", 11, "Proven")]
    [TestCase("Dim a(10) As Integer", 10, "Refuted")]
    [TestCase("Dim a As Integer() = New Integer(10) {}", 10, "Refuted")]
    public async Task InclusiveBoundsAreChargedToTheNativeResourceClaim(string declaration, int maximum, string expected)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(expected);
        var ct = TestContext.CurrentContext.CancellationToken;
        var compilation = Create("", $"""
            <ResourceUpperBound(ResourceMetric.AllocatedElements, {maximum})>
            Public Shared Sub Allocate()
                {declaration}
            End Sub
            """);
        var discovery = new ClaimManifestBuilder(compilation, WorkerFeatureSet.All, ct).Build();
        var method = discovery.Targets.Values.Single(target => target.Method.Name == "Allocate");
        var preparation = new CompilerCallableLowerer(compilation).Prepare(method, ct);
        Assert.That(preparation.ResourceProgram, Is.Not.Null, preparation.ResourceUnknownReason);
        var artifact = CompilerManifestArtifactProducer.Create(compilation, "/workspace", "net10.0", WorkerFeatureSet.All,
            discovery, WorkerBudgets.DefaultMaximumExpressionDepth, ct);
        using var project = new ShadowTestProject(artifact, cacheEnabled: false);
        var response = await WorkerHost.VerifyAsync(project.Request, ct, project.Snapshot);
        var result = response.ClaimResults.Single();
        Assert.That(result.Outcome.ToString(), Is.EqualTo(expected), result.ResourceBound?.UnknownReason ?? result.Reason.ToString());
        if (expected == "Refuted")
        { Assert.That(result.ResourceBound!.ObservedLowerBound, Is.EqualTo("11")); }
    }

    [Test]
    public void CSharpConsumerObservesTheProvedVisualBasicArrayLength()
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var producer = Create("", """
            Public Shared Function Allocate() As Integer()
                Dim a(10) As Integer
                Return a
            End Function
            """);
        using var producerImage = new MemoryStream();
        var emitted = producer.Emit(producerImage, cancellationToken: ct);
        Assert.That(emitted.Success, Is.True, string.Join("\n", emitted.Diagnostics));
        var reference = MetadataReference.CreateFromImage(producerImage.ToArray());
        var consumer = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create("CSharpConsumer",
            [Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
                "public static class Reader { public static int Read() => Subject.Allocate().Length; }", cancellationToken: ct)],
            [.. TestMetadataReferences.WithSharpProof, reference],
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var consumerImage = new MemoryStream();
        var result = consumer.Emit(consumerImage, cancellationToken: ct);
        Assert.That(result.Success, Is.True, string.Join("\n", result.Diagnostics));
        var runtime = new System.Runtime.Loader.AssemblyLoadContext("VisualBasicArray", isCollectible: true);
        try
        {
            producerImage.Position = 0;
            consumerImage.Position = 0;
            runtime.LoadFromStream(producerImage);
            var reader = runtime.LoadFromStream(consumerImage).GetType("Reader")!;
            Assert.That(reader.GetMethod("Read")!.Invoke(null, null), Is.EqualTo(11));
        }
        finally
        { runtime.Unload(); }
    }

    [TestCase(">= 0", "Proven")]
    [TestCase("> 0", "Refuted")]
    public async Task CapturedVisualBasicContractIsDecidedByWorker(string comparison, string outcome)
    {
        ArgumentNullException.ThrowIfNull(comparison);
        ArgumentNullException.ThrowIfNull(outcome);
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var compilation = Create("Contract.Requires(value >= 0)\nContract.Ensures(Contract.Result(Of Integer)() " + comparison + ")");
        var artifact = CompilerManifestArtifactProducer.Create(compilation, "/workspace", "net10.0", WorkerFeatureSet.All,
            new ClaimManifestBuilder(compilation, WorkerFeatureSet.All, cancellation).Build(),
            WorkerBudgets.DefaultMaximumExpressionDepth, cancellation);
        using var project = new ShadowTestProject(artifact, cacheEnabled: false);
        var response = await WorkerHost.VerifyAsync(project.Request, cancellation, project.Snapshot);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var result = response.ClaimResults.Single();
        Assert.That(result.Outcome.ToString(), Is.EqualTo(outcome), result.Reason.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task SharedInitializationIsPartOfTheExceptionObligation(bool throwsOnEntry)
    {
        var ct = TestContext.CurrentContext.CancellationToken;
        var initializer = throwsOnEntry ? "Shared Sub New()\nThrow New System.Exception()\nEnd Sub\n" : "";
        var compilation = Create("", initializer + """
            <DoesNotThrow>
            Public Shared Function Read() As Integer
                Return 1
            End Function
            """);
        var gap = EntryInitialization.FindEffectGap(compilation, compilation.GetTypeByMetadataName("Subject")!, ct);
        Assert.That(gap, Is.EqualTo(throwsOnEntry ? EntryInitializationGap.TypeInitializer : EntryInitializationGap.None));
        var discovery = new ClaimManifestBuilder(compilation, WorkerFeatureSet.All, ct).Build();
        var artifact = CompilerManifestArtifactProducer.Create(compilation, "/workspace", "net10.0", WorkerFeatureSet.All,
            discovery, WorkerBudgets.DefaultMaximumExpressionDepth, ct);
        using var project = new ShadowTestProject(artifact, cacheEnabled: false);
        var response = await WorkerHost.VerifyAsync(project.Request, ct, project.Snapshot);
        var result = response.ClaimResults.Single();
        Assert.That(result.Outcome, Is.EqualTo(throwsOnEntry ? WorkerClaimOutcome.Unknown : WorkerClaimOutcome.Proven),
            result.Reason.ToString());
    }

    [TestCase("1", "Proven")]
    [TestCase("-1", "Refuted")]
    public async Task ContractFreeCallerMustMeetTheVisualBasicCalleePrecondition(string argument, string outcome)
    {
        ArgumentNullException.ThrowIfNull(argument);
        ArgumentNullException.ThrowIfNull(outcome);
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var compilation = Create("Contract.Requires(value >= 0)",
            "Public Shared Function CallSite() As Integer\nReturn iDeNtItY(" + argument + ")\nEnd Function");
        var discovery = new ClaimManifestBuilder(compilation, WorkerFeatureSet.All, cancellation).Build();
        Assert.That(discovery.ContractCallers.Single().Method.Name, Is.EqualTo("CallSite"));
        Assert.That(discovery.PreconditionCallSites, Has.Length.EqualTo(1));
        var artifact = CompilerManifestArtifactProducer.Create(compilation, "/workspace", "net10.0", WorkerFeatureSet.All,
            discovery, WorkerBudgets.DefaultMaximumExpressionDepth, cancellation);
        Assert.That(artifact.Manifest.Claims.Single().Kind, Is.EqualTo(WorkerClaimKind.CallPrecondition));
        using var project = new ShadowTestProject(artifact, cacheEnabled: false);
        var response = await WorkerHost.VerifyAsync(project.Request, cancellation, project.Snapshot);
        var result = response.ClaimResults.Single();
        Assert.That(result.Outcome.ToString(), Is.EqualTo(outcome), result.Reason.ToString());
    }
}
