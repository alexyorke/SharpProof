using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class CapturedPrimaryParameterLoweringTests
{
    private const string Dependencies = " public sealed class Dep { public int Value; public int Twice() { return Value * 2; } }";

    [TestCase(
        "int Target(Box box) { return box.Read(); } public sealed class Box(Dep dep) { public int Read() { return dep.Value; } }"
            + Dependencies
    )]
    [TestCase(
        "int Target(Box box) { return box.Read(); } public sealed class Box(Dep dep) { public int Read() => dep.Value; }" + Dependencies
    )]
    [TestCase(
        "int Target(Box box) { return box.Read(); } public sealed class Box(Dep dep) { public int Read() => dep.Twice(); }" + Dependencies
    )]
    [TestCase(
        "int Target(Box box) { return box.Read(); } public sealed class Box(Dep dep) { public int Read() { return dep == null ? 1 : 2; } }"
            + Dependencies
    )]
    [TestCase(
        "int Target(Box box) { return box.Read(); } public sealed class Box(Dep dep) { public int Read() { if (dep is null) { throw new System.ArgumentNullException(nameof(dep)); } return dep.Value; } }"
            + Dependencies
    )]
    [TestCase(
        "int Target(Box box) { return box.Read(); } public sealed class Box(Dep dep) { public int Read() { return Use(dep); } static int Use(Dep d) { return d.Value; } }"
            + Dependencies
    )]
    [TestCase(
        "int Target(Box box, int x) { return box.Read(x); } public sealed class Box(int limit) { public int Read(int x) { return x < limit ? x : limit; } }"
    )]
    [TestCase(
        "bool Target(Box box) { return box.Read(); } public sealed class Box(bool enabled) { public bool Read() { return !enabled; } }"
    )]
    [TestCase(
        "int Target(Box box) { return box.Read(); } public sealed class Box(string name) { public int Read() { return name.Length; } }"
    )]
    [TestCase(
        "int Target(Box box) { return box.Read(); } public sealed class Box(Dep dep, int limit) { public int Read() { var d = dep; return d.Value + limit; } }"
            + Dependencies
    )]
    [TestCase("int Target(Box box) => box.Read(); public sealed class Box(int? limit) { public int Read() => limit ?? 0; }")]
    [TestCase("int Target(Box box) => box.Read(); public sealed class Box(int? limit) { public int Read() => limit.GetValueOrDefault(); }")]
    [TestCase("int Target(Box box) => box.Read(); public sealed class Box(byte[] bytes) { public int Read() => bytes.Length; }")]
    [TestCase("double Target(Box box) => box.Read(); public sealed class Box(double factor) { public double Read() => factor; }")]
    [TestCase("float Target(Box box) => box.Read(); public sealed class Box(float factor) { public float Read() => factor; }")]
    [TestCase("decimal Target(Box box) => box.Read(); public sealed class Box(decimal factor) { public decimal Read() => factor; }")]
    [TestCase(
        "int Target(Box box) => box.Read(); public sealed class Box(string[] names) { public int Read() => names == null ? 0 : names.Length; }"
    )]
    [TestCase("int Target(Box box) { return box.Read(); } public sealed class Box(int limit) { public int Read() { return limit; } }")]
    [TestCase(
        "int Target(Box box) { return box.Read(); } public sealed class Box(int limit) { public int Read() { var copy = limit; return copy + 1; } }"
    )]
    [TestCase(
        "int Target(Box box) { return box.Read(); } public sealed class Box(int limit) { public int Read() { int copy = limit; return copy; } }"
    )]
    [TestCase(
        "int Target(Box box) { return box.Read(1); } public sealed class Box(int limit) { public int Read(int x) { return x > 0 ? limit : x; } }"
    )]
    [TestCase(
        "bool Target(Box box) { return box.Has(); } public sealed class Box(System.Func<int> source) { public bool Has() { return source != null; } }"
    )]
    public void ReadOfACapturedPrimaryConstructorParameterLowersExactly(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToImmutableArray();

        Assert.That(instructions.OfType<IrHavocInstruction>().Any(havoc => havoc.Origin == IrHavocOrigin.Approximation), Is.True);
        Assert.That(instructions.OfType<IrAssumeInstruction>(), Is.Empty);
    }

    [TestCase(
        "int Target(Box<int> box) { return box.Read(); } public sealed class Box<T>(Dep dep, T value) { public int Read() { return dep.Value; } }"
            + Dependencies
    )]
    [TestCase("int Target(Box<int> box) => box.Read(); public sealed class Box<T>(T value) { public T Read() => value; }")]
    [TestCase("string Target(Box<string> box) => box.Read(); public sealed class Box<T>(T value) { public T Read() => value; }")]
    [TestCase("T Target<T>(Box<T> box) => box.Read(); public sealed class Box<T>(T value) { public T Read() => value; }")]
    [TestCase(
        "int Target(Box box) { return box.Read; } public sealed class Box(Dep dep) { public int Read { get { return dep.Value; } } }"
            + Dependencies
    )]
    public void ReadsInGenericClassesAndAccessorsLowerExactly(string members)
    {
        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.LowerSourceCalls().IsExact, Is.True);
    }

    [TestCase(
        "int Target(Box box) { return box.Call(); } public sealed class Box(System.Func<int> source) { public int Call() { return source(); } }"
    )]
    [TestCase("void Target(Box box) { box.Run(); } public sealed class Box(System.Action action) { public void Run() { action(); } }")]
    [TestCase(
        "void Target(Box box) { box.Run(); } public sealed class Box(System.Action? action) { public void Run() { action?.Invoke(); } }"
    )]
    [TestCase(
        "int Target(Box box) { return box.Call(2); } public readonly struct Box(System.Func<int, int> source) { public int Call(int x) { return source(x); } }"
    )]
    public void InvokingACapturedDelegateParameterLowersAsAnUnknownCall(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToImmutableArray();

        Assert.That(instructions.OfType<IrHavocInstruction>().Any(havoc => havoc.Origin == IrHavocOrigin.Approximation), Is.True);
        Assert.That(instructions.OfType<IrAssumeInstruction>(), Is.Empty);
    }

    [TestCase(
        "void Target(Box box) { box.Reset(); } public sealed class Box(Dep dep) { public void Reset() { dep = null; } }" + Dependencies
    )]
    [TestCase(
        "void Target(Box box) { box.Reset(); } public sealed class Box(Dep dep) { public void Reset() { dep = new Dep(); } }" + Dependencies
    )]
    [TestCase(
        "void Target(Box box) { box.Reset(); } public sealed class Box(Dep dep) { public void Reset() { dep ??= new Dep(); } }"
            + Dependencies
    )]
    [TestCase(
        "void Target(Box box) { box.Reset(); } public sealed class Box(System.Action action) { public void Reset() { action = null; } }"
    )]
    [TestCase(
        "void Target(Box box) { box.Add(); } public sealed class Box(System.Action action) { public void Add() { action += () => { }; } }"
    )]
    [TestCase("void Target(Box box) { box.Bump(); } public sealed class Box(int limit) { public void Bump() { limit++; } }")]
    [TestCase("void Target(Box box) { box.Bump(); } public sealed class Box(int limit) { public void Bump() { limit += 2; } }")]
    [TestCase("void Target(Box box) { box.Bump(); } public sealed class Box(int limit) { public void Bump() { limit = limit + 1; } }")]
    [TestCase(
        "int Target(Box box) { return box.Bump(); } public sealed class Box(int limit) { public int Bump() { limit = limit + 1; return limit; } }"
    )]
    [TestCase(
        "void Target(Box box) { box.Reset(); } public sealed class Box(Dep dep) { public Dep Current { get { return dep; } set { dep = value; } } public void Reset() { Current = null; } }"
            + Dependencies
    )]
    [TestCase(
        "void Target(Box box) { box.Bump(); } public sealed class Box(int limit) { public void Bump() { Add(ref limit); } static void Add(ref int value) { value++; } }"
    )]
    [TestCase(
        "void Target(Box box) { box.Bump(); } public sealed class Box(int limit) { public void Bump() { Fill(out limit); } static void Fill(out int value) { value = 1; } }"
    )]
    [TestCase(
        "void Target(Box box) { box.Bump(); } public sealed class Box(int limit) { public void Bump() { ref int alias = ref limit; alias = 1; } }"
    )]
    [TestCase(
        "void Target(Box box) { box.Bump(); } public sealed class Box(int limit) { public void Bump() { int other; (limit, other) = (1, 2); } }"
    )]
    [TestCase(
        "void Target(Box box, bool flag) { box.Reset(flag); } public sealed class Box(int limit) { public void Reset(bool flag) { limit = flag ? 1 : 2; } }"
    )]
    [TestCase(
        "void Target(Box box) { box.Reset(); } public sealed class Box(Dep dep) { public void Reset() { dep = dep ?? new Dep(); } }"
            + Dependencies
    )]
    [TestCase(
        "int Target(Box box, bool flag) { return box.Ref(flag); } public sealed class Box(int limit) { int _other; public int Ref(bool flag) { ref int alias = ref (flag ? ref limit : ref _other); return alias; } }"
    )]
    public void WriteToACapturedPrimaryConstructorParameterStillAbstains(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase(
        "int Target(Box box) { return box.Read(); } public readonly struct Box(Dep dep) { public int Read() { return dep.Value; } }"
            + Dependencies
    )]
    [TestCase(
        "int Target(Box box) { return box.Read(); } public readonly struct Box(string name) { public int Read() { return name.Length; } }"
    )]
    [TestCase(
        "int Target(Box box, int x) { return box.Read(x); } public readonly struct Box(int limit) { public int Read(int x) { return x < limit ? x : limit; } }"
    )]
    [TestCase(
        "int Target(Box box) { var copy = box; return box.Read() + copy.Read(); } public readonly struct Box(int limit) { public int Read() { return limit; } }"
    )]
    [TestCase(
        "int Target(Box box) { return box.Read(); } public readonly struct Box(Pt point) { public int Read() { return point.X; } } public struct Pt { public int X; }"
    )]
    [TestCase(
        "int Target(Box box) => box.Read(); public sealed class Box(RoPt point) { public int Read() => point.X; } public readonly struct RoPt { public readonly int X; }"
    )]
    [TestCase(
        "int Target(Box box) => box.Read(); public readonly struct Box(RoPt point) { public int Read() => point.X; } public readonly struct RoPt { public readonly int X; }"
    )]
    [TestCase(
        "System.Guid Target(Box box) => box.Id(); public sealed class Box(System.Guid id) { public System.Guid Id() => id; }"
    )]
    [TestCase(
        "int Target(Box box) => box.Read(); public sealed class Box(Pt point) { public int Read() => point.X; } public struct Pt { public int X; }"
    )]
    public void ReadOfAStructPrimaryConstructorParameterLowersExactly(string members)
    {
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(block => block.Instructions).ToImmutableArray();

        Assert.That(instructions.OfType<IrHavocInstruction>().Any(havoc => havoc.Origin == IrHavocOrigin.Approximation), Is.True);
        Assert.That(instructions.OfType<IrAssumeInstruction>(), Is.Empty);
    }

    [TestCase("void Target(Box box) { box.Reset(); } public struct Box(Dep dep) { public void Reset() { dep = null; } }" + Dependencies)]
    [TestCase("void Target(Box box) => box.Bump(); public struct Box(int? limit) { public void Bump() { limit++; } }")]
    [TestCase("void Target(Box box) => box.Reset(); public struct Box(int? limit) { public void Reset() { limit = null; } }")]
    [TestCase("void Target(Box box) => box.Reset(); public sealed class Box(int[] values) { public void Reset() { values = null; } }")]
    [TestCase(
        "void Target(Box box) => box.Reset(); public sealed class Box(int[] values) { public void Reset() { System.Array.Resize(ref values, 4); } }"
    )]
    [TestCase("void Target(Box box) { box.Bump(); } public struct Box(int limit) { public void Bump() { limit++; } }")]
    [TestCase("void Target(Box<int> box) => box.Reset(); public sealed class Box<T>(T value) { public void Reset() { value = default; } }")]
    [TestCase(
        "void Target(Box<int> box) => box.Reset(); public sealed class Box<T>(T value) { public void Reset() { Replace(ref value); } static void Replace(ref T target) { target = default; } }"
    )]
    [TestCase(
        "void Target(Box box) { box.Reset(); } public sealed class Box(Pt point) { public void Reset() { point.X = 0; } } public struct Pt { public int X; }"
    )]
    [TestCase(
        "void Target(Box box) { box.Bump(); } public sealed class Box(Pt point) { public void Bump() { point.X++; } } public struct Pt { public int X; }"
    )]
    [TestCase(
        "void Target(Box box) { box.Call(); } public sealed class Box(Pt point) { public void Call() { point.Inc(); } } public struct Pt { public int X; public void Inc() { X++; } }"
    )]
    [TestCase(
        "void Target(Box box) { box.Reset(); } public sealed class Box(Pt point) { public void Reset() { point = default; } } public struct Pt { public int X; }"
    )]
    [TestCase(
        "void Target(Box box) { box.Reset(); } public sealed class Box(RoPt point) { public void Reset() { point = default; } } public readonly struct RoPt { public readonly int X; }"
    )]
    public void WriteToAStructPrimaryConstructorParameterOrAStructParameterStillAbstains(string members)
    {
        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }

    [TestCase(150)]
    public void CalleeReadsThatExceedTheWorkBudgetStillLower(int increments)
    {
        var padding = string.Concat(Enumerable.Repeat("n = n + 1; ", increments));
        var calls = string.Concat(Enumerable.Repeat("b.C(n); ", 40));
        var members =
            "void Target(Box b, int n) { b.A(n); "
            + calls
            + " } public sealed class Box(Dep dep) { "
            + "public void A(int n) { var d = dep; "
            + padding
            + " } public void C(int n) { n = n + 1; } }"
            + Dependencies;
        using var retried = TypedProgramSubject.Create(members);

        Assert.That(retried.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.True);
    }
}
