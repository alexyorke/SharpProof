using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class FieldAndPropertyAssignmentLoweringTests
{
    private const string Types = """
        public struct Point
        {
            public int X;
            public int Y;
        }

        public sealed class Box<T>
        {
            private T _value;
            private readonly T _fixed;
            public T Value;
            public T Auto { get; set; }

            public Box(T value)
            {
                _fixed = value;
                _value = value;
            }

            public Box(bool pick, T a, T b)
            {
                _fixed = pick ? a : b;
                _value = pick ? a : b;
            }

            public void Set(T value)
            {
                _value = value;
            }

            public void SetConditional(bool pick, T a, T b)
            {
                _value = pick ? a : b;
            }
        }

        public sealed class RefBox<T> where T : class
        {
            private volatile T? _current;

            public void Set(T? value)
            {
                _current = value;
            }
        }

        public sealed class StructHolder
        {
            private Point _point;
            private readonly Point _fixedPoint;
            public Point PublicPoint;
            public Point AutoPoint { get; set; }
            public System.Guid AutoGuid { get; set; }

            public StructHolder(Point p)
            {
                _fixedPoint = p;
                _point = p;
            }

            public void Set(Point p)
            {
                _point = p;
            }

            public void SetConditional(bool pick, Point a, Point b)
            {
                _point = pick ? a : b;
            }
        }

        public sealed class VolatileCell
        {
            private volatile bool _disposed;
            private volatile int _count;
            private volatile string? _name;
            public volatile bool Flag;
            public static volatile bool GlobalFlag;
            [System.ThreadStatic]
            public static volatile bool ThreadLocalFlag;

            public void Dispose()
            {
                _disposed = true;
            }

            public void SetFlags(bool a, bool b, int n, string? s)
            {
                _disposed = a && b;
                _count = n;
                _name = s;
            }
        }

        public sealed class ExplicitOwner
        {
            public string Name { get; }
            public VolatileCell Cell { get; }
            public Point Location { get; }

            public ExplicitOwner(string? name, VolatileCell? cell, bool pick, Point a, Point b)
            {
                Name = name ?? throw new System.ArgumentNullException(nameof(name));
                Cell = cell ?? throw new System.ArgumentNullException(nameof(cell));
                Location = pick ? a : b;
            }
        }
        """;

    [TestCase("void Target<T>(Box<T> b, T v) { b.Value = v; }")]
    [TestCase("void Target<T>(Box<T> b, bool pick, T x, T y) { b.Value = pick ? x : y; }")]
    [TestCase("void Target<T>(Box<T> b, T v) { b.Set(v); }")]
    [TestCase("void Target<T>(Box<T> b, bool pick, T x, T y) { b.SetConditional(pick, x, y); }")]
    [TestCase("Box<T> Target<T>(T v) => new Box<T>(v);")]
    [TestCase("Box<T> Target<T>(bool pick, T x, T y) => new Box<T>(pick, x, y);")]
    [TestCase("void Target<T>(RefBox<T> b, T? v) where T : class { b.Set(v); }")]
    [TestCase("void Target(StructHolder h, Point p) { h.PublicPoint = p; }")]
    [TestCase("void Target(StructHolder h, Point p) { h.Set(p); }")]
    [TestCase("void Target(StructHolder h, bool pick, Point a, Point b) { h.SetConditional(pick, a, b); }")]
    [TestCase("void Target(StructHolder h, Point p, System.Guid g) { h.AutoPoint = p; h.AutoGuid = g; }")]
    [TestCase("void Target(VolatileCell c) { c.Dispose(); }")]
    [TestCase("void Target(VolatileCell c, bool a, bool b, int n, string? s) { c.SetFlags(a, b, n, s); }")]
    [TestCase("void Target(VolatileCell c, bool a, bool b) { c.Flag = a && b; }")]
    [TestCase("void Target(bool a, bool b) { VolatileCell.GlobalFlag = a && b; }")]
    [TestCase("ExplicitOwner Target(string? s, VolatileCell? c, bool pick, Point a, Point b) => new ExplicitOwner(s, c, pick, a, b);")]
    public void FieldAndPropertyAssignmentsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("void Target(VolatileCell c, bool v) { c.Flag = v; }", 1, false)]
    [TestCase("void Target(bool v) { VolatileCell.GlobalFlag = v; }", 1, true)]
    [TestCase("void Target(VolatileCell c, bool a, bool b) { c.Flag = a; c.Flag = b; }", 2, false)]
    public void VolatileFieldWritesEmitSynchronizationMemoryHavocAndWriteEffect(
        string member,
        int writes,
        bool isStatic
    )
    {
        ArgumentNullException.ThrowIfNull(member);

        var expectedRegion = isStatic ? IrWriteRegion.Static : IrWriteRegion.Field;

        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();
        var calls = instructions.OfType<IrCallInstruction>().ToImmutableArray();
        var havocs = instructions
            .OfType<IrHavocInstruction>()
            .Where(static havoc => havoc.HavocKind == IrHavocKind.Memory)
            .ToImmutableArray();
        var writeInstructions = instructions
            .OfType<IrWriteInstruction>()
            .Where(write => write.Region == expectedRegion)
            .ToImmutableArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(calls, Has.Length.EqualTo(writes));
            Assert.That(havocs, Has.Length.EqualTo(writes));
            Assert.That(writeInstructions, Has.Length.EqualTo(writes));
            Assert.That(
                calls.Select(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation)),
                Is.All.EqualTo(IrOpaqueCallEffects.Synchronizes)
            );
            Assert.That(writeInstructions.Select(static write => write.IsFieldStore), Is.All.False);
        }
    }

    [TestCase("void Target(VolatileCell c, bool v) { c.Flag = v; }")]
    [TestCase("void Target(bool v) { VolatileCell.GlobalFlag = v; }")]
    public void VolatileFieldWritesRequireOpaqueCalls(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: false).IsExact, Is.False);
    }

    [Test]
    public void ThreadStaticVolatileFieldWriteStaysRefused()
    {
        using var subject = TypedProgramSubject.Create("void Target(bool v) { VolatileCell.ThreadLocalFlag = v; }", Types);

        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }
}
