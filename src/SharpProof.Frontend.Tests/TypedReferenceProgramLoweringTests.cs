using System.Collections.Immutable;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class TypedReferenceProgramLoweringTests
{
    public static IEnumerable<TestCaseData> ReferenceCases()
    {
        yield return Case("bool Target(object x) => x == null;", [null!], true);
        yield return Case("bool Target(object x) => x != null;", [new object()], true);
        yield return Case(
            "bool Target(System.Func<string> read) { int n = 0; System.Func<object> view = (++n == 1 ? read : null); "
                + "return n == 1 && object.ReferenceEquals(view, read); }",
            [new Func<string>(() => "value")],
            true
        );
        yield return Case(
            "bool Target(System.Action<object> write) { System.Action<string> view = write; write = null; "
                + "return object.ReferenceEquals(view, write); }",
            [new Action<object>(_ => { })],
            false
        );
        yield return Case(
            "bool Target(System.Func<string> read) { System.Func<object> view = read; return object.ReferenceEquals(read, view); }",
            [null!],
            true
        );
        var shared = new[] { 1, 2 };
        yield return Case("bool Target(int[] x) => x == null;", [shared], false);
        yield return Case("bool Target(int[] x) => x == null;", [null!], true);
        yield return Case("bool Target(int[] x, int[] y) => x != y;", [shared, shared], false);
        yield return Case("bool Target(int[] x, int[] y) => x != y;", [shared, shared.ToArray()], true);
        yield return Case("int Target(int[] x) => x.Length;", [null!], typeof(NullReferenceException));
        const string sharedText = "a";
        var mixed = new object[] { sharedText, shared };
        var wide = new[] { ulong.MaxValue };
        yield return Case("bool Target(object x) => x != null;", [sharedText], true, "string as object");
        yield return Case("bool Target(object x) => x != null;", [shared], true, "array as object");
        yield return Case("bool Target(object x, object y) => x == y;", [shared, shared], true, "aliased arrays as objects");
        yield return Case(
            "bool Target(object x, object y) => x == y;",
            [new string('a', 1), new string('a', 1)],
            false,
            "distinct strings as objects"
        );
        yield return Case(
            "bool Target(object x, string y) => x != null && y != null;",
            [sharedText, sharedText],
            true,
            "mixed static views"
        );
        yield return Case("int Target(object[] x) => x.Length;", [mixed], 2, "reference elements");
        yield return Case("int Target(ulong[] x) => x.Length;", [wide], 1, "full ulong element");
        yield return Case("bool Target(int[] x, int[] y) => x == y;", [shared, shared], true);
        yield return Case("bool Target(int[] x, int[] y) => x == y;", [shared, shared.ToArray()], false);
        yield return Case("int Target(int[] x) => x.Length;", [shared], 2);
        yield return Case(
            "bool Target(string x, string y) => string.Equals(x, y, System.StringComparison.Ordinal);",
            [null!, null!],
            true
        );
        yield return Case(
            "bool Target(string x, string y) => x.Equals(y, System.StringComparison.Ordinal);",
            [new string('a', 1), new string('a', 1)],
            true
        );
        yield return Case(
            "bool Target(string x) => x.Equals(\"a\", System.StringComparison.Ordinal);",
            [null!],
            typeof(NullReferenceException)
        );
        yield return Case(
            "bool Target(string x) => x.Equals(x = \"new\", System.StringComparison.Ordinal);",
            ["old"],
            false
        );
        yield return Case(
            "bool Target(string x) => string.Equals(b: x, a: x = \"new\", comparisonType: System.StringComparison.Ordinal);",
            ["old"],
            false
        );
        yield return Case(
            "int Target(string x, int n) { try { return x.Equals(1 / n == 1 ? \"a\" : \"b\", System.StringComparison.Ordinal) ? 1 : 0; } "
                + "catch (System.DivideByZeroException) { return 8; } catch (System.NullReferenceException) { return 9; } }",
            [null!, 0],
            8
        );
        yield return Case("int Target(string x) => x.Length;", [""], 0);
        yield return Case("int Target(string x) => x.Length;", ["\ud83d\ude00a"], 3);
        yield return Case("int Target(string x) => x.Length;", ["\ud800"], 1);
        yield return Case("int Target(string x) => x.Length;", [null!], typeof(NullReferenceException));
        yield return Case("int Target(string x) => x is null ? 0 : x.Length;", [null!], 0);
        yield return Case("int Target(string x) => x is null ? 0 : x.Length;", ["abc"], 3);
        yield return Case("int Target(string x) => x is not null ? x.Length : 0;", [null!], 0);
        yield return Case("int Target(string x) => x is not null ? x.Length : 0;", [""], 0);
        yield return Case("int Target(int[] x) => x is null ? 0 : x.Length;", [null!], 0);
        yield return Case("int Target(int[] x) => x is null ? 0 : x.Length;", [shared], 2);
        yield return Case("bool Target(object x) => x is null or not null;", [null!], true);
        yield return Case("bool Target(object x) => x is null or not null;", [new object()], true);
        yield return Case(
            "int Target(string x) { try { return x.Length; } catch (System.NullReferenceException) { return -1; } }",
            [null!],
            -1
        );
        yield return Case(
            "int Target(string x) { return Forward(x); } private static int Forward(string value) { return value.Length; }",
            ["\ud83d\ude00"],
            2
        );
    }

    [TestCaseSource(nameof(ReferenceCases))]
    public void CompiledReferenceBodyMatchesNullLengthAndIdentityObservations(
        string members,
        ImmutableArray<object> arguments,
        object expected
    )
    {
        if (arguments.IsDefault)
        {
            throw new System.ArgumentNullException(nameof(arguments));
        }
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);
        var actual = subject.Invoke(arguments);
        if (expected is Type exceptionType)
        {
            Assert.That(actual, Is.TypeOf(exceptionType));
        }
        else
        {
            Assert.That(actual, Is.EqualTo(expected));
        }
        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var aliases = ImmutableDictionary.CreateBuilder<IrTypeId, ImmutableDictionary<object, IrValue>.Builder>();
        var inputs = ImmutableDictionaryCapture.Create(
            subject.Context.Parameters,
            binding => binding.Entry,
            binding =>
                Value(subject.Factory, subject.Factory.GetVariableInfo(binding.Entry).Type, arguments[binding.Parameter.Ordinal], aliases)
        );
        var replay = new IrProgramInterpreter(subject.Factory).Execute(lowered.Program, inputs);
        if (expected is Type)
        {
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
            Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.NullReference));
        }
        else
        {
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(
                replay.ReturnValue!.Kind == IrValueKind.Boolean ? (object)replay.ReturnValue.Boolean : (int)replay.ReturnValue.Integer,
                Is.EqualTo(expected)
            );
        }
    }

    [TestCase("bool Target(string x, string y) => string.Equals(x, y, System.StringComparison.OrdinalIgnoreCase);")]
    [TestCase("bool Target(string x, string y) => x.Equals(y, System.StringComparison.CurrentCulture);")]
    [TestCase("bool Target(string x, string y, System.StringComparison mode) => string.Equals(x, y, mode);")]
    public void StringEqualityRequiresAProvenOrdinalMode(string member)
    {
        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }

    [Test]
    public void NarrowerDelegateViewKeepsTheInvalidCastEdge()
    {
        using var subject = TypedProgramSubject.Create("bool Target(System.Func<object> read) => (System.Func<string>)read != null;");
        Assert.That(subject.Invoke([new Func<object>(() => new object())]), Is.TypeOf<InvalidCastException>());
        Assert.That(subject.Invoke([null!]), Is.False);

        var lowered = subject.LowerSourceCalls();
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var throws = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrThrowInstruction>();
        Assert.That(throws.Any(static instruction => instruction.ExceptionKind == IrExceptionKind.InvalidCast), Is.True);
    }

    [TestCase(null)]
    [TestCase(0)]
    [TestCase(3)]
    public void LongLengthPreservesTheSignedWidthAndNullFault(int? size)
    {
        using var subject = TypedProgramSubject.Create("long Target(int[] a) => a.LongLength;");
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var entry = subject.Context.Parameters.Single().Entry;
        var type = subject.Factory.GetVariableInfo(entry).Type;
        var array = size is { } count ? new int[count] : null;
        var value =
            array == null
                ? subject.Factory.CreateNullValue(type)
                : subject.Factory.CreateSequenceValue(type, array.Select(n => subject.Factory.CreateIntegerValue(n)));
        var replay = new IrProgramInterpreter(subject.Factory).Execute(
            lowering.Program,
            ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, value)
        );
        var expected = subject.Invoke([array!]);
        if (expected is NullReferenceException)
        {
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
            Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.NullReference));
            return;
        }

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.IntegerWidth, Is.EqualTo(64));
        Assert.That(replay.ReturnValue.IntegerSigned, Is.True);
        Assert.That(replay.ReturnValue.Integer, Is.EqualTo(expected));
    }

    [Test]
    public void ExistingTotalReplayDistinguishesNullLengthAndSequenceIdentity()
    {
        var factory = new IrFactory();
        var sequenceType = factory.GetOrCreateSequenceType(factory.IntegerType);
        var left = factory.CreateVariable("left", sequenceType);
        var right = factory.CreateVariable("right", sequenceType);
        var equal = factory.Binary(IrBinaryOperator.Equal, factory.Variable(left), factory.Variable(right));
        var interpreter = new IrInterpreter(factory);
        var shared = factory.CreateSequenceValue(sequenceType, [factory.CreateIntegerValue(1)]);
        var model = ImmutableDictionary.CreateBuilder<IrVarId, IrValue>();
        model[left] = shared;
        model[right] = shared;

        Assert.That(interpreter.Evaluate(equal, model.ToImmutable()).Value!.Boolean, Is.True);
        model[right] = factory.CreateSequenceValue(sequenceType, [factory.CreateIntegerValue(1)]);

        Assert.That(interpreter.Evaluate(equal, model.ToImmutable()).Value!.Boolean, Is.False);

        var nullLength = interpreter.Evaluate(factory.Length(factory.Null(sequenceType))).Value!;

        Assert.That(nullLength.IntegerWidth, Is.EqualTo(32));
        Assert.That(nullLength.Integer, Is.Zero);
    }

    [TestCase("object", false)]
    [TestCase("object", true)]
    [TestCase("string", false)]
    [TestCase("string", true)]
    [TestCase("int[]", false)]
    [TestCase("int[]", true)]
    public void CompiledReferenceReturnsMatchOriginalSourceFrames(string type, bool isNull)
    {
        ArgumentNullException.ThrowIfNull(type);

        object? input =
            isNull ? null
            : type == "string" ? new string('a', 3)
            : type == "int[]" ? new[] { 1, 2, 3 }
            : new object();
        using var subject = TypedProgramSubject.Create(
            $$"""
            {{type}} Target({{type}} x) { return Forward(x); }
            private static {{type}} Forward({{type}} value) { return Copy(value); }
            private static {{type}} Copy({{type}} value) { return value; }
            """
        );

        Assert.That(ReferenceEquals(subject.Invoke([input!]), input), Is.True);

        var lowered = subject.LowerSourceCalls();

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var entry = subject.Context.Parameters.Single().Entry;
        var value = Value(
            subject.Factory,
            subject.Factory.GetVariableInfo(entry).Type,
            input,
            ImmutableDictionary.CreateBuilder<IrTypeId, ImmutableDictionary<object, IrValue>.Builder>()
        );
        var replay = new IrProgramInterpreter(subject.Factory).Execute(
            lowered.Program,
            global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(entry, value)
        );

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(ReferenceEquals(replay.ReturnValue, value), Is.True);
    }

    public static IEnumerable<TestCaseData> ArrayMutationCases()
    {
        foreach (var index in ImmutableArray.Create(0U, 1U, (uint)int.MaxValue, 0x80000000U, uint.MaxValue))
        {
            yield return Case(
                "int Target(uint index) { int[] values = new int[1]; values[index] = 7; return values[0]; }",
                [index],
                index == 0 ? 7 : typeof(IndexOutOfRangeException),
                index.ToString(System.Globalization.CultureInfo.InvariantCulture)
            );
        }
        yield return Case(
            "int Target(int x) { int[] values = new int[1]; values[0] = x; uint i = 0; values[i++] &= (values[0] = 5); return values[0] * 100 + (int)i; }",
            [3],
            101
        );
        yield return Case(
            "int Target() { int[] values = null; uint index = uint.MaxValue; int seen = 0; try { values[index] = ++seen; } catch (System.NullReferenceException) { return seen; } return -1; }",
            [],
            1
        );
        yield return Case(
            "int Target() { int[] values = null; uint index = uint.MaxValue; int seen = 0; try { values[index] &= ++seen; } catch (System.NullReferenceException) { return seen; } return -1; }",
            [],
            0
        );
        yield return Case(
            "int Target() { int[] values = new int[2]; uint i = 0; values[i] = (int)(i = 1); return values[0] * 10 + values[1]; }",
            [],
            10
        );
        yield return Case(
            "int Target() { int[] values = new int[1]; int[] original = values; uint i = 0; values[i] = (values = new int[1]).Length + (int)(i = 1); return original[0] * 10 + values[0]; }",
            [],
            20
        );
        foreach (var assignment in ImmutableArray.Create("=", "&="))
        {
            var expected = assignment == "=" ? 7 : 9;
            yield return Case(
                $"int Target(int zero) {{ int[] values = null; uint i = 0; try {{ values[i] {assignment} 1 / zero; }} catch (System.DivideByZeroException) {{ return 7; }} catch (System.NullReferenceException) {{ return 9; }} return -1; }}",
                [0],
                expected
            );
            yield return Case(
                $"int Target(int zero) {{ int[] values = new int[0]; uint i = 0; try {{ values[i] {assignment} 1 / zero; }} catch (System.DivideByZeroException) {{ return 7; }} catch (System.IndexOutOfRangeException) {{ return 9; }} return -1; }}",
                [0],
                expected
            );
        }
        yield return Case(
            "int Target(byte index) { int[] values = new int[300]; values[index] = 7; return values[index]; }",
            [(byte)255],
            7
        );
        yield return Case(
            "int Target(sbyte index) { int[] values = new int[300]; values[index] = 7; return values[index]; }",
            [(sbyte)-1],
            typeof(IndexOutOfRangeException)
        );
    }

    public static IEnumerable<TestCaseData> RefReassignmentCases()
    {
        yield return Case(
            "int Target(int[] a, int i) { ref int first = ref a[i++]; ref int saved = ref first; first = ref a[1]; saved++; return a[0] * 100 + first * 10 + i; }",
            [new[] { 2, 5 }, 0],
            351
        );
        yield return Case(
            "int Target(int x, int y) { ref int a = ref x; ref int b = ref a; a = ref y; ref int c = ref b; c += 3; return x * 10 + a; }",
            [2, 4],
            54
        );
        yield return Case(
            "int Target(int[] a) { ref int first = ref a[0]; ref readonly int saved = ref first; first = ref a[1]; a[0]++; return saved; }",
            [new[] { 2, 5 }],
            3
        );
        yield return Case(
            "int Target(int[] a, int[] b, int i) { ref int r = ref a[0]; r++; r = ref b[i++]; b = a; r += 2; return a[0] * 100 + r * 10 + i; }",
            [new[] { 1 }, new[] { 4, 5 }, 1],
            272
        );
        yield return Case(
            "int Target(int[] a) { ref int r = ref a[0]; r = ref a[r]; r = 7; return a[0] * 10 + a[1]; }",
            [new[] { 1, 5 }],
            17
        );
        const string branch = "int Target(int[] a, bool flag) { ref int r = ref a[0]; if (flag) { r = ref a[1]; return r; } return r; }";
        yield return Case(branch, [new[] { 2, 5 }, false], 2);
        yield return Case(branch, [new[] { 2, 5 }, true], 5);
        yield return Case(
            "int Target(int[] a, int n) { ref int r = ref a[0]; while (n-- > 0) { r = ref a[1]; r++; } return a[1]; }",
            [new[] { 1, 3 }, 2],
            5
        );
        yield return Case(
            "int Target(int x, int y) { ref int r = ref x; r++; r = ref y; r = 7; return x * 10 + y; }",
            [2, 4],
            37
        );
        yield return Case(
            "int Target(int x, Box box) { ref int r = ref x; r = ref box.Count; return 0; } public class Box { public int Count; }",
            [2, null!],
            typeof(NullReferenceException)
        );
        yield return Case(
            "int Target(int[] a, bool flag) { ref int r = ref a[0]; r = ref a[1]; r = flag ? 4 : 6; return a[0] * 10 + a[1]; }",
            [new[] { 1, 2 }, true],
            14
        );
        const string unused = "int Target(int[] a, int[] b) { ref int r = ref a[0]; r = ref b[1]; return 0; }";
        yield return Case(unused, [Array.Empty<int>(), null!], typeof(IndexOutOfRangeException));
        yield return Case(unused, [new[] { 1 }, null!], typeof(NullReferenceException));
        yield return Case(unused, [new[] { 1 }, new[] { 2 }], typeof(IndexOutOfRangeException));
    }

    [TestCaseSource(nameof(RefReassignmentCases))]
    public void RefReassignmentMatchesCompiledExecution(string members, ImmutableArray<object> arguments, object expected)
    {
        AssertArrayExecution(members, arguments, expected, opaqueCalls: true);
    }

    public static IEnumerable<TestCaseData> ArrayReadCases()
    {
        var sampleArray = new[] { 42 };
        yield return Case("int Target(int[] x) => x[0] & 0;", [sampleArray], 0);
        yield return Case("int Target(int[] x) => x[0] & 0;", [null!], typeof(NullReferenceException));
        yield return Case("int Target(int[] x) => x[0] & 0;", [Array.Empty<int>()], typeof(IndexOutOfRangeException));
        yield return Case(
            "int Target(int[] x) { int seen = 0; try { return x[seen++] & 0; } catch (System.NullReferenceException) when (seen == 1) { return seen; } }",
            [null!],
            1
        );
        yield return Case(
            "int Target(int[] x) { int seen = 0; try { return x[0] & seen++; } catch (System.NullReferenceException) { return seen; } }",
            [null!],
            0
        );
        ImmutableArray<(string Type, Array Input, object Expected)> scalars =
        [
            ("sbyte", new[] { sbyte.MinValue }, sbyte.MinValue),
            ("byte", new[] { byte.MaxValue }, byte.MaxValue),
            ("short", new[] { short.MinValue }, short.MinValue),
            ("ushort", new[] { ushort.MaxValue }, ushort.MaxValue),
            ("int", new[] { int.MinValue }, int.MinValue),
            ("uint", new[] { uint.MaxValue }, uint.MaxValue),
            ("long", new[] { long.MinValue }, long.MinValue),
            ("ulong", new[] { ulong.MaxValue }, ulong.MaxValue),
            ("char", new[] { '\ud800' }, '\ud800'),
            ("bool", new[] { true }, true),
        ];
        foreach (var (type, input, expected) in scalars)
        {
            yield return Case($"{type} Target({type}[] x) => x[0];", [input], expected);
        }
        ImmutableArray<(string Type, object Index)> indexes = [("int", -1), ("int", int.MaxValue), ("uint", uint.MaxValue)];
        foreach (var (type, index) in indexes)
        {
            var members = $"int Target(int[] x, {type} index) => x[index];";
            yield return Case(members, [sampleArray, index], typeof(IndexOutOfRangeException), index.ToString());
            yield return Case(members, [null!, index], typeof(NullReferenceException), index.ToString());
        }
        yield return Case("int Target(int[] x) => x[(x = null) == null ? 0 : 1];", [sampleArray], 42);
        yield return Case(
            "int Target(int[] x, int zero) { try { return x[1 / zero]; } catch (System.DivideByZeroException) { return 3; } catch (System.NullReferenceException) { return 4; } }",
            [null!, 0],
            3
        );
        yield return Case(
            "int Target(int[] x, int zero) { try { return x[1 / zero]; } catch (System.DivideByZeroException) { return 3; } catch (System.NullReferenceException) { return 4; } }",
            [null!, 1],
            4
        );
        yield return Case(
            "int Target(int[] x) { int seen = 0; try { return x[seen++]; } catch (System.NullReferenceException) when (seen == 1) { return seen; } finally { seen += 10; } }",
            [null!],
            1
        );
        yield return Case(
            "int Target(int[] x, int index) { return Read(x, index); } private static int Read(int[] value, int index) { return value[index]; }",
            [sampleArray, 0],
            42
        );
        yield return Case(
            "int Target(int[] x, int index) { return Read(x, index); } private static int Read(int[] value, int index) { return value[index]; }",
            [sampleArray, 1],
            typeof(IndexOutOfRangeException)
        );
    }

    [TestCaseSource(nameof(ArrayReadCases))]
    public void GuardedArrayReadsMatchCompiledExecution(string members, ImmutableArray<object> arguments, object expected)
    {
        if (arguments.IsDefault)
        {
            throw new System.ArgumentNullException(nameof(arguments));
        }
        ArgumentNullException.ThrowIfNull(expected, nameof(expected));
        ArgumentNullException.ThrowIfNull(members, nameof(members));
        AssertArrayExecution(members, arguments, expected, false);
    }

    [TestCaseSource(nameof(ArrayMutationCases))]
    public void GuardedArrayMutationsMatchCompiledExecution(string members, ImmutableArray<object> arguments, object expected)
    {
        if (arguments.IsDefault)
        {
            throw new System.ArgumentNullException(nameof(arguments));
        }
        ArgumentNullException.ThrowIfNull(expected, nameof(expected));
        ArgumentNullException.ThrowIfNull(members, nameof(members));
        AssertArrayExecution(members, arguments, expected, true);
    }

    private static void AssertArrayExecution(string members, ImmutableArray<object> arguments, object expected, bool opaqueCalls)
    {
        if (arguments.IsDefault)
        {
            throw new System.ArgumentNullException(nameof(arguments));
        }
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(members);
        using var subject = TypedProgramSubject.Create(members);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: opaqueCalls);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var aliases = ImmutableDictionary.CreateBuilder<IrTypeId, ImmutableDictionary<object, IrValue>.Builder>();
        var inputs = ImmutableDictionaryCapture.Create(
            subject.Context.Parameters,
            binding => binding.Entry,
            binding =>
                Value(subject.Factory, subject.Factory.GetVariableInfo(binding.Entry).Type, arguments[binding.Parameter.Ordinal], aliases)
        );
        // Snapshot the inputs before the compiled method can mutate an array.
        var actual = subject.Invoke(arguments);
        Assert.That(
            expected is Type exceptionType ? actual?.GetType() == exceptionType : Equals(actual, expected),
            Is.True,
            "Compiled result type: " + actual?.GetType().FullName
        );
        var replay = new IrProgramInterpreter(subject.Factory).Execute(lowered.Program, inputs);
        Assert.That(replay.ConsumedApproximation, Is.False);
        if (expected is Type fault)
        {
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
            Assert.That(
                replay.Exception!.Kind,
                Is.EqualTo(fault == typeof(NullReferenceException) ? IrExceptionKind.NullReference : IrExceptionKind.IndexOutOfRange)
            );
        }
        else
        {
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            var value = Value(subject.Factory, replay.ReturnValue!.Type, expected, aliases);
            Assert.That(replay.ReturnValue.Kind, Is.EqualTo(value.Kind));
            Assert.That(
                value.Kind == IrValueKind.Boolean
                    ? replay.ReturnValue.Boolean == value.Boolean
                    : replay.ReturnValue.IntegerBits == value.IntegerBits,
                Is.True
            );
        }
    }

    [TestCase("long", false)]
    [TestCase("long", true)]
    [TestCase("ulong", false)]
    [TestCase("ulong", true)]
    public async Task NativeWidthIndexConversionsRemainClosed(string type, bool isNull)
    {
        ArgumentNullException.ThrowIfNull(type);

        using var subject = TypedProgramSubject.Create($"int Target(int[] x, {type} index) => x[index];");
        object index = type == "long" ? (object)4294967296L : ulong.MaxValue;
        var actual = subject.Invoke([isNull ? null! : new int[1], index]);

        Assert.That(
            actual,
            Is.TypeOf(
                type == "ulong" ? typeof(OverflowException)
                : isNull ? typeof(NullReferenceException)
                : typeof(IndexOutOfRangeException)
            )
        );

        var tree = subject.Compilation.SyntaxTrees.Single();
        var indexer = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ElementAccessExpressionSyntax>()
            .Single();
        var operation = subject.Compilation.GetSemanticModel(tree).GetOperation(indexer)!;
        var clause = new RoslynTotalExpressionLowerer(subject.Context).LowerClause(operation);

        Assert.That(clause.Classification.IsExact, Is.False);
        Assert.That(clause.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedOperationKind));
        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }

    private static TestCaseData Case(string members, ImmutableArray<object> arguments, object expected, string? label = null)
    {
        if (arguments.IsDefault)
        {
            throw new System.ArgumentNullException(nameof(arguments));
        }
        ArgumentNullException.ThrowIfNull(expected);
        ArgumentNullException.ThrowIfNull(members);
        return new TestCaseData(members, arguments, expected).SetName(
            "Reference observations: "
                + members
                + " #"
                + (expected is Type type ? type.Name : expected.ToString())
                + (label == null ? "" : " " + label)
        );
    }

    private static IrValue Value(
        IrFactory factory,
        IrTypeId type,
        object? input,
        ImmutableDictionary<IrTypeId, ImmutableDictionary<object, IrValue>.Builder>.Builder aliases
    )
    {
        if (type.IsDefault)
        {
            throw new System.ArgumentOutOfRangeException(nameof(type));
        }
        ArgumentNullException.ThrowIfNull(aliases);
        ArgumentNullException.ThrowIfNull(factory);
        if (input == null)
        {
            return factory.CreateNullValue(type);
        }
        var info = factory.GetTypeInfo(type);
        if (info.Kind == IrTypeKind.Boolean)
        {
            return factory.CreateBooleanValue((bool)input);
        }
        if (info.Kind == IrTypeKind.Integer)
        {
            return input is ulong bits
                ? factory.CreateIntegerValueFromBits(type, bits)
                : factory.CreateIntegerValue(type, Convert.ToInt64(input, System.Globalization.CultureInfo.InvariantCulture));
        }
        if (!aliases.TryGetValue(type, out var typedAliases))
        {
            typedAliases = ImmutableDictionary.CreateBuilder<object, IrValue>(ReferenceEqualityComparer.Instance);
            aliases.AddUnique(type, typedAliases);
        }
        if (typedAliases.TryGetValue(input, out var shared))
        {
            return shared;
        }
        var value = info.Kind switch
        {
            IrTypeKind.String when input is string text => factory.CreateStringValue(new string('\0', text.Length)),
            IrTypeKind.Sequence when input is Array array => factory.CreateSequenceValue(
                type,
                array.Cast<object>().Select(element => Value(factory, info.ElementType!.Value, element, aliases))
            ),
            IrTypeKind.Reference => factory.CreateReferenceValue(type, input),
            _ => throw new ArgumentException("The runtime value does not match the reference oracle type.", nameof(input)),
        };
        typedAliases.AddUnique(input, value);
        return value;
    }
}
