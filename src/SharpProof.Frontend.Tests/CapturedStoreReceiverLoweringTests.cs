using System.Collections.Immutable;
using System.Numerics;
using NUnit.Framework;
using SharpProof.Compiler.Semantics;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class CapturedStoreReceiverLoweringTests
{
    private const string Types =
        "public sealed class K { public int Q { get; set; } public int Z; public K? Next { get; set; } private int at; "
        + "public int this[int i] { get => at + i; set => at = value * 10 + i; } } "
        + "public struct Sv { public int N { get; set; } } "
        + "public static class Held { public static K I; static Held() { I = new K(); System.Console.WriteLine(); } } "
        + "public static class BeforeFieldInitHeld { public static K I = Create(); private static K Create() { System.Console.WriteLine(); return new K(); } }";

    [TestCase("var a = new K(); var c = new K(); var p = a; p.Q = ((p = c) != null && true) ? 1 : 2; return a.Q * 10 + c.Q;")]
    [TestCase("var a = new K(); var c = new K(); var p = a; p.Z = ((p = c) != null && false) ? 1 : 2; return a.Z * 10 + c.Z;")]
    [TestCase(
        "var a = new K { Next = new K() }; var other = new K(); var old = a.Next; a.Next.Q = ((a.Next = other) != null && true) ? 1 : 2; return old.Q * 10 + a.Next.Q;"
    )]
    [TestCase(
        "var a = new K { Next = new K() }; var other = new K(); var old = a.Next; a.Next.Z = ((a.Next = other) != null && true) ? 1 : 2; return old.Z * 10 + a.Next.Z;"
    )]
    [TestCase("int i = 0; var k = new K(); k.Q = i++ == 0 ? 7 : 8; return k.Q * 10 + i;")]
    [TestCase("int i = 0; var k = new K(); k.Z = i++ == 0 ? 7 : 8; return k.Z * 10 + i;")]
    [TestCase("var s = new Sv(); var previous = s; int i = 0; s.N = i++ == 0 ? 1 : 2; return s.N * 100 + previous.N * 10 + i;")]
    [TestCase("var s = new Sv(); s.N = 3; var previous = s; s.N = (s.N = 5) > 4 ? 1 : 2; return s.N * 10 + previous.N;")]
    public void AStoreThroughAReceiverWithABranchingValueRunsLikeTheCompiledCode(string body)
    {
        RunsLikeTheCompiledCode(body, opaqueCalls: false);
    }

    [TestCase(
        "var a = new K(); var c = new K(); var p = a; int i = 1; p[i++] = ((p = c) != null && i++ > 0) ? 7 : 8; return a[0] * 1000 + c[0] * 10 + i;"
    )]
    [TestCase("var a = new byte[2]; int i = 0; a[i++] = i++ == 1 ? (byte)7 : (byte)8; return a[0] * 10 + i;")]
    [TestCase("var a = new short[2]; int i = 0; a[i++] = i++ == 1 ? (short)7 : (short)8; return a[0] * 10 + i;")]
    [TestCase("var a = new bool[2]; int i = 0; a[i++] = i == 1 ? true : false; return a[0] ? i : -1;")]
    [TestCase(
        "var a = new long[2]; var saved = a; int i = 0; a[i] = (a = new long[2]) != null && (i = 1) == 1 ? 9L : 7L; return (int)(saved[0] * 10 + a[1]);"
    )]
    [TestCase(
        "var a = new int[2]; var saved = a; int i = 0; a[i] = (a = new int[2]) != null && (i = 1) == 1 ? 9 : 7; return saved[0] * 10 + a[1];"
    )]
    [TestCase("var a = new int[2]; a[0] = 6; int n = a[1] = a[0] == 6 ? a[0] + 1 : 0; return n * 10 + a[1];")]
    public void AnIndexerStoreWithABranchingValueRunsLikeTheCompiledCode(string body)
    {
        RunsLikeTheCompiledCode(body, opaqueCalls: true);
    }

    [TestCase("var a = new[] { 3 }; a[0] += h ? (a[0] = 5) : 1; return a[0];", true)]
    [TestCase("var a = new[] { 3 }; a[0] += h ? (a[0] = 5) : 1; return a[0];", false)]
    [TestCase("var a = new[] { 3 }; ref int slot = ref a[0]; slot += h ? (a[0] = 5) : 1; return slot;", true)]
    [TestCase("int n = 3; ref int slot = ref n; slot += h ? (n = 5) : 1; return n;", true)]
    [TestCase("var a = new[] { 3, 5 }; int i = 0; ref int slot = ref a[i++]; slot ^= h ? (a[0] = 5) : 1; return a[0] * 10 + i;", true)]
    [TestCase("var a = new[] { 3, 5 }; int i = 0; ref int slot = ref a[i++]; slot ^= h ? (a[0] = 5) : 1; return a[0] * 10 + i;", false)]
    [TestCase("var a = new[] { 8 }; int i = 0; (a[i++]) ^= h ? (a[0] = 3) : 1; return a[0] * 10 + i;", true)]
    [TestCase("var a = new[] { 12 }; int n = 0; try { a[1] /= h ? (n = 2) : 1; } catch (System.IndexOutOfRangeException) { return n; } return -1;", true)]
    [TestCase("var a = new[] { 12 }; int n = 0; try { a[1] = h ? (n = 2) : 1; } catch (System.IndexOutOfRangeException) { return n; } return -1;", true)]
    public void CapturedLocationAndOldValuePrecedeOnlyTheRequiredOperandEffects(string body, bool flag)
    {
        using var subject = TypedProgramSubject.Create("int Target(bool h) { " + body + " }");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var result = subject.Execute(lowered, [flag]);
        Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(result.ConsumedApproximation, Is.False);
        Assert.That(result.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)subject.Invoke([flag])!)));
    }

    [TestCase("/=")]
    [TestCase("=")]
    public void CallerArrayFaultsPreserveTheStorePhase(string assignment)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int[] a, int i, bool h) { " +
            "SharpProof.Attributes.Contract.Ensures(SharpProof.Attributes.Contract.Result<int>() == -1 || SharpProof.Attributes.Contract.Result<int>() == 0); " +
            "SharpProof.Attributes.Contract.Ensures(SharpProof.Attributes.Contract.Result<int>() == -1 || SharpProof.Attributes.Contract.Result<int>() == (h ? 2 : 0)); " +
            "int n = 0; try { a[i] " + assignment + " h ? (n = 2) : 1; } " +
            "catch (System.NullReferenceException) { return n; } catch (System.IndexOutOfRangeException) { return n; } return -1; }",
            references: TestMetadataReferences.WithSharpProof);
        var binding = new TotalContractBinder(subject.Compilation, subject.Factory).BindTotal(subject.Context);
        Assert.That(binding.IsSuccess, Is.True, binding.Failure.ToString());
        Assert.That(binding.Clauses, Has.Length.EqualTo(2));
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var factory = subject.Factory;
        var parameters = subject.Context.Parameters;
        var arrayType = factory.GetVariableInfo(parameters[0].Entry).Type;
        var elementType = factory.GetTypeInfo(arrayType).ElementType!.Value;
        int[]?[] arrays = [null, [], [3], [int.MaxValue, int.MinValue], [int.MinValue, -1], [3, 5, 8]];
        foreach (var values in arrays)
        {
            foreach (var index in new[] { -1, 0, 1, 2, int.MaxValue })
            {
                foreach (var flag in new[] { false, true })
                {
                    var array = values == null ? factory.CreateNullValue(arrayType) :
                        factory.CreateSequenceValue(arrayType, values.Select(value => factory.CreateIntegerValue(elementType, value)));
                    var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty
                        .Add(parameters[0].Entry, array)
                        .Add(parameters[1].Entry, subject.Value(parameters[1].Entry, index))
                        .Add(parameters[2].Entry, subject.Value(parameters[2].Entry, flag));
                    var result = new IrProgramInterpreter(factory).Execute(lowered.Program, inputs);
                    var expected = subject.Invoke([values?.Clone()!, index, flag]);
                    Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), result.Unsupported?.Detail);
                    Assert.That(result.ConsumedApproximation, Is.False);
                    Assert.That(result.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)expected!)));
                }
            }
        }
    }

    private static void RunsLikeTheCompiledCode(string body, bool opaqueCalls)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", Types);
        var expected = subject.Invoke([]);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var execution = subject.Execute(lowering, []);
        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(
            execution.ReturnValue!.IntegerNumericValue,
            Is.EqualTo(new BigInteger(System.Convert.ToInt32(expected, System.Globalization.CultureInfo.InvariantCulture)))
        );
    }

    [TestCase("void Target(K k, bool x) { k.Q = x ? 1 : 2; }", true)]
    [TestCase("void Target(K k, bool x) { k.Z = x ? 1 : 2; }", true)]
    [TestCase("void Target(K k, bool x, K j) { k.Next = x ? j : null; }", true)]
    [TestCase("void Target(K k, bool x) { k.Next.Q = x ? 1 : 2; }", true)]
    [TestCase("void Target(K k, bool x) { k.Next.Z = x ? 1 : 2; }", true)]
    [TestCase("void Target(K[] ks, bool x) { ks[0].Q = x ? 1 : 2; }", true)]
    [TestCase("void Target(string[] a, int i, bool x) { a[i] = x ? \"a\" : \"b\"; }", true)]
    [TestCase("void Target(byte[] a, int i, bool x) { a[i] = x ? (byte)1 : (byte)2; }", true)]
    [TestCase("void Target(int[] a, int i, bool x) { a[i] = x ? 1 : 2; }", true)]
    [TestCase("void Target(int[] a, bool x) { a[(int)((dynamic)a).GetIndex()] = x ? 1 : 2; }", true)]
    [TestCase("void Target(int[] a, bool x) { a[(int)((dynamic)a).GetIndex(ref a)] = x ? 1 : 2; }", true)]
    [TestCase("void Target(double[][] rows, int i, bool x) { rows[0][i] = x ? 1.0 : 2.0; }", true)]
    [TestCase("void Target(double[][] rows, int i, double? x) { rows[0][i] = x ?? 0; }", true)]
    [TestCase("void Target(float[] a, int i, bool x) { a[i] = x ? 1f : 2f; }", true)]
    [TestCase("void Target(decimal[] a, int i, bool x, decimal l, decimal r) { a[i] = x ? l : r; }", true)]
    [TestCase("void Target(uint[] a, int i, bool x) { a[i] = x ? 1u : 2u; }", true)]
    [TestCase("void Target(double[,] a, bool x) { a[0, 0] = x ? 1.0 : 2.0; }", true)]
    [TestCase("void Target(double[] a, bool x) { a[0] += x ? 1.0 : 2.0; }", true)]
    [TestCase("void Target(byte[,] a, bool x) { a[0, 0] = x ? (byte)1 : (byte)2; }", true)]
    [TestCase("void Target(int[] a, bool x) { a[0] += x ? 1 : 2; }", true)]
    [TestCase("void Target(string[] a, bool x) { a[0] += x ? \"a\" : \"b\"; }", true)]
    [TestCase("void Target(double[] a, bool x) { a[^1] = x ? 1.0 : 2.0; }", true)]
    [TestCase("void Target(float[,] a, int i, int j, bool x) { a[i, j] = x ? 1f : 2f; }", true)]
    [TestCase("void Target(Sv[] a, bool x, Sv s) { a[0] = x ? s : default; }", true)]
    [TestCase("string Target(string[] a, int i, string x) => a[i++] = x ?? \"b\";", true)]
    [TestCase("void Target(string[] a, string[] b, int i) { a[i] = (a = b) == b && (i = 1) == 1 ? \"a\" : \"b\"; }", true)]
    [TestCase("void Target(string[] a, int i, bool x) { a[i] = x ? a[i] : null; }", true)]
    [TestCase("void Target(string[] a, bool x) { ((string[])((dynamic)a).GetArray())[0] = x ? \"a\" : \"b\"; }", true)]
    [TestCase("void Target(string[] a, bool x) { ((string[])((dynamic)a).GetArray(ref a))[0] = x ? \"a\" : \"b\"; }", true)]
    [TestCase("void Target(string[] a, bool x) { a[(int)((dynamic)a).GetIndex()] = x ? \"a\" : \"b\"; }", true)]
    [TestCase("void Target(string[] a, bool x) { a[(int)((dynamic)a).GetIndex(ref a)] = x ? \"a\" : \"b\"; }", true)]
    [TestCase("void Target(string[,] a, bool x) { a[0, 0] = x ? \"a\" : \"b\"; }", true)]
    [TestCase("void Target(int?[] a, bool x) { a[0] = x ? 1 : null; }", true)]
    [TestCase("void Target(double?[,] a, int i, int j, bool x) { a[i, j] = x ? null : 1.0; }", true)]
    [TestCase("void Target(int?[,,] a, bool x) { a[0, 0, 0] = x ? null : 1; }", true)]
    [TestCase("void Target(int?[,] a, bool x) { a[0, (int)((dynamic)a).GetIndex()] = x ? 1 : null; }", true)]
    [TestCase("void Target(int?[,] a, bool x) { a[0, (int)((dynamic)a).GetIndex(ref a)] = x ? 1 : null; }", true)]
    [TestCase("void Target(System.Guid?[,] a, bool x, System.Guid value) { a[0, 0] = x ? value : null; }", true)]
    [TestCase("void Target(object[] a, bool x) { a[0] = x ? \"a\" : \"b\"; }", true)]
    [TestCase("void Target(K[] a, bool x, K k) { a[0] = x ? k : null; }", true)]
    [TestCase("void Target(K[] a, K x, K y) { a[0] = x ?? y; }", true)]
    [TestCase("void Target(System.IDisposable[] a, System.IDisposable x, System.IDisposable y) { a[0] = x ?? y; }", true)]
    [TestCase("void Target(System.Action[] a, System.Action x, System.Action y) { a[0] = x ?? y; }", true)]
    [TestCase("void Target(object[][] a, object[] x, object[] y) { a[0] = x ?? y; }", true)]
    [TestCase("void Target(K[] a, K[] b, bool x, K k) { (x ? ref a[0] : ref b[0]) = k ?? new K(); }", false)]
    [TestCase(
        "void Target(System.Linq.Expressions.ParameterExpression[] a, System.Linq.Expressions.ParameterExpression x, "
        + "System.Linq.Expressions.ParameterExpression y) { a[0] = x ?? y; a[1] = y ?? x; }",
        true
    )]
    [TestCase("void Target(K k, K c, bool x) { var p = k; p.Q = ((p = c) != null && x) ? 1 : 2; }", true)]
    [TestCase("void Target(bool x) { Held.I.Q = x ? 1 : 2; }", true)]
    [TestCase("void Target(bool x) { Held.I.Z = x ? 1 : 2; }", true)]
    [TestCase("void Target(bool x) { BeforeFieldInitHeld.I.Q = x ? 1 : 2; }", true, true)]
    [TestCase("void Target(bool x) { BeforeFieldInitHeld.I.Z = x ? 1 : 2; }", true, true)]
    [TestCase("void Target(bool x) { System.Console.WriteLine(); BeforeFieldInitHeld.I.Q = x ? 1 : 2; }", false)]
    [TestCase("void Target(System.Func<K> f, bool x) { f().Q = x ? 1 : 2; }", true)]
    [TestCase("void Target(System.Func<K> f, bool x) { f().Z = x ? 1 : 2; }", true)]
    [TestCase("void Target(K k, K j, bool x, bool y) { (x ? k : j).Q = y ? 1 : 2; }", true)]
    [TestCase("void Target(Sv s, bool x) { s.N = x ? 1 : 2; }", true)]
    [TestCase("void Target(System.Collections.Generic.Dictionary<string, K> d, string k, K j, bool x) { d[k] = x ? j : null; }", true)]
    [TestCase("void Target(System.Collections.Generic.IDictionary<string, K> d, string k, K j) { d[k] = j ?? d[k]; }", true)]
    [TestCase("void Target(System.Collections.Generic.List<K> d, int i, K j, bool x) { d[i + 1] = x ? j : null; }", true)]
    [TestCase("void Target(System.Collections.Generic.Dictionary<string, K> d, string k, K j) { d[k] ??= j; }", true)]
    [TestCase("void Target(System.ArraySegment<K> s, K j, bool x) { s[0] = x ? j : null; }", false)]
    [TestCase("void Target(bool x) { BeforeFieldInitHeld.I[0] = x ? 1 : 2; }", true, true)]
    [TestCase(
        "void Target(System.Collections.Generic.Dictionary<K, K> d, K j, bool x) { d[BeforeFieldInitHeld.I] = x ? j : null; }",
        false
    )]
    [TestCase("void Target(K k, bool x) { k.Q += x ? 1 : 2; }", true)]
    public void ABranchingStoreRequiresAnAddressableReceiver(
        string member, bool admitted, bool leadingInitialization = false)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Types);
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

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (leadingInitialization)
        {
            var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions)
                .OrderBy(static instruction => instruction.Id.Value).ToArray();
            var initializer = instructions.OfType<IrCallInstruction>().First();
            var read = instructions.OfType<IrHavocInstruction>().Single(havoc => IrOperationSites.ReadsStaticField(subject.Factory, havoc.Operation));
            Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
            Assert.That(IrOpaqueCallSite.Effects(subject.Factory, initializer.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
            Assert.That(initializer.Id.Value, Is.LessThan(read.Id.Value));
            Assert.That(instructions.OfType<IrBranchInstruction>().Any(branch => branch.Id.Value > read.Id.Value), Is.True);
        }
    }

    [TestCase("void Target(string[] a, int i, bool x) { a[i] = x ? \"a\" : \"b\"; }", false)]
    [TestCase("void Target(string[] a, int i, bool x) { a[i] = x ? \"a\" : \"b\"; }", true)]
    [TestCase("string Target(string[] a, int i, string x) => a[i++] = x ?? \"b\";", null)]
    [TestCase("string Target(string[] a, int i, string x) => a[i++] = x ?? \"b\";", "value")]
    public void StringStoresUpdateTheCapturedSlotInTheCallerHeap(string member, object? argument)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var factory = subject.Factory;
        var parameters = subject.Context.Parameters;
        var type = factory.GetVariableInfo(parameters[0].Entry).Type;
        var value = argument switch
        {
            bool flag => factory.CreateBooleanValue(flag),
            string text => factory.CreateStringValue(text),
            _ => factory.CreateNullValue(factory.StringType),
        };
        foreach (var initial in new string?[][] { [null], [null, "untouched"] })
        {
            var native = initial.ToArray();
            var expected = subject.Invoke([native, 0, argument!]);
            var array = factory.CreateSequenceValue(type, initial.Select(item =>
                item == null ? factory.CreateNullValue(factory.StringType) : factory.CreateStringValue(item)));
            var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty
                .Add(parameters[0].Entry, array)
                .Add(parameters[1].Entry, factory.CreateIntegerValue(0))
                .Add(parameters[2].Entry, value);
            var replay = new IrProgramInterpreter(factory).Execute(lowering.Program, inputs);

            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue?.Payload, Is.EqualTo(expected));
            for (var index = 0; index < native.Length; index++)
            {
                Assert.That(replay.Heap!.TryReadElement(array, index, out var stored), Is.True);
                Assert.That(stored.Payload, Is.EqualTo(native[index]));
            }
        }
    }

    [TestCase("K", true)]
    [TestCase("object", false)]
    [TestCase("System.Func<object>", false)]
    public void ReferenceStoresRequireACompatibleRuntimeElementType(string element, bool hasSlot)
    {
        using var subject = TypedProgramSubject.Create($"void Target({element}[] a, {element} value) {{ a[0] = value; }}", Types);
        var lowering = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var write = instructions.OfType<IrWriteInstruction>().Single(item => item.Region == IrWriteRegion.Element);
        Assert.That(write.IsElementStore, Is.EqualTo(hasSlot));
        Assert.That(instructions.OfType<IrThrowInstruction>().Any(item => item.ExceptionKind == IrExceptionKind.Unknown),
            Is.EqualTo(!hasSlot));
    }

    [Test]
    public void ACalleesStoreBinds()
    {
        const string member = "int Target(Box box, K k, bool b) { box.Run(k, b); return 0; }";
        const string types =
            "public sealed class K { public int Q { get; set; } } "
            + "public sealed class Box { public void Run(K k, bool b) { k.Q = b ? 1 : 2; } }";
        using var subject = TypedProgramSubject.Create(member, types);
        var session = TotalSourceCallSession.CreatePrepared(
            subject.Compilation,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
        var lowered = new RoslynTotalProgramLowerer(subject.Context, TestContext.CurrentContext.CancellationToken, session).Lower(
            subject.Graph
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void ABodyWhoseCalleesStoresExceedTheWorkStillLowers()
    {
        var statements = string.Concat(Enumerable.Repeat("x++; ", 150));
        var calls = string.Join(" + ", Enumerable.Repeat("box.Run(k, b, x)", 40));
        var member = "int Target(Box box, K k, bool b, int x) { return " + calls + "; }";
        var types =
            "public sealed class K { public int Q { get; set; } } "
            + "public sealed class Box { public int Run(K k, bool b, int x) { k.Q = b ? 1 : 2; "
            + statements
            + "return x; } }";
        using var subject = TypedProgramSubject.Create(member, types);
        using var retried = TypedProgramSubject.Create(member, types);
        var lowering = RoslynProgramLowering.LowerCandidate(
            retried.Graph,
            retried.Context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void AwaitedCalleesHoldingStoresStillLowerWhenTheyExceedTheWork()
    {
        var statements = string.Concat(Enumerable.Repeat("x++; ", 600));
        var plain = string.Concat(Enumerable.Repeat("x = box.Plain(x); ", 20));
        var stored = string.Concat(Enumerable.Repeat("x += await box.Stored(k, b, x); ", 20));
        var member = "async System.Threading.Tasks.Task<int> Target(Box box, K k, bool b, int x) { " + plain + stored + "return x; }";
        var types =
            "public sealed class K { public int Q { get; set; } } public sealed class Box { "
            + "public int Plain(int x) { "
            + statements
            + "return x; } "
            + "public async System.Threading.Tasks.Task<int> Stored(K k, bool b, int x) { k.Q = b ? 1 : 2; "
            + statements
            + "await System.Threading.Tasks.Task.Yield(); return x; } }";
        using var subject = TypedProgramSubject.Create(member, types);
        TotalLoweringContext Retrying()
        {
            return new(subject.Factory, subject.Context.Target)
            {
                AdmitsUnknownInitializerCalls = true,
                AdmitsReferenceParameters = true,
                AdmitsAsync = true,
            };
        }
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            Retrying(),
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }
}
