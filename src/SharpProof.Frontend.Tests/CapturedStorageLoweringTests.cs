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
    public void OwnerUseWithoutACallForgetsNothing(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        var (lowered, forgotten) = Lower(body);
        Assert.That(lowered, Is.True);
        Assert.That(forgotten, Is.Empty);
    }

    // The delegate escapes to a parameter delegate, which may run or keep it.
    [TestCase("int x = n; System.Func<int> f = () => x; sink(f); return x;", "x")]
    [TestCase("int x = n; System.Func<int> f = () => x; System.Func<int> g = () => x + 1; sink(g); return x;", "x")]
    [TestCase("int y = n; for (int i = 0; i < 2; i++) { int x = y; System.Func<int> f = () => x; sink(f); y = x; } return y;", "x")]
    [TestCase("int x = n; { int z = x; System.Func<int> f = () => x + z; sink(f); x = z; } return x;", "x,z")]
    public void AnEscapedDelegateForgetsEveryCapturedValue(string body, string expected)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        System.ArgumentNullException.ThrowIfNull(expected);
        var (lowered, forgotten) = Lower(body);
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
    public void ALambdaMayWriteACapturedScalar(string body, string expected)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        System.ArgumentNullException.ThrowIfNull(expected);
        var (lowered, forgotten) = Lower(body);
        Assert.That(lowered, Is.True);
        Assert.That(forgotten, Is.EquivalentTo(expected.Split(',', StringSplitOptions.RemoveEmptyEntries)));
    }

    // A local function runs by direct call, an async lambda keeps running after
    // its invocation, a ref-returning one hands out the cell, and a ref local
    // or a dynamic call is not a direct write.
    [TestCase("int x = n; void Bump() { x++; } System.Func<int> f = () => x; Bump(); return x;")]
    [TestCase("int x = n; System.Func<int> f = () => x; System.Action g = () => { void Bump() { x++; } Bump(); }; return x;")]
    [TestCase("int x = n; System.Func<System.Threading.Tasks.Task<int>> f = async () => { await System.Threading.Tasks.Task.Yield(); return x++; }; return x;")]
    [TestCase("int x = n; var f = ref int (ref int r) => { x++; return ref r; }; return x;")]
    [TestCase("int x = n; System.Func<int> f = () => { ref int r = ref x; return r; }; return x;")]
    [TestCase("int x = n; object d = 1; System.Action f = () => ((dynamic)d).Bump(ref x); return x;")]
    // A write beside a capture that is not a scalar.
    [TestCase("int x = n; int[] a = { 1 }; System.Func<int> f = () => x++ + a[0]; return x;")]
    [TestCase("var p = (n, n); System.Func<int> f = () => p.Item1++; return p.Item2;")]
    public void OtherWritesAreRefused(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        Assert.That(Lower(body).Lowered, Is.False);
    }

    // The names of the variables that receive an unknown value after a call.
    private static (bool Lowered, string[] Forgotten) Lower(string body)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText("public static class C { public static int Target(int n, System.Action<System.Func<int>> sink) { " +
            body + " } }", new CSharpParseOptions(LanguageVersion.CSharp12), cancellationToken: token);
        var compilation = CSharpCompilation.Create("CapturedStorage", [tree], TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var method = tree.GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(method, token)!) { Compilation = compilation };
        var lowered = RoslynProgramLowering.LowerCandidate(ControlFlowGraph.Create(method, model, token)!, context, static _ => true, null,
            token, opaqueCalls: true);
        if (!lowered.Classification.IsExact)
        { return (false, []); }
        var names = context.Variables.ToDictionary(static binding => binding.Variable, static binding => binding.Symbol.Name);
        var forgotten = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrAssignInstruction>()
            .Where(assign => assign.Value is IrVariableTerm { Variable: var source } &&
                factory.GetString(factory.GetVariableInfo(source).Name).StartsWith("reference-alias:", StringComparison.Ordinal))
            .Select(assign => names[assign.Target]).Distinct().ToArray();
        return (true, forgotten);
    }
}
