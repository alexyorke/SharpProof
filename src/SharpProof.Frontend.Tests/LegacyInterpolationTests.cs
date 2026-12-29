using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class LegacyInterpolationTests
{
    private static readonly Lazy<MetadataReference> NetStandard = new(() =>
    {
        var packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".nuget", "packages");
        return MetadataReference.CreateFromFile(Path.Combine(packages, "netstandard.library", "2.0.3", "build", "netstandard2.0", "ref", "netstandard.dll"));
    });

    [Test]
    public void ABranchBetweenTwoBoxedValuesPreservesBothConversions()
    {
        using var subject = TypedProgramSubject.Create(
            """string Target(ushort count, bool kind, ushort address) => $"Read {count} {(kind ? "points" : "units")} at {address}.";""",
            references: [NetStandard.Value]);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.EqualTo(2));
        var boxes = instructions.OfType<IrAllocationInstruction>().Where(allocation => allocation.AllocatedType == subject.Factory.ObjectType)
            .Select(allocation => allocation.Id.Value).Order().ToArray();
        Assert.That(boxes, Has.Length.EqualTo(2));
        var branch = instructions.OfType<IrBranchInstruction>().Min(instruction => instruction.Id.Value);
        Assert.That(boxes[0], Is.LessThan(branch));
        Assert.That(boxes[1], Is.GreaterThan(branch));
    }

    [Test]
    public void SimpleValueHolesAreBoxedEvenWithoutFormattingCalls()
    {
        using var subject = TypedProgramSubject.Create(
            """string Target(char prefix, bool flag) => $"{prefix}{(flag ? "yes" : "no")}";""",
            references: [NetStandard.Value]);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: false);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        var box = instructions.OfType<IrAllocationInstruction>().Single(allocation => allocation.AllocatedType == subject.Factory.ObjectType);
        Assert.That(box.Id.Value, Is.LessThan(instructions.OfType<IrBranchInstruction>().Min(instruction => instruction.Id.Value)));
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
    }

    [TestCase(LanguageVersion.CSharp9, false)]
    [TestCase(LanguageVersion.CSharp12, true)]
    [TestCase(LanguageVersion.CSharp12, false)]
    [TestCase(LanguageVersion.CSharp12, true, false)]
    public void CompositeFormattingWaitsForAllArguments(LanguageVersion version, bool formatLast, bool branch = true)
    {
        var expression = branch ? """$"{value}:{(flag ? "a" : "b")}:{tail.Trim()}" """ : """$"{value}:{tail.Trim()}" """;
        using var subject = TypedProgramSubject.Create(
            $"string Target(object value, bool flag, string tail) => {expression};",
            languageVersion: version, references: formatLast ? [NetStandard.Value] : null);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>()
            .OrderBy(call => call.Id.Value).Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)).ToArray();
        Assert.That(calls, Has.Length.EqualTo(2));
        Assert.That(calls[formatLast ? 0 : 1], Does.Contain("Trim"));
        Assert.That(calls[formatLast ? 1 : 0], Does.Contain("ToString"));
    }

    [TestCase("""$"{a} - {(flag ? a : b)} - {b}" """)]
    [TestCase("""a + $"{a} - {(flag ? a : b)} - {b}" """)]
    [TestCase("""$"before {a} middle {b}!" + $"after {a} {(flag ? a : b)} - {b}" """)]
    public void StringOnlyConcatenationChecksLengthAfterTheBranch(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);
        using var subject = TypedProgramSubject.Create($"string Target(string a, string b, bool flag) => {expression};",
            references: [NetStandard.Value]);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: false);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var names = lowered.Program.Blocks.Where(block => block.Name != null).Select(block => subject.Factory.GetString(block.Name!.Value));
        Assert.That(names, Does.Not.Contain("interpolation:prefix"));
        Assert.That(names, Does.Contain("concat:beyond-maximum-length"));
    }
}
