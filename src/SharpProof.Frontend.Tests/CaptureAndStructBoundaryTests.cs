using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class CaptureAndStructBoundaryTests
{
    private const string Structs =
        "public struct S { public int A; public byte B; public string Name; } "
        + "public struct Wide { public int A; public double D; } "
        + "public struct Named { public int A; public override string ToString() { A = 7; return \"\"; } } ";

    [TestCase("int Target(int x) { S s = new S(); s.A += (int)(double)x; return s.A; }")]
    [TestCase("int Target(int x) { S s = new S(); s.A += (int)(nint)x; return s.A; }")]
    [TestCase("int Target(int x) { S s = new S(); s.Name += \"!\"; return s.A; }")]
    [TestCase("int Target(int x) { S s = new S(); s.B += 1; return s.B; }")]
    [TestCase("int Target(int x) { Wide w = new Wide(); w.A = x; return w.A; }")]
    [TestCase("int Target(int x) { Named n = new Named(); n.ToString(); return n.A; }")]
    [TestCase("int Target(int x) { S s = new S(); var same = s.Equals(s); s.GetType(); return s.A; }")]
    [TestCase(
        "int Target(int x) { Named n = new Named(); Text(n); return n.A; } static void Text<T>(T value) where T : struct => value.ToString();"
    )]
    [TestCase(
        "int Target(int x) { S s = new S(); Hash(s); return s.A; } static void Hash<T>(T value) where T : struct => value.GetHashCode();"
    )]
    public void StructShapesNeverReplayWrongly(string members)
    {
        using var subject = TypedProgramSubject.Create(members, Structs);
        var expected = subject.Invoke([3]);
        foreach (
            var lowered in new[]
            {
                subject.LowerSourceCalls(),
                RoslynProgramLowering.LowerCandidate(
                    subject.Graph,
                    subject.Context,
                    static _ => true,
                    resolveIl: null,
                    cancellationToken: default,
                    opaqueCalls: true
                ),
            }
        )
        {
            if (!lowered.IsExact)
            {
                continue;
            }
            var replay = subject.Execute(lowered, [3]);
            if (replay.Status == IrProgramExecutionStatus.Returned && !replay.ConsumedApproximation)
            {
                Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger((int)expected!)));
            }
        }
    }

    [Test]
    public void AnApproximatedStructCopyNeverReplaysWrongly()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { S s = new S(); s.A = x; return s.B; }", Structs);

        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static _ => true,
            resolveIl: null,
            cancellationToken: default,
            approximateElementReads: true
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var replay = subject.Execute(lowering, [3]);

        Assert.That(
            replay.Status != IrProgramExecutionStatus.Returned
                || replay.ConsumedApproximation
                || replay.ReturnValue!.IntegerNumericValue == 0,
            Is.True
        );
    }

    [Test]
    public void AStaticMemberHasNoStructStorage()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) => x;");

        Assert.That(new RoslynTotalExpressionLowerer(subject.Context).TryStructStorage(null, out _), Is.False);
    }

    [TestCase("public struct S<T> { public T Item; public S<T> Copy() => this; }", "S`1", true)]
    [TestCase("public struct S<T> { public T Item; public int Copy(bool flag) => Use(this, flag ? 1 : 2); static int Use(S<T> value, int n) => n; }", "S`1", true)]
    [TestCase("public readonly record struct S(int N) { public S Copy() { var value = this; return value; } }", "S", false)]
    [TestCase("public struct S { public int N; public S Copy() => this; }", "S", false)]
    public async Task StructSelfReadsOnlyForgetUnmodeledValues(string source, string type, bool opaque)
    {
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source);
        var method = subject.Compilation.GetTypeByMetadataName(type)!.GetMembers("Copy").OfType<IMethodSymbol>().Single();
        var context = new TotalLoweringContext(subject.Factory, method);
        context.ModelReceiver();
        var token = TestContext.CurrentContext.CancellationToken;
        var syntax = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var model = subject.Compilation.GetSemanticModel(syntax.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(syntax, method, model, token)!;

        Assert.That(RoslynProgramLowering.LowerCandidate(graph, context).IsExact, Is.EqualTo(!opaque));
        var lowering = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var unknown = instructions.OfType<IrHavocInstruction>().Where(static instruction => instruction.Origin == IrHavocOrigin.Approximation);
        Assert.That(unknown.Count(), Is.EqualTo(opaque ? 1 : 0));
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
    }

    [Test]
    public void ARefReturningArrowBodyHasNoCaptureInventory()
    {
        var (compilation, owner) = Compile(
            "private int _f; public ref int M(int x) => ref Pick(() => x); private ref int Pick(System.Func<int> f) => ref _f;"
        );

        Assert.That(AnonymousFunctionCreation.OwnerCapturedStorage(owner, compilation, static () => { }, default).IsDefault, Is.True);
    }

    [Test]
    public void AParenthesizedArrowBodyCannotShowReferenceStorageUnread()
    {
        var (compilation, owner) = Compile("public System.Func<string> M(string x) => (() => x);");

        Assert.That(
            AnonymousFunctionCreation.ReferenceStorageUnreadAfterExposure(
                owner,
                [.. owner.Parameters.Cast<ISymbol>()],
                compilation,
                static () => { },
                default
            ),
            Is.False
        );
    }

    [TestCase(
        "public System.Func<int> M() { return () => { System.Func<int> g = () => { int y = 1; System.Func<int> h = () => y; return h(); }; return g(); }; }",
        true
    )]
    [TestCase("private readonly System.Func<int> _f = int.TryParse(\"1\", out var y) ? () => y : null; public void M() { }", false)]
    [TestCase(
        "private readonly System.Func<int> _f = int.TryParse(\"1\", out var y) ? () => y : null; public void M() { }",
        false,
        "(int seed)"
    )]
    [TestCase("private int _f; public C() { System.Func<int> f = () => _f; } public void M() { }", false)]
    public async Task ACaptureBelongsToTheFrameThatDeclaresIt(string members, bool admitted, string parameters = "")
    {
        var (compilation, _) = Compile(members, parameters);
        var tree = compilation.SyntaxTrees.Single();
        var lambda = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<LambdaExpressionSyntax>()
            .First();
        var operation = compilation.GetSemanticModel(tree).GetOperation(lambda)!;
        var creation = (IDelegateCreationOperation)operation.Parent!;

        var captures = AnonymousFunctionCreation.Captures(creation, compilation, TestContext.CurrentContext.CancellationToken);

        Assert.That(captures != null, Is.EqualTo(admitted));
    }

    [TestCase("int Target() { using var s = new Disp(1); s.Set(2); return s.Value; }", true, false)]
    [TestCase("int Target() { using (var s = new Disp(1)) { s.Set(2); return s.Value; } }", true, false)]
    [TestCase("int Target(Disp[] arr) { foreach (var s in arr) { s.Set(2); return s.Value; } return 0; }", true, false)]
    [TestCase("int Target(in Disp s) { s.Set(2); return s.Value; }", false, true)]
    public async Task StructReceiverStorageAndCopySemantics(string target, bool expectedStorage, bool expectedCopied)
    {
        const string declarations = """
            public struct Disp : System.IDisposable
            {
                public int Value;
                public Disp(int v) { Value = v; }
                public void Set(int v) { Value = v; }
                public void Dispose() { }
            }
            """;
        using var subject = TypedProgramSubject.Create(target, declarations);
        var token = TestContext.CurrentContext.CancellationToken;
        var syntax = await subject.Context.Target.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var model = subject.Compilation.GetSemanticModel(syntax.SyntaxTree);
        var call = syntax
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Select(node => model.GetOperation(node, token))
            .OfType<IInvocationOperation>()
            .Single(op => op.TargetMethod.Name == "Set");
        var lowerer = new RoslynTotalExpressionLowerer(subject.Context);

        Assert.That(lowerer.TryStructStorage(call.Instance, out _), Is.EqualTo(expectedStorage));
        Assert.That(lowerer.IsCopiedStructReceiver(call.Instance!, call.TargetMethod), Is.EqualTo(expectedCopied));
    }

    private static (CSharpCompilation Compilation, IMethodSymbol Method) Compile(string members, string parameters = "")
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public class C" + parameters + " { " + members + " }",
            new CSharpParseOptions(LanguageVersion.Preview),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var compilation = CSharpCompilation.Create(
            "CaptureBoundary",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        return (compilation, compilation.GetTypeByMetadataName("C")!.GetMembers("M").OfType<IMethodSymbol>().Single());
    }
}
