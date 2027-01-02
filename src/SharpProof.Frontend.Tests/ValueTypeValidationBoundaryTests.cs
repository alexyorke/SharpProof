using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.VisualBasic;
using Microsoft.CodeAnalysis.VisualBasic.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ValueTypeValidationBoundaryTests
{
    private static readonly ImmutableArray<string> CSharpError = ["CS0246"];
    private static readonly ImmutableArray<string> VisualBasicError = ["BC30002"];

    [Test]
    public void StructParameterConstantRejectsActualIntSpecialization()
    {
        var compilation = CompileCSharp("public static class Subject { public static void F<T>(T value) where T : struct { } }");
        CompilationAssert.NoErrors(compilation);
        var method = compilation.GetTypeByMetadataName("Subject")!.GetMembers("F").OfType<IMethodSymbol>().Single();
        var source = method.TypeParameters.Single();
        var integer = compilation.GetSpecialType(SpecialType.System_Int32);
        var constructed = method.Construct(integer);
        var specialized = constructed.TypeArguments.Single();

        Assert.That(source.IsValueType, Is.True);
        Assert.That(source.SpecialType, Is.EqualTo(SpecialType.None));
        Assert.That(source.HasValueTypeConstraint, Is.True);
        Assert.That(SymbolEqualityComparer.Default.Equals(constructed.OriginalDefinition, method), Is.True);
        Assert.That(SymbolEqualityComparer.Default.Equals(specialized, integer), Is.True);
        Assert.That(SymbolEqualityComparer.Default.Equals(constructed.Parameters.Single().Type, specialized), Is.True);

        var factory = new IrFactory();

        var rejection = Assert.Throws<FrontendLoweringRejectionException>(
            (Action)(() => RoslynValueTypeValidation.ResolveConstantType(new RoslynTypeMapper(factory), source, specialized))
        );
        Assert.That(rejection!.Reason, Is.EqualTo(FrontendAbstention.UnsupportedType));
    }

    [Test]
    public void ScalarConstantTypeRetainsMapping()
    {
        var compilation = CompileCSharp("public class Subject { }");
        CompilationAssert.NoErrors(compilation);
        var integer = compilation.GetSpecialType(SpecialType.System_Int32);
        var factory = new IrFactory();

        Assert.That(
            RoslynValueTypeValidation.ResolveConstantType(new RoslynTypeMapper(factory), integer, integer),
            Is.EqualTo(factory.IntegerType)
        );
    }

    [Test]
    public void ErrorSourceConstantRejects()
    {
        var compilation = CompileCSharp("public class Subject { public Missing Value; }");

        Assert.That(
            compilation.GetDiagnostics().Where(d => d.Severity == DiagnosticSeverity.Error).Select(d => d.Id),
            Is.EqualTo(CSharpError)
        );

        var error = compilation.GetTypeByMetadataName("Subject")!.GetMembers("Value").OfType<IFieldSymbol>().Single().Type;

        Assert.That(error.TypeKind, Is.EqualTo(TypeKind.Error));
        var rejection = Assert.Throws<FrontendLoweringRejectionException>(
            (Action)(() => RoslynValueTypeValidation.ResolveConstantType(new RoslynTypeMapper(new IrFactory()), error, error))
        );
        Assert.That(rejection!.Reason, Is.EqualTo(FrontendAbstention.UnsupportedType));
    }

    [Test]
    public void PointerConstantTypeRejects()
    {
        var compilation = CompileCSharp("public unsafe class Subject { public int* Value; }");
        CompilationAssert.NoErrors(compilation);
        var pointer = compilation.GetTypeByMetadataName("Subject")!.GetMembers("Value").OfType<IFieldSymbol>().Single().Type;

        Assert.That(pointer.TypeKind, Is.EqualTo(TypeKind.Pointer));
        var rejection = Assert.Throws<FrontendLoweringRejectionException>(
            (Action)(() => RoslynValueTypeValidation.ResolveConstantType(new RoslynTypeMapper(new IrFactory()), pointer, pointer))
        );
        Assert.That(rejection!.Reason, Is.EqualTo(FrontendAbstention.UnsupportedType));
    }

    [TestCase("System.DateTime[]", nameof(IrTypeKind.Sequence))]
    [TestCase("int[]", nameof(IrTypeKind.Sequence))]
    [TestCase("string", nameof(IrTypeKind.String))]
    [TestCase("ulong", nameof(IrTypeKind.Integer))]
    public void SupportedDomainConstantTypeResolves(string typeName, string expectedKind)
    {
        var compilation = CompileCSharp($"public unsafe class Subject {{ public {typeName} Value; }}");
        CompilationAssert.NoErrors(compilation);
        var type = compilation.GetTypeByMetadataName("Subject")!.GetMembers("Value").OfType<IFieldSymbol>().Single().Type;
        var factory = new IrFactory();

        var resolved = RoslynValueTypeValidation.ResolveConstantType(new RoslynTypeMapper(factory), type, type);

        Assert.That(factory.GetTypeInfo(resolved).Kind.ToString(), Is.EqualTo(expectedKind));
    }

    [TestCase("int*[]")]
    [TestCase("delegate*<int>")]
    [TestCase("System.DateTime")]
    [TestCase("decimal")]
    public void UnsupportedOrOpaqueConstantTypeRejects(string typeName)
    {
        var compilation = CompileCSharp($"public unsafe class Subject {{ public {typeName} Value; }}");
        CompilationAssert.NoErrors(compilation);
        var type = compilation.GetTypeByMetadataName("Subject")!.GetMembers("Value").OfType<IFieldSymbol>().Single().Type;

        var rejection = Assert.Throws<FrontendLoweringRejectionException>(
            (Action)(() => RoslynValueTypeValidation.ResolveConstantType(new RoslynTypeMapper(new IrFactory()), type, type))
        );
        Assert.That(rejection!.Reason, Is.EqualTo(FrontendAbstention.UnsupportedType));
    }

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

    private static CSharpCompilation CompileCSharp(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        return CSharpCompilation.Create(
            "ValueTypeBoundary",
            [CSharpSyntaxTree.ParseText(source)],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
    }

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
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(compilation);
        var tree = compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ModifiedIdentifierSyntax>()
            .Single(identifier => identifier.Identifier.ValueText == name);
        return (ILocalSymbol)compilation.GetSemanticModel(tree).GetDeclaredSymbol(syntax)!;
    }
}
