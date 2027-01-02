using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.FlowAnalysis;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DispatchedMethodGroupGeneralizationTests
{
    [Test]
    public void ClosedExtensionGroupOnInterfaceReceiverRecoversStructInstance()
    {
        using var subject = TypedProgramSubject.Create("""
            int Target()
            {
                var point = new Point { X = 3 };
                System.Func<int> f = point.Describe;
                return f == null ? 0 : 7;
            }
            """, """
            public interface IShape { int X { get; } }
            public struct Point : IShape { public int X { get; set; } }
            public static class Ext { public static int Describe(this IShape s) => s.X; }
            """);

        var group = SingleGroup(subject);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(group, Is.Not.Null);
            Assert.That(group!.Instance?.Type?.ToDisplayString(), Does.Contain("Point"));
        }
    }

    [Test]
    public void ClosedExtensionGroupOnClassReceiverStillRecovers()
    {
        using var subject = TypedProgramSubject.Create("""
            int Target()
            {
                var box = new Box { X = 3 };
                System.Func<int> f = box.Describe;
                return f == null ? 0 : 7;
            }
            """, """
            public class Box { public int X; }
            public static class Ext { public static int Describe(this Box b) => b.X; }
            """);

        var group = SingleGroup(subject);

        Assert.That(group?.Instance?.Type?.ToDisplayString(), Does.Contain("Box"));
    }

    [Test]
    public void InterfaceInstanceGroupStillAbstainsWithoutOpaqueCalls()
    {
        using var subject = TypedProgramSubject.Create("""
            int Target(IB box)
            {
                System.Func<int> f = box.Describe;
                return f == null ? 0 : 7;
            }
            """, """
            public interface IB { int Describe(); }
            """);
        subject.Context.Compilation = subject.Compilation;

        var lowered = subject.Lower();

        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public void InterfaceExtensionGroupOnStructReceiverLowersExactWithOpaqueCalls()
    {
        using var subject = TypedProgramSubject.Create("""
            int Target()
            {
                var point = new Point { X = 3 };
                System.Func<int> f = point.Describe;
                return f == null ? 0 : 7;
            }
            """, """
            public interface IShape { int X { get; } }
            public struct Point : IShape { public int X { get; set; } }
            public static class Ext { public static int Describe(this IShape s) => s.X; }
            """);
        subject.Context.Compilation = subject.Compilation;

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    private static IMethodReferenceOperation? SingleGroup(TypedProgramSubject subject, bool allowMissing = false)
    {
        ArgumentNullException.ThrowIfNull(subject);
        var creations = subject.Graph.Blocks
            .SelectMany(static block => block.Operations.Append(block.BranchValue))
            .Where(static operation => operation != null)
            .SelectMany(static operation => operation!.DescendantsAndSelf().OfType<IDelegateCreationOperation>())
            .ToImmutableArray();
        Assert.That(creations, Has.Length.EqualTo(1));
        var group = CSharpOperationSemantics.DelegateMethodGroup(creations[0], subject.Compilation);
        if (!allowMissing)
        {
            Assert.That(group, Is.Not.Null);
        }
        return group;
    }
}
