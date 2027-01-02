using NUnit.Framework;
using SharpProof.Ir;
using SharpProof.Smt;

namespace SharpProof.Worker.Test;

[TestFixture]
internal sealed class StringConcatEvaluationSoundnessTests
{
    private static async Task<ProofOutcome> VerifyPostconditionAsync(PassiveCallableCandidate candidate)
    {
        Assert.That(
            PassiveCallableVcBuilder.TryBuild(candidate, out var plan, out var failure, TestContext.CurrentContext.CancellationToken),
            Is.True,
            failure.ToString()
        );
        await using var solver = new PassiveCallableSolver(plan!, 100000, 1000000);
        var check = await solver.VerifyEnsuresAsync(0, TestContext.CurrentContext.CancellationToken);
        return check.Outcome!;
    }

    private static PassiveCallableCandidate NonEmptyStringCandidate(
        string callableId,
        Action<IrFactory, IrProgramBuilder, IrBlockId, OperationId, PassiveParameterBinding, PassiveParameterBinding, PassiveParameterBinding, IrVarId> emitBody,
        bool expectedResult = true
    )
    {
        var f = new IrFactory();
        var s = f.StringType;
        var b = f.BooleanType;
        var a = new PassiveParameterBinding(f.CreateVariable("a", s), f.CreateVariable("a:cur", s), f.CreateVariable("a:old", s));
        var bParam = new PassiveParameterBinding(f.CreateVariable("b", s), f.CreateVariable("b:cur", s), f.CreateVariable("b:old", s));
        var flag = new PassiveParameterBinding(f.CreateVariable("flag", b), f.CreateVariable("flag:cur", b), f.CreateVariable("flag:old", b));
        var result = f.CreateVariable("res", b);
        var pb = new IrProgramBuilder(f);
        var entry = pb.CreateBlock("entry");
        pb.SetEntry(entry);
        var op = f.CreateOperation("op1");
        emitBody(f, pb, entry, op, a, bParam, flag, result);
        return new PassiveCallableCandidate(
            callableId,
            pb.Build(),
            [a, bParam, flag],
            result,
            [
                new PassiveContractClause(f.Unary(IrUnaryOperator.Not, f.Binary(IrBinaryOperator.Equal, f.Variable(a.Entry), f.Null(s))), f.Boolean(true), op),
                new PassiveContractClause(f.Unary(IrUnaryOperator.Not, f.Binary(IrBinaryOperator.Equal, f.Variable(bParam.Entry), f.Null(s))), f.Boolean(true), op),
                new PassiveContractClause(f.Binary(IrBinaryOperator.Equal, f.Length(f.Variable(a.Entry)), f.Integer(1)), f.Boolean(true), op),
                new PassiveContractClause(f.Binary(IrBinaryOperator.Equal, f.Length(f.Variable(bParam.Entry)), f.Integer(1)), f.Boolean(true), op),
            ],
            [new PassiveContractClause(expectedResult ? f.Variable(result) : f.Unary(IrUnaryOperator.Not, f.Variable(result)), f.Boolean(true), op)],
            isBodyAbstraction: false
        );
    }

    [Test]
    public async Task SeparateCastWrappedConcatAssignmentsCannotProveIdentity()
    {
        var candidate = NonEmptyStringCandidate(
            "M:C.SeparateCastAssign",
            (f, pb, entry, op, a, b, _, _) =>
            {
                var concat = f.Binary(IrBinaryOperator.StringConcat, f.Variable(a.Current), f.Variable(b.Current));
                var o1 = f.CreateVariable("o1", f.ObjectType);
                var o2 = f.CreateVariable("o2", f.ObjectType);
                pb.Assign(entry, op, o1, f.Cast(f.ObjectType, concat));
                pb.Assign(entry, op, o2, f.Cast(f.ObjectType, concat));
                pb.Return(entry, op, f.Binary(IrBinaryOperator.Equal, f.Variable(o1), f.Variable(o2)));
            }
        );

        Assert.That(await VerifyPostconditionAsync(candidate), Is.Not.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task SeparateConcatCastsInReturnCannotProveIdentity()
    {
        var candidate = NonEmptyStringCandidate(
            "M:C.SeparateCastReturn",
            (f, pb, entry, op, a, b, _, _) =>
            {
                var concat = f.Binary(IrBinaryOperator.StringConcat, f.Variable(a.Current), f.Variable(b.Current));
                var boxed = f.Cast(f.ObjectType, concat);
                pb.Return(entry, op, f.Binary(IrBinaryOperator.Equal, boxed, boxed));
            }
        );

        Assert.That(await VerifyPostconditionAsync(candidate), Is.Not.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task SeparateConcatCastsInConditionalCannotProveIdentity()
    {
        var candidate = NonEmptyStringCandidate(
            "M:C.SeparateCastConditional",
            (f, pb, entry, op, a, b, flag, _) =>
            {
                var concat = f.Binary(IrBinaryOperator.StringConcat, f.Variable(a.Current), f.Variable(b.Current));
                var choice = f.Conditional(f.Variable(flag.Current), f.Cast(f.ObjectType, concat), f.Null(f.ObjectType));
                var o1 = f.CreateVariable("o1", f.ObjectType);
                var o2 = f.CreateVariable("o2", f.ObjectType);
                pb.Assign(entry, op, o1, choice);
                pb.Assign(entry, op, o2, choice);
                pb.Return(entry, op, f.Binary(IrBinaryOperator.Equal, f.Variable(o1), f.Variable(o2)));
            }
        );

        Assert.That(await VerifyPostconditionAsync(candidate), Is.Not.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task SeparateConcatCastsInBranchCannotProveIdentity()
    {
        var candidate = NonEmptyStringCandidate(
            "M:C.SeparateCastBranch",
            (f, pb, entry, op, a, b, _, _) =>
            {
                var whenTrue = pb.CreateBlock("t");
                var whenFalse = pb.CreateBlock("f");
                var concat = f.Binary(IrBinaryOperator.StringConcat, f.Variable(a.Current), f.Variable(b.Current));
                var boxed = f.Cast(f.ObjectType, concat);
                pb.Branch(entry, op, f.Binary(IrBinaryOperator.Equal, boxed, boxed), whenTrue, whenFalse);
                pb.Return(whenTrue, op, f.Boolean(true));
                pb.Return(whenFalse, op, f.Boolean(false));
            }
        );

        Assert.That(await VerifyPostconditionAsync(candidate), Is.Not.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task SeparateConcatCastsInAssumeCannotBeVacuous()
    {
        var candidate = NonEmptyStringCandidate(
            "M:C.SeparateCastAssume",
            (f, pb, entry, op, a, b, _, _) =>
            {
                var concat = f.Binary(IrBinaryOperator.StringConcat, f.Variable(a.Current), f.Variable(b.Current));
                var boxed = f.Cast(f.ObjectType, concat);
                pb.Assume(entry, op, f.Binary(IrBinaryOperator.NotEqual, boxed, boxed));
                pb.Return(entry, op, f.Boolean(true));
            },
            expectedResult: false
        );

        Assert.That(await VerifyPostconditionAsync(candidate), Is.Not.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task SeparateConcatCastsInFieldStoreCannotProveIdentity()
    {
        var f = new IrFactory();
        var s = f.StringType;
        var b = f.BooleanType;
        var o = f.ObjectType;
        var boxType = f.GetOrCreateReferenceType(f.CreateIdentity(), "Box");
        var field = f.GetOrCreateMember(f.CreateIdentity(), boxType, IrFieldSites.Prefix + "Box.Same", b, false);
        var a = new PassiveParameterBinding(f.CreateVariable("a", s), f.CreateVariable("a:cur", s), f.CreateVariable("a:old", s));
        var bParam = new PassiveParameterBinding(f.CreateVariable("b", s), f.CreateVariable("b:cur", s), f.CreateVariable("b:old", s));
        var box = new PassiveParameterBinding(f.CreateVariable("box", boxType), f.CreateVariable("box:cur", boxType), f.CreateVariable("box:old", boxType));
        var result = f.CreateVariable("res", b);
        var pb = new IrProgramBuilder(f);
        var entry = pb.CreateBlock("entry");
        pb.SetEntry(entry);
        var op = f.CreateOperation("op1");
        var concat = f.Binary(IrBinaryOperator.StringConcat, f.Variable(a.Current), f.Variable(bParam.Current));
        var boxed = f.Cast(o, concat);
        pb.FieldStore(entry, op, IrWriteRegion.Parameter, f.Variable(box.Current), field, f.Binary(IrBinaryOperator.Equal, boxed, boxed));
        pb.Return(entry, op, f.PureOpaque(field, f.Variable(box.Current)));
        var candidate = new PassiveCallableCandidate(
            "M:C.SeparateCastFieldStore",
            pb.Build(),
            [a, bParam, box],
            result,
            [
                new PassiveContractClause(f.Unary(IrUnaryOperator.Not, f.Binary(IrBinaryOperator.Equal, f.Variable(a.Entry), f.Null(s))), f.Boolean(true), op),
                new PassiveContractClause(f.Unary(IrUnaryOperator.Not, f.Binary(IrBinaryOperator.Equal, f.Variable(bParam.Entry), f.Null(s))), f.Boolean(true), op),
                new PassiveContractClause(f.Binary(IrBinaryOperator.Equal, f.Length(f.Variable(a.Entry)), f.Integer(1)), f.Boolean(true), op),
                new PassiveContractClause(f.Binary(IrBinaryOperator.Equal, f.Length(f.Variable(bParam.Entry)), f.Integer(1)), f.Boolean(true), op),
                new PassiveContractClause(f.Unary(IrUnaryOperator.Not, f.Binary(IrBinaryOperator.Equal, f.Variable(box.Entry), f.Null(boxType))), f.Boolean(true), op),
            ],
            [new PassiveContractClause(f.Variable(result), f.Boolean(true), op)],
            isBodyAbstraction: false
        );

        Assert.That(await VerifyPostconditionAsync(candidate), Is.Not.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task SameEvaluatedConcatCopyKeepsIdentityProven()
    {
        var candidate = NonEmptyStringCandidate(
            "M:C.SameConcatCopy",
            (f, pb, entry, op, a, b, _, _) =>
            {
                var concat = f.Binary(IrBinaryOperator.StringConcat, f.Variable(a.Current), f.Variable(b.Current));
                var o1 = f.CreateVariable("o1", f.ObjectType);
                var o2 = f.CreateVariable("o2", f.ObjectType);
                pb.Assign(entry, op, o1, f.Cast(f.ObjectType, concat));
                pb.Assign(entry, op, o2, f.Variable(o1));
                pb.Return(entry, op, f.Binary(IrBinaryOperator.Equal, f.Variable(o1), f.Variable(o2)));
            }
        );

        Assert.That(await VerifyPostconditionAsync(candidate), Is.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task SameConditionalConcatCopyKeepsIdentityProven()
    {
        var candidate = NonEmptyStringCandidate(
            "M:C.SameConditionalCopy",
            (f, pb, entry, op, a, b, flag, _) =>
            {
                var concat = f.Binary(IrBinaryOperator.StringConcat, f.Variable(a.Current), f.Variable(b.Current));
                var o1 = f.CreateVariable("o1", f.ObjectType);
                var o2 = f.CreateVariable("o2", f.ObjectType);
                pb.Assign(entry, op, o1, f.Conditional(f.Variable(flag.Current), f.Cast(f.ObjectType, concat), f.Null(f.ObjectType)));
                pb.Assign(entry, op, o2, f.Variable(o1));
                pb.Return(entry, op, f.Binary(IrBinaryOperator.Equal, f.Variable(o1), f.Variable(o2)));
            }
        );

        Assert.That(await VerifyPostconditionAsync(candidate), Is.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task SeparateConcatCastsKeepContentEqualityProven()
    {
        var candidate = NonEmptyStringCandidate(
            "M:C.SeparateConcatContentEquals",
            (f, pb, entry, op, a, b, _, _) =>
            {
                var concat = f.Binary(IrBinaryOperator.StringConcat, f.Variable(a.Current), f.Variable(b.Current));
                var s1 = f.CreateVariable("s1", f.StringType);
                var s2 = f.CreateVariable("s2", f.StringType);
                pb.Assign(entry, op, s1, concat);
                pb.Assign(entry, op, s2, concat);
                pb.Return(entry, op, f.Binary(IrBinaryOperator.StringEquals, f.Variable(s1), f.Variable(s2)));
            }
        );

        Assert.That(await VerifyPostconditionAsync(candidate), Is.TypeOf<ProvenOutcome>());
    }

    [Test]
    public async Task CastWrappedConcatStaysNonNull()
    {
        var candidate = NonEmptyStringCandidate(
            "M:C.CastConcatNonNull",
            (f, pb, entry, op, a, b, _, _) =>
            {
                var concat = f.Binary(IrBinaryOperator.StringConcat, f.Variable(a.Current), f.Variable(b.Current));
                pb.Return(entry, op, f.Binary(IrBinaryOperator.NotEqual, f.Cast(f.ObjectType, concat), f.Null(f.ObjectType)));
            }
        );

        Assert.That(await VerifyPostconditionAsync(candidate), Is.TypeOf<ProvenOutcome>());
    }
}
