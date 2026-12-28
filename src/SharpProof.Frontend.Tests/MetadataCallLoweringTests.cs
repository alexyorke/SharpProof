using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// Calls into another assembly whose body is expanded: their arguments, and the obligations they record.
[TestFixture]
public sealed class MetadataCallLoweringTests
{
    private const string Library = "public static class Library { public static void Text(object value) { } " +
        "public static void Items(object[] values) { } public static void Counted(int count, object[] values) { } } " +
        "public sealed class Scale { public static int operator *(Scale scale, int value) => value; }";

    [TestCase("metadata", true)]
    [TestCase("exported", true)]
    [TestCase("metadata", false)]
    [TestCase("exported", false)]
    public void BinaryOperatorRetainsItsObligation(string kind, bool nameable)
    {
        System.ArgumentNullException.ThrowIfNull(kind);
        var result = Lower("Scale scale = null; return scale * 1;", kind, nameable, opaqueCalls: true).Lowering;
        Assert.That(result.IsExact, Is.EqualTo(nameable), result.Classification.Abstention.ToString());
        if (nameable)
        { Assert.That(result.CallPreconditions, Has.Count.EqualTo(1)); }
    }

    [TestCase("source")]
    [TestCase("metadata")]
    [TestCase("exported")]
    public void AnObligationThatCanBeNamedKeepsTheCallExact(string kind)
    {
        System.ArgumentNullException.ThrowIfNull(kind);

        var lowering = Lower("Library.Text(s)", kind, nameable: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    // A clause without a source position, or evidence that is not a digest, cannot be named; the call is then not proved.
    [TestCase("source")]
    [TestCase("metadata")]
    [TestCase("exported")]
    public void AnObligationThatCannotBeNamedIsNotDropped(string kind)
    {
        System.ArgumentNullException.ThrowIfNull(kind);

        Assert.That(Lower("Library.Text(s)", kind, nameable: false).IsExact, Is.False);
    }

    [TestCase("Library.Text(s)", true)]
    [TestCase("string[] items = null; Library.Text(items)", true)]
    [TestCase("Library.Text(new string[1])", true)]
    [TestCase("Library.Items(new object[1])", true)]
    // A covariant array argument is not lowered for the expansion, and creating it closes the block.
    [TestCase("Library.Items(new string[1])", false)]
    public void AnArgumentLowersWithItsCall(string call, bool exact)
    {
        System.ArgumentNullException.ThrowIfNull(call);

        var lowering = Lower(call, "source", nameable: true);

        Assert.That(lowering.IsExact, Is.EqualTo(exact), lowering.Classification.Abstention.ToString());
    }

    // A call that is not expanded is lowered as an unknown call, which lowers the arguments again. An argument
    // that stores must not be lowered twice: the unknown call would count its effect a second time.
    [TestCase("int x = 0; string[] items = null; Library.Counted(x++, items); return x;", false)]
    [TestCase("int x = 0; Library.Counted(x++, new string[1]); return x;", false)]
    [TestCase("int x = 0; Library.Counted(0, new string[1]); return x;", false)]
    [TestCase("int x = 0; string[] items = null; Library.Counted(x, items); return x;", true)]
    public void AnArgumentEffectRunsOnce(string body, bool exact)
    {
        System.ArgumentNullException.ThrowIfNull(body);

        var lowering = Lower(body, "source", nameable: true, opaqueCalls: true).Lowering;

        Assert.That(lowering.IsExact, Is.EqualTo(exact), lowering.Classification.Abstention.ToString());
    }

    private static FrontendProgramLoweringResult Lower(string call, string kind, bool nameable)
    {
        return Lower(call + "; return 0;", kind, nameable, opaqueCalls: false).Lowering;
    }

    private static (FrontendProgramLoweringResult Lowering, IrFactory Factory) Lower(string body, string kind, bool nameable,
        bool opaqueCalls)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var library = CSharpCompilation.Create("Library", [CSharpSyntaxTree.ParseText(Library, cancellationToken: token)],
            TestMetadataReferences.Platform, new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        using var image = new System.IO.MemoryStream();
        Assert.That(library.Emit(image, cancellationToken: token).Success, Is.True);
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Subject { public static int Target(string s) { " + body + " } }", path: "subject.cs",
            cancellationToken: token);
        var compilation = CSharpCompilation.Create("Subject", [tree],
            TestMetadataReferences.Platform.Append(MetadataReference.CreateFromImage(image.ToArray())),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        var syntax = tree.GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax, token)!);
        var digest = nameable ? new string('a', 64) : "not-a-digest";
        return (RoslynProgramLowering.LowerCandidate(ControlFlowGraph.Create(syntax, model, token)!, context, static _ => true,
            static (method, _) => method.ContainingType.Name != "Library" ? null
                : new TotalIlBody(method, new string('0', 64), "library", [], true, 0, [new(0, "Ret", 0)]),
            token, opaqueCalls: opaqueCalls, prepareMetadataCallee: frame =>
            {
                var factory = frame.Factory;
                var holds = factory.Boolean(true);
                // Only the call's own site has a source position.
                var site = kind == "source" && nameable ? context.Site(model.GetOperation(syntax, token)!) : factory.CreateOperation("clause");
                if (kind == "source")
                { frame.SourceCallPreconditions = [new(holds, holds, site)]; }
                else if (kind == "exported")
                { frame.ExportedCallPreconditions = [new(holds, holds, site, origin: digest, digest)]; }
                else
                {
                    var image = new TotalMetadataImage(frame.Target, new string('0', 64), "library", string.Empty, []);
                    var evidence = new TotalIlClosedAttribute(1, 0, 1, 1, 1, 1, "attribute", "constructor", "kind", [], [], 0, 0);
                    frame.MetadataCallPreconditions = [new(holds, holds, site, image, evidence, digest)];
                }
                return true;
            }), context.Factory);
    }
}
