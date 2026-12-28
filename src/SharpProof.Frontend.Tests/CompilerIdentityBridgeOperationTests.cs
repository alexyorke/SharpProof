using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class CompilerIdentityBridgeOperationTests
{
    // Each expression of M is the value of a discard, in this order.
    private static readonly string[] Expressions =
    [
        "a + b", // 0
        "a + b", // 1: the same operation spelled again
        "a - b", // 2: another operator
        "checked(a + b)", // 3: checked
        "l + l", // 4: another type
        "n + n", // 5: lifted
        "-a", // 6
        "+a", // 7
        "typeof(int)", // 8
        "typeof(long)", // 9
        "sizeof(int)", // 10
        "o as string", // 11: try-cast
        "(string)o", // 12
        "\"x\"", // 13
        "\"y\"", // 14
        "null", // 15
        "1", // 16
        "1L", // 17
        "this", // 18
        "true", // 19
        "checked(-a)", // 20
        "sizeof(long)", // 21
    ];

    [Test]
    public async Task PureOperationsInternBySemanticContent()
    {
        var (factory, operations) = await SubjectAsync();
        var identities = operations
            .Select(operation => CompilerIdentityBridge.InternOperation(factory, operation, null, isPure: true))
            .ToArray();

        Assert.That(identities[1], Is.EqualTo(identities[0]), "the same operation spelled again");
        foreach (var other in new[] { 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15, 16, 17, 18, 19, 20, 21 })
        {
            Assert.That(identities[other], Is.Not.EqualTo(identities[0]), Expressions[other]);
        }

        Assert.That(identities[8], Is.Not.EqualTo(identities[9]), "typeof operands");
        Assert.That(identities[10], Is.Not.EqualTo(identities[21]), "sizeof operands");
        Assert.That(identities[13], Is.Not.EqualTo(identities[14]), "constants of one type");
        Assert.That(identities[16], Is.Not.EqualTo(identities[17]), "constants of one value and two types");
        Assert.That(identities[6], Is.Not.EqualTo(identities[20]), "checked and unchecked negation");
        Assert.That(identities[11], Is.Not.EqualTo(identities[12]), "try-cast and cast");
        Assert.That(identities.Distinct().Count(), Is.EqualTo(Expressions.Length - 1));
    }

    [Test]
    public async Task ImpureOperationsInternByReference()
    {
        var (factory, operations) = await SubjectAsync();
        var first = CompilerIdentityBridge.InternOperation(factory, operations[0], null, isPure: false);

        Assert.That(CompilerIdentityBridge.InternOperation(factory, operations[0], null, isPure: false), Is.EqualTo(first));
        Assert.That(CompilerIdentityBridge.InternOperation(factory, operations[1], null, isPure: false), Is.Not.EqualTo(first));
    }

    [Test]
    public async Task ASymbolInternsAsItself()
    {
        var (factory, operations) = await SubjectAsync();
        var method = operations[0].SemanticModel!.Compilation.GetTypeByMetadataName("Subject")!.GetMembers("M").Single();
        var identity = CompilerIdentityBridge.InternOperation(factory, operations[0], method, isPure: true);

        Assert.That(identity, Is.EqualTo(CompilerIdentityBridge.InternSymbol(factory, method)));
        Assert.That(identity, Is.Not.EqualTo(CompilerIdentityBridge.InternOperation(factory, operations[0], null, isPure: true)));

        var intType = operations[0].Type!;

        Assert.That(
            CompilerIdentityBridge.InternOperation(factory, operations[0], intType, isPure: false),
            Is.EqualTo(CompilerIdentityBridge.InternType(factory, intType))
        );
    }

    [Test]
    public async Task ARuntimeAncestorNeedsToBeNamed()
    {
        var (_, operations) = await SubjectAsync();

        Assert.That(CompilerIdentityBridge.DerivesAtRuntime(operations[0].Type, null), Is.False);
        Assert.That(CompilerIdentityBridge.DerivesAtRuntime(operations[0].Type, operations[0].Type), Is.True);
    }

    [Test]
    public void AMissingSymbolHasAPlaceholderDisplay()
    {
        Assert.That(CompilerIdentityBridge.CreateSymbolDisplay(null), Is.EqualTo("<operation>"));
        Assert.That(CompilerIdentityBridge.CreateTypeDisplay(null), Is.EqualTo("<no-type>"));
    }

    [TestCase("int[]", true)]
    [TestCase("string[]", true)]
    [TestCase("int[][]", true)]
    [TestCase("int*[]", false)]
    [TestCase("string", true)]
    [TestCase("object", true)]
    [TestCase("System.Collections.Generic.List<int>", true)]
    [TestCase("bool", true)]
    [TestCase("int", true)]
    [TestCase("long", true)]
    [TestCase("char", true)]
    [TestCase("byte", true)]
    [TestCase("ulong", false)]
    [TestCase("double", false)]
    [TestCase("decimal", false)]
    [TestCase("System.DateTime", false)]
    [TestCase("int*", false)]
    [TestCase("delegate*<int>", false)]
    public void SupportedValueDomainsAreIntegersBooleansAndReferences(string type, bool expected)
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public unsafe class Subject { public " + type + " Value; public T Generic<T>(T value) { return value; } }",
            new CSharpParseOptions(LanguageVersion.Preview),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var compilation = CSharpCompilation.Create(
            "Domain",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        var subject = compilation.GetTypeByMetadataName("Subject")!;
        var field = subject.GetMembers("Value").OfType<IFieldSymbol>().Single();

        Assert.That(CompilerIdentityBridge.IsSupportedValueDomain(field.Type), Is.EqualTo(expected));
        Assert.That(
            CompilerIdentityBridge.IsSupportedValueDomain(subject.GetMembers("Generic").OfType<IMethodSymbol>().Single().TypeParameters[0]),
            Is.False
        );
        Assert.That(CompilerIdentityBridge.IsSupportedValueDomain(null), Is.False);
    }

    [Test]
    public async Task OnlyAnInstancePropertyWithoutArgumentsCanBeALength()
    {
        const string Source = """
            public class Subject
            {
                public static int Static() { return System.Environment.TickCount; }
                public static int Indexer(string s) { return s[0]; }
                public static int Length(string s) { return s.Length; }
                public static int Indexed(int[] a) { return a.Length; }
                public static long Long(int[] a) { return a.LongLength; }
                public static int Rank(int[] a) { return a.Rank; }
                public static int Capacity(System.Collections.Generic.List<int> l) { return l.Count; }
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(Source, cancellationToken: TestContext.CurrentContext.CancellationToken);
        var compilation = CSharpCompilation.Create(
            "Length",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var results = new Dictionary<string, bool>();
        foreach (
            var method in (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
                .DescendantNodes()
                .OfType<MethodDeclarationSyntax>()
        )
        {
            var expression = method.DescendantNodes().OfType<ReturnStatementSyntax>().Single().Expression!;
            var operation = model.GetOperation(expression);
            var property = (IPropertyReferenceOperation)(operation is IConversionOperation conversion ? conversion.Operand : operation!);
            results[method.Identifier.ValueText] = CompilerIdentityBridge.IsIntrinsicSequenceLength(property);
        }

        Assert.That(
            results,
            Is.EquivalentTo(
                new Dictionary<string, bool>
                {
                    ["Static"] = false,
                    ["Indexer"] = false,
                    ["Length"] = true,
                    ["Indexed"] = true,
                    ["Long"] = true,
                    ["Rank"] = false,
                    ["Capacity"] = false,
                }
            )
        );
    }

    private static async Task<(IrFactory Factory, IOperation[] Operations)> SubjectAsync()
    {
        // A bare null has no type to discard into, so it is read through a cast and taken back out of it.
        var statements = string.Join(
            Environment.NewLine,
            Expressions.Select(static expression => "_ = " + (expression == "null" ? "(object?)null" : expression) + ";")
        );
        var source = "public class Subject { public void M(int a, int b, long l, int? n, object o) { " + statements + " } }";
        var tree = CSharpSyntaxTree.ParseText(source, cancellationToken: TestContext.CurrentContext.CancellationToken);
        var compilation = CSharpCompilation.Create(
            "OperationIdentity",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        Assert.That(
            compilation
                .GetDiagnostics(TestContext.CurrentContext.CancellationToken)
                .Where(static d => d.Severity == DiagnosticSeverity.Error),
            Is.Empty
        );
        var model = compilation.GetSemanticModel(tree);
        var operations = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<AssignmentExpressionSyntax>()
            .Select(assignment => assignment.Right is CheckedExpressionSyntax scope ? scope.Expression : assignment.Right)
            .Select(expression => model.GetOperation(expression, TestContext.CurrentContext.CancellationToken)!)
            .Select(static operation =>
                operation is IConversionOperation { Operand.ConstantValue: { HasValue: true, Value: null } } conversion
                    ? conversion.Operand
                    : operation
            )
            .ToArray();
        return (new IrFactory(), operations);
    }
}
