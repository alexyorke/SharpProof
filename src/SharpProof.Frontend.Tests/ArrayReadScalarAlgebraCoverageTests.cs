using System.Globalization;
using System.Numerics;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
internal sealed class ArrayReadScalarAlgebraCoverageTests
{
    [TestCase("sbyte", (sbyte)0, false)]
    [TestCase("sbyte", (sbyte)-1, false)]
    [TestCase("sbyte", (sbyte)0, true)]
    [TestCase("byte", (byte)0, false)]
    [TestCase("byte", byte.MaxValue, false)]
    [TestCase("short", (short)0, false)]
    [TestCase("short", (short)-1, false)]
    [TestCase("ushort", (ushort)0, false)]
    [TestCase("ushort", ushort.MaxValue, false)]
    [TestCase("int", 0, false)]
    public async Task OwnedArrayReadPreservesCompilerPromotionAndOrderedNativeFaults(string type, object index, bool nullArray)
    {
        ArgumentNullException.ThrowIfNull(index);
        ArgumentNullException.ThrowIfNull(type);

        using var subject = TypedProgramSubject.Create($"int Target(int[] values, {type} index) => values[index];");
        int[]? values = nullArray ? null : [17];
        var native = subject.Invoke([values!, index]);
        var bindings = subject.Context.Parameters;
        var receiver = subject.Factory.Variable(bindings[0].Current);
        var position = subject.Factory.Variable(bindings[1].Current);
        var arrayType = receiver.Type;
        var elementType = subject.Factory.GetTypeInfo(arrayType).ElementType!.Value;
        var arrayValue = nullArray
            ? subject.Factory.CreateNullValue(arrayType)
            : subject.Factory.CreateSequenceValue(arrayType, [subject.Factory.CreateIntegerValue(elementType, 17L)]);
        var indexValue = subject.Value(bindings[1].Current, index);
        var environment = global::System
            .Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(bindings[0].Current, arrayValue)
            .SetItem(bindings[1].Current, indexValue);
        var tree = subject.Compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ElementAccessExpressionSyntax>()
            .Single();
        var access = (IArrayElementReferenceOperation)subject.Compilation.GetSemanticModel(tree).GetOperation(syntax)!;

        Assert.That(access.Indices, Has.Length.EqualTo(1));
        Assert.That(access.Indices[0].Type!.SpecialType, Is.EqualTo(SpecialType.System_Int32));
        if (type != "int")
        {
            Assert.That(access.Indices[0], Is.AssignableTo<IConversionOperation>());
            Assert.That(((IConversionOperation)access.Indices[0]).IsImplicit, Is.True);
        }
        var compilerIndex = new RoslynTotalExpressionLowerer(subject.Context).LowerClause(access.Indices[0]);

        Assert.That(compilerIndex.Classification.IsExact, Is.True);

        var rule = CSharpOperationSemantics.ArrayReadScalar(subject.Factory, receiver, position);

        Assert.That(rule.Classification.IsExact, Is.True);
        Assert.That(rule.Throws, Has.Length.EqualTo(2));
        Assert.That(rule.Throws[0].Kind, Is.EqualTo(IrExceptionKind.NullReference));
        Assert.That(rule.Throws[1].Kind, Is.EqualTo(IrExceptionKind.IndexOutOfRange));
        Assert.That(rule.Value, Is.TypeOf<IrSequenceAccessTerm>());

        var read = (IrSequenceAccessTerm)rule.Value;
        var interpreter = new IrInterpreter(subject.Factory);
        var promoted = interpreter.Evaluate(read.Index, environment).Value!.IntegerNumericValue;

        Assert.That(promoted, Is.EqualTo(new BigInteger(Convert.ToInt64(index, CultureInfo.InvariantCulture))));
        Assert.That(interpreter.Evaluate(compilerIndex.Value, environment).Value!.IntegerNumericValue, Is.EqualTo(promoted));
        Assert.That(interpreter.Evaluate(rule.Throws[0].Condition, environment).Value!.Boolean, Is.EqualTo(nullArray));
        if (nullArray)
        {
            Assert.That(native, Is.TypeOf<NullReferenceException>());
        }
        else
        {
            var boundsFault = interpreter.Evaluate(rule.Throws[1].Condition, environment).Value!.Boolean;
            Assert.That(boundsFault, Is.EqualTo(native is IndexOutOfRangeException));
            if (boundsFault)
            {
                Assert.That(native, Is.TypeOf<IndexOutOfRangeException>());
            }
            else
            {
                Assert.That(native, Is.EqualTo(17));
                Assert.That(interpreter.Evaluate(rule.Value, environment).Value!.IntegerNumericValue, Is.EqualTo(new BigInteger(17)));
            }
        }
        var lowering = subject.Lower();

        Assert.That(lowering.IsExact, Is.True);

        var replay = new IrProgramInterpreter(subject.Factory).Execute(
            lowering.Program,
            global::System
                .Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(bindings[0].Entry, arrayValue)
                .SetItem(bindings[1].Entry, indexValue)
        );

        Assert.That(replay.ConsumedApproximation, Is.False);
        if (native is Exception exception)
        {
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
            Assert.That(
                replay.Exception!.Kind,
                Is.EqualTo(exception is NullReferenceException ? IrExceptionKind.NullReference : IrExceptionKind.IndexOutOfRange)
            );
        }
        else
        {
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(17)));
        }
    }

    [TestCase("bool Target(int[] values, bool index) => values != null && index;", true, FrontendAbstention.UnsupportedType)]
    [TestCase("int Target(int[] values, long index) => values[index];", 0L, FrontendAbstention.UnsupportedOperationKind)]
    public void OwnedArrayReadRetainsBooleanAndWideIndexRejection(string source, object input, FrontendAbstention expected)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(source);

        using var subject = TypedProgramSubject.Create(source);
        int[] values = [17];
        var native = subject.Invoke([values, input]);

        Assert.That(native, Is.EqualTo(input is bool ? true : (object)17));

        var parameters = subject.Context.Parameters;
        var rule = CSharpOperationSemantics.ArrayReadScalar(
            subject.Factory,
            subject.Factory.Variable(parameters[0].Current),
            subject.Factory.Variable(parameters[1].Current)
        );

        Assert.That(rule.Classification.IsExact, Is.False);
        Assert.That(rule.Classification.Abstention, Is.EqualTo(expected));
        Assert.That(rule.Throws, Is.Empty);
        Assert.That(new IrInterpreter(subject.Factory).Evaluate(rule.Value).Value!.Boolean, Is.False);
    }

    [TestCase("string Target(string[] words, long number) => words[number];")]
    [TestCase("string Target(string[] words, long number) => words[number / 10];")]
    [TestCase("string Target(string[] words, long number) => words[number % 10] + words[number / 10];")]
    [TestCase("string Target(long number) => Words[number]; static readonly string[] Words = { \"one\", \"two\" };")]
    public void LongStringArrayReadsLowerInOpaqueBodies(string source)
    {
        using var subject = TypedProgramSubject.Create(source);

        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase(0L, false, null)]
    [TestCase(-1L, false, IrExceptionKind.IndexOutOfRange)]
    [TestCase(1L, false, IrExceptionKind.IndexOutOfRange)]
    [TestCase(0L, true, IrExceptionKind.NullReference)]
    [TestCase(-1L, true, IrExceptionKind.NullReference)]
    [TestCase(4294967296L, false, IrExceptionKind.IndexOutOfRange)]
    [TestCase(long.MinValue, false, IrExceptionKind.IndexOutOfRange)]
    [TestCase(long.MaxValue, true, IrExceptionKind.NullReference)]
    public void LongStringArrayReadsCheckBoundsBeforeNarrowing(long index, bool nullArray, IrExceptionKind? expected)
    {
        using var subject = TypedProgramSubject.Create("string Target(string[] words, long number) => words[number];");
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var array = subject.Context.Parameters[0].Entry;
        var position = subject.Context.Parameters[1].Entry;
        var arrayType = subject.Factory.GetVariableInfo(array).Type;
        var words = nullArray ? subject.Factory.CreateNullValue(arrayType)
            : subject.Factory.CreateSequenceValue(arrayType, [subject.Factory.CreateStringValue("one")]);
        var arguments = global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty
            .Add(array, words).Add(position, subject.Value(position, index));
        foreach (var is32 in new[] { true, false })
        {
            var options = new IrProgramReplayOptions(request =>
                subject.Factory.GetVariableInfo(request.Variable).Type == subject.Factory.BooleanType
                    ? subject.Factory.CreateBooleanValue(is32)
                    : subject.Factory.CreateStringValue("one"));
            var replay = new IrProgramInterpreter(subject.Factory).Execute(lowering.Program, arguments, 1000, options);
            var tooWide = index is < int.MinValue or > int.MaxValue;
            var fault = is32 && tooWide ? IrExceptionKind.Overflow : expected;

            Assert.That(replay.ConsumedApproximation, Is.EqualTo(tooWide || fault == null));
            Assert.That(replay.Status, Is.EqualTo(fault == null ? IrProgramExecutionStatus.Returned : IrProgramExecutionStatus.Exception));
            Assert.That(replay.Exception?.Kind, Is.EqualTo(fault));
        }
    }

    [TestCase("void Target(string[] words, long index) { words[index] = \"x\"; }")]
    [TestCase("void Target(string[] words, long index) { words[index] += \"x\"; }")]
    [TestCase("void Target(string[] words, long index, bool choose) { words[index] = choose ? \"x\" : \"y\"; }")]
    [TestCase("ref string Target(string[] words, long index) => ref words[index];")]
    [TestCase("void Target(string[] words, long index) { Use(ref words[index]); } static void Use(ref string s) { }")]
    public void LongStringArrayWritesAndAddressesRemainUnsupported(string source)
    {
        using var subject = TypedProgramSubject.Create(source);

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase("long", 0L, false, null)]
    [TestCase("long", -1L, false, IrExceptionKind.IndexOutOfRange)]
    [TestCase("long", 1L << 32, false, IrExceptionKind.IndexOutOfRange)]
    [TestCase("long", long.MinValue, true, IrExceptionKind.NullReference)]
    [TestCase("ulong", 0UL, false, null)]
    [TestCase("ulong", 1UL << 32, false, IrExceptionKind.IndexOutOfRange)]
    [TestCase("ulong", 1UL << 63, true, IrExceptionKind.Overflow)]
    [TestCase("ulong", ulong.MaxValue, false, IrExceptionKind.Overflow)]
    public void WideArrayReadsCheckNativeOverflowBeforeNullAndBounds(
        string type, object position, bool nullArray, IrExceptionKind? expected64)
    {
        using var subject = TypedProgramSubject.Create($"int Target(int[] values, {type} index) => values[index];");
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var factory = subject.Factory;
        var array = subject.Context.Parameters[0].Entry;
        var index = subject.Context.Parameters[1].Entry;
        var arrayType = factory.GetVariableInfo(array).Type;
        var input = nullArray ? factory.CreateNullValue(arrayType)
            : factory.CreateSequenceValue(arrayType, [factory.CreateIntegerValue(17)]);
        var arguments = global::System.Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty
            .Add(array, input).Add(index, subject.Value(index, position));
        var tooWide = position is long signed ? signed is < int.MinValue or > int.MaxValue : (ulong)position > int.MaxValue;
        foreach (var is32Bit in new[] { true, false })
        {
            var options = new IrProgramReplayOptions(_ => factory.CreateBooleanValue(is32Bit));
            var replay = new IrProgramInterpreter(factory).Execute(lowering.Program, arguments, 1000, options);
            var expected = is32Bit && tooWide ? IrExceptionKind.Overflow : expected64;
            Assert.That(replay.Status, Is.EqualTo(expected == null ? IrProgramExecutionStatus.Returned : IrProgramExecutionStatus.Exception));
            Assert.That(replay.Exception?.Kind, Is.EqualTo(expected));
            if (expected == null)
            { Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(17)); }
        }
    }

    [Test]
    public void WideArrayReadPinsReceiverBeforeIndexSideEffects()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() { int[] values = { 17 }; int[] other = { 42 }; return values[(values = other).Length - 1L]; }");
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var replay = subject.Execute(lowering, []);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(subject.Invoke([])));
    }

    [Test]
    public void WideArrayReadPreservesTheValueAcrossSourceExpansion()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(long index) => Read(new[] { 17, 42 }, index); static int Read(int[] items, long i) => items[i];");
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var replay = subject.Execute(lowering, [1L]);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(42));
        Assert.That(replay.ConsumedApproximation, Is.False);
    }

    [TestCase(0U, 1)]
    [TestCase(uint.MaxValue, 3)]
    [TestCase(uint.MaxValue, -2)]
    [TestCase(uint.MaxValue, int.MinValue)]
    [TestCase(4U, 9)]
    [TestCase(4U, 0)]
    public void MixedWidthRemainderPreservesArrayBoundsAndDivisionFaults(uint numerator, int divisor)
    {
        using var subject = TypedProgramSubject.Create("int Target(uint n, int d) => new[] { 17, 42, 19 }[n % d];");
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var native = subject.Invoke([numerator, divisor]);
        var replay = subject.Execute(lowering, [numerator, divisor]);

        Assert.That(replay.ConsumedApproximation, Is.False);
        if (native is DivideByZeroException)
        {
            Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.DivideByZero));
        }
        else if (native is IndexOutOfRangeException)
        {
            Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.IndexOutOfRange));
        }
        else
        {
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)native!)));
        }
    }

    [TestCase("int Target(uint n, long d) => new[] { 1, 2 }[n % d];")]
    [TestCase("int Target(long n, int d) => new[] { 1, 2 }[n % d];")]
    [TestCase("int Target(ulong n) => new[] { 1, 2 }[n >> 32];")]
    [TestCase("int Target(ulong n) => new[] { 1, 2 }[n >> 64];")]
    [TestCase("int Target(ulong n, int shift) => new[] { 1, 2 }[n >> shift];")]
    [TestCase("int Target(long n) => new[] { 1, 2 }[n >> 58];")]
    public void WideArrayReadsAcceptArbitraryRemaindersAndShifts(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        using var subject = TypedProgramSubject.Create(source);
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [TestCase(0UL, 58)]
    [TestCase(1UL << 58, 58)]
    [TestCase(ulong.MaxValue, 58)]
    [TestCase(ulong.MaxValue, 63)]
    [TestCase(ulong.MaxValue, 33)]
    [TestCase(0x100000000UL, 33)]
    public void BoundedUnsignedShiftPreservesTheArrayIndex(ulong value, int shift)
    {
        using var subject = TypedProgramSubject.Create($"int Target(ulong n) => new[] {{ 17, 42, 19 }}[n >> {shift}];");
        var lowering = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var native = subject.Invoke([value]);
        var replay = subject.Execute(lowering, [value]);

        Assert.That(replay.ConsumedApproximation, Is.False);
        if (native is IndexOutOfRangeException)
        {
            Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.IndexOutOfRange));
        }
        else
        {
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)native!)));
        }
    }

    [TestCase("int Target(uint n, int d) { int[] a = { 1, 2 }; a[n % d] = 3; return a[0]; }")]
    [TestCase("int Target(ulong n) { int[] a = { 1, 2 }; a[n >> 58] = 3; return a[0]; }")]
    public void WideIndexStoresRemainUnsupported(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        using var subject = TypedProgramSubject.Create(source);

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.False);
    }

    [TestCase(0U, false)]
    [TestCase(uint.MaxValue, true)]
    public async Task OwnedUnsignedArrayReadChecksBoundsBeforeSignedNarrowing(uint index, bool boundsFault)
    {
        using var subject = TypedProgramSubject.Create("int Target(int[] values, uint index) => values[index];");
        int[] values = [17];
        var native = subject.Invoke([values, index]);
        var bindings = subject.Context.Parameters;
        var receiver = subject.Factory.Variable(bindings[0].Current);
        var position = subject.Factory.Variable(bindings[1].Current);
        var elementType = subject.Factory.GetTypeInfo(receiver.Type).ElementType!.Value;
        var arrayValue = subject.Factory.CreateSequenceValue(receiver.Type, [subject.Factory.CreateIntegerValue(elementType, 17L)]);
        var indexValue = subject.Value(bindings[1].Current, index);
        var environment = global::System
            .Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(bindings[0].Current, arrayValue)
            .SetItem(bindings[1].Current, indexValue);
        var tree = subject.Compilation.SyntaxTrees.Single();
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<ElementAccessExpressionSyntax>()
            .Single();
        var access = (IArrayElementReferenceOperation)subject.Compilation.GetSemanticModel(tree).GetOperation(syntax)!;

        Assert.That(access.Indices, Has.Length.EqualTo(1));
        Assert.That(access.Indices[0].Type!.SpecialType, Is.EqualTo(SpecialType.System_UInt32));

        var compilerIndex = new RoslynTotalExpressionLowerer(subject.Context).LowerClause(access.Indices[0]);

        Assert.That(compilerIndex.Classification.IsExact, Is.True);
        Assert.That(subject.Factory.GetTypeInfo(compilerIndex.Value.Type).Width, Is.EqualTo(32));
        Assert.That(subject.Factory.GetTypeInfo(compilerIndex.Value.Type).Signed, Is.False);

        var rule = CSharpOperationSemantics.ArrayReadScalar(subject.Factory, receiver, position);

        Assert.That(rule.Classification.IsExact, Is.True);
        Assert.That(rule.Throws, Has.Length.EqualTo(2));
        Assert.That(rule.Throws[0].Kind, Is.EqualTo(IrExceptionKind.NullReference));
        Assert.That(rule.Throws[1].Kind, Is.EqualTo(IrExceptionKind.IndexOutOfRange));
        Assert.That(rule.Value, Is.TypeOf<IrSequenceAccessTerm>());

        var read = (IrSequenceAccessTerm)rule.Value;

        Assert.That(read.Index.Type, Is.EqualTo(subject.Factory.IntegerType));

        var interpreter = new IrInterpreter(subject.Factory);

        Assert.That(interpreter.Evaluate(compilerIndex.Value, environment).Value!.IntegerNumericValue, Is.EqualTo(new BigInteger(index)));
        Assert.That(interpreter.Evaluate(rule.Throws[0].Condition, environment).Value!.Boolean, Is.False);
        Assert.That(interpreter.Evaluate(rule.Throws[1].Condition, environment).Value!.Boolean, Is.EqualTo(boundsFault));
        Assert.That(
            interpreter.Evaluate(read.Index, environment).Value!.IntegerNumericValue,
            Is.EqualTo(boundsFault ? new BigInteger(-1) : BigInteger.Zero)
        );
        if (boundsFault)
        {
            Assert.That(native, Is.TypeOf<IndexOutOfRangeException>());
        }
        else
        {
            Assert.That(native, Is.EqualTo(17));
            Assert.That(interpreter.Evaluate(rule.Value, environment).Value!.IntegerNumericValue, Is.EqualTo(new BigInteger(17)));
        }
        var lowering = subject.Lower();

        Assert.That(lowering.IsExact, Is.True);

        var replay = new IrProgramInterpreter(subject.Factory).Execute(
            lowering.Program,
            global::System
                .Collections.Immutable.ImmutableDictionary<IrVarId, IrValue>.Empty.SetItem(bindings[0].Entry, arrayValue)
                .SetItem(bindings[1].Entry, indexValue)
        );

        Assert.That(replay.ConsumedApproximation, Is.False);
        if (boundsFault)
        {
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
            Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.IndexOutOfRange));
        }
        else
        {
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger(17)));
        }
    }
}
