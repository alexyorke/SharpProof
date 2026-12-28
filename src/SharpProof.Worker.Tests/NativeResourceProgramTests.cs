using System.Numerics;
using System.Text;
using System.Text.Json.Nodes;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Ir;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class NativeResourceProgramTests
{
    [TestCase(-1, 1, 32, "ResourceCreditDomainUnproved")]
    [TestCase(0, 0, 32, "ResourceCreditDomainUnproved")]
    [TestCase(0, -1, 32, "ResourceCreditDomainUnproved")]
    [TestCase(0, 1, 16, "MalformedResourceCredit")]
    [TestCase(2147483648L, 1, 32, "ResourceCreditDomainUnproved")]
    [TestCase(1, 2147483647L, 32, "ResourceCreditMayOverflow")]
    public void NativeCreditCertificatesRejectUnprovedDomainsAndWraparound(long initial, long deposit, int width, string expected)
    {
        ArgumentNullException.ThrowIfNull(expected);

        var program = ResourceProgram.CreditLoop(
            Rank(0, 0, 2, 1),
            new ResourceCreditShape(initial, deposit, width, false),
            ResourceProgram.Zero,
            ResourceProgram.Zero
        );
        var check = Check(program);

        Assert.That(check.Verified, Is.False);
        Assert.That(check.Cost, Is.Null);
        Assert.That(check.LowerCost, Is.Null);
        Assert.That(check.UnknownReason, Is.EqualTo(expected));
    }

    [TestCase("missing")]
    [TestCase("negative")]
    [TestCase("zero")]
    [TestCase("noncanonical")]
    [TestCase("checked")]
    [TestCase("unrelated")]
    public void CreditWireRecordsRequireCanonicalCompleteScopedFields(string mutation)
    {
        ArgumentNullException.ThrowIfNull(mutation);

        var cancellation = TestContext.CurrentContext.CancellationToken;
        var program = ResourceProgram.CreditLoop(
            Rank(0, 0, 2, 1),
            new ResourceCreditShape(0, 1, 32, false),
            ResourceProgram.Zero,
            ResourceProgram.Zero
        );
        var root = JsonNode.Parse(ResourceProgramCodec.Encode(program, cancellation))!;
        var node = root["program"]!.AsObject();
        var credit = node["credit"]!.AsObject();
        switch (mutation)
        {
            case "missing":
                credit.Remove("deposit");
                break;
            case "negative":
                credit["initial"] = "-1";
                break;
            case "zero":
                credit["deposit"] = "0";
                break;
            case "noncanonical":
                credit["deposit"] = "01";
                break;
            case "checked":
                credit["checked"] = 1;
                break;
            default:
                node["kind"] = (int)ResourceProgramKind.Choice;
                node["rank"] = null;
                break;
        }
        Action decode = () => ResourceProgramCodec.Decode(Encoding.UTF8.GetBytes(root.ToJsonString()), cancellation);

        Assert.Throws<InvalidDataException>(decode);
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void NativeCreditAccountingMatchesIndependentSpendingSchedules(int schedule)
    {
        var program = ResourceProgram.CreditLoop(
            Rank(0, 0, 10, 1),
            new ResourceCreditShape(3, 2, 64, false),
            ResourceProgram.Array(ResourceExpression.Literal(3)),
            ResourceProgram.Array(ResourceExpression.Literal(2))
        );
        var decoded = ResourceProgramCodec.Decode(
            ResourceProgramCodec.Encode(program, TestContext.CurrentContext.CancellationToken),
            TestContext.CurrentContext.CancellationToken
        );
        var check = Check(decoded);

        Assert.That(check.Verified, Is.True, check.UnknownReason);

        var credit = 3;
        var entries = 0;
        var arrays = 0;
        var elements = 0;
        for (var outer = 0; outer < 10; outer++)
        {
            entries++;
            credit += 2;
            arrays++;
            elements += 3;
            if (schedule == 1 || schedule == 2 && outer % 3 != 0)
            {
                continue;
            }
            while (credit > 0)
            {
                entries++;
                arrays++;
                elements += 2;
                credit--;
            }
        }

        Assert.That(check.Cost!.LoopEntries.Constant, Is.EqualTo(new BigInteger(33)));
        Assert.That(check.Cost.Arrays.Constant, Is.EqualTo(new BigInteger(33)));
        Assert.That(check.Cost.Elements.Constant, Is.EqualTo(new BigInteger(76)));
        Assert.That(new BigInteger(entries), Is.LessThanOrEqualTo(check.Cost.LoopEntries.Constant!.Value));
        Assert.That(new BigInteger(arrays), Is.LessThanOrEqualTo(check.Cost.Arrays.Constant!.Value));
        Assert.That(new BigInteger(elements), Is.LessThanOrEqualTo(check.Cost.Elements.Constant!.Value));
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(5)]
    [TestCase(6)]
    [TestCase(7)]
    [TestCase(8)]
    [TestCase(9)]
    [TestCase(10)]
    public void AllocationSuccessConditioningRequiresTheClosedCompilerChoiceShape(int mutation)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var choiceBlock = builder.CreateBlock();
        var failure = builder.CreateBlock();
        var normal = builder.CreateBlock();
        var exit = builder.CreateBlock();
        var site = factory.CreateOperation("allocation");
        var first = factory.CreateVariable("fails", factory.BooleanType);
        var second = factory.CreateVariable("other", factory.BooleanType);
        builder.Assign(entry, site, second, factory.Boolean(false));
        builder.Goto(entry, site, choiceBlock);
        var marker = factory.CreateOperation(
            IrOpaqueCallSite.Describe(
                mutation == 9 ? IrOpaqueCallEffects.Allocates : IrOpaqueCallEffects.Throws,
                mutation == 1 ? "foreign" : "array:beyond-maximum-length"
            )
        );
        builder.Havoc(
            choiceBlock,
            marker,
            mutation == 3 ? IrHavocKind.VariablesAndMemory : IrHavocKind.Variables,
            mutation == 2 ? IrHavocOrigin.Input : IrHavocOrigin.Approximation,
            mutation == 4 ? [first, second] : [first]
        );
        builder.Branch(choiceBlock, site, factory.Variable(mutation == 5 ? second : first), failure, normal);
        if (mutation == 8)
        {
            builder.Assign(failure, site, second, factory.Boolean(true));
        }
        builder.Throw(failure, site, mutation == 6 ? IrExceptionKind.DivideByZero : IrExceptionKind.Unknown, exit);
        if (mutation != 7)
        {
            var array = factory.GetOrCreateSequenceType(factory.GetOrCreateIntegerType(32, true));
            builder.Allocate(
                normal,
                mutation is 8 or 10 ? factory.CreateOperation() : site,
                array,
                factory.CreateVariable("array", array),
                factory.Integer(1)
            );
        }
        builder.Return(normal, site);
        builder.Return(exit, site);
        var owner = new CompilerTotalCallablePreparation("owned", builder.Build(), [], null, []);
        var resource = ResourceProgram.Array(ResourceExpression.One, ResourceExpression.One);
        var check = NativeResourceProgramVerifier.Verify(resource, "owned", owner, TestContext.CurrentContext.CancellationToken);

        Assert.That(check.Verified, Is.True, check.UnknownReason);
        Assert.That(check.LowerDomainVerified, Is.EqualTo(mutation == 0), check.LowerDomainUnknownReason);
        Assert.That(check.Cost, Is.Not.Null);
        Assert.That(check.LowerCost, Is.Not.Null);
    }

    private static CompilerTotalCallablePreparation Owner()
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var block = builder.CreateBlock();
        builder.Return(block, factory.CreateOperation("return"));
        return new("owned", builder.Build(), [], null, []);
    }

    private static ResourceLoopRank Rank(int kind, int start, int limit, long step, bool checkedStep = false, int width = 32)
    {
        return new(
            (ResourceLoopKind)kind,
            ResourceExpression.Literal(start),
            ResourceExpression.Literal(limit),
            step,
            width,
            checkedStep,
            ResourceExpression.Literal(start),
            ResourceExpression.Literal(limit)
        );
    }

    private static NativeResourceProgramCheck Check(ResourceProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        return NativeResourceProgramVerifier.Verify(program, "owned", Owner(), TestContext.CurrentContext.CancellationToken);
    }

    [TestCase(0, 0, 10, 1, 10)]
    [TestCase(0, 2, 10, 3, 3)]
    [TestCase(0, 10, 2, 3, 0)]
    [TestCase(1, 1, 17, 2, 5)]
    [TestCase(1, 1, 1, 2, 0)]
    [TestCase(2, 17, 2, 3, 5)]
    [TestCase(2, 2, 17, 3, 0)]
    [TestCase(3, 17, 0, 2, 5)]
    public void RankBoundsMatchIndependentSmallExecutions(int kind, int start, int limit, long step, int expected)
    {
        var result = Check(
            ResourceProgram.Repeat(
                Rank(kind, start, limit, step),
                ResourceRepeatKind.Loop,
                ResourceProgram.Array(ResourceExpression.Literal(3), ResourceExpression.Literal(3))
            )
        );

        Assert.That(result.Verified, Is.True, result.UnknownReason);

        int observed = 0;
        var counter = new BigInteger(start);
        while (kind < 2 ? counter < limit : counter > limit)
        {
            Assert.That(++observed, Is.LessThan(100));
            counter = kind switch
            {
                0 => counter + step,
                1 => counter * step,
                2 => counter - step,
                _ => counter / step,
            };
        }

        Assert.That(observed, Is.EqualTo(expected));
        Assert.That(result.Cost!.LoopEntries.Constant, Is.EqualTo(new BigInteger(observed)));
        Assert.That(result.Cost.Arrays.Constant, Is.EqualTo(new BigInteger(observed)));
        Assert.That(result.Cost.Elements.Constant, Is.EqualTo(new BigInteger(observed * 3)));
        Assert.That(result.LowerCost, Is.EqualTo(result.Cost));
    }

    [Test]
    public void LowerEnvelopesComposeWithoutPromotingUpperSizesToExactCosts()
    {
        var rank = new ResourceLoopRank(
            ResourceLoopKind.IncreasingAdd,
            ResourceExpression.Zero,
            ResourceExpression.Literal(10),
            1,
            32,
            false,
            ResourceExpression.Zero,
            ResourceExpression.Literal(3)
        );
        var allocation = ResourceProgram.Array(ResourceExpression.Literal(4), ResourceExpression.Literal(2));
        var check = Check(ResourceProgram.Repeat(rank, ResourceRepeatKind.Loop, allocation));

        Assert.That(check.Verified, Is.True, check.UnknownReason);
        Assert.That(check.Cost!.LoopEntries.Constant, Is.EqualTo(new BigInteger(10)));
        Assert.That(check.Cost.Elements.Constant, Is.EqualTo(new BigInteger(40)));
        Assert.That(check.LowerCost!.LoopEntries.Constant, Is.EqualTo(new BigInteger(3)));
        Assert.That(check.LowerCost.Arrays.Constant, Is.EqualTo(new BigInteger(3)));
        Assert.That(check.LowerCost.Elements.Constant, Is.EqualTo(new BigInteger(6)));

        var choice = Check(ResourceProgram.Choice(allocation, ResourceProgram.Zero));

        Assert.That(
            choice.LowerCost,
            Is.EqualTo(new NativeResourceCost(ResourceExpression.Zero, ResourceExpression.Zero, ResourceExpression.Zero))
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ContradictoryLowerEnvelopesRejectTheWholeCertificate(bool rank)
    {
        var program = rank
            ? ResourceProgram.Repeat(
                new ResourceLoopRank(
                    ResourceLoopKind.IncreasingAdd,
                    ResourceExpression.Zero,
                    ResourceExpression.Literal(3),
                    1,
                    32,
                    false,
                    ResourceExpression.Zero,
                    ResourceExpression.Literal(4)
                ),
                ResourceRepeatKind.Loop,
                ResourceProgram.Zero
            )
            : ResourceProgram.Array(ResourceExpression.One, ResourceExpression.Literal(2));
        var check = Check(program);

        Assert.That(check.Cost, Is.Null);
        Assert.That(check.LowerCost, Is.Null);
        Assert.That(check.UnknownReason, Is.EqualTo(rank ? "ResourceLowerRankUnproved" : "ResourceLowerExtentUnproved"));
    }

    [Test]
    public void LowerEnvelopeTransportPreservesIntervalsAndRequiresEveryField()
    {
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var rank = new ResourceLoopRank(
            ResourceLoopKind.DecreasingSubtract,
            ResourceExpression.Literal(10),
            ResourceExpression.Zero,
            2,
            32,
            false,
            ResourceExpression.Literal(4),
            ResourceExpression.Zero
        );
        var program = ResourceProgram.Repeat(
            rank,
            ResourceRepeatKind.Loop,
            ResourceProgram.Array(ResourceExpression.Literal(3), ResourceExpression.One)
        );
        var bytes = ResourceProgramCodec.Encode(program, cancellation);
        var decoded = ResourceProgramCodec.Decode(bytes, cancellation);

        Assert.That(ResourceProgramCodec.Encode(decoded, cancellation), Is.EqualTo(bytes));
        Assert.That(Check(decoded).LowerCost!.Elements.Constant, Is.EqualTo(new BigInteger(2)));

        var node = JsonNode.Parse(bytes)!;
        node["program"]!["rank"]!.AsObject().Remove("lowerInitial");
        Action decode = () => ResourceProgramCodec.Decode(Encoding.UTF8.GetBytes(node.ToJsonString()), cancellation);

        Assert.Throws<InvalidDataException>(decode);
    }

    [Test]
    public void CompositionCountsNestedLoopsAndTakesSeparateBranchMaximums()
    {
        var allocation = ResourceProgram.Array(ResourceExpression.Literal(4));
        var inner = ResourceProgram.Repeat(Rank(0, 0, 3, 1), ResourceRepeatKind.Loop, allocation);
        var nested = ResourceProgram.Repeat(Rank(0, 0, 2, 1), ResourceRepeatKind.Loop, inner);
        var result = Check(ResourceProgram.Sequence(ResourceProgram.Zero, nested));

        Assert.That(result.Cost!.LoopEntries.Constant, Is.EqualTo(new BigInteger(8)));
        Assert.That(result.Cost.Arrays.Constant, Is.EqualTo(new BigInteger(6)));
        Assert.That(result.Cost.Elements.Constant, Is.EqualTo(new BigInteger(24)));

        var choice = Check(ResourceProgram.Choice(nested, ResourceProgram.Array(ResourceExpression.Literal(50))));

        Assert.That(choice.Cost!.Arrays.Constant, Is.EqualTo(new BigInteger(6)));
        Assert.That(choice.Cost.Elements.Constant, Is.EqualTo(new BigInteger(50)));
    }

    [Test]
    public void TailRecurrenceCountsCostsWithoutInventingLoopEntries()
    {
        var repeat = ResourceProgram.Repeat(
            Rank(2, 10, 0, 3),
            ResourceRepeatKind.TailRecurrence,
            ResourceProgram.Array(ResourceExpression.Literal(2))
        );
        var result = Check(repeat);

        Assert.That(result.Verified, Is.True, result.UnknownReason);
        Assert.That(result.Cost!.LoopEntries.Constant, Is.EqualTo(BigInteger.Zero));
        Assert.That(result.Cost.Arrays.Constant, Is.EqualTo(new BigInteger(4)));
        Assert.That(result.Cost.Elements.Constant, Is.EqualTo(new BigInteger(8)));
    }

    [TestCase(0, 0, 10, 0, 32, "MalformedResourceRank")]
    [TestCase(99, 0, 10, 1, 32, "MalformedResourceRank")]
    [TestCase(0, 0, 10, 1, 16, "MalformedResourceRank")]
    [TestCase(1, 1, 10, 1, 32, "UnprovedResourceProgress")]
    [TestCase(1, 2, 10, 2, 32, "UnprovedResourceProgress")]
    [TestCase(3, 10, 1, 2, 32, "UnprovedResourceProgress")]
    public void UnprovedRanksHaveExplicitUnknownWithoutPartialBounds(int kind, int start, int limit, long step, int width, string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);

        var result = Check(
            ResourceProgram.Sequence(
                ResourceProgram.Array(ResourceExpression.One),
                ResourceProgram.Repeat(Rank(kind, start, limit, step, width: width), ResourceRepeatKind.Loop, ResourceProgram.Zero)
            )
        );

        Assert.That(result.Verified, Is.False);
        Assert.That(result.Cost, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo(reason));
    }

    [Test]
    public void CheckedOverflowBoundsThePrefixWhileUncheckedWrapIsUnknown()
    {
        var unproved = Check(ResourceProgram.Repeat(Rank(0, 0, int.MaxValue, 2), ResourceRepeatKind.Loop, ResourceProgram.Zero));

        Assert.That(unproved.UnknownReason, Is.EqualTo("ResourceCounterMayOverflow"));

        var prefix = Check(ResourceProgram.Repeat(Rank(0, 0, int.MaxValue, 2, true), ResourceRepeatKind.Loop, ResourceProgram.Zero));

        Assert.That(prefix.Cost!.LoopEntries.Constant, Is.EqualTo(new BigInteger(1073741824)));
    }

    [TestCase("Leaf(n);")]
    [TestCase("var a = new int[n];")]
    [TestCase("for(int i=0;i<n;i++) { var a = new int[2]; }")]
    [TestCase("for(int i=n;i>0;i-=2) { var a = new int[3]; }")]
    [TestCase("for(int i=1;i<16;i*=2) { var a = new int[i]; }")]
    [TestCase("int remaining=n; while(remaining>0) { var a = new int[2]; remaining/=2; }")]
    [TestCase("if(n>0) { var a=new int[2]; } else { var b=new int[5]; }")]
    public async Task ActualSourceProgramsHaveIndependentlyRecomputedWorkerBounds(string body)
    {
        ArgumentNullException.ThrowIfNull(body);

        var source =
            "using SharpProof.Attributes; public static class C { [ZeroAllocations] public static void Target(int n) { "
            + body
            + " } private static void Leaf(int size) { for(int i=0;i<size;i++) { var a = new int[2]; } } }";
        var compilation = TestCompilation.Create("ResourceProgram", [("Subject.cs", source)]);
        TestCompilation.AssertNoErrors(compilation);
        var tree = compilation.SyntaxTrees.Single();
        var method = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single(method => method.Identifier.ValueText == "Target");
        var model = compilation.GetSemanticModel(tree);
        var analysis = ResourceBoundsAnalysis.Analyze(
            (IMethodSymbol)model.GetDeclaredSymbol(method)!,
            model.GetOperation(method.Body!),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(analysis.Proven, Is.True, analysis.UnknownReason);

        var json = CompilerManifestArtifactJson.SerializeProducerValidated(
            CompilerTotalCallableArtifactTests.CreateArtifact(source),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        CompilerManifestArtifactJson.DeserializePrepared(
            json,
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var owner = preparations.Single();

        Assert.That(owner.Total, Is.Not.Null);

        var payload = ResourceProgramCodec.Encode(analysis.Bounds!.Program, TestContext.CurrentContext.CancellationToken);
        var decoded = ResourceProgramCodec.Decode(payload, TestContext.CurrentContext.CancellationToken);

        Assert.That(ResourceProgramCodec.Encode(decoded, TestContext.CurrentContext.CancellationToken), Is.EqualTo(payload));

        var check = NativeResourceProgramVerifier.Verify(
            decoded,
            owner.Entry.CallableId,
            owner.Total!,
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(check.Verified, Is.True, check.UnknownReason);
        Assert.That(check.Cost!.LoopEntries, Is.EqualTo(analysis.Bounds.LoopIterations.Expression));
        Assert.That(check.Cost.Arrays, Is.EqualTo(analysis.Bounds.Arrays.Expression));
        Assert.That(check.Cost.Elements, Is.EqualTo(analysis.Bounds.Elements.Expression));
    }

    [Test]
    public void CancellationDoesNotBecomeAnUnknownProof()
    {
        Action check = () => NativeResourceProgramVerifier.Verify(ResourceProgram.Zero, "owned", Owner(), new CancellationToken(true));

        Assert.Throws<OperationCanceledException>(check);
    }

    [TestCase("version")]
    [TestCase("expressionModel")]
    [TestCase("costModel")]
    public void TransportRejectsIncompatibleModels(string field)
    {
        ArgumentNullException.ThrowIfNull(field);

        var payload = ResourceProgramCodec.Encode(ResourceProgram.Zero, TestContext.CurrentContext.CancellationToken);
        var root = JsonNode.Parse(payload)!.AsObject();
        root[field] = field == "costModel" ? JsonValue.Create("other") : JsonValue.Create(99);
        Action decode = () =>
            ResourceProgramCodec.Decode(Encoding.UTF8.GetBytes(root.ToJsonString()), TestContext.CurrentContext.CancellationToken);

        Assert.Throws<InvalidDataException>(decode);
    }

    [TestCase("{\"kind\":99,\"length\":null,\"rank\":null,\"allocation\":null,\"metadata\":null,\"repeatKind\":0,\"children\":[]}")]
    [TestCase(
        "{\"kind\":0,\"kind\":0,\"length\":null,\"rank\":null,\"allocation\":null,\"metadata\":null,\"repeatKind\":0,\"children\":[]}"
    )]
    [TestCase(
        "{\"kind\":0,\"length\":null,\"rank\":null,\"allocation\":null,\"metadata\":null,\"repeatKind\":0,\"children\":[],\"count\":0}"
    )]
    [TestCase("{\"kind\":0,\"length\":null,\"rank\":null,\"allocation\":null,\"metadata\":null,\"repeatKind\":1,\"children\":[]}")]
    [TestCase("{\"kind\":0,\"length\":\"x\",\"rank\":null,\"allocation\":null,\"metadata\":null,\"repeatKind\":0,\"children\":[]}")]
    [TestCase("{\"kind\":1,\"length\":\"!\",\"rank\":null,\"allocation\":null,\"metadata\":null,\"repeatKind\":0,\"children\":[]}")]
    [TestCase("{\"kind\":2,\"length\":null,\"rank\":null,\"allocation\":null,\"metadata\":null,\"repeatKind\":0,\"children\":[]}")]
    public void MalformedTransportCannotSupplyAProducerVerdict(string node)
    {
        ArgumentNullException.ThrowIfNull(node);

        var payload =
            "{\"version\":4,\"expressionModel\":1,\"costModel\":\"" + ResourceProgramCodec.CostModel + "\",\"program\":" + node + "}";
        Action decode = () => ResourceProgramCodec.Decode(Encoding.UTF8.GetBytes(payload), TestContext.CurrentContext.CancellationToken);

        Assert.Throws<InvalidDataException>(decode);
    }

    [Test]
    public void ValidTransportDoesNotProveAnInvalidProgressRule()
    {
        var program = ResourceProgram.Repeat(Rank(1, 1, 10, 1), ResourceRepeatKind.Loop, ResourceProgram.Zero);
        var decoded = ResourceProgramCodec.Decode(
            ResourceProgramCodec.Encode(program, TestContext.CurrentContext.CancellationToken),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(Check(decoded).UnknownReason, Is.EqualTo("UnprovedResourceProgress"));
    }

    [Test]
    public void RawTransportBudgetIsCheckedBeforeZeroSequencesCollapse()
    {
        const string zero =
            "{\"kind\":0,\"length\":null,\"rank\":null,\"allocation\":null,\"metadata\":null,\"repeatKind\":0,\"children\":[]}";
        var node = zero;
        for (int level = 0; level < 12; level++)
        {
            node =
                "{\"kind\":2,\"length\":null,\"rank\":null,\"allocation\":null,\"metadata\":null,\"repeatKind\":0,\"children\":["
                + node
                + ","
                + node
                + "]}";
        }
        var payload = Encoding.UTF8.GetBytes(
            "{\"version\":4,\"expressionModel\":1,\"costModel\":\"" + ResourceProgramCodec.CostModel + "\",\"program\":" + node + "}"
        );

        Assert.That(payload.Length, Is.LessThan(ResourceProgramCodec.MaximumPayloadBytes));

        Action decode = () => ResourceProgramCodec.Decode(payload, TestContext.CurrentContext.CancellationToken);

        Assert.Throws<InvalidDataException>(decode);
    }

    [Test]
    public void UnownedInputsDoNotYieldPartialNativeBounds()
    {
        var input = ResourceExpression.InputSize(new ResourceInput(0, ResourceInputKind.ArrayLength, "foreign", int.MaxValue));
        var result = Check(ResourceProgram.Sequence(ResourceProgram.Array(ResourceExpression.One), ResourceProgram.Array(input)));

        Assert.That(result.Verified, Is.False);
        Assert.That(result.Cost, Is.Null);
        Assert.That(result.UnknownReason, Does.Contain("ordinal"));
    }

    [Test]
    public void ProgramTransportHonorsCancellation()
    {
        var payload = ResourceProgramCodec.Encode(ResourceProgram.Zero, TestContext.CurrentContext.CancellationToken);
        Action encode = () => ResourceProgramCodec.Encode(ResourceProgram.Zero, new CancellationToken(true));
        Action decode = () => ResourceProgramCodec.Decode(payload, new CancellationToken(true));

        Assert.Throws<OperationCanceledException>(encode);
        Assert.Throws<OperationCanceledException>(decode);
    }

    [TestCase("witness", "")]
    [TestCase("catalog", " ")]
    [TestCase("assembly", "")]
    [TestCase("witness", "bad\nidentifier")]
    [TestCase("extra", "unknown")]
    public void MetadataTransportRejectsMalformedReferenceRecords(string field, string value)
    {
        ArgumentNullException.ThrowIfNull(field);
        ArgumentNullException.ThrowIfNull(value);

        var program = ResourceProgram.MetadataCall(new ResourceMetadataReference("reviewed", "digest", "assembly"));
        var payload = ResourceProgramCodec.Encode(program, TestContext.CurrentContext.CancellationToken);
        var root = JsonNode.Parse(payload)!.AsObject();
        root["program"]!["metadata"]![field] = value;
        Action decode = () =>
            ResourceProgramCodec.Decode(Encoding.UTF8.GetBytes(root.ToJsonString()), TestContext.CurrentContext.CancellationToken);

        Assert.Throws<InvalidDataException>(decode);
    }

    [Test]
    public void StructuredMetadataStillRequiresAnExplicitBindingAuthority()
    {
        var program = ResourceProgram.MetadataCall(new ResourceMetadataReference("reviewed", "digest", "assembly"));
        var decoded = ResourceProgramCodec.Decode(
            ResourceProgramCodec.Encode(program, TestContext.CurrentContext.CancellationToken),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(decoded.Metadata!.AssemblyIdentity, Is.EqualTo("assembly"));

        var result = Check(decoded);

        Assert.That(result.Verified, Is.False);
        Assert.That(result.Cost, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo("ResourceMetadataAssumptionsNotBound"));
    }

    [Test]
    public void ConditionalMetadataCannotSilentlyBecomeAnUnconditionalNativeProof()
    {
        var program = ResourceProgram.Sequence(ResourceProgram.Array(ResourceExpression.One), ResourceProgram.MetadataBoundary);
        var decoded = ResourceProgramCodec.Decode(
            ResourceProgramCodec.Encode(program, TestContext.CurrentContext.CancellationToken),
            TestContext.CurrentContext.CancellationToken
        );
        var result = Check(decoded);

        Assert.That(result.Verified, Is.False);
        Assert.That(result.Cost, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo("ResourceMetadataAssumptionsNotBound"));
    }

    [Test]
    public void ProgramConstructionEnforcesNodeAndDepthBudgets()
    {
        Action tooMany = () =>
        {
            var program = ResourceProgram.Array(ResourceExpression.One);
            for (int level = 0; level < 14; level++)
            {
                program = ResourceProgram.Sequence(program, program);
            }
        };
        Action tooDeep = () =>
        {
            var program = ResourceProgram.Zero;
            for (int level = 0; level < ResourceExpression.MaximumDepth + 1; level++)
            {
                program = ResourceProgram.Repeat(Rank(0, 0, 1, 1), ResourceRepeatKind.Loop, program);
            }
        };

        Assert.Throws<ResourceExpressionLimitException>(tooMany);
        Assert.Throws<ResourceExpressionLimitException>(tooDeep);
    }

    [TestCase(true)]
    [TestCase(false)]
    public void RankDomainsCannotWidenThePhysicalCounter(bool increasing)
    {
        var large = ResourceExpression.Literal(long.MaxValue);
        var rank = new ResourceLoopRank(
            increasing ? ResourceLoopKind.IncreasingAdd : ResourceLoopKind.DecreasingSubtract,
            increasing ? ResourceExpression.Zero : large,
            increasing ? large : ResourceExpression.Zero,
            1,
            32,
            true
        );
        var result = Check(ResourceProgram.Repeat(rank, ResourceRepeatKind.Loop, ResourceProgram.Zero));

        Assert.That(result.UnknownReason, Is.EqualTo("UnsupportedResourceRankDomain"));
        Assert.That(result.Cost, Is.Null);
    }

    [Test]
    public void DescendingUncheckedNarrowUpdatesCannotWrap()
    {
        var rank = new ResourceLoopRank(
            ResourceLoopKind.DecreasingSubtract,
            ResourceExpression.Literal(2),
            ResourceExpression.Zero,
            long.MaxValue,
            32,
            false
        );

        Assert.That(
            Check(ResourceProgram.Repeat(rank, ResourceRepeatKind.Loop, ResourceProgram.Zero)).UnknownReason,
            Is.EqualTo("ResourceCounterMayOverflow")
        );
    }

    [TestCase(0)]
    [TestCase(99)]
    public void RecurrenceKindsCannotBorrowAnUnrelatedProgressRule(int kind)
    {
        var repeat =
            kind == 0
                ? ResourceProgram.Repeat(Rank(0, 0, 4, 1), ResourceRepeatKind.TailRecurrence, ResourceProgram.Zero)
                : ResourceProgram.Repeat(Rank(2, 4, 0, 1), (ResourceRepeatKind)kind, ResourceProgram.Zero);

        Assert.That(Check(repeat).UnknownReason, Is.EqualTo("UnsupportedResourceRecurrence"));
    }

    [Test]
    public void CompositionBudgetStopsDeepSymbolicCostsBeforePublishingBounds()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateIntegerType(32, true);
        var builder = new IrProgramBuilder(factory);
        var block = builder.CreateBlock();
        builder.Return(block, factory.CreateOperation("return"));
        var owner = new CompilerTotalCallablePreparation(
            "owned",
            builder.Build(),
            [new(factory.CreateVariable("entry", type), factory.CreateVariable("current", type), factory.CreateVariable("old", type))],
            null,
            []
        );
        var input = ResourceExpression.InputSize(new ResourceInput(0, ResourceInputKind.NonNegativeScalar, "n", int.MaxValue));
        var rank = new ResourceLoopRank(ResourceLoopKind.IncreasingAdd, ResourceExpression.Zero, input, 1, 32, false);
        var program = ResourceProgram.Zero;
        for (int index = 0; index < 70; index++)
        {
            program = ResourceProgram.Repeat(rank, ResourceRepeatKind.Loop, program);
        }
        var result = NativeResourceProgramVerifier.Verify(program, "owned", owner, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.UnknownReason, Is.EqualTo("ResourceProofBudgetExceeded"));
        Assert.That(result.Cost, Is.Null);
    }

    [Test]
    public void UnknownDetachedProgramKindsCannotProducePartialCosts()
    {
        var constructor = typeof(ResourceProgram)
            .GetConstructors(System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)
            .Single();
        var program = (ResourceProgram)
            constructor.Invoke([
                (ResourceProgramKind)999,
                null,
                null,
                ResourceRepeatKind.Loop,
                System.Collections.Immutable.ImmutableArray<ResourceProgram>.Empty,
                null,
                null,
                null,
                null,
                null,
                null,
            ]);
        var result = Check(program);

        Assert.That(result.Verified, Is.False);
        Assert.That(result.Cost, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo("MalformedResourceProgram"));
    }
}
