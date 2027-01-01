using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class StringSpanLoweringTests
{
    private const string Types = """
        public class Sink {
          public void Send(System.ReadOnlySpan<char> t) { System.GC.KeepAlive(t.Length); }
          public void Two(int n, System.ReadOnlySpan<char> t = default, int hue = 2) { }
          public virtual void Virt(System.ReadOnlySpan<char> t) { }
          public static void Stat(System.ReadOnlySpan<char> t) { }
          public int Count(System.ReadOnlySpan<char> t) => t.Length;
          public void Both(System.ReadOnlySpan<char> a, string b, System.ReadOnlySpan<char> c) { }
          public void Refd(ref int x, System.ReadOnlySpan<char> t) { }
          public void Read(in System.ReadOnlySpan<char> t) { }
          public Sink(System.ReadOnlySpan<char> t) { }
          public Sink() { }
          public object this[System.ReadOnlySpan<char> t] => null;
        }
        public interface ISink { void Send(System.ReadOnlySpan<char> t); }
        public static class Ext { public static void Ex(this Sink s, System.ReadOnlySpan<char> t) { } }
        """;

    [TestCase("void Target(Sink k) { k.Send(\"a\"); }")]
    [TestCase("void Target(Sink k, string s) { k.Send(s); }")]
    [TestCase("void Target(Sink k, string s) { k.Read(s); }")]
    [TestCase("void Target(Sink k) { k.Two(1, \"a\"); }")]
    [TestCase("void Target(Sink k) { k.Virt(\"a\"); }")]
    [TestCase("void Target(Sink k, int x) { k.Send(((nint)x + 1).ToString()); }")]
    [TestCase("void Target() { Sink.Stat(\"a\"); }")]
    [TestCase("int Target(Sink k) { return k.Count(\"a\"); }")]
    [TestCase("void Target(Sink k, string s) { k.Both(s, s, \"c\"); }")]
    [TestCase("void Target(Sink k) { int x = 1; k.Refd(ref x, \"c\"); }")]
    [TestCase("object Target() { return new Sink(\"c\"); }")]
    [TestCase("object Target(Sink k) { return k[\"c\"]; }")]
    [TestCase("void Target(ISink k) { k.Send(\"a\"); }")]
    [TestCase("void Target(Sink k) { k.Ex(\"a\"); }")]
    [TestCase("bool Target(string s) { return System.MemoryExtensions.IsWhiteSpace(s); }")]
    public void AStringArgumentToASpanParameterLowers(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void TheBuiltInSpanConversionLowersToo()
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(Sink k, string s) { k.Virt(s); }",
            Types,
            languageVersion: Microsoft.CodeAnalysis.CSharp.LanguageVersion.Latest
        );

        Assert.That(Lower(subject).IsExact, Is.True);
    }

    [TestCase("System.ReadOnlySpan<char> Target(string text) => text;")]
    [TestCase("System.ReadOnlySpan<char> Target(string[] lines) => lines[0];")]
    [TestCase("System.ReadOnlySpan<char> Target(string text) { System.ReadOnlySpan<char> view = text; return view; }")]
    [TestCase("void Target(System.IO.TextWriter w, string s) { System.ReadOnlySpan<char> x = s; w.Write(x); }")]
    public void StringSpanValuesLower(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("void Target(Sink k, string s) { k.Send((System.ReadOnlySpan<char>)s); }")]
    [TestCase("void Target(Sink k, int x) { k.Send(((nint?)x + 1).ToString()); }")]
    public void AnotherUseKeepsItsRefusal(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Types);

        Assert.That(Lower(subject).IsExact, Is.False);
    }

    [TestCase(0, typeof(NullReferenceException), nameof(IrExceptionKind.NullReference))]
    [TestCase(1, typeof(IndexOutOfRangeException), nameof(IrExceptionKind.IndexOutOfRange))]
    public void ReadChecksTheReceiverAfterBorrowingTheArgument(int index, Type expected, string kind)
    {
        using var subject = TypedProgramSubject.Create(
            "void Target(int index) { Sink sink = null; var lines = new string[1]; sink.Read(lines[index]); }", Types
        );
        var lowering = Lower(subject);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Invoke([index]), Is.TypeOf(expected));

        var factory = subject.Factory;
        var inputs = ImmutableDictionaryCapture.Create(
            subject.Context.Parameters, binding => binding.Entry, binding => subject.Value(binding.Entry, index)
        );
        var options = new IrProgramReplayOptions(request =>
            factory.GetTypeInfo(factory.GetVariableInfo(request.Variable).Type).CreateDefaultValue(factory)
        );
        var replay = new IrProgramInterpreter(factory).Execute(
            lowering.Program, inputs, 1000, options, TestContext.CurrentContext.CancellationToken
        );
        Assert.That(replay.Exception?.Kind, Is.EqualTo(Enum.Parse<IrExceptionKind>(kind)));
    }

    [Test]
    public void ACalleeThatIsNotExpandedTakesTheSpan()
    {
        using var subject = TypedProgramSubject.Create("void Target(string s) { Sink.Stat(s); }", Types, admitsUnknownCalls: true);
        var session = TotalSourceCallSession.CreatePrepared(
            subject.Compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true,
            refusesExpansion: true,
            unknownInitializerCalls: true
        );
        var lowering = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session).Lower(
            subject.Graph
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void WithoutUnknownCallsTheConversionIsNotLowered()
    {
        using var subject = TypedProgramSubject.Create("void Target(Sink k) { k.Virt(\"a\"); }", Types);

        Assert.That(Lower(subject, opaqueCalls: false).IsExact, Is.False);
    }

    private static FrontendProgramLoweringResult Lower(TypedProgramSubject subject, bool opaqueCalls = true)
    {
        var session = TotalSourceCallSession.CreatePrepared(
            subject.Compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: opaqueCalls
        );
        return new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session).Lower(subject.Graph);
    }
}
