using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class SpanElementAndFloatingLoweringTests
{
    [TestCase("void Target(System.Span<double> s, int i) { s[i] = 1; }")]
    [TestCase("void Target(System.Span<byte> s, byte b) { s[^1] = b; }")]
    [TestCase("void Target(System.Span<byte> s, byte b) { s[^1] |= b; }")]
    [TestCase("byte Target(System.Span<byte> s, byte b) => s[^1] |= b;")]
    [TestCase("void Target(System.Span<int> s) { s[^1] = 1; }")]
    [TestCase("void Target(System.Span<byte> s, byte b) { s[^2] = b; }")]
    [TestCase("void Target(System.Span<byte> s, int i) { s[^i] |= 8; }")]
    [TestCase("void Target(System.Span<int> s, int i) { s[^1] = i; }")]
    [TestCase("void Target(System.Span<byte> s, byte b) { s[^1] += b; }")]
    [TestCase(
        "void Target(System.Span<byte> s, byte[] bytes) { System.MemoryExtensions.CopyTo(bytes, s); s[^1] = checked((byte)bytes.Length); }"
    )]
    [TestCase(
        "void Target(Writer w) { w.Written[^1] |= 8; } public sealed class Writer { public System.Span<byte> Written => new byte[4]; }"
    )]
    [TestCase("void Target(System.Span<double> s, int i, bool b) { s[i] = b ? 1 : 2; }")]
    [TestCase("void Target(System.Span<string> s, int i) { s[i] ??= \"a\"; }")]
    [TestCase("int Target(System.Span<int> s, int i) { s[i] += 2; ++s[i]; return s[i]++; }")]
    [TestCase("void Target(System.Span<int> s, bool b) { s[0] += b ? 1 : 2; }")]
    [TestCase("void Target(System.Span<double> s, bool b) { s[0] += b ? 1 : 2; }")]
    [TestCase("void Target(System.Span<int> s, bool b) { foreach (ref int v in s) { v += b ? 1 : 2; } }")]
    [TestCase("void Target(System.Span<int> s, bool b) { var e = s.GetEnumerator(); e.MoveNext(); e.Current += b ? 1 : 2; }")]
    [TestCase("double Target(System.Span<double> s, System.ReadOnlySpan<double> r, int i) { s[i] *= r[i]; s[i]--; return s[i] + r[i]; }")]
    [TestCase("System.DateTime Target(System.Span<System.DateTime> s) { var value = s[0]; return s[1]; }")]
    [TestCase("bool Target(System.Span<System.DateTime> s) => Use(s[0]); private static bool Use(System.DateTime value) => true;")]
    [TestCase("bool Target(float x) => x is < 0 or > 1 and not 2 || x is 3;")]
    [TestCase("float[] Target(float communityRating, float criticRating) => new[] { communityRating, criticRating };")]
    [TestCase("float[] Target(float hue) => new[] { hue + 1.0f / 3.0f, hue, hue - 1.0f / 3.0f };")]
    [TestCase("float[] Target() => new float[] { 0, 0, 0 };")]
    [TestCase("float[] Target() => new[] { +2f, 0f, 0f, 0f, -1f, 0f, 0f, 0f, -1f };")]
    [TestCase("float[] Target() => new[] { float.NaN, float.PositiveInfinity, -0f };")]
    [TestCase("bool Target(double x) { x += 1; x++; return -x < +x; }")]
    [TestCase("double? Target(double? x) { x += 1.0; return x; }")]
    [TestCase("double? Target(double? x, double y) { x *= y; x -= y; return x; }")]
    [TestCase("float? Target(float? x, float? y) { float? result = x; result %= y; return result; }")]
    [TestCase("double? Target(double? x, bool flag) { checked { x /= flag ? 0.0 : 1.0; } return x; }")]
    [TestCase("double[] Target() => new double[] { 1d };")]
    [TestCase("double[] Target() => new double[] { 3, 3 };")]
    [TestCase("double[] Target(double result) => new[] { result };")]
    [TestCase("double[] Target() => new[] { double.NaN, double.PositiveInfinity, -0d };")]
    [TestCase("double Target(double? x) => (x * 2) ?? 0;")]
    [TestCase("decimal Target(decimal? x) => (x * 2) ?? 0;")]
    [TestCase("int Target() { System.Span<byte> s = stackalloc byte[64]; return s.Length; }")]
    [TestCase("void Target(int n) { System.Span<byte> s = stackalloc byte[n]; s[0] = 1; }")]
    [TestCase("void Target(int n) { System.Span<byte> s = stackalloc byte[(n)]; }")]
    [TestCase("void Target() { System.ReadOnlySpan<char> s = stackalloc[] { ',', ';' }; }")]
    [TestCase("void Target(int x) { System.Span<int> s = stackalloc int[] { x, x + 1 }; }")]
    [TestCase("void Target(int n) { System.Span<char> s = n < 128 ? stackalloc char[n] : new char[n]; }")]
    [TestCase("void Target(bool b) { System.Span<byte> s = stackalloc byte[b ? 4 : 8]; }")]
    [TestCase("int Target() { System.Span<byte> s = stackalloc byte[64]; return s.Length; }")]
    [TestCase("void Target(int n) { System.Span<byte> s = stackalloc byte[n]; s[0] = 1; }")]
    [TestCase("void Target(int n) { System.Span<byte> s = stackalloc byte[(n)]; }")]
    [TestCase("void Target() { System.ReadOnlySpan<char> s = stackalloc[] { ',', ';' }; }")]
    [TestCase("void Target(int x) { System.Span<int> s = stackalloc int[] { x, x + 1 }; }")]
    [TestCase("void Target(int n) { System.Span<char> s = n < 128 ? stackalloc char[n] : new char[n]; }")]
    [TestCase("void Target(bool b) { System.Span<byte> s = stackalloc byte[b ? 4 : 8]; }")]
    [TestCase("int Target() => Make(); private static int Make() { System.Span<byte> s = stackalloc byte[4]; return 1; }")]
    [TestCase("double[,] Target() => new double[,] { { 1, 2 }, { 3, 4 } };")]
    [TestCase("double[,] Target(double x) => new double[,] { { 1d, x } };")]
    [TestCase("double[,] Target(double c, double s) => new[,] { { c, -s }, { s, c } };")]
    [TestCase("int[,] Target() => new int[,] { { 1, 2 }, { 3, System.Console.Read() } };")]
    [TestCase("float[,] Target() => new float[,] { { 1f, 2f } };")]
    [TestCase("int[,] Target() => new[,] { { 1, 2 }, { 3, 4 } };")]
    [TestCase("string[,] Target() => new string[,] { { \"first\", null } };")]
    [TestCase("int Target(System.Span<int> s, nint x) => s[(int)x];")]
    [TestCase("void Target(nint x) { System.Span<byte> s = stackalloc byte[(int)x]; }")]
    [TestCase("int Target(System.Span<int> s, nint x) => s.Slice((int)(x + 1))[0];")]
    [TestCase("int Target(System.Span<int> s, nint x) => s[(int)(x + 1)];")]
    [TestCase("void Target(System.Span<int> s, nint x) { s[(int)(x + 1)] = 1; }")]
    [TestCase("void Target(System.Span<int> s, nint x) { s[0] = (int)(x + 1); }")]
    [TestCase("void Target(System.Span<int> s, nint x, bool b) { s[(int)(x + 1)] = b ? 1 : 2; }")]
    [TestCase("void Target(System.Span<int> s, nint x) { s[(int)(x + 1)]++; }")]
    [TestCase("void Target(System.Span<int> s, nint x) { s[0] += (int)(x + 1); }")]
    [TestCase("bool Target(nint x) => (double)(int)(x + 1) is > 1;")]
    [TestCase("double[] Target(nint x) => new double[] { 1d, (int)(x + 1) };")]
    [TestCase("float[] Target(nint x) => new float[] { 1f, (int)(x + 1) };")]
    [TestCase("int[,] Target(nint x) => new int[,] { { 1, 2 }, { 3, (int)(x + 1) } };")]
    [TestCase("void Target(nint x) { System.Span<byte> s = stackalloc byte[(int)(x + 1)]; }")]
    [TestCase("void Target(System.Span<byte> s, nint n) { s[^1] = (byte)(n + 1); }")]
    [TestCase("void Target(nint x) { System.Span<int> s = stackalloc int[] { (int)(x + 1) }; }")]
    [TestCase("void Target(nint x) { System.Span<byte> s = stackalloc byte[(int)(x + 1)]; }")]
    [TestCase("void Target(nint x) { System.Span<int> s = stackalloc int[] { (int)(x + 1) }; }")]
    [TestCase("void Target(System.Span<int> s) { ref var r = ref s[0]; r = 1; }")]
    [TestCase("void Target(System.Span<int> s) { System.Threading.Interlocked.Increment(ref s[0]); }")]
    [TestCase("string Target(System.Span<System.DateTime> s) => s[0].ToString();")]
    [TestCase("int Target(System.Span<System.DateTime> s) => s[0].Year;")]
    [TestCase("long Target(System.Span<System.TimeSpan> s) => s[0].Ticks;")]
    [TestCase("int Target(System.Span<System.Collections.Generic.KeyValuePair<int, string>> s) => s[0].Key;")]
    [TestCase("bool Target(System.Span<int?> s) => s[0].HasValue;")]
    [TestCase("int Target(System.Span<(int count, long total)> s) => s[0].count;")]
    [TestCase("int Target(System.Span<Item> s) => s[0].Value; public struct Item { public int Value; }")]
    [TestCase("int Target(System.Span<Item> s) => s[0].Get(); public struct Item { public int Value; public readonly int Get() => Value; }")]
    [TestCase("int Target(System.Span<Item> s) => s[0].Prop; public struct Item { public int Value; public readonly int Prop => Value; }")]
    [TestCase(
        "int Target(System.Span<Outer> s) => s[0].Sub.X; public struct Inner { public int X; } public struct Outer { public Inner Sub; public int Y; }"
    )]
    [TestCase(
        "int Target(System.Span<Outer> s) => Use(s[0].Sub); private static int Use(Inner i) => i.X; public struct Inner { public int X; } public struct Outer { public Inner Sub; }"
    )]
    [TestCase(
        "int Target(System.Span<Outer> s) => s[0].Sub.ReadOnlyRead(); public struct Inner { public int X; public readonly int ReadOnlyRead() => X; } public struct Outer { public Inner Sub; }"
    )]
    [TestCase(
        "int Target(System.Span<Outer> s) => s[0].Sub.X switch { 0 => 1, _ => 2 }; public struct Inner { public int X; } public struct Outer { public Inner Sub; }"
    )]
    [TestCase(
        "int Target(System.Span<Outer> s) { var t = (s[0].Sub.X, s[0].Y); return t.Item1 + t.Item2; } public struct Inner { public int X; } public struct Outer { public Inner Sub; public int Y; }"
    )]
    public void SpanElementsAndFloatingOperatorsLower(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
    }

    [TestCase(0, false, 1)]
    [TestCase(64, false, 65)]
    [TestCase(-1, true, 0)]
    [TestCase(int.MaxValue, true, int.MinValue)]
    [TestCase(0, true, 0, "System.Span<System.TimeSpan> buffer = stackalloc System.TimeSpan[] { new System.TimeSpan(n++) };")]
    public void StackAllocationChecksTheValueBeforePostIncrement(
        int size, bool canFault, int expected, string allocation = "System.Span<byte> buffer = stackalloc byte[(n++)];")
    {
        using var subject = TypedProgramSubject.Create("int Target(int n) { " + allocation + " return n; }");
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var parameter = subject.Context.Parameters.Single();
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(parameter.Entry, subject.Value(parameter.Entry, size));
        var factory = subject.Factory;
        var options = new IrProgramReplayOptions(request =>
        {
            var type = factory.GetVariableInfo(request.Variable).Type;
            return type == factory.BooleanType ? factory.CreateBooleanValue(true) : factory.GetTypeInfo(type).CreateDefaultValue(factory);
        });
        var replay = new IrProgramInterpreter(factory).Execute(
            lowered.Program, inputs, 1000, options, TestContext.CurrentContext.CancellationToken
        );
        Assert.That(replay.Status, Is.EqualTo(canFault ? IrProgramExecutionStatus.Exception : IrProgramExecutionStatus.Returned));
        Assert.That(replay.GetCurrentValue(parameter.Current)!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
    }

    [TestCase("void Target(System.Span<int> s, int i) { s[^i] = i; }")]
    [TestCase("int Target(System.Span<int> s, int i) => s[^i]++;")]
    [TestCase("int Target(System.Span<int> s, System.Index index) => s[index] += 4;")]
    [TestCase("int Target(System.Span<int> s, int i) => checked(s[^i] += 2);")]
    public void ImplicitSpanMutationRetainsReadAndWriteEffects(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var calls = result.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>().Select(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation));
        Assert.That(calls, Is.EqualTo(new[] { IrOpaqueCallEffects.Reads | IrOpaqueCallEffects.Throws, IrOpaqueCallEffects.Writes }));
    }

    [TestCase("void Target(System.Span<int> s) { N(ref s[0]); } private static void N(ref int x) { x = 1; }")]
    [TestCase("void Target(System.Span<Item> s) { s[0].Value = 1; } public struct Item { public int Value; }")]
    [TestCase("void Target(System.Span<Item> s) { s[0].Value++; } public struct Item { public int Value; }")]
    [TestCase("void Target(System.Span<Item> s, bool flag) { s[0].Value += flag ? 1 : 2; } public struct Item { public int Value; }")]
    [TestCase("int Target(System.Span<Item> s) => s[0].Get(); public struct Item { public int Value; public int Get() => ++Value; }")]
    [TestCase("int Target(System.Span<Item> s) => s[0].Count; public struct Item { public int Value; public int Count { get { return ++Value; } } }")]
    [TestCase("void Target(System.Span<Item> s) { Set(ref s[0].Value); } static void Set(ref int x) { x = 1; } public struct Item { public int Value; }")]
    [TestCase("void Target(System.Span<Outer> s) { s[0].Sub.X = 1; } public struct Inner { public int X; } public struct Outer { public Inner Sub; }")]
    [TestCase("void Target(System.Span<string> s) { s[0] += \"a\"; }")]
    [TestCase("bool Target(double x) => x is double v;")]
    [TestCase("void Target(System.Span<int> s) { N(s[0]); } private static void N(in int x) { }")]
    [TestCase("void Target(System.Span<int> s) { N(in s[0]); } private static void N(in int x) { }")]
    [TestCase(
        "void Target(System.Span<Outer> s) { s[0].Sub.Mutate(); } public struct Inner { public int X; public void Mutate() { X = 1; } } public struct Outer { public Inner Sub; }"
    )]
    [TestCase(
        "int Target(System.Span<Outer> s) => s[0].Sub.Read(); public struct Inner { public int X; public int Read() => X; } public struct Outer { public Inner Sub; }"
    )]
    [TestCase(
        "int Target(System.Span<Outer> s) { ref var r = ref s[0].Sub; return r.X; } public struct Inner { public int X; } public struct Outer { public Inner Sub; }"
    )]
    [TestCase(
        "void Target(System.Span<Outer> s) { s[0].Sub.X += 1; } public struct Inner { public int X; } public struct Outer { public Inner Sub; }"
    )]
    [TestCase(
        "void Target(System.Span<Outer> s) { Set(ref s[0].Sub.X); } private static void Set(ref int x) { x = 1; } public struct Inner { public int X; } public struct Outer { public Inner Sub; }"
    )]
    [TestCase("ref int Target(System.Span<int> s) => ref s[0];")]
    [TestCase("ref readonly int Target(System.ReadOnlySpan<int> s) => ref s[0];")]
    public void OtherUsesStayUnsupported(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(result.IsExact, Is.False);
    }
}
