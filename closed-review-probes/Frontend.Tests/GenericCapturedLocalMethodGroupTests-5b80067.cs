using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class GenericCapturedLocalMethodGroupTests
{
    [TestCase("System.Func<int> Target(System.Func<int> value) { int Read() => value(); return Read; }")]
    [TestCase("System.Func<T, T> Target<T>(System.Func<T, T> value) where T : class { T Read(T item) => value(item); return Read; }")]
    [TestCase("System.Func<T> Target<T>(System.Func<int> value) where T : class { T Read() { System.GC.KeepAlive(value); return null!; } return Read; }")]
    public void CapturedDelegateParameterLowers(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void OpenContravariantDelegateWithCapturedProviderLowers()
    {
        const string member = "KeyProvider<Context<T>> Target<T>(System.Func<Context<T>, System.Guid> provider) where T : class " +
            "{ byte[] Local(Context<T> value) => provider(value).ToByteArray(); return Local; }";
        const string types = "public interface Context<T> where T : class { } " +
            "public delegate byte[] KeyProvider<in TContext>(TContext context);";
        using var subject = TypedProgramSubject.Create(member, types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void SourceCallWithAnEscapingCapturedDelegateLowers()
    {
        const string member = "System.Func<int> Target(System.Func<int> value, System.Action<System.Func<int>> hook) => Source(value, hook); " +
            "static System.Func<int> Source(System.Func<int> value, System.Action<System.Func<int>> hook) { " +
            "int Local() => value(); System.Func<int> callback = Local; hook(callback); return value; }";
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("bool Target(System.Func<int> value, System.Action<System.Func<int>> hook) { int Local() => value(); System.Func<int> callback = Local; hook(callback); return value != null; }")]
    [TestCase("bool Target<T>(System.Func<T> value, System.Action<System.Func<T>> hook) where T : class { T Local() => value(); System.Func<T> callback = Local; hook(callback); return value != null; }")]
    [TestCase("bool Target<T, U>(System.Func<T> first, System.Func<U> second) where T : class where U : class { T Local() => first(); System.Func<T> callback = Local; return object.ReferenceEquals(first, second); }")]
    [TestCase("bool Target(System.Func<string> first, System.Func<object> second) { string Local() => first(); System.Func<string> callback = Local; return object.ReferenceEquals(first, second); }")]
    [TestCase("bool Target(System.Func<int> value, string text, System.Action<System.Func<int>> hook) { string copy = text; int Local() => value(); System.Func<int> callback = Local; hook(callback); return copy == \"aaaa\"; }")]
    public void EscapingAndAliasChecksAreActuallyLowered(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("System.Func<T, T> Target<T>(System.Func<T, T> provider) { T Read(T value) => provider(value); return Read; }")]
    [TestCase("System.Func<T, T> Target<T>(System.Func<T, T> provider) where T : struct { T Read(T value) => provider(value); return Read; }")]
    [TestCase("System.Func<T, T> Target<T>(System.Func<T, T> provider) where T : class { var copy = provider; T Read(T value) => copy(value); return Read; }")]
    [TestCase("System.Func<T, T> Target<T>(System.Func<T, T> provider) where T : class { T Read(T value) => provider(value); T Other(T value) => value; return Read; }")]
    [TestCase("System.Func<T, T> Target<T>(System.Func<T, T> provider) where T : class { System.Action other = () => { }; T Read(T value) => provider(value); return Read; }")]
    [TestCase("System.Func<T> Target<T>(System.Func<T> first, System.Func<T> second) where T : class { T Read() => first() ?? second(); return Read; }")]
    [TestCase("System.Func<int> Target<T>(System.Func<T> provider) { int Read() { System.GC.KeepAlive(provider); return 1; } return Read; }")]
    [TestCase("System.Func<T> Target<T, U>(System.Func<U> provider) where T : class { T Read() { System.GC.KeepAlive(provider); return null!; } return Read; }")]
    [TestCase("System.Func<T, T> Target<T>(object captured) where T : class { T Read(T value) { System.GC.KeepAlive(captured); return value; } return Read; }")]
    public void UnreviewedOpenAndCapturedShapesRemainExcluded(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void ByReferenceLocalSignatureRemainsExcluded()
    {
        const string member = "RefProvider<T> Target<T>(System.Func<T, T> provider) where T : class { T Read(ref T value) => provider(value); return Read; }";
        using var subject = TypedProgramSubject.Create(member, "public delegate T RefProvider<T>(ref T value) where T : class;");
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("bool Target(System.Action first, System.Action second) => first == second;", false)]
    [TestCase("bool Target(System.Action first, System.Action second) => first != second;", false)]
    [TestCase("bool Target(System.Delegate first, System.Delegate second) => first == second;", false)]
    [TestCase("bool Target(System.Delegate first, System.Action second) => first == second;", true)]
    [TestCase("bool Target(System.Action first, System.Delegate second) => first != second;", true)]
    [TestCase("bool Target(System.Action first) => first == null;", true)]
    [TestCase("bool Target(System.Action first) => null == first;", true)]
    [TestCase("bool Target(System.Action first) => null != first;", true)]
    [TestCase("bool Target(System.Action first, System.Action second) => (object)first == (object)second;", true)]
    [TestCase("bool Target(System.Action first, object second) => (object)first == second;", true)]
    [TestCase("bool Target(System.Action first, System.Action second) => object.ReferenceEquals(first, second);", true)]
    [TestCase("bool Target<T>(T first, T second) where T : System.Delegate => first == second;", false)]
    [TestCase("bool Target<T>(T first, T second) where T : System.MulticastDelegate => first == second;", false)]
    [TestCase("bool Target<T>(T first, T second) where T : class => first == second;", true)]
    public void DelegateComparisonsRespectTheirBoundSemantics(string member, bool exact)
    {
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.EqualTo(exact));
    }

    [Test]
    public void UserOperatorWithOneDelegateOperandKeepsItsOwnCallPath()
    {
        const string declaration = "public sealed class Other { " +
            "public static bool operator ==(System.Action first, Other second) => true; " +
            "public static bool operator !=(System.Action first, Other second) => false; " +
            "public override bool Equals(object value) => false; public override int GetHashCode() => 0; }";
        using var subject = TypedProgramSubject.Create("bool Target(System.Action first, Other second) => first == second;", declaration);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }
}
