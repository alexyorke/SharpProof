using System.Collections.Immutable;
using System.Globalization;
using System.Numerics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ResourceFrontendAdmissionGapTests
{
    [TestCase(8, true)]
    [TestCase(4096, true)]
    public void LargeMemberCatalogsPublishCompleteObjectStorage(int constants, bool admitted)
    {
        var members = string.Concat(
            Enumerable
                .Range(0, constants)
                .Select(static index => "public const int C" + index.ToString(CultureInfo.InvariantCulture) + "=0;")
        );
        var compilation = Compile("public sealed class Payload { public int Value; " + members + " }");
        var type = compilation.GetTypeByMetadataName("Payload")!;

        Assert.That(type.StaticConstructors, Is.Empty);

        var storage = CSharpOperationSemantics.CompleteObjectStorage(type, TestContext.CurrentContext.CancellationToken);

        Assert.That(storage.HasValue, Is.EqualTo(admitted));
        if (storage.HasValue)
        {
            Assert.That(storage.Value, Is.EqualTo(new[] { ResourceStorageKind.Word32 }));
        }
    }

    [Test]
    public void EventPayloadStorageRemainsUnavailable()
    {
        var type = Compile("public sealed class Payload { public int Value; public event System.Action Changed; }").GetTypeByMetadataName("Payload")!;

        Assert.That(
            type.GetMembers().Any(static candidate => candidate is IEventSymbol),
            Is.True
        );
        Assert.That(CSharpOperationSemantics.CompleteObjectStorage(type, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [Test]
    public void FinalizerPayloadPublishesCompleteObjectStorage()
    {
        var type = Compile("public sealed class Payload { public int Value; ~Payload() { } }").GetTypeByMetadataName("Payload")!;

        Assert.That(
            type.GetMembers().Any(static candidate => candidate is IMethodSymbol { MethodKind: MethodKind.Destructor }),
            Is.True
        );
        Assert.That(
            CSharpOperationSemantics.CompleteObjectStorage(type, TestContext.CurrentContext.CancellationToken)!.Value,
            Is.EqualTo(new[] { ResourceStorageKind.Word32 })
        );
    }

    [TestCase(SpecialType.System_Boolean, true, 1)]
    [TestCase(SpecialType.System_Byte, true, 1)]
    [TestCase(SpecialType.System_SByte, true, 1)]
    [TestCase(SpecialType.System_Char, true, 2)]
    [TestCase(SpecialType.System_Int16, true, 2)]
    [TestCase(SpecialType.System_UInt16, true, 2)]
    [TestCase(SpecialType.System_Int32, true, 3)]
    [TestCase(SpecialType.System_UInt32, true, 3)]
    [TestCase(SpecialType.System_Int64, true, 4)]
    [TestCase(SpecialType.System_UInt64, true, 4)]
    [TestCase(SpecialType.System_IntPtr, true, 6)]
    [TestCase(SpecialType.System_UIntPtr, true, 6)]
    [TestCase(SpecialType.System_Single, true, 3)]
    [TestCase(SpecialType.System_Single, false, 0)]
    [TestCase(SpecialType.System_Double, true, 4)]
    [TestCase(SpecialType.System_Double, false, 0)]
    [TestCase(SpecialType.System_Decimal, true, 0)]
    public void PrimitiveStorageKindsFollowScalarWidths(SpecialType type, bool includeFloatingPoint, int expected)
    {
        Assert.That((int)ResourceStorageKinds.Primitive(type, includeFloatingPoint), Is.EqualTo(expected));
    }

    [Test]
    public void NativeIntegerFieldsCompleteTheObjectStorageModel()
    {
        var type = Compile("public sealed class Payload { public nint P; public nuint Q; public int R; }")
            .GetTypeByMetadataName("Payload")!;

        Assert.That(
            CSharpOperationSemantics.CompleteObjectStorage(type, TestContext.CurrentContext.CancellationToken)!.Value,
            Is.EqualTo(new[] { ResourceStorageKind.NativeInteger, ResourceStorageKind.NativeInteger, ResourceStorageKind.Word32 })
        );

        var decimalType = Compile("public sealed class Payload { public decimal D; }").GetTypeByMetadataName("Payload")!;

        Assert.That(CSharpOperationSemantics.CompleteObjectStorage(decimalType, TestContext.CurrentContext.CancellationToken), Is.Null);
    }

    [TestCase(0, true)]
    [TestCase(1, false)]
    public void ObjectFieldLimitIsAtomicAtTheLastCompleteStorageShape(int additionalFields, bool admitted)
    {
        var count = ResourceAllocationShape.MaximumFields + additionalFields;
        var members = string.Concat(
            Enumerable.Range(0, count).Select(static index => "public int F" + index.ToString(CultureInfo.InvariantCulture) + ";")
        );
        var type = Compile("public sealed class Payload { " + members + " }").GetTypeByMetadataName("Payload")!;

        Assert.That(type.GetMembers().OfType<IFieldSymbol>().Count(), Is.EqualTo(count));

        var storage = CSharpOperationSemantics.CompleteObjectStorage(type, TestContext.CurrentContext.CancellationToken);

        Assert.That(storage.HasValue, Is.EqualTo(admitted));
        if (storage.HasValue)
        {
            Assert.That(storage.Value, Has.Length.EqualTo(count));
        }
    }

    [TestCase(-1, true)]
    [TestCase(1, false)]
    public async Task OuterLambdaCaptureAnalysisIncludesTheNestedRootCaptureUnion(int delta, bool admitted)
    {
        var count = ResourceAllocationShape.MaximumFields + delta;
        var names = Enumerable.Range(0, count).Select(static index => "p" + index.ToString(CultureInfo.InvariantCulture)).ToArray();
        var parameters = string.Join(",", names.Select(static name => "int " + name));
        var middle = count / 2;
        var source =
            "using System; public static class Subject { public static Func<Action> Target("
            + parameters
            + ") => () => { GC.KeepAlive(new int[]{"
            + string.Join(",", names.Take(middle))
            + "}); return () => GC.KeepAlive(new int[]{"
            + string.Join(",", names.Skip(middle))
            + "}); }; }";
        var compilation = Compile(source);
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var lambdas = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<LambdaExpressionSyntax>()
            .ToArray();

        Assert.That(lambdas, Has.Length.EqualTo(2));

        var outer = model.AnalyzeDataFlow(lambdas[0])!;
        var inner = model.AnalyzeDataFlow(lambdas[1])!;

        Assert.That(outer.Succeeded && inner.Succeeded, Is.True);
        Assert.That(outer.CapturedInside, Has.Length.EqualTo(count));
        Assert.That(inner.CapturedInside.Length, Is.LessThanOrEqualTo(ResourceAllocationShape.MaximumFields));
        Assert.That(inner.CapturedInside.All(capture => outer.CapturedInside.Contains(capture, SymbolEqualityComparer.Default)), Is.True);

        var method = compilation.GetTypeByMetadataName("Subject")!.GetMembers("Target").OfType<IMethodSymbol>().Single();
        var plan = RootParameterClosurePlan.TryCreate(method, compilation, TestContext.CurrentContext.CancellationToken);

        Assert.That(plan != null, Is.EqualTo(admitted));
        if (plan != null)
        {
            Assert.That(plan.Fields, Has.Length.EqualTo(ResourceAllocationShape.MaximumFields));
        }
    }

    [Test]
    public async Task RepeatedCharacterAllocationCannotHideAnUnresolvedLengthCall()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int value) { s_count = value; return new string('x', Count(ref s_count)).Length; } static int s_count; "
                + "static int Count(ref int value) { value++; return value; }"
        );

        Assert.That(subject.Invoke([3]), Is.EqualTo(4));

        var tree = subject.Compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ObjectCreationExpressionSyntax>()
            .Single();
        var creation = (IObjectCreationOperation)subject.Compilation.GetSemanticModel(tree).GetOperation(syntax)!;

        Assert.That(CSharpOperationSemantics.IsRepeatedCharacterStringCreation(creation), Is.True);

        var builder = new IrProgramBuilder(subject.Factory);
        var entry = builder.CreateBlock("entry");
        var lowered = new RoslynTotalExpressionLowerer(subject.Context, builder).LowerBodyValue(creation, entry);

        Assert.That(lowered.Classification.IsExact, Is.False);
        Assert.That(lowered.Classification.Abstention, Is.Not.EqualTo(FrontendAbstention.None));
        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);

        using var control = TypedProgramSubject.Create("int Target(int value) => new string('x', value + 1).Length;");
        var exact = control.Lower();

        Assert.That(exact.IsExact, Is.True, exact.Classification.Abstention.ToString());
        Assert.That(control.Invoke([3]), Is.EqualTo(4));
        Assert.That(control.Execute(exact, [3]).ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(4)));
    }

    [TestCase("int[]", true)]
    [TestCase("int[][]", true)]
    [TestCase("int[][][]", true)]
    [TestCase("int[,][]", false)]
    public void CompleteReferenceStorageAdmitsAZeroInitializedArrayField(string fieldType, bool vector)
    {
        ArgumentNullException.ThrowIfNull(fieldType);

        using var subject = TypedProgramSubject.Create(
            "int Target() { var item = new Payload(); return item.Values is null ? 17 : -1; }",
            "public sealed class Payload { public " + fieldType + " Values; }"
        );

        Assert.That(subject.Invoke([]), Is.EqualTo(17));

        var type = subject.Compilation.GetTypeByMetadataName("Payload")!;
        var field = type.GetMembers("Values").OfType<IFieldSymbol>().Single();

        Assert.That(field.Type.IsReferenceType, Is.True);
        Assert.That(CSharpOperationSemantics.IsVectorValue(field.Type), Is.EqualTo(vector));
        Assert.That(
            CSharpOperationSemantics.CompleteObjectStorage(type, TestContext.CurrentContext.CancellationToken)!.Value,
            Is.EqualTo(new[] { ResourceStorageKind.Reference })
        );

        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.ConstructionLimitExceeded, Is.False);
        var replay = subject.Execute(lowered, []);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(17)));
    }

    [Test]
    public void ObjectInitializerRejectsAnUnresolvedRefCalleeInsteadOfKeepingAPartialConstruction()
    {
        const string declaration = "public sealed class Payload { public int Value; }";
        using var subject = TypedProgramSubject.Create(
            "int Target(int value) { s_seed = value; var item = new Payload { Value = Read(ref s_seed) }; return item.Value; } static int s_seed; "
                + "static int Read(ref int value) { value++; return value; }",
            declaration
        );

        Assert.That(subject.Invoke([5]), Is.EqualTo(6));

        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.False);
        Assert.That(lowered.Classification.Abstention, Is.Not.EqualTo(FrontendAbstention.None));
        Assert.That(lowered.ConstructionLimitExceeded, Is.False);

        using var control = TypedProgramSubject.Create(
            "int Target(int value) { var item = new Payload { Value = value + 1 }; return item.Value; }",
            declaration
        );
        var exact = control.LowerSourceCalls();

        Assert.That(exact.IsExact, Is.True, exact.Classification.Abstention.ToString());
        Assert.That(control.Invoke([5]), Is.EqualTo(6));

        var replay = control.Execute(exact, [5]);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(6)));
    }

    [Test]
    public async Task NestedObjectInitializerCannotHideAnUnmodeledMetadataCall()
    {
        const string target = "int Target() { var item = new Payload(); return item.Child.Value; }";
        const string cell = "public sealed class Cell { public int Value; }";
        using var subject = TypedProgramSubject.Create(
            target,
            "public sealed class Payload { public Cell Child = new Cell { Value = System.Math.Abs(-7) }; }" + cell
        );

        Assert.That(subject.Invoke([]), Is.EqualTo(7));

        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var declaration = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<FieldDeclarationSyntax>()
            .Single(static field => field.Declaration.Variables.Any(static variable => variable.Identifier.ValueText == "Child"));
        var initializer = (IFieldInitializerOperation)model.GetOperation(declaration.Declaration.Variables.Single().Initializer!)!;
        var creation = (IObjectCreationOperation)initializer.Value;

        Assert.That(creation.Initializer!.Initializers.Single(), Is.InstanceOf<ISimpleAssignmentOperation>());

        var assignment = (ISimpleAssignmentOperation)creation.Initializer.Initializers.Single();
        var invocation = (IInvocationOperation)assignment.Value;

        Assert.That(invocation.TargetMethod.ContainingType.ToDisplayString(), Is.EqualTo("System.Math"));
        Assert.That(invocation.TargetMethod.DeclaringSyntaxReferences, Is.Empty);

        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.False);
        Assert.That(lowered.Classification.Abstention, Is.Not.EqualTo(FrontendAbstention.None));
        Assert.That(lowered.ConstructionLimitExceeded, Is.False);

        using var control = TypedProgramSubject.Create(
            target,
            "public sealed class Payload { public Cell Child = new Cell { Value = 7 }; }" + cell
        );

        Assert.That(control.Invoke([]), Is.EqualTo(7));

        var exact = control.LowerSourceCalls();

        Assert.That(exact.IsExact, Is.True, exact.Classification.Abstention.ToString());

        var replay = control.Execute(exact, []);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(7)));
    }

    [Test]
    public async Task MultipleDeclaratorInitializersBindAndExecuteDistinctFieldSlots()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() { var item = new Payload(); return item.First * 10 + item.Second; }",
            "public sealed class Payload { public int First = Read(2), Second = Read(3); "
                + "private static int Read(int value) => value + 1; }"
        );

        Assert.That(subject.Invoke([]), Is.EqualTo(34));

        var tree = subject.Compilation.SyntaxTrees.Single();
        var model = subject.Compilation.GetSemanticModel(tree);
        var variables = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<FieldDeclarationSyntax>()
            .Single()
            .Declaration.Variables;
        foreach (var variable in variables)
        {
            var initializer = model.GetOperation(variable.Initializer!) as IFieldInitializerOperation;
            Assert.That(initializer, Is.Not.Null);
            Assert.That(initializer!.InitializedFields, Has.Length.EqualTo(1));
            Assert.That(
                SymbolEqualityComparer.Default.Equals(initializer.InitializedFields[0], model.GetDeclaredSymbol(variable)),
                Is.True
            );
        }
        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var replay = subject.Execute(lowered, []);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(34)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task PartialPropertyInitializerRecoveryRequiresTheActualAssociatedBackingField(bool duplicateInitializer)
    {
        var source =
            "public sealed partial class Payload { public partial int Value { get; set; } = 7; "
            + "public partial int Value { get => field; set => field = value; }"
            + (duplicateInitializer ? " = 9;" : "")
            + " } public static class Subject { public static int Target() { var item = new Payload(); return 17; } }";
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.Preview));
        var compilation = CSharpCompilation.Create(
            "PartialPropertyInitializerAdmission",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var errors = compilation
            .GetDiagnostics()
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error)
            .Select(static diagnostic => diagnostic.Id)
            .ToArray();
        if (duplicateInitializer)
        {
            Assert.That(errors, Has.Length.EqualTo(1));
            Assert.That(errors[0], Is.EqualTo("CS9263"));
        }
        else
        {
            Assert.That(errors, Is.Empty);
        }
        var model = compilation.GetSemanticModel(tree);
        var declarations = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<PropertyDeclarationSyntax>()
            .ToArray();

        Assert.That(declarations, Has.Length.EqualTo(2));

        var definition = (IPropertySymbol)model.GetDeclaredSymbol(declarations[0])!;
        var implementation = (IPropertySymbol)model.GetDeclaredSymbol(declarations[1])!;

        Assert.That(SymbolEqualityComparer.Default.Equals(definition.PartialImplementationPart, implementation), Is.True);
        Assert.That(SymbolEqualityComparer.Default.Equals(implementation.PartialDefinitionPart, definition), Is.True);

        var fields = definition.ContainingType.GetMembers().OfType<IFieldSymbol>().ToArray();

        Assert.That(fields, Has.Length.EqualTo(1));
        Assert.That(SymbolEqualityComparer.Default.Equals(fields[0].AssociatedSymbol, definition), Is.True);
        Assert.That(SymbolEqualityComparer.Default.Equals(fields[0].AssociatedSymbol, implementation), Is.False);
        foreach (var declaration in declarations)
        {
            if (declaration.Initializer is not { } value)
            {
                continue;
            }
            var initializer = model.GetOperation(value) as IPropertyInitializerOperation;
            Assert.That(initializer, Is.Not.Null);
            Assert.That(initializer!.InitializedProperties, Has.Length.EqualTo(1));
            Assert.That(initializer.Value.ConstantValue.Value, Is.EqualTo(declaration == declarations[0] ? 7 : 9));
        }
        var methodSyntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var method = (IMethodSymbol)model.GetDeclaredSymbol(methodSyntax)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, method);
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(methodSyntax, model)!,
            context,
            static _ => true,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(lowered.IsExact, Is.EqualTo(!duplicateInitializer), lowered.Classification.Abstention.ToString());
        Assert.That(lowered.ConstructionLimitExceeded, Is.False);
        if (duplicateInitializer)
        {
            Assert.That(lowered.Classification.Abstention, Is.Not.EqualTo(FrontendAbstention.None));
        }
        else
        {
            var replay = new IrProgramInterpreter(factory).Execute(lowered.Program, ImmutableDictionary<IrVarId, IrValue>.Empty);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(17)));
        }
    }

    [TestCase("while (((i < n || j < n)))", -2, 0)]
    [TestCase("while (((i < n || j < n)))", 0, 0)]
    [TestCase("while (((i < n || j < n)))", 3, 6)]
    [TestCase("for (; ((i < n || j < n));)", 0, 0)]
    [TestCase("for (; ((i < n || j < n));)", 3, 6)]
    public void ParenthesizedDisjunctionCountsEachActualLoopBodyEntryOnce(string loop, int input, int expected)
    {
        ArgumentNullException.ThrowIfNull(loop);
        using var subject = TypedProgramSubject.Create(
            "int Target(int n) { int i = 0, j = 0, entries = 0; "
                + loop + " { if (i < n) i++; else j++; entries++; } return entries; }"
        );

        Assert.That(subject.Invoke([input]), Is.EqualTo(expected));

        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { CaptureResourceLoopEntries = true };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var guards = lowered
            .Program.Blocks.Select(static block => block.Terminator)
            .OfType<IrBranchInstruction>()
            .Where(branch => IrSourceLoopEntry.IsGuard(subject.Factory, branch.Operation))
            .ToArray();

        Assert.That(guards, Has.Length.EqualTo(2), "The body if must not become another source loop guard.");

        var observed = 0;
        var options = new IrProgramReplayOptions(static _ => null)
        {
            SourceLoopEntryObserver = (instruction, approximation) =>
            {
                ArgumentNullException.ThrowIfNull(instruction);
                Assert.That(approximation, Is.False);
                observed++;
            },
        };
        var replay = new IrProgramInterpreter(subject.Factory).Execute(
            lowered.Program,
            ImmutableDictionary<IrVarId, IrValue>.Empty.Add(context.Parameters[0].Entry, subject.Factory.CreateIntegerValue(input)),
            1000,
            options,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(expected)));
        Assert.That(observed, Is.EqualTo(expected));
    }

    [Test]
    public void RecordStorageIsComplete()
    {
        var type = Compile("public record Payload(int Value);").GetTypeByMetadataName("Payload")!;
        var storage = CSharpOperationSemantics.CompleteObjectStorage(type, TestContext.CurrentContext.CancellationToken);
        Assert.That(storage!.Value, Is.EqualTo(new[] { ResourceStorageKind.Word32 }));
    }

    [Test]
    public void ConstructedGenericStorageIsComplete()
    {
        var compilation = Compile("public class Payload<T> { public T Value; public int Count; }");
        var definition = compilation.GetTypeByMetadataName("Payload`1")!;
        var constructed = definition.Construct(compilation.GetSpecialType(SpecialType.System_Int32));
        var storage = CSharpOperationSemantics.CompleteObjectStorage(constructed, TestContext.CurrentContext.CancellationToken);
        Assert.That(storage!.Value, Is.EqualTo(new[] { ResourceStorageKind.Word32, ResourceStorageKind.Word32 }));
    }

    [Test]
    public void StaticConstructorStorageIsComplete()
    {
        var type = Compile("public class Payload { public int Value; static Payload() { } }").GetTypeByMetadataName("Payload")!;
        var storage = CSharpOperationSemantics.CompleteObjectStorage(type, TestContext.CurrentContext.CancellationToken);
        Assert.That(storage!.Value, Is.EqualTo(new[] { ResourceStorageKind.Word32 }));
    }

    [Test]
    public void MetadataStorageRemainsUnavailable()
    {
        var compilation = Compile("public class Payload { public int Value; }");
        var type = compilation.GetTypeByMetadataName("System.Text.StringBuilder")!;
        var storage = CSharpOperationSemantics.CompleteObjectStorage(type, TestContext.CurrentContext.CancellationToken);
        Assert.That(storage, Is.Null);
    }

    private static CSharpCompilation Compile(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12));
        var compilation = CSharpCompilation.Create(
            "ResourceFrontendAdmission",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        return compilation;
    }
}
