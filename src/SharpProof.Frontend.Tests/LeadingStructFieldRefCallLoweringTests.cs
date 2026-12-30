using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// Slice A3 (family "call source class static [type-initializer]", baseline
// sole 13,710): a leading beforefieldinit static call whose by-reference
// argument is the address of a field chain rooted in an own struct value
// (local, parameter or this storage). Taking that address reads no contents
// and cannot fault, exactly like taking the address of the local or
// parameter itself, so the call can carry the unchecked initializer like
// the plain leading ref/out/in calls (#1571). Heap-object fields and array
// elements can still fault on null/bounds and stay rejected.
[TestFixture]
public sealed class LeadingStructFieldRefCallLoweringTests
{
    private const string Declarations = """
        public static class BeforeFieldInitParser
        {
            private static readonly int s_seed = System.Environment.ProcessorCount;
            public static void Step(ref int value) { value += s_seed; }
            public static bool TryParse(string text, out int value)
            {
                value = s_seed;
                return text != null;
            }
            public static int ReadIn(in int value) => value + s_seed;
        }
        public static class BeforeFieldInitParser<T>
        {
            private static readonly int s_seed = System.Environment.ProcessorCount;
            public static void Step(ref int value) { value += s_seed; }
            public static bool TryParse(string text, out int value)
            {
                value = s_seed;
                return text != null;
            }
            public static int ReadIn(in int value) => value + s_seed;
        }
        public struct Cell { public int N; }
        public struct InnerCell { public int N; }
        public struct OuterCell { public InnerCell Inner; }
        public class Box { public int Count; }
        """;

    [TestCase("void Target(Cell c) { var local = c; BeforeFieldInitParser.Step(ref local.N); }")]
    [TestCase("int Target(Cell c) { BeforeFieldInitParser.Step(ref c.N); return c.N; }")]
    [TestCase("bool Target(string s, Cell c) { var local = c; return BeforeFieldInitParser.TryParse(s, out local.N); }")]
    [TestCase("int Target(Cell c) { var local = c; return BeforeFieldInitParser.ReadIn(in local.N); }")]
    [TestCase("int Target(Cell c) => BeforeFieldInitParser.ReadIn(in c.N);")]
    [TestCase("void Target(OuterCell c) { var local = c; BeforeFieldInitParser.Step(ref local.Inner.N); }")]
    [TestCase("void Target(Cell c) { var local = c; BeforeFieldInitParser<int>.Step(ref local.N); }")]
    [TestCase("bool Target(string s, Cell c) { var local = c; return BeforeFieldInitParser<int>.TryParse(s, out local.N); }")]
    [TestCase("int Target(Cell c) { var local = c; return BeforeFieldInitParser<int>.ReadIn(in local.N); }")]
    public void LeadingCallsWithOwnStructFieldAddressesLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Declarations, admitsUnknownCalls: true);
        subject.Context.AdmitsReferenceParameters = true;
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static frame => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
    }

    [TestCase("void StepField() { BeforeFieldInitParser.Step(ref _cell.N); }")]
    [TestCase("int ReadField() => BeforeFieldInitParser.ReadIn(in _cell.N);")]
    [TestCase("bool ParseField(string s) => BeforeFieldInitParser.TryParse(s, out _cell.N);")]
    public async Task LeadingCallsWithThisStructFieldAddressesLowerExactly(string method)
    {
        ArgumentNullException.ThrowIfNull(method);

        var source = Declarations + "public sealed class Holder { private Cell _cell; public " + method + " }";
        var lowered = await LowerDeclaredMemberAsync(
            source, "Holder", method.Split('(')[0].Split(' ').Last(), TestContext.CurrentContext.CancellationToken);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
    }

    // Addresses that can fault (null heap receiver, bounds check) must stay
    // rejected around a leading unchecked initializer.
    [TestCase("bool Target(string s, Box b) => BeforeFieldInitParser.TryParse(s, out b.Count);")]
    [TestCase("void Target(int[] values) { BeforeFieldInitParser.Step(ref values[0]); }")]
    public void LeadingCallsWithFaultingFieldOrElementAddressesStayRejected(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Declarations, admitsUnknownCalls: true);
        subject.Context.AdmitsReferenceParameters = true;
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static frame => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.False, lowered.Classification.Abstention.ToString());
    }

    private static async Task<FrontendProgramLoweringResult> LowerDeclaredMemberAsync(
        string source,
        string typeName,
        string methodName,
        CancellationToken cancellationToken
    )
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), cancellationToken: cancellationToken);
        var compilation = CSharpCompilation.Create(
            "LeadingStructFieldSubject",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        var syntax = (await tree.GetRootAsync(cancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method =>
                method.Identifier.ValueText == methodName
                && method.Parent is TypeDeclarationSyntax parent
                && parent.Identifier.ValueText == typeName
            );
        var model = compilation.GetSemanticModel(tree);
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(syntax, cancellationToken)!)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        context.ModelReceiver();
        var graph = ControlFlowGraph.Create(syntax, model, cancellationToken)!;
        return RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, cancellationToken, opaqueCalls: true);
    }
}
