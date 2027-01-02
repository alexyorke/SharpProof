using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.FlowAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DeconstructionAssignmentLoweringTests
{
    private const string Members =
        "static (int, string) P(int x) => (x, \"s\"); static (int, int, bool) T(int x) => (x, x, true); "
        + "static (string?, int?) N(int x) => (null, x); static async System.Threading.Tasks.Task<(int, int)> A(int x) { await System.Threading.Tasks.Task.Yield(); return (x, x); } static int f;";
    private const string Types =
        "public sealed class Pt { public int X; public int Y; public void Deconstruct(out int x, out int y) { x = X; y = Y; } }";

    [TestCase("var (a, b) = P(x); return a;")]
    [TestCase("var (a, _) = P(x); return a;")]
    [TestCase("var (_, b) = P(x); return x;")]
    [TestCase("var (_, _) = P(x); return x;")]
    [TestCase("int a; string b; (a, b) = P(x); return a;")]
    [TestCase("(int a, string b) = P(x); return a;")]
    [TestCase("(var a, var b) = P(x); return a;")]
    [TestCase("int a; (a, var b) = P(x); return a + b.Length;")]
    [TestCase("var (a, b, c) = T(x); return c ? a + b : 0;")]
    [TestCase("var (s, n) = N(x); return n ?? 0;")]
    [TestCase("int a = 1, b = 2; (a, b) = (b, a); return a;")]
    [TestCase("int a = 1, b = 2; (a, b) = (b, a + x); return b;")]
    [TestCase("var (a, b) = (x, x + 1); return b;")]
    [TestCase("int a, b; string c; (a, (b, c)) = (1, (2, \"s\")); return a;")]
    [TestCase("var (a, b, c, d, e, g, h, i) = (1, 2, 3, 4, 5, 6, 7, 8); return a;")]
    [TestCase("var (id, (_, value)) = (x, (x++, 2)); return x;")]
    [TestCase("long a; (_, (a, _)) = (x, (1, 2)); return x;")]
    [TestCase("var (a, b) = P(x); var (c, d) = P(a); return c;")]
    [TestCase("var (a, b) = P(x); a = 3; return a;")]
    [TestCase("int a = 0; for (var i = 0; i < x; i++) { (a, _) = P(i); } return a;")]
    [TestCase("int a; string b; var t = ((a, b) = P(x)); return t.Item1;")]
    public void ALocalOrADiscardTakesAnUnknownValue(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " } " + Members, Types);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void AnAwaitedTupleIsDeconstructed()
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<int> Target(int x) { var (a, b) = await A(x); return a + b; } " + Members,
            Types,
            admitsAsync: true
        );
        var context = new TotalLoweringContext(subject.Factory, subject.Context.Target) { AdmitsAsync = true };
        var lowering = RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
    }

    [Test]
    public void TheTupleRunsOnceAndEachLocalIsStoredOnce()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { var (a, b) = P(x); return a; } " + Members, Types);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToImmutableArray();

        Assert.That(instructions.OfType<IrHavocInstruction>().Count(), Is.GreaterThanOrEqualTo(2));
    }

    [Test]
    public void AComputedTupleOverwritesEachNestedLocal()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target((int, (int, int)) row) { var (id, (_, value)) = row; return id + value; }"
        );
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());
        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrWriteInstruction>().Count(static write => write.Region == IrWriteRegion.Local), Is.EqualTo(2));
        Assert.That(instructions.OfType<IrHavocInstruction>().Count(), Is.GreaterThanOrEqualTo(2));
    }

    [TestCase("(x, y) = (y, x); return x * 10 + y;")]
    [TestCase("(x, y) = (y, x % y); return x * 10 + y;")]
    [TestCase("(x, _) = (x + 1, y++); return x * 10 + y;")]
    [TestCase("int a; (x, a) = (x, x++); return x * 10 + a;")]
    [TestCase("(x, x) = (x + 1, x + 2); return x;")]
    [TestCase("try { (x, y) = (y, x / (y - y)); } catch (System.DivideByZeroException) { return x; } return y;")]
    public void ParameterTargetsReadAllElementsBeforeTheFirstWrite(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target(int x, int y) { " + body + " }");
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var expected = subject.Invoke([7, 3]);
        var replay = subject.Execute(lowering, [7, 3]);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger((int)expected!)));
    }

    [TestCase("int a = 7, b = 3; (a, b) = (b, a); return a * 10 + b;")]
    [TestCase("int a = 7, b = 3; (a, b) = (b, a % b); return a * 10 + b;")]
    [TestCase("int a = 7, b = 3; (a, _) = (a + 1, b++); return a * 10 + b;")]
    [TestCase("int a = 7; (a, a) = (a + 1, a + 2); return a;")]
    public void LocalLiteralTargetsReadAllElementsBeforeTheFirstWrite(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }");
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var expected = subject.Invoke([]);
        var replay = subject.Execute(lowering, []);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger((int)expected!)));
    }

    [Test]
    public void ParameterTargetsCanReceiveAComputedTuple()
    {
        using var subject = TypedProgramSubject.Create("int Target(int x) { (x, _) = P(x); return x; } " + Members, Types);
        var lowering = Lower(subject);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var instructions = lowering.Program.Blocks.SelectMany(static block => block.Instructions);

        Assert.That(instructions.OfType<IrWriteInstruction>().Count(static write => write.Region == IrWriteRegion.Local), Is.EqualTo(1));
    }

    [TestCase("int Target(ref int x) { (x, _) = (1, 2); return x; }")]
    [TestCase("int Target(out int x) { (x, _) = (1, 2); return x; }")]
    [TestCase("int Target(int x) { (x, _) = (1, 2); System.Func<int> read = () => x; return read(); }")]
    public void ByReferenceAndCapturedParametersStayOutsideTheTuplePath(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        subject.Context.AdmitsReferenceParameters = true;

        Assert.That(Lower(subject).IsExact, Is.False);
    }

    [TestCase("int a; (a, f) = (1, 2); return a;")]
    [TestCase("long a; string b; (a, b) = P(x); return 1;")]
    [TestCase("long a; var pair = (x, (1, 2)); (_, (a, _)) = pair; return x;")]
    [TestCase("int a = 0; ref int r = ref a; (r, _) = (1, 2); return a;")]
    [TestCase("int a = 0; ref int r = ref a; (_, (r, _)) = (x, (1, 2)); return a;")]
    [TestCase("var (a, _) = (x, __refvalue(__makeref(x), int)); return a;")]
    public void UnsupportedTargetsAndConversionsKeepTheRefusal(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        using var subject = TypedProgramSubject.Create("int Target(int x) { " + body + " } " + Members, Types);

        Assert.That(Lower(subject).IsExact, Is.False);
    }

    [TestCase("void Target<T>(T[] a, int i, int j) { (a[i], a[j]) = (a[j], a[i]); }")]
    [TestCase(
        "T[] Target<T>(T[] array) { if (array == null || array.Length < 2) return array; var r = new System.Random(); for (var i = array.Length - 1; i > 0; i--) { var j = r.Next(0, i + 1); (array[i], array[j]) = (array[j], array[i]); } return array; }"
    )]
    [TestCase("void Target(int[] a, int i, int j) { (a[i++], a[j]) = (a[j], a[i]); }")]
    [TestCase("void Target(int[] a, int i, int j) { (a[i], a[j]) = (i = 2, j = 3); }")]
    [TestCase("void Target(int[] a, int[] b, int i) { (a[i], b[i]) = (b[i], a[i]); }")]
    [TestCase("int Target() { int[] z = new int[2]; (z[0], z[1]) = (1, 2); return z[0]; }")]
    public void ArrayTargetsCaptureLocationsBeforeStoringTheTuple(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var writes = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>();

        Assert.That(writes.Count(write => write.Region == IrWriteRegion.Element), Is.EqualTo(2));
    }

    [TestCase("void Target(int[] a, int i) { (a[__refvalue(__makeref(i), int)], a[1]) = (1, 2); }")]
    [TestCase("void Target(int[] a, int i) { (a[0], a[1]) = (1, __refvalue(__makeref(i), int)); }")]
    [TestCase("void Target(int[] a, int i) { (a[0], _) = Pair(__refvalue(__makeref(i), int)); } static (int, int) Pair(int x) => (x, x);")]
    [TestCase("void Target(dynamic[] a, int i) { (a[0], a[1]) = (a[1], a[0]); }")]
    public void ArrayTargetsRequireSupportedLocationsAndValues(string member)
    {
        using var subject = TypedProgramSubject.Create(member);

        Assert.That(Lower(subject).IsExact, Is.False);
    }

    [TestCase("void Target(object[] a, object x, object y) { (a[0], a[1]) = (x, y); }")]
    [TestCase("void Target(System.IComparable[] a, System.IComparable x, System.IComparable y) { (a[0], a[1]) = (x, y); }")]
    [TestCase("void Target(Pair[] a, int i, int j) { (a[i], a[j]) = (a[j], a[i]); }")]
    [TestCase("void Target(int[][] a, int i, int j) { (a[i], a[j]) = (a[j], a[i]); }")]
    public void ArrayTargetsAcceptObjectInterfaceStructAndJaggedElements(string member)
    {
        using var subject = TypedProgramSubject.Create(member, "public struct Pair { public int X; public int Y; }");
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var writes = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrWriteInstruction>();
        Assert.That(writes.Count(static write => write.Region == IrWriteRegion.Element), Is.EqualTo(2));
    }

    [TestCase("void Target(object[] a, object x, object y) { (a[0], a[1]) = (x, y); }")]
    [TestCase("void Target(System.IComparable[] a, System.IComparable x, System.IComparable y) { (a[0], a[1]) = (x, y); }")]
    public void CovariantArrayTupleTargetsKeepArrayTypeMismatchGuards(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var unknownThrows = lowered.Program.Blocks
            .SelectMany(static block => block.Instructions)
            .OfType<IrThrowInstruction>()
            .Count(static t => t.ExceptionKind == IrExceptionKind.Unknown);
        Assert.That(unknownThrows, Is.GreaterThanOrEqualTo(2));
    }

    [Test]
    public void JaggedArraySwapLowersWithTwoElementWrites()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int[][] a, int i, int j) { (a[i], a[j]) = (a[j], a[i]); return a.Length; }"
        );
        var lowered = Lower(subject);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var writes = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrWriteInstruction>();
        Assert.That(writes.Count(static write => write.Region == IrWriteRegion.Element), Is.EqualTo(2));
    }

    [TestCase("void Target(int[] a, int i) { (a[0], a[1]) = P(i); } static (int, int) P(int n) => (n,n);")]
    [TestCase("void Target(int[] a, int i) { int x; (a[i], x) = (1, 2); }")]
    [TestCase("void Target(int[] a, int i) { (a[0], i) = (1, 2); }")]
    [TestCase("void Target(int i) { var a = new int[2]; (a[i], _) = P(i); } static (int, int) P(int n) => (n,n);")]
    [TestCase("void Target(int i) { var a = new Pt[2]; (a[i], _) = Pair(); } static (Pt, string) Pair() => (new Pt(), null);")]
    [TestCase(
        "void Target(int i) { var a = new System.Func<int>[2]; (a[i], string name) = Pair(); } static (System.Func<int>, string) Pair() => (null, null);"
    )]
    [TestCase("void Target(int[] a, int i) { (a[0], _) = (2, i++); }")]
    [TestCase("void Target(int[] a, int i) { (a[0], _) = Pair(i); } static (int, int) Pair(int n) => (n,n);")]
    public void ArrayAndLocalTargetsAcceptComputedTuplesAndDiscards(string member)
    {
        using var subject = TypedProgramSubject.Create(member, Types);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var writes = lowered.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>();

        Assert.That(writes.Any(write => write.Region == IrWriteRegion.Element), Is.True);
    }

    [TestCase("int x, y; void Target() { (x, y) = (y, x); }")]
    [TestCase("string version; int downloads; void Target() { (version, downloads) = Read(); } (string, int) Read() => (null, 1);")]
    [TestCase(
        "string version; int downloads; async System.Threading.Tasks.Task Target() { (version, downloads) = await Read(); } async System.Threading.Tasks.Task<(string, int)> Read() { await System.Threading.Tasks.Task.Yield(); return (null, 1); }"
    )]
    [TestCase("System.Uri index; bool cached; void Target(System.Uri uri) { (index, cached) = (uri, true); }")]
    [TestCase("int x, y; void Target() { (this.x, this.y) = (1, 2); }")]
    [TestCase(
        "bool WelcomeShown { get; set; } string ReleaseNotesShown { get; set; } void Target(string version) { (WelcomeShown, ReleaseNotesShown) = (true, version); }"
    )]
    [TestCase("int X { get; set; } int Y { get; set; } void Target() { (X, Y) = Read(); } (int, int) Read() => (1, 2);")]
    [TestCase("int x; int Y { get; set; } void Target() { (this.x, this.Y) = (1, 2); }")]
    public async Task TupleStoresToThisKeepBothFieldWrites(string member)
    {
        var lowering = await LowerInstanceAsync(member);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var writes = lowering.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>();

        Assert.That(writes.Count(write => write.Region == IrWriteRegion.Field), Is.EqualTo(2));
    }

    [TestCase("int x; static int y; void Target() { (x, y) = (1, 2); }")]
    [TestCase("int x; volatile int y; void Target() { (x, y) = (1, 2); }")]
    [TestCase("int X { get; set; } int Y { get => 1; set { } } void Target() { (X, Y) = (1, 2); }")]
    [TestCase("static int X { get; set; } int Y { get; set; } void Target() { (X, Y) = (1, 2); }")]
    [TestCase("int X { get; set; } int Y { get; set; } void Target(Subject other) { (X, other.Y) = (1, 2); }")]
    [TestCase("int x, y; void Target(int z) { (x, y) = (1, __refvalue(__makeref(z), int)); }")]
    public async Task TupleFieldStoresRequireSupportedInstanceTargets(string member)
    {
        Assert.That((await LowerInstanceAsync(member)).IsExact, Is.False);
    }

    [TestCase("int x; void Target(int y) { (x, y) = (1, 2); }")]
    [TestCase("int x; void Target(int[] values) { (x, values[0]) = (1, 2); }")]
    [TestCase("int x; int Target() { int y; (x, y) = (1, 2); return y; }")]
    [TestCase("int x; void Target(int y) { (x, _) = Pick(y); } static (int, int) Pick(int n) => (n, 2);")]
    [TestCase("int X { get; set; } void Target(int y) { (X, _) = Pick(y); } static (int, int) Pick(int n) => (n, 2);")]
    [TestCase(
        "string text; async System.Threading.Tasks.Task Target(string input) { (text, input) = await Read(input); } async System.Threading.Tasks.Task<(string, string)> Read(string input) { await System.Threading.Tasks.Task.Yield(); return (input, input); }"
    )]
    public async Task FieldTuplesKeepTheOtherTargetsInOrder(string member)
    {
        var lowering = await LowerInstanceAsync(member);

        Assert.That(lowering.IsExact, Is.True, lowering.Classification.Abstention.ToString());

        var writes = lowering.Program.Blocks.SelectMany(block => block.Instructions).OfType<IrWriteInstruction>();

        Assert.That(writes.Count(write => write.Region == IrWriteRegion.Field), Is.EqualTo(1));
    }

    [TestCase("int[] a = new int[0], b = null; int i = 0; try { (a[i], b[i]) = (b[i], a[i]); } "
        + "catch (System.IndexOutOfRangeException) { return 1; } catch (System.NullReferenceException) { return 2; } return 0;")]
    [TestCase("var a = new int[1]; int i = 0, j = 1; try { (a[i], a[j]) = (i = 2, j = 3); } "
        + "catch (System.IndexOutOfRangeException) { return a[0] * 100 + i * 10 + j; } return -1;")]
    [TestCase("var a = new int[2]; int i = 0; (a[i++], a[i]) = (i = 2, 3); return a[0] * 100 + a[1] * 10 + i;")]
    [TestCase("var a = new int[1]; int i = 0; (a[i], i) = (i = 2, 3); return a[0] * 10 + i;")]
    [TestCase("var a = new int[1]; var b = a; (a[0], b[0]) = (1, 2); return a[0];")]
    public void ArrayAddressesAndStoresRunInTheSameOrderAsCompiledCode(string body)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }");
        var lowered = Lower(subject);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var expected = subject.Invoke([]);
        var replay = subject.Execute(lowered, []);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.IntegerNumericValue, Is.EqualTo(new System.Numerics.BigInteger((int)expected!)));
    }

    private static async Task<FrontendProgramLoweringResult> LowerInstanceAsync(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        var tree = CSharpSyntaxTree.ParseText("public sealed class Subject { " + member + " }");
        var compilation = CSharpCompilation.Create(
            "Subject",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(m => m.Identifier.ValueText == "Target");
        var context = new TotalLoweringContext(new IrFactory(), model.GetDeclaredSymbol(method)!)
        {
            Compilation = compilation,
            AdmitsAsync = true,
        };
        return RoslynProgramLowering.LowerCandidate(
            ControlFlowGraph.Create(method, model)!,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
    }

    [Test]
    public void ASourceDefinedTupleKeepsTheRefusal()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(int x) { var (a, b) = (x, 1); return a; }",
            "namespace System { public struct ValueTuple<T, U> { public T Item1; public U Item2; "
                + "public ValueTuple(T a, U b) { throw new Exception(); } } }"
        );

        Assert.That(Lower(subject).IsExact, Is.False);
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
