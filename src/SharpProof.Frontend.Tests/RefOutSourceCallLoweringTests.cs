using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class RefOutSourceCallLoweringTests
{
    private const string Declarations = """
        public readonly struct ModeledReadOnly
        {
            public readonly int X;
            public ModeledReadOnly(int x) { X = x; }
            public static void Add(in ModeledReadOnly a, in ModeledReadOnly b, out ModeledReadOnly result)
            {
                int marker = 0;
                var r = __makeref(marker);
                result = new ModeledReadOnly(a.X + b.X);
            }
            public static int Combine(in ModeledReadOnly a, in ModeledReadOnly b)
            {
                int marker = 0;
                var r = __makeref(marker);
                return a.X + b.X;
            }
            public static void Step(ref int x)
            {
                var r = __makeref(x);
                x++;
            }
            public static int Hash(System.ReadOnlySpan<byte> data, in ModeledReadOnly seed)
            {
                int marker = 0;
                var r = __makeref(marker);
                return data.Length + seed.X;
            }
            public ModeledReadOnly Plus(in ModeledReadOnly other)
            {
                Add(in this, in other, out var result);
                return result;
            }
            public int SelfCombine() => Combine(in this, in this);
        }

        public struct ModeledMutable
        {
            public int X;
            public ModeledMutable(int x) { Init(out this, x); }
            public static void Init(out ModeledMutable value, int x)
            {
                int marker = 0;
                var r = __makeref(marker);
                value = new ModeledMutable { X = x };
            }
            public static void Normalize(ref ModeledMutable value)
            {
                var r = __makeref(value);
                value.X = 1;
            }
            public static int Inspect(in ModeledMutable value)
            {
                int marker = 0;
                var r = __makeref(marker);
                return value.X;
            }
            public void Reset() => Normalize(ref this);
            public int Peek() => Inspect(in this);
        }

        public struct UnmodeledVec
        {
            public double X;
            public UnmodeledVec(double x) { Init(out this, x); }
            public static void Init(out UnmodeledVec value, double x)
            {
                int marker = 0;
                var r = __makeref(marker);
                value = default;
            }
            public static void Add(in UnmodeledVec a, in UnmodeledVec b, out UnmodeledVec result)
            {
                int marker = 0;
                var r = __makeref(marker);
                result = default;
            }
            public static void Normalize(ref UnmodeledVec value)
            {
                var r = __makeref(value);
            }
            public UnmodeledVec Plus(in UnmodeledVec other)
            {
                Add(in this, in other, out var r);
                return r;
            }
            public void Reset() => Normalize(ref this);
        }

        public ref struct RefParser
        {
            public int Position;
            public System.ReadOnlySpan<char> Source;

            private static System.Exception Describe(System.Exception error, int position, ref RefParser state)
            {
                error.Data.Add("remaining", state.Source.Length - position);
                return error;
            }

            private static void Reset(out RefParser state) => state = default;
            private static int Read(in RefParser state) => state.Position;
            private static void Advance(ref RefParser state, ref int position)
            {
                state.Position++;
                position++;
            }

            public void ThrowError(string message) => throw Describe(new System.FormatException(message), Position, ref this);
            public void Clear() => Reset(out this);
            public int Peek() => Read(in this);
            public void Skip() => Advance(ref this, ref Position);
            public void Duplicate() => AdvanceBoth(ref this, ref this);
            private static void AdvanceBoth(ref RefParser first, ref RefParser second) { first.Position++; second.Position++; }

            public static bool TryRead(System.ReadOnlySpan<char> input, out int value)
            {
                int marker = 0;
                var r = __makeref(marker);
                value = input.Length;
                return true;
            }
        }

        public sealed class Box
        {
            public int Count;
            public string? Name;
            public readonly string Label;
            public ModeledReadOnly Item;
            public Box(string text)
            {
                TryCopy(text, out Label);
            }
            private static bool TryCopy(string input, out string output)
            {
                int marker = 0;
                var r = __makeref(marker);
                output = input;
                return true;
            }
        }

        public static class BeforeFieldInitParser
        {
            private static readonly int s_seed = System.Environment.ProcessorCount;
            public static bool TryParse(string text, out int value)
            {
                value = s_seed;
                return text != null;
            }
            public static void Step(ref int value) { value += s_seed; }
            public static int Add(ref int value, int delta) { value += s_seed + delta; return value; }
            public static int Pair(ref int first, ref int second) { first += s_seed; return second; }
            public static int ReadIn(in int value) => value + s_seed;
            public static bool Guarded(string text, out int value)
            {
                value = s_seed;
                return text != null;
            }
        }

        public class BeforeFieldInitReader
        {
            private static readonly int s_seed = System.Environment.ProcessorCount;
            public bool TryRead(string text, out int value)
            {
                if (text == null) throw new System.ArgumentNullException(nameof(text));
                value = s_seed;
                return true;
            }
            public int Add(ref int value, int delta)
            {
                if (delta < 0) throw new System.ArgumentOutOfRangeException(nameof(delta));
                value += s_seed + delta;
                return value;
            }
            public int ReadIn(in int value) => value < 0 ? throw new System.ArgumentOutOfRangeException() : value + s_seed;
            public virtual bool VirtualRead(string text, out int value) => TryRead(text, out value);
        }

        public struct BeforeFieldInitStructParser
        {
            private static readonly int s_seed = System.Environment.ProcessorCount;
            public static bool TryParse(string text, out int value)
            {
                value = s_seed;
                return text != null;
            }
        }

        public readonly struct Offset
        {
            public readonly int X;
            public Offset(int x) { X = x; }
            public static readonly Offset Seed = new Offset(System.Environment.TickCount);
            public static Offset operator +(in Offset a, in Offset b) => new Offset(a.X + b.X);
            public static Offset operator -(in Offset a) => new Offset(-a.X);
            public static explicit operator int(in Offset a) => a.X;
            public static bool operator ==(in Offset a, in Offset b) => a.X == b.X;
            public static bool operator !=(in Offset a, in Offset b) => a.X != b.X;
            public static Offset operator *(in Offset a, int factor) => new Offset(a.X * factor);
            public static Offset operator /(Offset a, int divisor) => new Offset(a.X / divisor);
        }

        public readonly struct ScriptValue
        {
            public readonly double Number;
            public ScriptValue(double number) { Number = number; }
            private static readonly ScriptValue s_default = new ScriptValue(System.Environment.TickCount);
            public static ScriptValue operator +(in ScriptValue a, in ScriptValue b)
                => a.Number == 0 ? s_default : b;
        }

        public class ExplicitEnclosing
        {
            static ExplicitEnclosing() { System.Console.WriteLine(); }
            public static class Nested
            {
                private static readonly int s_seed = System.Environment.ProcessorCount;
                public static bool TryParse(string text, out int value)
                {
                    value = s_seed;
                    return text != null;
                }
            }
        }
        """;

    [TestCase("Step(ref c);", "static void Step(ref Counter value) => value.Bump();", 33)]
    [TestCase(
        "Forward(ref c);",
        "static void Forward(ref Counter value) => Step(ref value); static void Step(ref Counter value) => value.Bump();",
        33
    )]
    [TestCase("Reset(out c);", "static void Reset(out Counter value) { value.Value = 1; value.Bump(); }", 23)]
    [TestCase(
        "Step(ref c, c.Value = 7);",
        "static void Step(ref Counter value, int unused) => value.Bump();",
        83
    )]
    [TestCase(
        "Step(ref c, ref other);",
        "static void Step(ref Counter first, ref Counter second) { ref Counter alias = ref first; " +
            "alias.Bump(); alias = ref second; alias.Bump(); }",
        34
    )]
    public void PrivateStructOutputsReplayAfterSourceCalls(string call, string helper, int expected)
    {
        ArgumentNullException.ThrowIfNull(call);
        ArgumentNullException.ThrowIfNull(helper);
        using var subject = TypedProgramSubject.Create(
            "int Target() { Counter c = default, other = default; c.Value = 2; other.Value = 3; " +
                call + " return c.Value * 10 + other.Value; } " + helper,
            "public struct Counter { public int Value; public void Bump() { Value++; } }"
        );
        Assert.That(subject.Invoke([]), Is.EqualTo(expected));

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);

        var execution = subject.Execute(lowered, []);
        Assert.That(execution.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(execution.ConsumedApproximation, Is.False);
        Assert.That(execution.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger(expected)));
    }

    [TestCase("int Target(int x) { ModeledReadOnly.Step(ref x); return x; }")]
    [TestCase("ModeledReadOnly Target(in ModeledReadOnly a, in ModeledReadOnly b) { ModeledReadOnly.Add(in a, in b, out var r); return r; }")]
    [TestCase("int Target(in ModeledReadOnly a) => ModeledReadOnly.Combine(in a, in a);")]
    [TestCase("int Target(System.ReadOnlySpan<byte> data, in ModeledReadOnly seed) => ModeledReadOnly.Hash(data, in seed);")]
    [TestCase("int Target(Box b) => ModeledReadOnly.Combine(in b.Item, in b.Item);")]
    [TestCase("int Target(ModeledReadOnly[] items) => ModeledReadOnly.Combine(in items[0], in items[1]);")]
    [TestCase("bool Target(System.ReadOnlySpan<char> input, out int value) => RefParser.TryRead(input, out value);")]
    [TestCase("bool Target(Box b, string s) => TrySet(s, out b.Name); static bool TrySet(string s, out string? o) { int m = 0; var r = __makeref(m); o = s; return true; }")]
    [TestCase("bool Target(string[] a, string s) => TrySet(s, out a[0]); static bool TrySet(string s, out string o) { int m = 0; var r = __makeref(m); o = s; return true; }")]
    [TestCase("bool Target(ModeledReadOnly[] a, in ModeledReadOnly v) => TryCopy(in v, out a[0]); static bool TryCopy(in ModeledReadOnly v, out ModeledReadOnly o) { int m = 0; var r = __makeref(m); o = v; return true; }")]
    [TestCase("int Target(int x) { static void Step(ref int n) { var r = __makeref(n); n++; } Step(ref x); return x; }")]
    [TestCase("int Target(int x) { static void Fill(out int n) { int m = 0; var r = __makeref(m); n = 1; } Fill(out x); return x; }")]
    [TestCase("int Target(int x) { static int Peek(in int n) { int m = 0; var r = __makeref(m); return n; } return Peek(in x); }")]
    public void StaticStructLocalAndExtendedRefOutCallsLowerWithOpaqueFallback(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Declarations, admitsUnknownCalls: true);
        subject.Context.AdmitsReferenceParameters = true;
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var calls = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Has.Length.EqualTo(1));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, calls[0].Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("Bucket[] a = null; int i = 0; try { Set(out a[i++].Value.X, i++); } catch (System.NullReferenceException) { return i; } return -1;")]
    [TestCase("var a = new Bucket[0]; int i = 0; try { Update(ref a[i++].Value.X, i++); } catch (System.IndexOutOfRangeException) { return i; } return -1;")]
    [TestCase("Bucket[] a = null; int i = 0; try { Set(out a[checked(int.MaxValue + ++i)].Value.X, i++); } catch (System.OverflowException) { return i; } return -1;")]
    [TestCase("var a = new Bucket[1]; int i = 0; try { Set(out a[i++].Value.X, a[i++].Value.X); } catch (System.IndexOutOfRangeException) { return i; } return -1;")]
    public void NestedArrayAddressesFaultBeforeLaterArguments(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create(
            "int Target() { " + body + " } "
            + "static void Set(out int x, int n) { var marker = __makeref(n); x = n; } "
            + "static void Update(ref int x, int n) { var marker = __makeref(n); x = n; }",
            "public struct Leaf { public int X; } public struct Bucket { public Leaf Value; }", admitsUnknownCalls: true);
        subject.Context.AdmitsReferenceParameters = true;
        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var call = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));

        var expected = subject.Invoke([]);
        var replay = subject.Execute(lowered, []);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger((int)expected!)));
    }

    [TestCase("int Target(int x) { int n = x; return Copy(n, out n); }")]
    [TestCase("int Target(int x) => Copy(in x, out x);")]
    [TestCase("int Target(int x) => Copy(output: out x, input: x);")]
    public void StaticReadOnlyAndWritableArgumentsMayShareOneLocalOnOpaqueCalls(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(
            member + " static int Copy(in int input, out int output) { output = 42; return input; }",
            admitsUnknownCalls: true);

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        var callStart = subject.Factory.GetOperationInfo(call.Operation).SourceSpan!.Start;
        var writes = instructions.OfType<IrWriteInstruction>().Where(write =>
            write.Region == IrWriteRegion.Local && subject.Factory.GetOperationInfo(write.Operation).SourceSpan?.Start == callStart);
        Assert.That(writes, Has.Exactly(1).Items);
    }

    [TestCase("int Target(int x) => Copy(ref x, out x); static int Copy(ref int a, out int b) { b = a; return b; }")]
    [TestCase("int Target(ref int x) => Copy(in x, out x); static int Copy(in int a, out int b) { b = 42; return a; }")]
    public void OverlappingStaticArgumentsStayUnexpanded(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsUnknownCalls: true);
        subject.Context.AdmitsReferenceParameters = true;

        var lowered = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [Test]
    public void AliasedInputsCannotUseOpaqueFallbackWithACalleePrecondition()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) => Copy(in x, out x); static int Copy(in int a, out int b) { b = 42; return a; }",
            admitsUnknownCalls: true);
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static callee =>
            {
                callee.SourceCallPreconditions =
                [
                    new(callee.Factory.Boolean(true), callee.Factory.Boolean(true), callee.Factory.CreateOperation("requires")),
                ];
                return true;
            },
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("int n = x; return Copy(n, out n);")]
    [TestCase("return this.Copy(in x, out x);")]
    [TestCase("return other.Copy(output: out x, input: x);")]
    [TestCase("return other.Copy(in x, out x, other = this);")]
    public async Task InstanceReadOnlyAndWritableArgumentsMayShareStorage(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var source = "public class Receiver { public int Parse(int x, Receiver other) { " + body + " } "
            + "private int Copy(in int input, out int output, Receiver next = null) { output = 42; return input; } }";
        var lowered = await LowerDeclaredMemberAsync(source, "Receiver", "Parse", TestContext.CurrentContext.CancellationToken);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(lowered.Program.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        var start = lowered.Program.Factory.GetOperationInfo(call.Operation).SourceSpan!.Start;
        var writes = instructions.OfType<IrWriteInstruction>().Where(write =>
            write.Region == IrWriteRegion.Local && lowered.Program.Factory.GetOperationInfo(write.Operation).SourceSpan?.Start == start);
        Assert.That(writes, Has.Exactly(1).Items);
    }

    [TestCase("public int Parse(int x) => Copy(ref x, out x); private int Copy(ref int a, out int b) { b = a; return b; }")]
    [TestCase("public int Parse(ref int x) => Copy(in x, out x); private int Copy(in int a, out int b) { b = 1; return a; }")]
    public async Task OverlappingInstanceArgumentsStayUnexpanded(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var source = "public class Receiver { " + member + " }";
        var lowered = await LowerDeclaredMemberAsync(source, "Receiver", "Parse", TestContext.CurrentContext.CancellationToken);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Count(), Is.EqualTo(1));
    }

    [TestCase("public int Parse(int x) => Copy(in x, out x); protected virtual int Copy(in int a, out int b) { b = 1; return a; }")]
    public async Task InstanceAliasingStillRequiresAnExactTarget(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var source = "public class Receiver { " + member + " }";
        var lowered = await LowerDeclaredMemberAsync(source, "Receiver", "Parse", TestContext.CurrentContext.CancellationToken);

        Assert.That(lowered.IsExact, Is.False);
    }

    [TestCase("ModeledReadOnly", "Plus")]
    [TestCase("ModeledReadOnly", "SelfCombine")]
    [TestCase("ModeledMutable", "Reset")]
    [TestCase("ModeledMutable", "Peek")]
    [TestCase("UnmodeledVec", "Plus")]
    [TestCase("UnmodeledVec", "Reset")]
    [TestCase("RefParser", "ThrowError")]
    [TestCase("RefParser", "Clear")]
    [TestCase("RefParser", "Peek")]
    [TestCase("RefParser", "Skip")]
    public async Task StructInstanceMethodsPassingThisToStaticRefOutHelpersLowerExactly(string typeName, string methodName)
    {
        ArgumentNullException.ThrowIfNull(typeName);
        ArgumentNullException.ThrowIfNull(methodName);

        var lowered = await LowerDeclaredMemberAsync(
            Declarations,
            typeName,
            methodName,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task RepeatedWritableReceiverArgumentsStayUnexpanded()
    {
        var lowered = await LowerDeclaredMemberAsync(Declarations, "RefParser", "Duplicate", TestContext.CurrentContext.CancellationToken);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Count(), Is.EqualTo(1));
    }

    [TestCase("ModeledMutable")]
    [TestCase("UnmodeledVec")]
    [TestCase("Box")]
    public async Task ConstructorsPassingThisOrOwnFieldToRefOutHelpersLowerExactly(string typeName)
    {
        ArgumentNullException.ThrowIfNull(typeName);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(Declarations, new CSharpParseOptions(LanguageVersion.CSharp12), cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "RefOutCtorSubject",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        var syntax = (await tree.GetRootAsync(token))
            .DescendantNodes()
            .OfType<ConstructorDeclarationSyntax>()
            .Single(ctor => ctor.Identifier.ValueText == typeName);
        var model = compilation.GetSemanticModel(tree);
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(syntax, token)!)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        context.ModelReceiver();
        var graph = ControlFlowGraph.Create(syntax, model, token)!;
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(int x) => 1 + BeforeFieldInitParser.ReadIn(in x);", true)]
    [TestCase("int Target(int x) => x + BeforeFieldInitParser.ReadIn(in x);", true)]
    [TestCase("long Target(int x) => BeforeFieldInitParser.ReadIn(in x);", true)]
    [TestCase("int Target(int x) => System.Math.Abs(BeforeFieldInitParser.ReadIn(in x));", true)]
    [TestCase("int Target(int x) { int n = x + 1; BeforeFieldInitParser.Step(ref n); return n; }", true)]
    [TestCase("int Target(int x) { int n = x + 1; return BeforeFieldInitParser.Add(ref n, x * 2); }", true)]
    [TestCase("bool Target(object value, out int n) => BeforeFieldInitParser.TryParse(value as string, out n);", true)]
    [TestCase("bool Target(string s, out int n) => BeforeFieldInitParser.TryParse(s, out n) == true;", true)]
    [TestCase("int Target(int x) => checked(x + 1) + BeforeFieldInitParser.ReadIn(in x);", false)]
    [TestCase("int Target(int x) => (10 / x) + BeforeFieldInitParser.ReadIn(in x);", false)]
    [TestCase("int Target(int x) => BeforeFieldInitParser.Add(ref x, System.Environment.TickCount);", false)]
    [TestCase("int Target(int x) => BeforeFieldInitParser.Add(ref x, checked(x + 1));", false)]
    [TestCase("bool Target(object value, out int n) => BeforeFieldInitParser.TryParse((string)value, out n);", false)]
    [TestCase("bool Target(string s, Box b) => BeforeFieldInitParser.TryParse(s, out b.Count);", false)]
    [TestCase("bool Target(string s, int[] values) => BeforeFieldInitParser.TryParse(s, out values[0]);", false)]
    [TestCase("int Target(int x) => BeforeFieldInitParser.Pair(ref x, ref x);", true)]
    [TestCase("int Target(ref int x) { int first = x; return first + BeforeFieldInitParser.ReadIn(in x); }", false)]
    [TestCase("int Target(int x) => System.Math.Abs(x) + BeforeFieldInitParser.ReadIn(in x);", false)]
    [TestCase("int Target(int x) => BeforeFieldInitParser.Add(ref x, x);", true)]
    [TestCase("int Target(int x) => BeforeFieldInitParser.Add(delta: x + 1, value: ref x);", true)]
    [TestCase("bool Target(string s, out int x) => BeforeFieldInitParser.TryParse(s, out x);", true)]
    [TestCase("int Target(string s) => BeforeFieldInitParser.TryParse(s, out var x) ? x : -1;", true)]
    [TestCase("int Target(string s) { if (!BeforeFieldInitParser.TryParse(s, out var x)) throw new System.FormatException(); return x; }", true)]
    [TestCase("int Target() { int x = 0; BeforeFieldInitParser.Step(ref x); return x; }", true)]
    [TestCase("int Target(int x) => BeforeFieldInitParser.ReadIn(in x);", true)]
    [TestCase("Offset Target(Offset a, Offset b) => a + b;", true)]
    [TestCase("Offset Target(in Offset a, in Offset b) => a + b;", true)]
    [TestCase("Offset Target(Offset a, in int b) => a * b;", false)]
    [TestCase("Offset Target(in Offset a, int b) => a * b;", true)]
    [TestCase("Offset Target(Offset a) => -a;", true)]
    [TestCase("int Target(Offset a) => (int)a;", true)]
    [TestCase("bool Target(Offset a, Offset b) => a == b;", true)]
    [TestCase("Offset Target(Offset a, int b) => a * b;", true)]
    [TestCase("Offset Target(Offset a, int b) => a * (b + 1);", true)]
    [TestCase("Offset Target(Offset a, int b) => a * (12 / b);", false)]
    [TestCase("ScriptValue Target(ScriptValue x, ScriptValue y) => x + y;", true)]
    [TestCase("Offset Target(Offset a, Offset b, Box box) { int count = box.Count; return a + b; }", false)]
    [TestCase("Offset Target(Offset a, Offset[] b) => a + b[0];", false)]
    [TestCase("Offset Target(Offset a, Offset b) { try { return a + b; } catch { return default; } }", false)]
    [TestCase("Offset Target(Offset a, int b) => a / b;", false)]
    [TestCase("Offset Target(Offset a, Offset b) => a + Get(b); static Offset Get(Offset b) => b;", false)]
    [TestCase("Offset Target(Offset a, Offset b) => Get(a) + b; static Offset Get(Offset a) => a;", false)]
    [TestCase("Offset? Target(Offset? a, Offset? b) => a + b;", false)]
    [TestCase("bool Target(string s, out int x) => BeforeFieldInitStructParser.TryParse(s, out x);", true)]
    [TestCase("int Target(Box b, string s) { int before = b.Count; return BeforeFieldInitParser.TryParse(s, out var x) ? before + x : before; }", false)]
    [TestCase("bool Target(Box b, out int x) => BeforeFieldInitParser.TryParse(b.Name!, out x);", false)]
    [TestCase("int Target(string s) { try { return BeforeFieldInitParser.TryParse(s, out var x) ? x : -1; } catch { return 0; } }", true)]
    [TestCase("bool Target(string s, out int x) => ExplicitEnclosing.Nested.TryParse(s, out x);", false)]
    [TestCase("bool Target(string s, out int x) => BeforeFieldInitParser.Guarded(s, out x);", false)]
    [TestCase("bool Target(BeforeFieldInitReader r, string s, out int x) => r.TryRead(s, out x);", true)]
    [TestCase("int Target(BeforeFieldInitReader r, string s) => r.TryRead(s, out var x) ? x : -1;", true)]
    [TestCase("int Target(BeforeFieldInitReader r, int x) => r.Add(ref x, 1);", true)]
    [TestCase("int Target(BeforeFieldInitReader r, int x) => r.ReadIn(in x);", true)]
    [TestCase("int Target(BeforeFieldInitReader[] readers, int x) => readers[0].Add(ref x, 1);", false)]
    [TestCase("int Target(BeforeFieldInitReader r, int[] values) => r.Add(ref values[0], 1);", false)]
    [TestCase("int Target(BeforeFieldInitReader r, int x) => r.Add(ref x, System.Console.Read());", false)]
    [TestCase("int Target(BeforeFieldInitReader r, int x) { try { return r.Add(ref x, 1); } catch { return 0; } }", false)]
    [TestCase("int Target(BeforeFieldInitReader r, int x) { _ = System.Console.Read(); return r.Add(ref x, 1); }", false)]
    [TestCase("bool Target(BeforeFieldInitReader r, string s, out int x) => r.VirtualRead(s, out x);", false)]
    public void LeadingBeforeFieldInitRefOutCallsFollowSoundnessRules(string member, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, Declarations, admitsUnknownCalls: true);
        subject.Context.AdmitsReferenceParameters = true;
        var lowered = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static frame =>
            {
                if (frame.Target.Name == "Guarded")
                {
                    frame.SourceCallPreconditions =
                    [
                        new(frame.Factory.Boolean(true), frame.Factory.Boolean(true), frame.Factory.CreateOperation("requires")),
                    ];
                }
                return true;
            },
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            using (Assert.EnterMultipleScope())
            {
                Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
                Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
            }
        }
    }

    [Test]
    public async Task AStructReceiverCanStillBePassedByReferenceAtEntry()
    {
        const string source = """
            public struct Receiver
            {
                public int Count;
                public void Parse() => Parser.Step(ref this);
            }

            public static class Parser
            {
                private static readonly int Seed = System.Environment.ProcessorCount;
                public static void Step(ref Receiver item) { item.Count += Seed; }
            }
            """;
        var lowered = await LowerDeclaredMemberAsync(source, "Receiver", "Parse", TestContext.CurrentContext.CancellationToken);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
    }

    [TestCase("bool Parse(string s) => BeforeFieldInitParser.TryParse(s, out count);", true)]
    [TestCase("void Parse(string s) => BeforeFieldInitParser.Step(ref this.count);", true)]
    [TestCase("bool Parse(string s) => BeforeFieldInitParser.TryParse(s, out other.count);", false)]
    [TestCase("bool Parse(string s) => BeforeFieldInitParser.TryParse(s, out values[0]);", false)]
    [TestCase("int Parse(string s) => BeforeFieldInitParser.Pair(ref count, ref count);", true)]
    public async Task AnOwnFieldAddressCanPrecedeAnUnknownInitializer(string method, bool admitted)
    {
        var source = Declarations + "public sealed class Receiver { int count; Receiver other; int[] values; public " + method + " }";
        var lowered = await LowerDeclaredMemberAsync(source, "Receiver", "Parse", TestContext.CurrentContext.CancellationToken);
        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
        if (admitted)
        {
            Assert.That(lowered.HasUncheckedStaticInitializer, Is.True);
            Assert.That(lowered.SourceInitializationEffectsComplete, Is.False);
        }
    }

    [TestCase("System.Func<int, int> Target() => x => { ModeledReadOnly.Step(ref x); return x; };")]
    [TestCase("System.Func<int, int> Target() => x => { int local = x; ModeledReadOnly.Step(ref local); return local; };")]
    [TestCase("System.Func<int, int> Target() => _ => { Fill(out var n); return n; }; static void Fill(out int n) { int m = 0; var r = __makeref(m); n = 1; }")]
    public async Task LambdasCanCallStaticRefOutHelpersOnOwnLocalsAndParameters(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        var token = TestContext.CurrentContext.CancellationToken;
        var source = Declarations + " public sealed class Holder { " + member + " }";
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "LambdaRefOutSubject",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var model = compilation.GetSemanticModel(tree);
        var symbol = (IMethodSymbol)model.GetSymbolInfo(lambda, token).Symbol!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, symbol) { AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, symbol, model, token, checkExpressionTree: false, standaloneContext: context)!;
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("System.ReadOnlySpan<byte>", "var destination = writer.GetSpan();", "destination", true)]
    [TestCase("scoped System.ReadOnlySpan<byte>", "var destination = writer.GetSpan();", "destination", false)]
    [TestCase("System.ReadOnlySpan<byte>", "var destination = writer.GetSpan(); destination = default;", "destination", false)]
    [TestCase("System.ReadOnlySpan<byte>", "var destination = writer.GetSpan(); var copy = destination;", "copy", false)]
    public async Task StaticGenericWriterCallsRequireCallerLifetimeSpans(
        string sourceType, string setup, string destination, bool admitted)
    {
        ArgumentNullException.ThrowIfNull(sourceType);
        ArgumentNullException.ThrowIfNull(setup);
        ArgumentNullException.ThrowIfNull(destination);

        var source = $$"""
            public struct S
            {
                public static void Run<T>(ref T writer, {{sourceType}} value) where T : System.Buffers.IBufferWriter<byte>
                {
                    {{setup}}
                    if (value.Length <= {{destination}}.Length)
                    {
                        value.CopyTo({{destination}});
                        writer.Advance(value.Length);
                    }
                    else
                    {
                        WriteMultiSegment(ref writer, value, {{destination}});
                    }
                }

                static void WriteMultiSegment<T>(ref T writer, in System.ReadOnlySpan<byte> source, System.Span<byte> target)
                    where T : System.Buffers.IBufferWriter<byte>
                {
                    writer.Advance(source.Length);
                }
            }
            """;

        var lowered = await LowerDeclaredMemberAsync(source, "S", "Run", TestContext.CurrentContext.CancellationToken);

        Assert.That(lowered.IsExact, Is.EqualTo(admitted), lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task StaticGenericWriterCallsCanForwardAnInputSpanByReadonlyReference()
    {
        const string source = """
            public struct S
            {
                public static void Run<T>(ref T writer, System.ReadOnlySpan<byte> value, System.Span<byte> target)
                    where T : System.Buffers.IBufferWriter<byte>
                    => Write(ref writer, value, target);

                static void Write<T>(ref T writer, in System.ReadOnlySpan<byte> value, System.Span<byte> target)
                    where T : System.Buffers.IBufferWriter<byte>
                    => writer.Advance(value.Length);
            }
            """;

        var lowered = await LowerDeclaredMemberAsync(source, "S", "Run", TestContext.CurrentContext.CancellationToken);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    private static async Task<FrontendProgramLoweringResult> LowerDeclaredMemberAsync(
        string source,
        string typeName,
        string methodName,
        CancellationToken cancellationToken
    )
    {
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp12), cancellationToken: cancellationToken);
        var compilation = CSharpCompilation.Create(
            "RefOutStructSubject",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, nullableContextOptions: NullableContextOptions.Enable)
        );
        CompilationAssert.NoErrors(compilation);
        var syntax = (await tree.GetRootAsync(cancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method =>
                method.Identifier.ValueText == methodName
                && method.Parent is TypeDeclarationSyntax parent
                && parent.Identifier.ValueText == typeName
            );
        var model = compilation.GetSemanticModel(tree);
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, (IMethodSymbol)model.GetDeclaredSymbol(syntax, cancellationToken)!)
        {
            AdmitsUnknownInitializerCalls = true,
            AdmitsReferenceParameters = true,
        };
        context.ModelReceiver();
        var graph = ControlFlowGraph.Create(syntax, model, cancellationToken)!;
        return RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, cancellationToken, opaqueCalls: true);
    }
}
