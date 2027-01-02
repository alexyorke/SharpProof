using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.VisualBasic;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ValueTypeValidationBoundaryTests
{
    private static readonly ImmutableArray<string> VisualBasicError = ["BC30002"];

    [Test]
    public async Task InvalidLocalStorageRejects()
    {
        var compilation = CompileVisualBasic("Module Subject\n Sub F()\n Dim broken As Missing\n End Sub\nEnd Module");

        Assert.That(
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id),
            Is.EqualTo(VisualBasicError)
        );

        var local = await LocalAsync(compilation, "broken");

        Assert.That(local.Type.TypeKind, Is.EqualTo(TypeKind.Error));

        var factory = new IrFactory();
        var variable = factory.CreateVariable("broken", factory.ObjectType);

        var rejection = Assert.Throws<FrontendLoweringRejectionException>(
            (Action)(() => RoslynValueTypeValidation.LocalStorageDefault(factory, local.Type, variable))
        );
        Assert.That(rejection!.Reason, Is.EqualTo(FrontendAbstention.UnsupportedType));
    }

    [Test]
    public async Task ProgramLoweringRetainsTypeRefusalForBoundErrorLocalStorage()
    {
        var compilation = CompileVisualBasic(
            "Module Subject\n Sub F()\n Dim broken As Missing\n System.GC.KeepAlive(broken)\n End Sub\nEnd Module"
        );

        Assert.That(
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id),
            Is.EqualTo(VisualBasicError)
        );

        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodBlockSyntax>()
            .Single();
        var graph = ControlFlowGraph.Create(method, model)!;
        var target = (IMethodSymbol)model.GetDeclaredSymbol(method.SubOrFunctionStatement)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, target);
        var local = await LocalAsync(compilation, "broken");

        Assert.That(local.Type.TypeKind, Is.EqualTo(TypeKind.Error));
        context.Variable(local);

        var lowered = RoslynProgramLowering.LowerCandidate(graph, context);

        Assert.That(lowered.IsExact, Is.False);
        Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedType));
        Assert.That(lowered.ConstructionLimitExceeded, Is.False);
    }

    [Test]
    public async Task ScalarLocalStorageStartsAtZero()
    {
        var compilation = CompileVisualBasic(StorageSource);
        CompilationAssert.NoErrors(compilation);
        var local = await LocalAsync(compilation, "integerValue");

        Assert.That(local.Type.SpecialType, Is.EqualTo(SpecialType.System_Int32));

        var factory = new IrFactory();
        var type = new RoslynTypeMapper(factory).GetTypeId(local.Type);
        var variable = factory.CreateVariable(local.Name, type);
        var value = RoslynValueTypeValidation.LocalStorageDefault(factory, local.Type, variable);

        Assert.That(value, Is.InstanceOf<IrIntegerTerm>());
        Assert.That(value.Type, Is.EqualTo(type));
        Assert.That(((IrIntegerTerm)value).Value, Is.Zero);
        Assert.That(((IrIntegerTerm)value).Width, Is.EqualTo(32));
    }

    [TestCase("textValue")]
    [TestCase("opaqueValue")]
    public async Task ReferenceAndOpaqueLocalStorageRetainDefaults(string name)
    {
        ArgumentNullException.ThrowIfNull(name);

        var compilation = CompileVisualBasic(StorageSource);
        CompilationAssert.NoErrors(compilation);
        var local = await LocalAsync(compilation, name);

        Assert.That(local.Type.TypeKind, Is.Not.EqualTo(TypeKind.Error));
        Assert.That(CSharpOperationSemantics.IsValueDomain(local.Type), Is.True);
        Assert.That(CSharpOperationSemantics.IsOpaqueDomain(local.Type), Is.EqualTo(name == "opaqueValue"));

        var factory = new IrFactory();
        var type = new RoslynTypeMapper(factory).GetTypeId(local.Type);
        var variable = factory.CreateVariable(name, type);
        var value = RoslynValueTypeValidation.LocalStorageDefault(factory, local.Type, variable);

        Assert.That(value, Is.InstanceOf<IrNullTerm>());
        Assert.That(value.Type, Is.EqualTo(type));
    }

    [Test]
    public async Task JaggedArrayLocalStorageDefaultsToNull()
    {
        var compilation = CompileVisualBasic(JaggedStorageSource);
        CompilationAssert.NoErrors(compilation);
        var local = await LocalAsync(compilation, "grid");

        Assert.That(CSharpOperationSemantics.IsValueDomain(local.Type), Is.False);
        Assert.That(CSharpOperationSemantics.IsAdmittedArray(local.Type), Is.True);

        var factory = new IrFactory();
        var type = new RoslynTypeMapper(factory).GetTypeId(local.Type);
        var variable = factory.CreateVariable(local.Name, type);
        var value = RoslynValueTypeValidation.LocalStorageDefault(factory, local.Type, variable);

        Assert.That(value, Is.InstanceOf<IrNullTerm>());
        Assert.That(value.Type, Is.EqualTo(type));
    }

    [Test]
    public async Task ProgramLoweringAdmitsJaggedArrayLocalStorage()
    {
        var compilation = CompileVisualBasic(JaggedStorageSource);
        CompilationAssert.NoErrors(compilation);

        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodBlockSyntax>()
            .Single();
        var graph = ControlFlowGraph.Create(method, model)!;
        var target = (IMethodSymbol)model.GetDeclaredSymbol(method.SubOrFunctionStatement)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, target);
        foreach (var name in new[] { "grid", "row", "plain" })
        {
            context.Variable(await LocalAsync(compilation, name));
        }

        var lowered = RoslynProgramLowering.LowerCandidate(graph, context);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    private const string JaggedStorageSource = """
        Public Module Subject
            Public Function F() As Integer
                Dim grid As Integer()()
                Dim row As Integer()
                Dim plain As Integer
                plain = 3
                Return plain
            End Function
        End Module
        """;

    private const string StorageSource = """
        Public Structure Opaque
            Public Value As Integer
        End Structure
        Public Module Subject
            Public Sub F()
                Dim integerValue As Integer
                Dim textValue As String
                Dim opaqueValue As Opaque
            End Sub
        End Module
        """;

    private static VisualBasicCompilation CompileVisualBasic(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return VisualBasicCompilation.Create(
            "StorageTypeBoundary",
            [VisualBasicSyntaxTree.ParseText(source)],
            TestMetadataReferences.Platform,
            new VisualBasicCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
    }

    private static async Task<ILocalSymbol> LocalAsync(VisualBasicCompilation compilation, string name)
    {
        ArgumentNullException.ThrowIfNull(compilation);
        ArgumentNullException.ThrowIfNull(name);
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var identifier = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ModifiedIdentifierSyntax>()
            .Single(identifier => identifier.Identifier.ValueText == name);
        return (ILocalSymbol)model.GetDeclaredSymbol(identifier)!;
    }
}
