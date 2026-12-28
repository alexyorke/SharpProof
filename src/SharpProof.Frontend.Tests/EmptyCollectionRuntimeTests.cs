using NUnit.Framework;

namespace SharpProof.Frontend.Test;

// What the compiler gives an empty collection expression `[]`, measured by running it: the model of the
// lowering rests on these results, so a compiler that changes them fails here first.
[TestFixture]
public sealed class EmptyCollectionRuntimeTests
{
    [Test]
    public void TwoSpreadsOfAnEmptyEnumerableCanShareAnArray()
    {
        using var subject = TypedProgramSubject.Create(
            """
            bool Target(int x)
            {
                System.Collections.Generic.IEnumerable<int> s = System.Array.Empty<int>();
                int[] first = [.. s];
                int[] second = [.. s];
                return first == second;
            }
            """
        );

        Assert.That(subject.Invoke([0]), Is.True);
    }

    [TestCase("int[]")]
    [TestCase("string[]")]
    [TestCase("System.Collections.Generic.IEnumerable<int>")]
    [TestCase("System.Collections.Generic.IEnumerable<string>")]
    [TestCase("System.Collections.Generic.IReadOnlyCollection<int>")]
    [TestCase("System.Collections.Generic.IReadOnlyList<string>")]
    public void AnEmptyCollectionExpressionIsTheCachedEmptyArray(string target)
    {
        ArgumentNullException.ThrowIfNull(target);

        using var subject = TypedProgramSubject.Create("object Target(int x) { " + target + " value = []; return value; }");
        var result = subject.Invoke([0]);
        var element = target.Contains("string", StringComparison.Ordinal) ? typeof(string) : typeof(int);
        var empty = typeof(Array).GetMethod(nameof(Array.Empty))!.MakeGenericMethod(element).Invoke(null, null);

        Assert.That(result, Is.SameAs(empty));
    }

    [TestCase("System.Collections.Generic.ICollection<int>")]
    [TestCase("System.Collections.Generic.IList<int>")]
    public void AnEmptyCollectionExpressionOfAMutableInterfaceIsAFreshList(string target)
    {
        ArgumentNullException.ThrowIfNull(target);

        using var subject = TypedProgramSubject.Create("object Target(int x) { " + target + " value = []; return value; }");
        var first = subject.Invoke([0]);

        Assert.That(first, Is.TypeOf<List<int>>());
        Assert.That(subject.Invoke([0]), Is.Not.SameAs(first));
    }
}
