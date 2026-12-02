using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ImplicitStaticMethodGroupTests
{
    [Test]
    public void SourceMethodGroupIsAnUnknownPossiblyCachedDelegate()
    {
        using var subject = TypedProgramSubject.Create(
            "System.Action Target() => Callback; static void Callback() { throw new System.Exception(); }");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Not.Empty);
        Assert.That(instructions.OfType<IrHavocInstruction>().Any(havoc => havoc.Origin == IrHavocOrigin.Approximation), Is.True);
    }

    [TestCase("System.Action Target() { static void Callback() { throw new System.Exception(); } return Callback; }")]
    [TestCase("System.Func<int, int> Target() { static int Callback(int value) => value + 1; return Callback; }")]
    public void StaticLocalMethodGroupLowers(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("System.Action Target(int value) { void Callback() { System.GC.KeepAlive(value); } return Callback; }")]
    [TestCase("System.Action Target() { void Callback() { } return Callback; }")]
    [TestCase("System.Action Target(int value) { void Captures() { System.GC.KeepAlive(value); } static void Callback() { } return Callback; }")]
    [TestCase("System.Action Target<T>() { static void Callback() { } return Callback; }")]
    [TestCase("System.Action Target() { static void Callback<T>() { } return Callback<int>; }")]
    public void UnsupportedLocalMethodGroupsRemainExcluded(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void StaticLocalByReferenceSignatureRemainsExcluded()
    {
        using var subject = TypedProgramSubject.Create(
            "RefCallback Target() { static void Callback(ref int value) { } return Callback; }",
            "public delegate void RefCallback(ref int value);");
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("System.Func<int> Target() => Callback; static int Callback() => 1;", "")]
    [TestCase("System.Action<int> Target() => Callback; static void Callback(int value) { }", "")]
    [TestCase("Outer<int>.Callback<string> Target() => Callback; static int Callback(int value) => value;",
        "public static class Outer<T> { public delegate int Callback<U>(int value); }")]
    public void ClosedGenericDelegateIsAnUnknownPossiblyCachedDelegate(string member, string additionalSource)
    {
        using var subject = TypedProgramSubject.Create(member, additionalSource);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Not.Empty);
        Assert.That(instructions.OfType<IrHavocInstruction>().Any(havoc => havoc.Origin == IrHavocOrigin.Approximation), Is.True);
    }

    [TestCase("public static class C { public static System.Action<T> Target<T>() where T : class => Callback; static void Callback(object value) { } }")]
    [TestCase("public static class C { public static System.Action<System.Collections.Generic.List<T>> Target<T>() => Callback; static void Callback(object value) { } }")]
    [TestCase("public static class C { public static System.Action<T[]> Target<T>() => Callback; static void Callback(object value) { } }")]
    [TestCase("public static class C { public static Outer<T>.D<int> Target<T>() => Callback; static void Callback() { } } public class Outer<T> { public delegate void D<U>(); }")]
    public void OpenDelegateTypesRemainExcluded(string source)
    {
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create("subject", [tree], TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary));
        Assert.That(compilation.GetDiagnostics().Where(static item => item.Severity == DiagnosticSeverity.Error), Is.Empty);
        var method = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().Single(static item => item.Identifier.ValueText == "Target");
        var body = compilation.GetSemanticModel(tree).GetOperation(method)!;
        var creation = body.Descendants().OfType<IDelegateCreationOperation>().Single();
        Assert.That(CSharpOperationSemantics.IsImplicitStaticDelegateCreation(creation), Is.False);
    }

    [TestCase("System.Action Target() => System.GC.Collect;", "")]
    [TestCase("System.Action Target() => Callback<int>; static void Callback<T>() { }", "")]
    [TestCase("System.Action<T> Target<T>() where T : class => Callback; static void Callback(object value) { }", "")]
    [TestCase("System.Action Target<T>() where T : I => T.Callback;", "public interface I { static abstract void Callback(); }")]
    [TestCase("System.Action Target() => Outer<int>.Inner.Callback;", "public static class Outer<T> { public static class Inner { public static void Callback() { } } }")]
    [TestCase("System.Action Target() => Other.Callback;", "public static class Other { static Other() { throw new System.Exception(); } public static void Callback() { } }")]
    public void UncertifiedBindingsRemainUnsupported(string member, string additionalSource)
    {
        using var subject = TypedProgramSubject.Create(member, additionalSource);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }
}
