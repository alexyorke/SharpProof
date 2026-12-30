using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class DynamicConversionLoweringTests
{
    [TestCase("bool Target(dynamic value) => (bool)value;")]
    [TestCase("char Target(dynamic value) => (char)value;")]
    [TestCase("int Target(dynamic value) => (int)value;")]
    [TestCase("long Target(dynamic value) => checked((long)value);")]
    [TestCase("ulong Target(dynamic value) => (ulong)value;")]
    [TestCase("string Target(dynamic value) => (string)value;")]
    [TestCase("long Target(dynamic value) => value;")]
    public void DynamicConversionCanRunCodeReturnATypedResultOrThrow(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());

        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var call = instructions.OfType<IrCallInstruction>().Single();
        var info = subject.Factory.GetMemberInfo(call.Member);
        Assert.That(subject.Factory.GetString(info.Name), Is.EqualTo("opaque-call:dynamic-conversion"));
        Assert.That(call.Arguments.Single().Type, Is.EqualTo(subject.Factory.ObjectType));
        Assert.That(info.ReturnType, Is.EqualTo(subject.Context.Type(subject.Context.Target.ReturnType)));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, call.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(instructions.OfType<IrThrowInstruction>().Select(static t => t.ExceptionKind), Does.Contain(IrExceptionKind.Unknown));
        Assert.That(instructions.OfType<IrReturnInstruction>().Select(static t => t.Value?.Type), Does.Contain(info.ReturnType));
    }

    [TestCase("bool Target(dynamic d, out bool b) { try { b = (bool)d; return true; } catch { b = false; return false; } }", 1)]
    [TestCase(
        "bool Target(dynamic d, out ulong n, out bool negative) { " +
        "try { long x = (long)d; negative = x < 0; n = (ulong)(negative ? -x : x); return true; } catch { } " +
        "try { n = (ulong)d; negative = false; return true; } catch { n = 0; negative = false; return false; } }", 2)]
    [TestCase(
        "bool Target(dynamic d, out string s) { try { s = (string)d; return true; } catch { } " +
        "try { s = ((char)d).ToString(); return true; } catch { s = null; return false; } }", 2)]
    public void CatchCanRetryConversionBeforeWritingTheOutput(string member, int count)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, admitsUnknownCalls: true);
        subject.Context.AdmitsReferenceParameters = true;
        subject.Context.AdmitsOutParameters = true;
        var result = subject.LowerSourceCalls(arrayModels: false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var calls = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>();
        Assert.That(calls.Count(call => subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name)
            == "opaque-call:dynamic-conversion"), Is.EqualTo(count));
    }

    [TestCase(
        "async System.Threading.Tasks.Task<string[][]> Target(dynamic files) => System.Text.Json.JsonSerializer.Deserialize<string[][]>(files.ToString());"
    )]
    [TestCase("async System.Threading.Tasks.ValueTask<int[][]> Target(dynamic value) => (int[][])value;")]
    [TestCase("async System.Threading.Tasks.Task<int[,][]> Target(dynamic value) => value;")]
    public void DynamicArrayResultsKeepTheRuntimeConversionAndAsyncFault(string member)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member, admitsAsync: true);
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);

        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());
        var calls = result.Program.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().ToArray();
        var conversion = calls.Single(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:dynamic-conversion");
        Assert.That(conversion.Arguments.Single().Type, Is.EqualTo(subject.Factory.ObjectType));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, conversion.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
        Assert.That(calls.Any(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:async-fault"), Is.True);
    }

    [Test]
    public void DynamicArrayConversionPreservesTheReferenceWriteBeforeTheCallCanThrow()
    {
        using var subject = TypedProgramSubject.Create(
            "async System.Threading.Tasks.Task<string[][]> Target(dynamic value, int n) => value.Read(ref n);",
            admitsAsync: true
        );
        var result = subject.LowerSourceCalls(false, opaqueCalls: true);
        Assert.That(result.IsExact, Is.True, result.Classification.Abstention.ToString());

        var instructions = result.Program.Blocks.SelectMany(static block => block.Instructions).ToArray();
        var dispatch = instructions.OfType<IrCallInstruction>().Single(call =>
            subject.Factory.GetString(subject.Factory.GetMemberInfo(call.Member).Name) == "opaque-call:dynamic-dispatch");
        var storage = subject.Context.Parameters[1].Current;
        Assert.That(((IrVariableTerm)dispatch.Arguments[1]).Variable, Is.EqualTo(storage));
        var writes = instructions.Skip(Array.IndexOf(instructions, dispatch) + 1).TakeWhile(item => item is not IrBranchInstruction)
            .OfType<IrAssignInstruction>().Where(item => item.Target == storage).ToArray();
        Assert.That(writes, Has.Length.EqualTo(1));
        Assert.That(IrOpaqueCallSite.Effects(subject.Factory, dispatch.Operation), Is.EqualTo(IrOpaqueCallEffects.All));
    }

    [TestCase("async System.Threading.Tasks.Task<string[][]> Target(dynamic value) => value;", false)]
    [TestCase(
        "async System.Threading.Tasks.Task<string[][]> Target(dynamic value, int[] items) { ref int n = ref items[0]; return value.Read(ref n); }",
        true
    )]
    [TestCase("async System.Threading.Tasks.Task<object> Target(dynamic value) => (string[][])value;", true)]
    public void DynamicArrayConversionRequiresAnAdmittedResultAndOperand(string member, bool opaque)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(
            member,
            admitsAsync: true,
            languageVersion: Microsoft.CodeAnalysis.CSharp.LanguageVersion.CSharp13
        );
        Assert.That(subject.LowerSourceCalls(false, opaqueCalls: opaque).IsExact, Is.False);
    }

    [TestCase("int Target(dynamic value) => (int)value;", false)]
    [TestCase("int Target(dynamic value, int i) => (int)value.Read(ref i);", true)]
    public void ConversionRequiresOpaqueCallsAndASupportedInput(string member, bool opaque)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member);
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: opaque).IsExact, Is.False);
    }
}
