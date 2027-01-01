using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class CSharpOperationSemanticsTests
{
    [TestCase(int.MinValue)]
    [TestCase(int.MinValue + 1)]
    [TestCase(-65536)]
    [TestCase(-1)]
    [TestCase(0)]
    [TestCase(1)]
    [TestCase(65536)]
    [TestCase(int.MaxValue)]
    public void Int32MathAbsRuleAgreesWithCompiledRuntime(int value)
    {
        using var subject = TypedProgramSubject.Create("int Target(int value) => System.Math.Abs(value);");
        var parameter = subject.Context.Parameters.Single().Current;
        var rule = CSharpOperationSemantics.Int32MathAbs(subject.Factory, subject.Factory.Variable(parameter));
        var interpreter = new IrInterpreter(subject.Factory);
        var environment = global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(
            parameter,
            subject.Value(parameter, value)
        );
        var runtime = subject.Invoke([value]);
        var overflow = interpreter.Evaluate(rule.Throws.Single().Condition, environment).Value!.Boolean;

        Assert.That(overflow, Is.EqualTo(runtime is OverflowException));
        Assert.That(rule.Throws.Single().Kind, Is.EqualTo(IrExceptionKind.Overflow));
        if (!overflow)
        {
            Assert.That(interpreter.Evaluate(rule.Value, environment).Value!.Integer, Is.EqualTo((int)runtime!));
        }
    }

    [TestCase("bool Target(bool value) => value;", true)]
    [TestCase("long Target(long value) => value;", 1L)]
    [TestCase("uint Target(uint value) => value;", 1U)]
    public async Task Int32MathAbsPureRuleRejectsActualTypedNonInt32Inputs(string members, object input)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.Invoke([input]), Is.EqualTo(input));

        var tree = subject.Compilation.SyntaxTrees.Single();
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var operation = subject.Compilation.GetSemanticModel(tree).GetOperation(method.ExpressionBody!.Expression)!;
        var ownedInput = new RoslynTotalExpressionLowerer(subject.Context).LowerClause(operation);

        Assert.That(ownedInput.Classification.IsExact, Is.True);

        var rule = CSharpOperationSemantics.Int32MathAbs(subject.Factory, ownedInput.Value);

        Assert.That(rule.Classification.IsExact, Is.False);
        Assert.That(rule.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedType));
        Assert.That(rule.Throws, Is.Empty);
        Assert.That(
            new IrInterpreter(subject.Factory)
                .Evaluate(rule.Value, global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty)
                .Value!.Boolean,
            Is.False
        );

        var lowering = subject.Lower();

        Assert.That(lowering.IsExact, Is.True);
        Assert.That(lowering.ConstructionLimitExceeded, Is.False);

        var replay = subject.Execute(lowering, [input]);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(
            input is bool boolean
                ? replay.ReturnValue!.Boolean == boolean
                : replay.ReturnValue!.IntegerNumericValue
                    == new System.Numerics.BigInteger(Convert.ToInt64(input, System.Globalization.CultureInfo.InvariantCulture)),
            Is.True
        );
    }

    [Test]
    public async Task InvalidOperationAbstainsBeforeItCanProduceAClauseValue()
    {
        var tree = CSharpSyntaxTree.ParseText("public class Subject { public int Target() => Missing(); }");
        var compilation = CSharpCompilation.Create("InvalidCall", [tree], TestMetadataReferences.Platform);
        var model = compilation.GetSemanticModel(tree);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var operation = model.GetOperation(method.ExpressionBody!.Expression)!;
        Assert.That(operation.Kind, Is.EqualTo(OperationKind.Invalid));
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(method)!) { Compilation = compilation };
        var clause = new RoslynTotalExpressionLowerer(context).LowerClause(operation);
        Assert.That(clause.Classification.Abstention, Is.EqualTo(FrontendAbstention.InvalidOperation));
        Assert.That(clause.SafeCondition, Is.TypeOf<IrBooleanTerm>());
        Assert.That(((IrBooleanTerm)clause.SafeCondition).Value, Is.False);
    }

    [TestCase("int Target(int a, int b) => checked(a + b);", int.MaxValue, 1)]
    [TestCase("int Target(int a, int b) => a / b;", 1, 0)]
    [TestCase("int Target(int a, int b) => a % b;", int.MinValue, -1)]
    [TestCase("byte Target(int a, int b) => checked((byte)a);", 256, 0)]
    public async Task SharedThrowClassificationCoversExecutedScalarFaults(string members, int a, int b)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);
        var tree = subject.Compilation.SyntaxTrees.Single();
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        ExpressionSyntax syntax = method.ExpressionBody!.Expression;
        while (syntax is CheckedExpressionSyntax checkedExpression)
        {
            syntax = checkedExpression.Expression;
        }
        var operation = subject.Compilation.GetSemanticModel(tree).GetOperation(syntax)!;
        var expression = new RoslynTotalExpressionLowerer(subject.Context).LowerClause(operation);
        var environment = ImmutableDictionaryCapture.Create(
            subject.Context.Parameters,
            binding => binding.Current,
            binding => subject.Value(binding.Current, binding.Parameter.Ordinal == 0 ? a : b)
        );

        Assert.That(subject.Invoke([a, b]), Is.InstanceOf<ArithmeticException>());
        Assert.That(expression.Classification.IsExact, Is.True);
        Assert.That(new IrInterpreter(subject.Factory).Evaluate(expression.SafeCondition, environment).Value!.Boolean, Is.False);
    }

    [TestCase("bool Target(int a, int b) => a / b == a / b;", 1, 0, false, true)]
    [TestCase("bool Target(int a, int b) => false && a / b > 0;", 1, 0, true, false)]
    [TestCase("bool Target(int a, int b) => true || a / b > 0;", 1, 0, true, true)]
    [TestCase("bool Target(int a, int b) => (a / b > 0) ? true : true;", 1, 0, false, true)]
    [TestCase("bool Target(int a, int b) => b == 0 ? true : a / b > 0;", 1, 0, true, true)]
    public async Task PureGuardPreservesTakenFaultsAfterValueFolding(string members, int a, int b, bool safe, bool value)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);
        var tree = subject.Compilation.SyntaxTrees.Single();
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var operation = subject.Compilation.GetSemanticModel(tree).GetOperation(method.ExpressionBody!.Expression)!;
        var expression = new RoslynTotalExpressionLowerer(subject.Context).LowerClause(operation);

        Assert.That(expression.Classification.IsExact, Is.True);

        var environment = ImmutableDictionaryCapture.Create(
            subject.Context.Parameters,
            binding => binding.Current,
            binding => subject.Value(binding.Current, binding.Parameter.Ordinal == 0 ? a : b)
        );
        var interpreter = new IrInterpreter(subject.Factory);

        Assert.That(interpreter.Evaluate(expression.SafeCondition, environment).Value!.Boolean, Is.EqualTo(safe));
        Assert.That(interpreter.Evaluate(expression.Value, environment).Value!.Boolean, Is.EqualTo(value));
        Assert.That(subject.Invoke([a, b]) is DivideByZeroException, Is.EqualTo(!safe));
    }
}
