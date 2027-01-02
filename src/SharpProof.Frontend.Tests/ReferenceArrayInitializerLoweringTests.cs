using System.Collections.Immutable;
using System.Numerics;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ReferenceArrayInitializerLoweringTests
{
    private const string Members = "static string Name(int n) => n > 0 ? \"pos\" : \"neg\";";
    private const string Types = "public class Base { } public sealed class Derived : Base { } public struct Cell { public int N; }";

    private static readonly (int A, int B)[] Inputs = [(3, 5), (-4, 2), (6, 0)];

    [TestCase("int Target(int a, int b) { var x = new object[] { a++, a++, b }; return x.Length * 100 + a; }")]
    [TestCase("int Target(int a, int b) { var x = new string[1, 2][] { { new[] { Name(a++) }, null } }; return a; }")]
    [TestCase("int Target(int a, int b) { var x = new int[1, 2][] { { new[] { a++ }, new[] { a / b } } }; return a; }")]
    [TestCase("int Target(int a, int b) { var x = new int[2, 1][] { { new[] { a++ } }, { new[] { a / b } } }; return a; }")]
    [TestCase("int Target(int a, int b) { var x = new int[1, 1, 2][,] { { { new int[1, a++ & 3], new int[1, b] } } }; return a; }")]
    [TestCase("int Target(int a, int b) { var x = new[] { Name(a), Name(b) }; return x.Length * 100 + a; }")]
    [TestCase("int Target(int a, int b) { string[] x = [Name(a), Name(b), \"c\"]; return x.Length * 100 + b; }")]
    [TestCase("int Target(int a, int b) { var x = new Base[] { new Derived(), new Base(), null }; return x.Length * 10 + a; }")]
    [TestCase("int Target(int a, int b) { var x = new object[] { a, \"c\", null, b }; return x.Length * 10 + a; }")]
    [TestCase("int Target(int a, int b) { var x = new System.IDisposable[] { null, null }; return x.Length + a; }")]
    [TestCase("int Target(int a, int b) { var x = new object[] { a / b, a }; return x.Length; }")]
    [TestCase("int Target(int a, int b) { var x = new object[] { Name(a / b) }; return a; }")]
    [TestCase(
        "int Target(int a, int b) { var x = new[] { Name(a), Name(b) }; var y = new object[] { x, a }; return y.Length * 10 + x.Length; }"
    )]
    public void ElementsAreEvaluatedInOrderAndTheLengthIsTheirCount(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member + " " + Members, Types);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        foreach (var (a, b) in Inputs)
        {
            var expected = subject.Invoke([a, b]);
            var replay = subject.Execute(lowering, [a, b]);
            Assert.That(replay.ConsumedApproximation, Is.False);
            if (expected is DivideByZeroException)
            {
                Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
            }
            else
            {
                Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
                Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)expected!)));
            }
        }
    }

    [Test]
    public void EachElementIsOneElementWriteOfTheAllocatedArray()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int a) { var x = new object[] { Name(a), \"s\", null }; return x.Length; } " + Members,
            Types
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();
        var writes = instructions
            .OfType<IrWriteInstruction>()
            .Where(static write => write.Region == IrWriteRegion.Element)
            .ToImmutableArray();

        Assert.That(writes, Has.Length.EqualTo(3));
        Assert.That(
            instructions.OfType<IrAllocationInstruction>().Count(static allocation => allocation.Length != null),
            Is.GreaterThanOrEqualTo(1)
        );
    }

    [TestCase("System.Collections.IEnumerable Target(byte[] bytes) => new[] { bytes };")]
    [TestCase(
        "System.Collections.IEnumerable Target(object value) { if (value is byte[] bytes) return new[] { bytes }; return new[] { value }; }"
    )]
    [TestCase(
        "System.Collections.IEnumerable Target(object value) { if (value is byte[] bytes) return new[] { bytes }; return value is string s ? new[] { s } : value as System.Collections.IEnumerable ?? new[] { value }; }"
    )]
    [TestCase("System.Collections.IEnumerable Target(int[] a, int[] b) { return new[] { a, b }; }")]
    [TestCase("System.Collections.Generic.IEnumerable<int[][]> Target(int[][] a, int[][] b) => new[] { a, b };")]
    [TestCase("System.Collections.Generic.IReadOnlyList<string[][]> Target(string[][] a) => new[] { a, a };")]
    public void AReturnedJaggedEnumerableStoresEachRow(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowered = LowerAsVerified(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var writes = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>();

        Assert.That(writes.Any(write => write.Region == IrWriteRegion.Element), Is.True);
    }

    [TestCase("System.Collections.IEnumerable Target(int[] a) { var rows = new[] { a }; return rows; }")]
    [TestCase("System.Collections.IEnumerable Target(int[,] a) => new[] { a };")]
    [TestCase("System.Collections.IEnumerable Target(int[][] a) => new[] { a };")]
    public void ArrayOfArraysWidensToEnumerable(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member + " " + Members, Types);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrAllocationInstruction>(), Is.Not.Empty);
    }

    [TestCase("int Target(int a) { var x = new object[] { __refvalue(__makeref(a), int) }; return x.Length; }")]
    [TestCase("int Target(int a) { Cell c = default; var x = new Cell[] { __refvalue(__makeref(c), Cell) }; return x.Length; }")]
    public void UnmodeledArraysKeepTheirRefusal(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member + " " + Members, Types);

        Assert.That(Lower(subject).IsExact, Is.False);
    }

    [TestCase("int Target(int a) { var x = new Cell[] { new Cell(), default }; return x.Length * 100 + a; }")]
    [TestCase("int Target(int a) { var x = new[] { default(System.Guid), default(System.Guid) }; return x.Length * 100 + a; }")]
    [TestCase("int Target(int a) { var x = new[] { (a++, a), (a, a++) }; return x.Length * 100 + a; }")]
    [TestCase("int Target(int a) { return Use(new Cell[] { default, default }) * 100 + a; } static int Use(Cell[] x) => 2;")]
    public void AStructArrayInitializerLowersWithItsLength(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase("Cell[] cells = [copy, copy = second];")]
    [TestCase("var cells = new[] { copy, copy = second };")]
    public void AModeledVectorStoresEachStructBeforeEvaluatingTheNextElement(string initializer)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(Cell first, Cell second) { var copy = first; " + initializer + " return cells[0].N; }",
            Types
        );
        var lowering = subject.Lower();
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var stores = lowering.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>()
            .Where(write => write.IsElementStore).OrderBy(write => write.Id.Value).ToArray();
        Assert.That(stores, Has.Length.EqualTo(2));
        Assert.That(stores[0].Target, Is.EqualTo(stores[1].Target));
        var assignment = lowering.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>()
            .Single(write => write.Region == IrWriteRegion.Local && subject.Factory.GetOperationInfo(write.Operation).SourceSpan?.Start ==
                subject.Source.IndexOf("copy = second", StringComparison.Ordinal));
        Assert.That(assignment.Id.Value, Is.InRange(stores[0].Id.Value + 1, stores[1].Id.Value - 1));
    }

    [TestCase("System.DateTime[] cells = [first, second];")]
    [TestCase("var cells = new[] { first, second };")]
    public void UnmodeledVectorElementsKeepEffectOnlyWrites(string initializer)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(System.DateTime first, System.DateTime second) { " + initializer + " return cells.Length; }"
        );
        var lowering = subject.Lower();
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var writes = lowering.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>()
            .Where(write => write.Region == IrWriteRegion.Element).ToArray();
        Assert.That(writes, Has.Length.EqualTo(2));
        Assert.That(writes.All(write => !write.IsStore), Is.True);
    }

    [Test]
    public void ACalleeHoldingAnArrayStaysAnUnknownCall()
    {
        const string member = "int Target(Box box, int x) { return box.Run(x); }";
        const string types =
            "public sealed class Box { public int Run(int x) { var a = new object[] { x, \"s\" }; return a.Length + x; } }";
        using var subject = TypedProgramSubject.Create(member, types);

        Assert.That(subject.LowerSourceCalls(arrayModels: false).IsExact, Is.False);

        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(
            lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Count(),
            Is.EqualTo(1)
        );
    }

    [Test]
    public void TheVerifiedBodyLowersItsArrayWithSourceCalls()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { var a = new object[] { x, \"s\" }; return a.Length + x; }");
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
    }

    [Test]
    public void CompositeDisposableConstructorReceivesTheFreshArrayAfterBothCalls()
    {
        const string source = """
            public interface IFilter { System.IDisposable Disable<T>() where T : class; }
            public sealed class Composite : System.IDisposable
            {
                private readonly System.IDisposable[] _items;
                public Composite(System.IDisposable[] items) { _items = items; }
                public void Dispose() { foreach (var item in _items) item.Dispose(); }
            }
            """;
        using var subject = TypedProgramSubject.Create(
            "System.IDisposable Target(IFilter filter) => new Composite(new[] { filter.Disable<string>(), filter.Disable<object>() });",
            source
        );
        var lowered = LowerAsVerified(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();

        Assert.That(instructions.OfType<IrWriteInstruction>().Count(static write => write.Region == IrWriteRegion.Element), Is.EqualTo(2));
        Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.GreaterThanOrEqualTo(2));
    }

    [TestCase("true", SpecialType.System_Boolean, 1)]
    [TestCase("length", SpecialType.System_Int32, 1)]
    [TestCase("length++, length, length + 1", SpecialType.System_Int32, 3)]
    public void SourceConstructorReceivesBoxedArrayElements(string elements, SpecialType scalar, int count)
    {
        const string source = """
            public sealed class Result
            {
                private readonly object[] _values;
                public Result(object[] values) { _values = values; }
            }
            """;
        using var subject = TypedProgramSubject.Create(
            "Result Target(int length) => new Result(new object[] { " + elements + " });",
            source
        );
        var lowered = LowerAsVerified(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();

        Assert.That(
            instructions.OfType<IrWriteInstruction>().Count(static write => write.Region == IrWriteRegion.Element),
            Is.EqualTo(count)
        );

        var box = RuntimeTypeRelations.BoxType(subject.Factory, subject.Compilation.GetSpecialType(scalar));

        Assert.That(
            instructions
                .OfType<IrAllocationInstruction>()
                .Count(allocation => subject.Factory.TryGetAllocationRuntimeType(allocation.Operation, out var runtime) && runtime == box),
            Is.EqualTo(count)
        );
    }

    [TestCase("new[] { a, a, a = b, a, null }", false, true)]
    [TestCase("new[] { a, a, a = b, a, null }", true, true)]
    [TestCase("a, a, a = b, a, null", false, false)]
    [TestCase("a, a, a = b, a, null", true, false)]
    [TestCase("[a, a, a = b, a, null]", false, false)]
    public void StringArrayArgumentsPreserveAliasesAndNulls(string arguments, bool nullInput, bool opaqueCalls)
    {
        ArgumentNullException.ThrowIfNull(arguments);
        using var subject = TypedProgramSubject.Create(
            "string[] Target(string a, string b) => Use(" + arguments + "); static string[] Use(params string[] x) => x;",
            admitsUnknownCalls: opaqueCalls
        );
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: opaqueCalls);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);

        var a = nullInput ? null : new string('a', 2);
        var b = new string('a', 2);
        var expected = (string?[])subject.Invoke([a!, b])!;
        var parameters = subject.Context.Parameters;
        var inputs = ImmutableDictionary<IrVarId, IrValue>
            .Empty.Add(
                parameters[0].Entry,
                a == null ? subject.Factory.CreateNullValue(subject.Factory.StringType) : subject.Factory.CreateStringValue(a)
            )
            .Add(parameters[1].Entry, subject.Factory.CreateStringValue(b));
        AssertReplayedElements(subject, lowering, inputs, expected);
    }

    [Test]
    public void ExplicitParamsObjectArrayPreservesAliasesAndEvaluationOrder()
    {
        using var subject = TypedProgramSubject.Create(
            "object[] Target(object a, object b) => Use(new object[] { a, a, a = b, a, null }); "
                + "static object[] Use(params object[] x) => x;",
            admitsUnknownCalls: true
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var a = new object();
        var b = new object();
        var expected = (object?[])subject.Invoke([a, b])!;
        var parameters = subject.Context.Parameters;
        var inputs = ImmutableDictionary<IrVarId, IrValue>
            .Empty.Add(parameters[0].Entry, subject.Factory.CreateReferenceValue(subject.Factory.ObjectType, a))
            .Add(parameters[1].Entry, subject.Factory.CreateReferenceValue(subject.Factory.ObjectType, b));
        AssertReplayedElements(subject, lowering, inputs, expected);
    }

    private static void AssertReplayedElements(
        TypedProgramSubject subject,
        FrontendProgramLoweringResult lowering,
        ImmutableDictionary<IrVarId, IrValue> inputs,
        object?[] expected
    )
    {
        ArgumentNullException.ThrowIfNull(subject);
        ArgumentNullException.ThrowIfNull(lowering);
        ArgumentNullException.ThrowIfNull(inputs);
        ArgumentNullException.ThrowIfNull(expected);
        var replay = new IrProgramInterpreter(subject.Factory).Execute(lowering.Program, inputs);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.Elements, Has.Length.EqualTo(expected.Length));
        for (var index = 0; index < expected.Length; index++)
        {
            Assert.That(replay.Heap!.TryReadElement(replay.ReturnValue, index, out var stored), Is.True);
            Assert.That(stored.Payload, Is.SameAs(expected[index]));
        }
    }

    [TestCase("int Target(int x) => Use(new[] { Name(x++), Name(x++) }, x); static int Use(string[] a, int n) => a.Length * 100 + n;")]
    [TestCase(
        "int Target(int x) => Use(a: new[] { Name(x++), Name(x++) }, n: x); static int Use(int n, params string[] a) => a.Length * 100 + n;"
    )]
    public void ExplicitStringArrayArgumentsRunBeforeLaterArguments(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member + " " + Members, admitsUnknownCalls: true);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var replay = subject.Execute(lowering, [3]);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(subject.Invoke([3])));
    }

    [TestCase("int Target(int x) { return Use(new object[] { x, \"s\" }); } static int Use(object[] a) { return 1; }")]
    [TestCase(
        "int Target(int x) { return Use(new string[] { Name(x) }); } static int Use(System.Collections.Generic.IEnumerable<string> a) { return 1; }"
    )]
    [TestCase("int Target(int x) { return Use(new object[] { x }); } static int Use(params object[] a) { return 1; }")]
    [TestCase("int Target(int x) { return Use(x, \"s\"); } static int Use(params object[] a) { return 1; }")]
    public void AnArrayHandedToACallKeepsItsRefusal(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member + " " + Members);

        Assert.That(subject.LowerSourceCalls(arrayModels: false).IsExact, Is.False);
    }

    [TestCase("int Target(int x) => Count(Name(x), Name(-x)); static int Count(params string[] values) => values.Length;")]
    [TestCase("int Target(int x) => Count(new Base(), new Base()); static int Count(params Base[] values) => values.Length;")]
    [TestCase("int Target(int x) { return Use([Name(x), \"s\"]); } static int Use(string[] a) { return 1; }")]
    [TestCase("int Target(int x) { var b = new Box(new string[] { Name(x) }); return 1; }")]
    public void SourceReferenceArgumentsLowerWithoutAnOpaqueCall(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member + " " + Members, Types + "public sealed class Box { public Box(string[] a) { } }");
        var lowering = subject.LowerSourceCalls(arrayModels: false);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
        var replay = subject.Execute(lowering, [3]);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(subject.Invoke([3])));
    }

    [Test]
    public void AFailingReferenceArgumentStopsEvaluationBeforeTheSourceCall()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) => Count(Name(x), Name(10 / x)); static int Count(params string[] values) => values.Length; " + Members
        );
        var lowering = subject.LowerSourceCalls(arrayModels: false);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(subject.Invoke([0]), Is.TypeOf<DivideByZeroException>());
        var replay = subject.Execute(lowering, [0]);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
        Assert.That(replay.ConsumedApproximation, Is.False);
    }

    [Test]
    public void AnArrayInAConstructedClassInitializerKeepsItsRefusal()
    {
        const string construct = "int Target(int x) { var h = new Holder(); return x; }";
        using var refused = TypedProgramSubject.Create(
            construct,
            "public sealed class Holder { private readonly string[] _a = { string.Empty, \"x\" }; }"
        );

        Assert.That(refused.LowerSourceCalls(arrayModels: false).IsExact, Is.False);

        var opaque = LowerAsVerified(refused);

        Assert.That(opaque.IsExact, Is.True, opaque.Classification.Abstention.ToString());
        Assert.That(
            opaque
                .Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrWriteInstruction>()
                .Count(static write => write.Region == IrWriteRegion.Element),
            Is.Zero
        );
        Assert.That(opaque.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Has.Exactly(2).Items);

        using var scalar = TypedProgramSubject.Create(construct, "public sealed class Holder { private readonly int _a = 1; }");
        var expanded = LowerAsVerified(scalar);

        Assert.That(expanded.IsExact, Is.True);
        Assert.That(expanded.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);

        using var after = TypedProgramSubject.Create(
            "int Target(int x) { var h = new Holder(); var a = new object[] { x }; return a.Length; }",
            "public sealed class Holder { private readonly int _a = 1; }"
        );
        var lowering = LowerAsVerified(after);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(
            lowering
                .Program.Blocks.SelectMany(static block => block.Instructions)
                .OfType<IrWriteInstruction>()
                .Count(static write => write.Region == IrWriteRegion.Element),
            Is.EqualTo(1)
        );
    }

    [Test]
    public void AnArrayConvertedForAVariableIsLowered()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { object o = new string[] { Name(x) }; return x; } " + Members);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    private static FrontendProgramLoweringResult LowerAsVerified(TypedProgramSubject subject)
    {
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

    private static FrontendProgramLoweringResult Lower(TypedProgramSubject subject)
    {
        return RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
    }
}
