using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class NonValueDomainSourceCallTests
{
    [TestCase("int Target(object x) => Read(x); static int Read(dynamic value) => value is string s ? s.Length : -1;")]
    [TestCase("int Target(string x) => Read(x); static int Read(dynamic value) => value is string s ? s.Length : -1;")]
    [TestCase("int Target(int x) => Read(x); static int Read(dynamic value) => value is int n ? n + 1 : 0;")]
    [TestCase("int Target(System.Guid g) => Read(g); static int Read(dynamic value) => value is System.Guid ? 1 : 0;")]
    [TestCase("int Target() => Read(null); static int Read(dynamic value) => value is null ? 7 : 0;")]
    [TestCase("int Target() => Read(); static int Read(dynamic value = null) => value is null ? 7 : 0;")]
    [TestCase("object Target(object x) => Wrap(x); static dynamic Wrap(object x) => x;")]
    [TestCase("int Target(object x) { dynamic d = Wrap(x); return d is string s ? s.Length : 0; } static dynamic Wrap(object x) => x;")]
    public void StaticallyBoundDynamicSourceCallsLowerExactly(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        using var subject = TypedProgramSubject.Create(members, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [Test]
    public void InlinedDynamicSourceCallPreservesArgumentAndReturnValues()
    {
        using var subject = TypedProgramSubject.Create(
            "object Target(object input) => Forward(input); static dynamic Forward(dynamic value) => value;"
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);

        var marker = new object();
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty.Add(
            subject.Context.Parameters.Single().Entry,
            subject.Factory.CreateReferenceValue(subject.Factory.ObjectType, marker)
        );
        var replay = new IrProgramInterpreter(subject.Factory).Execute(lowered.Program, inputs);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.Payload, Is.SameAs(marker));
    }

    [Test]
    public void UnexpandedDynamicSourceCallEvaluatesExplicitArguments()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(object input) { int x = 0; Touch(Bump(ref x, input)); return x; } " +
            "static object Bump(ref int n, object v) { n = 5; return v; } " +
            "static void Touch(dynamic value) { value.Run(); }",
            admitsUnknownCalls: true
        );
        var lowered = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var instructions = lowered.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        Assert.That(instructions.OfType<IrAssignInstruction>().Any(static a => a.Value is IrIntegerTerm { Value: 5 }), Is.True);
        var calls = instructions.OfType<IrCallInstruction>().ToArray();
        Assert.That(calls, Is.Not.Empty);
    }

    [TestCase("int Target() => Count(null); static int Count(int[][] rows) => rows == null ? 0 : rows.Length;")]
    [TestCase("int Target() => Count(); static int Count(int[][] rows = null) => rows == null ? 0 : rows.Length;")]
    [TestCase("int Target() => Count(new int[3][]); static int Count(int[][] rows) => rows.Length;")]
    [TestCase("int Target(int[] a, int[] b) => Count(new int[][] { a, b }); static int Count(int[][] rows) => rows.Length;")]
    [TestCase("int Target() => Count(); static int Count(params int[][] rows) => rows.Length;")]
    [TestCase("int Target(int[] a, int[] b) => Count(a, b); static int Count(params int[][] rows) => rows.Length;")]
    [TestCase("int Target() => Rows.Length; static int[][] Rows => new int[2][];")]
    [TestCase("int Target(int n) => Build(n).Length; static int[][] Build(int n) => new int[n][];")]
    [TestCase("bool Target(int n) => Build(n) == null; static int[][] Build(int n) => new int[n][];")]
    [TestCase("void Target(int n) { Build(n); } static int[][] Build(int n) => new int[n][];")]
    [TestCase("void Target(Holder h) { h.Data = new int[2][]; } public sealed class Holder { public int[][] Data; }")]
    [TestCase("int Target(int[][] rows) => Count(in rows); static int Count(in int[][] x) => x.Length;")]
    [TestCase("int Target() => Count(new int[4][]); static int Count(in int[][] x) => x.Length;")]
    [TestCase("int Target(int[] row) => Count(new[] { row }); static int Count(in int[][] x) => x.Length;")]
    [TestCase("int Target(int[][] rows) { Reset(ref rows); return rows.Length; } static void Reset(ref int[][] x) => x = new int[5][];")]
    [TestCase("int Target() { Create(out var rows); return rows.Length; } static void Create(out int[][] x) => x = new int[5][];")]
    public void JaggedArraySourceCallsAndPropertyAccessesLowerExactly(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        using var subject = TypedProgramSubject.Create(members, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
    }

    [TestCase("void Target(int[][] rows) => Update(ref rows, ref rows); static void Update(ref int[][] first, ref int[][] second) => first = second;")]
    [TestCase("void Target(int[][] rows) => Update(ref rows, in rows); static void Update(ref int[][] first, in int[][] second) => first = second;")]
    public void JaggedArraySourceCallsWithOneRepeatedSlotStayUnexpanded(string members)
    {
        ArgumentNullException.ThrowIfNull(members);
        using var subject = TypedProgramSubject.Create(members, admitsUnknownCalls: true);
        var lowered = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        var call = lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    private const string BatchType = """
        public sealed class Batch
        {
            public int Count;
            public Batch(int[][] rows = null, int missing = 0)
            {
                Count = rows == null ? missing : rows.Length;
            }
            public static int Replace(ref int[][] rows)
            {
                rows = new int[1][];
                return rows.Length;
            }
        }
        """;

    [TestCase("return new Batch().Count;", 0)]
    [TestCase("return new Batch(missing: 7).Count;", 7)]
    [TestCase("return new Batch(missing: 7, rows: new int[2][]).Count;", 2)]
    [TestCase("var rows = new int[2][]; return new Batch(rows: rows, missing: Batch.Replace(ref rows)).Count;", 2)]
    public void ByValueConstructorArgumentsReplayInTheirDeclaredSlots(string body, int expected)
    {
        ArgumentNullException.ThrowIfNull(body);
        using var subject = TypedProgramSubject.Create("int Target() { " + body + " }", BatchType);
        Assert.That(subject.Invoke([]), Is.EqualTo(expected));
        var lowered = subject.LowerSourceCalls(arrayModels: true);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
        var replay = subject.Execute(lowered, []);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(replay.ConsumedApproximation, Is.False);
        Assert.That(replay.ReturnValue!.Integer, Is.EqualTo(expected));
    }

    [Test]
    public void ALengthReadOnAnAssignmentKeepsItsOwnAdmissionCheck()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() { var rows = new int[2][]; return new Batch(rows: rows, missing: (rows = new int[1][]).Length).Count; }",
            BatchType
        );
        Assert.That(subject.Invoke([]), Is.EqualTo(2));
        var lowered = subject.LowerSourceCalls(arrayModels: true);
        Assert.That(lowered.IsExact, Is.False);
        Assert.That(lowered.Classification.Abstention, Is.EqualTo(FrontendAbstention.UnsupportedOperationKind));
    }

    [TestCase(true)]
    [TestCase(false)]
    public void OmittedDefaultNullJaggedArrayArgumentReplaysNullDereference(bool opaqueCalls)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target() => Size(); static int Size(int[][] value = null) => value.Length;",
            admitsUnknownCalls: opaqueCalls
        );
        Assert.That(subject.Invoke([]), Is.TypeOf<NullReferenceException>());
        var lowered = subject.LowerSourceCalls(arrayModels: true, opaqueCalls: opaqueCalls);
        Assert.That(lowered.IsExact, Is.True, lowered.Classification.Abstention.ToString());
        Assert.That(lowered.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>(), Is.Empty);
        var replay = new IrProgramInterpreter(subject.Factory).Execute(lowered.Program, ImmutableDictionary<IrVarId, IrValue>.Empty);
        Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(replay.Exception!.Kind, Is.EqualTo(IrExceptionKind.NullReference));
        Assert.That(replay.ConsumedApproximation, Is.False);
    }

    [Test]
    public async Task NonCapturingAsyncLambdaAndLocalInsideStructHaveScalarSignature()
    {
        var token = TestContext.CurrentContext.CancellationToken;
        const string source = """
            using System;
            using System.Threading.Tasks;
            public struct Host
            {
                public int N;
                public void M()
                {
                    Func<Task<int>> f = async () => { await Task.Yield(); return 1; };
                    async Task<int> Local() { await Task.Yield(); return 2; }
                    _ = f;
                    _ = Local();
                }
            }
            """;
        var compilation = CSharpCompilation.Create(
            "struct-async",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: token)],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var root = await tree.GetRootAsync(token);

        var lambda = root.DescendantNodes().OfType<LambdaExpressionSyntax>().Single();
        var lambdaMethod = SourceBodyGraphs.BodySymbol(lambda, model, token)!;
        var lambdaContext = new TotalLoweringContext(new IrFactory(singleThreaded: true), lambdaMethod)
        {
            Compilation = compilation,
            AdmitsAsync = true,
            AdmitsAnonymousFunction = true
        };
        Assert.That(lambdaContext.HasScalarSignature, Is.True);
        var lambdaGraph = SourceBodyGraphs.CreateGraph(lambda, lambdaMethod, model, token, standaloneContext: lambdaContext);
        Assert.That(lambdaGraph, Is.Not.Null);
        Assert.That(RoslynProgramLowering.LowerCandidate(lambdaGraph!, lambdaContext, static _ => true, null, token, opaqueCalls: true).IsExact, Is.True);

        var local = root.DescendantNodes().OfType<LocalFunctionStatementSyntax>().Single();
        var localMethod = SourceBodyGraphs.BodySymbol(local, model, token)!;
        var localContext = new TotalLoweringContext(new IrFactory(singleThreaded: true), localMethod)
        {
            Compilation = compilation,
            AdmitsAsync = true
        };
        Assert.That(localContext.HasScalarSignature, Is.True);
        var localGraph = SourceBodyGraphs.CreateGraph(local, localMethod, model, token, standaloneContext: localContext);
        Assert.That(localGraph, Is.Not.Null);
        Assert.That(RoslynProgramLowering.LowerCandidate(localGraph!, localContext, static _ => true, null, token, opaqueCalls: true).IsExact, Is.True);
    }
}
