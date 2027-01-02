using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class MetadataCallLoweringTests
{
    private const string Library =
        "public static class Library { public static void Text(object value) { } "
        + "public static void Items(object[] values) { } public static void Counted(int count, object[] values) { } } "
        + "public sealed class Scale { public static int operator *(Scale scale, int value) => value; }"
        + "public sealed class Recorder { public Recorder(int count, params int[] samples) { } "
        + "public static void Record(int count, params int[] samples) { } }";

    [TestCase("Recorder.Record(2, 10, 20)")]
    [TestCase("Recorder.Record(2)")]
    [TestCase("Recorder.Record(samples: new[] { 10, 20 }, count: 2)")]
    [TestCase("new Recorder(2, 10, 20)")]
    public void ParamsArgumentsRetainTheMetadataObligation(string call)
    {
        var result = Lower(call + "; return 0;", "metadata", nameable: true, opaqueCalls: true).Lowering;

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        Assert.That(result.CallPreconditions, Has.Count.EqualTo(1));
    }

    [TestCase("metadata", true)]
    [TestCase("exported", true)]
    [TestCase("metadata", false)]
    [TestCase("exported", false)]
    public void BinaryOperatorRetainsItsObligation(string kind, bool nameable)
    {
        ArgumentNullException.ThrowIfNull(kind);

        var result = Lower("Scale scale = null; return scale * 1;", kind, nameable, opaqueCalls: true).Lowering;

        Assert.That(result.IsExact, Is.EqualTo(nameable), result.Classification.Abstention.ToString());
        if (nameable)
        {
            Assert.That(result.CallPreconditions, Has.Count.EqualTo(1));
        }
    }

    [TestCase("source")]
    [TestCase("metadata")]
    [TestCase("exported")]
    public void AnObligationThatCanBeNamedKeepsTheCallExact(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);

        var lowering = Lower("Library.Text(s)", kind, nameable: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("source")]
    [TestCase("metadata")]
    [TestCase("exported")]
    public void AnObligationThatCannotBeNamedIsNotDropped(string kind)
    {
        ArgumentNullException.ThrowIfNull(kind);

        Assert.That(Lower("Library.Text(s)", kind, nameable: false).IsExact, Is.False);
    }

    [TestCase("Library.Text(s)", true)]
    [TestCase("string[] items = null; Library.Text(items)", true)]
    [TestCase("Library.Text(new string[1])", true)]
    [TestCase("Library.Items(new object[1])", true)]
    [TestCase("Library.Items(new string[1])", false)]
    public void AnArgumentLowersWithItsCall(string call, bool exact)
    {
        ArgumentNullException.ThrowIfNull(call);

        var lowering = Lower(call, "source", nameable: true);

        Assert.That(lowering.IsExact, Is.EqualTo(exact), lowering.Classification.Abstention.ToString());
    }

    [TestCase("int x = 0; string[] items = null; Library.Counted(x++, items); return x;", false)]
    [TestCase("int x = 0; Library.Counted(x++, new string[1]); return x;", false)]
    [TestCase("int x = 0; Library.Counted(0, new string[1]); return x;", false)]
    [TestCase("int x = 0; string[] items = null; Library.Counted(x, items); return x;", true)]
    public void AnArgumentEffectRunsOnce(string body, bool exact)
    {
        ArgumentNullException.ThrowIfNull(body);

        var lowering = Lower(body, "source", nameable: true, opaqueCalls: true).Lowering;

        Assert.That(lowering.IsExact, Is.EqualTo(exact), lowering.Classification.Abstention.ToString());
    }

    [TestCase(
        "public static bool Map(System.ReadOnlySpan<char> input, out int n) { n = 42; return true; }",
        "bool Target(System.ReadOnlySpan<char> input, out int n) => External.Map(input, out n);",
        true
    )]
    [TestCase(
        "public static void Write<T>(System.Span<T> input, out int n) => n = 42;",
        "void Target(System.Span<int> input, int[] counts) => External.Write(input, out counts[0]);",
        true
    )]
    [TestCase("public static void Update(scoped ref int n) => n++;", "void Target(ref int n) => External.Update(ref n);", true)]
    [TestCase("public static void Update(ref int n) => n++;", "void Target(ref int n) => External.Update(ref n);", true)]
    [TestCase(
        "public static void Assign(out System.Span<int> data) => data = default;",
        "void Target(out System.Span<int> data) => External.Assign(out data);",
        true
    )]
    [TestCase(
        "public static void Swap<T>(ref T a, ref T b) { var t = a; a = b; b = t; }",
        "void Target(int[] items, int i, int j) => External.Swap(ref items[i], ref items[j]);",
        true
    )]
    [TestCase(
        "public static int Add(in int a, in int b) => a + b;",
        "int Target(int[] items, int n) => External.Add(items[0], n) + 1;",
        true
    )]
    [TestCase(
        "public static int Read(System.ReadOnlySpan<byte> input, ref int offset) => input[offset++];",
        "int Target(System.ReadOnlySpan<byte> input, int offset) => External.Read(input, ref offset);",
        true
    )]
    [TestCase(
        "public interface IRule { bool Apply(ref int state); }",
        "bool Target(External.IRule rule, int state) => rule.Apply(ref state);",
        true
    )]
    [TestCase(
        "public ref struct Cursor { public int Position; } public static int Next(ref Cursor cursor) => cursor.Position++;",
        "int Target(ref External.Cursor cursor) => External.Next(ref cursor);",
        true
    )]
    [TestCase(
        "public ref struct Cursor { public ref int Slot; } public static void Bind(ref int n, out Cursor cursor) => cursor = new Cursor { Slot = ref n };",
        "void Target(int n) => External.Bind(ref n, out _);",
        true
    )]
    [TestCase(
        "public ref struct Cursor { public int Position; public void Move(scoped ref int n) => Position = n; }",
        "void Target(int n) { scoped External.Cursor cursor = default; cursor.Move(ref n); }",
        true
    )]
    [TestCase(
        "public ref struct Cursor { public int Position; public void Move([System.Diagnostics.CodeAnalysis.UnscopedRef] ref int n) => Position = n; }",
        "void Target(int n) { scoped External.Cursor cursor = default; cursor.Move(ref n); }",
        true
    )]
    [TestCase("public static ref int Same(ref int n) => ref n;", "void Target(int n) => External.Same(ref n) = 1;", true)]
    [TestCase(
        "public static void Assign(out string text) => text = null;",
        "void Target(string[] items) => External.Assign(out items[0]);",
        true
    )]
    [TestCase(
        "public static ref int Expose(scoped ref int n) { n++; return ref field; } private static int field;",
        "int Target(ref int n) => External.Expose(ref n);",
        true
    )]
    public void MetadataFallbackDependsOnSignatureAndStorage(string member, string target, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(target);

        var token = TestContext.CurrentContext.CancellationToken;
        var (syntax, model) = Subject("public static class External { " + member + " }", target);
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax, token)!)
        {
            AdmitsReferenceParameters = true,
            AdmitsUnknownInitializerCalls = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(syntax, model, token)!,
            context,
            static _ => true,
            null,
            token,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
            Assert.That(calls, Is.Not.Empty);
            Assert.That(calls.Select(call => IrOpaqueCallSite.Effects(context.Factory, call.Operation)), Is.All.EqualTo(IrOpaqueCallEffects.All));
        }
    }

    private static (MethodDeclarationSyntax Syntax, SemanticModel Model) Subject(string librarySource, string target)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var library = CSharpCompilation.Create(
            "Library",
            [CSharpSyntaxTree.ParseText(librarySource, cancellationToken: token)],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var image = new System.IO.MemoryStream();
        Assert.That(library.Emit(image, cancellationToken: token).Success, Is.True);
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Subject { public static " + target + " }",
            path: "subject.cs",
            cancellationToken: token
        );
        var compilation = CSharpCompilation.Create(
            "Subject",
            [tree],
            TestMetadataReferences.Platform.Append(MetadataReference.CreateFromImage(image.ToArray())),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var syntax = tree.GetRoot(token).DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        Assert.That(
            compilation.GetDiagnostics(token).Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error),
            Is.Empty
        );
        return (syntax, model);
    }

    private static FrontendProgramLoweringResult Lower(string call, string kind, bool nameable)
    {
        return Lower(call + "; return 0;", kind, nameable, opaqueCalls: false).Lowering;
    }

    private static (FrontendProgramLoweringResult Lowering, IrFactory Factory) Lower(
        string body,
        string kind,
        bool nameable,
        bool opaqueCalls
    )
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var (syntax, model) = Subject(Library, "int Target(string s) { " + body + " }");
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax, token)!);
        var digest = nameable ? new string('a', 64) : "not-a-digest";
        return (
            RoslynProgramLowering.LowerCandidate(
                ControlFlowGraph.Create(syntax, model, token)!,
                context,
                static _ => true,
                static (method, _) =>
                    method.ContainingType.Name != "Library"
                        ? null
                        : new TotalIlBody(method, new string('0', 64), "library", [], true, 0, [new(0, "Ret", 0)]),
                token,
                resolveScalarModel: method =>
                    method is { ContainingType.SpecialType: SpecialType.System_Array, Name: "Empty", Parameters.IsEmpty: true }
                        ? new(0, _ => CSharpOperationSemantics.ArrayEmpty(context.Factory, context.Type(method.ReturnType)),
                            effects: IrOpaqueCallEffects.Allocates)
                        : null,
                opaqueCalls: opaqueCalls,
                prepareMetadataCallee: frame =>
                {
                    var factory = frame.Factory;
                    var holds = factory.Boolean(true);
                    var site =
                        kind == "source" && nameable ? context.Site(model.GetOperation(syntax, token)!) : factory.CreateOperation("clause");
                    if (kind == "source")
                    {
                        frame.SourceCallPreconditions = [new(holds, holds, site)];
                    }
                    else if (kind == "exported")
                    {
                        frame.ExportedCallPreconditions = [new(holds, holds, site, origin: digest, digest)];
                    }
                    else
                    {
                        var image = new TotalMetadataImage(frame.Target, new string('0', 64), "library", string.Empty, []);
                        var evidence = new TotalIlClosedAttribute(1, 0, 1, 1, 1, 1, "attribute", "constructor", "kind", [], [], 0, 0);
                        frame.MetadataCallPreconditions = [new(holds, holds, site, image, evidence, digest)];
                    }
                    return true;
                }
            ),
            context.Factory
        );
    }
}
