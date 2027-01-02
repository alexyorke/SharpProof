using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

public sealed partial class ResourceBoundsTests
{
    [Test]
    public void NestedInvocationsOfTheSameConstructorKeepIndependentArgumentBindings()
    {
        var result = AnalyzeSource(
            "public class Cell { public Cell(int count, Cell next) { var data=new int[count]; } } "
                + "public static class Subject { public static Cell Root() { return new Cell(3, new Cell(5, null)); } }"
        );

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        Assert.That(result.Bounds!.Arrays.Text, Is.EqualTo("2"));
        Assert.That(result.Bounds.Elements.Text, Is.EqualTo("8"));
    }

    [TestCase(
        "public class Cell { public int value; public Cell(int n) { value=n; for(int i=0;i<n;i++) { var a=new int[2]; } } }",
        "var cell=new Cell(n);",
        "max(0, n)",
        "max(0, n)",
        "(max(0, n) * 2)"
    )]
    [TestCase("public class Cell { public int[] data=new int[3]; }", "var cell=new Cell();", "0", "1", "3")]
    [TestCase("public class Cell { public int Data => 3; }", "var cell=new Cell();", "0", "0", "0")]
    [TestCase(
        "public class Cell { private readonly int[] data=new int[3]; public int[] Data => data; }",
        "var values=new Cell().Data;",
        "0",
        "1",
        "3"
    )]
    [TestCase("public class Cell { public int[] Data { get; } = new int[3]; }", "var cell=new Cell();", "0", "1", "3")]
    [TestCase("public class Cell { public int[] data; }", "var cell=new Cell { data=new int[3] };", "0", "1", "3")]
    [TestCase("public class Cell { public int[] data; public Cell(int[] a) { data=a; } }", "var cell=new Cell(new int[3]);", "0", "1", "3")]
    [TestCase(
        "public class Cell { public int[] Data { get; } = new int[3]; }",
        "var cell=new Cell(); var values=cell.Data;",
        "0",
        "1",
        "3"
    )]
    public void ManagedConstructorsAndInitializersRetainTheirResourceEffects(
        string declarations,
        string body,
        string loops,
        string arrays,
        string elements
    )
    {
        ArgumentNullException.ThrowIfNull(declarations);
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(loops);
        ArgumentNullException.ThrowIfNull(arrays);
        ArgumentNullException.ThrowIfNull(elements);

        var result = AnalyzeSource(declarations + " public static class Subject { public static void Root(int n) { " + body + " } }");

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        Assert.That(result.Bounds!.LoopIterations.Text, Is.EqualTo(loops));
        Assert.That(result.Bounds.Arrays.Text, Is.EqualTo(arrays));
        Assert.That(result.Bounds.Elements.Text, Is.EqualTo(elements));
    }

    [TestCase("public Cell():this(0) {var constructed=new int[7];} private Cell(int ignored) {}", false)]
    [TestCase("public Cell():this(new int[2]) {var constructed=new int[7];} private Cell(int[] ignored) {}", false)]
    [TestCase("public Cell():base() {var constructed=new int[7];}", true)]
    public void ConstructorChainingPreservesItsAdmissionBoundaryAndDiscardsPartialCosts(string constructors, bool supported)
    {
        ArgumentNullException.ThrowIfNull(constructors);

        var source =
            "public class Cell {public int[] Data=new int[5]; "
            + constructors
            + "} "
            + "public static class Subject {public static void Root() {var prefix=new int[3]; "
            + "var cell=new Cell(); var suffix=new int[11];}}";
        var result = AnalyzeSource(source);

        Assert.That(result.Proven, Is.EqualTo(supported));
        if (supported)
        {
            Assert.That(result.UnknownReason, Is.Null);
            Assert.That(result.Bounds!.LoopIterations.Text, Is.EqualTo("0"));
            Assert.That(result.Bounds.Arrays.Text, Is.EqualTo("4"));
            Assert.That(result.Bounds.Elements.Text, Is.EqualTo("26"));
        }
        else
        {
            Assert.That(result.Bounds, Is.Null);
            Assert.That(result.UnknownReason, Is.EqualTo("UnsupportedManagedConstructor"));
        }
    }

    [TestCase("public class Base {} public class Cell : Base {}", "UnsupportedManagedConstructor")]
    [TestCase("public class Cell { static Cell() { var a=new int[3]; } }", "ConstructorTypeInitializationUnknown")]
    [TestCase("public class Cell { public Cell() { var cell=new Cell(); } }", "RecursiveConstructorCostUnknown")]
    [TestCase(
        "[System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential, Size=1024)] public class Cell {}",
        "UnsupportedManagedLayout"
    )]
    [TestCase("public class Cell { public decimal value; }", "UnsupportedManagedFieldStorage")]
    [TestCase("public class Cell { ~Cell() { var a=new int[3]; } }", "UnsupportedManagedLayout")]
    [TestCase("public partial class Cell { public partial int[] Data { get; } public partial int[] Data { get => field; } = new int[3]; }", "UnsupportedManagedLayout")]
    public void UnsupportedObjectStorageAndConstructionStayUnknown(string declarations, string reason)
    {
        ArgumentNullException.ThrowIfNull(declarations);
        ArgumentNullException.ThrowIfNull(reason);

        var result = AnalyzeSource(declarations + " public static class Subject { public static void Root() { var cell=new Cell(); } }");

        Assert.That(result.Proven, Is.False);
        Assert.That(result.Bounds, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo(reason));
    }

    [TestCase("n+1")]
    [TestCase("values[0]")]
    public void UnsupportedStringExtentsDiscardEarlierAllocationBounds(string extent)
    {
        ArgumentNullException.ThrowIfNull(extent);

        var result = Analyze("var prefix=new byte[3]; var value=new string('x', " + extent + "); var suffix=new byte[5];");

        Assert.That(result.Proven, Is.False);
        Assert.That(result.Bounds, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo("UnsupportedStringAllocationSize"));
    }

    [Test]
    public void ConstructorMemberInventorySharesTheAnalysisBudget()
    {
        var fields = string.Concat(
            Enumerable
                .Range(0, 4096)
                .Select(index => "public int field" + index.ToString(System.Globalization.CultureInfo.InvariantCulture) + ";")
        );
        var result = AnalyzeSource(
            "public class Cell {"
                + fields
                + "} public static class Subject {"
                + "public static void Root() {var prefix=new byte[3]; var cell=new Cell(); var suffix=new byte[5];}}"
        );

        Assert.That(result.Proven, Is.False);
        Assert.That(result.Bounds, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo("AnalysisBudgetExceeded"));
    }

    [TestCase("var value=new string('x', 0);")]
    [TestCase("var value=new string('x', 3);")]
    [TestCase("var value=new string('x', n);")]
    public void RepeatedStringsPreserveArrayCountUnits(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = Analyze(body);

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        Assert.That(result.Bounds!.Arrays.Text, Is.EqualTo("0"));
        Assert.That(result.Bounds.Elements.Text, Is.EqualTo("0"));
    }

    [TestCase("return new System.Action(Callbacks.Run);")]
    [TestCase("_ = new System.Action(Callbacks.Run); return null;")]
    public void DelegateCreationKeepsTargetBodiesOutsideCreationCounts(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = AnalyzeSource(
            "public static class Subject { public static System.Action Root(int n) { "
                + body
                + " } } public static class Callbacks { public static void Run() { for(int i=0;i<3;i++) { var data=new int[2]; } } }"
        );

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        Assert.That(result.Bounds!.LoopIterations.Text, Is.EqualTo("0"));
        Assert.That(result.Bounds.Arrays.Text, Is.EqualTo("0"));
        Assert.That(result.Bounds.Elements.Text, Is.EqualTo("0"));
    }

    [TestCase("var a = new string[n];", "0", "1", "max(0, n)")]
    [TestCase("var a = new object[values.Length];", "0", "1", "values.Length")]
    [TestCase("var a = new int[n][];", "0", "1", "max(0, n)")]
    [TestCase("var a = new System.DayOfWeek[n];", "0", "1", "max(0, n)")]
    [TestCase("for (int i = 0; i < n; i++) { var a = new string[2]; }", "max(0, n)", "max(0, n)", "(max(0, n) * 2)")]
    [TestCase("var a = new object[] { new int[2], new int[3] };", "0", "3", "7")]
    public void ReferenceAndEnumArrayElementsAreProven(string body, string loops, string arrays, string elements)
    {
        ArgumentNullException.ThrowIfNull(body);
        ArgumentNullException.ThrowIfNull(loops);
        ArgumentNullException.ThrowIfNull(arrays);
        ArgumentNullException.ThrowIfNull(elements);

        var result = Analyze(body);

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(result.Bounds!.LoopIterations.Text, Is.EqualTo(loops));
            Assert.That(result.Bounds.Arrays.Text, Is.EqualTo(arrays));
            Assert.That(result.Bounds.Elements.Text, Is.EqualTo(elements));
            Assert.That(result.UnknownReason, Is.Null);
        }
    }

    [TestCase("new string[3]", "Reference")]
    [TestCase("new int[3][]", "Reference")]
    [TestCase("new System.DayOfWeek[3]", "Word32")]
    public void ArrayElementStorageFollowsTheDeclaredStorageRule(string creation, string storage)
    {
        ArgumentNullException.ThrowIfNull(creation);
        ArgumentNullException.ThrowIfNull(storage);

        var result = Analyze("var a = " + creation + ";", "");

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        var allocation = result.Bounds!.Program.Children.Single().Allocation;

        Assert.That(allocation, Is.Not.Null);
        Assert.That(allocation!.Storage.ToString(), Is.EqualTo(storage));
    }

    [Test]
    public void EnumParametersAndLocalsUseUnderlyingStorage()
    {
        var result = Analyze(
            "var a = new System.DayOfWeek[n]; System.DayOfWeek next = day; next++;",
            "System.DayOfWeek day, int n"
        );

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        Assert.That(result.Bounds!.Arrays.Text, Is.EqualTo("1"));
        Assert.That(result.Bounds.Elements.Text, Is.EqualTo("max(0, n)"));
    }

    [TestCase("var a = new decimal[n];")]
    [TestCase("var a = new int?[n];")]
    public void ArrayElementsWithoutDeclaredStorageStayUnknown(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = Analyze(body);

        Assert.That(result.Proven, Is.False);
        Assert.That(result.Bounds, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo("UnsupportedOperation:ArrayCreation"));
    }

    [Test]
    public void StructArrayElementsWithoutDeclaredStorageStayUnknown()
    {
        var result = AnalyzeSource(
            "public struct Point { public int X; } "
                + "public static class Subject { public static void Root(int n) { var a = new Point[n]; } }"
        );

        Assert.That(result.Proven, Is.False);
        Assert.That(result.Bounds, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo("UnsupportedOperation:ArrayCreation"));
    }

    [Test]
    public void DiscardAssignmentsPreserveTheirArrayAllocationCosts()
    {
        var result = Analyze("_ = new int[3];");

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        Assert.That(result.Bounds!.Arrays.Text, Is.EqualTo("1"));
        Assert.That(result.Bounds.Elements.Text, Is.EqualTo("3"));
    }

    [TestCase("return () => n;")]
    [TestCase("return new System.Func<int>(() => n);")]
    [TestCase("return () => values.Length + n;")]
    public void RootClosureConstructionDoesNotExecuteItsBodyOrBecomeAnArray(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = AnalyzeSource(
            "public static class Subject { public static System.Func<int> Root(int n, int[] values) { " + body + " } }"
        );

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        Assert.That(result.Bounds!.LoopIterations.Text, Is.EqualTo("0"));
        Assert.That(result.Bounds.Arrays.Text, Is.EqualTo("0"));
        Assert.That(result.Bounds.Elements.Text, Is.EqualTo("0"));
    }

    [TestCase("object value=n;")]
    [TestCase("object value=(long)n;")]
    [TestCase("object value=true;")]
    [TestCase("object value=(char)n;")]
    [TestCase("for(int i=0;i<3;i++) { object value=i; }")]
    public void ScalarBoxesPreserveCountUnitsAndCarryTypedStorage(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var result = Analyze(body);

        Assert.That(result.Proven, Is.True, result.UnknownReason);
        Assert.That(result.Bounds!.Arrays.Text, Is.EqualTo("0"));
        Assert.That(result.Bounds.Elements.Text, Is.EqualTo("0"));
        Assert.That(result.Bounds.Program.Kind, Is.Not.EqualTo(SharpProof.Ir.ResourceProgramKind.Zero));
    }
}
