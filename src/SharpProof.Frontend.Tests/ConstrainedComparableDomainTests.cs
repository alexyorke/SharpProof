using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Compiler.Semantics;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ConstrainedComparableDomainTests
{
    [Test]
    public async Task StaticCallsAndConstantFieldsDoNotExposeManagedReceiverLocations()
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { const int Value = 17; public static int Target(int value) => Other(value) + Value.CompareTo(23); static int Other(int value) => value; }"
        );
        var compilation = CSharpCompilation.Create(
            "ComparableCopies",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .First();
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!);
        foreach (var call in syntax.DescendantNodes().OfType<InvocationExpressionSyntax>())
        {
            var invocation = (IInvocationOperation)model.GetOperation(call)!;
            Assert.That(context.IsVariableComparableReceiver(invocation), Is.False);
            Assert.That(context.ManagedValueReceiverLocation(invocation), Is.Null);
        }
    }

    [Test]
    public async Task ConstructedComparableInstanceFramesRetainTheirScalarParameterDomain()
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static int Target() => new Box<int>().Compare(23); public sealed class Box<T> where T : System.IComparable<T> { public T Value; public int Compare(T replacement) => Value.CompareTo(Value = replacement); } }"
        );
        var compilation = CSharpCompilation.Create(
            "ComparableInstance",
            [tree],
            TestMetadataReferences.Platform.Add(MetadataReference.CreateFromFile(typeof(SharpProof.Attributes.Contract).Assembly.Location)),
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .First();
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(syntax)!);
        var callerGraph = ControlFlowGraph.Create(syntax, model)!;
        var invocation = callerGraph
            .Blocks.SelectMany(block =>
                block.Operations.Concat(block.BranchValue is { } branch ? ImmutableArray.Create(branch) : ImmutableArray<IOperation>.Empty)
            )
            .SelectMany(operation => operation.DescendantsAndSelf())
            .OfType<IInvocationOperation>()
            .Single();
        bool PrepareCallee(TotalLoweringContext frame)
        {
            ArgumentNullException.ThrowIfNull(frame);
            var binding = new TotalContractBinder(compilation, frame.Factory).BindTotalRequires(frame);
            Assert.That(binding.IsSuccess, Is.True, binding.Failure.ToString());
            return frame.HasScalarSignature;
        }
        var session = TotalSourceCallSession.CreatePrepared(compilation, PrepareCallee, null, TestContext.CurrentContext.CancellationToken);

        Assert.That(
            session.TryPrepare(context, invocation.TargetMethod, invocation.Instance, invocation.Arguments, out var callee, out var graph),
            Is.True
        );
        Assert.That(callee!.KnownScalarType(callee.Target.Parameters[0].Type)?.SpecialType, Is.EqualTo(SpecialType.System_Int32));
        Assert.That(graph, Is.Not.Null);
    }

    [TestCase(SpecialType.System_SByte, true)]
    [TestCase(SpecialType.System_Byte, true)]
    [TestCase(SpecialType.System_Int16, true)]
    [TestCase(SpecialType.System_UInt16, true)]
    [TestCase(SpecialType.System_Char, true)]
    [TestCase(SpecialType.System_Int32, true)]
    [TestCase(SpecialType.System_UInt32, true)]
    [TestCase(SpecialType.System_Int64, true)]
    [TestCase(SpecialType.System_UInt64, true)]
    [TestCase(SpecialType.System_Boolean, false)]
    [TestCase(SpecialType.System_Single, false)]
    [TestCase(SpecialType.System_Double, false)]
    [TestCase(SpecialType.System_Decimal, false)]
    [TestCase(SpecialType.System_Object, false)]
    [TestCase(SpecialType.System_IntPtr, false)]
    public async Task OnlyAuditedIntegerTypesSupplyConstrainedComparisonSemantics(SpecialType element, bool expected)
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static int Target<T>(T x, T y) where T : System.IComparable<T> => x.CompareTo(y); }"
        );
        var compilation = CSharpCompilation.Create(
            "ComparableDomain",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var method = model.GetDeclaredSymbol(syntax)!;
        var context = new TotalLoweringContext(new IrFactory(), method);
        context.SpecializeTypeParameter(method.TypeParameters[0], compilation.GetSpecialType(element));
        context.RefreshSourceBindingTypes();
        var invocation = (IInvocationOperation)model.GetOperation(syntax.ExpressionBody!.Expression)!;

        Assert.That(CSharpOperationSemantics.IsGenericComparableDeclaration(invocation.TargetMethod), Is.True);
        Assert.That(context.IsConstrainedIntegerComparable(invocation), Is.EqualTo(expected));
        Assert.That(new RoslynTotalExpressionLowerer(context).LowerClause(invocation).Classification.IsExact, Is.EqualTo(expected));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task UnboundOrInterfaceReceiversDoNotGainIntegerImplementationFacts(bool throughInterface)
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static int Target<T>("
                + (throughInterface ? "System.IComparable<T>" : "T")
                + " x, T y) where T : System.IComparable<T> => x.CompareTo(y); }"
        );
        var compilation = CSharpCompilation.Create(
            "ComparableDispatch",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var method = model.GetDeclaredSymbol(syntax)!;
        var context = new TotalLoweringContext(new IrFactory(), method);
        if (throughInterface)
        {
            context.SpecializeTypeParameter(method.TypeParameters[0], compilation.GetSpecialType(SpecialType.System_Int32));
            context.RefreshSourceBindingTypes();
        }

        Assert.That(
            context.IsConstrainedIntegerComparable((IInvocationOperation)model.GetOperation(syntax.ExpressionBody!.Expression)!),
            Is.False
        );
    }

    [Test]
    public async Task SourceDefinedComparableLookalikesCannotSupplyFrameworkSemantics()
    {
        var tree = CSharpSyntaxTree.ParseText(
            "namespace System { public interface IComparable<T> { int CompareTo(T value); } } public static class Probe { public static int Target<T>(T x, T y) where T : System.IComparable<T> => x.CompareTo(y); }"
        );
        var compilation = CSharpCompilation.Create(
            "UserComparable",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single();
        var invocation = (IInvocationOperation)model.GetOperation(syntax)!;

        Assert.That(CSharpOperationSemantics.IsGenericComparableDeclaration(invocation.TargetMethod), Is.False);
    }

    [Test]
    public async Task ConstrainedComparableCallsRetainTheTypeParameterReceiver()
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Probe { public static int Target<T>(T x, T y) where T : System.IComparable<T> => x.CompareTo(y); }"
        );
        var compilation = CSharpCompilation.Create(
            "ComparableReceiver",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single();
        var invocation = (IInvocationOperation)compilation.GetSemanticModel(tree).GetOperation(syntax)!;

        Assert.That(
            invocation.TargetMethod.OriginalDefinition.GetDocumentationCommentId(),
            Is.EqualTo("M:System.IComparable`1.CompareTo(`0)")
        );
        Assert.That(invocation.Instance!.Type!.TypeKind, Is.EqualTo(TypeKind.TypeParameter), invocation.Instance.Kind.ToString());
    }

    [TestCase("local", "int x = 1; ref int r = ref x; return r.CompareTo(x = 2);", 0)]
    [TestCase("readonly-local", "int x = 1; ref readonly int r = ref x; return r.CompareTo(x = 2);", 0)]
    [TestCase("parenthesized", "int x = 1; ref int r = ref x; return (r).CompareTo(x = 2);", 0)]
    [TestCase("conditional-true", "bool flag = true; int x = 1; ref int r = ref x; return r.CompareTo(flag ? (x = 2) : (x = 3));", 0)]
    [TestCase("conditional-false", "bool flag = false; int x = 1; ref int r = ref x; return r.CompareTo(flag ? (x = 2) : (x = 3));", 0)]
    [TestCase("array-elem", "int[] a = [1]; ref int r = ref a[0]; return r.CompareTo(a[0] = 2);", 0)]
    [TestCase("array-reassigned", "int[] a = [1]; ref int r = ref a[0]; return r.CompareTo((a = [99])[0]);", -1)]
    [TestCase("ref-no-alias", "int x = 1, y = 2; ref int r = ref x; return r.CompareTo(y);", -1)]
    public async Task RefLocalComparableReceiverObservesLiveTargetStorage(string name, string body, int expected)
    {
        var (lowered, factory) = await LowerTargetAsync(body);

        Assert.That(lowered.IsExact, Is.True, $"[{name}] Expected exact lowering: {string.Join(", ", lowered.Abstentions)}");
        var replay = new IrProgramInterpreter(factory).Execute(
            lowered.Program,
            null,
            4096,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        Assert.That(
            replay.Status == IrProgramExecutionStatus.Returned && !replay.ConsumedApproximation && replay.ReturnValue?.IntegerNumericValue == expected,
            Is.True,
            $"[{name}] Status={replay.Status}, Approx={replay.ConsumedApproximation}, Actual={replay.ReturnValue?.IntegerNumericValue}, Expected={expected}"
        );
    }

    [TestCase("field", "var b = new Box(); ref int r = ref b.Value; return r.CompareTo(b.Value = 2);", 0)]
    [TestCase("readonly-array-elem", "int[] a = [1]; ref readonly int r = ref a[0]; return r.CompareTo(a[0] = 2);", 0)]
    [TestCase("rebind", "int x = 1, y = 10; ref int r = ref x; return r.CompareTo((r = ref y) == 10 ? 2 : 3);", -1)]
    public async Task RefLocalComparableReceiverWithoutTrackedLocationDoesNotReturnStaleValue(string name, string body, int expected)
    {
        var (lowered, factory) = await LowerTargetAsync(body);
        if (!lowered.IsExact)
        {
            return;
        }
        var replay = new IrProgramInterpreter(factory).Execute(
            lowered.Program,
            null,
            4096,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        Assert.That(
            replay.Status == IrProgramExecutionStatus.Returned && !replay.ConsumedApproximation && replay.ReturnValue?.IntegerNumericValue == expected,
            Is.True,
            $"[{name}] Status={replay.Status}, Approx={replay.ConsumedApproximation}, Actual={replay.ReturnValue?.IntegerNumericValue}, Expected={expected}"
        );
    }

    [TestCase("array-elem", "int[] a = [1]; return a[0].CompareTo(a[0] = 2);", 0)]
    [TestCase("array-elem-var-index", "int i = 0; int[] a = [1, 5]; return a[i].CompareTo(a[0] = 2);", 0)]
    public async Task ArrayElementComparableReceiverObservesLiveTargetStorage(string name, string body, int expected)
    {
        var (lowered, factory) = await LowerTargetAsync(body);

        Assert.That(lowered.IsExact, Is.True, $"[{name}] Expected exact lowering: {string.Join(", ", lowered.Abstentions)}");
        var replay = new IrProgramInterpreter(factory).Execute(
            lowered.Program,
            null,
            4096,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        Assert.That(
            replay.Status == IrProgramExecutionStatus.Returned && !replay.ConsumedApproximation && replay.ReturnValue?.IntegerNumericValue == expected,
            Is.True,
            $"[{name}] Status={replay.Status}, Approx={replay.ConsumedApproximation}, Actual={replay.ReturnValue?.IntegerNumericValue}, Expected={expected}"
        );
    }

    [Test]
    public void ArrayParameterComparableReceiverLowersExactly()
    {
        using var subject = TypedProgramSubject.Create("int Target(int[] a) => a[0].CompareTo(a[0] = 2);");

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.True);
    }

    [TestCase("array-reassigned", "int[] a = [1]; return a[0].CompareTo((a = [99])[0]);")]
    [TestCase("index-incremented", "int i = 0; int[] a = [1, 5]; return a[i].CompareTo(a[i++] = 2);")]
    [TestCase("captured-reassigned", "int[] a = [1]; System.Func<int> f = () => { a = [99]; return 0; }; return a[0].CompareTo(f());")]
    public async Task ArrayElementComparableReceiverWithReassignedStorageAbstains(string name, string body)
    {
        var (lowered, _) = await LowerTargetAsync(body);

        Assert.That(lowered.IsExact, Is.False, $"[{name}]");
    }

    private static async Task<(FrontendProgramLoweringResult Lowered, IrFactory Factory)> LowerTargetAsync(string body)
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public sealed class Box { public int Value = 1; } public static class Probe { public static int Target() { " + body + " } }"
        );
        var compilation = CSharpCompilation.Create(
            "RefLocalComparable",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(syntax)!);
        var graph = ControlFlowGraph.Create(syntax, model)!;
        var lowered = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        return (lowered, factory);
    }
}
