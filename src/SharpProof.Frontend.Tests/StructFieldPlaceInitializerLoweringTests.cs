using System.Numerics;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

// Regression for slice E2 of UnsupportedOperationKind: new source class
// (family sole baseline 4,108): nested object initializers on modeled struct
// field places. The Roslyn CFG decomposes `new Holder { P = { X = 1 } }` into
// assignments to the leaf field through the struct field place
// (holder.P.X), which previously abstained as UnsupportedOperationKind.
// The general rule read-modify-writes the struct field place on its heap
// owner: evaluate the owner once, evaluate the value, replace the leaf
// field in the current struct value, and store the struct field back.
[TestFixture]
public sealed class StructFieldPlaceInitializerLoweringTests
{
    private const string Types =
        "public struct Point { public int X; public int Y; } "
        + "public struct PointAuto { public int X; public int Y { get; set; } } "
        + "public struct Point2 { public Point Inner; public int Z; } "
        + "public sealed class Holder { public Point P; } "
        + "public sealed class HolderAuto { public PointAuto P; } "
        + "public sealed class Holder2 { public Point2 F; } "
        + "public sealed class HolderPreset { public Point P; public HolderPreset(Point p) { P = p; } }";

    // Execution variants store the whole struct field first: the concrete
    // executor has no value for a never-stored heap field, so a leaf
    // read-modify-write on a fresh object is admission-only below.
    [TestCase("var p = new Point(); var h = new Holder(); h.P = p; h.P.X = 1; h.P.Y = 2; return h.P.X * 10 + h.P.Y;")]
    [TestCase("var p = new Point(); p.Y = 6; var h = new HolderPreset(p) { P = { X = 9 } }; return h.P.X * 10 + h.P.Y;")]
    [TestCase("var p = new Point(); p.Y = 8; var h = new HolderPreset(p) { P = { X = 9, Y = 3 } }; return h.P.X * 10 + h.P.Y;")]
    [TestCase("var p = new PointAuto(); var h = new HolderAuto(); h.P = p; h.P.Y = 4; return h.P.X * 100 + h.P.Y;")]
    [TestCase("var p2 = new Point2(); var h = new Holder2(); h.F = p2; h.F.Inner.X = 1; h.F.Z = 2; return h.F.Inner.X * 100 + h.F.Inner.Y * 10 + h.F.Z;")]
    [TestCase("var p = new Point(); var h = new HolderPreset(p); h.P.X = 10; h.P.X += 2; return h.P.X * 10 + h.P.Y;")]
    [TestCase("var p = new Point(); var h = new HolderPreset(p); h.P.X = 10; var a = h.P.X++; var b = --h.P.X; return a * 1000 + b * 100 + h.P.X * 10 + h.P.Y;")]
    [TestCase("var p = new Point(); var h = new HolderPreset(p); h.P.Y = 5; h.P.X = (h.P.Y = 7); return h.P.X * 10 + h.P.Y;")]
    [TestCase("int i = 0; var p = new Point(); var h = new HolderPreset(p) { P = { X = i++, Y = i++ } }; return i * 100 + h.P.X * 10 + h.P.Y;")]
    [TestCase("Holder? h = null; try { h!.P.X = 1; } catch (System.NullReferenceException) { return 5; } return 0;")]
    [TestCase("var p = new Point(); var h = new HolderPreset(p); h.P.X = int.MaxValue; try { checked { ++h.P.X; } } catch (System.OverflowException) { return h.P.X == int.MaxValue ? 1 : 0; } return 0;")]
    public void AModeledStructFieldPlaceOnAHeapOwnerRunsLikeTheCompiledCode(string body)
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

    [TestCase("void Target(Holder h) { h.P.X = 1; }")]
    [TestCase("void Target(Holder h) { h.P.X++; }")]
    [TestCase("int Target(Holder h) { return h.P.X--; }")]
    [TestCase("void Target(Holder h) { h.P.X += 2; }")]
    [TestCase("void Target(HolderAuto h) { h.P.Y = 3; }")]
    [TestCase("void Target(Holder2 h) { h.F.Inner.X = 1; h.F.Z = 2; }")]
    [TestCase("Holder Target() => new Holder { P = { X = 1 } };")]
    [TestCase("Holder Target() => new Holder { P = { X = 1, Y = 2 } };")]
    [TestCase("HolderAuto Target() => new HolderAuto { P = { Y = 3 } };")]
    [TestCase("Holder2 Target() => new Holder2 { F = { Inner = { X = 1 }, Z = 2 } };")]
    public void AModeledStructFieldPlaceOnAParameterIsAdmitted(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types, languageVersion: LanguageVersion.CSharp13);
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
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
}
