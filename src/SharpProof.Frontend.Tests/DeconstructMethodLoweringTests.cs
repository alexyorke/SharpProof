using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DeconstructMethodLoweringTests
{
    private const string Types =
        "public class Pt { public int X; public void Deconstruct(out int x, out int y) { x = X; y = X; } } "
        + "public sealed record Pair(int A, int B); "
        + "public sealed class Derived : Pt { } "
        + "public struct Frozen { public int X; public readonly void Deconstruct(out int x, out int y) { x = X; y = X; } } "
        + "public struct Loose { public int X; public void Deconstruct(out int x, out int y) { X++; x = X; y = X; } } "
        + "public interface IParts { void Deconstruct(out int x, out int y); } "
        + "public static class Ext { public static void Deconstruct(this System.Version v, out int a, out int b) { a = v.Major; b = v.Minor; } "
        + "public static void Deconstruct(this System.Collections.Generic.List<int> v, out int a, out int b) { v.Add(1); a = 1; b = 2; } "
        + "public static void Deconstruct<T>(this System.Lazy<T> v, out T a, out T b) { a = v.Value; b = v.Value; } } "
        + "public static class Touched { public static int Count = System.Environment.TickCount; "
        + "public static void Deconstruct(this System.Random v, out int a, out int b) { a = 1; b = 2; } }";

    [TestCase("Pt v", "var (a, b) = v; return a;")]
    [TestCase("Pt v", "int a; (a, _) = v; return a;")]
    [TestCase("Pt v", "var (_, _) = v; return 1;")]
    [TestCase("Derived v", "(int a, int b) = v; return b;")]
    [TestCase("Frozen v", "var (a, b) = v; return a;")]
    [TestCase("IParts v", "var (a, b) = v; return a;")]
    [TestCase("System.Version v", "var (a, b) = v; return a;")]
    [TestCase("int x", "var list = new System.Collections.Generic.List<int>(); list.Add(x); var (a, b) = list; return list.Count;")]
    [TestCase("System.Lazy<string> v", "var (a, b) = v; return a.Length + b.Length;")]
    [TestCase("System.Collections.Generic.KeyValuePair<int, string> v", "var (a, b) = v; return a;")]
    [TestCase("System.Collections.Generic.Dictionary<int, string> v", "var t = 0; foreach (var (a, b) in v) { t += a; } return t;")]
    [TestCase("System.Collections.Generic.Dictionary<int, string> v", "var t = 0; foreach (var (a, _) in v) { t += a; } return t;")]
    [TestCase(
        "System.Collections.Generic.IEnumerable<System.Collections.Generic.KeyValuePair<int, string>> v",
        "var t = 0; foreach ((int a, string b) in v) { t += a; } return t;"
    )]
    [TestCase("System.Collections.Generic.List<(int, string)> v", "var t = 0; foreach (var (a, b) in v) { t += a; } return t;")]
    [TestCase("(int, string)[] v", "var t = 0; foreach (var (a, b) in v) { t += a; } return t;")]
    [TestCase("System.Collections.Generic.KeyValuePair<int, string>[] v", "var t = 0; foreach (var (a, b) in v) { t += a; } return t;")]
    [TestCase("System.Version[] v", "var t = 0; foreach (var (a, b) in v) { t += a; } return t;")]
    [TestCase("System.Collections.Generic.List<Pt> v", "var t = 0; foreach (var (a, b) in v) { t += a; } return t;")]
    [TestCase("Pt v, int a", "(a, _) = v; return a;")]
    [TestCase("Pair v, int a", "var (x, y) = v; (a, _) = v; return x + a + y;")]
    [TestCase("Pt v", "int[] z = new int[2]; (z[0], z[1]) = v; return z[0];")]
    [TestCase("Pair v, int[] z", "(z[0], z[1]) = v; return z[0];")]
    [TestCase("Pt v, int[] z, int i, int j", "(z[i++], z[j]) = v; return z[0];")]
    [TestCase("Pt v, int a", "int[] z = new int[1]; (z[0], a) = v; return z[0] + a;")]
    public void TheDeconstructionLowers(string parameter, string body)
    {
        using var subject = TypedProgramSubject.Create("int Target(" + parameter + ") { " + body + " }", Types, admitsUnknownCalls: true);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("System.Random v", "var (a, b) = v; return a;")]
    [TestCase("Loose v", "var (a, b) = v; return a;")]
    [TestCase("Pt v", "var (a, b) = __refvalue(__makeref(v), Pt); return a;")]
    [TestCase("Pt v", "long a; int b; (a, b) = v; return b;")]
    [TestCase("Pt v", "int[] z = new int[2]; var r = (z[0], z[1]) = v; return z[0];")]
    [TestCase("Pt v, int a", "int[] z = new int[1]; System.Func<int> f = () => a; (z[0], a) = v; return f();")]
    [TestCase("Loose v", "int[] z = new int[2]; (z[0], z[1]) = v; return z[0];")]
    [TestCase("System.Collections.Generic.List<(Pt, int)> v", "var t = 0; foreach (var ((a, b), c) in v) { t += a; } return t;")]
    [TestCase("System.Collections.Generic.List<(long, int)> v", "var t = 0; foreach ((object a, int b) in v) { t += b; } return t;")]
    [TestCase("Pt v, int a", "System.Func<int> f = () => a; (a, _) = v; return f();")]
    [TestCase("System.Random v", "return v is (1, 2) ? 1 : 0;")]
    public void TheDeconstructionKeepsTheRefusal(string parameter, string body)
    {
        using var subject = TypedProgramSubject.Create("int Target(" + parameter + ") { " + body + " }", Types, admitsUnknownCalls: true);

        Assert.That(Lower(subject).IsExact, Is.False);
    }

    [TestCase("void Target(Pt p) { (X, Y) = p; } int X; int Y;", true)]
    [TestCase("void Target(Pt p) { (Auto, Y) = p; } int Auto { get; set; } int Y;", true)]
    [TestCase("void Target(Pt p, int a) { (Auto, a) = p; } int Auto { get; set; }", true)]
    [TestCase("int Target(Pt p) { var r = (X, Y) = p; return X; } int X; int Y;", false)]
    public async Task InstanceMemberTargetsInCustomDeconstruction(string member, bool admitted)
    {
        var tree = CSharpSyntaxTree.ParseText(Types + "public sealed class Subject { " + member + " }");
        var compilation = CSharpCompilation.Create(
            "Subject",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static m => m.Identifier.ValueText == "Target");
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(method)!)
        {
            Compilation = compilation,
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(method, model)!,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task ConstructorReadOnlyFieldTargetsLowerInCustomDeconstruction()
    {
        var tree = CSharpSyntaxTree.ParseText(
            Types + "public sealed class Subject { readonly int _rx; readonly int _ry; public Subject(Pt p) { (_rx, _ry) = p; } }"
        );
        var compilation = CSharpCompilation.Create(
            "Subject",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var ctor = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ConstructorDeclarationSyntax>()
            .Single();
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(ctor)!)
        {
            Compilation = compilation,
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(ctor, model)!,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase(
        "public sealed class Subject { readonly int _rx; readonly int _ry; public Pt P { init { (_rx, _ry) = value; } } }", true
    )]
    [TestCase("public sealed class Subject { volatile int _rx; volatile int _ry; public Pt P { init { (_rx, _ry) = value; } } }", false)]
    public async Task ReadonlyFieldTupleTargetsRequireConstructorOrInitAccess(string member, bool admitted)
    {
        var tree = CSharpSyntaxTree.ParseText(Types + member);
        var compilation = CSharpCompilation.Create(
            "Subject",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var root = await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken);
        Microsoft.CodeAnalysis.SyntaxNode node = root.DescendantNodes().OfType<Microsoft.CodeAnalysis.CSharp.Syntax.AccessorDeclarationSyntax>().Single();
        var method = (IMethodSymbol)model.GetDeclaredSymbol(node)!;
        var context = new TotalLoweringContext(new IrFactory(), method)
        {
            Compilation = compilation,
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(node, model)!,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void TheMethodRunsOnce()
    {
        using var subject = TypedProgramSubject.Create("int Target(Pt v) { var (a, b) = v; return a; }", Types);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();

        Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.EqualTo(1));
    }

    [Test]
    public void ArrayTargetDeconstructionChecksAddressesBeforeCallAndWritesElements()
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(Pt v, int[] z, int i, int j) { (z[i++], z[j]) = v; }",
            Types
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();
        var callIndex = instructions.IndexOf(instructions.OfType<IrCallInstruction>().Single());

        Assert.That(callIndex, Is.GreaterThan(0));
        Assert.That(
            instructions.Take(callIndex).OfType<IrThrowInstruction>().Any(static t => t.ExceptionKind == IrExceptionKind.IndexOutOfRange),
            Is.True
        );
        Assert.That(
            instructions.Take(callIndex).OfType<IrThrowInstruction>().Any(static t => t.ExceptionKind == IrExceptionKind.NullReference),
            Is.True
        );
        Assert.That(
            instructions.OfType<IrWriteInstruction>().Count(static write => write.Region == IrWriteRegion.Element),
            Is.EqualTo(2)
        );
    }

    [Test]
    public void CovariantArrayTargetDeconstructionChecksArrayTypeMismatchBeforeCall()
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(Box b, object[] z) { (z[0], z[1]) = b; }",
            "public sealed class Box { public void Deconstruct(out object x, out object y) { x = null; y = null; } }"
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();
        var callIndex = instructions.IndexOf(
            instructions.OfType<IrCallInstruction>().Single(c => subject.Factory.GetString(subject.Factory.GetMemberInfo(c.Member).Name).Contains("Deconstruct", StringComparison.Ordinal))
        );

        Assert.That(
            instructions.Take(callIndex).OfType<IrThrowInstruction>().Count(static t => t.ExceptionKind == IrExceptionKind.Unknown),
            Is.GreaterThanOrEqualTo(2)
        );
        Assert.That(
            instructions.OfType<IrWriteInstruction>().Count(static write => write.Region == IrWriteRegion.Element),
            Is.EqualTo(2)
        );
    }

    [Test]
    public void ArrayTargetDeconstructionPinningSurvivesReceiverReassignmentInValue()
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(Pt v, int[] z, int i) { (z[i], z[1]) = Replace(z = null, v); } static Pt Replace(int[] other, Pt v) => v;",
            Types
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();
        Assert.That(
            instructions.OfType<IrWriteInstruction>().Count(static write => write.Region == IrWriteRegion.Element),
            Is.EqualTo(2)
        );
    }

    private static FrontendProgramLoweringResult Lower(TypedProgramSubject subject)
    {
        return RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
    }
}
