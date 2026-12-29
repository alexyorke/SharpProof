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

    [Test]
    public void AllConstructorCandidatesMustBeFreeOfUncheckedPreconditions()
    {
        using var subject = TypedProgramSubject.Create(
            "C Target(dynamic value) => new C(value); public class C { public C(object value) { } public C(int value) { } }");
        var result = RoslynProgramLowering.LowerCandidate(
            subject.Graph, subject.Context, static _ => false, null, TestContext.CurrentContext.CancellationToken, null, opaqueCalls: true);
        Assert.That(result.IsExact, Is.False);
    }

    [TestCase("Template Target(dynamic data) => new Template(null, data);", false)]
    [TestCase("C Target(dynamic d, int i) => new C(d, ref i); public class C { public C(object d, ref int i) { } }", true)]
    [TestCase("C Target(dynamic d) => new C(d) { X = 1 }; public class C { public C(object d) { } public int X; }", true)]
    [TestCase("Template Target(dynamic d, int i) => new Template(null, d.Get(ref i));", true)]
    public void RejectedConstructionDoesNotSkipOutputWritesOrUnsupportedArguments(string member, bool opaque)
    {
        ArgumentNullException.ThrowIfNull(member);
        using var subject = TypedProgramSubject.Create(member + Template);
        Assert.That(subject.LowerSourceCalls(arrayModels: false, opaqueCalls: opaque).IsExact, Is.False);
    }
}
