using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// Tranche 2 (family C3, UnsupportedOperationKind: AnonymousFunction sole
// 5,418): a local function converted to a delegate (method group) that
// directly writes a captured scalar, modeled-struct, or reference cell, on
// either side of an await/yield — sync and async iterators included. The
// owner tracks the cell and forgets it at escape/call boundaries, exactly
// as for a lambda body write. String captures written by the local
// function and writes from a nested local function stay refused.
[TestFixture]
public sealed class LocalFunctionGroupCaptureLoweringTests
{
    private static void AssertLowers(string body)
    {
        using var subject = TypedProgramSubject.Create("int Target(int n) { " + body + " }");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    private static void AssertRefused(string body)
    {
        using var subject = TypedProgramSubject.Create("int Target(int n) { " + body + " }");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("int x = n; int Inner() { x++; return x; } System.Func<int> f = Inner; System.GC.KeepAlive(f); return x;", "sync local function")]
    [TestCase("int x = n; async System.Threading.Tasks.Task<int> Inner() { await System.Threading.Tasks.Task.Yield(); x++; return x; } System.Func<System.Threading.Tasks.Task<int>> f = Inner; System.GC.KeepAlive(f); return x;", "async local function after await")]
    [TestCase("int x = n; System.Collections.Generic.IEnumerable<int> Inner() { yield return x; x++; yield return x; } System.Func<System.Collections.Generic.IEnumerable<int>> f = Inner; System.GC.KeepAlive(f); return x;", "sync iterator")]
    [TestCase("int x = n; async System.Collections.Generic.IAsyncEnumerable<int> Inner() { yield return x; x++; await System.Threading.Tasks.Task.Yield(); yield return x; } System.Func<System.Collections.Generic.IAsyncEnumerable<int>> f = Inner; System.GC.KeepAlive(f); return x;", "async iterator")]
    [TestCase("async System.Threading.Tasks.Task<int> Inner() { await System.Threading.Tasks.Task.Yield(); return ++n; } System.Func<System.Threading.Tasks.Task<int>> f = Inner; System.GC.KeepAlive(f); return n;", "captured parameter")]
    [TestCase("int x = n; int y = 0; async System.Threading.Tasks.Task<int> Inner() { await System.Threading.Tasks.Task.Yield(); (x, y) = (1, 2); return x; } System.Func<System.Threading.Tasks.Task<int>> f = Inner; System.GC.KeepAlive(f); return x + y;", "tuple write")]
    [TestCase("int? x = null; System.Collections.Generic.IEnumerable<int> Inner() { yield return x ?? 0; x ??= 7; yield return x ?? 0; } System.Func<System.Collections.Generic.IEnumerable<int>> f = Inner; System.GC.KeepAlive(f); return x ?? 0;", "coalesce in iterator")]
    [TestCase("object o = null; async System.Threading.Tasks.Task<int> Inner() { await System.Threading.Tasks.Task.Yield(); o = new object(); return 1; } System.Func<System.Threading.Tasks.Task<int>> f = Inner; System.GC.KeepAlive(f); return o == null ? 0 : 1;", "reference capture written after await")]
    public void WritingLocalFunctionGroupsLower(string body, string shape)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(shape);

        AssertLowers(body);
    }

    [TestCase("string s = \"a\"; System.Collections.Generic.IEnumerable<int> Inner() { yield return s.Length; s = \"b\"; yield return s.Length; } System.Func<System.Collections.Generic.IEnumerable<int>> f = Inner; System.GC.KeepAlive(f); return s.Length;", "string capture")]
    [TestCase("int x = n; System.Collections.Generic.IEnumerable<int> Inner() { void Bump() { x++; } yield return x; Bump(); yield return x; } System.Func<System.Collections.Generic.IEnumerable<int>> f = Inner; System.GC.KeepAlive(f); return x;", "nested local function")]
    [TestCase("int x = n; void Bump() { x++; } Bump(); System.Func<int> g = () => x; System.GC.KeepAlive(g); return x;", "lambda with unconverted local function write")]
    [TestCase("int x = n; void Bump() { ref int alias = ref x; alias++; } System.Action f = Bump; System.GC.KeepAlive(f); return x;", "ref local write in local function group")]
    [TestCase("int x = n; System.Func<System.Action> outer = () => { void Bump() { x++; } return Bump; }; System.GC.KeepAlive(outer); return x;", "local function group inside lambda capturing outer storage")]
    public void WritingLocalFunctionGroupsOutsideTheRuleStayRefused(string body, string shape)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(shape);

        AssertRefused(body);
    }

    [TestCase("int x = n; void Bump() => x++; System.Action f = Bump; System.Func<int> g = () => x; System.GC.KeepAlive(f); System.GC.KeepAlive(g); return x;", "lambda with converted scalar local function group")]
    [TestCase("object o = null; void Set() => o = new object(); System.Action f = Set; System.Func<object> g = () => o; System.GC.KeepAlive(f); System.GC.KeepAlive(g); return o == null ? 0 : 1;", "lambda with converted reference local function group")]
    [TestCase("int x = n; async System.Threading.Tasks.Task Bump() { await System.Threading.Tasks.Task.Yield(); x++; } System.Func<System.Threading.Tasks.Task> f = Bump; System.Func<int> g = () => x; System.GC.KeepAlive(f); System.GC.KeepAlive(g); return x;", "lambda with converted async local function group")]
    public void CoexistingLambdaAndConvertedLocalFunctionGroupLower(string body, string shape)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(shape);

        AssertLowers(body);
    }

    [TestCase("public class C(int value) { public System.Func<int> Target() { int Read() => value; return Read; } }")]
    [TestCase("public class C(int value) { public int Target() { void Bump() => value++; System.Action action = Bump; action(); return value; } }")]
    [TestCase("public class C<T>(T value) { public System.Func<T> Target() { T Read() => value; return Read; } }")]
    [TestCase("public class C(int value) { public System.Func<System.Threading.Tasks.Task<int>> Target() { async System.Threading.Tasks.Task<int> Read() { await System.Threading.Tasks.Task.Yield(); return value; } return Read; } }")]
    [TestCase("public record C(int value) { public System.Func<int> Target() { int Read() => value; return Read; } }")]
    public async Task PrimaryConstructorLocalFunctionGroupLowers(string source)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var (compilation, model, method, creation) = await CompilePrimarySubjectAsync(source, token);

        CompilationAssert.NoErrors(compilation);
        var target = (Microsoft.CodeAnalysis.IMethodSymbol)model.GetDeclaredSymbol(method, token)!;
        Assert.That(AnonymousFunctionCreation.LocalFunctionGroupCaptures(creation, target, compilation, static () => { }, token), Is.True);

        var context = new TotalLoweringContext(new SharpProof.Ir.IrFactory(), target) { Compilation = compilation };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(
            Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(method, model, token)!,
            context,
            static _ => true,
            null,
            token,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("public class C(int value) { public int X; public C() : this(0) { int Read() => this.X; System.Func<int> f = Read; System.GC.KeepAlive(f); } }", true)]
    [TestCase("public class C(int value) { public string Target() { string s = \"a\"; void Set() { value++; s = \"b\"; } System.Action a = Set; a(); return s; } }", false)]
    public async Task PrimaryConstructorLocalFunctionGroupViolationsStayRefused(string source, bool isConstructor)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var (compilation, model, method, creation) = await CompilePrimarySubjectAsync(source, token, isConstructor);

        CompilationAssert.NoErrors(compilation);
        var target = (Microsoft.CodeAnalysis.IMethodSymbol)model.GetDeclaredSymbol(method, token)!;
        Assert.That(AnonymousFunctionCreation.LocalFunctionGroupCaptures(creation, target, compilation, static () => { }, token), Is.Null);

        var context = new TotalLoweringContext(new SharpProof.Ir.IrFactory(), target) { Compilation = compilation };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(
            Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(method, model, token)!,
            context,
            static _ => true,
            null,
            token,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.False);
    }

    private static async Task<(
        Microsoft.CodeAnalysis.CSharp.CSharpCompilation Compilation,
        Microsoft.CodeAnalysis.SemanticModel Model,
        Microsoft.CodeAnalysis.CSharp.Syntax.BaseMethodDeclarationSyntax Method,
        Microsoft.CodeAnalysis.Operations.IDelegateCreationOperation Creation
    )> CompilePrimarySubjectAsync(string source, CancellationToken token, bool isConstructor = false)
    {
        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
            source,
            new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp12),
            cancellationToken: token
        );
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "LocalFunctionGroupPrimaryCapture",
            [tree],
            TestMetadataReferences.Platform,
            new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var root = await tree.GetRootAsync(token);
        Microsoft.CodeAnalysis.CSharp.Syntax.BaseMethodDeclarationSyntax method = isConstructor
            ? root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.ConstructorDeclarationSyntax>().Single()
            : root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.MethodDeclarationSyntax>()
                .Single(static item => item.Identifier.ValueText == "Target");
        var creation = model.GetOperation(method, token)!.Descendants()
            .OfType<Microsoft.CodeAnalysis.Operations.IDelegateCreationOperation>().Single();
        return (compilation, model, method, creation);
    }
}
