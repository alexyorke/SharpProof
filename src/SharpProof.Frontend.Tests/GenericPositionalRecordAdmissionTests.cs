using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class GenericPositionalRecordAdmissionTests
{
    [TestCase("int Target(int x) => new Wrapper<int>(x).Value;", "public sealed record Wrapper<T>(T Value);", 7, 7)]
    [TestCase("string Target(string s) => new Wrapper<string>(s).Value;", "public sealed record Wrapper<T>(T Value);", "abc", "abc")]
    [TestCase("int Target(int x) => new Pair<int, int>(x, x + 1).Left;", "public sealed record Pair<TLeft, TRight>(TLeft Left, TRight Right);", 9, 9)]
    [TestCase("int Target(int x) => Make(x).Value; static Wrapper<int> Make(int value) => new(value);", "public sealed record Wrapper<T>(T Value);", 11, 11)]
    public void GenericPositionalRecordsLowerWithoutOpaqueCalls(string target, string declaration, object input, object expected)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(declaration);

        using var subject = TypedProgramSubject.Create(target, declaration, languageVersion: LanguageVersion.CSharp13);
        var token = TestContext.CurrentContext.CancellationToken;
        var type = subject.Compilation.GetTypeByMetadataName("Wrapper`1")
            ?? subject.Compilation.GetTypeByMetadataName("Pair`2")!;
        var constructor = type.InstanceConstructors.Single(static candidate => !candidate.IsImplicitlyDeclared && candidate.Parameters.Length > 0);

        Assert.That(CSharpOperationSemantics.IsDirectObjectConstructor(constructor, true, token), Is.True);
        Assert.That(subject.Invoke([input]), Is.EqualTo(expected));

        var strict = subject.LowerSourceCalls(false, opaqueCalls: false);
        Assert.That(strict.IsExact, Is.True, strict.Classification.Abstention.ToString());

        var opaque = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(opaque.IsExact, Is.True, opaque.Classification.Abstention.ToString());
        var instructions = opaque.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrAllocationInstruction>().Count(), Is.EqualTo(1));
        Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.Zero);
    }

    [TestCase("public sealed record Wrapper<T>(T Value) { ~Wrapper() { } }", "Wrapper`1")]
    [TestCase("public sealed record Wrapper<T>(T Value) { public int Extra { get; } = 1; }", "Wrapper`1")]
    [TestCase("public record Base<T>(T Value); public sealed record Child<T>(T Value) : Base<T>(Value);", "Child`1")]
    [TestCase("public record struct Wrapper<T>(T Value);", "Wrapper`1")]
    public void DisqualifiedGenericPositionalRecordsStayRejected(string declaration, string typeName)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(typeName);

        using var subject = TypedProgramSubject.Create("int Target(int x) => 0;", declaration, languageVersion: LanguageVersion.CSharp13);
        var token = TestContext.CurrentContext.CancellationToken;
        var type = subject.Compilation.GetTypeByMetadataName(typeName)!;
        var constructor = type.InstanceConstructors.Single(static candidate => !candidate.IsImplicitlyDeclared && candidate.Parameters.Length > 0);

        Assert.That(CSharpOperationSemantics.IsDirectObjectConstructor(constructor, true, token), Is.False);
    }

    [TestCase("public sealed record Wrapper<T>(T Value) { static Wrapper() { throw new System.InvalidOperationException(); } }")]
    [TestCase("public sealed record Wrapper<T>(T Value) { static int Seed = Log(); static int Log() { System.Console.WriteLine(1); return 1; } }")]
    public void EffectfulStaticInitializationOnGenericPositionalRecordStaysOpaque(string declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);

        using var subject = TypedProgramSubject.Create(
            "int Target(int x) => new Wrapper<int>(x).Value;",
            declaration,
            languageVersion: LanguageVersion.CSharp13
        );

        var strict = subject.LowerSourceCalls(false, opaqueCalls: false);
        Assert.That(strict.IsExact, Is.False);

        var opaque = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(opaque.IsExact, Is.False);
    }
}
