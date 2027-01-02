using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DynamicParamsAndUnsupportedTypesLoweringTests
{
    [TestCase("dynamic Target(dynamic value) => value;")]
    [TestCase("void Target(dynamic value, object other) { value = other; }")]
    [TestCase("void Target(dynamic value) { _ = value; }")]
    [TestCase("dynamic Target(bool flag, dynamic a, dynamic b) => flag ? a : b;")]
    [TestCase("dynamic Target(dynamic a, dynamic b) => a ?? b;")]
    [TestCase("dynamic Target() => default;")]
    [TestCase("bool Target(dynamic value) => value is null;")]
    [TestCase("bool Target(dynamic value) => value is not null;")]
    [TestCase("async System.Threading.Tasks.Task<dynamic> Target(dynamic value) { await System.Threading.Tasks.Task.Yield(); return value; }")]
    public void DynamicParametersReturnsAndStorageExpressionsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsAsync: true, admitsUnknownCalls: true);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("dynamic Target(double value) => value;")]
    [TestCase("dynamic Target(decimal value) => value;")]
    [TestCase("dynamic Target(System.DateTime value) => value;")]
    [TestCase("dynamic Target(int? value) => value;")]
    [TestCase("dynamic Target((int, int) value) => value;")]
    public void BoxingValueTypesToDynamicLowersWithAllocationEffect(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsUnknownCalls: true);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var hasAllocation = instructions.OfType<IrAllocationInstruction>().Any()
            || instructions.OfType<IrCallInstruction>().Any(call =>
                (IrOpaqueCallSite.Effects(subject.Factory, call.Operation) & IrOpaqueCallEffects.Allocates) != 0);
        Assert.That(hasAllocation, Is.True);
    }

    [TestCase("object Target() => Holder.Constant;")]
    [TestCase("dynamic Target() => Holder.Shared;")]
    [TestCase("void Target(object value) { Holder.Shared = value; }")]
    [TestCase("void Target(Holder h, bool flag, object a, object b) { h.Update(flag, a, b); }")]
    [TestCase("void Target(Holder h, dynamic value) { h.SetDynamic(value); }")]
    [TestCase("void Target(IDynamicSink sink, dynamic value) { sink.Item = value; }")]
    [TestCase("void Target(object value) { Holder.Accept(value); }")]
    [TestCase("void Target(string value) { Holder.Accept(value); }")]
    [TestCase("dynamic Target() => Holder.Produce();")]
    public void StaticDynamicFieldsSettersAndSourceCallsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        const string extra = """
            public interface IDynamicSink { dynamic Item { get; set; } }
            public sealed class Holder
            {
                public const dynamic Constant = null;
                public static dynamic Shared;
                private dynamic _field;
                public void Update(bool flag, object a, object b)
                {
                    _field = flag ? a : b;
                    _field ??= a;
                }
                public void SetDynamic(dynamic value) { _field = value; }
                public static void Accept(dynamic value) { }
                public static dynamic Produce() => Shared;
            }
            """;
        using var subject = TypedProgramSubject.Create(member, extra, admitsUnknownCalls: true);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("int[][] Target(JaggedBox b) => b.Rows;")]
    [TestCase("void Target(JaggedBox b, int[][] rows) { b.Rows = rows; }")]
    [TestCase("void Target(JaggedBox b, int n) { b.Rows = new int[n][]; }")]
    [TestCase("void Target(JaggedBox b) { b.Rows = null; }")]
    [TestCase("void Target(JaggedBox b, int[][] rows) { b.AutoRows = rows; }")]
    [TestCase("void Target(JaggedBox b, int n) { b.AutoRows = new int[n][]; }")]
    [TestCase("int[][] Target() => JaggedBox.StaticRows;")]
    [TestCase("int Target() => JaggedBox.StaticRows.Length;")]
    [TestCase("long Target() => JaggedBox.StaticRows.LongLength;")]
    [TestCase("long Target(JaggedBox b) => b.Rows.LongLength;")]
    [TestCase("void Target(int[][] rows) { JaggedBox.StaticRows = rows; }")]
    [TestCase("void Target(int[][] rows, int[][] other) { rows = other; }")]
    [TestCase("void Target(int[][][] cube, int[][] rows) { cube[0] = rows; }")]
    [TestCase("dynamic Target((int, dynamic) pair) => pair.Item2;")]
    [TestCase("int[][] Target((int, int[][]) pair) => pair.Item2;")]
    public void JaggedArrayFieldsAndTupleElementFieldsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        const string extra = """
            public sealed class JaggedBox
            {
                public static int[][] StaticRows;
                public int[][] Rows;
                public int[][] AutoRows { get; set; }
                public readonly int[][] FixedRows;
                public JaggedBox(int[][] rows) { FixedRows = rows; }
            }
            """;
        using var subject = TypedProgramSubject.Create(member, extra, admitsUnknownCalls: true);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void StaticJaggedTableLengthLowersAfterAnEarlierCall()
    {
        const string source = """
            int Target(System.Collections.Generic.ICollection<string> parts, bool negative)
            {
                if (negative) parts.Add("minus");
                int power = Powers.Length - 1;
                return power;
            }
            static readonly string[][] Powers = { new[] { "one" }, new[] { "two", "three" } };
            """;
        using var subject = TypedProgramSubject.Create(source, admitsUnknownCalls: true);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public async Task PrimaryConstructorCapturedJaggedAndDynamicParametersLowerExactly()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string source = """
            public sealed class PrimaryHolder(int[][] rows, dynamic tag)
            {
                public int Count() => rows.Length;
                public object Tag() => tag;
            }
            """;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "Primary.cs", cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "PrimaryHolderTest",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var methods = (await tree.GetRootAsync(token)).DescendantNodes().OfType<MethodDeclarationSyntax>().ToArray();

        foreach (var syntax in methods)
        {
            var symbol = model.GetDeclaredSymbol(syntax, token)!;
            var graph = SourceBodyGraphs.CreateGraph(syntax, symbol, model, token)!;
            var context = new TotalLoweringContext(new IrFactory(), symbol) { AdmitsUnknownInitializerCalls = true };
            context.ModelReceiver();
            var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);
            Assert.That(lowered.IsExact, Is.True, $"{symbol.Name}: {lowered.Classification.Abstention}");
        }
    }

    [TestCase("(long, object) Target(int a, string s) => (a, s);")]
    [TestCase("(double, int?) Target(int a, int b) => (a, b);")]
    [TestCase("(int, dynamic) Target(int a, string s) => (a, s);")]
    [TestCase("System.ValueTuple<long, object> Target(int a, string s) => (a, s);")]
    [TestCase("((long, object), double) Target(int a, string s, int b) => ((a, s), b);")]
    [TestCase("(long, object)? Target(int a, string s) => (a, s);")]
    [TestCase("(long, object) Target((int, string) pair) => pair;")]
    [TestCase("(long, object)? Target((int, string) pair) => pair;")]
    [TestCase("(long, object)? Target((int, string)? pair) => pair;")]
    [TestCase("(long, object) Target((int, string)? pair) => ((long, object))pair;")]
    [TestCase("(int, object) Target((int, dynamic) pair) => pair;")]
    [TestCase("(byte, int) Target((int, int) pair) => ((byte, int))pair;")]
    [TestCase("(int, string) Target((int, object) pair) => ((int, string))pair;")]
    [TestCase("(int, int) Target((int, object) pair) => ((int, int))pair;")]
    [TestCase("(int, int?) Target((int, object) pair) => ((int, int?))pair;")]
    public void TupleLiteralAndTupleConversionsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsUnknownCalls: true);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("(object, int) Target(int a, int b) => (a, b);")]
    [TestCase("(dynamic, int) Target(int a, int b) => (a, b);")]
    [TestCase("(object, int) Target((int, int) pair) => pair;")]
    [TestCase("(dynamic, int) Target((int, int) pair) => pair;")]
    public void TupleConversionsWithBoxingElementsEmitAllocationEffect(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        using var subject = TypedProgramSubject.Create(member, admitsUnknownCalls: true);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var hasAllocation = instructions.OfType<IrAllocationInstruction>().Any()
            || instructions.OfType<IrCallInstruction>().Any(call =>
                (IrOpaqueCallSite.Effects(subject.Factory, call.Operation) & IrOpaqueCallEffects.Allocates) != 0);
        Assert.That(hasAllocation, Is.True);
    }

    [Test]
    public void CheckedNarrowingTupleConversionEmitsOverflowThrow()
    {
        using var subject = TypedProgramSubject.Create("(byte, int) Target((int, int) pair) => checked(((byte, int))pair);", admitsUnknownCalls: true);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var throws = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrThrowInstruction>().ToArray();
        Assert.That(throws.Any(static t => t.ExceptionKind == IrExceptionKind.Overflow), Is.True);
    }

    private const string TupleOperators =
        "public readonly struct First { public static implicit operator First(int value) => default; " +
        "public static implicit operator string(First value) => \"first\"; } " +
        "public readonly struct Second { public static explicit operator Second(int value) => default; " +
        "public static explicit operator checked Second(int value) => default; }";

    [TestCase("(First, int) Target((int, int) pair) => pair;", "op_Implicit")]
    [TestCase("(int, Second) Target((int, int) pair) => ((int, Second))pair;", "op_Explicit")]
    [TestCase("(int, Second) Target((int, int) pair) => checked(((int, Second))pair);", "op_CheckedExplicit")]
    [TestCase("(First?, int) Target((int?, int) pair) => pair;", "op_Implicit")]
    [TestCase("(First, int)? Target((int, int)? pair) => pair;", "op_Implicit")]
    [TestCase("(System.Numerics.BigInteger, int) Target((int, int) pair) => pair;", "op_Implicit")]
    public void UserDefinedTupleElementConversionsPreserveCallEffects(string member, string operatorName)
    {
        using var subject = TypedProgramSubject.Create(member, TupleOperators, admitsUnknownCalls: true);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name), Does.Contain(operatorName));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrThrowInstruction>().Select(static item => item.ExceptionKind), Does.Contain(IrExceptionKind.Unknown));
    }

    [Test]
    public void UserDefinedTupleConversionsPreserveEvaluationAndFaultOrder()
    {
        using var subject = TypedProgramSubject.Create(
            "(First, (byte, Second)) Target((int, (int, int)) pair) => checked(((First, (byte, Second)))Source(pair)); " +
            "static (int, (int, int)) Source((int, (int, int)) pair) { System.Console.WriteLine(1); return pair; }",
            TupleOperators,
            admitsUnknownCalls: true
        );
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var order = IrBlockOrder.TryCreateAcyclicOrder(lowered.Program, static _ => true, out var failure);
        Assert.That(failure, Is.EqualTo(IrAcyclicOrderFailure.None));
        var instructions = order.SelectMany(id => lowered.Program.GetBlock(id).Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>().ToArray();
        var names = calls.Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)).ToArray();
        Assert.That(names, Has.Length.EqualTo(3));
        Assert.That(names[0], Does.Contain("WriteLine"));
        Assert.That(names[1], Does.Contain("op_Implicit"));
        Assert.That(names[2], Does.Contain("op_CheckedExplicit"));
        var overflow = instructions.OfType<IrBranchInstruction>().Single(branch =>
            lowered.Program.GetBlock(branch.WhenTrue).Terminator is IrThrowInstruction { ExceptionKind: IrExceptionKind.Overflow });
        Assert.That(Array.IndexOf(instructions, overflow), Is.GreaterThan(Array.IndexOf(instructions, calls[1])));
        Assert.That(Array.IndexOf(instructions, overflow), Is.LessThan(Array.IndexOf(instructions, calls[2])));
    }

    [TestCase("(First?, int) Target((int?, int) pair) => pair;")]
    [TestCase("(string?, int) Target((First?, int) pair) => pair;")]
    [TestCase("(First, int)? Target((int, int)? pair) => pair;")]
    public void LiftedTupleOperatorsHaveAPathThatSkipsTheCall(string member)
    {
        using var subject = TypedProgramSubject.Create(member, TupleOperators, admitsUnknownCalls: true);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        var branches = instructions.OfType<IrBranchInstruction>().ToArray();
        Assert.That(branches, Has.Length.EqualTo(2));
        var present = lowered.Program.GetBlock(branches[0].WhenTrue);
        Assert.That(present.Instructions, Does.Contain(call));
        Assert.That(lowered.Program.GetBlock(branches[0].WhenFalse).Instructions, Does.Not.Contain(call));
    }

    [Test]
    public void UserDefinedTupleElementConversionRequiresOpaqueCalls()
    {
        using var subject = TypedProgramSubject.Create("(First, int) Target((int, int) pair) => pair;", TupleOperators);
        Assert.That(subject.LowerSourceCalls().IsExact, Is.False);
    }

    [TestCase("(TargetNullable, int) Target((int?, int) pair) => pair;", "op_Implicit", false)]
    [TestCase("(SmallNullable, int) Target((int?, int) pair) => checked(((SmallNullable, int))pair);", "op_Explicit", true)]
    [TestCase("(byte?, int) Target((NullableOut, int) pair) => checked(((byte?, int))pair);", "op_Implicit", true)]
    public void TupleElementUserConversionsWithNullableToNullableStepsLower(string member, string operatorName, bool expectsOverflow)
    {
        const string declarations =
            "public readonly struct TargetNullable { public static implicit operator TargetNullable(long? value) => default; } " +
            "public readonly struct SmallNullable { public static explicit operator SmallNullable(byte? value) => default; } " +
            "public readonly struct NullableOut { public static implicit operator int?(NullableOut value) => default; }";
        using var subject = TypedProgramSubject.Create(member, declarations, admitsUnknownCalls: true);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var order = IrBlockOrder.TryCreateAcyclicOrder(lowered.Program, static _ => true, out var failure);
        Assert.That(failure, Is.EqualTo(IrAcyclicOrderFailure.None));
        var instructions = order.SelectMany(id => lowered.Program.GetBlock(id).Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name), Does.Contain(operatorName));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrThrowInstruction>().Select(static item => item.ExceptionKind), Does.Contain(IrExceptionKind.Unknown));
        var hasOverflow = instructions.OfType<IrBranchInstruction>().Any(branch =>
            lowered.Program.GetBlock(branch.WhenTrue).Terminator is IrThrowInstruction { ExceptionKind: IrExceptionKind.Overflow });
        Assert.That(hasOverflow, Is.EqualTo(expectsOverflow));
        if (expectsOverflow)
        {
            var overflowBranch = instructions.OfType<IrBranchInstruction>().Single(branch =>
                lowered.Program.GetBlock(branch.WhenTrue).Terminator is IrThrowInstruction { ExceptionKind: IrExceptionKind.Overflow });
            var callIndex = Array.IndexOf(instructions, call);
            var overflowIndex = Array.IndexOf(instructions, overflowBranch);
            var callBeforeOverflow = member.Contains("SmallNullable", StringComparison.Ordinal);
            Assert.That(overflowIndex, callBeforeOverflow ? Is.LessThan(callIndex) : Is.GreaterThan(callIndex));
        }
        using var noOpaque = TypedProgramSubject.Create(member, declarations);
        Assert.That(noOpaque.LowerSourceCalls().IsExact, Is.False);
    }

    [TestCase("object[] Target(string[] items) => items;")]
    [TestCase("BaseItem[] Target(DerivedItem[] items) => items;")]
    [TestCase("dynamic[] Target(string[] items) => items;")]
    [TestCase("object[] Target(dynamic[] items) => items;")]
    [TestCase("object[][] Target(string[][] items) => items;")]
    [TestCase("BaseItem[,] Target(DerivedItem[,] items) => items;")]
    [TestCase("System.Array Target(int[,] grid) => grid;")]
    [TestCase("System.Collections.IEnumerable Target(int[,] grid) => grid;")]
    [TestCase("int Target(int[,] grid) { int n = 0; foreach (var x in grid) n++; return n; }")]
    [TestCase("System.Array Target(int[][] rows) => rows;")]
    [TestCase("System.Collections.Generic.IEnumerable<int[]> Target(int[][] rows) => rows;")]
    [TestCase("System.Collections.Generic.IReadOnlyList<int[]> Target(int[][] rows) => rows;")]
    [TestCase("System.ReadOnlySpan<int[]> Target(int[][] rows) => rows;")]
    [TestCase("System.Span<int[]> Target(int[][] rows) => rows;")]
    [TestCase("System.ReadOnlyMemory<int[]> Target(int[][] rows) => rows;")]
    [TestCase("System.Memory<int[]> Target(int[][] rows) => rows;")]
    [TestCase("System.ArraySegment<int[]> Target(int[][] rows) => rows;")]
    public void ArrayParameterConversionsLowerExactly(string member)
    {
        ArgumentNullException.ThrowIfNull(member);

        const string extra = "public class BaseItem { } public sealed class DerivedItem : BaseItem { }";
        using var subject = TypedProgramSubject.Create(member, extra, admitsUnknownCalls: true);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void DynamicArrayToObjectArrayIsExactIdentityWithoutApproximation()
    {
        using var subject = TypedProgramSubject.Create("object[] Target(dynamic[] items) => items;", admitsUnknownCalls: true);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var param = subject.Context.Parameters.Single().Entry;
        var paramType = subject.Factory.GetVariableInfo(param).Type;
        var sequence = subject.Factory.CreateSequenceValue(
            paramType,
            [subject.Factory.CreateReferenceValue(subject.Factory.ObjectType, "a")]
        );
        var variables = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(param, sequence);
        var replay = new IrProgramInterpreter(subject.Factory).Execute(lowered.Program, variables);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.SequenceIdentity, Is.SameAs(sequence.SequenceIdentity));
    }

    [Test]
    public void CovariantArrayUpcastPreservesNullInput()
    {
        using var subject = TypedProgramSubject.Create("object[] Target(string[] items) => items;", admitsUnknownCalls: true);
        var lowered = Lower(subject);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var param = subject.Context.Parameters.Single().Entry;
        var paramType = subject.Factory.GetVariableInfo(param).Type;
        var variables = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(param, subject.Factory.CreateNullValue(paramType));
        var replay = new IrProgramInterpreter(subject.Factory).Execute(lowered.Program, variables);

        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ReturnValue!.Kind, Is.EqualTo(IrValueKind.Null));
    }

    [TestCase("public class C { public System.Func<int[], System.Collections.Generic.IEnumerable<int>> Target() => arr => arr; }")]
    [TestCase("public class C { public System.Func<string[], object[]> Target() => arr => arr; }")]
    [TestCase("public class C { public System.Action<int[]> Target() => arr => { foreach (var x in arr) System.Console.WriteLine(x); }; }")]
    public async Task LambdaArrayParameterWideningLowersExactly(string source)
    {
        ArgumentNullException.ThrowIfNull(source);

        var token = TestContext.CurrentContext.CancellationToken;
        var tree = CSharpSyntaxTree.ParseText(source, new CSharpParseOptions(LanguageVersion.CSharp13), "Lambda.cs", cancellationToken: token);
        var compilation = CSharpCompilation.Create(
            "LambdaArrayParam",
            [tree],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);
        var model = compilation.GetSemanticModel(tree);
        var lambda = (await tree.GetRootAsync(token)).DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var method = (IMethodSymbol)model.GetSymbolInfo(lambda, token).Symbol!;
        var context = new TotalLoweringContext(new IrFactory(), method) { Compilation = compilation, AdmitsAnonymousFunction = true };
        var graph = SourceBodyGraphs.CreateGraph(lambda, method, model, token, checkExpressionTree: false, standaloneContext: context)!;
        var lowered = RoslynProgramLowering.LowerCandidate(graph, context, static _ => true, null, token, opaqueCalls: true);

        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    private static FrontendProgramLoweringResult Lower(TypedProgramSubject subject)
    {
        return RoslynProgramLowering.LowerCandidate(
            subject.Graph,
            subject.Context,
            static frame => frame.HasScalarSignature,
            null,
            TestContext.CurrentContext.CancellationToken,
            opaqueCalls: true
        );
    }
}
