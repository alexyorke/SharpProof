using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A user-defined conversion declared in another assembly is a call to its static conversion method, made once the operand has
// been evaluated: `"name"` as an XName is `XName.op_Implicit("name")`. It is an unknown call like any other metadata call. A
// conversion whose source declares it, a lifted one, and one with a standard conversion around the call stay unlowered.
[TestFixture]
public sealed class MetadataConversionCallLoweringTests
{
    [Test]
    public async Task AnExternalStructConversionRunsOnlyOnThePresentBranch()
    {
        const string declaration = "public readonly struct Header { public static implicit operator string(Header value) => \"text\"; }";
        var options = new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary);
        var library = CSharpCompilation.Create(
            "HeaderLibrary",
            [CSharpSyntaxTree.ParseText(declaration)],
            TestMetadataReferences.Platform,
            options
        );
        using var image = new MemoryStream();

        Assert.That(library.Emit(image).Success, Is.True);

        var tree = CSharpSyntaxTree.ParseText("public static class C { public static string Target(Header? value) => value; }");
        var compilation = CSharpCompilation.Create(
            "Consumer",
            [tree],
            TestMetadataReferences.Platform.Add(MetadataReference.CreateFromImage(image.ToArray())),
            options
        );
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!);
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(syntax, model)!,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();

        Assert.That(calls, Has.Length.EqualTo(1));
        Assert.That(IrOpaqueCallSite.Effects(context.Factory, calls[0].Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("object Target(System.Xml.Linq.XElement e) { return e.Attribute(\"name\"); }", 2)]
    [TestCase("object Target(System.Xml.Linq.XElement e) { return e.Element(\"a\"); }", 2)]
    [TestCase("object Target(string s) { System.Xml.Linq.XName name = s; return name; }", 1)]
    [TestCase("object Target() { System.Xml.Linq.XName name = \"x\"; return name; }", 1)]
    [TestCase("object Target(string s) { return (System.Xml.Linq.XName)s; }", 1)]
    [TestCase("object Target() { return new System.Xml.Linq.XElement(\"caps\"); }", 2)]
    [TestCase("object Target(string s) { return s == null ? null : (System.Xml.Linq.XName)s; }", 1)]
    [TestCase("int Target(System.Xml.Linq.XElement e) { return (int)e; }", 1)]
    [TestCase("bool Target(System.Xml.Linq.XElement e) { return (bool)e; }", 1)]
    [TestCase("string Target(System.Xml.Linq.XElement e) { return (string)e; }", 1)]
    [TestCase("object Target(string s) { System.Xml.Linq.XNamespace ns = s; return ns; }", 1)]
    public void AMetadataConversionIsOneUnknownCall(string members, int calls)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var opaque = OpaqueMembers(subject, lowering);

        Assert.That(opaque, Has.Length.EqualTo(calls), string.Join(", ", opaque));
        Assert.That(opaque.Count(static member => member.Contains("op_", StringComparison.Ordinal)), Is.GreaterThanOrEqualTo(1));
    }

    // The operand is evaluated, with its effects and its faults, before the conversion's call.
    [Test]
    public void TheOperandIsEvaluatedBeforeTheConversion()
    {
        using var subject = TypedProgramSubject.Create(
            "object Target() { System.Xml.Linq.XName name = System.Environment.GetEnvironmentVariable(\"A\"); return name; }"
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var members = OpaqueMembers(subject, lowering);

        Assert.That(members, Has.Length.EqualTo(2));
        using (Assert.EnterMultipleScope())
        {
            Assert.That(members[0], Does.Contain("GetEnvironmentVariable"));
            Assert.That(members[1], Does.Contain("op_Implicit"));
        }
    }

    // A conversion in a loop, a branch and an argument list is one call each time it runs.
    [Test]
    public void AConversionInAnArgumentListIsEvaluatedInOrder()
    {
        using var subject = TypedProgramSubject.Create(
            "object Target(System.Xml.Linq.XElement e, string a, string b) { return new System.Xml.Linq.XElement(a, e.Attribute(b)); }"
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var members = OpaqueMembers(subject, lowering);

        // The `a` conversion, the `b` conversion, `Attribute`, then the constructor.
        Assert.That(members, Has.Length.EqualTo(4), string.Join(", ", members));
    }

    // An unknown call may do anything: all effects.
    [Test]
    public void TheConversionMayDoAnything()
    {
        using var subject = TypedProgramSubject.Create("object Target(string s) { System.Xml.Linq.XName name = s; return name; }");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var call = lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    // Opaque calls are not admitted: the conversion stays unlowered, as a metadata call does.
    [Test]
    public void WithoutOpaqueCallsTheConversionIsNotLowered()
    {
        using var subject = TypedProgramSubject.Create("object Target(string s) { System.Xml.Linq.XName name = s; return name; }");

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }

    // An operand that cannot be lowered leaves the conversion unlowered, and no call is made.
    [Test]
    public void AnOperandTheModelCannotLowerLeavesTheConversionUnlowered()
    {
        using var subject = TypedProgramSubject.Create(
            "object Target(int x) { System.Xml.Linq.XName name = ((nint)x + 1).ToString(); return name; }"
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.False);
        Assert.That(
            OpaqueMembers(subject, lowering).Where(static member => member.Contains("op_Implicit", StringComparison.Ordinal)),
            Is.Empty
        );
    }

    // The same operand under an operator of another assembly leaves the operator unlowered too.
    [Test]
    public void AnOperandTheModelCannotLowerLeavesAMetadataOperatorUnlowered()
    {
        using var subject = TypedProgramSubject.Create(
            "bool Target(System.Xml.Linq.XName name, int x) { return name == ((nint)x + 1).ToString(); }"
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.False);
        Assert.That(
            OpaqueMembers(subject, lowering).Where(static member => member.Contains("op_Equality", StringComparison.Ordinal)),
            Is.Empty
        );
    }

    // A callee holding the conversion is expanded.
    [Test]
    public void ACalleesConversionBinds()
    {
        const string member = "object Target(Box box, string s) { return box.Run(s); }";
        const string types = "public sealed class Box { public object Run(string s) { System.Xml.Linq.XName name = s; return name; } }";
        using var subject = TypedProgramSubject.Create(member, types);
        var session = TotalSourceCallSession.CreatePrepared(
            subject.Compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        var lowered = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session).Lower(
            subject.Graph
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    // The body being verified admits it as one unknown call.
    [Test]
    public void TheVerifiedBodyAdmitsAConversion()
    {
        using var subject = TypedProgramSubject.Create("object Target(string s) { System.Xml.Linq.XName name = s; return name; }");
        var session = TotalSourceCallSession.CreatePrepared(
            subject.Compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        var lowered = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session).Lower(
            subject.Graph
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(OpaqueMembers(subject, lowered), Has.Length.EqualTo(1));
    }

    // A scalar operand and a struct result are values too.
    [Test]
    public void AStructResultIsAnUnknownValue()
    {
        using var subject = TypedProgramSubject.Create("string Target(int n) { System.Index i = n; return i.ToString(); }");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(OpaqueMembers(subject, lowering), Has.Length.EqualTo(2));
    }

    // The conversion the source declares runs its body, a lifted one is not a call of the method, and a conversion to a
    // by-reference struct has no value to hold.
    [TestCase("object Target(int? n) { Wrapper w = n; return w; }")]
    [TestCase("object Target(int? n) { System.Index? i = n; return i; }")]
    [TestCase("int Target(string s) { System.ReadOnlySpan<char> span = s; return span.Length; }")]
    public void AnotherConversionIsNotAMetadataCall(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(
            members,
            "public readonly struct Wrapper { public readonly int Value; public Wrapper(int value) { Value = value; } public static implicit operator Wrapper(int? n) => new Wrapper(n ?? 0); }"
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(
            OpaqueMembers(subject, lowering).Where(static member => member.Contains("op_Implicit", StringComparison.Ordinal)),
            Is.Empty
        );
    }

    private static ImmutableArray<string> OpaqueMembers(TypedProgramSubject subject, FrontendProgramLoweringResult lowering)
    {
        return
        [
            .. lowering
                .Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrCallInstruction>()
                .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name))
                .Where(static name => name.StartsWith("opaque-call:", StringComparison.Ordinal))
                .Select(static name => name["opaque-call:".Length..]),
        ];
    }
}
