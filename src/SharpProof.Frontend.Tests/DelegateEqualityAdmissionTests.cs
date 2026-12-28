using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DelegateEqualityAdmissionTests
{
    [TestCase("System.Action left, System.Action right", "left == right", false)]
    [TestCase("System.Action left, System.Action right", "left != right", false)]
    [TestCase("System.Delegate left, System.Delegate right", "left == right", false)]
    [TestCase("System.MulticastDelegate left, System.MulticastDelegate right", "left != right", true)]
    [TestCase("System.Delegate left, System.Action right", "left != right", true)]
    [TestCase("object left, System.Action right", "left == right", true)]
    [TestCase("System.Action left, object right", "left != right", true)]
    [TestCase("System.Action left", "left == null", true)]
    [TestCase("System.Action left", "null != left", true)]
    [TestCase("System.Action left", "left == default(System.Action)", true)]
    [TestCase("System.Delegate left", "left != null", true)]
    [TestCase("System.MulticastDelegate left", "left == null", true)]
    [TestCase("System.Action left, System.Action right", "(object)left == (object)right", true)]
    [TestCase("object left, object right", "left != right", true)]
    public async Task BodyAndClauseRespectBoundEquality(string parameters, string expression, bool exact)
    {
        System.ArgumentNullException.ThrowIfNull(parameters);
        System.ArgumentNullException.ThrowIfNull(expression);

        using var subject = TypedProgramSubject.Create("bool Target(" + parameters + ") => " + expression + ";");
        var tree = subject.Compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single()
            .ExpressionBody!.Expression;
        var operation = subject.Compilation.GetSemanticModel(tree).GetOperation(syntax)!;

        Assert.That(CSharpOperationSemantics.IsUnmodeledDelegateEquality((IBinaryOperation)operation), Is.EqualTo(!exact));

        var clause = new RoslynTotalExpressionLowerer(subject.Context).LowerClause(operation);
        var body = subject.Lower();

        Assert.That(clause.Classification.IsExact, Is.EqualTo(exact), "clause: " + clause.Classification.Abstention);
        Assert.That(body.IsExact, Is.EqualTo(exact), "body: " + body.Classification.Abstention);
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.EqualTo(exact), "opaque-call body");
    }

    [TestCase("System.Delegate")]
    [TestCase("System.MulticastDelegate")]
    public async Task GenericDelegateConstraintsDoNotBecomeIdentityComparisons(string constraint)
    {
        System.ArgumentNullException.ThrowIfNull(constraint);

        using var subject = TypedProgramSubject.Create("bool Target<T>(T left, T right) where T : " + constraint + " => left == right;");
        var tree = subject.Compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single()
            .ExpressionBody!.Expression;
        var operation = subject.Compilation.GetSemanticModel(tree).GetOperation(syntax)!;

        Assert.That(CSharpOperationSemantics.IsUnmodeledDelegateEquality((IBinaryOperation)operation), Is.True);

        var clause = new RoslynTotalExpressionLowerer(subject.Context).LowerClause(operation);

        Assert.That(clause.Classification.IsExact, Is.False);
        Assert.That(subject.Lower().IsExact, Is.False);
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public async Task UserDefinedOperatorWithADelegateOperandIsNotDelegateEquality()
    {
        const string widget =
            "public sealed class Widget { public static bool operator ==(Widget a, System.Action b) => false; "
            + "public static bool operator !=(Widget a, System.Action b) => true; "
            + "public override bool Equals(object value) => false; public override int GetHashCode() => 0; }";
        using var subject = TypedProgramSubject.Create("bool Target(Widget left, System.Action right) => left == right;", widget);
        var tree = subject.Compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static method => method.Identifier.ValueText == "Target");
        var binary = (IBinaryOperation)subject.Compilation.GetSemanticModel(tree).GetOperation(syntax.ExpressionBody!.Expression)!;

        Assert.That(CSharpOperationSemantics.IsUnmodeledDelegateEquality(binary), Is.False);
    }

    [Test]
    public async Task ClassConstrainedGenericEqualityIsBoundAsReferenceIdentity()
    {
        using var subject = TypedProgramSubject.Create("bool Target<T>(T left, T right) where T : class => left == right;");
        var tree = subject.Compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single()
            .ExpressionBody!.Expression;
        var binary = (IBinaryOperation)subject.Compilation.GetSemanticModel(tree).GetOperation(syntax)!;

        Assert.That(CSharpOperationSemantics.IsUnmodeledDelegateEquality(binary), Is.False);
    }

    [Test]
    public async Task MetadataOperatorWithOneDelegateOperandRemainsAnOpaqueCall()
    {
        const string widget =
            "public sealed class Widget { public static bool operator ==(Widget a, System.Action b) => true; "
            + "public static bool operator !=(Widget a, System.Action b) => false; "
            + "public override bool Equals(object value) => false; public override int GetHashCode() => 0; }";
        var library = CSharpCompilation.Create(
            "WidgetLibrary",
            [CSharpSyntaxTree.ParseText(widget)],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        using var image = new MemoryStream();

        Assert.That(library.Emit(image).Success, Is.True);

        var tree = CSharpSyntaxTree.ParseText("public static class C { public static bool Target(Widget a, System.Action b) => a == b; }");
        var compilation = CSharpCompilation.Create(
            "WidgetConsumer",
            [tree],
            TestMetadataReferences.Platform.Concat([MetadataReference.CreateFromImage(image.ToArray())]),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        Assert.That(compilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);

        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var model = compilation.GetSemanticModel(tree);
        var binary = (IBinaryOperation)model.GetOperation(syntax.ExpressionBody!.Expression)!;

        Assert.That(binary.OperatorMethod!.DeclaringSyntaxReferences.IsEmpty, Is.True);

        var context = new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(syntax)!);
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(syntax, model)!,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }
}
