using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class IndependentGenericCaptureReviewTests
{
    [Test]
    public void GenericSourceCallWithEscapingDelegateLowersAndRuntimeCanReplaceItsCell()
    {
        const string member = "bool Target(System.Func<object> value, System.Action<System.Func<object>> hook) => Source<object>(value, hook); " +
            "static bool Source<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class { " +
            "T Local() => value(); System.Func<T> callback = Local; hook(callback); return value != null; }";
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Func<object> value = static () => new object();
        Action<Func<object>> hook = callback =>
        {
            var target = callback.Target!;
            var field = target.GetType().GetFields(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.Public |
                System.Reflection.BindingFlags.NonPublic).Single(static field => typeof(Delegate).IsAssignableFrom(field.FieldType));
            field.SetValue(target, null);
        };
        Assert.That(subject.Invoke([value, hook]), Is.EqualTo(false));
    }

    [Test]
    public void ClosedDelegateVarianceConversionIsAdmitted()
    {
        const string member = "bool Target(System.Func<Box> value) { Box Local() => value(); " +
            "System.Func<Box> callback = Local; System.Func<object> wider = callback; " +
            "return object.ReferenceEquals(callback, wider); }";
        using var subject = TypedProgramSubject.Create(member, "public sealed class Box { }");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void CapturedDelegateVarianceArrayStoreIsActuallyLowered()
    {
        const string member = "void Target(System.Func<object>[] values, System.Func<Box> value) { Box Local() => value(); " +
            "System.Func<Box> callback = Local; System.Func<object> wider = callback; values[0] = wider; }";
        using var subject = TypedProgramSubject.Create(member, "public sealed class Box { }");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("bool Target<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class => Source<T>(value, hook); " +
        "static bool Source<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class { " +
        "T Local() => value(); System.Func<T> callback = Local; hook(callback); return value != null; }")]
    [TestCase("bool Target(System.Func<object> value, System.Action<System.Func<object>> hook) => Middle<object>(value, hook); " +
        "static bool Middle<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class => Source<T>(value, hook); " +
        "static bool Source<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class { " +
        "T Local() => value(); System.Func<T> callback = Local; hook(callback); return value != null; }")]
    public void OpenAndNestedGenericSourceCallsAreActuallyLowered(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void GenericCapturedDelegateInsideSharedFilterFrameIsActuallyLowered()
    {
        const string member = "bool Target(System.Func<object> value, System.Action<System.Func<object>> hook, bool filter) { " +
            "try { return Source<object>(value, hook); } catch (System.Exception) when (filter) { return true; } } " +
            "static bool Source<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class { " +
            "T Local() => value(); System.Func<T> callback = Local; hook(callback); return value != null; }";
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("System.Func<object> Target(System.Func<object> value, System.Action<System.Func<object>> hook) => Source<object>(value, hook); " +
        "static System.Func<T> Source<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class { " +
        "T Local() => value(); System.Func<T> callback = Local; hook(callback); return value; }")]
    [TestCase("System.Func<object> Target(System.Func<object> value, System.Action<System.Func<object>> hook) { Source<object>(value, hook); return value; } " +
        "static System.Func<T> Source<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class { " +
        "T Local() => value(); System.Func<T> callback = Local; hook(callback); return value; }")]
    public void GenericSourceCallOldValueControlsActuallyLower(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void ClosedTargetWithOpenAndScalarCapturesRespectsDocumentedLimit()
    {
        const string member = "System.Func<int> Target<T>(System.Func<T> provider, int n) where T : class " +
            "{ int Local() { System.GC.KeepAlive(provider); return n; } return Local; }";
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void ClosedTargetWithOpenAndScalarCapturesAndHookActuallyLowers()
    {
        const string member = "bool Target<T>(System.Func<T> provider, int n, System.Action<System.Func<int>> hook) where T : class " +
            "{ int Local() { System.GC.KeepAlive(provider); return n; } System.Func<int> callback = Local; " +
            "hook(callback); return provider != null && n == 1; }";
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void PointerSignatureRespectsDocumentedLimit()
    {
        var tree = CSharpSyntaxTree.ParseText("public unsafe delegate void D(int* p); public static class Subject { " +
            "public static unsafe D Target<T>(System.Func<T> value) where T : class { " +
            "void Local(int* p) { System.GC.KeepAlive(value); } return Local; } }");
        var compilation = CSharpCompilation.Create("UnsafeCaptureReview", [tree], TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true));
        Assert.That(compilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(method)!);
        var result = RoslynProgramLowering.LowerCandidate(ControlFlowGraph.Create(method, model)!, context,
            static _ => true, null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        Assert.That(result.IsExact, Is.False, "Pointer-signature local delegate should remain outside the documented increment.");
    }

    [Test]
    public void ReceiverCapturingLocalFunctionIsRefused()
    {
        var tree = CSharpSyntaxTree.ParseText("public sealed class Subject { private int field; " +
            "public System.Func<int> Target() { int Local() => field; return Local; } }");
        var compilation = CSharpCompilation.Create("InstanceCaptureReview", [tree], TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.That(compilation.GetDiagnostics().Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var root = tree.GetRoot();
        var method = root.DescendantNodes().OfType<MethodDeclarationSyntax>().Single();
        var local = root.DescendantNodes().OfType<LocalFunctionStatementSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var flow = model.AnalyzeDataFlow(local)!;
        var context = new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(method)!);
        context.ModelReceiver();
        var result = RoslynProgramLowering.LowerCandidate(ControlFlowGraph.Create(method, model)!, context,
            static _ => true, null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        Assert.That(result.IsExact, Is.False, "Receiver capture was admitted; captured symbols: " + string.Join(", ", flow.CapturedInside.Select(static symbol => symbol.Name)));
    }
}
