using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ImplicitInstanceMethodGroupTests
{
    [TestCase("System.Action Target(Other receiver) => receiver.Callback;", "public sealed class Other { public void Callback() { } }")]
    [TestCase("System.Func<int, int> Target(Other receiver) => receiver.Callback;", "public sealed class Other { public int Callback(int value) => value + 1; }")]
    public void NonvirtualSourceBindingLowers(string member, string additionalSource)
    {
        using var subject = TypedProgramSubject.Create(member, additionalSource);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("System.Action Target(IOther receiver) => receiver.Callback;", "public interface IOther { void Callback(); }")]
    [TestCase("System.Action Target(Other receiver) => receiver.Callback;", "public class Other { public virtual void Callback() { } }")]
    [TestCase("System.Action Target(Derived receiver) => receiver.Callback;", "public class Other { public virtual void Callback() { } } public sealed class Derived : Other { public override void Callback() { } }")]
    public void VirtualReferenceBindingLowers(string member, string additionalSource)
    {
        using var subject = TypedProgramSubject.Create(member, additionalSource);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void VirtualBindingDoesNotCertifyAnUnrepresentedRetainedReceiver()
    {
        using var subject = TypedProgramSubject.Create("System.Action Target() => new Other().Callback;",
            "public class Other { public virtual void Callback() { } }");
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var memory = ResourceMemoryProgram.Evaluate(lowering.Program, new("CoreCLR", "8.0.32", "x64", 8),
            TestContext.CurrentContext.CancellationToken);
        Assert.That(memory.Verified, Is.False);
        Assert.That(memory.Bounds, Is.Null);
    }

    [Test]
    public void InterfaceBindingRequiresTheOpaqueEffectsPath()
    {
        using var subject = TypedProgramSubject.Create("System.Action Target(IOther receiver) => receiver.Callback;",
            "public interface IOther { void Callback(); }");
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }

    [Test]
    public void VirtualBindingStillRequiresSafeDeclaringTypeInitialization()
    {
        using var subject = TypedProgramSubject.Create("System.Action Target(Other receiver) => receiver.Callback;",
            "public class Other { static Other() { throw new System.Exception(); } public virtual void Callback() { } }");
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("System.Action Target<T>(T receiver) where T : class, IOther => receiver.Callback;",
        "public interface IOther { void Callback(); }")]
    [TestCase("System.Action Target<T>(Child<T> receiver) => receiver.Callback;",
        "public class Parent { public virtual void Callback() { } } public class Child<T> : Parent { }")]
    public void VirtualBindingRejectsOpenReceiverTypes(string member, string additionalSource)
    {
        using var subject = TypedProgramSubject.Create(member, additionalSource);
        var tree = subject.Compilation.SyntaxTrees.Single();
        var syntax = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Target");
        var creation = subject.Compilation.GetSemanticModel(tree).GetOperation(syntax)!.Descendants()
            .OfType<IDelegateCreationOperation>().Single();
        Assert.That(CSharpOperationSemantics.IsImplicitVirtualDelegateCreation(creation), Is.False);
    }

    [Test]
    public void BaseMethodGroupDoesNotUseVirtualDispatch()
    {
        using var subject = TypedProgramSubject.Create("System.Action Target() => null;",
            "public class Parent { public virtual void Callback() { } } " +
            "public class Child : Parent { public System.Action Bind() => base.Callback; }");
        var tree = subject.Compilation.SyntaxTrees.Single();
        var syntax = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Bind");
        var creation = subject.Compilation.GetSemanticModel(tree).GetOperation(syntax)!.Descendants()
            .OfType<IDelegateCreationOperation>().Single();
        var target = (IMethodReferenceOperation)creation.Target;
        Assert.That(target.IsVirtual, Is.True);
        Assert.That(CSharpOperationSemantics.IsBaseAccess(target.Instance), Is.True);
        Assert.That(CSharpOperationSemantics.IsImplicitInstanceDelegateCreation(creation), Is.False);
        Assert.That(CSharpOperationSemantics.IsImplicitVirtualDelegateCreation(creation), Is.False);
    }

    [TestCase("System.Action Target(Other receiver) => receiver.Callback<int>;", "public class Other { public void Callback<T>() { } }")]
    [TestCase("System.Action Target(Other<int> receiver) => receiver.Callback;", "public class Other<T> { public void Callback() { } }")]
    [TestCase("System.Action Target(Outer<int>.Inner receiver) => receiver.Callback;", "public class Outer<T> { public class Inner { public void Callback() { } } }")]
    [TestCase("System.Action Target(Other receiver) => receiver.Callback;", "public struct Other { public void Callback() { } }")]
    [TestCase("System.Action Target(Other receiver) => receiver.Callback;", "public class Other { } public static class Extensions { public static void Callback(this Other receiver) { } }")]
    [TestCase("System.Action<T> Target<T>(Other receiver) where T : class => receiver.Callback;", "public class Other { public void Callback(object value) { } }")]
    [TestCase("RefDelegate Target(Other receiver) => receiver.Callback;", "public delegate void RefDelegate(ref int value); public class Other { public void Callback(ref int value) { } }")]
    [TestCase("RefDelegate Target(IOther receiver) => receiver.Callback;", "public delegate void RefDelegate(ref int value); public interface IOther { void Callback(ref int value); }")]
    public void ExcludedTargetsStillAbstain(string member, string additionalSource)
    {
        using var subject = TypedProgramSubject.Create(member, additionalSource);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }
}
