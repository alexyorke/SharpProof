using System.Numerics;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// Generalization: LowerObjectInitializer must handle nested member
// initializers on modeled struct fields (the original-operation contexts:
// static field initializers and instance field initializers), not only on
// reference-typed members. The struct copy is replaced field-wise and
// stored back to the created object's field.
[TestFixture]
public sealed class ObjectInitializerStructMemberLoweringTests
{
    private const string Types = """
        public struct Point { public int X; public int Y; }
        public struct PointAuto { public int X; public int Y { get; set; } }
        public struct Point2 { public Point Inner; public int Z; }
        public sealed class Inner { public int X { get; set; } }
        public sealed class Holder { public Point P; public Inner Child = new Inner(); public int Tag; }
        public sealed class Holder2 { public Point2 F; }
        public static class Defaults
        {
            public static readonly Holder NestedStruct = new Holder { P = { X = 1, Y = 2 } };
            public static readonly Holder NestedRef = new Holder { Child = { X = 3 } };
            public static readonly Holder Mixed = new Holder { Tag = 9, P = { X = 4 } };
            public static readonly Holder2 Deep = new Holder2 { F = { Inner = { X = 5 }, Z = 6 } };
            public static Holder Mutable = new Holder { P = { X = 7 } };
        }
        public sealed class WithInitializers
        {
            public Holder H = new Holder { P = { X = 8 } };
            public Holder2 H2 = new Holder2 { F = { Z = 9 } };
        }
        """;

    [TestCase("int Target() => Defaults.NestedStruct.P.X * 10 + Defaults.NestedStruct.P.Y;", true)]
    [TestCase("int Target() => Defaults.NestedRef.Child.X;", true)]
    [TestCase("int Target() => Defaults.Mixed.Tag * 100 + Defaults.Mixed.P.X * 10 + Defaults.Mixed.P.Y;", true)]
    [TestCase("int Target() => Defaults.Deep.F.Inner.X * 100 + Defaults.Deep.F.Inner.Y * 10 + Defaults.Deep.F.Z;", true)]
    [TestCase("int Target() => Defaults.Mutable.P.X;", true)]
    [TestCase("int Target() => new WithInitializers().H.P.X;", true)]
    [TestCase("int Target() => new WithInitializers().H2.F.Z;", true)]
    [TestCase("int Target() { var p = new Point { X = 1, Y = 2 }; return p.X * 10 + p.Y; }", true)]
    [TestCase("int Target(Point p) { p = new Point { X = 3 }; return p.X * 10 + p.Y; }", true)]
    [TestCase("int Target() { var h = new Holder(); h.P = new Point { X = 4, Y = 5 }; return h.P.X * 10 + h.P.Y; }", true)]
    [TestCase("int Target() { var p = new PointAuto { Y = 6 }; return p.Y; }", true)]
    [TestCase("int Target() { var h2 = new Holder2 { F = new Point2 { Inner = new Point { X = 7 }, Z = 8 } }; return h2.F.Inner.X * 100 + h2.F.Z; }", true)]
    public void AStaticOrInstanceInitializerWithAStructMemberLowersExactly(string member, bool expected)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.EqualTo(expected), lowered.Classification.Abstention.ToString());
    }

    [TestCase("var p = new Point { X = 1, Y = 2 }; return p.X * 10 + p.Y;")]
    [TestCase("var p = new PointAuto { Y = 6 }; return p.X * 100 + p.Y;")]
    [TestCase("var h = new Holder(); h.P = new Point { X = 4, Y = 5 }; return h.P.X * 10 + h.P.Y;")]
    [TestCase("var h2 = new Holder2 { F = new Point2 { Inner = new Point { X = 7 }, Z = 8 } }; return h2.F.Inner.X * 100 + h2.F.Inner.Y * 10 + h2.F.Z;")]
    [TestCase("int i = 0; var p = new Point { X = i++, Y = i++ }; return i * 100 + p.X * 10 + p.Y;")]
    public void ACapturedStructCreationInitializerRunsLikeTheCompiledCode(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", Types);
        var expected = subject.Invoke([]);
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var execution = subject.Execute(lowering, []);

        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), execution.Unsupported?.Detail);
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(
            execution.ReturnValue!.IntegerNumericValue,
            Is.EqualTo(new BigInteger(System.Convert.ToInt32(expected, System.Globalization.CultureInfo.InvariantCulture)))
        );
    }
}
