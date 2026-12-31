using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class GuardedJoinStaticPropertyLoweringTests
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
            public static T CheckNamed<T>(T value, string name) where T : class
            {
                if (value is null) throw new System.ArgumentNullException(name);
                return value;
            }
            public static T CheckCoalesce<T>(T value) where T : class =>
                value ?? throw new System.ArgumentNullException(nameof(value));
        }
        public readonly struct HolderChain
        {
            private readonly string _calendar;
            public HolderChain(string calendar) { _calendar = calendar; }
            public string Direct => _calendar;
            public string Calendar => Direct;
        }
        public static class CalendarSystem
        {
            public static string Iso { get; } = "iso";
        }
        public readonly struct Holder
        {
            private readonly string _calendar;
            public Holder(string calendar) { _calendar = calendar; }
            public string Calendar => _calendar;
        }
        public sealed class Sink
        {
            public void Write(string value) { System.Console.WriteLine(Cache<int>.Direct + value); }
        }
        public static class Cache<T>
        {
            public static int Direct = System.Environment.TickCount;
            public static int Value { get; set; }
            public static int Marker { get; } = 7;
            public static string Label { get; } = "label";
        }
        public static class Slots
        {
            [System.ThreadStatic] public static int Value = System.Console.Read();
            [field: System.ThreadStatic] public static int Prop { get; set; } = System.Console.Read();
        }
        """;

    // The NodaTime WriteXml shape: an entry null guard, a conditional branch
    // on a pure selector compared with a static property, a metadata call on
    // the entry writer inside the branch, then a static property read after
    // the branch joins. The initializer effects stay on the reading path.
    [TestCase("void Target(Holder h, System.Xml.XmlWriter writer) { Guard.Check(writer); if (h.Calendar != CalendarSystem.Iso) { writer.WriteAttributeString(\"calendar\", h.Calendar); } writer.WriteString(Cache<string>.Label); }")]
    [TestCase("void Target(Holder h, System.Xml.XmlWriter writer) { Guard.Check(writer); writer.WriteAttributeString(\"zone\", h.Calendar); if (h.Calendar != CalendarSystem.Iso) { writer.WriteAttributeString(\"calendar\", h.Calendar); } writer.WriteString(Cache<string>.Label); }")]
    [TestCase("void Target(Holder h, System.Xml.XmlWriter writer) { Guard.Check(writer); if (h.Calendar == CalendarSystem.Iso) { } else { writer.WriteAttributeString(\"calendar\", h.Calendar); } writer.WriteString(Cache<string>.Label); }")]
    [TestCase("void Target(System.Xml.XmlWriter writer) { Guard.Check(writer); if (Cache<int>.Marker != 0) { writer.WriteString(\"x\"); } writer.WriteString(Cache<string>.Label); }")]
    [TestCase("void Target(Holder h, bool flag, System.Xml.XmlWriter writer) { Guard.Check(writer); if (h.Calendar != CalendarSystem.Iso) { if (flag) { writer.WriteString(\"x\"); } } writer.WriteString(Cache<string>.Label); }")]
    [TestCase("int Target(Holder h, System.Xml.XmlWriter writer) { Guard.Check(writer); if (h.Calendar != CalendarSystem.Iso) { writer.WriteAttributeString(\"calendar\", h.Calendar); } return Cache<int>.Value; }")]
    [TestCase("int Target(bool flag, System.Xml.XmlWriter writer) { Guard.Check(writer); if (flag) { writer.WriteString(\"x\"); } return Cache<int>.Value; }")]
    // Faithful census shapes: the two-argument nameof guard used by the
    // NodaTime Preconditions helper, the equivalent coalesce-throw helper,
    // and a branch argument read through a single-member-return getter chain.
    [TestCase("void Target(Holder h, System.Xml.XmlWriter writer) { Guard.CheckNamed(writer, nameof(writer)); if (h.Calendar != CalendarSystem.Iso) { writer.WriteAttributeString(\"calendar\", h.Calendar); } writer.WriteString(Cache<string>.Label); }")]
    [TestCase("void Target(Holder h, System.Xml.XmlWriter writer) { Guard.CheckCoalesce(writer); if (h.Calendar != CalendarSystem.Iso) { writer.WriteAttributeString(\"calendar\", h.Calendar); } writer.WriteString(Cache<string>.Label); }")]
    [TestCase("void Target(HolderChain h, System.Xml.XmlWriter writer) { Guard.Check(writer); if (h.Calendar != CalendarSystem.Iso) { writer.WriteAttributeString(\"calendar\", h.Calendar); } writer.WriteString(Cache<string>.Label); }")]
    public void AStaticReadAfterAGuardedBranchCallKeepsItsInitializerOnTheReadingPath(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        Check(member);
    }

    [TestCase("int Target(Holder h, Sink sink) { Guard.Check(sink); if (h.Calendar != CalendarSystem.Iso) { sink.Write(h.Calendar); } return Cache<int>.Value; }")]
    [TestCase("int Target(Holder h, System.Xml.XmlWriter writer) { Guard.Check(writer); if (h.Calendar != CalendarSystem.Iso) { writer.WriteString(Cache<string>.Label); } return Cache<int>.Value; }")]
    [TestCase("int Target(Holder h, System.Xml.XmlWriter writer, Sink sink) { Guard.Check(writer); if (h.Calendar != CalendarSystem.Iso) { writer.WriteString(\"calendar\"); } else { sink.Write(\"x\"); } return Cache<int>.Value; }")]
    [TestCase("int Target(bool flag, System.Xml.XmlWriter writer) { Guard.Check(writer); if (flag) { writer.WriteString(\"x\"); } return Slots.Value; }")]
    [TestCase("int Target(bool flag, System.Xml.XmlWriter writer) { Guard.Check(writer); if (flag) { writer.WriteString(\"x\"); } return Slots.Prop; }")]
    public void AStaticReadAfterAnUnbenignBranchCallStaysRefused(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, ExtraTypes, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False, lowered.Classification.Abstention.ToString());
    }

    private static void Check(string member)
    {
        using var subject = TypedProgramSubject.Create(member, ExtraTypes, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToArray();
        Assert.That(
            instructions.OfType<IrCallInstruction>().Any(call =>
                IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All &&
                subject.Factory.GetOperationInfo(call.Operation).SourceSpan is { } span &&
                (subject.Source.Substring(span.Start, span.Length).Contains("Cache<", StringComparison.Ordinal) ||
                    subject.Source.Substring(span.Start, span.Length).Contains("CalendarSystem.", StringComparison.Ordinal))),
            Is.True
        );
        Assert.That(
            instructions.OfType<IrThrowInstruction>().Any(thrown => thrown.ExceptionKind == IrExceptionKind.Unknown),
            Is.True
        );
    }
}
