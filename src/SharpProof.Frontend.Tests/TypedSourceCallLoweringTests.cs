using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
[Parallelizable(ParallelScope.Children)]
public sealed class TypedSourceCallLoweringTests
{
    [TestCase("object Target(dynamic x) => x;")]
    [TestCase("object Target(dynamic x) => (object)x;")]
    [TestCase("object Target(dynamic x) { object value = x; return value; }")]
    public void DynamicParametersPreserveTheOriginalObjectReference(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var value = new object();

        Assert.That(subject.Invoke([value]), Is.SameAs(value));

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
    }

    [TestCase("object Target(ref dynamic x) => x;")]
    public void ByReferenceDynamicParametersRemainUnsupported(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("public sealed class Box { public int? Value { get; set; } = 64; public Box() { } }")]
    [TestCase("public sealed class Box { public int? Value = null; }")]
    [TestCase("public sealed class Box { public bool? Value { get; } = true; }")]
    public void NullableInitializersReplayTypedFieldWrites(string declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);

        using var subject = TypedProgramSubject.Create("bool Target() { var box=new Box(); return box.Value.HasValue; }", declaration);
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var writes = lowering.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrWriteInstruction>().Where(static write => write.Region == IrWriteRegion.Field).ToArray();
        Assert.That(writes, Is.Not.Empty);
        Assert.That(writes.All(static write => write.IsFieldStore), Is.True);

        var execution = subject.Execute(lowering, []);
        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), execution.Unsupported?.Detail);
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(execution.ReturnValue!.Boolean, Is.EqualTo(subject.Invoke([])));
    }

    [TestCase("public sealed class Box { public int? Value = 64; }", "return new Box().Value.Value;", 64)]
    [TestCase("public sealed class Box { public int? Value; }", "return new Box().Value.HasValue ? 1 : 0;", 0)]
    [TestCase(
        "public sealed class Box { public int? Value; }",
        "var box = new Box { Value = 3 }; var saved = box.Value; box.Value = 8; return saved.Value * 10 + box.Value.Value;",
        38
    )]
    [TestCase(
        "public sealed class Box { public int? Value { get; set; } }",
        "var box = new Box(); var alias = box; alias.Value = 8; var saved = box.Value.Value; alias.Value = null; " +
            "return box.Value.HasValue ? 0 : saved;",
        8
    )]
    [TestCase(
        "public readonly record struct Cell(int Number); public sealed class Box { public Cell? Value; }",
        "var box = new Box { Value = new Cell(5) }; return box.Value.Value.Number;",
        5
    )]
    public void NullableFieldReadsReplayTheStoredValue(string declaration, string body, int expected)
    {
        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", declaration);
        Assert.That(subject.Invoke([]), Is.EqualTo(expected));
        var lowered = subject.LowerSourceCalls();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var execution = subject.Execute(lowered, []);
        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), execution.Unsupported?.Detail);
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
    }

    [TestCase("public readonly record struct Box(int Value);", "return new Box().Value;", 0)]
    [TestCase("public readonly record struct Box(int Value);", "return new Box(7).Value;", 7)]
    [TestCase(
        "public readonly record struct Box(int Value); public sealed class Holder { public Box Item; public Holder(int n) { Item = new(n); } }",
        "var holder = new Holder(3); var before = holder.Item; holder.Item = new Box(4); return before.Value * 10 + holder.Item.Value;",
        34
    )]
    [TestCase(
        "public readonly record struct Box(int Left, int Right) { public Box(int n) : this(Right: n++, Left: n++) { } }",
        "var box = new Box(3); return box.Left * 10 + box.Right;",
        43
    )]
    [TestCase("public readonly record struct Box { public int Value { get; } public Box(int x) { Value=x; } }", "return new Box(6).Value;", 6)]
    [TestCase(
        "public readonly record struct Box { public int Value { get; } = 2; public Box(Box source) { Value = Value + source.Value; } }",
        "return new Box(default(Box)).Value;",
        2
    )]
    [TestCase("public record struct Box { public int Value; public Box(int x) { Value=x; } }", "var x=new Box(3); var y=x; y.Value++; return x.Value*10+y.Value;", 34)]
    [TestCase(
        "public readonly record struct Price(int Units, int Rate);",
        "var p = new Price(2, 3); var q = p with { Units = 4 }; return p.Units * 100 + q.Units * 10 + q.Rate;",
        243
    )]
    [TestCase(
        "public readonly record struct Price(int Units, int Rate);",
        "var p = new Price(2, 3); var q = (p with { Units = 4 }) with { Rate = p.Units }; return p.Rate * 100 + q.Units * 10 + q.Rate;",
        342
    )]
    [TestCase(
        "public readonly struct Price { public int Units { get; init; } public int Rate { get; init; } " +
            "public Price(int units, int rate) { Units = units; Rate = rate; } }",
        "var p = new Price(2, 3); var q = p with { Units = 4 }; return p.Units * 100 + q.Units * 10 + q.Rate;",
        243
    )]
    public void RecordStructConstructionPreservesFieldValuesAndCopySemantics(string declaration, string body, int expected)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", declaration);
        Assert.That(subject.Invoke([]), Is.EqualTo(expected));

        var lowered = subject.LowerSourceCalls();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);

        var execution = subject.Execute(lowered, []);
        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
    }

    [TestCase(
        "public sealed record Box(int Left, int Right) { public Box(int n) : this(Right: n++, Left: n++) { } }",
        "var box = new Box(3); return box.Left * 10 + box.Right;",
        43
    )]
    [TestCase(
        "public record Box(int Value = 3) { public Box(string label) : this() { Value = Value + label.Length; } }",
        "return new Box(\"Hi\").Value;",
        5
    )]
    [TestCase("public sealed record Box(int Value);", "return new Box(7).Value;", 7)]
    [TestCase(
        "public record Box(int Value) { public Box(int value, string message) : this(value) => Message = message; public string Message { get; } }",
        "var box = new Box(4, \"ok\"); return box.Value + box.Message.Length;",
        6
    )]
    [TestCase("public sealed class Box { public int Value=5; }", "var box=new Box(); return box.Value;", 5)]
    [TestCase("public sealed record Box { public int Value=5; }", "var box=new Box(); return box.Value;", 5)]
    [TestCase("public sealed record Box { public int Value=7; public Box() { } }", "var box=new Box(); return box.Value;", 7)]
    [TestCase(
        "public sealed record Box { public int Value { get; set; } = 2; public Box() : this(3) { Value *= 4; } private Box(int x) { Value += x; } }",
        "return new Box().Value;",
        20
    )]
    [TestCase(
        "public record Root { public int Value = 1; protected Root(int v) { Value += v; } } " +
        "public sealed record Box : Root { public Box() : base(5) { Value *= 2; } }",
        "return new Box().Value;",
        12
    )]
    [TestCase(
        "public sealed record Box { public int Value = 7; public Box(Box other) { Value += 1; } }",
        "return new Box((Box)null!).Value;",
        1
    )]
    [TestCase("public sealed class Box { public int Value=5; public Box() { Value+=2; } }", "var box=new Box(); return box.Value;", 7)]
    [TestCase(
        "public sealed class Box { public int Value=5; public Box() { Value+=2; } }",
        "var box=new Box { Value=9 }; return box.Value;",
        9
    )]
    [TestCase(
        "public sealed class Box { public int Value; public Box(int value) { Value=value; } }",
        "int n=3; var box=new Box(n++); return box.Value*10+n;",
        34
    )]
    [TestCase(
        "public sealed record Box { public int Value; public Box(int value) { Value=value; } }",
        "int n=3; var box=new Box(n++); return box.Value*10+n;",
        34
    )]
    [TestCase("public sealed class Box { public int Value; }", "var box=new Box(); return box.Value;", 0)]
    [TestCase("public sealed class Box { public System.Guid Key; public Box Next; }", "return new Box().Next == null ? 1 : 0;", 1)]
    [TestCase("public sealed record Box { public string Value { get; init; } }", "return new Box().Value == null ? 1 : 0;", 1)]
    [TestCase("public sealed class Box<T> { public Box<T> Next; }", "return new Box<int>().Next == null ? 1 : 0;", 1)]
    [TestCase("public sealed class Box { public int Value { get; set; } }", "var box=new Box { Value=7 }; return box.Value;", 7)]
    [TestCase(
        "public sealed class Box { public int Value=7; public event System.Action Changed; }",
        "var box=new Box(); return box.Value;",
        7
    )]
    [TestCase(
        "public sealed partial class Box { public int Value=7; } public sealed partial class Box { }",
        "var box=new Box(); return box.Value;",
        7
    )]
    [TestCase(
        "public sealed partial class Box { public int Value=7; } public sealed partial class Box { public int Other=8; }",
        "var box=new Box(); return box.Value+box.Other;",
        15
    )]
    [TestCase(
        "public sealed partial class Box { public int Value=Seed(); static int Seed()=>7; } " +
        "public sealed partial class Box { public int Other=8; public Box() : this(1) { } private Box(int n) { Other+=n; } }",
        "var box=new Box(); return box.Value+box.Other;",
        16
    )]
    [TestCase(
        "public class Root { public int Value = 6; public Root() { Value++; } } " +
        "public class Middle<T> : Root { public Middle() { } } public sealed class Box : Middle<string> { public Box() { } }",
        "var box=new Box(); return box.Value;",
        7
    )]
    [TestCase(
        "public class Root { public int Value; public Root(int n) { Value = n; } } " +
        "public class Middle<T> : Root { public Middle(int n) : base(n + 1) { } } public sealed class Box : Middle<string> { public Box() : base(6) { } }",
        "var box=new Box(); return box.Value;",
        7
    )]
    [TestCase(
        "public class Root { public int Value = 7; } public class Middle<T> : Root { } public sealed class Box : Middle<string> { }",
        "var box=new Box(); return box.Value;",
        7
    )]
    [TestCase(
        "public class Root { public int Value = 7; } public class Middle<T> : Root { public Middle() { } } public sealed class Box : Middle<string> { }",
        "var box=new Box(); return box.Value;",
        7
    )]
    [TestCase(
        "public class Root { public int Value = 7; } public sealed class Box<T> : Root { public Box() { } }",
        "var box=new Box<string>(); return box.Value;",
        7
    )]
    [TestCase("public sealed record Box { public int Value=7; public event System.Action Changed; public Box() { } }", "return new Box().Value;", 7)]
    [TestCase(
        "public sealed class Box { public int Value { get; } public Box(bool first) { Value = first ? 7 : 9; } }",
        "return new Box(true).Value;",
        7
    )]
    [TestCase(
        "public sealed class Box { public int Value { get; } public Box(bool first) { this.Value = first ? 7 : 9; } }",
        "return new Box(false).Value;",
        9
    )]
    public void ConstructionInitializersAndBodyPreserveCompiledFieldValues(string declaration, string body, int expected)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", declaration);

        Assert.That(subject.Invoke([]), Is.EqualTo(expected));

        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var execution = subject.Execute(lowering, []);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
        Assert.That(
            lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrAllocationInstruction>().Count(),
            Is.EqualTo(1)
        );
    }

    [TestCase(
        "public sealed record Box(int X) { public int Value = X + 1; public Box() : this(3) { } }",
        "return new Box().Value;",
        4
    )]
    [TestCase(
        "public sealed record Box(int Value) { public int Value => 8; public Box() : this(3) { } }",
        "return new Box().Value;",
        8
    )]
    [TestCase("public sealed class Box { public decimal? Value = 7m; }", "var box=new Box(); return box.Value.HasValue ? 7 : 0;", 7)]
    [TestCase("public sealed class Box<T> { public int Value=7; }", "var box=new Box<int>(); return box.Value;", 7)]
    [TestCase(
        "public sealed partial class Box { public int Value=Seed(); static int Seed()=>7; } " +
        "public sealed partial class Box { public int Other=Seed(); }",
        "var box=new Box(); return box.Value+box.Other;",
        14
    )]
    [TestCase(
        "public class Root { } public class Middle<T> : Root { public int Value = 7; public Middle() { } } public sealed class Box : Middle<string> { public Box() { } }",
        "var box=new Box(); return box.Value;",
        7
    )]
    public void UnmodeledConstructionInitializersCannotClaimExactLowering(string declaration, string body, int expected)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", declaration);

        Assert.That(subject.Invoke([]), Is.EqualTo(expected));

        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.False);
        Assert.That(lowering.Classification.IsExact, Is.False);
    }

    [TestCase(
        "public sealed class Box { public int Value=7; public event System.Action Changed = () => { }; }",
        "var box=new Box(); return box.Value;",
        7
    )]
    [TestCase("public sealed record Box { public int Value=7; public event System.Action Changed = () => { }; public Box() { } }", "return new Box().Value;", 7)]
    public void EventInitializersExpandAtTheConstructionSite(string declaration, string body, int expected)
    {
        ArgumentNullException.ThrowIfNull(declaration);
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", declaration);
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        // The interpreter cannot replay a delegate value, so an event must
        // behave exactly like the same initializer on a plain field.
        using var fields = TypedProgramSubject.Create(
            "int Target() { " + body + " }",
            declaration.Replace("event ", "", StringComparison.Ordinal)
        );
        var plain = fields.LowerSourceCalls();
        var execution = subject.Execute(lowering, []);

        Assert.That(subject.Invoke([]), Is.EqualTo(expected));
        Assert.That(plain.IsExact, Is.True);
        Assert.That(execution.Status, Is.EqualTo(fields.Execute(plain, []).Status));
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void ElidedConditionalSourceCallDoesNotEvaluateArguments(bool present, bool branching)
    {
        var argument = branching ? "x == 3 ? x++ : --x" : "x++";
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { Log("
                + argument
                + "); return x; } "
                + "[System.Diagnostics.Conditional(\"ABSENT\")] [System.Diagnostics.Conditional(\"PRESENT\")] static void Log(int value) { }",
            preprocessorSymbols: present ? ["PRESENT"] : []
        );
        var expected = present ? 4 : 3;

        Assert.That(subject.Invoke([3]), Is.EqualTo(expected));

        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var execution = subject.Execute(lowering, [3]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
    }

    [TestCase("int? Target(int? item) => Echo(item); static T Echo<T>(T value) => value;")]
    [TestCase("int? Target() => Empty<int?>(); static T Empty<T>() => default;")]
    [TestCase("int? Target() => Get<int?>(); static T Get<T>() => default!;")]
    [TestCase("int? Target(bool take, int? item) => Choose(take, item, null); static T Choose<T>(bool take, T a, T b) => take ? a : b;")]
    [TestCase("bool Target(int? item) => Missing(item); static bool Missing<T>(T value) => value is null;")]
    [TestCase("int[,] Target(int[,] pixels) => Echo(pixels); static T Echo<T>(T value) => value;")]
    [TestCase("int Target(int v) => Relay(v); static T Relay<T>(T x) { T Read(T y) => y; return Read(x); }")]
    [TestCase("int? Target(int? v) => Relay(v); static T Relay<T>(T x) { T Read(T y) => y; return Read(x); }")]
    [TestCase("int? Target(int? v) => Echo(v); static T? Echo<T>(T? value) where T : struct => value;")]
    [TestCase(
        "int? Target(int? v) => Relay(v); static T? Relay<T>(T? value) where T : struct => Echo(value); "
            + "static U? Echo<U>(U? value) where U : struct => value;"
    )]
    [TestCase("int Target((string, int) pair) => Read(pair); static int Read<T>((T, int) p) => p.Item2;")]
    public void ClosedTypeArgumentsDetermineTheSourceFrame(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
    }

    [Test]
    public void OpaqueGenericDefaultsRemainClosedInShadowLowering()
    {
        using var subject = TypedProgramSubject.Create("int Target<T>() { T ignored = default(T); return 7; }");
        var shadow = subject.LowerShadowSourceCalls();

        Assert.That(shadow.IsExact, Is.False);
        Assert.That(shadow.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedOperationKind));

        var body = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(body.IsExact, Is.True, body.Classification.Abstention.ToString());
        Assert.That(
            body.Program.Blocks.SelectMany(block => block.Instructions)
                .OfType<IrHavocInstruction>()
                .Any(havoc => havoc.Origin == IrHavocOrigin.Approximation),
            Is.True
        );
    }

    [TestCase("int Target(int x) { _ = Helper(x++); return x; } static int Helper(int value) => value + 1;", 3, 4)]
    [TestCase("int Target(int x) { try { _ = 10 / x; return 1; } catch (System.DivideByZeroException) { return 7; } }", 0, 7)]
    [TestCase("int Target(int x) { _ = (_ = x++); return x; }", 3, 4)]
    [TestCase("int Target(int x) { _ = new int[] { 1, 2 }; return x; }", 3, 3)]
    [TestCase("int Target(int x) { int _ = 0; _ = Helper(x++); return _ + x; } static int Helper(int value) => value;", 3, 7)]
    [TestCase(
        "int Target(int x) { try { _ = Helper(x++); return 0; } catch (System.DivideByZeroException) { return x; } } static int Helper(int value) => 10 / (value - 3);",
        3,
        4
    )]
    public void DiscardAssignmentsPreserveCompiledEvaluation(string members, int input, int expected)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.Invoke([input]), Is.EqualTo(expected));

        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var execution = subject.Execute(lowering, [input]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
        if (members.Contains("new int[]", StringComparison.Ordinal))
        {
            Assert.That(
                lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrAllocationInstruction>().Count(),
                Is.EqualTo(1)
            );
        }
    }

    [TestCase("int Target(int x) => Helper(x); static int Helper(int x) => x + 1;", 1)]
    [TestCase("int Target(int x) => Target(x);", 1)]
    [TestCase("int Target(int x) => Helper(x); static int Helper(int x) => Target(x);", 1)]
    [TestCase("int Target(int x) => Helper(Helper(x)); static int Helper(int x) => x + 1;", 2)]
    [TestCase("int Target(int x) { Helper(x); return x; } static void Helper(int x) {}", 1)]
    [TestCase("object Target(int x) => Helper(x); static object Helper(int x) => new object();", 1)]
    [TestCase("int Target(int x) => Helper(); static int Helper(int x = 7) => x;", 1)]
    [TestCase("int Target(int x) => Helper(1, 2); static int Helper(params int[] x) => x.Length;", 1)]
    [TestCase("int Target(int x) { try { return Helper(x); } finally { x++; } } static int Helper(int x) => x;", 1)]
    [TestCase(
        "int Target(int x) { try { return Helper(x); } catch (System.DivideByZeroException) { return 7; } } "
            + "static int Helper(int x) => 10 / x;",
        1
    )]
    public void ShadowSourceCallsRemainFiniteAndCannotClaimExecutableExactness(string members, int count)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerShadowSourceCalls();

        Assert.That(lowered.Classification.IsExact, Is.True);
        Assert.That(lowered.IsShadowCallSkeleton, Is.True);
        Assert.That(lowered.IsExact, Is.False);
        Assert.That(lowered.PreservedSourceCalls, Has.Count.EqualTo(count));
        Assert.That(lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>().Count(), Is.EqualTo(count));
        Assert.That(subject.Execute(lowered, [3]).Status, Is.EqualTo(IrProgramExecutionStatus.Unsupported));
    }

    [TestCase("int Target(int x) => System.Math.Abs(x);")]
    [TestCase("int Target(int x) => Helper(ref x); static int Helper(ref int x) => x;")]
    [TestCase("int Target(int x) => Helper(x); static T Helper<T>(T x) => x;")]
    [TestCase("int Target(int x) => Helper(); static int Helper(params int[] x) => x.Length;")]
    public void UnsupportedShadowSourceCallsRemainExplicitlyIncomplete(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerShadowSourceCalls();

        Assert.That(lowered.Classification.IsExact, Is.False);
        Assert.That(lowered.IsExact, Is.False);
        Assert.That(lowered.PreservedSourceCalls, Is.Empty);
    }

    [TestCase("Pack(first: x, second: x++)", 3, 3)]
    [TestCase("Pack(second: x++, first: x)", 4, 3)]
    public void ShadowSourceCallArgumentsCaptureReadsInSourceOrder(string invocation, int first, int second)
    {
        ArgumentNullException.ThrowIfNull(invocation);

        using var subject = TypedProgramSubject.Create(
            "int Target(int x) => " + invocation + "; static int Pack(int first, int second) => first * 10 + second;"
        );
        var lowered = subject.LowerShadowSourceCalls();
        var execution = subject.Execute(lowered, [3]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Unsupported));

        var call = lowered.PreservedSourceCalls.Keys.Single();
        var interpreter = new IrInterpreter(subject.Factory);

        Assert.That(
            interpreter.Evaluate(call.Arguments[0], execution.Values).Value!.IntegerNumericValue,
            Is.EqualTo(new System.Numerics.BigInteger(first))
        );
        Assert.That(
            interpreter.Evaluate(call.Arguments[1], execution.Values).Value!.IntegerNumericValue,
            Is.EqualTo(new System.Numerics.BigInteger(second))
        );
    }

    [Test]
    public void ShadowSourceCallArgumentFaultPreventsReachingTheCall()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) => Helper(10 / x); static int Helper(int x) => x;");
        var lowered = subject.LowerShadowSourceCalls();

        Assert.That(lowered.PreservedSourceCalls, Has.Count.EqualTo(1));

        var execution = subject.Execute(lowered, [0]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(execution.Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
    }

    [Test]
    public void ConstantCollectionArrayMatchesCompiledResult()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { int[] values = [1, -2]; return values[0] + values[1]; }");

        Assert.That(subject.Invoke([3]), Is.EqualTo(-1));

        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Execute(lowering, [3]).ReturnValue!.Integer, Is.EqualTo(-1));
    }

    [TestCase(
        "int Target(int x) { return Pack(second: x++, first: x++); } static int Pack(int first, int second) { return first * 10 + second; }",
        3,
        43
    )]
    [TestCase(
        "int Target(int x) { return Pack(first: x, second: x++); } static int Pack(int first, int second) { return first * 10 + second; }",
        3,
        33
    )]
    [TestCase(
        "int Target(int x) { return Pack(first: x, second: (x = 5)); } static int Pack(int first, int second) { return first * 10 + second; }",
        3,
        35
    )]
    [TestCase("int Target(int x) { return Multiply(x); } static int Multiply(int value, int factor = 2) { return value * factor; }", 3, 6)]
    [TestCase("int Target(int x) { return Count(1, 2); } static int Count(params int[] values) => values.Length;", 3, 2)]
    [TestCase("int Target(int x) { return First(1, 2); } static int First(params int[] values) => values[0];", 3, 1)]
    [TestCase("int Target(int x) { return Count(new int[0]); } static int Count(params int[] values) => values.Length;", 3, 0)]
    [TestCase(
        "int Target(int x) { try { return Count((int[])null); } catch (System.NullReferenceException) { return 7; } } static int Count(params int[] values) => values.Length;",
        3,
        7
    )]
    [TestCase(
        "int Target(int x) { return Pack(values: new int[] { 1, 2 }, first: x++); } static int Pack(int first, params int[] values) => first * 10 + values[0] + values[1];",
        3,
        33
    )]
    [TestCase("int Target(int x) { return Mutate(x) + x; } static int Mutate(int value) { value += 4; return value; }", 3, 10)]
    [TestCase(
        "int Target(int x) { return Inner(Outer(x)); } static int Outer(int value) { return value + 2; } static int Inner(int value) { return value * 3; }",
        3,
        15
    )]
    [TestCase(
        "int Target(int x) { try { return Divide(x); } catch (System.DivideByZeroException) { return 7; } finally { x++; } } static int Divide(int value) { try { return 10 / value; } finally { value = 99; } }",
        0,
        7
    )]
    [TestCase(
        "int Target(int x) { return Captured(x); } static int Captured(int value) { try { return value; } finally { value += 100; } }",
        3,
        3
    )]
    [TestCase(
        "int Target(int x) { try { Check(x); return x; } catch (System.NullReferenceException) { return 7; } } static void Check(int value) { if (value == 0) throw null!; value++; }",
        0,
        7
    )]
    [TestCase(
        "int Target(int x) { try { Check(x); return x; } catch (System.NullReferenceException) { return 7; } } static void Check(int value) { if (value == 0) throw null!; value++; }",
        1,
        1
    )]
    [TestCase(
        "int Target(int x) { for (int i = 0; i < 2; i++) x = Increment(x); return x; } static int Increment(int value) { return value + 1; }",
        3,
        5
    )]
    [TestCase(
        "int Target(int x) { try { return Outer(x); } catch (System.DivideByZeroException) when (++x > 0) { return x; } } static int Outer(int value) { return Inner(value); } static int Inner(int value) { return 10 / value; }",
        0,
        1
    )]
    [TestCase(
        "int Target(int x) { try { return Inner(x); } catch (System.DivideByZeroException) when (10 / x > 0) { return 7; } catch (System.DivideByZeroException) { return 8; } } static int Inner(int value) { return 10 / value; }",
        0,
        8
    )]
    [TestCase(
        "int Target(int x) { return Generic<System.Exception>(x, null); } static int Generic<T>(int value, T unused) => value + 1;",
        3,
        4
    )]
    [TestCase("int Target(int x) { return Generic<int>(x); } static int Generic<T>(int value) => value * 2;", 3, 6)]
    public void SourceCallsHaveIndependentCompiledResults(string members, int input, int expected)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.Invoke([input]), Is.EqualTo(expected));

        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var execution = subject.Execute(lowering, [input]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
    }

    [TestCase("return Count();", 0)]
    [TestCase("return Capture() == Capture() ? 1 : 0;", 1)]
    [TestCase("return Capture() == new int[0] ? 1 : 0;", 0)]
    public void EmptyParamsPreserveCompiledCacheIdentity(string body, int expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { "
                + body
                + " } static int Count(params int[] values) => values.Length; static int[] Capture(params int[] values) => values;"
        );

        Assert.That(subject.Invoke([3]), Is.EqualTo(expected));
        Assert.That(subject.LowerSourceCalls().IsExact, Is.False, "Empty params need an owned Array.Empty model.");

        var lowering = subject.LowerSourceCalls(arrayModels: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var execution = subject.Execute(lowering, [3]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ReturnValue!.Integer, Is.EqualTo(expected));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CrossFrameFilterSearchPrecedesFinallyUnwind(bool transitive)
    {
        var forwarding = transitive ? "static int Forward(int value) { return Callee(value); }" : "";
        var call = transitive ? "Forward(x)" : "Callee(x)";
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { try { return "
                + call
                + "; } catch (System.DivideByZeroException) when (++x > 0) { return 7; } catch (System.OverflowException) { return x; } } "
                + forwarding
                + " static int Callee(int value) { try { return 10 / value; } finally { value = checked((byte)(value + 256)); } }"
        );

        Assert.That(subject.Invoke([0]), Is.EqualTo(1));

        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True);

        var execution = subject.Execute(lowering, [0]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(1)));
    }

    [Test]
    public void AsyncVoidRootRemainsClosedInStandaloneLowering()
    {
        using var subject = TypedProgramSubject.Create("async void Target(int x) { throw null!; }");

        Assert.That(subject.Lower().IsExact, Is.False);
        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }

    [TestCase(
        "byte Target(byte x) { return Add(x); } static byte Add(byte value, byte step = 1) { return checked((byte)(value + step)); }",
        (byte)254,
        (byte)255
    )]
    [TestCase(
        "sbyte Target(sbyte x) { return Add(x); } static sbyte Add(sbyte value) { return checked((sbyte)(value + 1)); }",
        (sbyte)-128,
        (sbyte)-127
    )]
    [TestCase(
        "short Target(short x) { return Add(x); } static short Add(short value) { return checked((short)(value + 1)); }",
        (short)-32768,
        (short)-32767
    )]
    [TestCase(
        "ushort Target(ushort x) { return Add(x); } static ushort Add(ushort value) { return checked((ushort)(value + 1)); }",
        (ushort)65534,
        (ushort)65535
    )]
    [TestCase(
        "long Target(long x) { return Add(x); } static long Add(long value) { return unchecked(value + 1); }",
        long.MaxValue,
        long.MinValue
    )]
    [TestCase("uint Target(uint x) { return Add(x); } static uint Add(uint value) { return unchecked(value + 1); }", uint.MaxValue, 0U)]
    [TestCase(
        "ulong Target(ulong x) { return Add(x); } static ulong Add(ulong value, ulong step = 1) { return unchecked(value + step); }",
        ulong.MaxValue,
        0UL
    )]
    [TestCase("bool Target(bool x) { return Flip(x); } static bool Flip(bool value) { return !value; }", true, false)]
    [TestCase("int Target(int x) { return Generic<int>(x); } static T Generic<T>(T value) => value;", int.MinValue, int.MinValue)]
    [TestCase("bool Target(bool x) { return Reset<bool>(x); } static T Reset<T>(T value) => default(T);", true, false)]
    [TestCase("char Target(char x) { return Reset<char>(x); } static T Reset<T>(T value) => default(T);", char.MaxValue, char.MinValue)]
    [TestCase("sbyte Target(sbyte x) { return Reset<sbyte>(x); } static T Reset<T>(T value) => default(T);", sbyte.MinValue, (sbyte)0)]
    [TestCase("byte Target(byte x) { return Reset<byte>(x); } static T Reset<T>(T value) => default(T);", byte.MaxValue, (byte)0)]
    [TestCase("short Target(short x) { return Reset<short>(x); } static T Reset<T>(T value) => default(T);", short.MinValue, (short)0)]
    [TestCase("ushort Target(ushort x) { return Reset<ushort>(x); } static T Reset<T>(T value) => default(T);", ushort.MaxValue, (ushort)0)]
    [TestCase("int Target(int x) { return Reset<int>(x); } static T Reset<T>(T value) => default(T);", int.MinValue, 0)]
    [TestCase("uint Target(uint x) { return Reset<uint>(x); } static T Reset<T>(T value) => default(T);", uint.MaxValue, 0u)]
    [TestCase("long Target(long x) { return Reset<long>(x); } static T Reset<T>(T value) => default(T);", long.MinValue, 0L)]
    [TestCase("ulong Target(ulong x) { return Reset<ulong>(x); } static T Reset<T>(T value) => default(T);", ulong.MaxValue, 0UL)]
    [TestCase("bool Target(bool x) { return Reset<bool>(); } static T Reset<T>() => default(T);", true, false)]
    [TestCase("char Target(char x) { return Reset<char>(); } static T Reset<T>() => default(T);", char.MaxValue, char.MinValue)]
    [TestCase("sbyte Target(sbyte x) { return Reset<sbyte>(); } static T Reset<T>() => default(T);", sbyte.MinValue, (sbyte)0)]
    [TestCase("byte Target(byte x) { return Reset<byte>(); } static T Reset<T>() => default(T);", byte.MaxValue, (byte)0)]
    [TestCase("short Target(short x) { return Reset<short>(); } static T Reset<T>() => default(T);", short.MinValue, (short)0)]
    [TestCase("ushort Target(ushort x) { return Reset<ushort>(); } static T Reset<T>() => default(T);", ushort.MaxValue, (ushort)0)]
    [TestCase("int Target(int x) { return Reset<int>(); } static T Reset<T>() => default(T);", int.MinValue, 0)]
    [TestCase("uint Target(uint x) { return Reset<uint>(); } static T Reset<T>() => default(T);", uint.MaxValue, 0u)]
    [TestCase("long Target(long x) { return Reset<long>(); } static T Reset<T>() => default(T);", long.MinValue, 0L)]
    [TestCase("ulong Target(ulong x) { return Reset<ulong>(); } static T Reset<T>() => default(T);", ulong.MaxValue, 0UL)]
    [TestCase(
        "bool Target(int x) { return Outer<int>.Inner<bool>.Reset(); } static class Outer<T> { public static class Inner<U> { public static U Reset() => default(U); } }",
        17,
        false
    )]
    public void ScalarFramesPreserveWidthsAndDefaultConstants(string members, object input, object expected)
    {
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.Invoke([input]), Is.EqualTo(expected));

        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True);

        var execution = subject.Execute(lowering, [input]);
        var value = subject.Value(subject.Context.Result!.Value, expected);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(
            execution.ReturnValue!.Kind == IrValueKind.Boolean
                ? (object)execution.ReturnValue.Boolean
                : execution.ReturnValue.IntegerNumericValue,
            Is.EqualTo(value.Kind == IrValueKind.Boolean ? (object)value.Boolean : value.IntegerNumericValue)
        );
    }

    [Test]
    public void NestedEscapingThrowRetainsOriginalCalleeSiteThroughCallerFinally()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { try { return Outer(x); } finally { x++; } } "
                + "static int Outer(int value) { try { return Inner(value); } finally { value++; } } static int Inner(int value) { return 20 / value; }"
        );

        Assert.That(subject.Invoke([0]), Is.TypeOf<DivideByZeroException>());

        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True);

        var execution = subject.Execute(lowering, [0]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(execution.Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));

        var span = subject.Factory.GetOperationInfo(execution.Instruction!.Operation).SourceSpan!;

        Assert.That(subject.Source.Substring(span.Start, span.Length), Is.EqualTo("20 / value"));
        Assert.That(
            execution.GetCurrentValue(subject.Context.Parameters[0].Current)!.IntegerNumericValue,
            Is.EqualTo(new System.Numerics.BigInteger(1))
        );
    }

    [TestCase("int Target(int x) { return ByReference(ref x); } static int ByReference(ref int value) => value;", 5, 5)]
    [TestCase("int Target(int x) { Bump(ref x); Bump(ref x); return x; } static void Bump(ref int value) { value = value + 1; }", 5, 7)]
    [TestCase(
        "int Target(int x) { return Half(x, out var h) ? h : -1; } static bool Half(int x, out int h) { h = x / 2; return x % 2 == 0; }",
        8,
        4
    )]
    [TestCase(
        "int Target(int x) { return Half(x, out var h) ? h : -1; } static bool Half(int x, out int h) { h = x / 2; return x % 2 == 0; }",
        7,
        -1
    )]
    [TestCase(
        "int Target(int x) { var a = x; var b = 1; Swap(ref a, ref b); return a * 10 + b; } static void Swap(ref int a, ref int b) { var t = a; a = b; b = t; }",
        3,
        13
    )]
    [TestCase("int Target(int x) { var y = 1; Keep(ref y, y = x); return y; } static void Keep(ref int value, int unused) { }", 5, 5)]
    [TestCase(
        "int Target(int x) { var y = 1; Add(ref y, y = x); return y; } static void Add(ref int value, int other) { value = value + other; }",
        5,
        10
    )]
    [TestCase(
        "int Target(int x) { try { x = x * 2; } finally { x = x + 1; } Bump(ref x); return x; } static void Bump(ref int value) { value = value + 1; }",
        5,
        12
    )]
    [TestCase("int Target(int x) => Compare(ref x); static int Compare(ref int y) => y.CompareTo(y = 0);", 5, 0)]
    [TestCase("int Target(int x) => Compare(ref x); static int Compare(ref int y) => (y + 0).CompareTo(y = 0);", 5, 1)]
    [TestCase("int Target(int x) => Compare(ref x); static int Compare(ref int y) => y.CompareTo(y > 0 ? (y = 0) : (y = 1));", 5, 0)]
    [TestCase(
        "int Target(int x) { try { Bump(ref x); } catch (System.Exception) { } return x; } static void Bump(ref int value) { value = value + 1; }",
        5,
        6
    )]
    [TestCase(
        "int Target(int x) { try { Fail(out x); } catch { return x; } return 0; } static void Fail(out int n) { throw new System.Exception(); }",
        7,
        7
    )]
    [TestCase(
        "int Target(int x) { try { Fail(out x); } catch { return x; } return 0; } static void Fail(out int n) { n = 3; throw new System.Exception(); }",
        7,
        3
    )]
    [TestCase(
        "int Target(int x) { try { Fail(ref x); } catch (System.Exception) when (x == 1) { return x; } return 0; } "
            + "static void Fail(ref int n) { try { n = 1; throw new System.Exception(); } finally { n = 2; } }",
        7,
        2
    )]
    public void ReferenceArgumentsReplayLikeTheRuntime(string members, int input, int expected)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.Invoke([input]), Is.EqualTo(expected));

        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var replay = subject.Execute(lowered, [input]);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
    }

    [TestCase(
        "int Target(int x) { s_field = x; Bump(ref s_field); return s_field; } static int s_field; static void Bump(ref int value) { value = value + 1; }"
    )]
    [TestCase("int Target(int x) { Swap(ref x, ref x); return x; } static void Swap(ref int a, ref int b) { var t = a; a = b; b = t; }")]
    public void UnadmittedReferenceArgumentsClose(string members)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }

    [TestCase("H(ref n, out var v); return n + v;", 2)]
    [TestCase("H(ref n, out _); return n;", 1)]
    public void ARefusedBodyForgetsEveryWritableArgumentExceptDiscards(string body, int outputs)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target(int n) { " + body + " } static void H(ref int n, out int v) { n++; v = 2; var a = __makeref(n); }"
        );

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowering = LowerClaim(subject);

        Assert.That(lowering.IsExact, Is.True);

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();

        Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.EqualTo(1));
        Assert.That(
            instructions.OfType<IrWriteInstruction>().Count(static write => write.Region == IrWriteRegion.Local),
            Is.EqualTo(outputs)
        );
    }

    [TestCase("int Target(int x) { H(ref x, out x); return x; }")]
    [TestCase("int Target(int x) { H(ref x, out s_field); return x; } static int s_field;")]
    [TestCase("int Target(int x) { G(ref x, out x); return x; } static void G<T>(ref T a, out T b) { b = a; }")]
    [TestCase("int Target(int x) { G(out f); return x; } static int f; static void G<T>(out T n) { n = default; }")]
    public void UnknownReferenceCallsAcceptStaticAndRepeatedPlaces(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member + " static void H(ref int n, out int v) { n++; v = 2; var a = __makeref(n); }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("int Target(int x) { ref int y = ref x; H(ref y, out _); return x; }")]
    [TestCase(
        "int Target(int x) { G(ref x, default); return x; } static void G(ref int n, System.Span<int> s) { n++; var v = __makeref(n); }"
    )]
    [TestCase("int Target(System.Span<int> s) { G(ref s); return 1; } static void G(ref System.Span<int> s) { s = default; }")]
    public void UnknownReferenceCallsStillRequireIsolatedStorage(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member + " static void H(ref int n, out int v) { n++; v = 2; var a = __makeref(n); }"
        );

        Assert.That(LowerClaim(subject).IsExact, Is.False);
    }

    [TestCase("int Target(int n) { H(ref n); return n; } static void H<T>(ref T x) { x = default; var a = __makeref(x); }")]
    [TestCase("int Target() { H<int>(out var n); return n; } static void H<T>(out T x) { x = default; var a = __makeref(x); }")]
    [TestCase("int Target(int x) { return System.Threading.Interlocked.Increment(ref x); }")]
    [TestCase("int Target(int x) { System.Threading.Volatile.Write(ref x, 1); return x; }")]
    [TestCase("string Target(string s) { return System.Threading.Interlocked.Exchange(ref s, \"a\"); }")]
    public void OpaqueReferenceParametersAreAdmittedOnlyForAnUnknownCall(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static frame => frame.HasScalarSignature,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();

        Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.EqualTo(1));
        Assert.That(instructions.OfType<IrWriteInstruction>().Count(static write => write.Region == IrWriteRegion.Local), Is.EqualTo(1));
    }

    [TestCase("int Target(int x) { H(ref x); return x; } static void H(ref int n) { n++; }")]
    [TestCase("int Target(int x) { H(ref x); return x; } static void H<T>(ref T n) { n = default; }")]
    [TestCase("int Target() { H<int>(out var x); return x; } static void H<T>(out T n) { n = default; }")]
    [TestCase("int Target(System.Guid g) { H(ref g); return 1; } static void H(ref System.Guid x) { x = default; }")]
    public void APreciseWritebackWinsBeforeTheUnknownReferenceRetry(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True);
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
    }

    [Test]
    public void AnExpandedObjectArrayCanReachAnUnknownSourceCall()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { Log(x, x++); return x; } static void Log(params object[] values) { }"
        );

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();

        Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.EqualTo(1));
        Assert.That(instructions.OfType<IrAllocationInstruction>().Any(static item => item.Length != null), Is.True);
    }

    [Test]
    public void AConstructedResultAndAnExpandedArrayCanBothRequireOpaqueCalls()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { var a = Empty<int>(); Log(x, x++); return a.Length; } "
                + "static T[] Empty<T>() => System.Array.Empty<T>(); static void Log(params object[] values) { }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();

        Assert.That(calls, Has.Length.EqualTo(2));
        Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
    }

    [TestCase("int Target(int x) { H(ref x, x); return x; } static void H(ref int x, params object[] xs) { x++; }")]
    [TestCase("int Target(int x) { H(x); return x; void H(params object[] xs) { x++; } }")]
    [TestCase("int Target(int x) { H(__refvalue(__makeref(x), int)); return x; } static void H(params object[] xs) { }")]
    public void TheParamsRetryRequiresAnImplicitArrayAndIsolatedArguments(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);

        Assert.That(LowerClaim(subject).IsExact, Is.False);
    }

    [Test]
    public void AnAwaitedParamsCallRetainsTheCallAndTheAwait()
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task Target(int x) { await H(x); } "
                + "static async System.Threading.Tasks.Task H(params object[] xs) { await System.Threading.Tasks.Task.Yield(); }",
            admitsAsync: true
        );
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsAsync = true,
            AdmitsUnknownInitializerCalls = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var calls = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name))
            .ToArray();
        var helper = subject.Compilation.GetTypeByMetadataName("Subject")!.GetMembers("H").Single();

        Assert.That(calls, Has.Exactly(1).EqualTo("opaque-call:" + CompilerIdentityBridge.CreateSymbolDisplay(helper)));
        Assert.That(calls, Has.Exactly(1).EqualTo("opaque-call:await"));
    }

    [TestCase("var p = (x, x++); return p.Item1;", true)]
    [TestCase("var p = (A: x, B: (x, x++)); return p.A;", true)]
    [TestCase("var p = (x, __refvalue(__makeref(x), int)); return x;", false)]
    [TestCase("var p = (1, 2, 3, 4, 5, 6, 7, x); return x;", true)]
    [TestCase("var p = (x, x); p.Item1 = 7; return x;", true)]
    [TestCase("(x, _) = (1, 2); return x;", true)]
    public void TupleLiteralsRequireSupportedElementsAndValueUses(string body, bool exact)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " }");

        Assert.That(LowerClaim(subject).IsExact, Is.EqualTo(exact));
    }

    [Test]
    public void ASourceDefinedTupleConstructorCannotBeIgnored()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { var p = (x, 1); return x; }",
            "namespace System { public struct ValueTuple<T, U> { public T Item1; public U Item2; "
                + "public ValueTuple(T a, U b) { throw new Exception(); } } }"
        );

        Assert.That(LowerClaim(subject).IsExact, Is.False);
    }

    [TestCase(
        "bool Target(Quote first, Quote other) => first.Equals(other);",
        "public sealed record Quote(int Amount);", "Equals", 0
    )]
    [TestCase(
        "int Target(Pair pair) { pair.Deconstruct(out var x, out var y); return x + y; }",
        "public readonly record struct Pair(int X, int Y);", "Deconstruct", 2
    )]
    public void SynthesizedRecordMembersKeepOpaqueEffectsAndOutputs(string member, string declaration, string name, int outputs)
    {
        using var subject = TypedProgramSubject.Create(member, declaration);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name), Does.Contain(name));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrWriteInstruction>().Count(static write => write.Region == IrWriteRegion.Local), Is.EqualTo(outputs));
    }

    [Test]
    public void DeclaredRecordEqualityRetainsItsStaticWrite()
    {
        using var subject = TypedProgramSubject.Create(
            "bool Target(Quote first, Quote other) => first.Equals(other);",
            """
            public readonly record struct Quote(int Amount)
            {
                public static int Calls;
                public bool Equals(Quote other) { Calls++; return Amount == other.Amount; }
            }
            """
        );
        var lowered = LowerClaim(subject);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrWriteInstruction>().Any(static write => write.Region == IrWriteRegion.Static), Is.True);
    }

    [Test]
    public void RecordCloneRetainsEffectsOfItsCopyConstructor()
    {
        using var subject = TypedProgramSubject.Create(
            "Quote Target(Quote quote) => quote with { Amount = 4 };",
            """
            public sealed record Quote(int Amount)
            {
                public static int Copies;
                private Quote(Quote previous) { Copies++; Amount = previous.Amount; }
            }
            """
        );
        var lowered = LowerClaim(subject);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("readonly record struct Pair(System.Type First, System.Type Second);")]
    [TestCase("record struct Pair(int Value);")]
    [TestCase("record struct Pair { public int Value; }")]
    public void SynthesizedRecordStructEqualityRetainsUnknownEffects(string declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);

        using var subject = TypedProgramSubject.Create("bool Target(Pair a, Pair b) => a.Equals(b);", "public " + declaration);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [Test]
    public async Task RecordStructInstanceCanCompareNestedRecordFields()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public readonly record struct Pair(System.Type First, System.Type Second); "
                + "public readonly record struct B(Pair Left, Pair Right) { "
                + "public bool Run(B other) => Left.Equals(other.Left) && Right.Equals(other.Right); }"
        );

        var lowered = await LowerMemberAsync(subject, admission: static _ => true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Has.Length.EqualTo(2));
        Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
    }

    [TestCase("System.Buffers.ReadOnlySequence<byte>", "Write")]
    [TestCase("System.Buffers.ReadOnlySequence<byte>", "this.Write")]
    [TestCase("System.ReadOnlyMemory<byte>[]", "Write")]
    public async Task MutableStructCanWriteEachMemorySegment(string type, string method)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(method);

        var invocation = method + "(segment.Span)";
        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Auto)] "
                + "public struct B { public object First, Last, Head; public int Length, Position; "
                + "public void Run(" + type + " input) { foreach (var segment in input) " + invocation + "; } "
                + "private void Write(System.ReadOnlySpan<byte> bytes) { Position += bytes.Length; } }"
        );

        var lowered = await LowerMemberAsync(subject, admission: static _ => true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        var projection = calls.Single(call => subject.Factory.GetOperationInfo(call.Operation).SourceSpan?.Start
            == subject.Source.IndexOf("segment.Span", StringComparison.Ordinal));
        var write = calls.Single(call => subject.Factory.GetOperationInfo(call.Operation).SourceSpan?.Start
            == subject.Source.IndexOf(invocation, StringComparison.Ordinal));
        Assert.That(projection.Id.Value, Is.LessThan(write.Id.Value));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, write.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("System.Buffers.ReadOnlySequence<byte>", "var copy = segment; Write(copy.Span);", "")]
    [TestCase("Segment[]", "Write(segment.Span);",
        "public readonly struct Segment { public readonly System.DateTime Stamp; public System.ReadOnlySpan<byte> Span => default; }")]
    public async Task MemorySegmentCallsRejectCopiesAndUserDefinedSpanGetters(string type, string body, string extra)
    {
        ArgumentNullException.ThrowIfNull(type);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(extra);

        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public struct B { public object Head; public int Position; "
                + "public void Run(" + type + " input) { foreach (var segment in input) { " + body + " } } "
                + "private void Write(System.ReadOnlySpan<byte> bytes) { Position += bytes.Length; } }" + extra
        );

        var lowered = await LowerMemberAsync(subject, admission: static _ => true);

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public void UserDefinedRecordStructEqualityStillUsesItsSourceBody()
    {
        using var subject = TypedProgramSubject.Create(
            "bool Target(Pair a, Pair b) => a.Equals(b);",
            "public readonly record struct Pair(int Value) { public bool Equals(Pair other) => Value == other.Value; }"
        );

        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
    }

    [Test]
    public void SynthesizedRecordStructEqualityRequiresSafeTypeInitialization()
    {
        using var subject = TypedProgramSubject.Create(
            "bool Target(Pair a, Pair b) => a.Equals(b);",
            "public readonly record struct Pair(int Value) { static Pair() { System.Console.WriteLine(); } }"
        );

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("s.Read(1)")]
    [TestCase("s.Computed")]
    [TestCase("s[1]")]
    public void AReadonlyMemberOfAnUnmodeledStructUsesAnUnknownCall(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        using var subject = TypedProgramSubject.Create(
            "int Target(S<int> s) => " + expression + ";",
            "public struct S<T> { public readonly int Read(int x) => x; public readonly int Computed => 1; public readonly int this[int i] => i; }"
        );

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(
            lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Count(),
            Is.EqualTo(1)
        );
    }

    private const string WriterMemberTypes =
        "public ref struct Writer<T> where T : System.Buffers.IBufferWriter<byte> { public T Output; "
        + "public System.Span<byte> Current; public Session Session { get; } "
        + "public void WriteFieldHeader(uint id, System.Type declared, System.Type actual, int wireType) { } "
        + "public void WriteVarUInt32(uint id) { } } "
        + "public sealed class Session { public Collection ReferencedObjects { get; } = new(); } "
        + "public sealed class Collection { "
        + "public bool GetOrAddReference(object value, out uint reference) { reference = 1; return value != null; } }";

    [TestCase("value?.GetType()")]
    [TestCase("value == null ? null : expectedType")]
    public void CapturedRefStructReceiverWritesBackToTheOriginalParameter(string argument)
    {
        ArgumentNullException.ThrowIfNull(argument);

        var header = "writer.WriteFieldHeader(fieldId, expectedType, " + argument + ", 1)";
        using var subject = TypedProgramSubject.Create(
            "bool Target<T>(ref Writer<T> writer, object value, uint fieldId, System.Type expectedType) "
                + "where T : System.Buffers.IBufferWriter<byte> { "
                + "if (!writer.Session.ReferencedObjects.GetOrAddReference(value, out var reference)) return false; "
                + header + "; writer.WriteVarUInt32(reference); return true; }",
            WriterMemberTypes,
            admitsUnknownCalls: true
        );
        subject.Context.AdmitsReferenceParameters = true;

        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var start = subject.Source.IndexOf(header, StringComparison.Ordinal);
        var call = instructions.OfType<IrCallInstruction>()
            .Single(item => subject.Factory.GetOperationInfo(item.Operation).SourceSpan?.Start == start);
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        var writer = subject.Context.Parameters[0].Current;
        var writes = instructions.OfType<IrAssignInstruction>()
            .Where(item => item.Target == writer && subject.Factory.GetOperationInfo(item.Operation).SourceSpan?.Start == start)
            .ToArray();
        Assert.That(writes.Any(item => item.Id.Value > call.Id.Value), Is.True);
    }

    [TestCase("scoped ref Writer<T> writer", "writer")]
    [TestCase("ref Writer<T> writer, ref Writer<T> other", "(flag ? ref writer : ref other)")]
    public void CapturedRefStructCallsRequireOneUnscopedReceiver(string parameters, string receiver)
    {
        ArgumentNullException.ThrowIfNull(parameters);
        ArgumentNullException.ThrowIfNull(receiver);

        using var subject = TypedProgramSubject.Create(
            "void Target<T>(" + parameters + ", bool flag, System.Type type) where T : System.Buffers.IBufferWriter<byte> { "
                + receiver + ".WriteFieldHeader(0, type, flag ? type : null, 1); }",
            WriterMemberTypes,
            languageVersion: LanguageVersion.CSharp13
        );

        Assert.That(LowerClaim(subject).IsExact, Is.False);
    }

    private const string CursorSource =
        "public ref struct Cursor { int value; public Cursor(int n) => value = n; "
        + "public void Advance() => value++; public readonly int Read() => value; public bool MoveNext() => value-- > 0; }";

    private const string DisposableCursor =
        "public ref struct Cursor { readonly System.ReadOnlySpan<int> items; int index; "
        + "public Cursor(int[] values) { items = values; index = 0; } "
        + "public bool MoveNext() { if (index + 1 >= items.Length) return false; index++; return true; } "
        + "public readonly int Current => items.Length == 0 ? 0 : items[index]; public void Dispose() => index = 0; }";

    [TestCase("int Target(int[] values) { var cursor = new Cursor(values); if (!cursor.MoveNext()) return 0; return cursor.Current; }", false)]
    [TestCase(
        "int Target(int[] values) { try { using var cursor = new Cursor(values); if (!cursor.MoveNext()) return 0; return cursor.Current; } catch { return -1; } }",
        true
    )]
    public void ConstructedCursorCallsPreserveReceiverAndDisposal(string member, bool disposed)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, DisposableCursor);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>().ToArray();
        var names = calls.Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)).ToArray();
        Assert.That(names.Any(static name => name.Contains("MoveNext", StringComparison.Ordinal)), Is.True);
        Assert.That(names.Any(static name => name.Contains("Current", StringComparison.Ordinal)), Is.True);
        Assert.That(names.Any(static name => name.Contains("Dispose", StringComparison.Ordinal)), Is.EqualTo(disposed));
        Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);

        var writes = instructions.OfType<IrAssignInstruction>()
            .Where(assign => subject.Factory.GetString(subject.Factory.GetVariableInfo(assign.Target).Name) == "cursor")
            .Select(assign => subject.Factory.GetOperationInfo(assign.Operation).SourceSpan?.Start)
            .ToArray();
        Assert.That(writes.Contains(subject.Source.IndexOf("cursor.MoveNext()", StringComparison.Ordinal)), Is.EqualTo(!disposed));
        Assert.That(writes, Does.Not.Contain(subject.Source.IndexOf("cursor.Current", StringComparison.Ordinal)));
    }

    [TestCase("int Target(int n) { var s = new Cursor(n); return s.Read(); }",
        "public readonly ref struct Cursor { readonly int value; public Cursor(int n) => value = n; public int Read() => value; }")]
    [TestCase("int Target(int n) { Cursor s = new(n); while (s.MoveNext()) n++; return n; }", CursorSource)]
    [TestCase(
        "bool Target(System.ReadOnlyMemory<char> data) { var s = new Cursor(data); return s.MoveNext(); }",
        "public ref struct Cursor { System.ReadOnlyMemory<char> data; "
            + "public Cursor(System.ReadOnlyMemory<char> input) => data = input; public bool MoveNext() => !data.IsEmpty; }"
    )]
    [TestCase(
        "string Target(char ch) { var s = new Builder(16); s.Append(ch); return s.ToString(); }",
        "public ref struct Builder { System.Span<char> data; public Builder(int n) => data = new char[n]; "
            + "public void Append(char ch) => data[0] = ch; public override string ToString() => data.ToString(); }"
    )]
    public void CallsOnConstructedRefStructLocalsRetainEffects(string member, string type)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(type);

        using var subject = TypedProgramSubject.Create(member, type);
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowered = LowerClaim(subject);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Has.Length.GreaterThanOrEqualTo(2));
        Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
    }

    [TestCase("int Target(int n) { var s = new Cursor(n); s.Advance(); return s.Read(); }")]
    [TestCase("int Target(int n) { var s = new Cursor(n); try { s.Advance(); } catch { } return s.Read(); }")]
    public void ConstructedRefStructCallsInvalidateOnlyTheMutableReceiver(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, CursorSource);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var receiverWrites = instructions.OfType<IrAssignInstruction>()
            .Where(assign => subject.Factory.GetString(subject.Factory.GetVariableInfo(assign.Target).Name) == "s")
            .Select(assign => subject.Factory.GetOperationInfo(assign.Operation).SourceSpan?.Start)
            .ToArray();
        Assert.That(receiverWrites, Has.Exactly(1).EqualTo(subject.Source.IndexOf("s.Advance()", StringComparison.Ordinal)));
        Assert.That(receiverWrites, Does.Not.Contain(subject.Source.IndexOf("s.Read()", StringComparison.Ordinal)));
    }

    [TestCase("int Target(int n) { scoped Cursor s = new(n); return s.Read(); }", CursorSource)]
    [TestCase("int Target(int n) { var s = new Cursor(n); ref Cursor alias = ref s; return alias.Read(); }", CursorSource)]
    [TestCase("int Target(int[] values) { var s = new Cursor(values); ref Cursor alias = ref s; alias.MoveNext(); return s.Current; }", DisposableCursor)]
    [TestCase(
        "int Target(int n) { var s = new Cursor(n); return s.Read(ref n); }",
        "public ref struct Cursor { public Cursor(int n) { } public int Read(ref int n) => ++n; }"
    )]
    [TestCase(
        "int Target(int n) { var s = new Cursor(n); return s.GetSpan().Length; }",
        "public ref struct Cursor { public Cursor(int n) { } public System.Span<int> GetSpan() => default; }"
    )]
    [TestCase(
        "int Target(int n) { var s = new Cursor(ref n); return s.Read(); }",
        "public ref struct Cursor { ref int value; public Cursor(ref int n) => value = ref n; public int Read() => value; }"
    )]
    [TestCase(
        "int Target(int n, Cursor other) { var s = new Cursor(n); s = other; return s.Read(); }",
        "public ref struct Cursor { System.Span<int> data; public Cursor(int n) => data = new int[n]; public int Read() => data[0]; }"
    )]
    [TestCase(
        "int Target(int n) { var s = new Cursor(n); return s.Read(); }",
        "public ref struct Cursor { ref int value; public Cursor(int n) { } public int Read() => value; }"
    )]
    public void ConstructedRefStructCallsRequireUnaliasedLocalStorage(string member, string type)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(type);

        using var subject = TypedProgramSubject.Create(member, type, languageVersion: LanguageVersion.CSharp13);

        Assert.That(LowerClaim(subject).IsExact, Is.False);
    }

    [TestCase("int Target(S<int> s) => s.Change();", "public struct S<T> { public int Change() { this = default; return 1; } }")]
    [TestCase("int Target(S s) => s.Read();", "public readonly ref struct S { public int Read() => 1; }")]
    [TestCase("int Target(ref S s) => s.Write();", "public ref struct S { public int Write() => 1; }")]
    [TestCase("int Target(S<int> s, int x) => s.Read(ref x);", "public readonly struct S<T> { public int Read(ref int x) => ++x; }")]
    [TestCase(
        "int Target(S<int> s, int x, int y) { s.Write(ref x, in y); return x; }",
        "public struct S<T> { public void Write(ref int x, in int y) { x = y; } }"
    )]
    [TestCase(
        "int Target(S<int> s) { try { return s.Change(); } catch { return 0; } }",
        "public struct S<T> { public int Change() { this = default; return 1; } }"
    )]
    [TestCase(
        "int Target(S<int> s) { var v = s.GetRef(); return v; }",
        "public struct S<T> { public int[] Arr; public ref int GetRef() => ref Arr[0]; }"
    )]
    [TestCase(
        "System.Span<byte> Target(ref S s) => s.GetSpan(1);",
        "public ref struct S { public System.Span<byte> GetSpan(int n) => default; }"
    )]
    [TestCase(
        "System.Span<byte> Target(S<int> s) => s.GetSpan(1);",
        "public struct S<T> { public System.Span<byte> GetSpan(int n) => default; }"
    )]
    public void UnmodeledAndCallerLifetimeStructCallsUseUnknownCalls(string member, string type)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(type);

        using var subject = TypedProgramSubject.Create(member, type);
        subject.Context.AdmitsReferenceParameters = true;

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(
            lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Count(),
            Is.EqualTo(1)
        );
    }

    [Test]
    public async Task RefStructRootThisAndFieldChainCallsUseUnknownCalls()
    {
        var source =
            "public ref struct Inner { public System.Span<byte> GetSpan(int n) => default; public void Advance(int n) { } } "
            + "public ref struct Outer { private Inner inner; public void Write(int n) { var s = this.inner.GetSpan(n); this.inner.Advance(n); this.Flush(); } "
            + "private void Flush() { } }";
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "refstruct.cs");
        var compilation = CSharpCompilation.Create(
            "RefStructRoot",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static m => m.Identifier.ValueText == "Write");
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(syntax)!)
        {
            AdmitsReferenceParameters = true,
            AdmitsUnknownInitializerCalls = true,
        };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(syntax, model)!,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(
            lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Count(),
            Is.EqualTo(3)
        );
    }

    [TestCase("int Target(scoped S s) => s.Read();", "public readonly ref struct S { public int Read() => 1; }")]
    [TestCase("int Target() { S s = default; return s.Read(); }", "public readonly ref struct S { public int Read() => 1; }")]
    [TestCase("int Target() { S s = default; return s.Value; }", "public ref struct S { public int N; public int Value => ++N; }")]
    [TestCase("int Target() { S s = default; return s.Value; }", "public readonly ref struct S { public readonly ref int N; public int Value => ++N; }")]
    [TestCase("int Target() { S s = default; return s.Value; }", "public readonly ref struct S { public readonly System.Span<int> Data; public int Value => Data[0]; }")]
    [TestCase("int Target() { S s = default; return s.Values.Length; }", "public readonly ref struct S { public System.Span<int> Values => default; }")]
    [TestCase("int Target() { S s = default; return s.Value; }", "public readonly ref struct S { static int counter; public ref readonly int Value => ref counter; }")]
    [TestCase(
        "int Target(ref int x) { S s = default; return Helper(s, ref x); } static int Helper(S s, ref int x) => s.Read();",
        "public readonly ref struct S { public int Read() => 1; }"
    )]
    [TestCase(
        "int Target(S s) { var span = s.GetSpan(1); return span.Length; }",
        "public ref struct S { [System.Diagnostics.CodeAnalysis.UnscopedRef] public System.Span<byte> GetSpan(int n) => default; }"
    )]
    [TestCase(
        "int Target(ref S s, ref int x) { var span = s.GetSpan(ref x); return span.Length; }",
        "public ref struct S { public System.Span<byte> GetSpan(ref int x) => default; }"
    )]
    [TestCase(
        "int Target(S<int> s) { var span = s.GetSpan(); return span.Length; }",
        "public struct S<T> { [System.Diagnostics.CodeAnalysis.UnscopedRef] public System.Span<byte> GetSpan() => default; }"
    )]
    [TestCase(
        "int Target(int[] a, S<int> s) { int n = a[0]; return n + s.Read(); }",
        "public readonly struct S<T> { static int n = System.Environment.TickCount; public int Read() => n; }"
    )]
    [TestCase("int Target(int n) => new S(n).Read(ref n);", "public ref struct S(int n) { public int Read(ref int value) => value; }")]
    [TestCase("int Target(int n) => new S(ref n).Read();", "public ref struct S { public S(ref int n) { } public int Read() => 0; }")]
    [TestCase("System.Span<int> Target(int n) => new S(n).Read();", "public ref struct S(int n) { public System.Span<int> Read() => default; }")]
    [TestCase("int Target(int n) => new S(n) { Value = 1 }.Read();", "public ref struct S(int n) { public int Value; public int Read() => Value; }")]
    public void OmittedStructReceiversStillRequireSafeCalls(string member, string type)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(type);

        using var subject = TypedProgramSubject.Create(member, type, languageVersion: LanguageVersion.CSharp13);
        subject.Context.AdmitsReferenceParameters = true;

        Assert.That(LowerClaim(subject).IsExact, Is.False);
    }

    [TestCase("public ref struct Plan(object configuration, object owner)", "static readonly object Info = System.Console.Out;")]
    [TestCase("public ref struct Plan(object configuration, object owner)", "static Plan() { System.Console.WriteLine(); }")]
    [TestCase("public ref struct Plan(object configuration, object owner)", "")]
    [TestCase("public struct Plan(object configuration, object owner)", "static readonly object Info = System.Console.Out;")]
    public void ATemporaryStructReceiverPreservesConstructorAndMemberEffects(string declaration, string initializer)
    {
        using var subject = TypedProgramSubject.Create(
            "object Target(bool skip, object config, object owner) => skip ? null : new Plan(config, owner).Build();",
            declaration + " { " + initializer + " readonly object _owner = owner; public object Build() => _owner; }"
        );
        var lowered = LowerClaim(subject);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Has.Length.EqualTo(2));
        Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
    }

    [TestCase("static readonly object Info = System.Console.Out;", "public object Build() => _owner;")]
    [TestCase("static readonly object Info = System.Console.Out;", "public object Build() => Info;")]
    [TestCase("static Plan() { System.Console.WriteLine(); }", "public object Build() => _owner;")]
    [TestCase("", "public object Build() => _owner;")]
    public void AStructBuilderCanFollowAnObservedGuard(string initializer, string member)
    {
        using var subject = TypedProgramSubject.Create(
            "object Target(Owner owner, object config) => owner.Types.ContainsGenericParameters ? null : new Plan(config, owner).Build();",
            "public sealed class Owner { public Pair Types; } "
                + "public readonly record struct Pair(System.Type First, System.Type Second) "
                + "{ public bool ContainsGenericParameters => First.ContainsGenericParameters || Second.ContainsGenericParameters; } "
                + "public ref struct Plan(object configuration, Owner owner) { " + initializer + " readonly object _owner = owner; " + member + " }"
        );
        var lowered = LowerClaim(subject);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.EqualTo(initializer.Length == 0));
        var implicitInitializer = initializer.StartsWith("static readonly", StringComparison.Ordinal);
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.EqualTo(implicitInitializer));
        if (implicitInitializer)
        {
            var program = lowered.Program;
            var choice = (IrBranchInstruction)program.GetBlock(program.Entry).Terminator;
            var eager = program.GetBlock(choice.WhenTrue).Instructions.OfType<IrCallInstruction>().Single();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, eager.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(program.GetBlock(choice.WhenFalse).Instructions.OfType<IrCallInstruction>(), Is.Empty);
        }
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);
    }

    private const string CounterTypes =
        "public struct Counter { public int Count; public void Bump() { Count++; } "
        + "public void Reset() { this = default; } public readonly int Peek() => Count; "
        + "public int Prop { get { this = default; return Count; } } "
        + "public readonly int ReadOnlyProp => Count + 1; } "
        + "public struct Pair { public Counter Left; } public sealed class Holder { public Counter Field; }";

    [TestCase("int Target(in Counter c) => c.Peek();", typeof(IrConditionalTerm))]
    [TestCase("int Target(in Counter c) => c.ReadOnlyProp;", typeof(IrBinaryTerm))]
    public void ReadOnlyMembersOnBorrowedReceiversUseTheSourceValue(string member, Type expected)
    {
        using var subject = TypedProgramSubject.Create(member, CounterTypes);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrAssignInstruction>().Select(static assign => assign.Value), Has.Some.InstanceOf(expected));
    }

    [TestCase("int Target() { var c = new Counter(); c.Reset(); return c.Count; }")]
    [TestCase("int Target() { var c = new Counter(); try { c.Bump(); } catch { } return c.Count; }")]
    [TestCase("int Target() { var p = new Pair(); p.Left.Bump(); return p.Left.Count; }")]
    [TestCase("int Target(Holder h) { h.Field.Bump(); return h.Field.Count; }")]
    [TestCase("int Target(Counter[] a) { a[0].Bump(); return a[0].Count; }")]
    [TestCase("int Target(ref Counter c) { c.Bump(); return c.Count; }")]
    [TestCase("int Target(ref Counter c) => c.Prop;")]
    [TestCase("int Target() { new Counter().Reset(); return 0; }")]
    public void ModeledStructOpaqueFallbackLowersWithReceiverInvalidation(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, CounterTypes);
        subject.Context.AdmitsReferenceParameters = true;
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Not.Empty);
    }

    [TestCase("S<int> s", "public struct S<T> { public string Name { get => field ??= \"n/a\"; set; } }", true)]
    [TestCase("ref S<int> s", "public struct S<T> { public string Name { get => field ??= \"n/a\"; set; } }", true)]
    [TestCase("in S<int> s", "public struct S<T> { public string Name { get => field ??= \"n/a\"; set; } }", false)]
    [TestCase("S s", "public readonly struct S { public readonly System.TimeSpan Stamp; public string Name { get => field.Trim(); init; } }", false)]
    public void ComputingFieldGettersOnUnmodeledStructsPreserveReceiverEffects(string parameter, string type, bool writesReceiver)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(type);

        using var subject = TypedProgramSubject.Create(
            "string Target(" + parameter + ") => s.Name;",
            type,
            languageVersion: LanguageVersion.Preview,
            admitsUnknownCalls: true
        );
        subject.Context.AdmitsReferenceParameters = true;
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        var writes = instructions.OfType<IrWriteInstruction>().Select(static write => write.Region).ToArray();
        Assert.That(writes.Contains(IrWriteRegion.Local), Is.EqualTo(writesReceiver));
        Assert.That(writes.Contains(IrWriteRegion.Parameter), Is.EqualTo(subject.Context.Parameters.Single().Parameter.RefKind == RefKind.Ref));
    }

    [TestCase("int Target() { S s = default; return s.Value; }", "public readonly ref struct S { public int Value => 1; }")]
    [TestCase("int Target() { S s = default; return s.Value; }", "public readonly ref struct S { public int N { get; } public int Value => N; }")]
    [TestCase("int Target() { S s = default; return s.IsEmpty ? 0 : 1; }", "public readonly ref struct S { public readonly int N; public bool IsEmpty => N == 0; }")]
    [TestCase("int Target(scoped S s) => s.Value;", "public readonly ref struct S { public int N { get; } public int Value => N + 1; }")]
    [TestCase("int Target() => default(S).Value;", "public readonly ref struct S { public int Value => 1; }")]
    [TestCase("int Target() => new S().Value;", "public readonly ref struct S { public int Value => 1; }")]
    [TestCase("int Target() { S s = default; return s.Count; }", "public readonly ref struct S { readonly string text; public int Count => text.Length; }")]
    [TestCase("string Target(scoped S s) => s.Text;", "public readonly ref struct S { readonly string text; public string Text => text.Trim(); }")]
    [TestCase("int Target() { S s = default; return s.Count; }", "public readonly ref struct S { readonly int[] data; public int Count => data.Length; }")]
    [TestCase("int Target(S<int> s) => s.Computed;", "public struct S<T> { public int Computed => 1; }")]
    [TestCase("double Target(Rect r) => r.Area;", "public struct Rect { public double W; public double H; public double Area => W * H; }")]
    [TestCase("int Target(ref S<int> s) => s.Computed;", "public struct S<T> { public int Computed => 1; }")]
    [TestCase("int Target(SpanReader r) => r.Remaining;", "public ref struct SpanReader { public int Remaining => 1; }")]
    [TestCase("int Target(Holder h) => h.Current;", "public struct Holder { int[] _a; public ref readonly int Current => ref _a[0]; }")]
    [TestCase("int Target(S<int> s) => s[0];", "public struct S<T> { public int this[int i] => i; }")]
    [TestCase("int Target(ExplicitStatic s) => s.Value;", "public struct ExplicitStatic { static ExplicitStatic() { System.Console.WriteLine(); } public int Value { get; set; } }")]
    public void SourceStructPropertyGettersLowerWithOpaqueReceiverFallback(string member, string type)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(type);

        using var subject = TypedProgramSubject.Create(member, type, languageVersion: LanguageVersion.CSharp13);
        subject.Context.AdmitsReferenceParameters = true;
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Not.Empty);
    }

    [Test]
    public async Task ModeledStructRootThisOpaqueFallbackLowers()
    {
        const string source =
            "public struct Counter { public int Count; public void Step() { Reset(); } private void Reset() { this = default; } }";
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), "modeled.cs");
        var compilation = CSharpCompilation.Create(
            "ModeledRootThis",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(static m => m.Identifier.ValueText == "Step");
        var model = compilation.GetSemanticModel(tree);
        var context = new TotalLoweringContext(new IrFactory(), (IMethodSymbol)model.GetDeclaredSymbol(syntax)!)
        {
            AdmitsReferenceParameters = true,
            AdmitsUnknownInitializerCalls = true,
        };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(syntax, model)!,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("void Target(ref Counter c) { c.Prop = 1; }", true)]
    [TestCase("int Target() { var c = new Counter(); c.Reset(); return c.Count; }", false)]
    public void ModeledStructOpaqueFallbackRejectsSettersAndNonVerifierRetries(string member, bool verifierRetry)
    {
        ArgumentNullException.ThrowIfNull(member);

        const string types =
            "public struct Counter { public int Count; public int Prop { get { this = default; return Count; } set { Count = value; } } public void Reset() { this = default; } }";
        using var subject = TypedProgramSubject.Create(member, types);
        subject.Context.AdmitsReferenceParameters = true;
        var lowered = verifierRetry ? LowerClaim(subject) : subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public void UnexpandedPassForgetsMutableUnmodeledStructLocal()
    {
        var work = string.Concat(Enumerable.Repeat("n++; ", 60));
        var calls = string.Concat(Enumerable.Repeat("H(ref n); ", 80));
        using var subject = TypedProgramSubject.Create(
            "int Target(S<int> s) { int n = 0; " + calls + " s.Change(); return n; } " + "static void H(ref int n) { " + work + " }",
            "public struct S<T> { public void Change() { this = default; } }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(int x) => Read(x);")]
    [TestCase("int Target(int x) { Write(ref x, out var y); return y; }")]
    public void NativeImportsRequireTheVerifierRetryAndHaveAllEffects(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member
                + " [System.Runtime.InteropServices.DllImport(\"unused\")] static extern int Read(int x);"
                + " [System.Runtime.InteropServices.DllImport(\"unused\")] static extern void Write(ref int x, out int y);"
        );

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
    }

    [TestCase("int Target(int x) => Read(x); static extern int Read(int n);")]
    [TestCase("int Target(int x) { Write(ref x, out x); return x; }")]
    [TestCase("int Target(int x) { Write(ref x, out f); return x; } static int f;")]
    [TestCase("int Target(int x) { try { Write(ref x, out _); } catch { return x; } return 1; }")]
    [TestCase("int Target(int[] a, int x) { int n = a[0]; return n + Native.Read(x); }")]
    public void NativeImportRetryKeepsDeclarationStorageAndInitializerChecks(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member + " [System.Runtime.InteropServices.DllImport(\"unused\")] static extern void Write(ref int x, out int y);",
            "static class Native { static int n = System.Environment.TickCount;"
                + " [System.Runtime.InteropServices.DllImport(\"unused\")] public static extern int Read(int x); }"
        );

        Assert.That(LowerClaim(subject).IsExact, Is.False);
    }

    private const string GeneratedImports =
        "public static partial class Native { public static partial int Read(int x); public static partial void Write(ref int x, out int y); }"
        + " public static partial class Native {"
        + " [System.Runtime.InteropServices.DllImport(\"unused\")] public static extern partial int Read(int x);"
        + " [System.Runtime.InteropServices.DllImport(\"unused\")] public static extern partial void Write(ref int x, out int y); }";

    [TestCase("int Target(int x) => Native.Read(x);", "")]
    [TestCase("int Target(int x) { Native.Write(ref x, out var y); return y; }", "")]
    [TestCase(
        "int Target(int x) => Native.Read(x);",
        " public static partial class Native { static Native() { System.Console.WriteLine(); } }"
    )]
    public void GeneratedNativeImportsRunAsUnknownCallsOnlyOnTheVerifierRetry(string member, string initializer)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(initializer);

        using var subject = TypedProgramSubject.Create(member, GeneratedImports + initializer);

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.SourceInitializationEffectsComplete, Is.EqualTo(initializer.Length == 0));

        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
    }

    [TestCase("int Target(int x) { Native.Write(ref x, out x); return x; }", "")]
    [TestCase("int Target(int x) { Native.Write(ref x, out f); return x; } static int f;", "")]
    [TestCase("int Target(int x) { try { Native.Write(ref x, out _); } catch { return x; } return 1; }", "")]
    [TestCase(
        "int Target(int[] a, int x) { int n = a[0]; return n + Native.Read(x); }",
        " public static partial class Native { static int n = System.Environment.TickCount; }"
    )]
    public void GeneratedNativeImportRetryKeepsStorageAndInitializerChecks(string member, string initializer)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(initializer);

        using var subject = TypedProgramSubject.Create(member, GeneratedImports + initializer);

        Assert.That(LowerClaim(subject).IsExact, Is.False);
    }

    [TestCase(
        "public static partial class Native { public static partial int Read(int x); } public static partial class Native { public static extern partial int Read(int x); }"
    )]
    [TestCase(
        "public partial struct Native { public static partial int Read(int x); } public partial struct Native { [System.Runtime.InteropServices.DllImport(\"unused\")] public static extern partial int Read(int x); }"
    )]
    public void OnlyAnImplementationWithImportDataIsANativeCall(string imports)
    {
        ArgumentNullException.ThrowIfNull(imports);

        using var subject = TypedProgramSubject.Create("int Target(int x) => Native.Read(x);", imports);
        var lowered = LowerClaim(subject);
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();

        Assert.That(
            lowered.IsExact && call.Length == 1 && IrOpaqueCallSite.Effects(subject.Factory, call[0].Operation) == IrOpaqueCallEffects.All,
            Is.False
        );
    }

    [TestCase("System.Threading.Tasks.ValueTask<int> Target(int n) => Make(n);")]
    [TestCase("System.Threading.Tasks.ValueTask<string> Target(string s) => Make(s);")]
    public void ReturningAGenericValueTaskDoesNotRunItsBuilder(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member
                + " static async System.Threading.Tasks.ValueTask<T> Make<T>(T n) { await System.Threading.Tasks.Task.Yield(); return n; }"
        );

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
    }

    [TestCase("IAsyncEnumerable")]
    [TestCase("IAsyncEnumerator")]
    public void AsyncIteratorCallsConstructAnIteratorInBothSessions(string type)
    {
        ArgumentNullException.ThrowIfNull(type);

        using var subject = TypedProgramSubject.Create(
            "System.Collections.Generic."
                + type
                + "<int> Target(int n) => Values(n); "
                + "static async System.Collections.Generic."
                + type
                + "<T> Values<T>(T value) { await System.Threading.Tasks.Task.Yield(); yield return value; }"
        );

        foreach (var lowered in new[] { subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true), LowerClaim(subject) })
        {
            Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
            var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
            Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
            Assert.That(instructions.OfType<IrAllocationInstruction>().Count(), Is.EqualTo(1));
        }
    }

    [Test]
    public void AsyncVoidInvocationsHaveAllEffectsWithoutRunningTheirBodies()
    {
        using var subject = TypedProgramSubject.Create(
            "void Target() { Fire(); } static async void Fire() { await System.Threading.Tasks.Task.Yield(); }"
        );

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
    }

    [TestCase("void Target(int[] a) { _ = a[0]; B.Fire(); }")]
    [TestCase("object Target(int[] a) { _ = a[0]; return B.Values(); }")]
    public void OpaqueAsyncCallsKeepInitializationRestrictions(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            "public class B { static int N = System.Environment.TickCount; "
                + "public static async void Fire() { await System.Threading.Tasks.Task.Yield(); } "
                + "public static async System.Collections.Generic.IAsyncEnumerable<int> Values() { await System.Threading.Tasks.Task.Yield(); yield return N; } }"
        );

        Assert.That(LowerClaim(subject).IsExact, Is.False);
    }

    [TestCase("int Target(int x) { try { Fill(out x); } catch { return x; } return 1; }", false)]
    [TestCase("int Target(int x) { try { Fill(out var n); return n; } finally { x++; } }", false)]
    [TestCase("int Target() { try { Fill(out _); } catch { } return 1; }", false)]
    [TestCase("int Target(out int n) { try { Fill(out n); } catch { n = 0; } return n; }", true)]
    public void ProtectedSourceOutputsUseCallerStorage(string member, bool rootOutput)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member + " static void Fill(out int n) { n = 1; throw new System.Exception(); }");
        subject.Context.AdmitsReferenceParameters = rootOutput;
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
        Assert.That(instructions.OfType<IrWriteInstruction>().Any(write => write.Region == IrWriteRegion.Parameter), Is.EqualTo(rootOutput));
    }

    [TestCase("int Target(int x) { try { H(ref x, out _); } catch { return x; } return 0; }")]
    [TestCase("int Target(int x) { try { G(ref x); } catch { return x; } return 0; } static void G<T>(ref T n) { n = default; var a = __makeref(n); }")]
    [TestCase("int Target(I s, int n) { try { s.Read(ref n, out _); } finally { n++; } return n; }")]
    [TestCase("int Target(I s) { try { s.Fill(out var n); return n; } catch { return 0; } }")]
    public void ProtectedOutputsAreOnlyAdmittedOnTheVerifierRetry(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member
                + " static void H(ref int n, out int v) { n++; v = 2; var a = __makeref(n); }",
            "public interface I { void Fill(out int n); void Read(ref int n, out int m); }"
        );

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
    }

    [TestCase("int Target() { try { Fill(out f); return f; } catch { return 0; } } static int f;")]
    [TestCase("int Target(int x) { try { Both(out x, out x); return x; } catch { return 0; } }")]
    public void ProtectedStaticAndRepeatedOutputsRunAsUnknownCalls(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member + " static void Fill(out int n) => n = 1; static void Both(out int x, out int y) { x = 1; y = 2; }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("int Target(int[,] a) { try { Fill(out a[0, 0]); return 1; } catch { return 0; } }")]
    public void ProtectedOutputsRejectUnsupportedStorage(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member + " static void Fill(out int n) => n = 1; static void Both(out int x, out int y) { x = 1; y = 2; }"
        );

        Assert.That(LowerClaim(subject).IsExact, Is.False);
    }

    [TestCase("int Read(int i) { x++; return i == 0 ? x : Read(i - 1); } return Read(2);", true)]
    [TestCase("int Read(ref int i) { x++; return i++; } return Read(ref x);", false)]
    [TestCase("int Read() { System.Func<int> get = () => N; return get(); } return Read();", true)]
    [TestCase("int Read() { a = null; return 1; } return Read();", true)]
    [TestCase("Counter c = default; int Read() { c.Value++; return c.Value; } return Read();", true)]
    [TestCase("Counter c = default; int Read() { c = default; return x; } return Read();", true)]
    [TestCase("Box box = default; int Read() { box.Value = null; return x; } return Read();", true)]
    public async Task AnOpaqueLocalCallForgetsTheCellsItChanges(string body, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public struct Counter { public int Value; } public struct Box { public object Value; } "
                + "public class B { public int N; public int Run(int x, int[] a) { " + body + " } }"
        );
        var lowered = await LowerMemberAsync(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
        }
    }

    // A nested local function writing the shared scalar cell, or a lambda
    // reading a shared parameter, lets the enclosing local call expand
    // exactly instead of going through the opaque trackability gate: the
    // write/read goes through the shared cell directly, and a dead sibling
    // local's capture has no runtime effect.
    [TestCase("int Read() { int Nested() => ++x; return Nested(); } return Read();")]
    [TestCase("int Read() { int Nested() => N + ++x; return Nested(); } return Read();")]
    [TestCase("int Read() { int Nested() => ++x; return Nested(); } int Other() => a.Length; return Read();")]
    public async Task NestedWrittenCapturesExpandAnOpaqueLocalCall(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public struct Counter { public int Value; } public struct Box { public object Value; } "
                + "public class B { public int N; public int Run(int x, int[] a) { " + body + " } }"
        );
        var lowered = await LowerMemberAsync(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(
            lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(),
            Is.Empty);
    }

    [TestCase("int Read() { System.Func<int> get = () => a.Length; return get(); } return Read();")]
    public async Task LambdaReadCapturesExpandAnOpaqueLocalCall(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public struct Counter { public int Value; } public struct Box { public object Value; } "
                + "public class B { public int N; public int Run(int x, int[] a) { " + body + " } }"
        );
        var lowered = await LowerMemberAsync(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("return Core();", true)]
    [TestCase("if (a == null) throw new System.ArgumentNullException(); return Core();", true)]
    [TestCase("if (a == null) { throw new System.ArgumentNullException(); } return Core();", true)]
    [TestCase("int Other() => a.Length; return Core();", true)]
    [TestCase("var task = Core(); a[0]++; return task;", true)]
    [TestCase("var task = Core(); return task;", true)]
    [TestCase("a[0]++; return Core();", true)]
    [TestCase("var copy = a; copy[0] = 2; return Core();", true)]
    [TestCase("var seen = new System.Collections.Generic.List<int>(); seen.Add(a.Length); return Core();", true)]
    [TestCase("int n = a.Length; if (n > 2) { a[0] = n; } else { a[1] = n; } return Core();", true)]
    [TestCase("if (a.Length == 0) return System.Threading.Tasks.Task.FromResult(0); return Core();", true)]
    [TestCase("a[0]++; var task = Core(); return task;", true)]
    [TestCase("System.Func<System.Threading.Tasks.Task<int>> run = Core; return Core();", true)]
    [TestCase("var name = nameof(Core); return Core();", true)]
    [TestCase("try { a[0]++; } catch { } return Core();", true)]
    [TestCase("using (new System.IO.MemoryStream()) { a[0]++; } return Core();", true)]
    [TestCase("lock (a) { a[0]++; } return Core();", true)]
    [TestCase("var read = new System.Func<int>(() => a.Length); return Core();", false)]
    [TestCase("var q = from x in new Q() select x; return Core();", true)]
    [TestCase("goto done; done: return Core();", true)]
    [TestCase("ref int first = ref a[0]; first++; return Core();", true)]
    [TestCase("try { return Core(); } finally { a[0]++; }", true)]
    [TestCase("using var d = new System.IO.MemoryStream(); return Core();", true)]
    [TestCase("lock (a) { return Core(); }", true)]
    [TestCase("if (Check()) throw new System.Exception(); return Core();", true)]
    [TestCase("System.Func<int> read = () => a.Length; return Core();", false)]
    [TestCase("if (a == null) { return Core(); } return Core();", true)]
    [TestCase("return Core().ContinueWith(static t => 1);", true)]
    public void AnAsyncLocalThatChangesACapturedReferenceRunsAsAnUnknownCall(string body, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "System.Threading.Tasks.Task<int> Target(int[] a) { "
                + body
                + " async System.Threading.Tasks.Task<int> Core() { await System.Threading.Tasks.Task.Yield(); a = null; return 1; } }"
                + " static bool Check() => false;",
            "public sealed class Q { public Q Select(System.Func<int, int> f) => this; }"
        );
        AssertDetachedLocalCall(subject, LowerClaim(subject), admitted);
    }

    [TestCase(
        "System.Threading.Tasks.Task<int> Target(int[] a) { return Core(); async System.Threading.Tasks.Task<int> Core() { a = null; return 1; } }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Task<int> Target(int[] a, int n) { return Core(); async System.Threading.Tasks.Task<int> Core() { n++; a = null; await System.Threading.Tasks.Task.Yield(); return n; } }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Task Target(int[] a) { return Core(); async System.Threading.Tasks.Task Core() { a = null; await System.Threading.Tasks.Task.Yield(); } }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.ValueTask<int> Target(int[] a) { return Core(); async System.Threading.Tasks.ValueTask<int> Core() { a = null; await System.Threading.Tasks.Task.Yield(); return 1; } }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Task<int> Target(int[] a) { return Core(); async System.Threading.Tasks.Task<int> Core() { System.Func<int> read = () => a.Length; a = null; await System.Threading.Tasks.Task.Yield(); return read(); } }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Task<int> Target(int[] a) { return Core(); async System.Threading.Tasks.Task<int> Core() { await Nested(); return 1; async System.Threading.Tasks.Task Nested() { a = null; await System.Threading.Tasks.Task.Yield(); } } }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Task Target(int[] a) { return Core(); async System.Threading.Tasks.Task<int> Core() { a = null; return 1; } }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Task<int> Target(int[] a) { return Core(0); async System.Threading.Tasks.Task<int> Core(int i) { a = null; return i; } }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Task<int> Target(ref int[] r, int[] a) { return Core(); async System.Threading.Tasks.Task<int> Core() { a = null; return 1; } }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Task<int> Target(out int[] r, int[] a) { r = null; return Core(); async System.Threading.Tasks.Task<int> Core() { a = null; return 1; } }",
        true
    )]
    [TestCase(
        "async System.Threading.Tasks.Task<int> Target(int[] a) { return await Core(); async System.Threading.Tasks.Task<int> Core() { a = null; return 1; } }",
        false
    )]
    [TestCase(
        "System.Threading.Tasks.Task<int> Target(int[] a) { return Core(); static async System.Threading.Tasks.Task<int> Core() { return 1; } }",
        true
    )]
    [TestCase(
        "MyTask Target(int[] a) { return Core(); async MyTask Core() { a = null; await System.Threading.Tasks.Task.Yield(); } }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Task<int> Target(System.Threading.Tasks.Task<int> t, int[] a) { return Core(); async System.Threading.Tasks.Task<int> Core() { a = null; return await t; } }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.ValueTask<int> Target(int[] a) { return Core(); [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.PoolingAsyncValueTaskMethodBuilder<>))] async System.Threading.Tasks.ValueTask<int> Core() { a = null; await System.Threading.Tasks.Task.Yield(); return 1; } }",
        true
    )]
    public void AnAsyncLocalRunsAsAnUnknownCallForEveryTaskShape(string members, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(
            members,
            "[System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(MyBuilder))] public sealed class MyTask { }"
                + " public struct MyBuilder { public static MyBuilder Create() => default; public MyTask Task => null!;"
                + " public void Start<TStateMachine>(ref TStateMachine s) where TStateMachine : System.Runtime.CompilerServices.IAsyncStateMachine => s.MoveNext();"
                + " public void SetStateMachine(System.Runtime.CompilerServices.IAsyncStateMachine s) { } public void SetResult() { } public void SetException(System.Exception e) { }"
                + " public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter a, ref TStateMachine s) where TAwaiter : System.Runtime.CompilerServices.INotifyCompletion where TStateMachine : System.Runtime.CompilerServices.IAsyncStateMachine { }"
                + " public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter a, ref TStateMachine s) where TAwaiter : System.Runtime.CompilerServices.ICriticalNotifyCompletion where TStateMachine : System.Runtime.CompilerServices.IAsyncStateMachine { } }"
        );
        AssertDetachedLocalCall(subject, LowerClaim(subject), admitted);
    }

    [TestCase("return Core();", true)]
    [TestCase("if (a == null) throw new System.ArgumentNullException(); return Core();", true)]
    [TestCase("var task = Core(); return task;", true)]
    [TestCase("a[0]++; N++; return Core();", true)]
    [TestCase("try { return Core(); } finally { N++; }", true)]
    public async Task AnAsyncLocalReturnedByAnInstanceMethodRunsAsAnUnknownCall(string body, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public class B { public int N; public System.Threading.Tasks.Task<int> Run(int x, int[] a) { "
                + body
                + " async System.Threading.Tasks.Task<int> Core() { await System.Threading.Tasks.Task.Yield(); N += x; a = null; return N; } } }"
        );
        AssertDetachedLocalCall(subject, await LowerMemberAsync(subject, admission: static _ => true), admitted);
    }

    private const string TaskStub =
        "namespace System.Threading.Tasks { [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.AsyncValueTaskMethodBuilder))] public readonly struct ValueTask { }"
        + " [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.AsyncValueTaskMethodBuilder<>))] public readonly struct ValueTask<T> { } }"
        + " namespace System.Runtime.CompilerServices { public struct AsyncValueTaskMethodBuilder { public static AsyncValueTaskMethodBuilder Create() => default; public System.Threading.Tasks.ValueTask Task => default;"
        + " public void Start<TStateMachine>(ref TStateMachine s) where TStateMachine : IAsyncStateMachine => s.MoveNext(); public void SetStateMachine(IAsyncStateMachine s) { } public void SetResult() { } public void SetException(System.Exception e) { }"
        + " public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter a, ref TStateMachine s) where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine { }"
        + " public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter a, ref TStateMachine s) where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine { } }"
        + " public struct AsyncValueTaskMethodBuilder<T> { public static AsyncValueTaskMethodBuilder<T> Create() => default; public System.Threading.Tasks.ValueTask<T> Task => default;"
        + " public void Start<TStateMachine>(ref TStateMachine s) where TStateMachine : IAsyncStateMachine => s.MoveNext(); public void SetStateMachine(IAsyncStateMachine s) { } public void SetResult(T r) { } public void SetException(System.Exception e) { }"
        + " public void AwaitOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter a, ref TStateMachine s) where TAwaiter : INotifyCompletion where TStateMachine : IAsyncStateMachine { }"
        + " public void AwaitUnsafeOnCompleted<TAwaiter, TStateMachine>(ref TAwaiter a, ref TStateMachine s) where TAwaiter : ICriticalNotifyCompletion where TStateMachine : IAsyncStateMachine { } } }";

    [TestCase(
        "System.Threading.Tasks.Extensions",
        "public ext::System.Threading.Tasks.ValueTask Run(int[] a) { return Core(); async ext::System.Threading.Tasks.ValueTask Core() { a = null; } }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Extensions",
        "public ext::System.Threading.Tasks.ValueTask<int> Run(int[] a) { return Core(); async ext::System.Threading.Tasks.ValueTask<int> Core() { a = null; return 1; } }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Extensions",
        "public ext::System.Threading.Tasks.ValueTask<int> Run(int[] a) { if (a == null) throw new System.ArgumentNullException(); return Core(); async ext::System.Threading.Tasks.ValueTask<int> Core() { a = null; return 1; } }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Extensions",
        "public ext::System.Threading.Tasks.ValueTask<int> Run(int[] a) { var t = Core(); return t; async ext::System.Threading.Tasks.ValueTask<int> Core() { a = null; return 1; } }",
        true
    )]
    [TestCase(
        "System.Threading.Tasks.Extensions",
        "public ext::System.Threading.Tasks.ValueTask<int> Run(int[] a) { return Core(); [System.Runtime.CompilerServices.AsyncMethodBuilder(typeof(System.Runtime.CompilerServices.AsyncValueTaskMethodBuilder<>))] async ext::System.Threading.Tasks.ValueTask<int> Core() { a = null; return 1; } }",
        true
    )]
    [TestCase(
        "Another.Package",
        "public ext::System.Threading.Tasks.ValueTask<int> Run(int[] a) { return Core(); async ext::System.Threading.Tasks.ValueTask<int> Core() { a = null; return 1; } }",
        false
    )]
    public async Task AnExtensionsPackageValueTaskLocalRunsAsAnUnknownCall(string assemblyName, string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(assemblyName);
        ArgumentNullException.ThrowIfNull(member);

        var parse = new Microsoft.CodeAnalysis.CSharp.CSharpParseOptions(Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp12);
        var options = new Microsoft.CodeAnalysis.CSharp.CSharpCompilationOptions(
            Microsoft.CodeAnalysis.OutputKind.DynamicallyLinkedLibrary
        );
        var stub = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            assemblyName,
            [
                Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
                    TaskStub,
                    parse,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                ),
            ],
            TestMetadataReferences.Platform,
            options
        );
        using var image = new MemoryStream();

        Assert.That(stub.Emit(image, cancellationToken: TestContext.CurrentContext.CancellationToken).Success, Is.True);

        var tree = Microsoft.CodeAnalysis.CSharp.CSharpSyntaxTree.ParseText(
            "extern alias ext; public sealed class B { " + member + " }",
            parse,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var compilation = Microsoft.CodeAnalysis.CSharp.CSharpCompilation.Create(
            "Owner",
            [tree],
            [
                .. TestMetadataReferences.Platform,
                Microsoft.CodeAnalysis.MetadataReference.CreateFromImage(image.ToArray()).WithAliases(["ext"]),
            ],
            options
        );

        Assert.That(
            compilation
                .GetDiagnostics(TestContext.CurrentContext.CancellationToken)
                .Where(static diagnostic => diagnostic.Severity == Microsoft.CodeAnalysis.DiagnosticSeverity.Error),
            Is.Empty
        );

        var method = compilation.GetTypeByMetadataName("B")!.GetMembers("Run").OfType<Microsoft.CodeAnalysis.IMethodSymbol>().Single();
        var declaration = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(TestContext.CurrentContext.CancellationToken);
        var graph = SourceBodyGraphs.CreateGraph(declaration, method, compilation.GetSemanticModel(tree), default)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, method) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        var lowered = RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (!admitted)
        {
            return;
        }
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Last();

        Assert.That(IrOpaqueCallSite.Effects(factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(factory, call.Operation), Is.False);
    }

    [Test]
    public async Task AnAsyncLocalReturnedByAStructMethodRunsAsAnUnknownCall()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public struct B { public System.Threading.Tasks.Task<int> Run(int[] a) { return Core(); async System.Threading.Tasks.Task<int> Core() { a = null; return 1; } } }"
        );

        AssertDetachedLocalCall(subject, await LowerMemberAsync(subject, admission: static _ => true), admitted: true);
    }

    private static void AssertDetachedLocalCall(TypedProgramSubject subject, FrontendProgramLoweringResult lowered, bool admitted)
    {
        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (!admitted)
        {
            return;
        }
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Last();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
    }

    [TestCase("int Read(ref int n) { decimal? d = 2m; d++; n++; return n; } return Read(ref x);", true)]
    [TestCase("int Read(out int n) { decimal? d = 2m; d++; n = 1; return n; } return Read(out x);", true)]
    [TestCase("int Read(in int n) { decimal? d = 2m; d++; return n; } return Read(in x);", true)]
    [TestCase("int Read(ref int n) { decimal? d = 2m; d++; n++; return x; } return Read(ref x);", false)]
    [TestCase("int Read(ref int n) { decimal? d = 2m; d++; n++; return N; } return Read(ref x);", false)]
    [TestCase("int Other() => N; int Read(ref int n) => n + Other(); return Read(ref x);", false)]
    [TestCase("int Read(ref int n, ref int m) => n + m; return Read(ref x, ref x);", true)]
    public async Task OpaqueLocalReferenceCallsRequireAnIndependentFrame(string body, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public class B { public int N; public int Run(int x) { " + body + " } }"
        );
        var lowered = await LowerMemberAsync(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        }
    }

    [Test]
    public async Task ProtectedLocalFunctionWritesToItsCallersSlot()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public class B { public int Run(int x) { int Read(ref int n) { n++; return n; } try { return Read(ref x); } catch { return 0; } } }"
        );
        var lowered = await LowerMemberAsync(subject);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
    }

    [TestCase("int Read() => N; return Read();", true)]
    [TestCase("int Read() => this.N + x; return Read();", true)]
    [TestCase("int Read() => ++N; return Read();", true)]
    [TestCase("int Read(ref int y) => N + y; return Read(ref x);", false)]
    public async Task LocalFunctionReceiverNeedsItsOwnClassMethod(string body, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public class B { public int N; public int Run(int x) { " + body + " } }"
        );
        var lowered = await LowerMemberAsync(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
        }
    }

    [TestCase("int Target<T>(B<T> b, int n) where T : I => b.Item.Read(ref n);", true)]
    [TestCase("int Target<T>(B<T> b, int n) where T : struct, I => b.Item.Read(ref n);", true)]
    [TestCase("int Target<T>(B<T> b, int n) where T : I => b.Mutable.Read(ref n);", false)]
    [TestCase("int Target<T>(T item, int n) where T : I => item.Read(ref n);", false)]
    [TestCase("int Target<T>(B<T> b, int[] a) where T : I => b.Item.Read(ref a[0]);", false)]
    public void InterfaceCallsOnGenericFieldsRequireAStableReceiver(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            "public interface I { int Read(ref int n); } " + "public class B<T> where T : I { public readonly T Item; public T Mutable; }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
        }
    }

    [TestCase("", true)]
    [TestCase("static int n = System.Environment.TickCount;", true)]
    [TestCase("static Address() { System.Console.WriteLine(); }", true)]
    public void StructConversionToClassRequiresAnAdmittedInitializer(string initializer, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(initializer);

        using var subject = TypedProgramSubject.Create(
            "System.Uri Target(Address address) => address;",
            "public readonly struct Address { " + initializer + " public static implicit operator System.Uri(Address value) => null; }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.EqualTo(initializer.Length == 0));
            var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
            if (initializer.Length == 0 || !initializer.Contains("static Address()", StringComparison.Ordinal))
            {
                Assert.That(lowered.HasUncheckedStaticInitializer, Is.EqualTo(initializer.Length != 0));
                Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
                Assert.That(instructions.OfType<IrAllocationInstruction>(), Is.Empty);
                Assert.That(instructions.OfType<IrAssignInstruction>().Any(static assignment => assignment.Value is IrNullTerm), Is.True);
            }
            else
            {
                var call = instructions.OfType<IrCallInstruction>().Single();
                Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
                Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
            }
        }
        if (initializer.Length != 0)
        {
            Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);
        }
    }

    [TestCase("Make()", true)]
    [TestCase("box.Value", true)]
    [TestCase("box[0]", true)]
    [TestCase("box.Alias", false)]
    [TestCase("box.ReadOnlyAlias", false)]
    [TestCase("address", true)]
    [TestCase("Alias(ref address)", false)]
    public void AConversionTakingAReadonlyArgumentNeedsATemporary(string operand, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(operand);

        using var subject = TypedProgramSubject.Create(
            "System.Uri Target(Address address, Box box) => "
                + operand
                + "; static Address Make() => default; static ref Address Alias(ref Address x) => ref x;",
            "public readonly struct Address { public static implicit operator System.Uri(in Address x) => null; } "
                + "public sealed class Box { private Address value; public Address Value => value; public Address this[int index] => value; "
                + "public ref Address Alias => ref value; public ref readonly Address ReadOnlyAlias => ref value; }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [TestCase("public readonly struct Value { public static implicit operator bool(in Value value) => false; }")]
    [TestCase(
        "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Explicit)] public readonly struct Value { "
            + "[System.Runtime.InteropServices.FieldOffset(0)] public readonly int Number; public static implicit operator bool(in Value value) => value.Number != 0; }"
    )]
    public void AConversionCanTakeTheValueOfANullablePropertyByReadonlyReference(string declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);

        using var subject = TypedProgramSubject.Create("bool Target(Value? value) => value == null || !value.Value;", declaration);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("bool Target(Outer o) => o.A == o.B;", true)]
    [TestCase("bool Target(Outer[] items) => items[0].A == items[0].B;", true)]
    [TestCase("bool Target(Box box) => box.Alias == box.Alias;", false)]
    [TestCase("bool Target(Box box) => box.ReadOnlyAlias == box.ReadOnlyAlias;", false)]
    public void AnOperatorTakingAReadonlyStructFieldUsesUnifiedStorageAdmission(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            "public struct Inner { public int X; public static bool operator ==(in Inner left, in Inner right) => left.X == right.X; "
                + "public static bool operator !=(in Inner left, in Inner right) => left.X != right.X; "
                + "public override bool Equals(object? obj) => false; public override int GetHashCode() => X; } "
                + "public struct Outer { public Inner A; public Inner B; } "
                + "public sealed class Box { private Inner value; public ref Inner Alias => ref value; public ref readonly Inner ReadOnlyAlias => ref value; }"
        );
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: false).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        }
    }

    [Test]
    public void ArrayWideningCanFallBackInsideAnAwaitedCalleeWithWritableArguments()
    {
        var members =
            "async System.Threading.Tasks.Task<int> Target(int[] data) { int n = 0; "
            + string.Concat(Enumerable.Repeat("await Work(data); ", 20))
            + " Write(ref n); return n; } "
            + "static async System.Threading.Tasks.Task Work(int[] data) { System.Array array = data; int i = 0; "
            + string.Concat(Enumerable.Repeat("i++; ", 180))
            + "} "
            + "static void Write(ref int n) { dynamic x = n; n = x; }";
        using var subject = TypedProgramSubject.Create(members, admitsAsync: true);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsAsync = true,
            AdmitsUnknownInitializerCalls = true,
        };
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void AnArrayLoopCanLowerAtTheRootWithoutInliningItsEnumeratorIntoACaller()
    {
        const string body = "{ int n = 0; foreach (var item in data) n += item; return n; }";
        using var root = TypedProgramSubject.Create("int Target(int[] data) " + body);

        Assert.That(LowerClaim(root).IsExact, Is.True);

        using var caller = TypedProgramSubject.Create("int Target(int[] a) => Sum(a); static int Sum(int[] data) " + body);
        var lowered = LowerClaim(caller);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(caller.Factory.GetString(caller.Factory.GetMemberInfo(call.Member).Name), Does.Contain("Sum"));
    }

    [TestCase("string", "n += k.Length;")]
    [TestCase("string", "if (k == null) { n++; }")]
    [TestCase("System.Tuple<string, double>", "n += k.Item1.Length;")]
    [TestCase("System.Exception", "if (k != null) { n++; }")]
    [TestCase("System.Collections.Generic.IList<int>", "n += k.Count;")]
    [TestCase("Box", "n += k.Value;")]
    [TestCase("int[][]", "if (k != null) n += k.Length;")]
    [TestCase("string[][]", "if (k != null && k.Length > 0) n++;")]
    public void AnArrayLoopOverReferencesLowersAtTheRoot(string element, string body)
    {
        ArgumentNullException.ThrowIfNull(element);
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target(" + element + "[] data) { int n = 0; foreach (var k in data) { " + body + " } return n; }",
            "public sealed class Box { public int Value; }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("System.Collections.ArrayList")]
    [TestCase("object[]")]
    [TestCase("object[,]")]
    public void AForEachCastRetainsInvalidCastAndNullLengthFaults(string type)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(" + type + " data) { int n = 0; foreach (int[][] k in data) { n += k.Length; } return n; }"
        );
        var lowered = LowerClaim(subject);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var faults = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrThrowInstruction>()
            .Select(instruction => instruction.ExceptionKind).ToArray();
        Assert.That(faults, Does.Contain(IrExceptionKind.InvalidCast));
        Assert.That(faults, Does.Contain(IrExceptionKind.NullReference));

        Assert.That(subject.Invoke([Input(new object())]), Is.TypeOf<InvalidCastException>());
        Assert.That(subject.Invoke([Input(null)]), Is.TypeOf<NullReferenceException>());
        Assert.That(subject.Invoke([Input(new int[2][])]), Is.EqualTo(2));

        object Input(object? item) => type switch
        {
            "System.Collections.ArrayList" => new System.Collections.ArrayList { item },
            "object[]" => new[] { item },
            _ => new[,] { { item } }
        };
    }

    [TestCase("System.Collections.Generic.IEnumerable<int> Target() => Read<int>();")]
    [TestCase("System.Collections.Generic.IList<string> Target() => Read<string>();")]
    [TestCase("System.Array Target() => Read<int>();")]
    public void WideningAnArrayPreservesTheSourceCall(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member + " static T[] Read<T>() => new T[0];");

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("Box<int> Target(int value) => value;")]
    [TestCase("Box<T> Target<T>(T value) => value;")]
    [TestCase("Box<int> Target(Input<int> value) => value;")]
    [TestCase("Box<T> Target<T>(Input<T> value) => value;")]
    public void ConstructedValueConversionsUseTheCallSiteSignature(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(
            member,
            """
            public readonly struct Input<T> { }
            public readonly struct Box<T>
            {
                public static implicit operator Box<T>(T value) => default;
                public static implicit operator Box<T>(Input<T> value) => default;
            }
            """
        );
        var lowered = LowerClaim(subject);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
    }

    [TestCase("B<int> Target(A<int> x) => x;", "", true)]
    [TestCase("B<T> Target<T>(A<T> x) => x;", "", true)]
    [TestCase("B<int> Target(A<int> x) => x;", "static int n = System.Environment.TickCount;", true)]
    [TestCase("B<int> Target(A<int> x) => x;", "static B() { System.Console.WriteLine(); }", true)]
    public void SourceClassConversionPreservesAllocationAndInitializerEffects(string member, string initializer, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);
        ArgumentNullException.ThrowIfNull(initializer);

        using var subject = TypedProgramSubject.Create(
            member,
            "public class A<T> { } public class B<T> { " + initializer + " public static implicit operator B<T>(A<T> x) => new B<T>(); }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.EqualTo(initializer.Length == 0));
            var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
            if (initializer.Length == 0 || !initializer.Contains("static B()", StringComparison.Ordinal))
            {
                Assert.That(lowered.HasUncheckedStaticInitializer, Is.EqualTo(initializer.Length != 0));
                Assert.That(instructions.OfType<IrCallInstruction>(), Is.Empty);
                Assert.That(instructions.OfType<IrAllocationInstruction>(), Has.Exactly(1).Items);
            }
            else
            {
                var call = instructions.OfType<IrCallInstruction>().Single();
                Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
                Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
            }
        }
        if (initializer.Length != 0)
        {
            Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);
        }
    }

    [TestCase("dynamic Target(object value) => value;", true)]
    [TestCase("dynamic Target(string value) => (dynamic)value;", true)]
    [TestCase("dynamic Target(int[] values) => (dynamic)values;", true)]
    [TestCase("dynamic Target(System.IDisposable item) => (dynamic)item;", true)]
    [TestCase("dynamic Target() => (dynamic)null;", true)]
    [TestCase("dynamic Target(string value) => value;", true)]
    [TestCase("dynamic Target(int[] values) => values;", true)]
    [TestCase("dynamic Target() => null;", true)]
    [TestCase("dynamic Target() => new object();", true)]
    [TestCase("dynamic Target(bool b, string value) { try { if (b) return value; } finally { } return null; }", true)]
    [TestCase("dynamic Target(dynamic value) => value;", true)]
    [TestCase("dynamic Target(object value) => (dynamic)value + 1;", true)]
    public void DynamicResultPreservesOnlyStaticallyBoundReferences(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var returns = lowered
                .Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrReturnInstruction>()
                .Select(static ret => ret.Value)
                .OfType<IrTerm>()
                .ToArray();
            Assert.That(returns, Is.Not.Empty);
            Assert.That(returns.All(value => value.Type == subject.Factory.ObjectType), Is.True);
        }
    }

    [TestCase("System.Guid Target(System.Guid? x) => x ?? Read(); static System.Guid Read() => default;", true)]
    [TestCase("System.Guid Target(B b) => b?.Read() ?? default; public class B { public System.Guid Read() => default; }", true)]
    [TestCase("System.Guid? Target(System.Guid x) => x;", true)]
    [TestCase("System.Guid? Target(dynamic x) => x.Read();", true)]
    [TestCase("System.Guid? Target(dynamic x) => x.Value;", true)]
    [TestCase("System.Guid? Target(int i) => Read(i++); static System.Guid Read(int i) => default;", true)]
    [TestCase("System.Guid? Target(int[] a) => Read(ref a[0]); static System.Guid Read(ref int n) => default;", true)]
    public void WrappingAnOpaqueStructStillEvaluatesTheOperand(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);

        Assert.That(LowerClaim(subject).IsExact, Is.EqualTo(admitted));
    }

    [TestCase("int Target(System.DateTime? x) => x is null ? 1 : 0;", true)]
    [TestCase("int Target(System.DateTime? x) => x is not null ? 1 : 0;", true)]
    [TestCase("int Target(System.Guid? x) => x is { } ? 1 : 0;", true)]
    [TestCase("int Target(System.Guid? x) => x is not { } ? 1 : 0;", true)]
    [TestCase("int Target(System.DateTime? x) => x is null or { } ? 1 : 0;", true)]
    [TestCase("int Target(System.DateTime? x) => x is System.DateTime v ? v.Year : 0;", true)]
    [TestCase("int Target(System.DateTime? x) => x is { } v ? v.Year : 0;", true)]
    [TestCase("int Target(System.DateTime? x) { if (x is { } v) { return v.Year; } return 0; }", true)]
    [TestCase(
        "int Target(System.DateTime? x) => Read(x) is { } v ? v.Year : 0; static System.DateTime? Read(System.DateTime? x) => x;",
        true
    )]
    [TestCase("int Target(System.DateTime? x) => x is { Year: 2020 } ? 1 : 0;", true)]
    [TestCase("int Target(System.DateTime? x) => x is { } v and { Year: 2020 } ? 1 : 0;", false)]
    [TestCase("int Target(System.DateTime? x) => x is System.ValueType { } ? 1 : 0;", false)]
    [TestCase("int Target(dynamic x) => x is null ? 1 : 0;", true)]
    public void APatternOverAnOpaqueStructNullableRunsItsOperandOnce(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }

    [TestCase("class", "Change(ref n);", true)]
    [TestCase("class", "Change(ref this.n);", true)]
    [TestCase("class", "try { Change(ref n); } catch { }", true)]
    [TestCase("class", "Change(ref other.n);", true)]
    [TestCase("class", "Fill(out n);", true)]
    [TestCase("class", "Fill(out shared);", true)]
    [TestCase("class", "Fill(out other.n);", true)]
    [TestCase("class", "int[] a = new int[1]; try { Fill(out a[0]); } catch { }", true)]
    [TestCase("class", "Change(ref shared);", true)]
    [TestCase("class", "Both(ref n, ref n);", true)]
    [TestCase("class", "other.ChangeVirtual(ref n);", false)]
    [TestCase("struct", "Change(ref n);", true)]
    [TestCase("struct", "try { Fill(out this.n); } catch { }", true)]
    [TestCase("struct", "Change(ref other.n);", true)]
    [TestCase("struct", "Both(ref n, ref n);", true)]
    [TestCase("struct", "Change(ref shared);", true)]
    public async Task ReferenceArgumentsCheckFieldAndElementStorage(string kind, string statement, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(statement);

        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public "
                + kind
                + " B { public int n; public static int shared; public int Run(B other) { "
                + statement
                + " return 1; } "
                + (kind == "class" ? "public virtual void ChangeVirtual(ref int x) { x++; } " : "")
                + "static void Fill(out int x) { x = 1; } "
                + "static void Change(ref int x) { x++; } static void Both(ref int x, ref int y) { x++; y++; } }"
        );
        var lowered = await LowerMemberAsync(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
        }
    }

    [TestCase("System.Threading.Interlocked.Increment(ref n);", true)]
    [TestCase("var v = System.Threading.Interlocked.Increment(ref this.n); if (v < 0) return 2;", true)]
    [TestCase("System.Threading.Interlocked.Exchange(ref o, null);", true)]
    [TestCase("System.Threading.Interlocked.CompareExchange(ref n, 1, 0);", true)]
    [TestCase("System.Threading.Interlocked.CompareExchange(ref o, other, null);", true)]
    [TestCase("System.Threading.Interlocked.Add(ref n, other.n);", true)]
    [TestCase("System.Threading.Volatile.Write(ref n, 1);", true)]
    [TestCase("int mask = System.Threading.Thread.VolatileRead(ref n);", true)]
    [TestCase("System.Threading.Thread.VolatileWrite(ref n, 1);", true)]
    [TestCase("System.Threading.Thread.VolatileWrite(ref shared, n);", true)]
    [TestCase("System.Threading.Thread.VolatileWrite(ref other.n, n);", true)]
    [TestCase("System.Threading.Thread.VolatileRead(ref perThread);", false)]
    [TestCase("if (System.Threading.Volatile.Read(ref n) > 0) return 2;", true)]
    [TestCase("int m = 0; System.Threading.Interlocked.Increment(ref m); if (m > 0) return 2;", true)]
    [TestCase("try { System.Threading.Interlocked.Increment(ref n); } catch { }", true)]
    [TestCase("System.Threading.Interlocked.Increment(ref other.n);", true)]
    [TestCase("System.Threading.Interlocked.Increment(ref shared);", true)]
    [TestCase("try { System.Threading.Interlocked.Exchange(ref shared, n); } catch { }", true)]
    [TestCase("System.Threading.Interlocked.CompareExchange(ref cached, other, null);", true)]
    [TestCase("System.Threading.Volatile.Write(ref shared, 1);", true)]
    [TestCase("System.Threading.Interlocked.Increment(ref Plain.count);", true)]
    [TestCase("System.Threading.Interlocked.Increment(ref Initialized.count);", false)]
    [TestCase("System.Threading.Interlocked.Increment(ref perThread);", false)]
    [TestCase("System.Threading.Volatile.Write(ref flag, 1);", true)]
    [TestCase("System.Threading.Interlocked.Increment(ref Holder.count);", false)]
    [TestCase("System.Threading.Interlocked.Increment(ref values[0]);", true)]
    [TestCase("System.Threading.Interlocked.Exchange(ref n, n);", true)]
    [TestCase("System.Threading.Volatile.Write(ref v, 1);", true)]
    [TestCase("System.Threading.Interlocked.MemoryBarrier();", true)]
    [TestCase("System.Threading.LazyInitializer.EnsureInitialized(ref cached);", true)]
    [TestCase("System.Threading.LazyInitializer.EnsureInitialized(ref o, () => new object());", true)]
    [TestCase("System.Threading.LazyInitializer.EnsureInitialized(ref other.o);", true)]
    [TestCase("object x = null; System.Threading.LazyInitializer.EnsureInitialized(ref x);", true)]
    [TestCase("System.Threading.LazyInitializer.EnsureInitialized(ref cached, ref o, () => new B());", true)]
    [TestCase("System.Threading.LazyInitializer.EnsureInitialized(ref o, ref o, () => new object());", true)]
    [TestCase("System.Threading.LazyInitializer.EnsureInitialized(ref o, () => this);", true)]
    [TestCase("bool taken = false; System.Threading.Monitor.Enter(other, ref taken);", true)]
    [TestCase("System.Threading.Monitor.Enter(other.o, ref held);", true)]
    [TestCase("System.Threading.Monitor.Enter(other.o, ref other.held);", true)]
    [TestCase("bool taken = false; System.Threading.Monitor.TryEnter(other, ref taken);", true)]
    [TestCase("bool taken = false; System.Threading.Monitor.TryEnter(other, 0, ref taken);", true)]
    [TestCase("bool taken = false; System.Threading.Monitor.TryEnter(other, System.TimeSpan.Zero, ref taken);", true)]
    [TestCase(
        "bool taken = false; try { System.Threading.Monitor.TryEnter(other, ref taken); if (taken) return 2; } finally { if (taken) System.Threading.Monitor.Exit(other); }",
        true
    )]
    [TestCase("bool[] flags = new bool[1]; System.Threading.Monitor.Enter(other, ref flags[0]);", true)]
    public async Task FrameworkRefCallsAcceptOnlyValidatedStorage(string statement, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(statement);

        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public class B { public int n; public volatile int v; public object o; public bool held; "
                + "public static int shared; public static B cached; public static volatile int flag; [System.ThreadStatic] static int perThread; "
                + "public int[] values = new int[1]; public int Run(B other) { "
                + statement
                + " return 1; } } "
                + "public class Plain { public static int count; } public class Initialized { public static int count; static Initialized() { System.Console.WriteLine(); } } "
                + "public class Holder { public static int count = System.Environment.TickCount; }"
        );
        var lowered = await LowerMemberAsync(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var call = lowered
                .Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrCallInstruction>()
                .Single(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All);
            Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
        }
    }

    [TestCase("Update(ref observers, static (list, item) => list.Add(item), other);", true)]
    [TestCase("Update(ref other.observers, static (list, item) => list.Remove(item), this);", true)]
    [TestCase("Update(ref owner.observers, static (list, item) => list.Remove(item), this);", true)]
    [TestCase("Update(ref subscribers, list => list.Add(other));", true)]
    [TestCase("InterlockedExchange(ref observers, default);", true)]
    [TestCase("TryAdd(ref cache, 1, other);", true)]
    // An opaque call invalidates every heap slot, so neither the root nor
    // the number of field hops before the slot matters.
    [TestCase("Update(ref other.owner.observers, static (list, item) => list.Remove(item), this);", true)]
    [TestCase("Update(ref entries[0], static list => list);", true)]
    [TestCase("Update(ref other.owner.owner.observers, static (list, item) => list.Remove(item), this);", true)]
    [TestCase("Update(ref owner.owner.observers, static list => list);", true)]
    public async Task ImmutableInterlockedCallsUseValidatedStorage(string statement, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(statement);

        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public class B { public B owner; public System.Collections.Immutable.ImmutableArray<B> observers; "
                + "public static System.Collections.Immutable.ImmutableList<B> subscribers; "
                + "public System.Collections.Immutable.ImmutableDictionary<int, B> cache; "
                + "public System.Collections.Immutable.ImmutableArray<B>[] entries; "
                + "public int Run(B other) { System.Collections.Immutable.ImmutableInterlocked."
                + statement
                + " return 1; } }"
        );
        var lowered = await LowerMemberAsync(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var call = lowered
                .Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrCallInstruction>()
                .Single(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All);
            Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
        }
    }

    [TestCase(
        "int Target(ref System.Buffers.SequenceReader<byte> reader, out uint value) { System.Buffers.SequenceReaderExtensions.TryReadBigEndian(ref reader, out int v); value = (uint)v; return 4; }",
        true
    )]
    [TestCase(
        "int Target(ref System.Buffers.SequenceReader<byte> reader, out short value) { System.Buffers.SequenceReaderExtensions.TryReadBigEndian(ref reader, out value); return 2; }",
        true
    )]
    [TestCase(
        "bool Target(ref System.Buffers.SequenceReader<byte> reader, out long value) => System.Buffers.SequenceReaderExtensions.TryReadLittleEndian(ref reader, out value);",
        true
    )]
    [TestCase(
        "bool Target(System.Buffers.SequenceReader<byte> reader) { try { return System.Buffers.SequenceReaderExtensions.TryReadLittleEndian(ref reader, out int _); } catch { return false; } }",
        true
    )]
    [TestCase(
        "bool Target(ref System.Buffers.SequenceReader<byte> reader, int[] values) => System.Buffers.SequenceReaderExtensions.TryReadBigEndian(ref reader, out values[0]);",
        true
    )]
    [TestCase("int Target(ref System.Text.Json.Utf8JsonReader reader) => System.Text.Json.JsonSerializer.Deserialize<int>(ref reader);")]
    [TestCase(
        "object Target(ref System.Text.Json.Utf8JsonReader reader, System.Type type) => System.Text.Json.JsonSerializer.Deserialize(ref reader, type);"
    )]
    [TestCase(
        "System.Text.Json.JsonDocument Target(ref System.Text.Json.Utf8JsonReader reader) => System.Text.Json.JsonDocument.ParseValue(ref reader);"
    )]
    [TestCase(
        "System.Text.Json.JsonElement Target(ref System.Text.Json.Utf8JsonReader reader) => System.Text.Json.JsonElement.ParseValue(ref reader);"
    )]
    [TestCase(
        "System.Text.Json.Nodes.JsonNode Target(ref System.Text.Json.Utf8JsonReader reader) => System.Text.Json.Nodes.JsonNode.Parse(ref reader);"
    )]
    [TestCase(
        "System.Text.Json.Nodes.JsonNode Target(ref System.Text.Json.Utf8JsonReader reader, System.Text.Json.Nodes.JsonNodeOptions options) => System.Text.Json.Nodes.JsonNode.Parse(ref reader, options);"
    )]
    [TestCase(
        "System.Text.Json.Nodes.JsonObject Target(ref System.Text.Json.Utf8JsonReader reader) => (System.Text.Json.Nodes.JsonObject)System.Text.Json.Nodes.JsonNode.Parse(ref reader)!;"
    )]
    [TestCase(
        "bool Target(ref System.Text.Json.Utf8JsonReader reader, out System.Text.Json.JsonDocument document) => System.Text.Json.JsonDocument.TryParseValue(ref reader, out document);"
    )]
    [TestCase(
        "long Target(System.Buffers.ReadOnlySequence<byte> bytes) { var reader = new System.Text.Json.Utf8JsonReader(bytes); System.Text.Json.JsonSerializer.Deserialize<int>(ref reader); return reader.BytesConsumed; }"
    )]
    [TestCase(
        "bool Target(ref System.Text.Json.Utf8JsonReader reader, System.Text.Json.JsonDocument[] documents) => System.Text.Json.JsonDocument.TryParseValue(ref reader, out documents[0]);",
        true
    )]
    public void FrameworkReadersAdvanceThroughValidatedReferenceStorage(string member, bool admitted = true)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(
                lowered
                    .Program.Blocks.SelectMany(static block => block.Instructions)
                    .OfType<IrCallInstruction>()
                    .Any(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All),
                Is.True
            );
        }
    }

    [TestCase(
        "void Target<T>(byte[] buffer, T value) where T : unmanaged { System.Runtime.InteropServices.MemoryMarshal.Write(System.MemoryExtensions.AsSpan(buffer), in value); }"
    )]
    [TestCase(
        "void Target(System.Span<byte> destination, System.Runtime.Intrinsics.Vector128<byte> value) { var widened = System.Runtime.Intrinsics.Vector256.AsByte(System.Runtime.Intrinsics.X86.Avx2.ConvertToVector256Int16(value)); System.Runtime.InteropServices.MemoryMarshal.Write(destination, ref widened); }"
    )]
    [TestCase(
        "bool Target(System.Span<byte> destination, int value) => System.Runtime.InteropServices.MemoryMarshal.TryWrite(destination, in value);"
    )]
    [TestCase(
        "void Target(System.Span<byte> destination, decimal value) { System.Runtime.InteropServices.MemoryMarshal.Write(destination, in value); }"
    )]
    [TestCase(
        "void Target<T>(System.Span<byte> destination, T value) where T : struct { System.Runtime.InteropServices.MemoryMarshal.Write(destination, in value); }"
    )]
    [TestCase(
        "void Target(System.Span<byte> destination, int[] values) { System.Runtime.InteropServices.MemoryMarshal.Write(destination, in values[0]); }"
    )]
    public void WritingValuesUsesValidatedInputStorage(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("byte[] Target(System.Buffers.ReadOnlySequence<byte> source) => System.Buffers.BuffersExtensions.ToArray(in source);")]
    [TestCase("byte[] Target(System.Buffers.ReadOnlySequence<byte> source) => System.Buffers.BuffersExtensions.ToArray(source.Slice(1));")]
    [TestCase(
        "int Target(System.Buffers.ReadOnlySequence<byte> source, byte[] destination) { System.Buffers.BuffersExtensions.CopyTo(in source, destination); return 1; }"
    )]
    [TestCase(
        "int Target(System.Buffers.ReadOnlySequence<byte> source, System.Span<byte> destination) { System.Buffers.BuffersExtensions.CopyTo(in source, destination); return 1; }"
    )]
    [TestCase(
        "System.SequencePosition? Target(System.Buffers.ReadOnlySequence<int> source) => System.Buffers.BuffersExtensions.PositionOf(in source, 1);"
    )]
    [TestCase(
        "string Target(System.Buffers.ReadOnlySequence<byte> source, System.Text.Encoding enc) => System.Text.EncodingExtensions.GetString(enc, source);"
    )]
    [TestCase(
        "string Target(System.Buffers.ReadOnlySequence<byte> source) => System.Text.EncodingExtensions.GetString(System.Text.Encoding.UTF8, source.Slice(2));"
    )]
    [TestCase(
        "byte[] Target(System.Buffers.ReadOnlySequence<char> source) => System.Text.EncodingExtensions.GetBytes(System.Text.Encoding.UTF8, in source);"
    )]
    [TestCase(
        "int Target(System.Buffers.ReadOnlySequence<byte> source, System.Span<char> destination) => System.Text.EncodingExtensions.GetChars(System.Text.Encoding.UTF8, in source, destination);"
    )]
    [TestCase(
        "int Target(System.Buffers.ReadOnlySequence<char> source, System.Span<byte> destination) => System.Text.EncodingExtensions.GetBytes(System.Text.Encoding.UTF8, in source, destination);"
    )]
    [TestCase(
        "long Target(System.Buffers.ReadOnlySequence<byte> source, System.Buffers.IBufferWriter<char> destination) => System.Text.EncodingExtensions.GetChars(System.Text.Encoding.UTF8, source, destination);"
    )]
    [TestCase(
        "long Target(System.Buffers.ReadOnlySequence<char> source, System.Buffers.IBufferWriter<byte> destination) => System.Text.EncodingExtensions.GetBytes(System.Text.Encoding.UTF8, source, destination);"
    )]
    public void ReadOnlySequenceExtensionsRetainBufferEffects(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Last();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase(
        "bool Target(System.ReadOnlySpan<byte> input, out int value) => System.Buffers.Binary.BinaryPrimitives.TryReadInt32BigEndian(input, out value);",
        true
    )]
    [TestCase(
        "bool Target(System.ReadOnlySpan<byte> input, ref int value) => System.Buffers.Binary.BinaryPrimitives.TryReadInt32LittleEndian(input, out value);",
        true
    )]
    [TestCase(
        "int Target(System.ReadOnlySpan<byte> input) { int value = 0; try { System.Buffers.Binary.BinaryPrimitives.TryReadInt32BigEndian(input, out value); } catch { return value; } return value; }",
        true
    )]
    [TestCase(
        "bool Target(System.ReadOnlySpan<byte> input) { try { return System.Buffers.Binary.BinaryPrimitives.TryReadInt32BigEndian(input, out _); } catch { return false; } }",
        true
    )]
    [TestCase(
        "bool Target(System.ReadOnlySpan<byte> input, out long value) => System.Buffers.Binary.BinaryPrimitives.TryReadInt64BigEndian(input, out value);",
        true
    )]
    [TestCase(
        "bool Target(System.ReadOnlySpan<byte> input, int[] values) { try { return System.Buffers.Binary.BinaryPrimitives.TryReadInt32BigEndian(input, out values[0]); } catch { return false; } }",
        true
    )]
    [TestCase(
        "bool Target(System.Collections.Generic.Dictionary<string, int> d, string k, out int v) { return d.TryGetValue(k, out v); }",
        true
    )]
    [TestCase(
        "bool Target(System.Collections.Generic.Dictionary<string, int> d, string k, ref int v) { return d.TryGetValue(k, out v); }",
        true
    )]
    [TestCase(
        "int Target(System.Collections.Generic.Dictionary<string, int> d, string k) { int v; lock (d) { d.TryGetValue(k, out v); } return v; }",
        true
    )]
    [TestCase(
        "int Target(System.Collections.Generic.Dictionary<string, int> d, string k) { try { if (d.TryGetValue(k, out var v)) return v; } catch { } return 0; }",
        true
    )]
    [TestCase(
        "int Target(System.Collections.Generic.Dictionary<string, int> d, string k) { try { } finally { d.TryGetValue(k, out var v); } return 0; }",
        true
    )]
    [TestCase(
        "int Target(System.Collections.Generic.IDictionary<string, int> d, string k) { lock (d) { if (d.TryGetValue(k, out var v)) return v; } return 0; }",
        true
    )]
    [TestCase(
        "int Target(System.Collections.Concurrent.ConcurrentDictionary<string, int> d, string k) { try { return d.TryGetValue(k, out var v) ? v : 0; } finally { } }",
        true
    )]
    [TestCase("int Target(string s) { try { return int.TryParse(s, out var n) ? n : 0; } catch { return -1; } }", true)]
    [TestCase("bool Target(string s, byte[] data, int i) => byte.TryParse(s, out data[i]);", true)]
    [TestCase("bool Target(string s, Box b) => byte.TryParse(s, out b.Value); public class Box { public byte Value; }", true)]
    [TestCase(
        "bool Target(string s) { var b = new Box(); return int.TryParse(s, out b.Value); } public class Box { public int Value; }",
        true
    )]
    [TestCase("bool Target(string s, Box b) => int.TryParse(s, out b.Value); public class Box { public volatile int Value; }", true)]
    [TestCase("bool Target(string s, Box b) => int.TryParse(s, out b.Value); public struct Box { public int Value; }", true)]
    [TestCase("bool Target(string s, int[] data, int i) => int.TryParse(s, out data[__refvalue(__makeref(i), int)]);", false)]
    [TestCase("bool Target(System.ReadOnlySpan<char> s, int[] a) => int.TryParse(s, out a[0]);", true)]
    [TestCase("bool Target(string s, int[,] a) => int.TryParse(s, out a[0, 0]);", true)]
    [TestCase(
        "bool Target(System.ReadOnlySpan<char> s, System.IFormatProvider provider, out int i) => int.TryParse(s, System.Globalization.NumberStyles.Integer, provider, out i);",
        true
    )]
    [TestCase(
        "bool Target(System.ReadOnlySpan<char> s, System.IFormatProvider provider, out long i) => long.TryParse(s, System.Globalization.NumberStyles.Integer, provider, out i);",
        true
    )]
    [TestCase("bool Target(System.ReadOnlySpan<char> s, out decimal value) => decimal.TryParse(s, null, out value);", true)]
    [TestCase("bool Target(System.ReadOnlySpan<char> s, out uint value) => uint.TryParse(s, out value);", true)]
    [TestCase("bool Target(System.ReadOnlySpan<char> s) { try { return byte.TryParse(s, out _); } catch { return false; } }", true)]
    [TestCase(
        "bool Target(System.ReadOnlySpan<char> s, int[] values) { try { return int.TryParse(s, out values[0]); } catch { return false; } }",
        true
    )]
    [TestCase("bool Target(System.ReadOnlySpan<char> s, out System.Guid value) => System.Guid.TryParse(s, out value);", true)]
    [TestCase("bool Target(System.ReadOnlySpan<byte> s, out int value) => int.TryParse(s, out value);", true)]
    [TestCase("int Target(int a) { try { return System.Math.DivRem(a, 3, out var r) + r; } catch { return -1; } }", true)]
    [TestCase(
        "bool Target(System.ReadOnlySpan<byte> source, out float value) => System.Buffers.Text.Utf8Parser.TryParse(source, out value, out _);",
        true
    )]
    [TestCase(
        "bool Target(System.ReadOnlySpan<byte> source, out double value, out int count) => System.Buffers.Text.Utf8Parser.TryParse(source, out value, out count);",
        true
    )]
    [TestCase(
        "bool Target(System.ReadOnlySpan<byte> source, out int value) => System.Buffers.Text.Utf8Parser.TryParse(source, out value, out value);",
        true
    )]
    [TestCase(
        "bool Target(System.ReadOnlySpan<byte> source, int[] counts, out long value) => System.Buffers.Text.Utf8Parser.TryParse(source, out value, out counts[0]);",
        true
    )]
    [TestCase(
        "bool Target(System.ReadOnlySpan<byte> source, out System.Guid value) => System.Buffers.Text.Utf8Parser.TryParse(source, out value, out _);",
        true
    )]
    [TestCase("void Target(ref System.Buffers.SequenceReader<byte> reader, out byte value) { reader.TryPeek(out value); }", true)]
    [TestCase(
        "bool Target(System.Buffers.SequenceReader<byte> reader) { try { return reader.TryPeek(out _); } catch { return false; } }",
        true
    )]
    [TestCase("bool Target(ref System.Buffers.SequenceReader<byte> reader, out byte value) => reader.TryRead(out value);", true)]
    [TestCase("bool Target(ref System.Buffers.SequenceReader<char> reader, out char value) => reader.TryPeek(out value);", true)]
    [TestCase("bool Target(ref System.Buffers.SequenceReader<byte> reader, byte[] values) => reader.TryPeek(out values[0]);", true)]
    [TestCase(
        "bool Target(System.Text.Json.JsonElement e, string k, out System.Text.Json.JsonElement v) => e.TryGetProperty(k, out v);",
        true
    )]
    [TestCase("bool Target(System.Text.Json.JsonElement e, ref int v) => e.TryGetInt32(out v);", true)]
    [TestCase(
        "int Target(System.Text.Json.JsonElement e) { int n = 1; try { e.TryGetInt32(out n); } catch { return n; } return n; }",
        true
    )]
    [TestCase(
        "bool Target(System.Text.Json.JsonElement e, string k) { try { return e.TryGetProperty(k, out e); } catch { return false; } }",
        true
    )]
    [TestCase("bool Target(System.Text.Json.JsonElement e) { try { return e.TryGetGuid(out _); } catch { return false; } }", true)]
    [TestCase(
        "bool Target(System.Text.Json.JsonElement e, int[] a) { try { return e.TryGetInt32(out a[0]); } catch { return false; } }",
        true
    )]
    [TestCase(
        "int Target(System.Collections.Generic.Dictionary<string, int> d, string k, int[] a) { try { return d.TryGetValue(k, out a[0]) ? 1 : 0; } catch { return 2; } }",
        true
    )]
    [TestCase(
        "int Target(System.Collections.Generic.Dictionary<string, int> d, string k) { try { return d.TryGetValue(k, out s_field) ? 1 : 0; } catch { return 2; } } static int s_field;",
        true
    )]
    [TestCase(
        "int Target(System.Collections.Generic.Dictionary<string, int> d, string k) { int v = 0; ref int r = ref v; try { return d.TryGetValue(k, out r) ? 1 : 0; } catch { return 2; } }",
        false
    )]
    [TestCase(
        "int Target(System.Collections.Generic.KeyValuePair<string, int> p) { try { p.Deconstruct(out var a, out var b); return b; } catch { return 2; } }",
        true
    )]
    [TestCase("int Target(ref int n) { return System.Threading.Interlocked.Increment(ref n); }", true)]
    [TestCase("int Target(ref int n) { try { return System.Threading.Interlocked.Increment(ref n); } catch { return 2; } }", true)]
    public void FrameworkOutCallsRunAsUnknownCallsInProtectedRegionsAndOnRootReferences(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
        }
    }

    [Test]
    public void NumericParserStopsWhenTheOutFieldReceiverReachesTheDepthLimit()
    {
        using var subject = TypedProgramSubject.Create(
            "bool Target(Box box) => byte.TryParse(result: out box.Value, s: \"1\");",
            "public class Box { public byte Value; }"
        );
        var invocation = subject
            .Graph.Blocks.Select(block => block.BranchValue)
            .OfType<Microsoft.CodeAnalysis.Operations.IInvocationOperation>()
            .Single();
        var builder = new IrProgramBuilder(subject.Factory);
        var entry = builder.CreateBlock();
        var exceptional = builder.CreateBlock();
        var site = subject.Factory.CreateOperation();
        builder.ExceptionalExit(exceptional, site);
        var lowerer = new RoslynTotalExpressionLowerer(subject.Context, builder, exceptional) { AllowOpaqueCalls = true };
        var result = lowerer.LowerDispatchedReferenceCall(invocation, [(1, null)], entry, depth: 255);

        Assert.That(result?.Classification.Abstention, Is.EqualTo(FrontendAbstention.ExpressionDepthLimit));
        builder.Return(result!.Value.Continuation, site);

        Assert.That(builder.Build().Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
    }

    [TestCase("byte[] data = null; byte.TryParse(\"1\", out data[0]);")]
    [TestCase("var data = new byte[1]; byte.TryParse(\"1\", out data[2]);")]
    [TestCase("var data = new byte[1]; byte.TryParse(result: out data[2], s: (1 / x).ToString());")]
    [TestCase("Box box = null; byte.TryParse(result: out box.Value, s: (1 / x).ToString());")]
    [TestCase("var data = new int[1]; System.Math.DivRem(result: out data[2], a: 1 / x, b: 1);")]
    [TestCase("var data = new byte[1]; Fill(n: out data[2], input: 1 / x);")]
    [TestCase("Box box = null; Fill(n: out box.Value, input: 1 / x);")]
    public void OutAddressFaultsPrecedeLaterArgumentsAndTheCall(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { try { "
                + body
                + " } catch (System.NullReferenceException) { return 1; } catch (System.IndexOutOfRangeException) { return 2; } "
                + "catch (System.DivideByZeroException) { return 3; } return 0; } public class Box { public byte Value; } "
                + "static void Fill(int input, out byte n) => n = 1;"
        );
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsUnknownInitializerCalls = true };
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var input = context.Parameters.Single().Entry;
        var replay = new IrProgramInterpreter(subject.Factory).Execute(
            lowering.Program,
            System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.Add(input, subject.Value(input, 0))
        );

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger((int)subject.Invoke([0])!)));
    }

    [TestCase(
        "bool Target(System.ReadOnlySpan<byte> source, out int value) => System.Buffers.Text.Utf8Parser.TryParse(source, out value, out var bytesConsumed, default) && bytesConsumed == source.Length;"
    )]
    [TestCase(
        "bool Target(System.ReadOnlySpan<byte> source, out long key) => System.Buffers.Text.Utf8Parser.TryParse(source, out key, out var len, 'X') && len == source.Length;"
    )]
    [TestCase(
        "decimal Target(System.ReadOnlySpan<byte> source) { try { return System.Buffers.Text.Utf8Parser.TryParse(source, out decimal value, out var count) && count == source.Length ? value : 0m; } catch { return 0m; } }"
    )]
    public void ParsingUtf8NumbersCanCompareTheByteCountWithTheSpanLength(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();

        Assert.That(calls, Has.Length.EqualTo(2));
        Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
    }

    [TestCase(
        "bool Target(System.ReadOnlySpan<char> s, out int i) => int.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.NumberFormatInfo.InvariantInfo, out i);"
    )]
    [TestCase(
        "bool Target(System.ReadOnlySpan<char> s, out long i) => long.TryParse(s, System.Globalization.NumberStyles.Integer, System.Globalization.NumberFormatInfo.InvariantInfo, out i);"
    )]
    public void ParsingInvariantNumbersForwardsTheOutput(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();

        Assert.That(calls, Has.Length.EqualTo(2));
        Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
    }

    [Test]
    public void ParsingTheNumericPrefixOfAPixelLengthForwardsTheOutput()
    {
        using var subject = TypedProgramSubject.Create(
            """
            bool Target(string value, out double pixels)
            {
                pixels = 0;
                return value.EndsWith("px", System.StringComparison.Ordinal)
                    && double.TryParse(System.MemoryExtensions.AsSpan(value, 0, value.Length - 2), System.Globalization.NumberStyles.Float,
                        System.Globalization.CultureInfo.InvariantCulture, out pixels);
            }
            """
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void ReadingTheLongLengthFormForwardsBothOutputs()
    {
        using var subject = TypedProgramSubject.Create(
            """
            bool Target(System.ReadOnlySpan<byte> input, out int length, out int bytesRead)
            {
                length = 0;
                bytesRead = 0;
                if (input.Length < 1) return false;
                var firstByte = input[0];
                switch (firstByte >> 6)
                {
                    case 0:
                        bytesRead = 1;
                        length = firstByte & 0x3F;
                        return true;
                    case 1 when input.Length > 1:
                        bytesRead = 2;
                        length = ((firstByte & 0x3F) << 8) | input[1];
                        return true;
                    case 2:
                        bytesRead = 5;
                        return System.Buffers.Binary.BinaryPrimitives.TryReadInt32BigEndian(input, out length);
                    default:
                        return false;
                }
            }
            """
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase(
        "bool Target(byte[] source, byte[] destination, out int count) => System.IO.Compression.BrotliEncoder.TryCompress(source, destination, out count);",
        true
    )]
    [TestCase(
        "bool Target(byte[] source, byte[] destination, out int count) => System.IO.Compression.BrotliEncoder.TryCompress(source, destination, out count, 4, 20);",
        true
    )]
    [TestCase(
        "System.Buffers.OperationStatus Target(ref System.IO.Compression.BrotliEncoder encoder, byte[] data, out int count) => encoder.Flush(data, out count);",
        true
    )]
    [TestCase(
        "System.Buffers.OperationStatus Target(System.IO.Compression.BrotliEncoder encoder, byte[] data, byte[] output, out int consumed, out int written) => encoder.Compress(data, output, out consumed, out written, true);",
        true
    )]
    [TestCase(
        "System.Buffers.OperationStatus Target(System.IO.Compression.BrotliEncoder encoder, byte[] data, byte[] output, out int count) => encoder.Compress(data, output, out count, out count, true);",
        true
    )]
    [TestCase(
        "System.Buffers.OperationStatus Target(System.IO.Compression.BrotliEncoder[] encoders, byte[] data, out int count) => encoders[0].Flush(data, out count);",
        true
    )]
    public void BrotliEncodersCheckTheReceiverAndOutputStorage(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [TestCase(
        "System.Buffers.OperationStatus Target(System.ReadOnlySpan<byte> input, System.Span<byte> output, out int consumed, out int written) => System.Buffers.Text.Base64.DecodeFromUtf8(input, output, out consumed, out written);",
        true
    )]
    [TestCase(
        "System.Buffers.OperationStatus Target(System.ReadOnlySpan<byte> input, System.Span<byte> output, out int count) => System.Buffers.Text.Base64.EncodeToUtf8(input, output, out count, out count);",
        true
    )]
    [TestCase(
        "System.Buffers.OperationStatus Target(System.Span<byte> buffer, int length, out int count) => System.Buffers.Text.Base64.EncodeToUtf8InPlace(buffer, length, out count);",
        true
    )]
    [TestCase(
        "System.Buffers.OperationStatus Target(System.Span<byte> buffer, out int count) => System.Buffers.Text.Base64.DecodeFromUtf8InPlace(buffer, out count);",
        true
    )]
    [TestCase("bool Target(System.ReadOnlySpan<char> input, out int count) => System.Buffers.Text.Base64.IsValid(input, out count);", true)]
    public void Base64UsesValidatedByteCountOutputs(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [TestCase(
        "bool Target(System.Span<byte> buffer, int value, out int count) => System.Buffers.Text.Utf8Formatter.TryFormat(value, buffer, out count);",
        true
    )]
    [TestCase(
        "bool Target(byte[] buffer, decimal value, out int count) => System.Buffers.Text.Utf8Formatter.TryFormat(value, buffer, out count);",
        true
    )]
    [TestCase(
        "bool Target(System.Span<byte> buffer, System.Guid value, out int count) => System.Buffers.Text.Utf8Formatter.TryFormat(value, buffer, out count, new System.Buffers.StandardFormat('D'));",
        true
    )]
    [TestCase(
        "int Target(byte[] buffer, long value) { try { return System.Buffers.Text.Utf8Formatter.TryFormat(value, buffer, out var count) ? count : 0; } catch { return -1; } }",
        true
    )]
    [TestCase(
        "bool Target(System.Span<byte> buffer, int[] sizes) => System.Buffers.Text.Utf8Formatter.TryFormat(7, buffer, out sizes[0]);",
        true
    )]
    public void Utf8FormattingRequiresSupportedOutputStorage(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [TestCase(
        "bool Target(System.Span<char> buffer, int written, System.IFormatProvider provider, out System.DateTime value) => System.DateTime.TryParse(buffer[..written], provider, System.Globalization.DateTimeStyles.None, out value);",
        true
    )]
    [TestCase(
        "bool Target(System.ReadOnlySpan<char> chars, string format, System.IFormatProvider provider, out System.DateTime value) => System.DateTime.TryParseExact(chars, format, provider, System.Globalization.DateTimeStyles.RoundtripKind, out value);",
        true
    )]
    [TestCase(
        "bool Target(System.Span<char> value, int length, string[] formats, out System.DateTime timestamp) => System.DateTime.TryParseExact(value[..length], formats, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out timestamp);",
        true
    )]
    [TestCase(
        "bool Target(System.ReadOnlySpan<char> chars, System.DateTime[] dates) { try { return System.DateTime.TryParse(chars, null, System.Globalization.DateTimeStyles.None, out dates[0]); } catch { return false; } }",
        true
    )]
    [TestCase("bool Target(System.ReadOnlySpan<char> chars, out System.DateTime date) => System.DateTime.TryParse(chars, out date);", true)]
    [TestCase(
        "bool Target(System.ReadOnlySpan<char> text, System.ReadOnlySpan<char> format, out System.DateOnly date) => System.DateOnly.TryParseExact(text, format, null, System.Globalization.DateTimeStyles.None, out date);",
        true
    )]
    [TestCase("bool Target(System.ReadOnlySpan<char> text, out System.DateOnly date) => System.DateOnly.TryParse(text, out date);", true)]
    [TestCase(
        "bool Target(System.ReadOnlySpan<char> text, System.DateOnly[] dates) { try { return System.DateOnly.TryParseExact(text, \"yyyy-MM-dd\", null, System.Globalization.DateTimeStyles.None, out dates[0]); } catch { return false; } }",
        true
    )]
    public void DateParsingUsesTheSameStorageRulesAcrossOverloads(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [TestCase(
        "void Target(System.Text.Encoder encoder, System.ReadOnlySpan<char> chars, System.Span<byte> bytes, bool flush, out bool done) => encoder.Convert(chars, bytes, flush, out _, out _, out done);",
        true
    )]
    [TestCase(
        "void Target(System.Text.Decoder decoder, System.ReadOnlySpan<byte> bytes, System.Span<char> chars, int[] counts) => decoder.Convert(bytes, chars, true, out counts[0], out _, out _);",
        true
    )]
    [TestCase(
        "void Target(System.Text.Decoder decoder, System.ReadOnlySpan<byte> bytes, System.Span<char> chars, out int count) => decoder.Convert(bytes, chars, true, out count, out count, out _);",
        true
    )]
    [TestCase(
        """
        void Target(System.Text.Encoder encoder, System.ReadOnlySpan<char> chars, System.Buffers.IBufferWriter<byte> writer,
            bool flush, out long bytesUsed, out bool completed)
        {
            long total = 0;
            do
            {
                int size = chars.Length <= 1024
                    ? encoder.GetByteCount(chars, flush)
                    : encoder.GetByteCount(chars.Slice(0, 1024), flush: false);
                var buffer = writer.GetSpan(size);
                encoder.Convert(chars, buffer, flush, out int consumed, out int written, out completed);
                chars = chars.Slice(consumed);
                writer.Advance(written);
                total += written;
            } while (!chars.IsEmpty);
            bytesUsed = total;
        }
        """,
        true
    )]
    [TestCase(
        """
        void Target(System.Text.Decoder decoder, System.ReadOnlySpan<byte> bytes, System.Buffers.IBufferWriter<char> writer,
            bool flush, out long charsUsed, out bool completed)
        {
            long total = 0;
            do
            {
                int size = bytes.Length <= 1024
                    ? decoder.GetCharCount(bytes, flush)
                    : decoder.GetCharCount(bytes.Slice(0, 1024), flush: false);
                var buffer = writer.GetSpan(size);
                decoder.Convert(bytes, buffer, flush, out int consumed, out int written, out completed);
                bytes = bytes.Slice(consumed);
                writer.Advance(written);
                total += written;
            } while (!bytes.IsEmpty);
            charsUsed = total;
        }
        """,
        true
    )]
    public void TextConversionUsesValidatedOutputStorage(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void ParsingAnOffsetFromUtf8ForwardsTheResultOnBothPaths()
    {
        using var subject = TypedProgramSubject.Create(
            """
            bool Target(System.ReadOnlySpan<byte> s, System.IFormatProvider provider, out System.DateTimeOffset value)
            {
                if (s.Length <= 128)
                {
                    System.Span<char> chars = stackalloc char[128];
                    var n = System.Text.Encoding.UTF8.GetChars(s, chars);
                    return System.DateTimeOffset.TryParse(chars.Slice(0, n), provider, System.Globalization.DateTimeStyles.RoundtripKind, out value);
                }
                return System.DateTimeOffset.TryParse(System.Text.Encoding.UTF8.GetString(s), provider, System.Globalization.DateTimeStyles.RoundtripKind, out value);
            }
            """
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase(
        "bool Target(System.DateTimeOffset value, System.Span<byte> bytes, out int count) => value.TryFormat(bytes, out count, \"yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz\", System.Globalization.CultureInfo.InvariantCulture);",
        true
    )]
    [TestCase(
        "bool Target(System.DateTime value, System.Span<char> chars, System.ReadOnlySpan<char> format, System.IFormatProvider provider, out int written) => value.TryFormat(chars, out written, format, provider);",
        true
    )]
    [TestCase("bool Target(System.DateTimeOffset value, System.Span<char> chars) => value.TryFormat(chars, out _);", true)]
    [TestCase("bool Target(System.DateTime value, System.Span<byte> bytes, int[] counts) => value.TryFormat(bytes, out counts[0]);", true)]
    [TestCase("bool Target(System.TimeSpan value, System.Span<char> chars, out int count) => value.TryFormat(chars, out count);", true)]
    [TestCase(
        """
        bool Target(System.DateTime value, int kind, System.Span<byte> bytes, out int bytesWritten)
        {
            var format = kind switch
            {
                0 => value.Kind == System.DateTimeKind.Utc
                    ? "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF'Z'"
                    : "yyyy-MM-dd'T'HH:mm:ss.FFFFFFFzzz",
                1 => "yyyy-MM-dd",
                2 => "HH:mm:ss.FFFFFFF",
                _ => "yyyy-MM-dd'T'HH:mm:ss.FFFFFFF"
            };
            return value.TryFormat(bytes, out bytesWritten, format, System.Globalization.CultureInfo.InvariantCulture);
        }
        """,
        true
    )]
    public void ReadonlyFormattingUsesTheSameStorageRulesAcrossTypes(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void ParsingTheDatePrefixChecksTheCutoffOnlyAfterSuccess()
    {
        using var subject = TypedProgramSubject.Create(
            """
            bool Target(string line, System.DateOnly cutoff)
            {
                var separator = line.IndexOf('\t', System.StringComparison.Ordinal);
                if (separator <= 0
                    || !System.DateOnly.TryParseExact(System.MemoryExtensions.AsSpan(line, 0, separator), "yyyy-MM-dd",
                        System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var date)
                    || date < cutoff)
                    return false;
                return true;
            }
            """
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase(
        "bool Target<T>(System.ReadOnlySpan<char> span, out T value) where T : struct, System.Enum => System.Enum.TryParse(span, out value);",
        true
    )]
    [TestCase(
        """
        bool Target<T>(System.ReadOnlySpan<byte> s, out T value) where T : struct, System.Enum
        {
            if (s.Length <= 128)
            {
                System.Span<char> chars = stackalloc char[128];
                var n = System.Text.Encoding.UTF8.GetChars(s, chars);
                return System.Enum.TryParse(chars.Slice(0, n), true, out value);
            }
            return System.Enum.TryParse(System.Text.Encoding.UTF8.GetString(s), true, out value);
        }
        """,
        true
    )]
    [TestCase(
        "bool Target<T>(System.ReadOnlySpan<char> span, out T value) where T : struct, System.Enum => System.Enum.TryParse(span, true, out value);",
        true
    )]
    [TestCase(
        "bool Target(System.ReadOnlySpan<char> span, out System.DayOfWeek value) => System.Enum.TryParse(span, true, out value);",
        true
    )]
    [TestCase(
        "bool Target<T>(System.ReadOnlySpan<char> span, out T value) where T : struct => System.Enum.TryParse(span, out value);",
        true
    )]
    [TestCase("bool Target(System.ReadOnlySpan<char> span, out int value) => System.Enum.TryParse(span, out value);", true)]
    [TestCase(
        "bool Target(System.ReadOnlySpan<char> span, System.DayOfWeek[] values) { try { return System.Enum.TryParse(span, out values[0]); } catch { return false; } }",
        true
    )]
    public void EnumParsingLeavesRuntimeTypeChecksOpaque(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [TestCase(
        "bool Target(System.ReadOnlySpan<char> payload, byte[] buffer, out int length) => System.Convert.TryFromBase64Chars(payload, buffer, out length);",
        true
    )]
    [TestCase(
        """
        int Target(System.ReadOnlySpan<char> payload)
        {
            byte[] buffer = null;
            try
            {
                buffer = System.Buffers.ArrayPool<byte>.Shared.Rent((payload.Length / 4 * 3) + 3);
                if (!System.Convert.TryFromBase64Chars(payload, buffer, out var length)) return 0;
                return length;
            }
            finally
            {
                if (buffer != null) System.Buffers.ArrayPool<byte>.Shared.Return(buffer);
            }
        }
        """,
        true
    )]
    [TestCase(
        "bool Target(string payload, System.Span<byte> buffer, out int length) => System.Convert.TryFromBase64String(payload, buffer, out length);",
        true
    )]
    [TestCase(
        "bool Target(System.ReadOnlySpan<char> payload, System.Span<byte> buffer) { try { return System.Convert.TryFromBase64Chars(payload, buffer, out _); } catch { return false; } }",
        true
    )]
    [TestCase(
        "bool Target(string payload, System.Span<byte> buffer, int[] lengths) => System.Convert.TryFromBase64String(payload, buffer, out lengths[0]);",
        true
    )]
    public void Base64ConversionsUseValidatedByteCountStorage(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [TestCase("System.DateTime Target(int y) => new System.DateTime(y, 1, 1);", true)]
    [TestCase("System.TimeSpan Target(long t) => new(t);", true)]
    [TestCase("System.Guid Target(string s) => new System.Guid(s);", true)]
    [TestCase("System.Collections.Generic.KeyValuePair<string, int> Target(string k, int v) => new(k, v);", true)]
    [TestCase("System.Threading.Tasks.ValueTask<int> Target(int x) { return new(x + 1); }", true)]
    [TestCase("System.Threading.Tasks.ValueTask Target(System.Threading.Tasks.Task t) => new System.Threading.Tasks.ValueTask(t);", true)]
    [TestCase("int Target(long t) { try { var span = new System.TimeSpan(t); return 1; } catch { return 2; } }", true)]
    [TestCase("System.ReadOnlySpan<int> Target(int[] a) => new System.ReadOnlySpan<int>(a);", true)]
    [TestCase("System.ReadOnlySpan<int> Target(int[] a) { return new(a); }", true)]
    [TestCase("System.Span<int> Target(int[] a) => new System.Span<int>(a, 0, 1);", true)]
    [TestCase("System.Span<int> Target(ref int x) => new System.Span<int>(ref x);", false)]
    [TestCase("System.ReadOnlySpan<int> Target(in int x) => new System.ReadOnlySpan<int>(in x);", false)]
    [TestCase("System.Collections.DictionaryEntry Target(string k) => new System.Collections.DictionaryEntry(k, k);", true)]
    public void FrameworkStructCreationsRunAsUnknownCalls(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
            var call = instructions.OfType<IrCallInstruction>().Single();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(instructions.OfType<IrAllocationInstruction>(), Is.Empty);
        }
    }

    [TestCase("Dv Target(double p) { return new Dv(p); }", true)]
    [TestCase("Dv Target(double p) => new(p);", true)]
    [TestCase("Pt Target(double p) { return new Pt(p); }", true)]
    [TestCase("Gen<string> Target(double p, string s) => new Gen<string>(p, s);", true)]
    [TestCase("Chain Target() => new Chain();", true)]
    [TestCase("Dv Target(double p) { var created = new Dv(p); return created; }", true)]
    [TestCase("Cfg Target(double p) => new Cfg(in p);", true)]
    [TestCase("Cfg Target(double p) => new Cfg(p);", true)]
    [TestCase("Cfg Target(double p) { try { return new Cfg(in p); } catch { return default; } }", true)]
    [TestCase("Cfg Target(double[] a) => new Cfg(in a[0]);", true)]
    [TestCase("Late Target(double p) => new Late(p);", false)]
    [TestCase("Pt Target(double p) => new Pt(p) { X = 1 };", false)]
    [TestCase("double Target(double p) => new Dv(p).V;", true)]
    [TestCase("double Target(double p) => new Pt(p).X;", true)]
    [TestCase("double Target(double p) => new Pt(p) { X = 1 }.X;", false)]
    [TestCase("double Target(double p) => new Cfg(in p).V;", true)]
    public void SourceStructConstructionsRunAsUnknownCalls(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            "public struct Pt { public double X; public Pt(double x) { X = x; } } "
                + "public readonly struct Dv { public double V { get; } public Dv(double v) { V = v; } } "
                + "public readonly struct Gen<T> { public double V { get; } public T Item { get; } public Gen(double v, T item) { V = v; Item = item; } } "
                + "public readonly struct Cfg { public double V { get; } public Cfg(in double v) { V = v; } } "
                + "public readonly struct Late { public static readonly System.DateTime Now = System.DateTime.Now; public double V { get; } public Late(double v) { V = v; } } "
                + "public readonly struct Chain { public double V { get; } public Chain(double v) { V = v; } public Chain() : this(1.0) { } }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
            var call = instructions.OfType<IrCallInstruction>().Single();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(instructions.OfType<IrAllocationInstruction>(), Is.Empty);
        }
    }

    [TestCase("class", "init { n = value; }", true)]
    [TestCase("class", "init => s = value > 0 ? \"a\" : null;", true)]
    [TestCase("struct", "init { n = value; }", false)]
    public async Task AnInitAccessorMayStoreItsReadOnlyFields(string kind, string accessor, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(kind);
        ArgumentNullException.ThrowIfNull(accessor);

        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public "
                + kind
                + " B { public readonly int n; public readonly string? s; public readonly double d; public int Value { "
                + accessor
                + " } }"
        );
        var lowered = await LowerMemberAsync(subject, "set_Value");

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [TestCase("get { Change(ref n); return n; }", "get_Value", true)]
    [TestCase("set { Change(ref n); }", "set_Value", true)]
    [TestCase("init { Change(ref n); }", "set_Value", true)]
    public async Task OrdinaryAccessorsMayPassTheirOwnFieldsByReference(string accessor, string name, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(accessor);
        ArgumentNullException.ThrowIfNull(name);

        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public class B { public int n; public int Value { " + accessor + " } static void Change(ref int x) { x++; } }"
        );
        var lowered = await LowerMemberAsync(subject, name);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(D d, ref int n) => d(ref n);", true)]
    [TestCase("int Target(D d, int n) => d(ref n);", true)]
    [TestCase("int Target(D d, int[] a) => d(ref a[0]);", false)]
    [TestCase("int Target(D d, int n) { try { return d(ref n); } catch { return n; } }", true)]
    [TestCase("int Target(Reader d, ref State state) => d(ref state);", true)]
    [TestCase("int Target(Reader d, scoped ref State state) => d(ref state);", false)]
    public void DelegateInvocationsRequireValidatedStorage(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            "public delegate int D(ref int n); " + "public ref struct State { } public delegate int Reader(ref State state);"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
        }
    }

    [TestCase("Read(xs)", true)]
    [TestCase("Read(1, 2)", true)]
    [TestCase("Read()", true)]
    public void AnExplicitParamsCollectionNeedsNoBuilder(string call, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(call);

        using var subject = TypedProgramSubject.Create(
            "int Target(System.Collections.Generic.List<int> xs) => "
                + call
                + "; static int Read(params System.Collections.Generic.List<int> values) => values.Count;",
            languageVersion: Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp13
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [TestCase("Read(1)", true)]
    [TestCase("Read(1, null)", true)]
    [TestCase("Read(1, new object())", true)]
    public void OnlyAnOmittedDynamicNullCanUseTheStaticCallRetry(string call, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(call);

        using var subject = TypedProgramSubject.Create("int Target() => " + call + "; static int Read(int n, dynamic state = null) => n;");
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [TestCase("Read(1)", "int[][]? grid = null", true)]
    [TestCase("Read(1)", "int[,]? grid = null", true)]
    [TestCase("Read(1)", "double[][,]? grid = null", true)]
    [TestCase("Read(1)", "int[][]? grid = null, int[,]? other = null", true)]
    [TestCase("Read(1, null)", "int[][]? grid = null", true)]
    [TestCase("Read(1, grid: null)", "int[][]? grid = null", true)]
    [TestCase("Read(1, new int[0][])", "int[][]? grid = null", true)]
    [TestCase("Read(1, null)", "double[][,]? grid = null", true)]
    [TestCase("Read(1, new int[0, 0])", "int[,]? grid = null", true)]
    [TestCase("Read(1, new int[0, 0, 0])", "int[,,]? grid = null", true)]
    [TestCase("Read(1, new System.Guid[0, 0, 0])", "System.Guid[,,]? grid = null", true)]
    [TestCase("Read(1, default)", "int[][]? grid = null", true)]
    [TestCase("Read(1, default)", "double[][,]? grid = null", true)]
    [TestCase("Read(1, count: 2)", "int[][]? grid = null, int count = 0", true)]
    [TestCase("Read(1, null)", "int[][]? grid", true)]
    [TestCase("Read(1)", "int[]? grid = null", true)]
    public void OnlyAnOmittedNullArrayOutsideTheValueDomainCanUseTheStaticCallRetry(string call, string optional, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(optional);

        using var subject = TypedProgramSubject.Create("int Target() => " + call + "; static int Read(int n, " + optional + ") => n;");
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void AnOmittedNullArrayOutsideTheValueDomainRunsAsAnUnknownCall()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int[] a) { a[0] = 1; var r = Read(a[0]); return r + a[0]; } "
                + "static int Read(int n, double" + string.Concat(Enumerable.Repeat("[]", IrTypeInfo.MaximumDepth)) + "? grid = null) { return n; }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var opaque = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, opaque.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, opaque.Operation), Is.False);
    }

    [Test]
    public void AReadOnlyReferenceResultCanBeCopied()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int n) { var value = Read(ref n); return value; } " + "static ref readonly int Read(ref int n) => ref n;"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("int copy = Read(ref n); return copy;", true)]
    [TestCase("var copy = Read(ref n); return n;", true)]
    [TestCase("var snapshot = new[] { Read(ref n) }; return snapshot.Length;", true)]
    [TestCase("int total = 0; total += Read(ref n); return total;", true)]
    [TestCase("Read(ref n) = 1; return n;", false)]
    [TestCase("Read(ref n) += 1; return n;", false)]
    [TestCase("Read(ref n)++; return n;", false)]
    [TestCase("Send(ref Read(ref n)); return n;", false)]
    [TestCase("return Read(ref n);", true)]
    public void AReferenceReturnRequiresAnImmediateCopy(string body, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create(
            "int Target(int n) { " + body + " } static ref int Read(ref int value) => ref value; static void Send(ref int n) { }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var opaque = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, opaque.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, opaque.Operation), Is.False);
        }
    }

    [TestCase("int Target(ref State state, int n) { Write(ref state, in n); return n; }", true)]
    [TestCase("int Target(ref State state, in int n) { Write(ref state, in n); return n; }", true)]
    [TestCase("int Target(ref State state, System.ArraySegment<int> a) { Copy(ref state, in a); return 1; }", true)]
    [TestCase("int Target(scoped ref State state, int n) { Write(ref state, in n); return n; }", false)]
    [TestCase("int Target(ref State state, int n) { try { Write(ref state, in n); } catch { } return n; }", false)]
    public void MixedReferenceArgumentsMustHaveSeparateValidatedStorage(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member
                + " static void Write(ref State state, in int value) { state.Value = value; } "
                + "static void Copy<T>(ref State state, in System.ArraySegment<T> data) { state.Value = data.Count; }",
            "public ref struct State { public ref int Value; }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
        }
    }

    [TestCase("int Target(S s) => Read(in s); static int Read(in S s) => s.N;")]
    [TestCase("int Target(S s) => Read(s); static int Read<T>(in T s) => 0;")]
    public void AReadOnlySourceMethodExpandsWithoutRetry(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, "public struct S { public int N; }");
        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
    }

    [TestCase("int Target(I s, int n) { try { return s.Read(in n); } catch { return n; } }")]
    [TestCase("int Target(I s, int n) => s.Read(in n);")]
    [TestCase("int Target(I s, int n) => s.Read(n + 1);")]
    [TestCase("int Target(I s, in int n) => s.Read(in n);")]
    [TestCase("int Target(B s, int n) => s.Read(in n);")]
    public void ReadOnlySourceRetryKeepsAllEffects(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            "public interface I { int Read(in int n); } public struct S { public int N; } "
                + "public class B { public virtual int Read(in int n) => n; }"
        );
        FrontendProgramLoweringResult Lower(bool retry)
        {
            var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
            {
                AdmitsUnknownInitializerCalls = retry,
                AdmitsReferenceParameters = true,
            };
            return RoslynProgramLowering.LowerCandidate(
                subject.Graph,
                context,
                static frame => frame.HasScalarSignature,
                null,
                TestContext.CurrentContext.CancellationToken,
                opaqueCalls: true
            );
        }

        Assert.That(Lower(false).IsExact, Is.False);

        var lowered = Lower(true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
    }

    [TestCase("int Target(I s, int[] a) => s.Read(in a[0]);")]
    [TestCase("int Target(I s, int n) => s.Change(ref n, in n);")]
    [TestCase("int Target(I s, int n) => s.Change(ref n, in f); static int f;")]
    [TestCase("int Target(I s, int n) => s.Change(ref f, in n); static int f;")]
    [TestCase("int Target(I s, int n, int m) => s.Change(ref n, in m);")]
    [TestCase("int Target(I s, System.Span<int> a) => s.Use(in a);")]
    [TestCase("int Target(I s, in int n) => s.Two(in n, in n);")]
    public void ReadOnlySourceRetryRequiresIsolatedArguments(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            "public interface I { int Read(in int n); "
                + "int Change(ref int x, in int y); int Use(in System.Span<int> a); int Two(in int a, in int b); }"
        );

        Assert.That(LowerClaim(subject).IsExact, Is.False);
    }

    [TestCase("int Target(I<int> s, ref int n) { s.Read(ref n, out var m); return m; }")]
    [TestCase("int Target(I<int> s, int n) { s.Read(outValue: out _, value: ref n); return n; }")]
    [TestCase("int Target(I<int> s, out int n) { s.Get(out n); return n; }")]
    [TestCase("int Target(B b, int n) { b.Change(ref n); return n; }")]
    public void UnresolvedDispatchForgetsWritableStorageOnlyOnTheVerifierRetry(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            "public interface I<T> { void Read(ref T value, out T outValue); void Get(out T value); } "
                + "public class B { public virtual void Change(ref int x) { x = 0; } }"
        );

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
    }

    [TestCase("int[] Target() => Empty<int>(); static T[] Empty<T>() => System.Array.Empty<T>();")]
    [TestCase("System.ReadOnlySpan<int> Target() => View(1); static System.ReadOnlySpan<T> View<T>(T n) => default;")]
    [TestCase("int Target(int[] a) => Read(a); static ref T Read<T>(T[] a) => ref a[0];")]
    public void UnknownCallsUseTheConstructedResultType(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.IsOpaqueCall(subject.Factory, call.Operation), Is.True);
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
        Assert.That(subject.Factory.GetMemberInfo(call.Member).ReturnType, Is.EqualTo(subject.Context.Type(subject.Context.Target.ReturnType)));
    }

    [TestCase("System.Span<int> Target(ref int x) => View(ref x); static System.Span<T> View<T>(ref T x) => new System.Span<T>(ref x);")]
    [TestCase("System.Span<int> Target(System.Span<int> x) => View(x); static System.Span<T> View<T>(System.Span<T> x) => x;")]
    [TestCase("int Target(int[] a) { Read(a) = 1; return a[0]; } static ref T Read<T>(T[] a) => ref a[0];")]
    public void UnknownResultDoesNotPermitEscapingReferences(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);

        Assert.That(LowerClaim(subject).IsExact, Is.False);
    }

    [Test]
    public void AConstructedValueTaskArgumentPreservesTheGetterEffects()
    {
        using var subject = TypedProgramSubject.Create(
            "bool Target(System.Threading.Tasks.ValueTask<int> t) => Ready(t); "
                + "static bool Ready<T>(System.Threading.Tasks.ValueTask<T> t) => t.IsCompleted;"
        );
        foreach (var lowered in new[] { subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true), LowerClaim(subject) })
        {
            Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
            var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
            Assert.That(subject.Factory.GetOperationInfo(call.Operation).SourceSpan?.Start,
                Is.EqualTo(subject.Source.IndexOf("t.IsCompleted", StringComparison.Ordinal)));
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        }
    }

    [TestCase("int Target(string[] a) => Read(a); static int Read<T>(T[] a) => a.Length;")]
    [TestCase(
        "int Target(System.ArraySegment<byte> s) { Copy(s, out var n); return n; } static void Copy<T>(System.ArraySegment<T> s, out int n) { n = s.Count; }"
    )]
    [TestCase("int Target(ref System.ArraySegment<byte> s) => Read(ref s); static int Read<T>(ref System.ArraySegment<T> s) => s.Count;")]
    public void ContractFreeCallsCanKeepConstructedArgumentTypes(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
    }

    [TestCase(
        "int Target(out System.ArraySegment<byte> s) { Read(out s); return 0; } static void Read<T>(out System.ArraySegment<T> s) { s = default; }"
    )]
    [TestCase("int Target(ref string[] a) => Read(ref a); static int Read<T>(ref T[] a) => a.Length;")]
    public void ConstructedArgumentRetryDoesNotBridgeWritableStorage(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);

        Assert.That(LowerClaim(subject).IsExact, Is.False);
    }

    [Test]
    public void ImplementedPartialMethodUsesTheVerifierRetry()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int n) => P.Generate(n);",
            "public static partial class P { public static partial int Generate(int x); public static partial int Generate(int x) => x; }"
        );

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("int Target(ref State<int> s) => Read(ref s);", true)]
    [TestCase("int Target(scoped ref State<int> s) => Read(ref s);", false)]
    [TestCase("int Target(ref State<int> s) { var copy = s; return Read(ref copy); }", false)]
    [TestCase("int Target(State<int> s) => Read(ref s);", false)]
    [TestCase("int Target(ref State<int> s) { try { return Read(ref s); } catch { return 0; } }", true)]
    public void ForwardingAConstructedRefStructRequiresCallerStorage(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member + " static int Read<T>(ref State<T> state) => state.N;",
            "public ref struct State<T> { public int N; }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
        }
    }

    [TestCase("int Target(I s, ref State state) => s.Read(ref state);")]
    [TestCase("int Target(ref State state) => Read(ref state);")]
    [TestCase("int Target(System.Span<byte> s) { Write(s, out var n); return n; }")]
    [TestCase("int Target(I s, ref State state) { try { return s.Read(ref state); } catch { return 1; } }")]
    public void ForwardedRefLikeInputsRunWithUnknownEffectsAfterExpansionFails(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member
                + " static int Read(ref State state) => state.Value++; static void Write(System.Span<byte> s, out int n) { n = s[0]; decimal? z = 2m; z++; }",
            "public ref struct State { public int Value; } public interface I { int Read(ref State state); }"
        );

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
    }

    [TestCase("Buffer b", "b.View", "readonly", true)]
    [TestCase("System.ReadOnlyMemory<int> b", "b.Span", "readonly", true)]
    [TestCase("Buffer b", "copy.View", "readonly", false)]
    [TestCase("ref Buffer b", "b.View", "readonly", false)]
    [TestCase("Buffer b", "b.View", "", false)]
    [TestCase("Buffer b", "b.View", "[System.Diagnostics.CodeAnalysis.UnscopedRef] readonly", false)]
    public void OnlyReadonlySpanGettersOfRootInputsCanForwardStorage(string parameter, string argument, string modifier, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(argument);
        ArgumentNullException.ThrowIfNull(modifier);

        using var subject = TypedProgramSubject.Create(
            "int Target(I s, " + parameter + ") { int x = 0; var copy = b; s.Write(" + argument + ", ref x); return x; }",
            "public struct Buffer { public System.DateTime Created; public int[] Data; "
                + modifier
                + " public System.ReadOnlySpan<int> View => Data; } "
                + "public interface I { void Write(System.ReadOnlySpan<int> s, ref int n); }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
            Assert.That(calls, Has.Length.EqualTo(2));
            Assert.That(
                calls.All(call =>
                    IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All
                    && !IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation)
                ),
                Is.True
            );
        }
    }

    [Test]
    public void AnAttributeOnTheGetterCanLeaveTheReceiverScoped()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(I s, Buffer b) { int x = 0; s.Write(b.View, ref x); return x; }",
            "public struct Buffer { public System.DateTime Created; public int[] Data; "
                + "public readonly System.ReadOnlySpan<int> View { [System.Diagnostics.DebuggerStepThrough] get => Data; } } "
                + "public interface I { void Write(System.ReadOnlySpan<int> s, ref int n); }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target<T>(TryRead<T> r, out Item<T> x) => r.Read(out x);")]
    public void AConstructedOutputCanStayInCallerStorage(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            "public class Item<T> { } " + "public class TryRead<T> { public int Read(out Item<T> item) { item = null; return 1; } }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
    }

    [TestCase("n.Size")]
    [TestCase("n.Length()")]
    public void ExtensionMembersStillExpandWhenTheirBodiesAreSupported(string expression)
    {
        ArgumentNullException.ThrowIfNull(expression);

        using var subject = TypedProgramSubject.Create(
            "int Target(Node n) => " + expression + ";",
            "public class Node { } public static class E { " + "extension(Node node) { public int Size => 7; public int Length() => 7; } }",
            languageVersion: Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
    }

    [Test]
    public void AStaticExtensionDoesNotUseTheReceiverRetry()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() { Node.Read(out var x); return x; }",
            "public class Node { } public static class E { static int N = System.Environment.TickCount; "
                + "extension(Node) { public static void Read(out int x) { x = N; } } }",
            languageVersion: Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview
        );

        Assert.That(LowerClaim(subject).IsExact, Is.False);
    }

    [Test]
    public void AGenericExtensionBlockCanSupplyAnOutput()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(I a, string key) { a.Read<int>(key, out var value); return value; }",
            "public interface I { } public static class E { "
                + "extension(I item) { public void Read<T>(string key, out T value) { value = default; var a = __makeref(value); } } }",
            languageVersion: Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();

        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("Node n", "Node", "", true)]
    [TestCase("I n", "I", "", true)]
    [TestCase("int n", "int", "", true)]
    [TestCase("int n", "ref int", "", false)]
    [TestCase("Node n", "Node", "static int N = System.Environment.TickCount;", false)]
    public void ExtensionBlocksNeedAByValueReceiverAndAnAdmittedClass(string parameter, string receiver, string initializer, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(receiver);
        ArgumentNullException.ThrowIfNull(initializer);

        using var subject = TypedProgramSubject.Create(
            "int Target(" + parameter + ") { n.Read(out var x); return x; }",
            "public class Node { } public interface I { } public static class E { "
                + initializer
                + " extension("
                + receiver
                + " item) { public void Read(out int x) { x = new { Value = 1 }.Value; } } }",
            languageVersion: Microsoft.CodeAnalysis.CSharp.LanguageVersion.Preview
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
        }
    }

    [TestCase("int Target(Node[] a, int i) { Write(ref a[i]); return i; }", true)]
    [TestCase("int Target(I[] a) { Set(ref a[0]); return 1; } static void Set(ref I s) { s = null; }", true)]
    [TestCase("int Target(Node n) { Write(ref n.Next); return 1; }", true)]
    [TestCase("int Target(Node[] a) { try { Write(ref a[0]); } catch { return 0; } return 1; }", true)]
    [TestCase("int Target(Node[] a) { int k = 0; Write(ref a[__refvalue(__makeref(k), int)]); return 1; }", false)]
    [TestCase("int Target(I s, Node[] a) { s.Write(ref a[0]); return 1; }", false)]
    [TestCase("int Target(I s, Node n) { s.Write(ref n.Next); return 1; }", false)]
    [TestCase("int Target(Node n) { Write(ref n.Shared); return 1; }", false)]
    public void AHeapAddressRequiresAResolvedCallAndValidatedStorage(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member + " static void Write(ref Node value) { value = null; }",
            "public class Node { public Node Next; public volatile Node Shared; } public interface I { void Write(ref Node n); }"
        );
        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(IrOpaqueCallSite.IsInductiveRootCall(subject.Factory, call.Operation), Is.False);
        }
    }

    [TestCase("System.Span<int> a", "a", true)]
    [TestCase("System.Span<int> a", "a.Slice(1)", true)]
    [TestCase("System.Span<int> a", "a.Slice(1).Slice(0, 2)", true)]
    [TestCase("System.Span<int> a", "a[1..].Slice(0, 2)", true)]
    [TestCase("System.Span<int> a", "local", false)]
    [TestCase("System.Span<int> a", "local.Slice(1).Slice(0)", false)]
    [TestCase("scoped System.Span<int> a", "a", false)]
    [TestCase("scoped System.Span<int> a", "a.Slice(1).Slice(0)", false)]
    public void ByValueSpanArgumentsRequireCallerLifetime(string parameter, string value, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(value);

        using var subject = TypedProgramSubject.Create(
            "int Target("
                + parameter
                + ") { var local = a; return Get("
                + value
                + ").Length; } "
                + "static T[] Get<T>(System.Span<T> data) => data.ToArray();"
        );

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Last();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        }
    }

    [TestCase("System.ReadOnlySpan<int>", "data.Slice(1)", true)]
    [TestCase("System.Span<int>", "data.Slice(1, 2)", true)]
    [TestCase("System.ReadOnlySpan<int>", "data.Slice(1)[..2]", true)]
    [TestCase("scoped System.ReadOnlySpan<int>", "data.Slice(1)", false)]
    [TestCase("scoped System.ReadOnlySpan<int>", "data.Slice(1)[..2]", false)]
    [TestCase("System.Span<int>", "copy.Slice(1)", false)]
    [TestCase("System.Span<int>", "copy.Slice(1)[..2]", false)]
    public void OnlySlicesOfCallerSpansCanCarryReferences(string parameter, string argument, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(parameter);
        ArgumentNullException.ThrowIfNull(argument);

        using var subject = TypedProgramSubject.Create(
            "int Target(I s, " + parameter + " data) { int x = 0; var copy = data; s.Write(" + argument + ", ref x); return x; }",
            "public interface I { void Write(System.Span<int> s, ref int n); void Write(System.ReadOnlySpan<int> s, ref int n); }"
        );

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void ImplicitReadonlyViewsOfNestedSlicesKeepTheCallerLifetime()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(I sink, System.Span<int> data) { int n = 0; sink.Write(data.Slice(1).Slice(0, 2), ref n); return n; }",
            "public interface I { void Write(System.ReadOnlySpan<int> bytes, ref int n); }"
        );

        var lowered = LowerClaim(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Last();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("int Target(I s, scoped ref State state) => s.Read(ref state);")]
    [TestCase("int Target(I s, State state) => s.Read(ref state);")]
    [TestCase("int Target(I s, ref State state) { State copy = state; return s.Read(ref copy); }")]
    [TestCase("int Target(I s, scoped System.Span<byte> data) { int n = 0; s.Write(data, ref n); return n; }")]
    public void RefLikeRetryRequiresCallerLifetimeAndSafeStorage(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            "public ref struct State { } public interface I { int Read(ref State state); void Write(System.Span<byte> s, ref int n); }"
        );

        Assert.That(LowerClaim(subject).IsExact, Is.False);
    }

    [TestCase("int Target(I s, int n) { s.Read(ref n, out n); return n; }")]
    [TestCase("int Target(I s, int[] a) { s.Read(ref a[0], out _); return 1; }")]
    [TestCase("int Target(I s, System.Span<int> a) { s.Move(ref a); return 1; }")]
    [TestCase("int Target(I s, int n) { s.Copy(in n, out _); return n; }")]
    [TestCase("int Target(B b, int n) { b.Change(ref n); return n; }")]
    public void DispatchStillRequiresSafeStorageAndInitialization(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member,
            "public interface I { void Read(ref int n, out int m); void Move(ref System.Span<int> a); void Copy(in int n, out int m); } "
                + "public class B { static int N = System.Environment.TickCount; public virtual void Change(ref int x) { x = N; } }"
        );

        Assert.That(LowerClaim(subject).IsExact, Is.False);
    }

    [TestCase("", true)]
    [TestCase("readonly", false)]
    public async Task InstanceInitializerPreservesUnorderedReceiverRead(string modifier, bool approximate)
    {
        ArgumentNullException.ThrowIfNull(modifier);

        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public class Reader { static int value = System.Console.Read(); public int Read() => value; } "
                + "public class B { private " + modifier + " Reader reader; public int Run() => reader.Read(); }"
        );
        var result = await LowerMemberAsync(subject);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        Assert.That(result.HasUncheckedStaticInitializer, Is.True);
        Assert.That(result.SourceInitializationEffectsComplete, Is.False);
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var initializer = instructions.OfType<IrCallInstruction>().Single();
        var receiver = subject.Source.IndexOf("reader.Read()", StringComparison.Ordinal);
        Assert.That(instructions.OfType<IrHavocInstruction>().Any(read =>
            subject.Factory.GetOperationInfo(read.Operation).SourceSpan is { Length: 6 } span &&
            span.Start == receiver && read.Id.Value > initializer.Id.Value), Is.EqualTo(approximate));
    }

    [TestCase("private Reader reader { get; set; }", "reader.Reset();", true, true)]
    [TestCase("private Reader reader { get; }", "reader.Reset();", true, false)]
    [TestCase("private Reader reader;", "reader.Reset();", true, true)]
    [TestCase("private readonly Reader reader;", "reader.Reset();", true, false)]
    [TestCase("private Reader reader { get; set; }", "reader.Reset(n);", true, true)]
    [TestCase("private Reader reader { get; set; }", "reader.Reset(values[0]);", false, false)]
    [TestCase("private Reader reader { get; set; }", "_ = values[0]; reader.Reset();", false, false)]
    [TestCase("private Reader reader { get; set; }", "try { reader.Reset(); } catch { }", false, false)]
    [TestCase("private Reader reader { get; set; }", "if (n > 0) reader.Reset();", false, false)]
    [TestCase("private Reader reader { get { System.Console.WriteLine(); return null; } }", "reader.Reset();", false, false)]
    [TestCase("private volatile Reader reader;", "reader.Reset();", false, false)]
    [TestCase("private Reader reader { get; set; }", "other.reader.Reset();", false, false)]
    [TestCase("private Reader reader { get; set; }", "reader.Plain();", true, false)]
    public async Task LeadingInstanceCallsPreserveReceiverOrder(string receiver, string statement, bool admitted, bool approximate)
    {
        ArgumentNullException.ThrowIfNull(receiver);
        ArgumentNullException.ThrowIfNull(statement);
        using var subject = TypedProgramSubject.Create(
            "int Target() => 0;",
            "public class Reader { static int value = System.Console.Read(); "
                + "public void Reset(int n = 0) { System.Console.WriteLine(n); _ = value; } public void Plain() { } } "
                + "public class B { " + receiver + " public int Run(B other, int n, int[] values) { " + statement + " return 1; } }"
        );
        var lowered = await LowerMemberAsync(subject);
        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (!admitted)
        {
            return;
        }
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var start = subject.Source.IndexOf(statement, StringComparison.Ordinal);
        var unordered = instructions.OfType<IrHavocInstruction>().Where(read =>
            subject.Factory.GetOperationInfo(read.Operation).SourceSpan is { Length: 6 } span && span.Start == start).ToArray();
        Assert.That(unordered, Has.Length.EqualTo(approximate ? 1 : 0));
        if (statement != "reader.Plain();")
        {
            Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
            var call = instructions.OfType<IrCallInstruction>().Single();
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            if (approximate)
            {
                Assert.That(unordered[0].Id.Value, Is.LessThan(call.Id.Value));
            }
        }
    }

    private static async Task<FrontendProgramLoweringResult> LowerMemberAsync(
        TypedProgramSubject subject,
        string name = "Run",
        Func<TotalLoweringContext, bool>? admission = null
    )
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(name);
        var method = subject
            .Compilation.GetTypeByMetadataName("B")!
            .GetMembers(name)
            .OfType<Microsoft.CodeAnalysis.IMethodSymbol>()
            .Single();
        var declaration = await method.DeclaringSyntaxReferences.Single().GetSyntaxAsync(TestContext.CurrentContext.CancellationToken);
        var model = subject.Compilation.GetSemanticModel(declaration.SyntaxTree);
        var graph = SourceBodyGraphs.CreateGraph(declaration, method, model, default)!;
        var context = new TotalLoweringContext(subject.Factory, method) { AdmitsUnknownInitializerCalls = true };
        context.ModelReceiver();
        return RoslynProgramLowering.LowerCandidate(
            graph,
            context,
            admission ?? (static frame => frame.HasScalarSignature),
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
    }

    private static FrontendProgramLoweringResult LowerClaim(TypedProgramSubject subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        return RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
    }

    [TestCase("int Target(int x) { return Recurse(x); } static int Recurse(int value) { return Recurse(value); }")]
    [TestCase(
        "int Target(int x) { return A(x); } static int A(int value) { return B(value); } static int B(int value) { return A(value); }"
    )]
    [TestCase(
        "int Target(int x) { return External.Add(x); }",
        "static class External { static External() { System.Console.WriteLine(); } public static int Add(int x) => x + 1; }"
    )]
    [TestCase(
        "int Target(int x) { return External.Add(x); }",
        "static class External { static int state = System.Environment.TickCount; public static int Add(int x) => x + 1; }"
    )]
    [TestCase("int Target(int x) { return System.Math.Abs(x); }")]
    public void UnsupportedSourceCallShapesClose(string members, string additionalSource = "")
    {
        ArgumentNullException.ThrowIfNull(additionalSource);
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members, additionalSource);

        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }

    [TestCase("int Target(int x) { return First(x); } static int First(params int[] value) => value[0];", 5, 5)]
    [TestCase(
        "int Target(int x) { var i = x; return Join(i++, i++, i); } static int Join(int a, params int[] rest) => a * 100 + rest[0] * 10 + rest[1];",
        3,
        345
    )]
    [TestCase(
        "int Target(int x) { var i = x; return Join(rest: i++, a: i); } static int Join(int a, params int[] rest) => a * 10 + rest[0];",
        3,
        43
    )]
    public void ParamsElementsReplayLikeTheRuntime(string members, int input, int expected)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.Invoke([input]), Is.EqualTo(expected));

        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var replay = subject.Execute(lowered, [input]);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
    }

    [Test]
    public async Task NestedFramesShareOneConstructionLimitAndCancellation()
    {
        var steps = string.Concat(Enumerable.Repeat("value++; ", 240));
        for (var frame = 0; frame < 2; frame++)
        {
            using var individual = TypedProgramSubject.Create(
                "int Target(int x) { return Single(x); } static int Single(int value) { " + steps + "return value; }"
            );
            Assert.That(individual.LowerSourceCalls().IsExact, Is.True, "Each individual frame fits the construction cap.");
        }
        var members = new System.Text.StringBuilder("int Target(int x) { return A(x); } static int A(int value) { ");
        for (var index = 0; index < 240; index++)
        {
            members.Append("value++; ");
        }
        members.Append("return B(value); } static int B(int value) { ");
        for (var index = 0; index < 240; index++)
        {
            members.Append("value++; ");
        }
        members.Append("return value; }");
        using var subject = TypedProgramSubject.Create(members.ToString());

        Assert.That(subject.Invoke([0]), Is.EqualTo(480));
        Assert.That(subject.LowerSourceCallsOnce().IsExact, Is.False, "Expansion work is shared, not reset for each frame.");

        using var canceled = new CancellationTokenSource();
        await canceled.CancelAsync();

        Assert.Throws<OperationCanceledException>((Action)(() => subject.LowerSourceCalls(canceled.Token)));
    }

    [Test]
    public void RepeatedSourceCallsReuseEligibilityWithinSharedLimit()
    {
        var members = new System.Text.StringBuilder("int Target(int x) { ");
        for (var index = 0; index < 32; index++)
        {
            members.Append("x = Increment(x); ");
        }
        members.Append("return x; } static int Increment(int value) => value + 1;");
        for (var index = 0; index < 64; index++)
        {
            members.Append(" static int Padding");
            members.Append(index);
            members.Append("() => 0;");
        }
        using var subject = TypedProgramSubject.Create(members.ToString());

        Assert.That(subject.Invoke([3]), Is.EqualTo(35));

        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True);
        Assert.That(lowering.ConstructionLimitExceeded, Is.False);

        var execution = subject.Execute(lowering, [3]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(35)));
    }

    [TestCase(0, 1)]
    [TestCase(1, 3)]
    public void OrdinaryConditionalVoidReturnEvaluatesItsGuardBeforeLeaving(int input, int current)
    {
        using var subject = TypedProgramSubject.Create("void Target(int x) { if (x++ == 0) return; x++; }");

        Assert.That(subject.Invoke([input]), Is.Null);

        var lowering = subject.Lower();

        Assert.That(lowering.IsExact, Is.True);

        var execution = subject.Execute(lowering, [input]);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(
            execution.GetCurrentValue(subject.Context.Parameters[0].Current)!.IntegerNumericValue,
            Is.EqualTo(new System.Numerics.BigInteger(current))
        );
    }
}
