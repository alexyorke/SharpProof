using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class SourceConstructionFallbackTests
{
    [TestCase("", false)]
    [TestCase("", true)]
    [TestCase("public Entry() { }", false)]
    [TestCase("public Entry() { }", true)]
    public void BeforeFieldInitKeepsConstantInstanceStores(string constructor, bool opaqueCalls)
    {
        ArgumentNullException.ThrowIfNull(constructor);
        using var subject = TypedProgramSubject.Create(
            "int Target() => new Entry().Count;",
            "public sealed class Entry { public static int Token = 1; public int Count = 41; " + constructor + " }"
        );
        var result = subject.LowerSourceCalls(false, opaqueCalls: opaqueCalls);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var replay = subject.Execute(result, []);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(subject.Invoke([])));
    }

    [TestCase("", "public volatile float Rate = 1.5f;", false)]
    [TestCase("public Entry() { }", "public volatile float Rate = 1.5f;", false)]
    [TestCase("", "public System.Linq.Expressions.Expression<System.Func<int, int>> Test = x => x + 1;", true)]
    [TestCase("public Entry() { }", "public System.Linq.Expressions.Expression<System.Func<int, int>> Test = x => x + 1;", true)]
    public void FailedInitializerKeepsTheWholeConstructorOpaque(string constructor, string second, bool stored)
    {
        ArgumentNullException.ThrowIfNull(constructor);
        ArgumentNullException.ThrowIfNull(second);
        using var subject = TypedProgramSubject.Create(
            "int Target(int n) { var entry = new Entry(); return n; }",
            "public sealed class Entry { public int Count = 41; " + second + " " + constructor + " }"
        );
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>().ToArray();
        var call = calls.Single(item => IrOpaqueCallSite.Effects(subject.Factory, item.Operation) == IrOpaqueCallEffects.All);
        foreach (var state in calls.Where(item => item != call))
        {
            Assert.That(state.Member, Is.EqualTo(call.Member));
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, state.Operation), Is.EqualTo(IrOpaqueCallEffects.Writes));
            Assert.That(IrOperationSites.Describe(subject.Factory, state.Operation), Does.EndWith(":initialized-state"));
        }
        var first = subject.Source.IndexOf("41", StringComparison.Ordinal);
        var writes = instructions.OfType<IrWriteInstruction>().Where(write =>
            subject.Factory.GetOperationInfo(write.Operation).SourceSpan?.Start == first).ToArray();
        Assert.That(writes, Has.Length.EqualTo(stored ? 1 : 0));
        if (stored)
        {
            var value = writes[0].Value;
            if (value is IrVariableTerm variable)
            {
                value = instructions.OfType<IrAssignInstruction>().Single(assign => assign.Target == variable.Variable).Value;
            }
            Assert.That(value, Is.TypeOf<IrIntegerTerm>());
            Assert.That(((IrIntegerTerm)value!).Value, Is.EqualTo(41));
        }
        Assert.That(subject.Invoke([5]), Is.EqualTo(5));
        Assert.That(subject.LowerSourceCalls(false).IsExact, Is.False);
    }

    [Test]
    public void UnsupportedInitializerDoesNotSuppressAnOutstandingConstructorPrecondition()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() { var entry = new Entry(); return 1; }",
            "public sealed class Entry { public int Count = 41; public volatile float Rate = 1.5f; public Entry() { } }"
        );
        var result = RoslynProgramLowering.LowerCandidate(
            subject.Graph, subject.Context,
            static frame =>
            {
                var factory = frame.Factory;
                frame.SourceCallPreconditions = [new(factory.Boolean(false), factory.Boolean(true), factory.CreateOperation("requires"))];
                return true;
            },
            null, TestContext.CurrentContext.CancellationToken, opaqueCalls: true
        );
        Assert.That(result.IsExact, Is.False);
    }

    [TestCase("")]
    [TestCase("public Entry() { }")]
    public void InitializerFaultReachesTheCallersHandler(string constructor)
    {
        ArgumentNullException.ThrowIfNull(constructor);
        using var subject = TypedProgramSubject.Create(
            "int Target(int n) { try { return new Entry().Ratio; } catch (System.DivideByZeroException) { return n; } }",
            "public sealed class Entry { public int Count = 41; public int Ratio = 10 / Zero(); " +
                "private static int Zero() => 0; " + constructor + " }"
        );
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var replay = subject.Execute(result, [9]);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(subject.Invoke([9])));
    }

    private const string Types = """
        public sealed class Box<T> { public int N = 1; public Box(int n) { N = n; } }
        public sealed class Notifier { public event System.Action Changed = () => { }; public int N = 1; public Notifier(int n) { N = n; } }
        public sealed class Subscriber { public event System.Action Changed; public int N = 1; void Run() { } public Subscriber(int n) { N = n; Changed += Run; } }
        public sealed class Primary(int value) { public int Value => value; }
        public sealed record Positional(int Value) { public int Value { get; init; } = Value + 1; }
        public record PositionalBase(int Value);
        public sealed record PositionalDerived(int Value) : PositionalBase(Value + 1);
        public class PrimaryBase(int value) { public int Value => value; }
        public sealed class OnPrimary(int value) : PrimaryBase(value + 1) { }
        public readonly struct Mark { public readonly int Line; public Mark(int line) { Line = line; } }
        public readonly struct Pair<T> { public readonly T Value; public Pair(T value) { Value = value; } }
        public sealed class GenericStructArg<T> { public GenericStructArg(Pair<T> pair) { } }
        public sealed class GenericArrayArg<T> { public GenericArrayArg(T[] data) { } }
        public sealed class ParamsCollectionCtor { public ParamsCollectionCtor(params System.Collections.Generic.IEnumerable<int> values) { } }
        public sealed class OmittedDefaultsCtor { public OmittedDefaultsCtor(dynamic d = null, int[][] jagged = null) { } }
        public sealed class FloatInitializerDeclared { public volatile float Rate = 1.5f; public FloatInitializerDeclared(int n) { } }
        public sealed class UnlowerableInitializerDeclared { public System.Linq.Expressions.Expression<System.Func<int, int>> Fn = x => x + 1; public UnlowerableInitializerDeclared(int n) { } }
        public sealed class FloatInitializerImplicit { public volatile float Rate = 1.5f; }
        public sealed class UnlowerableInitializerImplicit { public System.Linq.Expressions.Expression<System.Func<int, int>> Fn = x => x + 1; }
        public class BaseWithFloat { public volatile float Rate = 1.5f; public BaseWithFloat() { } }
        public sealed class DerivedImplicitOverDeclaredFloat : BaseWithFloat { public int N = 1; }
        public class BasePlainDeclared { public BasePlainDeclared() { } }
        public sealed class DerivedImplicitFloatOverDeclared : BasePlainDeclared { public volatile float Rate = 1.5f; }
        public class BaseImplicitFloat { public volatile float Rate = 1.5f; }
        public sealed class DerivedImplicitOverImplicitFloat : BaseImplicitFloat { public int N = 1; }
        public class BaseImplicitPlain { public int X = 1; }
        public sealed class DerivedImplicitFloatOverImplicit : BaseImplicitPlain { public volatile float Rate = 1.5f; }
        public class MidImplicitOverDeclaredFloat : BaseWithFloat { public int M = 2; }
        public sealed class LeafImplicitOverMidOverDeclaredFloat : MidImplicitOverDeclaredFloat { public int N = 3; }
        public sealed class FloatInitializerWithIn { public volatile float Rate = 1.5f; public FloatInitializerWithIn(in int v) { } }
        public class Event : System.EventArgs { public Event(in Mark start) { } }
        public class Loud { public static int Count; static Loud() { System.Console.WriteLine(); } public Loud(int v) { } }
        public sealed class LoudPrimary(int v) { public static int Count; static LoudPrimary() { System.Console.WriteLine(); } }
        """;

    [TestCase("int Target(int x) { var b = new Box<int>(x); return x; }", true)]
    [TestCase("int Target(int x) { var n = new Subscriber(x); return x; }", true)]
    [TestCase(
        "int Target(int x) { try { var n = new Subscriber(x); return x; } catch (System.Exception) when (x > 0) { return 0; } }",
        true
    )]
    [TestCase("int Target(int x) { var p = new Primary(x); return x; }", true)]
    [TestCase("int Target(int x) { var p = new Positional(x); return x; }", true)]
    [TestCase("int Target(int x) { var p = new PositionalDerived(x); return x; }", true)]
    [TestCase("int Target(int x) { var p = new OnPrimary(x); return x; }", true)]
    [TestCase("int Target(int x) { var m = new Mark(x); var e = new Event(m); return x; }", true)]
    [TestCase("int Target(int x) { var e = new Event(new Mark(x)); return x; }", true)]
    [TestCase("int Target<T>(Pair<T> p) { var g = new GenericStructArg<T>(p); return 1; }", true)]
    [TestCase("int Target<T>(T[] data) { var g = new GenericArrayArg<T>(data); return 1; }", true)]
    [TestCase("int Target(System.Collections.Generic.IEnumerable<int> xs) { var p = new ParamsCollectionCtor(xs); return 1; }", true)]
    [TestCase("int Target(int x) { var f = new FloatInitializerDeclared(x); return x; }", true)]
    [TestCase("int Target(int x) { var u = new UnlowerableInitializerDeclared(x); return x; }", true)]
    [TestCase("int Target(int x) { var f = new FloatInitializerImplicit(); return x; }", true)]
    [TestCase("int Target(int x) { var u = new UnlowerableInitializerImplicit(); return x; }", true)]
    [TestCase("int Target(int x) { var d = new DerivedImplicitOverDeclaredFloat(); return x; }", true)]
    [TestCase("int Target(int x) { var d = new DerivedImplicitFloatOverDeclared(); return x; }", true)]
    [TestCase("int Target(int x) { var d = new DerivedImplicitOverImplicitFloat(); return x; }", true)]
    [TestCase("int Target(int x) { var d = new DerivedImplicitFloatOverImplicit(); return x; }", true)]
    [TestCase("int Target(int x) { var d = new LeafImplicitOverMidOverDeclaredFloat(); return x; }", true)]
    [TestCase("int Target(int x) { var f = new FloatInitializerWithIn(in x); return x; }", true)]
    [TestCase(
        "int Target(int x) { try { var f = new FloatInitializerWithIn(in x); return x; } catch (System.Exception) { return 0; } }",
        true
    )]
    [TestCase("int Target(int x) { var l = new Loud(x); return x; }", false)]
    [TestCase("int Target(int x) { var l = new LoudPrimary(x); return x; }", false)]
    public void UnexpandedConstructorsRunAsUnknownCalls(string target, bool exact)
    {
        ArgumentNullException.ThrowIfNull(target);

        using var subject = TypedProgramSubject.Create(
            target,
            Types,
            languageVersion: Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp13
        );
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.EqualTo(exact), lowering.Classification.Abstention.ToString());
        Assert.That(subject.LowerSourceCalls(false).IsExact, Is.False);
    }

    [Test]
    public void EventInitializerExpandsWithoutAnUnknownCall()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { var n = new Notifier(x); return x; }",
            Types,
            languageVersion: Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp13
        );

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.True);
        Assert.That(subject.LowerSourceCalls(false).IsExact, Is.True);
    }

    [Test]
    public void OmittedConstructorReferencesBindWithoutAnOpaqueCall()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { var o = new OmittedDefaultsCtor(); return x; }",
            Types,
            languageVersion: Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp13
        );
        var lowered = subject.LowerSourceCalls(false);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        var nulls = instructions.OfType<IrAssignInstruction>().Select(static assign => assign.Value).OfType<IrNullTerm>();
        Assert.That(nulls.Any(value => value.Type == subject.Factory.ObjectType), Is.True);
        Assert.That(nulls.Any(value => subject.Factory.GetTypeInfo(value.Type).Kind == IrTypeKind.Sequence), Is.True);
    }
}
