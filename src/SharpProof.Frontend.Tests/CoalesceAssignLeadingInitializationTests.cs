using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// A coalesce assignment evaluates its target on every path (the null
// test) and its assigned value only when the target is null.
// LeadingInitialization therefore descends into the target, like the
// left operand of a coalesce expression and the static target of a
// compound assignment, and never into the assigned value.
[TestFixture]
public sealed class CoalesceAssignLeadingInitializationTests
{
    private const string ExtraTypes =
        """
        public static class Guard
        {
            public static T Check<T>(T value) where T : class
            {
                if (value is null) throw new System.ArgumentNullException(nameof(value));
                return value;
            }
        }
        public static class CalendarSystem
        {
            public static string Iso { get; } = "iso";
        }
        public sealed class Holder
        {
            private readonly string _calendar;
            public Holder(string calendar) { _calendar = calendar; }
            public string Calendar => _calendar;
            public string? Extra { get; set; }
        }
        public sealed class RefHolder
        {
            public string? Extra { get; set; }
        }
        public static class RefHost
        {
            public static int Direct = System.Environment.TickCount;
            public static RefHolder GetHolder(ref int x) { x++; return new RefHolder(); }
        }
        public static class Cache<T>
        {
            public static int Direct = System.Environment.TickCount;
            public static string Label { get; } = "label";
        }
        public sealed class Sink
        {
            public void Write(string value) { System.Console.WriteLine(Cache<int>.Direct + value); }
        }
        """;

    [TestCase("string? Target(Holder h) { if (h == null) { throw new System.ArgumentNullException(nameof(h)); } return h.Extra ??= \"x\"; }")]
    [TestCase("void Target(Holder h, System.Xml.XmlWriter writer) { Guard.Check(writer); h.Extra ??= \"x\"; if (h.Calendar != CalendarSystem.Iso) { writer.WriteAttributeString(\"c\", h.Calendar); } writer.WriteString(\"done\"); }")]
    public void CoalesceAssignmentAfterEntryGuardsLowersExact(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, ExtraTypes, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    // The coalesce target's receiver call is the leading ref call: taking
    // the address of x reads nothing, so the call can include the
    // initializer effects of its beforefieldinit owner.
    [Test]
    public void CoalesceAssignmentOnLeadingRefCallReceiverKeepsInitializerEffects()
    {
        using var subject = TypedProgramSubject.Create(
            "string? Target(int x) { var result = RefHost.GetHolder(ref x).Extra ??= \"y\"; return result; }",
            ExtraTypes,
            admitsUnknownCalls: true
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
    }

    // The assigned value runs only when the target is null, so a static
    // read there is not a leading initialization and does not admit the
    // surrounding guarded path: after an unbenign branch call (Sink.Write
    // reads Cache<int> storage) the coalesce assignment stays refused.
    [Test]
    public void CoalesceAssignedStaticReadAfterUnbenignBranchStaysRefused()
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(bool flag, Sink sink) { Guard.Check(sink); if (flag) { sink.Write(\"x\"); } string? local = null; local ??= Cache<string>.Label; sink.Write(local); }",
            ExtraTypes,
            admitsUnknownCalls: true
        );
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }
}
