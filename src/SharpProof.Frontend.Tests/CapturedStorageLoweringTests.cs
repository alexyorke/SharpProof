using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// The owner's variable is the cell its delegates share, so reads and writes by
// the owner are ordinary ones, and only an unknown call forgets the cell.
[TestFixture]
public sealed class CapturedStorageLoweringTests
{
    [TestCase("int x = n; x = 1; System.Func<int> f = () => x; x = 2; return x;")]
    [TestCase("int x = n; System.Func<int> f = () => x; System.Func<int> g = () => x + 1; return x;")]
    [TestCase("int y = n; for (int i = 0; i < 2; i++) { int x = y; System.Func<int> f = () => x; y = x; } return y;")]
    [TestCase("int x = n; { int z = x; System.Func<int> f = () => x + z; x = z; } return x;")]
    public async Task OwnerUseWithoutACallForgetsNothing(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);

        var (lowered, forgotten) = await LowerAsync(body);

        Assert.That(lowered, Is.True);
        Assert.That(forgotten, Is.Empty);
    }

    // The delegate escapes to a parameter delegate, which may run or keep it.
    [TestCase("int x = n; System.Func<int> f = () => x; sink(f); return x;", "x")]
    [TestCase("int x = n; System.Func<int> f = () => x; System.Func<int> g = () => x + 1; sink(g); return x;", "x")]
    [TestCase("int y = n; for (int i = 0; i < 2; i++) { int x = y; System.Func<int> f = () => x; sink(f); y = x; } return y;", "x")]
    [TestCase("int x = n; { int z = x; System.Func<int> f = () => x + z; sink(f); x = z; } return x;", "x,z")]
    public async Task AnEscapedDelegateForgetsEveryCapturedValue(string body, string expected)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        System.ArgumentNullException.ThrowIfNull(expected);

        var (lowered, forgotten) = await LowerAsync(body);

        Assert.That(lowered, Is.True);
        Assert.That(forgotten, Is.EquivalentTo(expected.Split(',')));
    }

    // A write in a lambda happens only when a delegate is invoked, so it
    // changes nothing by itself and is forgotten with the cell after a call.
    [TestCase("int x = n; System.Func<int> f = () => x++; return x;", "")]
    [TestCase("int x = n; System.Func<int> f = () => x++; sink(f); return x;", "x")]
    [TestCase("int x = n; System.Func<int> f = () => x = 1; sink(f); return x;", "x")]
    [TestCase("int x = n; System.Func<int> f = () => x += 2; sink(f); return x;", "x")]
    [TestCase("int x = n; int y = 0; System.Func<int> f = () => { (x, (y, _)) = (1, (2, 3)); return y; }; sink(f); return x;", "x,y")]
    [TestCase("int x = n; System.Func<int> f = () => { int.TryParse(\"1\", out x); return 0; }; sink(f); return x;", "x")]
    [TestCase("System.Func<int> f = () => --n; sink(f); return n;", "n")]
    [TestCase("int x = n; int[] a = { 1 }; System.Func<int> f = () => x++ + a[0]; return x;", "")]
    public async Task ALambdaMayWriteACapturedScalar(string body, string expected)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        System.ArgumentNullException.ThrowIfNull(expected);

        var (lowered, forgotten) = await LowerAsync(body);

        Assert.That(lowered, Is.True);
        Assert.That(forgotten, Is.EquivalentTo(expected.Split(',', StringSplitOptions.RemoveEmptyEntries)));
    }

    // A local function runs by direct call, an async lambda keeps running after
    // its invocation, a ref-returning one hands out the cell, and a ref local
    // or a dynamic call is not a direct write.
    [TestCase("int x = n; void Bump() { x++; } System.Func<int> f = () => x; Bump(); return x;")]
    [TestCase("int x = n; System.Func<int> f = () => x; System.Action g = () => { void Bump() { x++; } Bump(); }; return x;")]
    [TestCase(
        "int x = n; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); return x++; }; return x;"
    )]
    [TestCase("int x = n; var f = ref int (ref int r) => { x++; return ref r; }; return x;")]
    [TestCase("int x = n; System.Func<int> f = () => { ref int r = ref x; return r; }; return x;")]
    [TestCase("int x = n; object d = 1; System.Action f = () => ((dynamic)d).Bump(ref x); return x;")]
    // A write beside a captured string that is read after exposure.
    [TestCase("int x = n; string s = n.ToString(); System.Func<int> f = () => x++ + s.Length; sink(f); return x + s.Length;")]
    [TestCase("var p = (n, n); System.Func<int> f = () => p.Item1++; return p.Item2;")]
    public async Task OtherWritesAreRefused(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);

        Assert.That((await LowerAsync(body)).Lowered, Is.False);
    }

    // The owner reads a captured reference after its delegate escapes, so the
    // variable is forgotten as a captured scalar is.
    [TestCase("var a = new int[1]; System.Func<int> f = () => a[0]; sink(f); return a.Length;", "a")]
    [TestCase("object o = n; System.Func<int> f = () => o.GetHashCode(); sink(f); return o.GetHashCode();", "o")]
    [TestCase("int x = n; object o = n; System.Func<int> f = () => x++ + o.GetHashCode(); sink(f); return x + o.GetHashCode();", "o,x")]
    [TestCase(
        "System.Threading.CancellationToken t = default; System.Func<int> f = () => t.GetHashCode(); sink(f); return t.GetHashCode();",
        "t"
    )]
    [TestCase("var o = new object(); for (var i = 0; i < 2; i++) { sink(() => o.GetHashCode()); } return o.GetHashCode();", "o")]
    [TestCase("int? x = n; System.Func<int> f = () => x ?? 0; sink(f); return x ?? 0;", "x")]
    [TestCase("System.DateTime? d = default; System.Func<int> f = () => d.HasValue ? 1 : 0; sink(f); return d.HasValue ? 1 : 0;", "d")]
    [TestCase(
        "var o = new object(); System.Func<int> f = () => { int local = 0; void Inner() { local++; } Inner(); return o.GetHashCode() + local; }; sink(f); return o.GetHashCode();",
        "o"
    )]
    [TestCase(
        "var o = new object(); var s = n.ToString(); System.Func<int> f = () => o.GetHashCode() + s.Length; sink(f); return o.GetHashCode();",
        "o"
    )]
    public async Task AnEscapedDelegateForgetsCapturedReferences(string body, string expected)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        System.ArgumentNullException.ThrowIfNull(expected);

        var (lowered, forgotten) = await LowerAsync(body);

        Assert.That(lowered, Is.True);
        Assert.That(forgotten, Is.EquivalentTo(expected.Split(',')));
    }

    // A string's characters can change in place, a by-reference use hands out
    // the variable, a lambda that assigns a reference is not admitted, a local
    // function runs by direct call, and a mutable struct can change in place.
    [TestCase("var s = n.ToString(); System.Func<int> f = () => s.Length; sink(f); return s.Length;")]
    [TestCase("var a = new int[1]; System.Func<int> f = () => a[0]; sink(f); System.Array.Resize(ref a, 2); return a.Length;")]
    [TestCase("var a = new int[1]; System.Func<int> f = () => { a = null; return 0; }; sink(f); return a.Length;")]
    [TestCase("object o = n; int One() => 1; System.Func<int> f = () => o.GetHashCode(); sink(f); return o.GetHashCode() + One();")]
    [TestCase("var p = (n, n); System.Func<int> f = () => p.Item1; sink(f); return p.Item2;")]
    [TestCase("var s = n.ToString(); System.Func<int> f = () => s.Length; sink(f); if (s.Length > 0) { return 1; } else { return 0; }")]
    public async Task OtherReferenceCapturesReadAfterExposureAreRefused(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);

        Assert.That((await LowerAsync(body)).Lowered, Is.False);
    }

    // A by-reference parameter refers to storage that exists before the call,
    // so it never aliases the frame. A store through it is a write, after
    // which the captured reference is forgotten.
    [TestCase("var a = new int[1]; System.Func<int> f = () => a[0]; sink(f); return a.Length;", ", ref int r", "a")]
    [TestCase("var a = new int[1]; System.Func<int> f = () => a[0]; sink(f); r = 1; return a.Length;", ", ref int r", "a")]
    [TestCase("var a = new int[1]; System.Func<int> f = () => a[0]; sink(f); r = a.Length; return 0;", ", out int r", "a")]
    [TestCase("var a = new int[1]; System.Func<int> f = () => a[0]; sink(f); return a.Length + r;", ", in int r", "a")]
    public async Task AnOwnerWithAByReferenceParameterForgetsCapturedReferences(string body, string parameters, string expected)
    {
        System.ArgumentNullException.ThrowIfNull(expected);

        var (lowered, forgotten) = await LowerAsync(body, parameters);

        Assert.That(lowered, Is.True);
        Assert.That(forgotten, Does.Contain(expected));
    }

    [TestCase("var s = n.ToString(); var before = s.Length; System.Func<int> f = () => s.Length; sink(f); r = before; return 0;", true)]
    [TestCase("var s = n.ToString(); System.Func<int> f = () => s.Length; sink(f); r = s.Length; return 0;", false)]
    public async Task AnOwnerWithAByReferenceParameterKeepsTheStringRule(string body, bool expected)
    {
        Assert.That((await LowerAsync(body, ", out int r")).Lowered, Is.EqualTo(expected));
    }

    // A property's accessor owns its captures like a method does.
    [TestCase("public static int P { get { var a = new int[1]; System.Func<int> f = () => a[0]; Keep(f); return a.Length; } }")]
    [TestCase("public static int this[int[] a] => Keep(() => a[0]) + a.Length;")]
    public async Task AnAccessorForgetsCapturedReferences(string member)
    {
        System.ArgumentNullException.ThrowIfNull(member);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(
            "public sealed class C { static int Keep(System.Func<int> f) => 0; "
                + member.Replace("public static int this", "public int this", StringComparison.Ordinal)
                + " }",
            new CSharpParseOptions(LanguageVersion.CSharp12),
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "CapturedStorage",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        SyntaxNode body = (await tree.GetRootAsync(token)).DescendantNodes().OfType<AccessorDeclarationSyntax>().SingleOrDefault()
            is { } accessor
            ? accessor
            : (await tree.GetRootAsync(token)).DescendantNodes().OfType<ArrowExpressionClauseSyntax>().Last();
        var owner = (IMethodSymbol)(
            body is AccessorDeclarationSyntax declared
                ? model.GetDeclaredSymbol(declared, token)!
                : ((IPropertySymbol)model.GetDeclaredSymbol(body.Parent!, token)!).GetMethod!
        );
        var context = new TotalLoweringContext(new IrFactory(), owner) { Compilation = compilation };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(body, model, token)!,
            context,
            static _ => true,
            null,
            token,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    // An expression tree takes the same rules, so a captured string stays refused.
    [Test]
    public async Task AnExpressionTreeOverAStringReadLaterIsRefused()
    {
        Assert.That(
            (
                await LowerAsync(
                    "var s = n.ToString(); System.Linq.Expressions.Expression<System.Func<int>> e = () => s.Length; return s.Length;"
                )
            ).Lowered,
            Is.False
        );
    }

    // Non-captured using disposables, earlier non-capturing lambdas, loop-local
    // captures unread in the owner, and unread lambda writes (including async
    // and reference writes) are admitted soundly.
    [TestCase(
        "using var stream = new System.IO.MemoryStream(); var s = n.ToString(); System.Func<int> f = () => s.Length; sink(f); return 0;"
    )]
    [TestCase(
        "using (var stream = new System.IO.MemoryStream()) { var s = n.ToString(); System.Func<int> f = () => s.Length; sink(f); } return 0;"
    )]
    [TestCase("using (new System.IO.MemoryStream()) { var s = n.ToString(); System.Func<int> f = () => s.Length; sink(f); } return 0;")]
    [TestCase("var s = n.ToString(); sink(() => 1); var before = s.Length; sink(() => s.Length); return before;")]
    [TestCase("for (var i = 0; i < 2; i++) { var s = n.ToString(); sink(() => s.Length); } return 0;")]
    [TestCase(
        "int x = n; int before = x; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); return x++; }; System.GC.KeepAlive(f); return before;"
    )]
    [TestCase("object o = null; System.Func<int> f = () => { o = new object(); return 0; }; sink(f); return 0;")]
    [TestCase(
        "System.DateTimeOffset t = default; System.Func<int> f = () => { t = System.DateTimeOffset.UtcNow; return 0; }; sink(f); return 0;"
    )]
    [TestCase(
        "int x = 0; object o = new object(); System.Func<System.Threading.Tasks.Task> f = async () => { using var m = new System.IO.MemoryStream(); await System.Threading.Tasks.Task.Yield(); x++; System.GC.KeepAlive(o); }; System.GC.KeepAlive(f); return o.GetHashCode();"
    )]
    [TestCase(
        "System.Func<System.Threading.Tasks.Task<int>> f = static async () => { int local = 0; async System.Threading.Tasks.Task Bump() { await System.Threading.Tasks.Task.Yield(); local++; } await Bump(); return local; }; System.GC.KeepAlive(f); return 0;"
    )]
    public async Task UnreadLambdaWritesAndNonExposingConstructsLower(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);

        Assert.That((await LowerAsync(body)).Lowered, Is.True);
    }

    // A captured using resource is read by its implicit Dispose at scope exit,
    // and a captured string read in a loop before exposure can repeat after it.
    [TestCase("var s = n.ToString(); for (var i = 0; i < 2; i++) { if (s.Length > 0) { sink(() => s.Length); } } return 0;")]
    [TestCase(
        "int x = 0; for (var i = 0; i < 2; i++) { if (x > 0) { System.GC.KeepAlive((System.Func<System.Threading.Tasks.Task>)(async () => { await System.Threading.Tasks.Task.Yield(); x++; })); } } return 0;"
    )]
    public async Task LoopExposureWithReadOrWatchedUsingStaysRefused(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);

        Assert.That((await LowerAsync(body)).Lowered, Is.False);
    }

    // A null-coalescing expression over a captured type parameter is read-only.
    [Test]
    public async Task CoalescingCapturedTypeParameterInExpressionTreeLowers()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(
            "public static class C { public static System.Linq.Expressions.Expression<System.Func<T, T>> Target<T>(T def) => v => v ?? def; }",
            new CSharpParseOptions(LanguageVersion.CSharp12),
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "CoalesceCapture",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var method = (await tree.GetRootAsync(token)).DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(method, token)!)
        {
            Compilation = compilation,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(method, model, token)!,
            context,
            static _ => true,
            null,
            token,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    // The names of the variables that receive an unknown value after a call.
    private static async Task<(bool Lowered, string[] Forgotten)> LowerAsync(string body, string parameters = "")
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(
            "public static class C { public static int Target(int n, System.Action<System.Func<int>> sink"
                + parameters
                + ") { "
                + body
                + " } }",
            new CSharpParseOptions(LanguageVersion.CSharp12),
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "CapturedStorage",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var method = (await tree.GetRootAsync(token)).DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(method, token)!)
        {
            Compilation = compilation,
            AdmitsOutParameters = true,
            AdmitsReferenceParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(method, model, token)!,
            context,
            static _ => true,
            null,
            token,
            opaqueCalls: true
        );
        if (!lowered.Classification.IsExact)
        {
            return (false, []);
        }
        var names = context.Variables.ToDictionary(static binding => binding.Variable, static binding => binding.Symbol.Name);
        var forgotten = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrAssignInstruction>()
            .Where(assign =>
                assign.Value is IrVariableTerm { Variable: var source }
                && factory.GetString(factory.GetVariableInfo(source).Name).StartsWith("reference-alias:", StringComparison.Ordinal)
            )
            .Select(assign => names[assign.Target])
            .Distinct()
            .ToArray();
        return (true, forgotten);
    }
}
