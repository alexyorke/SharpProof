using System.Numerics;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// Own-field increment/decrement/compound mutation lowered at the declaration
// root (struct constructor or instance method on the modeled receiver), where
// no copy-receiver storage exists. General rule: implicit-this target on a
// modeled struct owner with a modeled receiver; readonly fields only in
// constructors. Volatile fields (unmodeled owners), unmodeled owners, and
// generic owners are not modeled receivers and must still refuse.
[TestFixture]
public sealed class StructOwnFieldMutationRootLoweringTests
{
    [TestCase("var p = new DecPoint(5); return p.X;", "public struct DecPoint { public int X; public DecPoint(int x) { X = x; X--; } }")]
    [TestCase("var p = new DecPoint(5); return p.X;", "public struct DecPoint { public int X; public DecPoint(int x) { X = x; --X; } }")]
    [TestCase("var p = new DecPoint(5); return p.X;", "public struct DecPoint { public int X; public DecPoint(int x) { X = x; X++; } }")]
    [TestCase("var p = new DecPoint(5); return p.X;", "public struct DecPoint { public int X; public DecPoint(int x) { X = x; X += 2; } }")]
    [TestCase("var d = new Dur(-3); return d.Days;", "public readonly struct Dur { private readonly int days; public Dur(int d) { days = d; if (days < 0) { days--; } } public int Days => days; }")]
    [TestCase("var d = new Dur(3); return d.Days;", "public readonly struct Dur { private readonly int days; public Dur(int d) { days = d; if (days < 0) { days--; } } public int Days => days; }")]
    [TestCase("var p = new AutoPoint(5); return p.Y;", "public struct AutoPoint { public int Y { get; } public AutoPoint(int y) { Y = y; Y--; } }")]
    public void AStructConstructorOwnFieldMutationRunsLikeTheCompiledCode(string body, string types)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(types);

        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", types);
        var expected = subject.Invoke([]);
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var execution = subject.Execute(lowering, []);
        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), execution.Unsupported?.Detail);
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(
            execution.ReturnValue!.IntegerNumericValue,
            Is.EqualTo(new BigInteger(System.Convert.ToInt32(expected, System.Globalization.CultureInfo.InvariantCulture)))
        );
    }

    [TestCase("public struct Point { public int X; public void Dec() { X--; } }", "Point", "Dec")]
    [TestCase("public struct Point { public int X; public void Dec() { --X; } }", "Point", "Dec")]
    [TestCase("public struct Point { public int X; public void Dec() { X++; } }", "Point", "Dec")]
    [TestCase("public struct Point { public int X; public void Dec() { X += 2; } }", "Point", "Dec")]
    [TestCase("public struct Point { public int X; public void Dec() { X--; X--; } }", "Point", "Dec")]
    [TestCase("public struct Point { public int Y { get; set; } public void Dec() { Y--; } }", "Point", "Dec")]
    [TestCase("public struct Text { public string S; public void Dec() { S += \"x\"; } }", "Text", "Dec")]
    [TestCase("public struct Point { public int X; public Point(int x) { X = x; X--; } }", "Point", ".ctor")]
    [TestCase("public readonly struct Dur { private readonly int days; public Dur(int d) { days = d; if (days < 0) { days--; } } }", "Dur", ".ctor")]
    public async Task AnOwnFieldMutationOnAModeledReceiverLowersExactlyAtTheRoot(string source, string typeName, string methodName)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(typeName);
        ArgumentNullException.ThrowIfNull(methodName);

        var (_, lowered) = await LowerMethodAsync(source, typeName, methodName);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    // Neighbours that must still refuse: volatile fields make the owner
    // unmodeled, a Guid-bearing owner is unmodeled, and a generic owner has
    // no modeled receiver storage.
    [TestCase("public struct VPoint { public volatile int X; public int Y; public void Dec() { X--; } }", "VPoint", "Dec")]
    [TestCase("public struct Header { public int Kind; public System.Guid Id; public void Dec() { Kind--; } }", "Header", "Dec")]
    [TestCase("public struct Box<T> { public int X; public T Tag; public void Dec() { X--; } }", "Box`1", "Dec")]
    public async Task AnOwnFieldMutationOnAnUnmodeledReceiverStillRefuses(string source, string typeName, string methodName)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(typeName);
        ArgumentNullException.ThrowIfNull(methodName);

        var (_, lowered) = await LowerMethodAsync(source, typeName, methodName);

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public void AMutatingMethodOnAHeapStructPlaceStillRefuses()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() { var h = new Holder(new Point { X = 5 }); h.P.Dec(); return h.P.X; }",
            "public struct Point { public int X; public int Y; public void Dec() { X--; } } " +
            "public sealed class Holder { public Point P; public Holder(Point p) { P = p; } }");

        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.False);
    }

    private static async Task<(TotalLoweringContext Context, FrontendProgramLoweringResult Lowered)> LowerMethodAsync(
        string source, string typeName, string methodName)
    {
        using var subject = TypedProgramSubject.Create("int Target() => 0;", source);
        var method = subject.Compilation.GetTypeByMetadataName(typeName)!.GetMembers(methodName).OfType<IMethodSymbol>()
            .Single(candidate => !candidate.DeclaringSyntaxReferences.IsEmpty);
        var token = TestContext.CurrentContext.CancellationToken;
        var syntax = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(token);
        var model = subject.Compilation.GetSemanticModel(syntax.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(syntax, method, model, token)!;
        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);
        return (context, lowered);
    }
}
