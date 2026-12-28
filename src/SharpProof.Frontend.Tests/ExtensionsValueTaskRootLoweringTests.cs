using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// On an older target the ValueTask types come from the extensions package, whose assembly supplies the same structs as the core
// library's: awaited through the same awaiter and built by the same default builder. An async method returning one is lowered as
// one returning the core library's ValueTask is. The stub (tests/Shared/ExtensionsValueTaskStub.cs) carries the package's name,
// as the package's assembly does.
[TestFixture]
public sealed class ExtensionsValueTaskRootLoweringTests
{
    [TestCase(
        "System.Threading.Tasks.Extensions",
        "public async ext::System.Threading.Tasks.ValueTask<int> Target(int x) { return x + 1; }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Extensions",
        "public async ext::System.Threading.Tasks.ValueTask Target(int x) { if (x > 0) { return; } }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Extensions",
        "public async ext::System.Threading.Tasks.ValueTask<int> Target(ext::System.Threading.Tasks.ValueTask<int> t) { return await t; }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Extensions",
        "public async ext::System.Threading.Tasks.ValueTask<int> Target(ext::System.Threading.Tasks.ValueTask<int> t) { return await t.ConfigureAwait(false); }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Extensions",
        "public async ext::System.Threading.Tasks.ValueTask<int> Target(int x) { return await new ext::System.Threading.Tasks.ValueTask<int>(x) + 1; }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Extensions",
        "public async ext::System.Threading.Tasks.ValueTask Target(ext::System.Threading.Tasks.ValueTask t) { await t; }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Extensions",
        "public async ext::System.Threading.Tasks.ValueTask<int> Target(int x) { if (x == 0) { throw new System.InvalidOperationException(\"x\"); } return x; }",
        true
    )]
    // Another assembly's struct of the same name is not the package's and a method-level builder runs its own code.
    [TestCase("Another.Package", "public async ext::System.Threading.Tasks.ValueTask<int> Target(int x) { return x + 1; }", false)]
    [TestCase(
        "System.Threading.Tasks.Extensions",
        "[System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.AsyncValueTaskMethodBuilder<>))] public async ext::System.Threading.Tasks.ValueTask<int> Target(int x) { return x + 1; }",
        false
    )]
    public async Task AnExtensionsPackageValueTaskRootLowersAsACoreOneDoes(string assemblyName, string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(assemblyName);
        ArgumentNullException.ThrowIfNull(member);

        var lowered = await LowerAsync(assemblyName, "public sealed class B { " + member + " }", "B");

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (!admitted)
        {
            return;
        }
        // The task is a possible allocation, as a core ValueTask's is.
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();

        Assert.That(instructions.OfType<IrCallInstruction>().Any(), Is.True);
        Assert.That(instructions.OfType<IrAssumeInstruction>(), Is.Empty);
    }

    // The shape of RestSharp's ExecuteAsync on an older target: a root awaiting a generic callee that returns the package's
    // ValueTask of a constructed type. It runs as an unknown call, as one returning the core library's does.
    [TestCase("string")]
    [TestCase("Box<int>")]
    public async Task AnAwaitedGenericExtensionsValueTaskCalleeRunsAsAnUnknownCall(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);

        var lowered = await LowerAsync(
            "System.Threading.Tasks.Extensions",
            "public class Box<T> { public int Count; } public sealed class B { public async System.Threading.Tasks.Task<int> Target(int x) { "
                + "var b = await Callee<"
                + argument
                + ">(x).ConfigureAwait(false); return b.Count; } "
                + "private static async ext::System.Threading.Tasks.ValueTask<Box<T>> Callee<T>(int x) { return new Box<T>(); } }",
            "B"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task AStructRootReturningAnExtensionsValueTaskUsesTheStateMachinesReceiverCopy()
    {
        var lowered = await LowerAsync(
            "System.Threading.Tasks.Extensions",
            "public struct S { public int N; public async ext::System.Threading.Tasks.ValueTask<int> Target() { N++; return N; } }",
            "S"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    private static async Task<FrontendProgramLoweringResult> LowerAsync(string assemblyName, string source, string typeName)
    {
        var parse = new CSharpParseOptions(LanguageVersion.CSharp12);
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var tree = CSharpSyntaxTree.ParseText(
            "extern alias ext; " + source,
            parse,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var compilation = CSharpCompilation.Create(
            "Owner",
            [tree],
            [.. TestMetadataReferences.Platform, ExtensionsValueTaskStub.Create(assemblyName)],
            options
        );
        Assert.That(
            compilation
                .GetDiagnostics(TestContext.CurrentContext.CancellationToken)
                .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
            Is.Empty
        );
        var method = compilation.GetTypeByMetadataName(typeName)!.GetMembers("Target").OfType<IMethodSymbol>().Single();
        var declaration = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(TestContext.CurrentContext.CancellationToken);
        var graph = SourceBodyGraphs.CreateGraph(declaration, method, compilation.GetSemanticModel(tree), default)!;
        var context = new TotalLoweringContext(new IrFactory(), method) { AdmitsAsync = true, AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        return RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
    }
}
