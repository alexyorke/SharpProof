using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DynamicInvocationLoweringTests
{
    [TestCase("dynamic Target(object value) => ((dynamic)value).Read();", 1)]
    [TestCase("bool Target(dynamic d) => object.ReferenceEquals(d, null);", 2)]
    [TestCase("int Target(dynamic d) { if (object.ReferenceEquals(d, null)) return 0; return 1; }", 2)]
    [TestCase("object Target(dynamic d) => string.Concat(d, 2, 3);", 3)]
    [TestCase("int Target(dynamic d) => (int)d.Get();", 1)]
    [TestCase("object Target(dynamic d) => d.Run(3, 4);", 3)]
    [TestCase("object Target(dynamic d) => d(4);", 2)]
    [TestCase("object Target(System.Func<dynamic, object> func, dynamic value) => func(value);", 2)]
    [TestCase("void Target(dynamic d) { d.Write(1, 2); }", 3)]
    [TestCase("void Target(dynamic d) { d.Write(d.Value); }", 2)]
    [TestCase("void Target(Holder h) { h.Service.Write(1); } public class Holder { public readonly dynamic Service; }", 2)]
    [TestCase("object Target(Host host, dynamic d) => host.Ok(d); public class Host { public object Ok(object x) => x; }", 2)]
    [TestCase("object Target(dynamic value) => System.Guid.Parse(value);", 1)]
    [TestCase("object Target(dynamic value) => System.TimeSpan.FromSeconds(value);", 1)]
    [TestCase("object Target(dynamic value) => Token.Parse(value); public struct Token { public static Token Parse(string s) => default; }", 1)]
    [TestCase(
        "object Target(ISerializer serializer, dynamic data, object writer) => serializer.Dictify(data, writer); " +
        "public interface ISerializer { System.Collections.Generic.Dictionary<string, dynamic> Dictify(dynamic value, object writer); }",
        3
    )]
    [TestCase(
        "object Target(IDerived host, dynamic data) => host.Read(data); " +
        "public interface IBase { object Read(object value); } public interface IDerived : IBase { }",
        2
    )]
    public void AByValueInvocationKeepsItsInputsAndRuntimeEffects(string member, int inputCount)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:dynamic-dispatch");
        Assert.That(call.Arguments, Has.Length.EqualTo(inputCount));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrThrowInstruction>().Select(static t => t.ExceptionKind), Does.Contain(IrExceptionKind.Unknown));
    }

    [TestCase("void Target(Box b, System.Action h) { b.Other += (System.Action)((dynamic)h).GetHandler(); }")]
    [TestCase("void Target(object x, bool h) { ((byte[])((dynamic)x).Read())[0] |= h ? (byte)4 : (byte)8; }")]
    [TestCase("void Target(byte[] a, bool h) { a[(int)((dynamic)a).Read()] |= h ? (byte)4 : (byte)8; }")]
    [TestCase("string Target(string[] a, int i, string x) => ((string[])((dynamic)a).GetArray())[i] ??= x;")]
    [TestCase("string Target(string[] a, int i, string x) => a[(int)((dynamic)a).GetIndex()] ??= x;")]
    [TestCase("int Target(System.Collections.Generic.List<int> data) => ((System.Collections.Generic.List<int>)((dynamic)data).GetList())[^1]++;")]
    [TestCase("void Target(System.Collections.Generic.List<string> d, string s) { ((System.Collections.Generic.List<string>)((dynamic)d).GetList())[^1] += s; }")]
    [TestCase("void Target(System.Text.StringBuilder s, char c) { ((System.Text.StringBuilder)((dynamic)s).GetBuilder())[^1] = c; }")]
    [TestCase("void Target(Box b, System.Action h) { b.Other += (System.Action)((dynamic)h).GetHandler(ref h); }")]
    [TestCase("void Target(object x, bool h) { ((byte[])((dynamic)x).Read(ref x))[0] |= h ? (byte)4 : (byte)8; }")]
    [TestCase("void Target(byte[] a, bool h) { a[(int)((dynamic)a).Read(ref a)] |= h ? (byte)4 : (byte)8; }")]
    [TestCase("string Target(string[] a, int i, string x) => ((string[])((dynamic)a).GetArray(ref a))[i] ??= x;")]
    [TestCase("string Target(string[] a, int i, string x) => a[(int)((dynamic)a).GetIndex(ref a)] ??= x;")]
    public void AnExplicitDynamicCastKeepsTheCallWhenComputingAStore(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, "public sealed class Box { public System.Action Other; }", admitsUnknownCalls: true);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var calls = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>();
        var dispatch = calls.Single(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:dynamic-dispatch");
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, dispatch.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("Host.Run(d)")]
    [TestCase("Host.Run(d, ref i)")]
    [TestCase("Host.Run(d)", "struct")]
    public void RuntimeOverloadSelectionCannotSkipAnUncheckedSourceContract(string expression, string declaration = "class")
    {
        using var subject = TypedProgramSubject.Create(
            "object Target(dynamic d, int i) => " + expression + "; " +
            "public " + declaration + " Host { public static object Run(object x) => x; public static object Run(string x) => x; " +
            "public static object Run(object x, ref int i) => x; }");
        var result = RoslynProgramLowering.LowerCandidate(
            subject.Graph, subject.Context, static _ => false, null, TestContext.CurrentContext.CancellationToken, null, opaqueCalls: true);
        Assert.That(result.IsExact, Is.False);
    }

    [Test]
    public void AConditionRunsBothTheDynamicCallAndItsTruthTest()
    {
        using var subject = TypedProgramSubject.Create("int Target(dynamic d) { if (d.Read()) return 1; return 0; }");
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var calls = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>();
        Assert.That(calls.Select(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)),
            Is.EquivalentTo(new[] { "opaque-call:dynamic-dispatch", "opaque-call:dynamic-truth" }));
    }

    [Test]
    public void EarlierArgumentsAreCapturedBeforeLaterArgumentsOverwriteTheirStorage()
    {
        using var subject = TypedProgramSubject.Create("void Target(dynamic d, int x) { d.Update(x, x = 2); }");
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var args = instructions.OfType<IrCallInstruction>().Single().Arguments;
        var first = ((IrVariableTerm)args[1]).Variable;
        var last = ((IrVariableTerm)args[2]).Variable;
        var assignments = instructions.OfType<IrAssignInstruction>().ToArray();
        var capture = Array.FindIndex(assignments, assignment => assignment.Target == first);
        var overwrite = Array.FindIndex(assignments, static assignment => assignment.Value is IrIntegerTerm);
        var second = Array.FindIndex(assignments, assignment => assignment.Target == last);
        Assert.That(capture, Is.GreaterThanOrEqualTo(0).And.LessThan(overwrite));
        Assert.That(second, Is.GreaterThan(overwrite));
    }

    [TestCase("void Target(dynamic d, int x) { d.Write(ref x); }")]
    [TestCase("void Target(dynamic d) { int x; d.Write(out x); }")]
    [TestCase("int Target(dynamic d) { d.Read(out int x); return x; }")]
    [TestCase("void Target(dynamic d) { d.Read(out int _); }")]
    [TestCase("void Target(dynamic d, int i) { d.Write(d.Read(ref i)); }")]
    [TestCase("int Target(dynamic d, int x, bool flag) { d.Write(ref x, flag ? 1 : 2); return x; }")]
    [TestCase("int Target(dynamic d, int x) { d(ref x); return x; }")]
    [TestCase("object Target(dynamic d) { d.Write(ref d); return d; }")]
    [TestCase("object Target(dynamic d, object x) { d.Write(out x); return x; }")]
    [TestCase("int Target(dynamic d, int[] a, int i) { d.Write(ref a[i++]); return i; }")]
    [TestCase("int Target(dynamic d, Box b) { d.Write(out b.Value); return 1; } public sealed class Box { public int Value; }")]
    [TestCase("dynamic Target(dynamic row, int i) => row.a ?? row.Get(ref i);")]
    [TestCase("int Target(dynamic value, int i) => (int)value.Read(ref i);")]
    [TestCase("object Target(dynamic x, int i) => x.Read(ref i);")]
    [TestCase("int Target(dynamic d, bool flag) { int x; d.Write(out x, flag ? 1 : 2); return x; }")]
    [TestCase("int Target(dynamic d, bool flag) { d.Write(out int x, flag ? 1 : 2); return x; }")]
    [TestCase("int Target(dynamic d, int[] a, int i, bool flag) { d.Write(ref a[i++], flag ? 1 : 2); return i; }")]
    [TestCase("int Target(dynamic d, Box b, bool flag) { d.Write(out b.Value, flag ? 1 : 2); return 1; } public sealed class Box { public int Value; }")]
    [TestCase("void Target(dynamic d, int i) { Host.Run(d, ref i); } public class Host { public static void Run(object d, ref int i) { } }")]
    [TestCase("int Target(dynamic text) { int.TryParse(text, out int value); return value; }")]
    [TestCase("object Target(Callback func, dynamic value, int n) => func(value, ref n); public delegate object Callback(dynamic value, ref int n);")]
    [TestCase("void Target(Callback func, dynamic value, int n) { func(value, ref n, ref n); } public delegate void Callback(object data, ref int a, ref int b);")]
    [TestCase("int Target(Callback func, dynamic value, int[] items, int i) { func(value, ref items[i++]); return i; } public delegate void Callback(object data, ref int n);")]
    public void ReferenceArgumentsKeepOpaqueDispatchAndTheExceptionalPath(string member)
    {
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>().Where(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:dynamic-dispatch").ToArray();
        Assert.That(calls, Is.Not.Empty);
        Assert.That(calls.Select(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation)), Is.All.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrThrowInstruction>().Select(item => item.ExceptionKind), Does.Contain(IrExceptionKind.Unknown));
    }

    [Test]
    public void ByValueArgumentsArePinnedWhileReferenceArgumentsReadTheFinalStorage()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(dynamic d, int x) { d.Update(x, ref x, x = 2); return x; }"
        );
        Assert.That(subject.Invoke([new RuntimeReceiver(), 3]), Is.EqualTo(32));
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        var storage = subject.Context.Parameters[1].Current;
        Assert.That(((IrVariableTerm)call.Arguments[1]).Variable, Is.Not.EqualTo(storage));
        Assert.That(((IrVariableTerm)call.Arguments[2]).Variable, Is.EqualTo(storage));
        var writes = instructions.OfType<IrAssignInstruction>().Where(item => item.Target == storage).ToArray();
        Assert.That(writes.Last().Value, Is.TypeOf<IrVariableTerm>());
        Assert.That(Array.IndexOf(instructions, writes.Last()), Is.GreaterThan(Array.IndexOf(instructions, call)));
    }

    [TestCase("d.Update(ref x, ref x);", 12)]
    [TestCase("try { d.Write(out x); } catch (System.InvalidOperationException) { }", 11)]
    [TestCase("try { d.Throw(ref x); } catch (System.InvalidOperationException) { }", 7)]
    public void RepeatedAndExceptionalReferencesInvalidateTheSameStorageOnce(string body, int expected)
    {
        using var subject = TypedProgramSubject.Create("int Target(dynamic d, int x) { " + body + " return x; }");
        Assert.That(subject.Invoke([new RuntimeReceiver(), 3]), Is.EqualTo(expected));
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        var storage = subject.Context.Parameters[1].Current;
        var writes = instructions.Skip(Array.IndexOf(instructions, call) + 1).TakeWhile(item => item is not IrBranchInstruction)
            .OfType<IrAssignInstruction>().Where(item => item.Target == storage).ToArray();
        Assert.That(writes, Has.Length.EqualTo(1));
    }

    [TestCase("int Target(dynamic d, bool flag) { int x; d.Write(out x); return x; }")]
    [TestCase("int Target(dynamic d, bool flag) { int x; d.Write(out x, flag ? 1 : 2); return x; }")]
    [TestCase("int Target(Reader read, dynamic value) { int x; read(position: out x, data: value); return x; } public delegate void Reader(object data, out int position);")]
    public void AnOutLocationDoesNotReadUnassignedStorage(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        var storage = subject.Context.Variables.Single(binding => binding.Symbol.Name == "x").Variable;
        Assert.That(call.Arguments[1], Is.Not.TypeOf<IrVariableTerm>());
        Assert.That(instructions.OfType<IrAssignInstruction>().Where(item => item.Id.Value < call.Id.Value)
            .Select(item => item.Value).OfType<IrVariableTerm>().Select(item => item.Variable), Does.Not.Contain(storage));
        var writes = instructions.Skip(Array.IndexOf(instructions, call) + 1).TakeWhile(item => item is not IrBranchInstruction)
            .OfType<IrAssignInstruction>().Where(item => item.Target == storage);
        Assert.That(writes, Has.Exactly(1).Items);
    }

    [TestCase("d.Write(ref a[i++]);")]
    [TestCase("d.Write(out a[i++], flag ? 1 : 2);")]
    public void ReferenceAddressesCheckBoundsBeforeDispatchAndEvaluateTheIndexOnce(string statement)
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(dynamic d, int[] a, int i, bool flag) { " + statement + " return i; }");
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        var index = subject.Context.Parameters[2];
        var writes = instructions.OfType<IrAssignInstruction>()
            .Where(item => item.Target == index.Current && (item.Value is not IrVariableTerm source || source.Variable != index.Entry)).ToArray();
        Assert.That(writes, Has.Length.EqualTo(1));
        Assert.That(writes[0].Id.Value, Is.LessThan(call.Id.Value));
        Assert.That(instructions.OfType<IrThrowInstruction>().Where(item => item.Id.Value < call.Id.Value)
            .Select(item => item.ExceptionKind), Does.Contain(IrExceptionKind.IndexOutOfRange));
    }

    [TestCase("ref int x, ref int y", "d.Write(ref x);")]
    [TestCase("out int x, ref int y", "d.Write(out x);")]
    public void CallerOwnedReferenceSlotsInvalidatePossibleAliases(string parameters, string statement)
    {
        using var subject = TypedProgramSubject.Create("int Target(dynamic d, " + parameters + ") { " + statement + " return y; }");
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.AdmitsOutParameters = true;
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        var writes = instructions.Skip(Array.IndexOf(instructions, call) + 1).OfType<IrAssignInstruction>().Select(item => item.Target);
        Assert.That(writes, Does.Contain(subject.Context.Parameters[1].Current));
        Assert.That(writes, Does.Contain(subject.Context.Parameters[2].Current));
    }

    public sealed class RuntimeReceiver
    {
        public void Update(int original, ref int current, int replacement) => current = original * 10 + current;
        public void Update(ref int first, ref int second)
        {
            first = 6;
            second += first;
        }
        public void Write(out int output)
        {
            output = 11;
            throw new InvalidOperationException();
        }

        public void Throw(ref int output)
        {
            output = 7;
            throw new InvalidOperationException();
        }
    }

    [Test]
    public void ADelegateCallCanConsumeANestedDynamicResult()
    {
        using var subject = TypedProgramSubject.Create(
            "object Target(System.Func<dynamic, object> func, dynamic value, object[] objects) => func(value.AddRange(objects));"
        );
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var calls = result.Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrCallInstruction>()
            .Where(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:dynamic-dispatch")
            .ToArray();
        Assert.That(calls, Has.Length.EqualTo(2));
        Assert.That(calls[0].Arguments[0].Type, Is.EqualTo(subject.Factory.ObjectType));
        Assert.That(calls[1].Arguments[0].Type, Is.EqualTo(subject.Context.Type(subject.Context.Target.Parameters[0].Type)));
        Assert.That(calls[1].Arguments[1].Type, Is.EqualTo(subject.Factory.ObjectType));
        Assert.That(calls.All(call => IrOpaqueCallSite.Effects(subject.Factory, call.Operation) == IrOpaqueCallEffects.All), Is.True);
    }

    [TestCase("object Target(System.Func<dynamic, object> func, dynamic value) => func(value);", false)]
    [TestCase("void Target(Callback func, dynamic value, int[] a) { ref int n = ref a[0]; func(value, ref n); } public delegate void Callback(object data, ref int n);", true)]
    [TestCase("void Target(Callback func, dynamic value, int n) { System.Action f = () => n++; func(value, ref n); f(); } public delegate void Callback(object data, ref int n);", true)]
    [TestCase("object Target(System.Func<dynamic, string[][]> func, dynamic value) => func(value);", true)]
    [TestCase(
        "object Target(IHost host, dynamic data) => host.Read(data); public interface IHost { object Read(object value); }",
        false
    )]
    [TestCase(
        "object Target(IDerived host, dynamic data) => host.Read(data); public interface IBase { ref object Read(string value); } " +
        "public interface IDerived : IBase { object Read(object value); }",
        true
    )]
    [TestCase("int Target(dynamic d) => (int)d.Get();", false)]
    [TestCase("void Target(dynamic d, int x) { d.Write(ref x); }", false)]
    [TestCase("void Target(dynamic d, int[] a) { ref int x = ref a[0]; d.Write(ref x); }", true)]
    [TestCase("void Target(dynamic d, int n) { System.Action f = () => n++; d.Write(ref n); f(); }", true)]
    [TestCase("int Target(Counter c, dynamic n) { c.Add(n); return c.Value; } public struct Counter { public int Value; public void Add(int n) { Value += n; } }", true)]
    public void DynamicCallsRequireOpaqueCallsAndSupportedArguments(string member, bool opaque)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: opaque).IsExact, Is.False);
    }

    [TestCase("void Target(dynamic d, Box b) { d.Write(ref b.Nested.Value); }")]
    [TestCase("void Target(dynamic d, Box b, bool flag) { d.Write(out b.Nested.Value, flag ? 1 : 2); }")]
    [TestCase("void Target(dynamic d, Counter[] a, int i) { d.Write(ref a[i++].Value); }")]
    [TestCase("void Target(dynamic d, Counter[] a, int i, bool flag) { d.Write(out a[i++].Value, flag ? 1 : 2); }")]
    [TestCase("void Target(dynamic d) { d.Write(ref StaticStruct.Count); }")]
    [TestCase("void Target(dynamic d) { d.Write(ref StaticStruct.Nested.Value); }")]
    [TestCase("void Target(dynamic d, Outer o) { d.Write(ref o.Box.Nested.Value); }")]
    public void DynamicHeapFieldChainsAndStaticStructFieldsLowerWithOpaqueAllEffects(string member)
    {
        const string types =
            "public struct Counter { public int Value; } " +
            "public sealed class Box { public Counter Nested; } " +
            "public struct Outer { public Box Box; } " +
            "public struct StaticStruct { public static int Count; public static Counter Nested; }";
        using var subject = TypedProgramSubject.Create(member, types);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var calls = instructions.OfType<IrCallInstruction>().Where(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:dynamic-dispatch").ToArray();
        Assert.That(calls, Has.Length.EqualTo(1));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, calls[0].Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrThrowInstruction>().Select(static item => item.ExceptionKind), Does.Contain(IrExceptionKind.Unknown));
    }

    [TestCase("void Target(dynamic d, Counter s) { d.Write(ref s.Value); }")]
    [TestCase("void Target(dynamic d) { Counter s = default; d.Write(ref s.Value); }")]
    [TestCase("void Target(dynamic d) { d.Write(ref InitializedStruct.Count); }")]
    [TestCase("void Target(dynamic d) { d.Write(ref InitializedStruct.Nested.Value); }")]
    [TestCase("void Target(dynamic d) { d.Write(ref ThreadLocalStruct.Count); }")]
    public void LocalAndUnsafeStaticStructFieldDynamicRefsStayRejected(string member)
    {
        const string types =
            "public struct Counter { public int Value; } " +
            "public struct InitializedStruct { public static int Count; public static Counter Nested; static InitializedStruct() { System.Console.WriteLine(); } } " +
            "public struct ThreadLocalStruct { [System.ThreadStatic] public static int Count; }";
        using var subject = TypedProgramSubject.Create(member, types);
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: true).IsExact, Is.False);
    }

    [Test]
    public void DynamicHeapStructFieldArrayRefChecksBoundsAndNullBeforeDispatch()
    {
        const string types = "public struct Counter { public int Value; }";
        using var subject = TypedProgramSubject.Create(
            "int Target(dynamic d, Counter[] a, int i) { d.Write(ref a[i++].Value); return i; }", types);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        var throwsBeforeCall = instructions.OfType<IrThrowInstruction>()
            .Where(item => item.Id.Value < call.Id.Value)
            .Select(item => item.ExceptionKind)
            .ToArray();
        Assert.That(throwsBeforeCall, Does.Contain(IrExceptionKind.NullReference));
        Assert.That(throwsBeforeCall, Does.Contain(IrExceptionKind.IndexOutOfRange));
    }

    [Test]
    public void DynamicHeapNestedStructFieldChecksReceiverNullBeforeDispatch()
    {
        const string types = "public struct Counter { public int Value; } public sealed class Box { public Counter Nested; }";
        using var subject = TypedProgramSubject.Create(
            "void Target(dynamic d, Box b) { d.Write(ref b.Nested.Value); }", types);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        var throwsBeforeCall = instructions.OfType<IrThrowInstruction>()
            .Where(item => item.Id.Value < call.Id.Value)
            .Select(item => item.ExceptionKind)
            .ToArray();
        Assert.That(throwsBeforeCall, Does.Contain(IrExceptionKind.NullReference));
    }
}
