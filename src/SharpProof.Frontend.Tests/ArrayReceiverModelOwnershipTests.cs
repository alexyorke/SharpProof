using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.Frontend.Host;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ArrayReceiverModelOwnershipTests
{
    [TestCase("int Target(int[][] rows) => rows.Length;", true)]
    [TestCase("long Target(object rows) => ((int[][])rows).LongLength;", true)]
    [TestCase("long Target(int[][] rows) => rows.LongLength;", true)]
    [TestCase("long Target(int[][][] rows) => rows[0].LongLength;", true)]
    [TestCase("int Target(object[][] rows) => rows.Length;", true)]
    [TestCase("int Target(ref int[][] rows) => rows.Length;", false)]
    [TestCase("int Target(int[][][] rows) => rows.Length;", true)]
    [TestCase("int Target(int[,][] rows) => rows.Length;", true)]
    [TestCase("int Target(int[][,] rows) => rows.Length;", true)]
    [TestCase("int Target(dynamic[] rows) => rows.Length;", true)]
    [TestCase("int Target(dynamic[,] rows) => rows.Length;", true)]
    [TestCase("int Target(dynamic[][] rows) => rows.Length;", true)]
    [TestCase("int Target(double[][][] outputs, int i) => outputs[i].Length;", true)]
    [TestCase("int Target(int[][][][] rows) => rows[0][1].Length;", true)]
    [TestCase("int Target(int[][][,] rows) => rows.Length;", true)]
    [TestCase("int Target(ref int[][][] rows) => rows.Length;", false)]
    [TestCase("int[][] Target(int[][] rows) => rows;", true)]
    public void JaggedArrayAdmissionIsLimitedToByValueVectors(string members, bool expected)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.Context.HasScalarSignature, Is.EqualTo(expected));
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true).IsExact, Is.EqualTo(expected));
    }

    [TestCase("int Target(int n) { var matrix = new int[n, 2]; return n; }", true)]
    [TestCase("int Target(int n) { var matrix = new string[2, n]; return n; }", true)]
    [TestCase("int Target(int n) { var matrix = new int[n, 2, 3]; return n; }", true)]
    [TestCase("string[,,,] Target(int n) => new string[n, 1, 2, 3];", true)]
    [TestCase("int Target(int n) { var matrix = new System.Guid[n, 2, 3]; return n; }", true)]
    [TestCase("int Target(int n) { var matrix = new decimal[n, 2]; return n; }", true)]
    [TestCase("int Target(int n) { var matrix = new float[n, 2]; return n; }", true)]
    [TestCase("double[,] Target(int rows, int columns) => new double[rows, columns];", true)]
    [TestCase("int Target(int n) { var matrix = new System.Guid[n, 2]; return n; }", true)]
    [TestCase("double?[,] Target(int rows, int columns) => new double?[rows, columns];", true)]
    [TestCase("int?[,] Target(int n) => new int?[n, 2];", true)]
    [TestCase("System.Guid?[,] Target(int n) => new System.Guid?[n, 2];", true)]
    [TestCase("System.DateTime[,] Target(int rows, int columns) => new System.DateTime[rows, columns];", true)]
    [TestCase("System.TimeSpan[,,] Target(long rows, uint columns) => new System.TimeSpan[rows, columns, 2];", true)]
    [TestCase("T[,] Target<T>(int rows) => new T[rows, 2];", true)]
    [TestCase("int Target(int n) { var matrix = new int[,] { { n } }; return n; }", true)]
    [TestCase("int Target(int n) { var matrix = new int[,] { { n, System.Math.Abs(n) } }; return n; }", false)]
    [TestCase("int Target(int n) { var matrix = new string[,] { { n.ToString() } }; return n; }", false)]
    [TestCase("int Target(int n) { var matrix = new int[System.Math.Abs(n), 2]; return n; }", false)]
    [TestCase("int Target(int n) { var matrix = new int[2, System.Math.Abs(n)]; return n; }", false)]
    [TestCase("int Target(int n) { var matrix = new System.Guid[n, System.Math.Abs(n)]; return n; }", false)]
    public void RectangularArrayAdmissionRequiresSupportedDimensionsAndElements(string member, bool expected)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: false).IsExact, Is.EqualTo(expected));
    }

    [Test]
    public void MatrixInitializersEvaluateExpressionsInRowOrder()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() { int n = 0; var m = new[,] { { n = 1, n += 2 }, { n *= 4, n += 5 } }; return n; }"
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: false);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var result = subject.Execute(lowered, []);

        Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(result.ReturnValue!.Integer, Is.EqualTo(17));
    }

    [TestCase("int[][] Target(int n) => new int[n][];", true)]
    [TestCase("object[][] Target(int n) { return new object[n][]; }", true)]
    [TestCase("byte[][] Target(ushort[] input) { var rows = new byte[input.Length][]; return rows; }", true)]
    [TestCase("byte[][] Target(int n, byte[] row) { byte[][] rows = new byte[n][]; if (n > 0) rows[0] = row; return rows; }", true)]
    [TestCase("int[][] Target(int[][] rows) { var local = rows; return local; }", true)]
    [TestCase("int[][] Target(int[][] rows) { var local = new int[1][]; local = rows; return local; }", true)]
    [TestCase("int[][] Target(int[] row) => new int[][] { row };", true)]
    [TestCase("int[][] Target(int[] row) => [row, row];", true)]
    [TestCase("byte[][] Target(System.Collections.Generic.List<byte[]> rows) => rows.ToArray();", true)]
    [TestCase("int[][] Target() => null;", true)]
    [TestCase("int[][] Target() => [];", true)]
    [TestCase("int[][] Target(bool use, int[][] rows) => use ? rows : new int[1][];", true)]
    [TestCase("int[][][] Target() => new int[1][][];", true)]
    [TestCase("int[][][] Target(int[][][] cube) => cube;", true)]
    [TestCase("int[][][] Target(int[][] slice) => new int[][][] { slice };", true)]
    [TestCase("int[][][] Target(int[][] slice) => [slice, slice];", true)]
    [TestCase("int[][][] Target() => [];", true)]
    [TestCase("int[][][] Target() => null;", true)]
    [TestCase("int[,][] Target(int rows, int cols) => new int[rows, cols][];", true)]
    [TestCase("int[,][] Target(int[,][] grid) => grid;", true)]
    [TestCase("int[][,] Target(int n) => new int[n][,];", true)]
    [TestCase("int[][,] Target(int[,] matrix) => new int[][,] { matrix };", true)]
    [TestCase("int[][,] Target() => [];", true)]
    [TestCase("dynamic[] Target(int n) => new dynamic[n];", true)]
    [TestCase("dynamic[] Target() => [];", true)]
    [TestCase("dynamic[] Target(object[] values) => values;", true)]
    [TestCase("object[] Target(dynamic[] values) => values;", true)]
    [TestCase("dynamic[,] Target(int rows, int cols) => new dynamic[rows, cols];", true)]
    [TestCase("dynamic[][] Target(int n) => new dynamic[n][];", true)]
    [TestCase("int[][][] Target(int[][] rows) => new[] { rows, rows };", true)]
    [TestCase("int[][][] Target(int x, int y, int z) { var rows = new int[x][][]; for (int i = 0; i < x; i++) { rows[i] = new int[y][]; for (int j = 0; j < y; j++) rows[i][j] = new int[z]; } return rows; }", true)]
    [TestCase("T[][][] Target<T>(int x, int y) { var rows = new T[x][][]; for (int i = 0; i < rows.Length; i++) { T[][] row = new T[y][]; rows[i] = row; } return rows; }", true)]
    [TestCase("int[][][][] Target(int[][][][] rows) => rows;", true)]
    [TestCase("int[][][] Target(ref int[][][] rows) => rows;", false)]
    [TestCase("int[][] Target(bool use, int[][] rows) { if (use) return rows; return new int[1][]; }", true)]
    public void JaggedArrayResultsPreserveByValueReferencesAndAllocations(string members, bool expected)
    {
        ArgumentNullException.ThrowIfNull(members);

        using var subject = TypedProgramSubject.Create(members);

        Assert.That(subject.Context.HasScalarSignature, Is.EqualTo(expected));
        var lowered = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.EqualTo(expected), lowered.Classification.Abstention.ToString());
    }

    [TestCase("void Target(out int[][] rows) { rows = null; }", true)]
    [TestCase("void Target(out int[][] rows, int n) { rows = new int[n][]; }", true)]
    [TestCase("void Target(out int[][] rows, int[] row) { rows = [row]; }", true)]
    [TestCase("void Target(out int[][] rows) { rows = []; }", true)]
    [TestCase("void Target(out int[][] rows, int[][] input) { var copy = input; rows = copy; }", true)]
    [TestCase("void Target(ref int[][] rows, int[][] other) { if (rows == null) rows = other; }", true)]
    [TestCase("int Target(ref int[][] rows) => rows.Length;", false)]
    [TestCase("int Target(in int[][] rows) => rows.Length;", false)]
    [TestCase("int Target(ref readonly int[][] rows) => rows.Length;", false)]
    [TestCase("void Target(out int[][][] cube, int n) { cube = new int[n][][]; }", true)]
    [TestCase("void Target(ref int[][][] cube, int[][][] other) { cube = other; }", true)]
    [TestCase("void Target(out int[,][] grid, int n, int m) { grid = new int[n, m][]; }", true)]
    [TestCase("void Target(out int[][,] grid, int n) { grid = new int[n][,]; }", true)]
    [TestCase("void Target(out dynamic[] values, int n) { values = new dynamic[n]; }", true)]
    [TestCase("void Target(ref dynamic[] values, dynamic[] other) { values = other; }", true)]
    [TestCase("int[][] Target(ref int x) { x++; return new int[x][]; }", true)]
    [TestCase("int[][] Target(out int count, int[][] rows) { count = rows.Length; return rows; }", true)]
    [TestCase("int[][] Target(in int n) => new int[n][];", false)]
    [TestCase("int[][][] Target(ref int x) { x++; return new int[x][][]; }", true)]
    [TestCase("int[][] Target(out int[][] alias) { alias = new int[1][]; return alias; }", true)]
    public void ArrayReferenceParametersAndCombinedArrayReturnsLowerAtRoot(string member, bool writesParameter)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member);
        subject.Context.AdmitsReferenceParameters = true;

        Assert.That(subject.Context.HasScalarSignature, Is.True);
        var lowered = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var parameterWrites = lowered
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrWriteInstruction>()
            .Count(static write => write.Region == IrWriteRegion.Parameter);
        Assert.That(parameterWrites > 0, Is.EqualTo(writesParameter));
    }

    [Test]
    public void PointerArraysAreAdmittedInSignatures()
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static unsafe class Subject { public static int*[] ReturnPtr() => null; public static void ParamPtr(int*[] values) { } public static void OutPtr(out int*[] values) { values = null; } public static void RefPtr(ref int*[] values) { } }"
        );
        var compilation = CSharpCompilation.Create(
            "PointerArrays",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary, allowUnsafe: true)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var methods = tree.GetRoot().DescendantNodes().OfType<MethodDeclarationSyntax>().ToArray();
        Assert.That(methods, Has.Length.EqualTo(4));
        foreach (var syntax in methods)
        {
            var symbol = model.GetDeclaredSymbol(syntax)!;
            var context = new TotalLoweringContext(new IrFactory(), symbol)
            {
                Compilation = compilation,
                AdmitsReferenceParameters = true,
            };
            Assert.That(context.HasScalarSignature, Is.True, symbol.Name);
        }
    }

    [TestCase("int Target(Storage box) => box.Rows.Length;")]
    [TestCase("int Target(Storage box, int i) => box.Rows[i].Length;")]
    [TestCase("int[][][] Target(Storage box) => box.Rows;")]
    public void NestedArrayFieldsUseTheDeclaredVectorType(string method)
    {
        using var subject = TypedProgramSubject.Create(method, "public class Storage { public int[][][] Rows; }");
        var lowered = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase(true, 3)]
    [TestCase(false, 2)]
    public void JaggedArrayReturnsCanUseAScalarOutput(bool large, int expected)
    {
        using var subject = TypedProgramSubject.Create(
            "int[][][] Target(bool large, out int length) { length = large ? 3 : 2; return new int[length][][]; }"
        );
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.AdmitsOutParameters = true;
        var lowered = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var writes = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrWriteInstruction>();
        Assert.That(writes.Any(static write => write.Region == IrWriteRegion.Parameter), Is.True);
        var replay = subject.Execute(lowered, [large, 99]);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.Elements, Has.Length.EqualTo(expected));
        Assert.That(replay.ConsumedApproximation, Is.False);
    }

    [TestCase("int[][] Target(int[][] rows) => Forward(rows); static int[][] Forward(int[][] value) => value;")]
    [TestCase("int Target(int[][] rows) => Size(rows); static int Size(int[][] value) => value.Length;")]
    [TestCase("int Target(int[][] rows) => Count(rows); static int Count<T>(T[][] value) => value.Length;")]
    [TestCase("int[][][] Target(int[][][] groups) => Keep(groups); static T[] Keep<T>(T[] input) => input;")]
    [TestCase("int[][] Target(int[][] rows) => Forward(rows); static T[][] Forward<T>(T[][] input) => input;")]
    [TestCase("int[][] Target(int[][] rows) => Forward<int[]>(rows); static T[] Forward<T>(T[] input) => input;")]
    [TestCase("int[][] Target(int[][] rows) => Forward<int[][]>(rows); static T Forward<T>(T input) => input;")]
    [TestCase("double?[] Target(double?[][] rows) => Forward(rows)[0]; static T[][] Forward<T>(T[][] input) => input;")]
    [TestCase("int[][][] Target(int[][][] rows) => Forward(rows); static T[][][] Forward<T>(T[][][] input) => input;")]
    [TestCase("int[][] Target(int n) => Allocate<int>(n); static T[][] Allocate<T>(int n) => new T[n][];")]
    [TestCase("int[][] Target() => Missing<int[][]>(); static T Missing<T>() => default(T);")]
    [TestCase("int[][] Target(int[][] rows) => Copy(rows); static T[][] Copy<T>(T[][] input) => new T[][] { input[0] };")]
    [TestCase("int[][] Target(int n) => Allocate(n); static int[][] Allocate(int n) => new int[n][];")]
    [TestCase("int[][] Target(int[][] rows) { static int[][] Keep(int[][] value) => value; return Keep(rows); }")]
    [TestCase("int[][] Target(int[][] rows) { T[][] Forward<T>(T[][] input) => input; return Forward(rows); }")]
    [TestCase("int[][,] Target(int[][,] grids) { static T[][,] Keep<T>(T[][,] input) => input; return Keep(grids); }")]
    [TestCase(
        "int[][] Target(int[][] rows, Reader reader) => reader.Forward(rows); "
            + "public sealed class Reader { public T[][] Forward<T>(T[][] input) => input; }"
    )]
    [TestCase(
        "int[][,] Target(int[][,] grids, Reader reader) => reader.Keep(grids); "
            + "public sealed class Reader { public T[][,] Keep<T>(T[][,] input) => input; }"
    )]
    [TestCase("int Target(int[][] rows) => Size(ref rows); static int Size(ref int[][] value) => value.Length;")]
    [TestCase("int[][,] Target(int[][,] rows) => Keep(rows); static T Keep<T>(T input) => input;")]
    [TestCase("int[,][] Target(int[,][] rows) => Keep(rows); static T Keep<T>(T input) => input;")]
    [TestCase("int[][,] Target(int[][,] rows) => Keep(rows); static T[][,] Keep<T>(T[][,] input) => input;")]
    [TestCase("int[,][] Target(int[,][] rows) => Keep(rows); static T[,][] Keep<T>(T[,][] input) => input;")]
    [TestCase("int[][,] Target(int[][,] rows) => Keep(rows); static T[] Keep<T>(T[] input) => input;")]
    [TestCase("int[,][] Target(int[,][] rows) => Keep(rows); static T[,] Keep<T>(T[,] input) => input;")]
    [TestCase("int[][,] Target(int n) => Create<int>(n); static T[][,] Create<T>(int n) => new T[n][,];")]
    [TestCase("int[][,] Target() => Missing<int[][,]>(); static T Missing<T>() => default;")]
    [TestCase("int[,][] Target() => Missing<int[,][]>(); static T Missing<T>() => default(T);")]
    [TestCase("int[,] Target(int[][,] rows) => Keep(rows)[0]; static T Keep<T>(T input) => input;")]
    [TestCase("int[] Target(int[,][] rows) => Keep(rows)[0, 0]; static T Keep<T>(T input) => input;")]
    public void SourceCallsCanPassAndReturnNestedVectors(string method)
    {
        ArgumentNullException.ThrowIfNull(method);

        using var subject = TypedProgramSubject.Create(method);
        var lowered = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: false);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
    }

    [TestCase("int Target(int[] row) => Size(row); static int Size(params int[][] value) => value.Length;")]
    [TestCase("object[][] Target(string[][] rows) { T[][] Keep<T>(T[][] input) => input; return Keep<object>(rows); }")]
    public void SourceFramesRequireExplicitNestedArrayArgumentsWithoutOpaqueCalls(string method)
    {
        ArgumentNullException.ThrowIfNull(method);

        using var subject = TypedProgramSubject.Create(method);
        var lowered = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: false);
        Assert.That(lowered.IsExact, Is.False);
    }

    [Test]
    public void SourceFramesPreserveNestedArrayIdentity()
    {
        using var subject = TypedProgramSubject.Create(
            "int[][] Target(int[][] rows) => Forward(rows); static int[][] Forward(int[][] input) => input;"
        );
        var lowered = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var entry = subject.Context.Parameters.Single().Entry;
        var type = subject.Factory.GetVariableInfo(entry).Type;
        var rows = subject.Factory.CreateSequenceValue(type, []);
        var replay = new IrProgramInterpreter(subject.Factory).Execute(lowered.Program, ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, rows));
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue, Is.SameAs(rows));
    }

    [TestCase("new int[][] { first, second, first }")]
    [TestCase("[first, second, first]")]
    [TestCase("Build(first, second); static T[][] Build<T>(T[] first, T[] second) => new T[][] { first, second, first }")]
    public void JaggedInitializersStoreEachRowReferenceInOrder(string initializer)
    {
        using var subject = TypedProgramSubject.Create("int[][] Target(int[] first, int[] second) => " + initializer + ";");
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var factory = subject.Factory;
        var first = subject.Context.Parameters[0].Entry;
        var second = subject.Context.Parameters[1].Entry;
        var type = factory.GetVariableInfo(first).Type;
        var a = factory.CreateSequenceValue(type, [factory.CreateIntegerValue(1)]);
        var b = factory.CreateSequenceValue(type, [factory.CreateIntegerValue(1)]);
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(first, a).Add(second, b);
        var replay = new IrProgramInterpreter(factory).Execute(lowered.Program, inputs);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned), replay.Unsupported?.Detail);
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.Elements, Has.Length.EqualTo(3));
        for (var index = 0; index < 3; index++)
        {
            Assert.That(replay.Heap!.TryReadElement(replay.ReturnValue, index, out var stored), Is.True);
            Assert.That(stored, Is.SameAs(index == 1 ? b : a));
        }
    }

    [TestCase("int Target(int[][] rows) { var local = rows; return local.Length; }")]
    [TestCase("int Target(int[][][] values) { var row = values[0]; return row.Length; }")]
    [TestCase("int Target(int[][] values, bool use) { var local = use ? values : null; return local == null ? 0 : local.Length; }")]
    [TestCase("int Target(int[][] values, bool use) { var local = use ? Lookup(values) : null; return local?[0]?.Length ?? 0; } static int[][] Lookup(int[][] values) => values;")]
    [TestCase("int Target(int[][] rows) => Forward(rows).Length; static int[][] Forward(int[][] value) => value;")]
    [TestCase("int Target(int n) { var local = new int[n][]; return local.Length; }")]
    [TestCase("int Target(int n) { var local = new int[n][]; if (n > 0) local[0] = new int[1]; return local.Length; }")]
    [TestCase("int Target(int a) { var x = new object[][] { new object[1] }; return x.Length; }")]
    [TestCase("int Target() { try { int[][] rows = null; return rows == null ? 0 : 1; } catch { return 2; } }")]
    [TestCase("int Target(int[] row) { int[][] local = [row, row]; return local.Length; }")]
    [TestCase("int Target(int n) { var local = new int[n][,]; return local.Length; }")]
    public void NestedVectorLocalsAreIndependentOfReturnType(string method)
    {
        ArgumentNullException.ThrowIfNull(method);

        using var subject = TypedProgramSubject.Create(method);
        var lowered = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(int[][] rows) { ref var copy = ref rows; return copy.Length; }")]
    [TestCase("int Target(object values) { var rows = (int[][])values; return rows.Length; }")]
    public void NestedVectorLocalsRequireSupportedByValueStorage(string method)
    {
        ArgumentNullException.ThrowIfNull(method);

        using var subject = TypedProgramSubject.Create(method);
        Assert.That(subject.LowerSourceCalls(arrayModels: true, opaqueCalls: false).IsExact, Is.False);
    }

    [TestCase("int[][,] Target(int[][,] rows) => Keep(rows); static T Keep<T>(T input) => input;")]
    [TestCase("int[,][] Target(int[,][] rows) => Keep(rows); static T Keep<T>(T input) => input;")]
    public void GenericMixedRankResultsRetainTheOriginalReference(string method)
    {
        ArgumentNullException.ThrowIfNull(method);
        using var subject = TypedProgramSubject.Create(method);
        var lowered = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: false);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());

        var entry = subject.Context.Parameters.Single().Entry;
        var type = subject.Factory.GetVariableInfo(entry).Type;
        var rows = subject.Factory.GetTypeInfo(type).Kind == IrTypeKind.Sequence
            ? subject.Factory.CreateSequenceValue(type, [])
            : subject.Factory.CreateReferenceValue(type, new int[1, 1][]);
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(entry, rows);
        var replay = new IrProgramInterpreter(subject.Factory).Execute(lowered.Program, inputs);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue, Is.SameAs(rows));
    }

    [Test]
    public void RowFactoryCallsKeepTheirEffectsAndResultStores()
    {
        using var subject = TypedProgramSubject.Create(
            "byte[][] Target(IEmitter emitter) => new byte[][] { emitter.Emit(), emitter.Emit() };",
            "public interface IEmitter { byte[] Emit(); }"
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrCallInstruction>().Count(), Is.EqualTo(2));
        Assert.That(instructions.OfType<IrWriteInstruction>().Count(static write => write.IsStore), Is.EqualTo(2));
    }

    [TestCase("int Target(int[] values) => ((System.Collections.Generic.IReadOnlyCollection<int>)values).Count;")]
    [TestCase("int Target(int[] values, int index) => ((System.Collections.Generic.IReadOnlyList<int>)values)[index];")]
    [TestCase("int Target(int[] values) { System.Collections.Generic.IReadOnlyList<int> view = values; return view[view.Count - 1]; }")]
    [TestCase("int Target(int[] values) => First(values); static T First<T>(System.Collections.Generic.IReadOnlyList<T> view) => view[0];")]
    public void ReadOnlyArrayViewsUseTheUnderlyingVector(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var lowered = subject.LowerSourceCalls(arrayModels: false);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("int Target(System.Collections.Generic.IReadOnlyList<int> view) => view[0];")]
    [TestCase("int Target(string[] values) => ((System.Collections.Generic.IReadOnlyList<object>)values).Count;")]
    public void ReadOnlyArrayViewsRequireAnExactScalarVector(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);

        Assert.That(subject.LowerSourceCalls(arrayModels: false).IsExact, Is.False);
    }

    [TestCase("++((System.Collections.Generic.IList<int>)values)[0]", 6)]
    [TestCase("((System.Collections.Generic.IList<int>)values)[0] += 3", 8)]
    public async Task ApproximateArrayInterfaceUpdatesRetainTheirMutation(string expression, int expected)
    {
        ArgumentNullException.ThrowIfNull(expression);

        var tree = CSharpSyntaxTree.ParseText(
            "public static class Subject { public static int Target(int[] values) { return " + expression + "; } }"
        );
        var compilation = CSharpCompilation.Create(
            "ApproximateInterfaceUpdate",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(syntax)!);
        var lowered = RoslynProgramLowering.LowerCandidate(
            Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(syntax, model)!,
            context,
            static _ => true,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true,
            approximateElementReads: true
        );

        Assert.That(lowered.IsExact, Is.True);

        var parameter = context.Parameters[0].Entry;
        var array = factory.CreateSequenceValue(factory.GetVariableInfo(parameter).Type, [factory.CreateIntegerValue(17)]);
        var writeBuilder = ImmutableArray.CreateBuilder<IrWriteInstruction>();
        var replay = new IrProgramInterpreter(factory).Execute(
            lowered.Program,
            ImmutableDictionary<ScopedIrId<IrVariableTag>, IrValue>.Empty.Add(parameter, array),
            1000,
            new IrProgramReplayOptions(_ => factory.CreateIntegerValue(5)) { WriteObserver = writeBuilder.Add }
        );
        var writes = writeBuilder.ToImmutable();

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(expected));
        Assert.That(replay.ConsumedApproximation, Is.True);
        Assert.That(writes.Count(write => write.Region == IrWriteRegion.Element && write.IsStore), Is.EqualTo(1));
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task ArraySpecializationRequiresAnUnambiguousSourceModel(bool shared)
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Subject { public static int Target(int[] values) => Helper(values); "
                + "public static int Helper(System.Collections.Generic.IList<int> values) => values.Count; }"
        );
        var compilation = CSharpCompilation.Create(
            "ArrayReceiverOwner",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        if (shared)
        {
            compilation = compilation.AddReferences(compilation.WithAssemblyName("ArrayReceiverDependency").ToMetadataReference());
        }

        CompilationAssert.NoErrors(compilation);

        var model = CompilationModelProvider.GetRootSemanticModel(compilation, tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Target");
        var target = model.GetDeclaredSymbol(syntax)!;
        var invocation = (IInvocationOperation)model.GetOperation(syntax.ExpressionBody!.Expression)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, target);
        var session = new TotalSourceCallSession(compilation, static _ => true, null, default);
        var admitted = session.TryPrepare(context, invocation.TargetMethod, null, invocation.Arguments, out var frame, out var graph);

        Assert.That(admitted, Is.EqualTo(!shared));
        if (shared)
        {
            Assert.That(frame, Is.Null);
            Assert.That(graph, Is.Null);
        }
        else
        {
            Assert.That(frame, Is.Not.Null);
            Assert.That(graph, Is.Not.Null);
            Assert.That(RoslynProgramLowering.LowerCandidate(graph!, frame!).IsExact, Is.True);
        }
    }

    [TestCase("System.Func<int> read = () => values.Count; return read();")]
    [TestCase("int Read() => values.Count; return Read();")]
    [TestCase("(values == null ? ref values : ref values) = new System.Collections.Generic.List<int>(); return values.Count;")]
    public async Task CapturedParameterReadersKeepOpaqueInterfaceBindings(string body)
    {
        global::System.ArgumentNullException.ThrowIfNull(body);

        var tree = CSharpSyntaxTree.ParseText(
            "public static class Subject { public static int Target(int[] values) => Helper(values); "
                + "public static int Helper(System.Collections.Generic.IList<int> values) { "
                + body
                + " } }"
        );
        var compilation = CSharpCompilation.Create(
            "CapturedReceiver",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Target");
        var invocation = (IInvocationOperation)model.GetOperation(syntax.ExpressionBody!.Expression)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(syntax)!);
        var session = new TotalSourceCallSession(compilation, static _ => true, null, default);

        Assert.That(session.TryPrepare(context, invocation.TargetMethod, null, invocation.Arguments, out var frame, out _), Is.True);
        Assert.That(factory.GetTypeInfo(factory.GetVariableInfo(frame!.Parameters[0].Entry).Type).Kind, Is.EqualTo(IrTypeKind.Reference));
    }

    [TestCase("return comparer.Compare(1, 2);", true)]
    [TestCase("ref var alias = ref comparer; return comparer.Compare(1, 2);", false)]
    [TestCase("(comparer == null ? ref comparer : ref comparer) = null; return comparer.Compare(1, 2);", false)]
    public async Task DefaultComparerSpecializationRejectsRefAliasedParameterStorage(string body, bool expected)
    {
        ArgumentNullException.ThrowIfNull(body);

        var tree = CSharpSyntaxTree.ParseText(
            "public static class Subject { public static int Target() => Helper(System.Collections.Generic.Comparer<int>.Default); public static int Helper(System.Collections.Generic.Comparer<int> comparer) { "
                + body
                + " } }"
        );
        var compilation = CSharpCompilation.Create(
            "ComparerReceiverOwner",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var model = compilation.GetSemanticModel(tree);
        var methods = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .ToImmutableArray();
        var invocation = (IInvocationOperation)model.GetOperation(methods[0].ExpressionBody!.Expression)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(methods[0])!);
        var session = new TotalSourceCallSession(compilation, static _ => true, null, default);

        Assert.That(session.TryPrepare(context, invocation.TargetMethod, null, invocation.Arguments, out var frame, out _), Is.True);

        var comparison = (IInvocationOperation)
            model.GetOperation(methods[1].Body!.Statements.OfType<ReturnStatementSyntax>().Single().Expression!)!;

        Assert.That(frame!.IsDefaultIntegerComparison(comparison), Is.EqualTo(expected));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task GenericCollectionHelpersPreserveConcreteParameterRepresentation(bool local, bool cfg)
    {
        const string helper = "static int Read<T>(System.Collections.Generic.IList<T> list) => list.Count == 0 ? 0 : 17;";
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Subject { public static int Target(int[] values) { return Read<int>(values); "
                + (local ? helper + " }" : " } " + helper)
                + " }"
        );
        var compilation = CSharpCompilation.Create(
            "GenericCollectionOwner",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );

        CompilationAssert.NoErrors(compilation);

        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Target");
        var rootGraph = Microsoft.CodeAnalysis.FlowAnalysis.ControlFlowGraph.Create(syntax, model)!;
        var invocation = cfg
            ? rootGraph
                .Blocks.SelectMany(block =>
                    block.Operations.Concat(block.BranchValue == null ? [] : ImmutableArray.Create(block.BranchValue))
                )
                .SelectMany(operation => operation.DescendantsAndSelf())
                .OfType<IInvocationOperation>()
                .Single()
            : (IInvocationOperation)model.GetOperation(syntax.Body!.Statements.OfType<ReturnStatementSyntax>().Single().Expression!)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(syntax)!);
        var session = new TotalSourceCallSession(compilation, static _ => true, null, default);

        Assert.That(
            session.TryPrepare(context, invocation.TargetMethod, null, invocation.Arguments, out var frame, out var graph),
            Is.True
        );
        Assert.That(
            factory.GetTypeInfo(factory.GetVariableInfo(frame!.Parameters[0].Entry).Type).Kind,
            Is.EqualTo(IrTypeKind.Sequence),
            "The helper's immutable array-backed parameter must be specialized before lowering its body."
        );
        frame.TrackArrayReceivers(graph!);
        var property = graph!
            .Blocks.SelectMany(block => block.Operations.Concat(block.BranchValue == null ? [] : ImmutableArray.Create(block.BranchValue)))
            .SelectMany(operation => operation.DescendantsAndSelf())
            .OfType<IPropertyReferenceOperation>()
            .Single();

        Assert.That(
            frame.ConcreteArray(property.Instance!),
            Is.Not.Null,
            "A prepared helper's body must retain its specialized receiver binding."
        );
        Assert.That(
            frame.ArrayCollectionReceiver(property),
            Is.Not.Null,
            "property-element="
                + property.Property.ContainingType.TypeArguments[0].ToDisplayString()
                + "; element-kind="
                + factory.GetTypeInfo(frame.Type(property.Property.ContainingType.TypeArguments[0])).Kind
                + "; same-original="
                + SymbolEqualityComparer.Default.Equals(
                    property.Property.ContainingType.TypeArguments[0].OriginalDefinition,
                    ((INamedTypeSymbol)frame.Parameters[0].Parameter.Type).TypeArguments[0].OriginalDefinition
                )
                + "; same-symbol="
                + SymbolEqualityComparer.Default.Equals(
                    property.Property.ContainingType.TypeArguments[0],
                    ((INamedTypeSymbol)frame.Parameters[0].Parameter.Type).TypeArguments[0]
                )
        );
        Assert.That(frame.HasScalarSignature, Is.True);
        Assert.That(frame.OwnsBody(graph.OriginalOperation), Is.True);

        var isolated = RoslynProgramLowering.LowerCandidate(graph, frame);

        Assert.That(
            isolated.IsExact,
            Is.True,
            isolated.Classification.Abstention + "; " + "The prepared helper must lower exactly in isolation."
        );
        Assert.That(
            RoslynProgramLowering
                .LowerCandidate(
                    rootGraph,
                    context,
                    static prepared =>
                    {
                        ArgumentNullException.ThrowIfNull(prepared);
                        return true;
                    },
                    TestContext.CurrentContext.CancellationToken
                )
                .IsExact,
            Is.True,
            "Inlining the prepared helper must preserve its exact array receiver model."
        );
    }

    [Test]
    public async Task LocalReceiverElementSpecializationRequiresTheSameDeclaredParameterAndAssembly()
    {
        const string source =
            "public static class Subject { public static void Target() { "
            + "static int Read<T, U>(System.Collections.Generic.IList<T> list) => list.Count; "
            + "static int Other<T>(System.Collections.Generic.IList<T> list) => list.Count; } }";
        var tree = CSharpSyntaxTree.ParseText(source);
        var compilation = CSharpCompilation.Create(
            "LocalElementOwner",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var locals = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<LocalFunctionStatementSyntax>()
            .ToImmutableArray();
        var read = (IMethodSymbol)model.GetDeclaredSymbol(locals[0])!;
        var other = (IMethodSymbol)model.GetDeclaredSymbol(locals[1])!;
        var factory = new IrFactory();
        var frame = new TotalLoweringContext(factory, read);
        frame.SpecializeArrayParameter(
            read.Parameters[0],
            compilation.CreateArrayTypeSymbol(compilation.GetSpecialType(SpecialType.System_Int32))
        );

        Assert.That(frame.Type(read.TypeParameters[0]), Is.EqualTo(factory.IntegerType));
        Assert.That(factory.GetTypeInfo(frame.Type(read.TypeParameters[1])).Kind, Is.EqualTo(IrTypeKind.Reference));
        Assert.That(factory.GetTypeInfo(frame.Type(other.TypeParameters[0])).Kind, Is.EqualTo(IrTypeKind.Reference));
        Assert.That(frame.Type(null), Is.EqualTo(factory.ObjectType));

        var foreign = compilation.WithAssemblyName("ForeignLocalElementOwner").GetSemanticModel(tree);
        var foreignRead = (IMethodSymbol)foreign.GetDeclaredSymbol(locals[0])!;

        Assert.That(factory.GetTypeInfo(frame.Type(foreignRead.TypeParameters[0])).Kind, Is.EqualTo(IrTypeKind.Reference));

        var sameNameForeign = CSharpCompilation
            .Create(
                compilation.AssemblyName,
                [tree],
                TestMetadataReferences.Platform,
                new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
            )
            .GetSemanticModel(tree);
        var sameNameForeignRead = (IMethodSymbol)sameNameForeign.GetDeclaredSymbol(locals[0])!;

        Assert.That(factory.GetTypeInfo(frame.Type(sameNameForeignRead.TypeParameters[0])).Kind, Is.EqualTo(IrTypeKind.Reference));
    }

    [TestCase(false, false)]
    [TestCase(true, false)]
    [TestCase(false, true)]
    [TestCase(true, true)]
    public async Task GenericArrayReturnStorageRequiresMatchingParameterRepresentation(bool local, bool directArray)
    {
        var helper = "static T Read<T>(" + (directArray ? "T[]" : "System.Collections.Generic.IList<T>") + " list) => list[0];";
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Subject { public static int Target(int[] values) { return Read<int>(values); "
                + (local ? helper + " }" : " } " + helper)
                + " }"
        );
        var compilation = CSharpCompilation.Create(
            "ArrayReturnOwner",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Target");
        var invocation = (IInvocationOperation)
            model.GetOperation(syntax.Body!.Statements.OfType<ReturnStatementSyntax>().Single().Expression!)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(syntax)!);
        var session = new TotalSourceCallSession(compilation, static _ => true, null, default);

        Assert.That(
            session.TryPrepare(context, invocation.TargetMethod, null, invocation.Arguments, out var frame, out var graph),
            Is.True
        );
        Assert.That(factory.GetVariableInfo(frame!.Result!.Value).Type, Is.EqualTo(factory.IntegerType));
        Assert.That(RoslynProgramLowering.LowerCandidate(graph!, frame).IsExact, Is.True);
    }

    [Test]
    public async Task UnboundGenericArrayParametersDoNotAcquireScalarEvidence()
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Subject { public static T Target<T>(T[] values) => Read<T>(values); "
                + "static T Read<T>(T[] list) => list[0]; }"
        );
        var compilation = CSharpCompilation.Create(
            "UnboundArrayOwner",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Target");
        var invocation = (IInvocationOperation)model.GetOperation(syntax.ExpressionBody!.Expression)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, model.GetDeclaredSymbol(syntax)!);
        var session = new TotalSourceCallSession(compilation, static _ => true, null, default);

        Assert.That(
            session.TryPrepare(context, invocation.TargetMethod, null, invocation.Arguments, out var frame, out var graph),
            Is.False
        );
        Assert.That(frame, Is.Null);
        Assert.That(graph, Is.Null);
    }

    [Test]
    public async Task ScalarParameterFactsDoNotMakeUnknownTypesPrimitive()
    {
        var tree = CSharpSyntaxTree.ParseText(
            "public static class Subject { public static T Target<T>(T value) => Read<T>(value); static U Read<U>(U input) => input; }"
        );
        var compilation = CSharpCompilation.Create(
            "ScalarParameterOwner",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var model = compilation.GetSemanticModel(tree);
        var syntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Target");
        var target = model.GetDeclaredSymbol(syntax)!;
        var factory = new IrFactory();
        var context = new TotalLoweringContext(factory, target);

        Assert.That(context.KnownScalarType(target.TypeParameters[0]), Is.Null);
        Assert.That(context.KnownScalarType(null), Is.Null);
        Assert.That(context.KnownScalarType(compilation.GetSpecialType(SpecialType.System_String)), Is.Null);
    }
}
