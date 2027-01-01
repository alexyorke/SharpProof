using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DynamicConstructionLoweringTests
{
    private const string Template = " public sealed class Template { public Template(string sql, object parameters) { } }";

    [TestCase("Template Target(string sql, dynamic data) => new Template(sql, data);", 2)]
    [TestCase("Template Target(string sql, dynamic data) => new Template(parameters: data, sql: sql);", 2)]
    [TestCase("System.Version Target(int major, dynamic minor) => new System.Version(major, minor);", 2)]
    [TestCase("System.DateTime Target(dynamic ticks) => new System.DateTime(ticks);", 1)]
    [TestCase("System.Guid Target(dynamic key) => new System.Guid(key);", 1)]
    [TestCase(
        "Token Target(dynamic data, int version) => new Token(data, version); " +
        "public readonly struct Token { public Token(object data, int version) { } }",
        2
    )]
    [TestCase(
        "Query Target(object owner, string sql, dynamic args = null) => new Query(owner, sql, args); " +
        "public class Query { public Query(object owner, string sql, dynamic args) { } }",
        3
    )]
    public void ByValueConstructionPreservesTheDeclaredTypeAndTheUnknownBinderEffects(string member, int argumentCount)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member + Template);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name), Is.EqualTo("opaque-call:dynamic-construction"));
        Assert.That(call.Arguments, Has.Length.EqualTo(argumentCount));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrThrowInstruction>().Select(static t => t.ExceptionKind), Does.Contain(IrExceptionKind.Unknown));
        var values = instructions.OfType<IrReturnInstruction>().Select(static ret => ret.Value).OfType<IrTerm>().ToArray();
        Assert.That(values, Is.Not.Empty);
        Assert.That(values.Select(static value => value.Type), Is.All.EqualTo(subject.Context.Type(subject.Context.Target.ReturnType)));
    }

    [TestCase("C Target(dynamic d) => new C(d) { X = 1 };", 1)]
    [TestCase("C Target(dynamic d) => new C(d) { Value = 2 };", 1)]
    [TestCase("C Target(dynamic d) => new C(d) { X = d.Count };", 1)]
    [TestCase("C Target(dynamic d) => new C(d) { };", 0)]
    [TestCase("C Target(dynamic d) => new(d) { X = 1 };", 1)]
    [TestCase("C Target(dynamic d, bool test) => new C(d) { X = test ? 1 : 2 };", 1)]
    [TestCase("C Target(dynamic d, int i) { try { return new C(d) { X = 10 / i }; } catch (System.Exception) { return null; } }", 1)]
    [TestCase("C Target(dynamic d, int i) => new C(d) { X = d.Read(ref i) };", 1)]
    public void ConstructionWithAnInitializerLowersBothStages(string member, int expectedStores)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, "public class C { public C(object d) { } public int X; public int Value { get; set; } }");
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:dynamic-construction");
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        var writes = instructions.OfType<IrWriteInstruction>().Where(static write => write.IsFieldStore).ToArray();
        Assert.That(writes, Has.Length.EqualTo(expectedStores));
        Assert.That(writes.Select(static write => write.Id.Value), Is.All.GreaterThan(call.Id.Value));
    }

    [TestCase(true, 0, 0)]
    [TestCase(false, 0, 1)]
    [TestCase(false, 2, 3)]
    public void InitializerStoresFollowSuccessfulConstructionAndStopAtTheFirstFault(
        bool constructorThrows, int divisor, int expectedStores)
    {
        using var subject = TypedProgramSubject.Create(
            "C Target(dynamic d, int n) => new C(d) { X = 1, Y = 10 / n, Z = 3 };",
            "public class C { public C(object data) { } public int X, Y, Z; }");
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());

        var factory = subject.Factory;
        var receiver = new object();
        var inputs = ImmutableDictionary<IrVarId, IrValue>.Empty
            .Add(subject.Context.Parameters[0].Entry, factory.CreateReferenceValue(factory.ObjectType, new object()))
            .Add(subject.Context.Parameters[1].Entry, factory.CreateIntegerValue(subject.Context.Type(subject.Context.Target.Parameters[1].Type), divisor));
        var writes = new List<IrWriteInstruction>();
        var replay = new IrProgramInterpreter(factory).Execute(
            result.Program, inputs, 1000,
            new IrProgramReplayOptions(request =>
            {
                var type = factory.GetVariableInfo(request.Variable).Type;
                return type == factory.BooleanType
                    ? factory.CreateBooleanValue(constructorThrows)
                    : factory.CreateReferenceValue(type, receiver);
            }) { WriteObserver = writes.Add },
            TestContext.CurrentContext.CancellationToken);

        Assert.That(writes, Has.Count.EqualTo(expectedStores));
        if (!constructorThrows && divisor != 0)
        {
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
            Assert.That(replay.ReturnValue!.Payload, Is.SameAs(receiver));
        }
        else
        {
            Assert.That(replay.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
            Assert.That(replay.Exception!.Kind, Is.EqualTo(constructorThrows ? IrExceptionKind.Unknown : IrExceptionKind.DivideByZero));
        }
    }

    [Test]
    public void DynamicConstructionEvaluatesArgumentsBeforeInitializerExpressions()
    {
        using var subject = TypedProgramSubject.Create(
            "C Target(dynamic d) => new C(d.Get()) { X = d.First, Y = d.Next() };",
            "public class C { public C(object data) { } public object X, Y; }");
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var calls = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>();
        Assert.That(calls.Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)),
            Is.EqualTo(new[] { "opaque-call:dynamic-dispatch", "opaque-call:dynamic-construction", "opaque-call:dynamic-get", "opaque-call:dynamic-dispatch" }));
    }

    [Test]
    public void CollectionElementsRunAfterTheDynamicConstructor()
    {
        using var subject = TypedProgramSubject.Create(
            "System.Collections.Generic.List<int> Target(dynamic d) => new System.Collections.Generic.List<int>(d) { 1, 2 };");
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var construction = instructions.OfType<IrCallInstruction>().Single(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:dynamic-construction");
        var additions = instructions.OfType<IrCallInstruction>().Where(call => call.Id.Value > construction.Id.Value);
        Assert.That(additions, Has.Exactly(2).Items);
    }

    [TestCase("C Target(dynamic d, int n) => new C(d, ref n);", "public C(object x, ref int n) { n++; }", 2)]
    [TestCase("C Target(dynamic d, int n) => new C(d, ref n) { X = n };", "public C(object x, ref int n) { n++; }", 2)]
    [TestCase("C Target(dynamic d) => new C(d, out int n) { X = n };", "public C(object x, out int n) { n = 3; }", 2)]
    [TestCase("C Target(dynamic d) => new C(d, out int _);", "public C(object x, out int n) { n = 3; }", 2)]
    [TestCase("C Target(dynamic d, int n) => new C(n: ref n, x: d);", "public C(object x, ref int n) { n++; }", 2)]
    [TestCase("C Target(dynamic d, int n, bool f) => new C(d, ref n, f ? 1 : 2);", "public C(object x, ref int n, int y) { n = y; }", 3)]
    [TestCase("C Target(dynamic d, int[] a, int i) => new C(d, out a[i++]);", "public C(object x, out int n) { n = 3; }", 2)]
    [TestCase("C Target(dynamic d, int[] a, bool f) => new C(d, ref a[0], f ? 1 : 2);", "public C(object x, ref int n, int y) { n = y; }", 3)]
    [TestCase("C Target(dynamic d, int n) => new C(d, ref n, ref n);", "public C(object x, ref int n, ref int y) { n++; y++; }", 3)]
    public void ConstructionPreservesReferenceArgumentsAndTheDeclaredResultType(string member, string constructor, int argumentCount)
    {
        using var subject = TypedProgramSubject.Create(member, "public class C { public int X; " + constructor + " }");
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        Assert.That(subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name), Is.EqualTo("opaque-call:dynamic-construction"));
        Assert.That(subject.Factory.GetMemberInfo(call.Member).ReturnType, Is.EqualTo(subject.Context.Type(subject.Context.Target.ReturnType)));
        Assert.That(call.Arguments, Has.Length.EqualTo(argumentCount));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrThrowInstruction>().Select(static t => t.ExceptionKind), Does.Contain(IrExceptionKind.Unknown));
    }

    [TestCase("ref", "n++;", 4)]
    [TestCase("ref", "n++; throw new System.InvalidOperationException();", 4)]
    [TestCase("out", "n = 7;", 7)]
    [TestCase("out", "n = 7; throw new System.InvalidOperationException();", 7)]
    public void ConstructorWritesAreVisibleBeforeTheInitializerOrTheCatch(string kind, string body, int expected)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(dynamic d, int n) { try { return new C(d, " + kind + " n) { X = n }.X; } catch (System.InvalidOperationException) { return n; } }",
            "public class C { public int X; public C(object value, " + kind + " int n) { " + body + " } }");
        Assert.That(subject.Invoke([new object(), 3]), Is.EqualTo(expected));
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        var storage = subject.Context.Parameters[1].Current;
        var write = instructions.OfType<IrAssignInstruction>().Single(item => item.Target == storage && item.Id.Value > call.Id.Value);
        var field = instructions.OfType<IrWriteInstruction>().Single(item => item.IsFieldStore);
        Assert.That(write.Id.Value, Is.LessThan(field.Id.Value));
        var branch = instructions.OfType<IrBranchInstruction>().First(item => item.Id.Value > call.Id.Value);
        Assert.That(write.Id.Value, Is.LessThan(branch.Id.Value));
    }

    [TestCase("new C(value)")]
    [TestCase("new C(value) { X = 1 }")]
    [TestCase("new C(value, ref n)")]
    [TestCase("new C(value, ref n) { X = 1 }")]
    [TestCase("new C(value, ref n)", "struct")]
    public void AllConstructorCandidatesMustBeFreeOfUncheckedPreconditions(string expression, string declaration = "class")
    {
        ArgumentNullException.ThrowIfNull(expression);
        using var subject = TypedProgramSubject.Create(
            "C Target(dynamic value, int n) => " + expression + "; public " + declaration + " C { public C(object value) { } " +
            "public C(int value) { } public C(object value, ref int n) { } public int X; }");
        var result = RoslynProgramLowering.LowerCandidate(
            subject.Graph, subject.Context, static _ => false, null, TestContext.CurrentContext.CancellationToken, null, opaqueCalls: true);
        Assert.That(result.IsExact, Is.False);
    }

    [Test]
    public void ReferenceWritesInAnArgumentPrecedeDynamicConstruction()
    {
        using var subject = TypedProgramSubject.Create("Template Target(dynamic d, int i) => new Template(null, d.Get(ref i));" + Template);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var calls = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>();
        Assert.That(calls.Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)),
            Is.EqualTo(new[] { "opaque-call:dynamic-dispatch", "opaque-call:dynamic-construction" }));
    }

    [TestCase("Template Target(dynamic data) => new Template(null, data);", false)]
    [TestCase("C Target(dynamic d) => new C(d) { X = 1 }; public class C { public C(object d) { } public int X; }", false)]
    [TestCase("C Target(dynamic d, int i) => new C(d, ref i); public class C { public C(object d, ref int i) { } }", false)]
    [TestCase("C Target(dynamic d, int[] a) { ref int x = ref a[0]; return new C(d, ref x); } public class C { public C(object d, ref int x) { } }", true)]
    [TestCase("C Target(dynamic d, int i) { System.Action f = () => i++; return new C(d, out i); } public class C { public C(object d, out int x) { x = 1; } }", true)]
    public void RejectedConstructionDoesNotSkipOutputWritesOrUnsupportedArguments(string member, bool opaque)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member + Template);
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: opaque).IsExact, Is.False);
    }
}
