using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DynamicArrayTypeTestApiCoverageTests
{
    [TestCase("int Target(params dynamic[] values) => values.Length;", true)]
    [TestCase("bool Target(dynamic[] values) => values == null;", true)]
    [TestCase("dynamic[] Target(dynamic[] values) => values;", true)]
    [TestCase("object[] Target(dynamic[] values) => values;", true)]
    [TestCase("dynamic[] Target(object[] values) => values;", true)]
    [TestCase("int Target(dynamic[] values) => Length(values); static int Length(dynamic[] values) => values.Length;", true)]
    [TestCase("int Target(dynamic[,] values) => values.Length;", false)]
    [TestCase("int Target(dynamic[] values) => values[0].Count();", false)]
    public void DynamicVectorAdmissionUsesStaticArrayOperations(string method, bool exact)
    {
        ArgumentNullException.ThrowIfNull(method);

        using var subject = TypedProgramSubject.Create(method);
        var lowered = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: false);
        Assert.That(lowered.IsExact, Is.EqualTo(exact), lowered.Classification.Abstention.ToString());
    }

    [TestCase("dynamic[] first, object[] second")]
    [TestCase("object[] first, dynamic[] second")]
    public void DynamicAndObjectVectorsShareOneRuntimeTypeInEitherOrder(string parameters)
    {
        ArgumentNullException.ThrowIfNull(parameters);

        using var subject = TypedProgramSubject.Create("bool Target(" + parameters + ") => first == second;");
        var entries = subject.Context.Parameters.Select(binding => subject.Factory.GetVariableInfo(binding.Entry).Type).ToArray();
        Assert.That(entries[0], Is.EqualTo(entries[1]));
        Assert.That(subject.Factory.GetTypeInfo(entries[0]).ElementType, Is.EqualTo(subject.Factory.ObjectType));
        Assert.That(subject.LowerSourceCalls(arrayModels: true, opaqueCalls: false).IsExact, Is.True);
    }

    [Test]
    public async Task ActualDynamicArrayTestHasAClosedRuntimeElementDomain()
    {
        using var subject = TypedProgramSubject.Create(
            "bool Target(int value) => Helper(value); static bool Helper<T>(T value) => value is dynamic[];"
        );

        Assert.That(subject.Invoke([17]), Is.False);

        var tree = subject.Compilation.SyntaxTrees.Single();
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(syntax => syntax.Identifier.ValueText == "Helper");
        var operation = subject.Compilation.GetSemanticModel(tree).GetOperation(method.ExpressionBody!.Expression);

        Assert.That(operation, Is.AssignableTo<IIsTypeOperation>());

        var test = (IIsTypeOperation)operation!;

        Assert.That(test.ValueOperand.Type, Is.AssignableTo<ITypeParameterSymbol>());
        Assert.That(test.TypeOperand, Is.AssignableTo<IArrayTypeSymbol>());

        var array = (IArrayTypeSymbol)test.TypeOperand;

        Assert.That(array.IsSZArray, Is.True);
        Assert.That(array.ElementType.TypeKind, Is.EqualTo(TypeKind.Dynamic));
        Assert.That(CSharpOperationSemantics.OpaqueTypeTestOperand(test), Is.SameAs(test.ValueOperand));
        Assert.That(CSharpOperationSemantics.OpaqueTypeTestMayAllocate(test, subject.Compilation), Is.False);
    }
}
