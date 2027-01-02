using System.Numerics;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class PropertyMutationLoweringTests
{
    private const string Types =
        "public sealed class Acc { int v; int calls; byte sm; bool flag; "
        + "public int Plain { get { calls++; return v; } set { calls += 10; v = value; } } "
        + "public byte Small { get { return sm; } set { sm = value; } } "
        + "public enum Phase : byte { Idle, Ready } "
        + "public Phase State { get { calls++; return (Phase)sm; } set { calls += 10; sm = (byte)value; } } "
        + "public bool Flag { get { return flag; } set { flag = value; } } "
        + "public int this[int i] { get { calls++; return v + i; } set { calls += 10; v = value * 10 + i; } } "
        + "public int? Count { get { calls++; return v == 0 ? null : v; } set { if (value.HasValue) { calls += 10; v = value.Value; } else { calls++; v = 0; } } } "
        + "public int Calls => calls; public int Auto { get; set; } "
        + "public int Bump() { Plain += 2; Plain++; return Plain; } "
        + "public int Down() { Plain -= 1; --Plain; return Plain; } "
        + "public int CheckedStep() { checked { return ++Plain; } } } "
        + "public sealed class Hold { public Acc Inner { get; set; } = null!; } "
        + "public static class H { public static Acc Pick(Acc a, Acc b, int i) { return i == 0 ? a : b; } "
        + "public static void Add(Acc a, Acc b) { var p = a; p.Plain += (p = b).Plain; } }";

    [TestCase("var a = new Acc(); var r = a.Count++; return (r ?? -1) * 10000 + a.Calls * 100 + a.Plain;")]
    [TestCase("var a = new Acc(); a.Plain = 5; var r = a.Count++; return (r ?? -1) * 10000 + a.Calls * 100 + a.Plain;")]
    [TestCase("var a = new Acc(); a.Plain = 5; var r = --a.Count; return (r ?? -1) * 10000 + a.Calls * 100 + a.Plain;")]
    [TestCase("var a = new Acc(); a.Plain += 5; return a.Plain;")]
    [TestCase("var a = new Acc(); a.Small = 255; a.State += 1; return a.Calls * 1000 + a.Small;")]
    [TestCase("var a = new Acc(); a.Plain = 7; a.Plain -= 3; return a.Plain;")]
    [TestCase("var a = new Acc(); a.Plain = 7; a.Plain *= 3; return a.Plain;")]
    [TestCase("var a = new Acc(); a.Plain = 6; a.Plain /= 4; return a.Plain;")]
    [TestCase("var a = new Acc(); a.Plain = 6; a.Plain %= 4; return a.Plain;")]
    [TestCase("var a = new Acc(); a.Plain = 6; a.Plain |= 9; a.Plain &= 13; a.Plain ^= 3; return a.Plain;")]
    [TestCase("var a = new Acc(); a.Plain = 3; a.Plain <<= 2; a.Plain >>= 1; return a.Plain;")]
    [TestCase("var a = new Acc(); a.Plain++; ++a.Plain; a.Plain--; --a.Plain; a.Plain++; return a.Plain;")]
    [TestCase("var a = new Acc(); a.Plain = 5; var r = a.Plain++; return r * 100 + a.Plain;")]
    [TestCase("var a = new Acc(); a.Plain = 5; var r = ++a.Plain; return r * 100 + a.Plain;")]
    [TestCase("var a = new Acc(); a.Plain = 5; var r = a.Plain--; return r * 100 + a.Plain;")]
    [TestCase("var a = new Acc(); a.Plain = 5; var r = --a.Plain; return r * 100 + a.Plain;")]
    [TestCase("var a = new Acc(); a.Plain = 5; var r = (a.Plain += 4); return r * 100 + a.Plain;")]
    [TestCase("var a = new Acc(); a.Plain += 5; return a.Calls;")]
    [TestCase("var a = new Acc(); a.Plain++; return a.Calls;")]
    [TestCase("var a = new Acc(); a.Plain = 3; a.Plain += a.Plain; return a.Calls;")]
    [TestCase("var a = new Acc(); a.Plain = 3; a.Plain += (a.Plain = 10); return a.Plain;")]
    [TestCase("var a = new Acc(); a.Plain = 3; a.Plain += a.Plain; return a.Plain;")]
    [TestCase("int i = 1; var a = new Acc(); a.Plain += i++ + i++; return a.Plain * 10 + i;")]
    [TestCase("int i = 0; var a = new Acc(); var b = new Acc(); H.Pick(a, b, i++).Plain += 5; return i * 100 + a.Plain * 10 + b.Plain;")]
    [TestCase("int i = 1; var a = new Acc(); var b = new Acc(); H.Pick(a, b, i--).Plain++; return i * 100 + a.Plain * 10 + b.Plain;")]
    [TestCase(
        "var a = new Acc(); var c = new Acc(); a.Plain = 1; c.Plain = 100; var p = a; p.Plain += (p = c).Plain; return a.Plain * 1000 + c.Plain;"
    )]
    [TestCase("int i = 0; Acc? a = null; try { a!.Plain += i++; } catch (System.NullReferenceException) { } return i;")]
    [TestCase("int i = 0; Acc? a = null; try { a!.Plain++; } catch (System.NullReferenceException) { i = 5; } return i;")]
    [TestCase("var a = new Acc(); a.Plain = int.MaxValue; a.Plain++; return a.Plain == int.MinValue ? 1 : 0;")]
    [TestCase(
        "var a = new Acc(); a.Plain = int.MaxValue; int r = 0; try { checked { a.Plain++; } } catch (System.OverflowException) { r = 1; } return r * 10 + (a.Plain == int.MaxValue ? 1 : 0);"
    )]
    [TestCase("var a = new Acc(); a.Small = 200; a.Small += 100; return a.Small;")]
    [TestCase("var a = new Acc(); a.Small = 255; a.Small++; return a.Small;")]
    [TestCase("var a = new Acc(); a.Flag |= true; return a.Flag ? 1 : 0;")]
    [TestCase("var a = new Acc(); a.Flag = true; a.Flag &= false; return a.Flag ? 1 : 0;")]
    [TestCase("var a = new Acc(); var h = new Hold { Inner = a }; h.Inner.Plain += 3; return a.Plain;")]
    [TestCase("var a = new Acc(); int i = 1; int r = a[i++] += i++; return r * 10000 + a.Calls * 100 + a.Plain + i;")]
    [TestCase("var a = new Acc(); var b = new Acc(); var p = a; int i = 1; p[i++] += (p = b) != null && i++ > 0 ? 7 : 8; return a.Plain * 1000 + b.Plain * 10 + i;")]
    [TestCase("var a = new Acc(); int i = 1; a[i++] += i == 2 ? (a.Plain = 20) : 0; return a.Plain * 100 + a.Calls;")]
    [TestCase("Acc? a = null; int i = 0; try { a![i++] += i++ == 0 ? 1 : 2; } catch (System.NullReferenceException) { } return i;")]
    [TestCase("var a = new Acc(); int i = 0; try { checked { a[1] += i++ == 0 ? int.MaxValue : 1; } } catch (System.OverflowException) { } return a.Calls * 10 + i;")]
    public void AMutatedPropertyRunsLikeTheCompiledCode(string body)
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

    private const string StructTypes =
        "public struct Sv { int v; public int Level { get { return v; } set { v = value; } } } "
        + "public struct SvCount { int v; int sets; public int Level { get { return v; } set { v = value; sets++; } } "
        + "public int Sets { get { return sets; } } }";

    [TestCase("var s = new Sv(); s.Level = 1; s.Level += 2; return s.Level;")]
    [TestCase("var s = new Sv(); s.Level = 1; var r = s.Level++; return r * 10 + s.Level;")]
    [TestCase("var s = new Sv(); s.Level = 1; ++s.Level; return s.Level;")]
    [TestCase("var s = new Sv(); s.Level = 5; s.Level -= 8; return s.Level;")]
    [TestCase("var s = new SvCount(); s.Level = 1; s.Level += 2; return s.Level * 10 + s.Sets;")]
    [TestCase("var s = new Sv(); s.Level = 1; var o = new Sv(); o.Level = 100; s.Level += (s = o).Level; return s.Level * 1000 + o.Level;")]
    public void AStructPropertyMutationRunsLikeTheCompiledCode(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", StructTypes);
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

    private const string OperatorTypes = """
        public readonly struct Balance
        {
            public readonly int Amount;
            public Balance(int value) { Amount = value; }
            public static Balance operator +(Balance a, Balance b) => new Balance(a.Amount * 10 + b.Amount);
            public static Balance operator -(Balance a, int b) => new Balance(checked(a.Amount - b));
        }
        public sealed class Meter
        {
            public int Value;
            public static Meter operator +(Meter left, int delta)
            {
                var result = new Meter();
                result.Value = left.Value + delta;
                return result;
            }
        }
        public sealed class Wallet
        {
            public Meter Counter { get; set; }
            public Meter Reading;
            public Balance Ledger;
            int calls;
            Balance stored;
            public int Calls => calls;
            public Balance Auto { get; set; }
            public Balance Explicit
            {
                get { calls++; return stored; }
                set { calls += 10; stored = value; }
            }
        }
        """;

    [TestCase("var w = new Wallet(); w.Counter = new Meter(); return (w.Counter += x).Value * 10 + w.Counter.Value;")]
    [TestCase("var w = new Wallet(); w.Auto = new Balance(2); w.Auto += new Balance(x); return w.Auto.Amount;")]
    [TestCase("var w = new Wallet(); w.Auto = new Balance(2); return (w.Auto += (w.Auto = new Balance(x))).Amount;")]
    [TestCase("var w = new Wallet(); w.Explicit = new Balance(2); w.Explicit += new Balance(x); return w.Explicit.Amount * 100 + w.Calls;")]
    [TestCase("var w = new Wallet(); w.Explicit = new Balance(2); return (w.Explicit += (w.Explicit = new Balance(x))).Amount * 100 + w.Calls;")]
    [TestCase("var w = new Wallet(); w.Auto = new Balance(2); w.Auto += x == 0 ? new Balance(3) : new Balance(4); return w.Auto.Amount;")]
    [TestCase("var w = new Wallet(); w.Explicit = new Balance(2); w.Explicit += x == 0 ? (w.Explicit = new Balance(4)) : new Balance(7); return w.Explicit.Amount * 100 + w.Calls;")]
    [TestCase("var w = new Wallet(); w.Explicit = new Balance(2); try { w.Explicit -= int.MinValue; } catch (System.OverflowException) { return w.Calls; } return -1;")]
    [TestCase("var w = new Wallet(); w.Ledger = new Balance(2); w.Ledger += new Balance(x); return w.Ledger.Amount;")]
    [TestCase("var w = new Wallet(); w.Ledger = new Balance(2); return (w.Ledger += (w.Ledger = new Balance(x))).Amount;")]
    [TestCase("var w = new Wallet(); w.Ledger = new Balance(2); w.Ledger += x == 0 ? new Balance(3) : new Balance(4); return w.Ledger.Amount;")]
    [TestCase("var w = new Wallet(); w.Ledger = new Balance(2); try { w.Ledger -= int.MinValue; } catch (System.OverflowException) { return w.Ledger.Amount; } return -1;")]
    [TestCase("var a = new Wallet(); var b = new Wallet(); a.Reading = new Meter(); b.Reading = new Meter(); b.Reading.Value = x; var p = a; p.Reading += (p = b).Reading.Value; return a.Reading.Value * 10 + b.Reading.Value;")]
    public void AUserOperatorReadsTheMemberOnceAndWritesOnlyOnSuccess(string body)
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " }", OperatorTypes);
        var lowering = subject.LowerSourceCalls();
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        foreach (var value in new[] { -2, 0, 3 })
        {
            var replay = subject.Execute(lowering, [value]);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)subject.Invoke([value])!)));
        }
    }

    [TestCase("var a = new Acc(); a.Auto = 2; a.Auto += x > 0 ? (a.Auto = 7) : 9; return a.Auto;")]
    [TestCase("var a = new Acc(); var b = new Acc(); var p = a; p.Auto += (p = b) != null && x > 0 ? 7 : 8; return a.Auto * 10 + b.Auto;")]
    [TestCase("var a = new Acc(); a.Plain = 2; a.Plain += x > 0 ? (a.Plain = 7) : 9; return a.Plain * 100 + a.Calls;")]
    [TestCase("var a = new Acc(); var b = new Acc(); var p = a; p.Plain += (p = b) != null && x > 0 ? 7 : 8; return a.Plain * 1000 + b.Plain * 10 + a.Calls;")]
    [TestCase("Acc? a = null; int i = 0; try { a!.Plain += i++ > x ? 3 : 4; } catch (System.NullReferenceException) { } return i;")]
    [TestCase("var a = new Acc(); int i = 0; try { checked { a.Plain += i++ == x ? int.MaxValue : 1; } } catch (System.OverflowException) { } return a.Calls * 10 + i;")]
    public void ABranchingOperandKeepsTheOriginalReceiverAndGetter(string body)
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " }", Types);
        var lowering = subject.LowerSourceCalls();
        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        foreach (var value in new[] { -1, 0, 1 })
        {
            var replay = subject.Execute(lowering, [value]);
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
            Assert.That(replay.ConsumedApproximation, Is.False);
            Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)subject.Invoke([value])!)));
        }
    }

    [TestCase("holder.Auto += callback;", "delegate-combine")]
    [TestCase("holder.Auto -= callback;", "delegate-remove")]
    [TestCase("holder.Explicit -= callback;", "delegate-remove")]
    [TestCase("holder.Auto += select ? callback : null;", "delegate-combine")]
    public void DelegatePropertiesKeepTheCombinationAndReceiverWrite(string body, string operation)
    {
        const string types = """
            public sealed class Callbacks
            {
                System.Action? stored;
                public System.Action? Auto { get; set; }
                public System.Action? Explicit { get => stored; set => stored = value; }
            }
            """;
        using var subject = TypedProgramSubject.Create(
            "void Target(Callbacks holder, System.Action callback, bool select) { " + body + " }", types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single(item =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(item.Member).Name).Contains(operation, StringComparison.Ordinal));
        var store = instructions.OfType<IrWriteInstruction>().Single(static write => write.Region == IrWriteRegion.Field);
        Assert.That(store.Id.Value, Is.GreaterThan(call.Id.Value));
    }

    [TestCase("holder.Date += interval;")]
    [TestCase("holder.Date += choose ? interval : System.TimeSpan.Zero;")]
    public void AMetadataOperatorOnAnAutoPropertyRequiresOpaqueCalls(string body)
    {
        const string types = "public sealed class Holder { public System.DateTime Date { get; set; } }";
        var member = "void Target(Holder holder, System.TimeSpan interval, bool choose) { " + body + " }";
        using var strict = TypedProgramSubject.Create(member, types);
        Assert.That(strict.LowerSourceCalls().IsExact, Is.False);
        using var subject = TypedProgramSubject.Create(member, types);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single(item =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(item.Member).Name).Contains("op_Addition", StringComparison.Ordinal));
        var store = instructions.OfType<IrWriteInstruction>().Single(static write => write.Region == IrWriteRegion.Field);
        Assert.That(store.Id.Value, Is.GreaterThan(call.Id.Value));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("var a = new Acc(); return a.Bump();")]
    [TestCase("var a = new Acc(); a.Plain = 9; return a.Down();")]
    [TestCase("var a = new Acc(); var result = a.Bump(); return result * 100 + a.Calls;")]
    [TestCase("var a = new Acc(); a.Plain = 9; var result = a.Down(); return result * 100 + a.Calls;")]
    [TestCase(
        "var a = new Acc(); var b = new Acc(); a.Plain = 1; b.Plain = 2; H.Add(a, b); return a.Plain * 100 + b.Plain * 10 + a.Calls;"
    )]
    [TestCase(
        "var b = new Acc(); try { H.Add(null!, b); } catch (System.NullReferenceException) { return b.Calls; } return -1;"
    )]
    [TestCase(
        "var a = new Acc(); a.Plain = int.MaxValue; try { a.CheckedStep(); } catch (System.OverflowException) { return a.Calls; } return -1;"
    )]
    public void APropertyUpdateInASourceCallRunsLikeTheCompiledCode(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", Types);
        var expected = subject.Invoke([]);
        var lowering = subject.LowerSourceCalls();

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        Assert.That(lowering.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
        var execution = subject.Execute(lowering, []);
        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), execution.Unsupported?.Detail);
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new BigInteger((int)expected!)));
    }

    private const string Shapes =
        "public class Virt { public virtual int V { get; set; } } "
        + "public struct Sv { public int P { get { return 1; } set { } } } "
        + "public sealed class Other { public static int S { get { return 1; } set { } } public double D { get { return 1; } set { } } "
        + "public decimal M { get { return 1m; } set { } } public nint NI { get { return 1; } set { } } "
        + "public double? DN { get { return 1.0; } set { } } public decimal? MN { get { return 1m; } set { } } "
        + "public dynamic Dyn { get { return 1; } set { } } "
        + "public System.Action? this[string k] { get { return null; } set { } } "
        + "public int this[int i] { get { return i; } set { } } public int? N { get { return 1; } set { } } public int Auto { get; set; } "
        + "public int Explicit { get { return Auto; } set { Auto = value; } } "
        + "public int Lam { get { return Util.First(new Other[] { this }).Auto; } set { } } "
        + "public Mode State { get { return Mode.A; } set { } } } "
        + "public enum Mode { A, B } "
        + "public static class Util { public static Other First(Other[] os) { return os[0]; } } "
        + "public sealed class Hold { public Other Inner { get; set; } = null!; }";

    [TestCase("void Target(Other o) { o.Explicit += 1; }", true)]
    [TestCase("void Target(Other o) { o.Explicit++; }", true)]
    [TestCase("int Target(Other o) { return o.Explicit--; }", true)]
    [TestCase("void Target(Other o, Other p) { (o ?? p).Explicit += 1; }", true)]
    [TestCase("void Target(System.Func<Other> f) { f().Explicit += 1; }", true)]
    [TestCase("void Target(Hold h) { h.Inner.Explicit -= 2; }", true)]
    [TestCase("void Target(Virt v) { v.V += 1; }", true)]
    [TestCase("void Target(Virt v) { v.V++; }", true)]
    [TestCase("void Target(System.Text.StringBuilder sb) { sb.Length += 1; }", true)]
    [TestCase("void Target(Other o) { o.Lam += 1; }", true)]
    [TestCase("void Target(Other o) { o.Auto += 1; }", true)]
    [TestCase("void Target(Other o) { o.N++; }", true)]
    [TestCase("int? Target(Other o) => checked(--o.N);", true)]
    [TestCase("void Target(Other o) { o.D += 1.0; }", true)]
    [TestCase("void Target(Other o) { o.D++; }", true)]
    [TestCase("void Target(Other o) { o.DN += 1.0; }", true)]
    [TestCase("void Target(Other o) { o.M += 1.0m; }", true)]
    [TestCase("void Target(Other o) { o.M++; }", true)]
    [TestCase("void Target(Other o) { o.NI += 1; }", true)]
    [TestCase("void Target(Other o) { o.NI++; }", true)]
    [TestCase("void Target(System.Collections.Generic.Dictionary<int, double> d, int key) { d[key] += 1.0; }", true)]
    [TestCase("void Target(System.Collections.Generic.List<double> list) { list[0] += 1.0; }", true)]
    [TestCase("void Target(Other o, System.Action cb) { o[\"k\"] += cb; }", true)]
    [TestCase("void Target(System.Collections.Generic.List<System.Action> list, System.Action cb) { list[0] += cb; }", true)]
    [TestCase("void Target(Other o) { o.MN += 1.0m; }", true)]
    [TestCase("void Target(Other o) { o.Dyn += 1; }", false)]
    [TestCase("void Target(Other o) { o.N += 1; }", true)]
    [TestCase("void Target(Other o) { Util.First(new Other[][] { new Other[1] }[0]).Explicit += 1; }", true)]
    [TestCase("void Target(int n) { Util.First(new Other[__refvalue(__makeref(n), int)]).Explicit += 1; }", false)]
    [TestCase("void Target(Other o) { o.Explicit += Util.First(new Other[][] { new Other[1] }[0]).Auto; }", true)]
    [TestCase("void Target(Other o, int n) { o.Explicit += Util.First(new Other[__refvalue(__makeref(n), int)]).Auto; }", false)]
    [TestCase("void Target(Other o) { o.State += 1; }", true)]
    [TestCase("void Target() { Other.S += 1; }", true)]
    [TestCase("void Target(Other o) { o[0] += 1; }", true)]
    [TestCase("void Target(System.Collections.Generic.Dictionary<int, int> d, int key) { d[key] += 1; }", true)]
    [TestCase("void Target(System.Collections.Generic.Dictionary<int, long> d, int key) { d[key] += 1; }", true)]
    [TestCase("""void Target(System.Collections.Generic.List<string> parts, bool x, bool y) { parts[parts.Count - 1] += (x ? "" : "en") + (y ? "te" : "de"); }""", true)]
    [TestCase("void Target(Sv s) { s.P += 1; }", true)]
    public void APropertyIsMutatedOnlyThroughAPinnableReceiver(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Shapes);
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
    }

    [TestCase("void Target(Virt v) { v.V += 1; }")]
    [TestCase("void Target(System.Text.StringBuilder sb) { sb.Length++; }")]
    public void APropertyOfAnUnknownCallIsNotMutatedWithoutUnknownCalls(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Shapes);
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
            opaqueCalls: false
        );

        Assert.That(lowered.IsExact, Is.False);
    }

    // The nullable properties are backed by scalar fields (0 encodes null)
    // so concrete replay exercises the same representation as the lifted
    // increment cases above; modeled-nullable field storage itself is
    // covered by admission tests below.
    private const string NullableTypes =
        "public sealed class NullableAcc { int v; int o; int bs; int calls; "
        + "public int? N { get { calls++; return v == 0 ? null : v; } set { calls += 10; v = value ?? 0; } } "
        + "public int? O { get { calls++; return o == 0 ? null : o; } set { calls += 10; o = value ?? 0; } } "
        + "public bool? B { get { calls++; return bs == 0 ? null : bs == 2; } set { calls += 10; bs = value.HasValue ? (value.Value ? 2 : 1) : 0; } } "
        + "public int? M { get; set; } "
        + "public bool? G { get; set; } "
        + "public int Calls => calls; }";

    [TestCase("var a = new NullableAcc(); a.N += 1; return (a.N ?? -1) * 100 + a.Calls;")]
    [TestCase("var a = new NullableAcc(); a.N = 5; a.N += 3; return (a.N ?? -1) * 100 + a.Calls;")]
    [TestCase("var a = new NullableAcc(); a.N = 5; var r = (a.N += 3); return (r ?? -1) * 100 + (a.N ?? -1);")]
    [TestCase("var a = new NullableAcc(); a.N = 5; a.N += a.O; return a.N.HasValue ? a.N.Value : -3;")]
    [TestCase("var a = new NullableAcc(); a.N = 5; a.O = 2; a.N += a.O; return a.N.HasValue ? a.N.Value : -3;")]
    [TestCase("var a = new NullableAcc(); a.B = true; a.B &= false; return a.B.HasValue ? (a.B.Value ? 1 : 0) : -1;")]
    [TestCase("var a = new NullableAcc(); a.B = null; a.B |= true; return a.B.HasValue ? 1 : -1;")]
    [TestCase("var a = new NullableAcc(); a.N = int.MaxValue; try { checked { a.N += 1; } } catch (System.OverflowException) { return a.Calls; } return -1;")]
    public void ALiftedNullableCompoundOnAPropertyRunsLikeTheCompiledCode(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", NullableTypes);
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

    [TestCase("var a = new NullableAcc(); a.M += 2; return a.M.HasValue ? a.M.Value : -7;")]
    [TestCase("var a = new NullableAcc(); a.M = 10; a.M -= 4; a.M *= 3; return a.M ?? -1;")]
    [TestCase("var a = new NullableAcc(); a.M = null; a.M += a.N; return a.M ?? -1;")]
    [TestCase("var a = new NullableAcc(); a.G = true; a.G &= false; return a.G.HasValue ? 1 : -1;")]
    [TestCase("var a = new NullableAcc(); a.G = null; a.G |= true; return a.G.HasValue ? 1 : -1;")]
    public void ALiftedNullableCompoundOnAnAutoPropertyIsAdmitted(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", NullableTypes);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    private const string IndexerOperatorTypes = """
        public readonly struct Balance
        {
            public readonly int Amount;
            public Balance(int value) { Amount = value; }
            public static Balance operator +(Balance a, Balance b) => new Balance(a.Amount * 10 + b.Amount);
        }
        public sealed class Balances
        {
            Balance[] items = { new Balance(1), new Balance(2) };
            int calls;
            public int Calls => calls;
            public Balance this[int i]
            {
                get { calls++; return items[i]; }
                set { calls += 10; items[i] = value; }
            }
        }
        """;

    [TestCase("var w = new Balances(); w[0] += new Balance(3); return w[0].Amount * 100 + w.Calls;")]
    [TestCase("var w = new Balances(); int i = 1; w[i++] += new Balance(i); return w[0].Amount * 1000 + w[1].Amount * 10 + w.Calls;")]
    [TestCase("var w = new Balances(); var v = new Balances(); var p = w; p[0] += (p = v) != null ? new Balance(1) : new Balance(2); return w[0].Amount * 100 + v[0].Amount;")]
    public void AUserOperatorCompoundOnAnIndexerIsAdmitted(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", IndexerOperatorTypes);
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(
            lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrWriteInstruction>().Any(),
            Is.True, "the indexer compound must store through the setter");
    }
}
