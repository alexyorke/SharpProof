using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class LockNullThrowTests
{
    [TestCase("void Target(object o) { lock (o) { } }")]
    [TestCase("void Target(object o) { System.Threading.Monitor.Enter(o); }")]
    [TestCase("void Target(object o) { System.Threading.Monitor.Exit(o); }")]
    public async Task MonitorLockEmitsArgumentNullGuardBeforeLock(string member)
    {
        var lowered = await LowerAsync("public static " + member);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(
            lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrLockInstruction>(),
            Is.Not.Empty
        );
        Assert.That(
            lowered
                .Program.Blocks.Select(static block => block.Terminator)
                .OfType<IrThrowInstruction>()
                .Select(static terminator => terminator.ExceptionKind),
            Contains.Item(IrExceptionKind.Argument)
        );
    }

    [Test]
    public async Task StaticSynchronizedMethodDoesNotEmitArgumentNullGuard()
    {
        var lowered = await LowerAsync(
            "[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.Synchronized)] "
                + "public static int Target(int x) => x + 1;"
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(
            lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrLockInstruction>(),
            Is.Not.Empty
        );
        Assert.That(
            lowered
                .Program.Blocks.Select(static block => block.Terminator)
                .OfType<IrThrowInstruction>()
                .Select(static terminator => terminator.ExceptionKind),
            Has.None.EqualTo(IrExceptionKind.Argument)
        );
    }

    private static async Task<FrontendProgramLoweringResult> LowerAsync(string member)
    {
        var tree = CSharpSyntaxTree.ParseText(
            FrontendTestHelpers.WrapSubjectMembers(member),
            new CSharpParseOptions(LanguageVersion.Preview),
            "lock-null-throw.cs",
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var compilation = CSharpCompilation.Create(
            "LockNullThrow",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static declaration => declaration.Identifier.ValueText == "Target");
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(
            new IrFactory(),
            (IMethodSymbol)model.GetDeclaredSymbol(method, TestContext.CurrentContext.CancellationToken)!
        );
        return RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(method, model, TestContext.CurrentContext.CancellationToken)!,
            context
        );
    }
}
