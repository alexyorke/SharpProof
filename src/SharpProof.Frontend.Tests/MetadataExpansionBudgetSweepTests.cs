using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class MetadataExpansionBudgetSweepTests
{
    // Expanding another assembly's body stops wherever the work runs out: at
    // its shape, at each block, at each fault and at each precondition.
    [Test]
    public async Task AnExpandedBodyWithAFaultAndPreconditionsIsExactOnlyWithAllItsWork()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var library = CSharpCompilation.Create(
            "Library",
            [
                CSharpSyntaxTree.ParseText(
                    "public static class Library { public static int Half(int value, int by) => 0; }",
                    cancellationToken: token
                ),
            ],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var image = new MemoryStream();

        Assert.That(library.Emit(image, cancellationToken: token).Success, Is.True);

        var tree = CSharpSyntaxTree.ParseText(
            "public static class Subject { public static int Target(int a, int b) { return Library.Half(a, b); } }",
            path: "subject.cs",
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "Subject",
            [tree],
            TestMetadataReferences.Platform.Append(MetadataReference.CreateFromImage(image.ToArray())),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var syntax = (await tree.GetRootAsync(token)).DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var symbol = model.GetDeclaredSymbol(syntax, token)!;
        var graph = ControlFlowGraph.Create(syntax, model, token)!;
        var limits = 0;
        var exact = false;
        for (var available = 0; available <= RoslynTotalProgramLowerer.MaximumRegionSteps; available++)
        {
            var context = new TotalLoweringContext(new IrFactory(), symbol);
            var session = TotalSourceCallSession.CreatePrepared(
                compilation,
                static _ => true,
                static (method, _) =>
                    method.ContainingType.Name != "Library"
                        ? null
                        : new TotalIlBody(
                            method,
                            new string('0', 64),
                            "library",
                            [],
                            true,
                            2,
                            [new(0, "Ldarg", 0), new(1, "Ldarg", 1), new(2, "Div", 0), new(3, "Ret", 0)]
                        ),
                token,
                prepareMetadata: (frame, _) =>
                {
                    var holds = frame.Factory.Boolean(true);
                    var site = frame.Factory.CreateOperation("clause");
                    var digest = new string('a', 64);
                    var metadata = new TotalMetadataImage(frame.Target, new string('0', 64), "library", string.Empty, []);
                    var evidence = new TotalIlClosedAttribute(1, 0, 1, 1, 1, 1, "attribute", "constructor", "kind", [], [], 0, 0);
                    frame.MetadataCallPreconditions = [new(holds, holds, site, metadata, evidence, digest)];
                    return true;
                }
            );
            Assert.That(session.Spend(RoslynTotalProgramLowerer.MaximumRegionSteps - available), Is.True);
            var lowered = new RoslynTotalProgramLowerer(context, token, session).Lower(graph);
            if (!lowered.IsExact)
            {
                if (lowered.ConstructionLimitExceeded)
                {
                    limits++;
                }
                continue;
            }
            Assert.That(lowered.CallPreconditions, Has.Count.EqualTo(1));
            exact = true;
            break;
        }

        Assert.That(exact, Is.True);
        Assert.That(
            limits,
            Is.InRange(1, RoslynTotalProgramLowerer.MaximumRegionSteps - 1),
            "some allowance is exact and smaller ones run out"
        );
    }
}
