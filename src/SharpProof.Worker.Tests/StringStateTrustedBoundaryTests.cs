using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A reviewed boundary that declares it writes argument state can rewrite the characters of a non-interned string it
// receives. Equality with a literal read before and after that call must not be proven equal to the value read before.
[TestFixture]
internal sealed class StringStateTrustedBoundaryTests
{
    private static string WriterSource(bool throws)
    {
        var effects = throws ? " | SharpProofEffect.Throws | SharpProofEffect.Allocates" : "";
        var exit = throws ? "throw new System.InvalidOperationException();" : "return true;";
        return $$"""
            using SharpProof.Attributes;
            public static class Boundary {
                [SharpProofTrusted("Reviewed argument state boundary.")]
                [EffectContract(SharpProofEffect.WritesArgumentState{{effects}}, Complete = true, PreconditionFree = true)]
                public static bool Mutate(string value) {
                    ref char first = ref System.Runtime.CompilerServices.Unsafe.AsRef(in System.Runtime.InteropServices.MemoryMarshal.GetReference(System.MemoryExtensions.AsSpan(value)));
                    first = 'X';
                    {{exit}}
                }
            }
            """;
    }

    [TestCase(false, "Boundary.Mutate(value); return (value == \"abc\") == before;")]
    [TestCase(false, "bool after; try { Boundary.Mutate(value); } finally { after = value == \"abc\"; } return after == before;")]
    [TestCase(true, "try { Boundary.Mutate(value); return true; } catch (System.Exception) { return (value == \"abc\") == before; }")]
    public async Task ContentEqualityAcrossTrustedWriterIsNotProven(bool throws, string read)
    {
        ArgumentNullException.ThrowIfNull(read);

        using var directory = new TempDirectory("sharpproof-string-writer");
        var external = TestCompilation.Create("StringWriter", WriterSource(throws));
        var path = Path.Combine(directory.FullName, "StringWriter.dll");

        Assert.That(external.Emit(path).Success, Is.True);

        // The declared effect is realizable: the boundary really rewrites a non-interned string's characters.
        var runtime = System.Reflection.Assembly.Load(await File.ReadAllBytesAsync(path));
        var text = new string(['a', 'b', 'c']);

        Assert.That(text == "abc", Is.True);

        var mutate = runtime.GetType("Boundary")!.GetMethod("Mutate")!.CreateDelegate<Func<string, bool>>();
        if (throws)
        {
            Assert.Throws<InvalidOperationException>((Action)(() => mutate(text)));
        }
        else
        {
            Assert.That(mutate(text), Is.True);
        }

        Assert.That(text == "abc", Is.False, "The declared writer must change the string for the claim to be unsound.");

        var body = "bool before = value == \"abc\"; " + read;
        var source =
            "using SharpProof.Attributes; public static class Subject { public static bool Target(string value) { "
            + "Contract.Ensures(Contract.Result<bool>()); "
            + body
            + " } }";
        var compilation = CSharpCompilation.Create(
            "StringStateTrustedCaller",
            [CSharpSyntaxTree.ParseText(source, (CSharpParseOptions)external.SyntaxTrees.Single().Options, "Subject.cs")],
            external.References.Append(MetadataReference.CreateFromFile(path)),
            external.Options
        );
        TestCompilation.AssertNoErrors(compilation);
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net9.0",
            WorkerFeatureSet.All,
            new ClaimManifestBuilder(compilation).Build(),
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
        using var project = await ShadowTestProject.CreateAsync(artifact);
        var preparation = project.Snapshot.Callables.Single();

        Assert.That(preparation.Total, Is.Not.Null, preparation.FailureReason.ToString());

        var candidate = PassiveCallableArtifactAdapter.Enroll(preparation)!;
        var call = candidate.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>().Single();
        var description = candidate.Factory.GetString(candidate.Factory.GetOperationInfo(call.Operation).Description!.Value);

        Assert.That(description, Does.StartWith("opaque-call:"));

        var effects = int.Parse(description.Split(':')[1], System.Globalization.CultureInfo.InvariantCulture);

        Assert.That(effects & 4, Is.EqualTo(4), "The call must carry the Writes effect.");

        if (throws)
        {
            Assert.That(effects & 1, Is.EqualTo(1), "The throwing writer must reach the handler.");
        }

        if (
            !PassiveCallableVcBuilder.TryBuild(
                candidate,
                out var plan,
                out var reason,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            )
        )
        {
            // Declining the string observation after the write is sound: nothing is proven.
            Assert.That(reason, Is.EqualTo(WorkerClaimReason.UnsupportedBody));
            return;
        }
        using var solver = new PassiveCallableSolver(plan!);
        var result = await solver.VerifyEnsuresAsync(0, cancellationToken: TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Outcome, Is.Not.TypeOf<ProvenOutcome>(), result.Reason.ToString());
    }
}
