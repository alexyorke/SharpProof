using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class StructTupleElementLoweringTests
{
    private const string Types = """
        public sealed class TimerConfig { public bool ResetOnActivity { get; init; } }
        public readonly struct Color
        {
            public readonly double Red;
            public static implicit operator int(Color color) => throw new System.InvalidOperationException();
        }
        """;

    [TestCase(
        "System.Collections.Generic.Dictionary<string, (System.Timers.Timer, TimerConfig)> values",
        "foreach ((_, (System.Timers.Timer timer, TimerConfig _)) in values) timer.Stop();"
    )]
    [TestCase(
        "System.Collections.Generic.Dictionary<string, (System.Timers.Timer, TimerConfig)> values",
        "foreach ((string key, (System.Timers.Timer _, TimerConfig config)) in values) if (config.ResetOnActivity) _ = key.Length;"
    )]
    [TestCase(
        "System.Collections.Generic.List<(string, (System.Timers.Timer, TimerConfig))> values",
        "foreach ((_, (System.Timers.Timer timer, TimerConfig _)) in values) timer.Stop();"
    )]
    [TestCase(
        "System.Collections.Generic.Dictionary<string, (Color?, int)> values",
        "foreach ((_, (Color? color, int count)) in values) { _ = color; _ = count; }"
    )]
    public void TupleIteration(string parameter, string body)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("void Target(" + parameter + ") { " + body + " }", Types, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>();
        var names = calls.Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name));
        var expected = parameter.Contains("Dictionary", StringComparison.Ordinal) ? 1 : 0;
        Assert.That(names.Count(static name => name.Contains("Deconstruct", StringComparison.Ordinal)), Is.EqualTo(expected));
    }

    [TestCase("int color")]
    [TestCase("int _")]
    public void NestedTargetsWithAUserConversionKeepTheRefusal(string target)
    {
        ArgumentNullException.ThrowIfNull(target);

        using var subject = TypedProgramSubject.Create(
            "void Target(System.Collections.Generic.Dictionary<string, (Color, int)> values) { " +
            "foreach ((_, (" + target + ", int _)) in values) { } }",
            Types,
            admitsUnknownCalls: true
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("void Target((int, (Color, int)) row) { (int id, (int _, int code)) = row; }")]
    [TestCase("void Target(Color color) { (int id, (int _, int code)) = (1, (color, 2)); }")]
    public void ADiscardCannotSkipAnImplicitConversion(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Types, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        var assignment = subject.Graph.Blocks.SelectMany(static block => block.Operations)
            .SelectMany(static root => root.DescendantsAndSelf()).OfType<IDeconstructionAssignmentOperation>().Single();
        var components = assignment.Value.DescendantsAndSelf().Select(static part =>
            $"{part.Kind} {part.Type} {part.IsImplicit} {(part as IConversionOperation)?.OperatorMethod}");
        Assert.That(lowered.IsExact, Is.False, string.Join("\n", components));
    }
}
