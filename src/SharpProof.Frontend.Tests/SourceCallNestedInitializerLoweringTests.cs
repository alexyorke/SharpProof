using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class SourceCallNestedInitializerLoweringTests
{
    private const string Declarations = """
        public static class Side
        {
            public static int Hits;
            public static int Touch() { Hits++; return 1; }
        }
        public class Enclosing
        {
            static Enclosing() { Side.Touch(); }
            public static int PlainOuter(int x) => x;
            public static class Nested
            {
                private static readonly int s_token = Side.Touch();
                public static int Field = Side.Touch();
                public static int Plain(int x) => x;
                public static int ReadsToken(int x) => x + s_token;
                public static class Inner
                {
                    private static readonly int s_inner = Side.Touch();
                    public static int Deep(int x) => x;
                }
            }
            public class NestedClass
            {
                private static readonly int s_token = Side.Touch();
                public NestedClass() { }
                public int Inst(int x) => x;
            }
        }
        public class Enclosing2
        {
            private static readonly int s_outer = Side.Touch();
            public static class Nested
            {
                private static readonly int s_token = Side.Touch();
                public static int Plain(int x) => x;
            }
        }
        public class Enclosing3
        {
            public static int OuterToken = Side.Touch();
            static Enclosing3() { Side.Touch(); }
            public static class Nested
            {
                private static readonly int s_token = OuterToken;
                public static int Plain(int x) => x;
            }
        }
        public class ExplicitNested
        {
            static ExplicitNested() { Side.Touch(); }
            public static int Plain(int x) => x;
        }
        """;

    [TestCase("int Target(int x) => Enclosing.Nested.Plain(x);", true, true)]
    [TestCase("int Target(int x) => Enclosing.Nested.Inner.Deep(x);", true, true)]
    [TestCase("int Target(int x) => Enclosing3.Nested.Plain(x);", true, true)]
    [TestCase("int Target(int x) => Enclosing.Nested.ReadsToken(x);", true, true)]
    [TestCase("int Target(int x) => Enclosing2.Nested.Plain(x);", true, true)]
    [TestCase("int Target() => Enclosing.Nested.Field;", true, true)]
    [TestCase("int Target(Enclosing.NestedClass n, int x) => n.Inst(x);", true, false)]
    [TestCase("object Target() => new Enclosing.NestedClass();", true, true)]
    [TestCase("int Target(int x) => ExplicitNested.Plain(x);", true, true)]
    [TestCase("int Target(int x) => Enclosing.PlainOuter(x);", true, true)]
    [TestCase("int Target() { try { _ = Enclosing.Nested.Field; } catch { return 0; } return Enclosing.Nested.Field; }", false, false)]
    public void NestedInExplicitOuterLeadingStaticCalls(string member, bool expectedExact, bool expectedIncomplete)
    {
        ArgumentNullException.ThrowIfNull(member);
        var subject = LoweringOnlySubject.Create(member, Declarations);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph, context, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.EqualTo(expectedExact), lowered.Classification.Abstention.ToString());
        if (lowered.IsExact)
        {
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.EqualTo(!expectedIncomplete));
        }
    }

    // An extension-block member's declaring type is the synthesized
    // extension type nested in Guard. Admission is type-local to that type,
    // but the call still takes an initializer unchecked: Guard's explicit
    // constructor does run at runtime for such calls, so its effects must
    // stay incomplete rather than be assumed away.
    [Test]
    public void ExtensionBlockMemberInExplicitClassLowersWithIncompleteInitializerEffects()
    {
        var subject = LoweringOnlySubject.Create(
            "int Target(int x) => string.Id(x);",
            """
            public static class Side { public static int Hits; public static int Touch() { Hits++; return 1; } }
            public static class Guard
            {
                static Guard() { Side.Touch(); }
                extension(string) { public static int Id(int x) { return x; } }
            }
            """,
            languageVersion: LanguageVersion.Preview,
            admitsUnknownCalls: true);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph, context, static _ => true, null,
            TestContext.CurrentContext.CancellationToken, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
    }
}
