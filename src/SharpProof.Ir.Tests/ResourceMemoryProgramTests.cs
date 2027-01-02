using NUnit.Framework;

namespace SharpProof.Ir.Test;

[TestFixture]
public sealed class ResourceMemoryProgramTests
{
    private static readonly ResourceRuntimeLayoutContext Layout = new("CoreCLR", "8.0.32", "x64", 8);

    [TestCase(false)]
    [TestCase(true)]
    public void NonFieldMembersAreRejectedByBothTheBuilderAndMemoryExtraction(bool isStatic)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var root = factory.CreateVariable("root", factory.ObjectType);
        var allocation = builder.Allocate(entry, factory.CreateOperation(), factory.ObjectType, root);
        var member = factory.GetOrCreateMember(
            factory.CreateIdentity(),
            factory.ObjectType,
            IrFieldSites.Prefix + "invalid",
            factory.ObjectType,
            isStatic,
            isStatic ? [] : [factory.IntegerType]
        );
        Action store = () =>
        {
            _ = builder.FieldStore(
                entry,
                factory.CreateOperation(),
                IrWriteRegion.Field,
                factory.Variable(root),
                member,
                factory.Null(factory.ObjectType)
            );
        };

        Assert.That(store, Throws.TypeOf<ArgumentException>());

        var seed = builder.Write(entry, factory.CreateOperation(), IrWriteRegion.Local);
        var returned = builder.Return(entry, factory.CreateOperation(), factory.Variable(root));
        var prefix = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(prefix.Bounds, Is.EqualTo(new ResourceMemoryBounds(24, 24, 0, 0, 24, 24)));

        var malformed = new IrWriteInstruction(
            seed.Id,
            seed.Operation,
            IrWriteRegion.Field,
            factory.Variable(root),
            member,
            factory.Null(factory.ObjectType)
        );
        var check = ExtractMemory(factory, [allocation, malformed, returned]);

        Assert.That(check.Bounds, Is.Null);
        Assert.That(check.UnknownReason, Is.EqualTo("MemoryFieldStoreUnsupported"));
    }

    [TestCase(false, "MemoryControlFlowUnsupported")]
    [TestCase(true, "MemoryInstructionUnsupported")]
    public void ExtractionRejectsIncompleteOrUnsupportedTailsAfterOwnedAllocation(bool unsupported, string reason)
    {
        ArgumentNullException.ThrowIfNull(reason);

        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var root = factory.CreateVariable("root", factory.ObjectType);
        List<IrInstruction> instructions = [builder.Allocate(entry, factory.CreateOperation(), factory.ObjectType, root)];
        if (unsupported)
        {
            instructions.Add(builder.Write(entry, factory.CreateOperation(), IrWriteRegion.Static));
        }
        var check = ExtractMemory(factory, instructions);

        Assert.That(check.Bounds, Is.Null);
        Assert.That(check.UnknownReason, Is.EqualTo(reason));
    }

    [Test]
    public void ExtractionEnforcesItsEventBudgetIndependentlyOfThePathCollector()
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var root = factory.CreateVariable("root", factory.ObjectType);
        var instructions = new List<IrInstruction>();
        for (var index = 0; index <= ResourceMemoryTrace.MaximumEvents; index++)
        {
            instructions.Add(builder.Allocate(entry, factory.CreateOperation(), factory.ObjectType, root));
        }
        var check = ExtractMemory(factory, instructions);

        Assert.That(check.Bounds, Is.Null);
        Assert.That(check.UnknownReason, Is.EqualTo("MemoryProgramBudgetExceeded"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ConstantArithmeticDoesNotBecomeABooleanGuardProof(bool multiply)
    {
        var factory = new IrFactory();
        var left = factory.CreateVariable("left", factory.IntegerType);
        var right = factory.CreateVariable("right", factory.IntegerType);
        var condition = factory.Binary(
            multiply ? IrBinaryOperator.Multiply : IrBinaryOperator.Add,
            factory.Variable(left),
            factory.Variable(right)
        );
        var constants = new Dictionary<IrVarId, IrTerm> { [left] = factory.Integer(1), [right] = factory.Integer(2) };
        var method = typeof(ResourceMemoryProgram).GetMethod(
            "TryConstantCondition",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
        );

        Assert.That(method, Is.Not.Null);

        object?[] arguments =
        [
            condition,
            constants,
            factory,
            new Dictionary<IrVarId, int>(),
            new Dictionary<(int Receiver, IrMemberId Field), int>(),
            new Dictionary<(int Receiver, IrMemberId Field), IrTerm>(),
            false,
            0,
            null,
        ];

        Assert.That(method!.Invoke(null, arguments), Is.False);
        Assert.That(arguments[6], Is.False);
    }

    private static ResourceMemoryCheck ExtractMemory(IrFactory factory, List<IrInstruction> instructions)
    {
        ArgumentNullException.ThrowIfNull(factory);
        ArgumentNullException.ThrowIfNull(instructions);
        var method = typeof(ResourceMemoryProgram).GetMethod(
            "Extract",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static
        );
        Assert.That(method, Is.Not.Null);
        return (ResourceMemoryCheck)method!.Invoke(null, [factory, instructions, Layout, TestContext.CurrentContext.CancellationToken])!;
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ForeignBlockInventoryReturnsUnknown(bool mismatchedProgramScope)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var root = factory.CreateVariable("root", factory.ObjectType);
        builder.Allocate(entry, factory.CreateOperation(), factory.ObjectType, root);
        builder.Return(entry, factory.CreateOperation(), factory.Variable(root));
        var owned = builder.Build();
        var other = new IrProgramBuilder(factory);
        var foreignEntry = other.CreateBlock();
        other.Return(foreignEntry, factory.CreateOperation());
        var foreign = other.Build();
        var malformed = new IrProgram(
            factory,
            mismatchedProgramScope ? foreign.Scope : owned.Scope,
            owned.Entry,
            [owned.GetBlock(entry), foreign.GetBlock(foreignEntry)]
        );
        var check = ResourceMemoryProgram.Evaluate(malformed, Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(check.Verified, Is.False);
        Assert.That(check.Bounds, Is.Null);
        Assert.That(check.UnknownReason, Is.EqualTo("MalformedMemoryControlFlow"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void InvalidBlockInventoryReturnsUnknownWithoutThrowing(bool nullBlock)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var root = factory.CreateVariable("root", factory.ObjectType);
        builder.Allocate(entry, factory.CreateOperation(), factory.ObjectType, root);
        builder.Return(entry, factory.CreateOperation(), factory.Variable(root));
        var owned = builder.Build();
        var block = owned.GetBlock(entry);
        var malformed = new IrProgram(factory, owned.Scope, owned.Entry, [block, nullBlock ? null! : block]);
        var check = ResourceMemoryProgram.Evaluate(malformed, Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(check.Verified, Is.False);
        Assert.That(check.Bounds, Is.Null);
        Assert.That(check.UnknownReason, Is.EqualTo("MalformedMemoryControlFlow"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void MissingOwnedBlocksDiscardPreviouslyCountedStorage(bool missingEntry)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var exit = builder.CreateBlock();
        var root = factory.CreateVariable("root", factory.ObjectType);
        builder.Allocate(entry, factory.CreateOperation(), factory.ObjectType, root);
        builder.Goto(entry, factory.CreateOperation(), exit);
        builder.Return(exit, factory.CreateOperation(), factory.Variable(root));
        var owned = builder.Build();
        var malformed = new IrProgram(factory, owned.Scope, owned.Entry, [owned.GetBlock(missingEntry ? exit : entry)]);
        var check = ResourceMemoryProgram.Evaluate(malformed, Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(check.Verified, Is.False);
        Assert.That(check.Bounds, Is.Null);
        Assert.That(check.UnknownReason, Is.EqualTo("MalformedMemoryControlFlow"));
    }

    [Test]
    public void OwnedCopyChainsPreservePeakStorageThroughTheirLastRead()
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var type = factory.GetOrCreateSequenceType(factory.IntegerType);
        var first = factory.CreateVariable("first", type);
        var alias = factory.CreateVariable("alias", type);
        var second = factory.CreateVariable("second", type);
        var final = factory.CreateVariable("final", type);
        builder.Allocate(entry, factory.CreateOperation(), type, first, factory.Integer(1));
        builder.Assign(entry, factory.CreateOperation(), alias, factory.Variable(first));
        builder.Allocate(entry, factory.CreateOperation(), type, second, factory.Integer(3));
        builder.Assign(entry, factory.CreateOperation(), final, factory.Variable(alias));
        builder.Return(entry, factory.CreateOperation());
        var check = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(check.Bounds, Is.EqualTo(new ResourceMemoryBounds(72, 72, 72, 72, 0, 0)));
    }

    [Test]
    public void UnownedCopyCannotSilentlyReplaceAnExistingOwnedRoot()
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var type = factory.GetOrCreateSequenceType(factory.IntegerType);
        var input = factory.CreateVariable("input", type);
        var current = factory.CreateVariable("current", type);
        var alias = factory.CreateVariable("alias", type);
        builder.Allocate(entry, factory.CreateOperation(), type, current, factory.Integer(1));
        builder.Assign(entry, factory.CreateOperation(), current, factory.Variable(input));
        builder.Assign(entry, factory.CreateOperation(), alias, factory.Variable(current));
        builder.Return(entry, factory.CreateOperation());
        var check = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(check.Bounds, Is.Null);
        Assert.That(check.UnknownReason, Is.EqualTo("UnownedMemoryReference"));
    }

    [TestCase(2, false)]
    [TestCase(2, true)]
    [TestCase(17, false)]
    [TestCase(17, true)]
    public void BorrowedCopyChainsRemainUnownedOnlyWhenTheirFinalAliasIsObserved(int length, bool observed)
    {
        if (length < 2 || length > 17)
        {
            throw new ArgumentOutOfRangeException(nameof(length));
        }
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var current = factory.CreateVariable("input", factory.ObjectType);
        for (var index = 0; index < length; index++)
        {
            var next = factory.CreateVariable(
                "copy" + index.ToString(System.Globalization.CultureInfo.InvariantCulture),
                factory.ObjectType
            );
            builder.Assign(entry, factory.CreateOperation(), next, factory.Variable(current));
            current = next;
        }
        builder.Return(entry, factory.CreateOperation(), observed ? factory.Variable(current) : null);
        var check = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);
        if (observed)
        {
            Assert.That(check.Bounds, Is.Null);
            Assert.That(check.UnknownReason, Is.EqualTo("UnownedMemoryReference"));
        }
        else
        {
            Assert.That(check.Bounds, Is.EqualTo(new ResourceMemoryBounds(0, 0, 0, 0, 0, 0)));
        }
    }

    [TestCase(false)]
    [TestCase(true)]
    public void BorrowedInputCopiesNeedOwnershipOnlyWhenObserved(bool observed)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var input = factory.CreateVariable("input", factory.ObjectType);
        var current = factory.CreateVariable("current", factory.ObjectType);
        var old = factory.CreateVariable("old", factory.ObjectType);
        builder.Assign(entry, factory.CreateOperation(), current, factory.Variable(input));
        builder.Assign(entry, factory.CreateOperation(), old, factory.Variable(input));
        builder.Return(entry, factory.CreateOperation(), observed ? factory.Variable(current) : null);
        var check = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);
        if (observed)
        {
            Assert.That(check.Bounds, Is.Null);
            Assert.That(check.UnknownReason, Is.EqualTo("UnownedMemoryReference"));
        }
        else
        {
            Assert.That(check.Bounds, Is.EqualTo(new ResourceMemoryBounds(0, 0, 0, 0, 0, 0)));
        }
    }

    [TestCase(0, false, false)]
    [TestCase(0, true, true)]
    [TestCase(1, false, true)]
    [TestCase(1, true, false)]
    [TestCase(2, false, true)]
    [TestCase(2, true, false)]
    [TestCase(3, false, true)]
    [TestCase(3, true, false)]
    [TestCase(4, false, false)]
    [TestCase(4, true, true)]
    [TestCase(5, false, false)]
    [TestCase(5, true, true)]
    public void StoredIntegerGuardFactsSelectOnlyTheObservedAllocationPath(int operation, bool negated, bool taken)
    {
        if (operation < 0 || operation > 5)
        {
            throw new ArgumentOutOfRangeException(nameof(operation));
        }
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var yes = builder.CreateBlock();
        var no = builder.CreateBlock();
        var left = factory.CreateVariable("left", factory.IntegerType);
        var right = factory.CreateVariable("right", factory.IntegerType);
        builder.Assign(entry, factory.CreateOperation(), left, factory.Integer(2));
        builder.Assign(entry, factory.CreateOperation(), right, factory.Integer(3));
        var operators = new[]
        {
            IrBinaryOperator.Equal,
            IrBinaryOperator.NotEqual,
            IrBinaryOperator.LessThan,
            IrBinaryOperator.LessThanOrEqual,
            IrBinaryOperator.GreaterThan,
            IrBinaryOperator.GreaterThanOrEqual,
        };
        var condition = factory.Binary(operators[operation], factory.Variable(left), factory.Variable(right));
        if (negated)
        {
            condition = factory.Unary(IrUnaryOperator.Not, condition);
        }
        builder.Branch(entry, factory.CreateOperation(), condition, yes, no);
        var type = factory.GetOrCreateSequenceType(factory.IntegerType);
        var array = factory.CreateVariable("array", type);
        builder.Allocate(yes, factory.CreateOperation(), type, array, factory.Integer(1));
        builder.Return(yes, factory.CreateOperation(), factory.Variable(array));
        builder.Allocate(no, factory.CreateOperation(), type, array, factory.Integer(3));
        builder.Return(no, factory.CreateOperation(), factory.Variable(array));
        var program = builder.Build();
        var token = TestContext.CurrentContext.CancellationToken;
        var check = ResourceMemoryProgram.Evaluate(program, Layout, token);
        var bytes = taken ? 32 : 40;

        Assert.That(check.Bounds, Is.EqualTo(new ResourceMemoryBounds(bytes, bytes, 0, 0, bytes, bytes)));
    }

    [TestCase(false, false)]
    [TestCase(true, true)]
    public void StoredBooleanEqualityFactsControlTheReturnedGraph(bool different, bool taken)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var yes = builder.CreateBlock();
        var no = builder.CreateBlock();
        var left = factory.CreateVariable("left", factory.BooleanType);
        var right = factory.CreateVariable("right", factory.BooleanType);
        builder.Assign(entry, factory.CreateOperation(), left, factory.Boolean(true));
        builder.Assign(entry, factory.CreateOperation(), right, factory.Boolean(false));
        builder.Branch(
            entry,
            factory.CreateOperation(),
            factory.Binary(different ? IrBinaryOperator.NotEqual : IrBinaryOperator.Equal, factory.Variable(left), factory.Variable(right)),
            yes,
            no
        );
        var type = factory.GetOrCreateSequenceType(factory.IntegerType);
        var array = factory.CreateVariable("array", type);
        builder.Allocate(yes, factory.CreateOperation(), type, array, factory.Integer(1));
        builder.Return(yes, factory.CreateOperation(), factory.Variable(array));
        builder.Allocate(no, factory.CreateOperation(), type, array, factory.Integer(3));
        builder.Return(no, factory.CreateOperation(), factory.Variable(array));
        var check = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);
        var bytes = taken ? 32 : 40;

        Assert.That(check.Bounds, Is.EqualTo(new ResourceMemoryBounds(bytes, bytes, 0, 0, bytes, bytes)));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void OversizedControlFlowAndInstructionStreamsReturnNoPartialMemoryBounds(bool blocks)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        if (blocks)
        {
            builder.Return(entry, factory.CreateOperation());
            for (var index = 0; index < ResourceMemoryTrace.MaximumEvents / 4; index++)
            {
                builder.Return(builder.CreateBlock(), factory.CreateOperation());
            }
        }
        else
        {
            var value = factory.CreateVariable("value", factory.IntegerType);
            for (var index = 0; index < ResourceMemoryTrace.MaximumEvents / 4; index++)
            {
                builder.Assign(entry, factory.CreateOperation(), value, factory.Integer(index));
            }
            builder.Return(entry, factory.CreateOperation());
        }
        var check = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(check.Bounds, Is.Null);
        Assert.That(check.UnknownReason, Is.EqualTo("MemoryProgramBudgetExceeded"));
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
    [TestCase(11)]
    [TestCase(12)]
    [TestCase(13)]
    [TestCase(14)]
    [TestCase(15)]
    [TestCase(16)]
    public void ClosureFramesRequireCompleteOrderedTypedCaptureInitialization(int mutation)
    {
        if (mutation < 0 || mutation > 16)
        {
            throw new ArgumentOutOfRangeException(nameof(mutation));
        }
        var factory = new IrFactory();
        var frameType = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Frame");
        if (mutation != 9)
        {
            factory.RegisterClosureFrameType(
                frameType,
                mutation is >= 10 and <= 12
                    ? [ResourceStorageKind.Reference, ResourceStorageKind.Reference]
                    : [ResourceStorageKind.Reference]
            );
        }
        var delegateType = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Callback");
        factory.RegisterDelegateReferenceType(delegateType);
        var owner = factory.CreateVariable("owner", factory.ObjectType);
        var frame = factory.CreateVariable("frame", frameType);
        var callback = factory.CreateVariable("callback", delegateType);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        builder.Allocate(entry, factory.CreateOperation(), factory.ObjectType, owner);
        builder.Allocate(
            entry,
            mutation == 1
                ? factory.CreateOperation()
                : factory.CreateOperation(mutation >= 13 ? IrClosureFrameSite.LocalDescription : IrClosureFrameSite.Description),
            frameType,
            frame
        );
        var frameReceiver = factory.Cast(factory.ObjectType, factory.Variable(frame));
        var fieldType = mutation == 4 ? factory.BooleanType : factory.ObjectType;
        var field = factory.GetOrCreateMember(
            factory.CreateIdentity(),
            factory.ObjectType,
            IrClosureFrameSite.FieldName(mutation is 3 or 11 ? 1 : 0),
            fieldType,
            false
        );
        IrTerm captured =
            mutation == 4 ? factory.Boolean(true)
            : mutation == 7 ? frameReceiver
            : mutation is 8 or 13 or 15 or 16 ? factory.Null(factory.ObjectType)
            : factory.Variable(owner);
        if (mutation != 2)
        {
            builder.FieldStore(
                entry,
                factory.CreateOperation(),
                IrWriteRegion.Field,
                mutation == 5 ? factory.Variable(owner) : frameReceiver,
                field,
                captured
            );
        }
        if (mutation == 6)
        {
            builder.FieldStore(entry, factory.CreateOperation(), IrWriteRegion.Field, frameReceiver, field, captured);
        }
        if (mutation >= 13)
        {
            var updateField =
                mutation == 15
                    ? factory.GetOrCreateMember(
                        factory.CreateIdentity(),
                        factory.ObjectType,
                        IrClosureFrameSite.FieldName(1),
                        factory.ObjectType,
                        false
                    )
                    : field;
            builder.FieldStore(
                entry,
                factory.CreateOperation(),
                IrWriteRegion.Field,
                frameReceiver,
                updateField,
                mutation == 14 ? factory.Null(factory.ObjectType)
                    : mutation == 16 ? frameReceiver
                    : factory.Variable(owner)
            );
        }
        if (mutation is 11 or 12)
        {
            var second = factory.GetOrCreateMember(
                factory.CreateIdentity(),
                factory.ObjectType,
                IrClosureFrameSite.FieldName(mutation == 11 ? 0 : 1),
                factory.ObjectType,
                false
            );
            builder.FieldStore(entry, factory.CreateOperation(), IrWriteRegion.Field, frameReceiver, second, factory.Variable(owner));
        }
        builder.Allocate(entry, factory.CreateOperation(IrDelegateCaptureSite.Description), delegateType, callback);
        var target = factory.GetOrCreateMember(
            factory.CreateIdentity(),
            factory.ObjectType,
            IrDelegateCaptureSite.TargetFieldName,
            factory.ObjectType,
            false
        );
        builder.FieldStore(
            entry,
            factory.CreateOperation(),
            IrWriteRegion.Field,
            factory.Cast(factory.ObjectType, factory.Variable(callback)),
            target,
            frameReceiver
        );
        builder.Return(entry, factory.CreateOperation(), factory.Variable(callback));
        var program = builder.Build();
        var check = ResourceMemoryProgram.Evaluate(program, Layout, TestContext.CurrentContext.CancellationToken);
        var replay = new ResourceMemoryReplay(program);
        var options = new IrProgramReplayOptions(static _ => null) { CompletedInstructionObserver = replay.Observe };
        var execution = new IrProgramInterpreter(factory).Execute(
            program,
            null,
            100,
            options,
            TestContext.CurrentContext.CancellationToken
        );
        var observed = replay.Complete(execution, Layout, TestContext.CurrentContext.CancellationToken);
        if (mutation is 0 or 8 or 12 or 13 or 14)
        {
            var expected =
                mutation is 8 or 14 ? new ResourceMemoryBounds(112, 112, 24, 24, 88, 88)
                : mutation == 12 ? new ResourceMemoryBounds(120, 120, 0, 0, 120, 120)
                : new ResourceMemoryBounds(112, 112, 0, 0, 112, 112);
            Assert.That(check.Bounds, Is.EqualTo(expected), check.UnknownReason);
            Assert.That(observed.Bounds, Is.EqualTo(expected), observed.UnknownReason);
        }
        else
        {
            var suffix =
                mutation == 9 ? "ObjectStorageUnavailable"
                : mutation is 6 or 7 or 15 or 16 ? "ClosureCaptureUnsupported"
                : "ClosureCaptureIncomplete";
            Assert.That(check.Bounds, Is.Null);
            Assert.That(check.UnknownReason, Is.EqualTo("Memory" + suffix));
            Assert.That(observed.Bounds, Is.Null);
            Assert.That(observed.UnknownReason, Is.EqualTo("MemoryReplay" + suffix));
        }
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(5)]
    [TestCase(6)]
    [TestCase(7)]
    public void InstanceDelegateCapturesAreMandatoryScopedOwnedAndImmutable(int mutation)
    {
        if (mutation < 0 || mutation > 7)
        {
            throw new ArgumentOutOfRangeException(nameof(mutation));
        }
        var factory = new IrFactory();
        var type = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Callback");
        if (mutation != 6)
        {
            factory.RegisterDelegateReferenceType(type);
        }
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var owner = factory.CreateVariable("owner", factory.ObjectType);
        var callback = factory.CreateVariable("callback", type);
        builder.Allocate(entry, factory.CreateOperation(), factory.ObjectType, owner);
        builder.Allocate(entry, factory.CreateOperation(IrDelegateCaptureSite.Description), type, callback);
        var field = factory.GetOrCreateMember(
            factory.CreateIdentity(),
            factory.ObjectType,
            mutation == 3 ? IrFieldSites.Prefix + "other" : IrDelegateCaptureSite.TargetFieldName,
            factory.ObjectType,
            false
        );
        var receiver = factory.Cast(factory.ObjectType, factory.Variable(callback));
        if (mutation != 1)
        {
            builder.FieldStore(
                entry,
                factory.CreateOperation(),
                IrWriteRegion.Field,
                mutation == 2 ? factory.Variable(owner) : receiver,
                field,
                mutation == 4 ? factory.Null(factory.ObjectType)
                    : mutation == 7 ? receiver
                    : factory.Variable(owner)
            );
        }
        if (mutation == 5)
        {
            builder.FieldStore(entry, factory.CreateOperation(), IrWriteRegion.Field, receiver, field, factory.Variable(owner));
        }
        builder.Return(entry, factory.CreateOperation(), factory.Variable(callback));
        var program = builder.Build();
        var check = ResourceMemoryProgram.Evaluate(program, Layout, TestContext.CurrentContext.CancellationToken);
        var replay = new ResourceMemoryReplay(program);
        var options = new IrProgramReplayOptions(static _ => null) { CompletedInstructionObserver = replay.Observe };
        var execution = new IrProgramInterpreter(factory).Execute(
            program,
            null,
            100,
            options,
            TestContext.CurrentContext.CancellationToken
        );
        var observed = replay.Complete(execution, Layout, TestContext.CurrentContext.CancellationToken);
        if (mutation == 0)
        {
            Assert.That(check.Bounds, Is.EqualTo(new ResourceMemoryBounds(88, 88, 0, 0, 88, 88)), check.UnknownReason);
            Assert.That(observed.Bounds, Is.EqualTo(check.Bounds), observed.UnknownReason);
        }
        else
        {
            var suffix =
                mutation == 6 ? "ObjectStorageUnavailable"
                : mutation is 4 or 5 or 7 ? "DelegateCaptureUnsupported"
                : "DelegateCaptureIncomplete";
            Assert.That(check.Bounds, Is.Null);
            Assert.That(check.UnknownReason, Is.EqualTo("Memory" + suffix));
            Assert.That(observed.Bounds, Is.Null);
            Assert.That(observed.UnknownReason, Is.EqualTo("MemoryReplay" + suffix));
        }
    }

    [TestCase(false, 0)]
    [TestCase(false, 1)]
    [TestCase(true, 0)]
    [TestCase(true, 1)]
    [TestCase(true, 2)]
    public void StaticDelegateLifetimesRequireBothCompilerBindingAndTypeEvidence(bool certified, int marker)
    {
        if (marker < 0 || marker > 2)
        {
            throw new ArgumentOutOfRangeException(nameof(marker));
        }
        var factory = new IrFactory();
        var type = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Callback");
        if (certified)
        {
            factory.RegisterDelegateReferenceType(type);
        }
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var target = factory.CreateVariable("callback", type);
        var site =
            marker == 0
                ? factory.CreateOperation()
                : factory.CreateOperation(
                    marker == 1 ? IrStaticDelegateAllocationSite.Description : IrStaticDelegateAllocationSite.Description + "Suffix"
                );
        builder.Allocate(entry, site, type, target);
        builder.Return(entry, factory.CreateOperation(), factory.Variable(target));
        var program = builder.Build();
        var check = ResourceMemoryProgram.Evaluate(program, Layout, TestContext.CurrentContext.CancellationToken);
        var replay = new ResourceMemoryReplay(program);
        var options = new IrProgramReplayOptions(static _ => null) { CompletedInstructionObserver = replay.Observe };
        var execution = new IrProgramInterpreter(factory).Execute(
            program,
            null,
            100,
            options,
            TestContext.CurrentContext.CancellationToken
        );
        var observed = replay.Complete(execution, Layout, TestContext.CurrentContext.CancellationToken);
        if (certified && marker == 1)
        {
            Assert.That(check.Bounds, Is.EqualTo(new ResourceMemoryBounds(64, 64, 0, 0, 64, 64)), check.UnknownReason);
            Assert.That(observed.Bounds, Is.EqualTo(check.Bounds), observed.UnknownReason);
        }
        else
        {
            Assert.That(check.Bounds, Is.Null);
            Assert.That(check.UnknownReason, Is.EqualTo("MemoryObjectStorageUnavailable"));
            Assert.That(observed.Bounds, Is.Null);
            Assert.That(observed.UnknownReason, Is.EqualTo("MemoryReplayObjectStorageUnavailable"));
        }
    }

    [Test]
    public void StaticDelegateAdmissionRequiresItsFactoryAndInstruction()
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var allocation = builder.Allocate(entry, factory.CreateOperation(), factory.ObjectType);

        Assert.Throws<ArgumentNullException>((Action)(() => IrStaticDelegateAllocationSite.Matches(null!, allocation)));
        Assert.Throws<ArgumentNullException>((Action)(() => IrStaticDelegateAllocationSite.Matches(factory, null!)));
    }

    [TestCase(false, 40)]
    [TestCase(true, 32)]
    public void UnsignedGuardConstantsDoNotPassThroughASignedIntermediary(bool maximum, int retained)
    {
        var factory = new IrFactory();
        var integer = factory.GetOrCreateIntegerType(64, signed: false);
        var value = factory.CreateVariable("value", integer);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var yes = builder.CreateBlock();
        var no = builder.CreateBlock();
        builder.Assign(entry, factory.CreateOperation(), value, factory.Integer(integer, maximum ? ulong.MaxValue : 0UL));
        builder.Branch(
            entry,
            factory.CreateOperation(),
            factory.Binary(IrBinaryOperator.GreaterThan, factory.Variable(value), factory.Cast(integer, factory.Integer(0))),
            yes,
            no
        );
        var array = factory.GetOrCreateSequenceType(factory.IntegerType);
        var result = factory.CreateVariable("result", array);
        builder.Allocate(yes, factory.CreateOperation(), array, result, factory.Integer(1));
        builder.Return(yes, factory.CreateOperation(), factory.Variable(result));
        builder.Allocate(no, factory.CreateOperation(), array, result, factory.Integer(3));
        builder.Return(no, factory.CreateOperation(), factory.Variable(result));
        var program = builder.Build();
        var check = ResourceMemoryProgram.Evaluate(program, Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(check.Verified, Is.True, check.UnknownReason);
        Assert.That(check.Bounds, Is.EqualTo(new ResourceMemoryBounds(retained, retained, 0, 0, retained, retained)));
    }

    [Test]
    public void TruncatingIntegerConversionsDoNotBecomeValuePreservingConstants()
    {
        var factory = new IrFactory();
        var small = factory.GetOrCreateIntegerType(8, signed: false);
        var wide = factory.CreateVariable("wide", factory.IntegerType);
        var count = factory.CreateVariable("count", small);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        builder.Assign(entry, factory.CreateOperation(), wide, factory.Integer(256));
        builder.Assign(entry, factory.CreateOperation(), count, factory.Cast(small, factory.Variable(wide)));
        var array = factory.GetOrCreateSequenceType(factory.IntegerType);
        var target = factory.CreateVariable("array", array);
        builder.Allocate(entry, factory.CreateOperation(), array, target, factory.Cast(factory.IntegerType, factory.Variable(count)));
        builder.Return(entry, factory.CreateOperation(), factory.Variable(target));
        var check = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(check.Bounds, Is.Null);
        Assert.That(check.UnknownReason, Is.Not.Null.And.Not.Empty);
    }

    [TestCase(0, 0)]
    [TestCase(1, 24)]
    [TestCase(3, 32)]
    [TestCase(6, 40)]
    public void StringLifetimesPreserveAliasesAndSharedEmptyStorage(int length, int bytes)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var text = factory.CreateVariable("text", factory.StringType);
        var saved = factory.CreateVariable("saved", factory.ObjectType);
        var empty = factory.CreateVariable("empty", factory.StringType);
        var fill = factory.Integer(factory.GetOrCreateIntegerType(16, signed: false), 'x');
        builder.Allocate(entry, factory.CreateOperation(), factory.StringType, text, factory.Integer(length), [fill]);
        builder.Assign(entry, factory.CreateOperation(), saved, factory.Cast(factory.ObjectType, factory.Variable(text)));
        builder.Allocate(entry, factory.CreateOperation(), factory.StringType, empty, factory.Integer(0), [fill]);
        builder.Assign(entry, factory.CreateOperation(), text, factory.String(string.Empty));
        builder.Return(entry, factory.CreateOperation(), factory.Variable(saved));
        var program = builder.Build();
        var result = ResourceMemoryProgram.Evaluate(program, Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Verified, Is.True, result.UnknownReason);
        Assert.That(result.Bounds, Is.EqualTo(new ResourceMemoryBounds(bytes, bytes, 0, 0, bytes, bytes)));

        var replay = new ResourceMemoryReplay(program);
        var options = new IrProgramReplayOptions(static _ => null) { CompletedInstructionObserver = replay.Observe };
        var execution = new IrProgramInterpreter(factory).Execute(
            program,
            null,
            1000,
            options,
            TestContext.CurrentContext.CancellationToken
        );
        var observed = replay.Complete(execution, Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(observed.Verified, Is.True, observed.UnknownReason);
        Assert.That(observed.Bounds, Is.EqualTo(result.Bounds));
    }

    [Test]
    public void StringContentEqualityCannotBeProvedFromDistinctAllocationIdentities()
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var yes = builder.CreateBlock();
        var no = builder.CreateBlock();
        var first = factory.CreateVariable("first", factory.StringType);
        var second = factory.CreateVariable("second", factory.StringType);
        var fill = factory.Integer(factory.GetOrCreateIntegerType(16, signed: false), 'x');
        builder.Allocate(entry, factory.CreateOperation(), factory.StringType, first, factory.Integer(1), [fill]);
        builder.Allocate(entry, factory.CreateOperation(), factory.StringType, second, factory.Integer(1), [fill]);
        builder.Branch(
            entry,
            factory.CreateOperation(),
            factory.Binary(IrBinaryOperator.Equal, factory.Variable(first), factory.Variable(second)),
            yes,
            no
        );
        builder.Return(yes, factory.CreateOperation(), factory.Variable(first));
        builder.Return(no, factory.CreateOperation(), factory.String(string.Empty));
        var result = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Bounds, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo("MemoryControlFlowUnsupported"));
    }

    [TestCase(0, 32, 0)]
    [TestCase(1, 40, 48)]
    public void EmptyIdentitySharingAndFreshStringReferenceGuardsKeepReadRootsLive(int length, int retained, int auxiliary)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var yes = builder.CreateBlock();
        var no = builder.CreateBlock();
        var first = factory.CreateVariable("first", factory.StringType);
        var second = factory.CreateVariable("second", factory.StringType);
        var array = factory.GetOrCreateSequenceType(factory.IntegerType);
        var comparison = factory.CreateVariable("comparison", factory.BooleanType);
        var result = factory.CreateVariable("result", array);
        var fill = factory.Integer(factory.GetOrCreateIntegerType(16, signed: false), 'x');
        builder.Allocate(entry, factory.CreateOperation(), factory.StringType, first, factory.Integer(length), [fill]);
        builder.Allocate(entry, factory.CreateOperation(), factory.StringType, second, factory.Integer(length), [fill]);
        builder.Assign(
            entry,
            factory.CreateOperation(),
            comparison,
            factory.Binary(
                IrBinaryOperator.Equal,
                factory.Cast(factory.ObjectType, factory.Variable(first)),
                factory.Cast(factory.ObjectType, factory.Variable(second))
            )
        );
        builder.Branch(entry, factory.CreateOperation(), factory.Variable(comparison), yes, no);
        builder.Allocate(yes, factory.CreateOperation(), array, result, factory.Integer(1));
        builder.Return(yes, factory.CreateOperation(), factory.Variable(result));
        builder.Allocate(no, factory.CreateOperation(), array, result, factory.Integer(3));
        builder.Return(no, factory.CreateOperation(), factory.Variable(result));
        var program = builder.Build();
        var bounds = ResourceMemoryProgram.Evaluate(program, Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(bounds.Verified, Is.True, bounds.UnknownReason);
        Assert.That(bounds.Bounds!.Value.RetainedUpper, Is.EqualTo(new System.Numerics.BigInteger(retained)));
        Assert.That(bounds.Bounds.Value.PeakAuxiliaryUpper, Is.EqualTo(new System.Numerics.BigInteger(auxiliary)));

        var replay = new ResourceMemoryReplay(program);
        var options = new IrProgramReplayOptions(static _ => null) { CompletedInstructionObserver = replay.Observe };
        var execution = new IrProgramInterpreter(factory).Execute(
            program,
            null,
            1000,
            options,
            TestContext.CurrentContext.CancellationToken
        );
        var observed = replay.Complete(execution, Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(observed.Verified, Is.True, observed.UnknownReason);
        Assert.That(observed.Bounds, Is.EqualTo(bounds.Bounds));
    }

    [TestCase(0, 24)]
    [TestCase(1, 32)]
    [TestCase(3, 40)]
    public void TypedArrayReturnDerivesRetainedStorageWithoutProducerSizes(int length, int bytes)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var type = factory.GetOrCreateSequenceType(factory.IntegerType);
        var array = factory.CreateVariable("array", type);
        builder.Allocate(entry, factory.CreateOperation(), type, array, factory.Integer(length));
        builder.Return(entry, factory.CreateOperation(), factory.Variable(array));
        var result = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Bounds, Is.EqualTo(new ResourceMemoryBounds(bytes, bytes, 0, 0, bytes, bytes)));
    }

    [TestCase(false, 40)]
    [TestCase(true, 72)]
    public void LastUseRootsDistinguishDeadStorageFromLiveAliases(bool preserveAlias, int peak)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var type = factory.GetOrCreateSequenceType(factory.IntegerType);
        var first = factory.CreateVariable("first", type);
        var second = factory.CreateVariable("second", type);
        var alias = factory.CreateVariable("alias", type);
        builder.Allocate(entry, factory.CreateOperation(), type, first, factory.Integer(1));
        builder.Allocate(entry, factory.CreateOperation(), type, second, factory.Integer(3));
        if (preserveAlias)
        {
            builder.Assign(entry, factory.CreateOperation(), alias, factory.Variable(first));
        }
        builder.Return(entry, factory.CreateOperation());
        var result = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Bounds, Is.EqualTo(new ResourceMemoryBounds(72, 72, peak, peak, 0, 0)));
    }

    [Test]
    public void ReturnedAliasOwnsTheOriginalAllocationAcrossBlocks()
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var exit = builder.CreateBlock();
        var type = factory.GetOrCreateSequenceType(factory.BooleanType);
        var array = factory.CreateVariable("array", type);
        var alias = factory.CreateVariable("alias", type);
        builder.Allocate(entry, factory.CreateOperation(), type, array, factory.Integer(9));
        builder.Assign(entry, factory.CreateOperation(), alias, factory.Variable(array));
        builder.Goto(entry, factory.CreateOperation(), exit);
        builder.Return(exit, factory.CreateOperation(), factory.Variable(alias));
        var result = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Bounds, Is.EqualTo(new ResourceMemoryBounds(40, 40, 0, 0, 40, 40)));
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(5)]
    public void UnsupportedEffectsAndUnownedReferencesReturnUnknown(int kind)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var type = factory.GetOrCreateSequenceType(factory.IntegerType);
        var array = factory.CreateVariable("input", type);
        switch (kind)
        {
            case 0:
                builder.Return(entry, factory.CreateOperation(), factory.Variable(array));
                break;
            case 1:
                builder.Goto(entry, factory.CreateOperation(), entry);
                break;
            case 2:
                builder.Assume(entry, factory.CreateOperation(), factory.Boolean(false));
                builder.Return(entry, factory.CreateOperation());
                break;
            case 5:
                builder.Allocate(entry, factory.CreateOperation(), factory.ObjectType);
                builder.Return(entry, factory.CreateOperation());
                break;
            default:
                builder.Allocate(
                    entry,
                    factory.CreateOperation(),
                    type,
                    array,
                    kind == 3 ? factory.Integer(-1) : factory.Variable(factory.CreateVariable("n", factory.IntegerType))
                );
                builder.Return(entry, factory.CreateOperation());
                break;
        }
        var result = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Verified, Is.False);
        Assert.That(result.Bounds, Is.Null);
        Assert.That(result.UnknownReason, Is.Not.Null.And.Not.Empty);
    }

    [TestCase(0, -1, 0, false)]
    [TestCase(1, -1, 0, true)]
    [TestCase(2, -1, 0, true)]
    [TestCase(3, 0, 0, true)]
    [TestCase(4, int.MinValue, int.MaxValue, false)]
    [TestCase(5, int.MaxValue, int.MinValue, true)]
    public void OnlyProvenConstantGuardEdgesContributeStorage(int operation, int left, int right, bool taken)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var yes = builder.CreateBlock();
        var no = builder.CreateBlock();
        if (operation < 0 || operation > 5)
        {
            throw new ArgumentOutOfRangeException(nameof(operation));
        }
        var operators = new[]
        {
            IrBinaryOperator.Equal,
            IrBinaryOperator.NotEqual,
            IrBinaryOperator.LessThan,
            IrBinaryOperator.LessThanOrEqual,
            IrBinaryOperator.GreaterThan,
            IrBinaryOperator.GreaterThanOrEqual,
        };
        builder.Branch(
            entry,
            factory.CreateOperation(),
            factory.Binary(operators[operation], factory.Integer(left), factory.Integer(right)),
            yes,
            no
        );
        var type = factory.GetOrCreateSequenceType(factory.IntegerType);
        var array = factory.CreateVariable("array", type);
        builder.Allocate(yes, factory.CreateOperation(), type, array, factory.Integer(1));
        builder.Return(yes, factory.CreateOperation(), factory.Variable(array));
        builder.Allocate(no, factory.CreateOperation(), type, array, factory.Integer(3));
        builder.Return(no, factory.CreateOperation(), factory.Variable(array));
        var result = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);
        var bytes = taken ? 32 : 40;

        Assert.That(result.Bounds, Is.EqualTo(new ResourceMemoryBounds(bytes, bytes, 0, 0, bytes, bytes)));
    }

    [TestCase(false, 32)]
    [TestCase(true, 40)]
    public void CopiedConstantsAndReassignmentsDetermineGuards(bool overwrite, int bytes)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var yes = builder.CreateBlock();
        var no = builder.CreateBlock();
        var dimension = factory.CreateVariable("dimension", factory.IntegerType);
        var copy = factory.CreateVariable("copy", factory.IntegerType);
        builder.Assign(entry, factory.CreateOperation(), dimension, factory.Integer(1));
        if (overwrite)
        {
            builder.Assign(entry, factory.CreateOperation(), dimension, factory.Integer(3));
        }
        builder.Assign(entry, factory.CreateOperation(), copy, factory.Variable(dimension));
        builder.Branch(
            entry,
            factory.CreateOperation(),
            factory.Binary(IrBinaryOperator.LessThan, factory.Variable(copy), factory.Integer(2)),
            yes,
            no
        );
        var type = factory.GetOrCreateSequenceType(factory.IntegerType);
        var array = factory.CreateVariable("array", type);
        builder.Allocate(yes, factory.CreateOperation(), type, array, factory.Variable(copy));
        builder.Return(yes, factory.CreateOperation(), factory.Variable(array));
        builder.Allocate(no, factory.CreateOperation(), type, array, factory.Variable(copy));
        builder.Return(no, factory.CreateOperation(), factory.Variable(array));
        var result = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Bounds, Is.EqualTo(new ResourceMemoryBounds(bytes, bytes, 0, 0, bytes, bytes)));
    }

    [Test]
    public void HavocCannotReuseAnEarlierConstantGuard()
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var yes = builder.CreateBlock();
        var no = builder.CreateBlock();
        var condition = factory.CreateVariable("condition", factory.BooleanType);
        builder.Assign(entry, factory.CreateOperation(), condition, factory.Boolean(true));
        builder.Havoc(entry, factory.CreateOperation(), IrHavocKind.Variables, condition);
        builder.Branch(entry, factory.CreateOperation(), factory.Variable(condition), yes, no);
        builder.Return(yes, factory.CreateOperation());
        builder.Return(no, factory.CreateOperation());
        var result = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Bounds, Is.Null);
    }

    [Test]
    public void InputDependentGuardDoesNotSelectASampledPath()
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var yes = builder.CreateBlock();
        var no = builder.CreateBlock();
        builder.Branch(entry, factory.CreateOperation(), factory.Variable(factory.CreateVariable("input", factory.BooleanType)), yes, no);
        builder.Return(yes, factory.CreateOperation());
        builder.Return(no, factory.CreateOperation());
        var result = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Bounds, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo("MemoryControlFlowUnsupported"));
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    public void IncompatibleLayoutCannotSupplyNumbers(int allocationKind)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var type =
            allocationKind == 1 ? factory.ObjectType
            : allocationKind == 2 ? factory.StringType
            : factory.GetOrCreateSequenceType(factory.IntegerType);
        builder.Allocate(
            entry,
            factory.CreateOperation(),
            type,
            factory.CreateVariable("value", type),
            allocationKind == 1 ? null : factory.Integer(1),
            allocationKind == 2 ? [factory.Integer(factory.GetOrCreateIntegerType(16, signed: false), 65)] : []
        );
        builder.Return(entry, factory.CreateOperation());
        var result = ResourceMemoryProgram.Evaluate(
            builder.Build(),
            new("CoreCLR", "8.0.32", "arm64", 8),
            TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Bounds, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo("IncompatibleResourceRuntimeLayout"));
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    public void MalformedStringAllocationsCannotPublishPartialStorage(int mutation)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var target = factory.CreateVariable("text", factory.StringType);
        var length =
            mutation == 1 ? factory.Integer(-1)
            : mutation == 2 ? factory.Integer(factory.GetOrCreateIntegerType(64, signed: true), (long)int.MaxValue + 1)
            : factory.Integer(1);
        var fill = factory.Integer(factory.GetOrCreateIntegerType(16, signed: false), 65);
        if (mutation != 1)
        {
            Action malformed = () =>
            {
                builder.Allocate(
                    entry,
                    factory.CreateOperation(),
                    factory.StringType,
                    mutation == 0 ? null : target,
                    length,
                    mutation == 3 ? []
                        : mutation == 4 ? [factory.Boolean(true)]
                        : [fill]
                );
            };
            Assert.Throws<ArgumentException>(malformed);
            return;
        }
        builder.Allocate(entry, factory.CreateOperation(), factory.StringType, mutation == 0 ? null : target, length, [fill]);
        builder.Return(entry, factory.CreateOperation());
        var result = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Bounds, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo("MemoryStringAllocationUnsupported"));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void OversizedAndReferenceElementArraysDoNotReceivePrimitiveStorageBounds(bool oversized)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var type = factory.GetOrCreateSequenceType(oversized ? factory.IntegerType : factory.ObjectType);
        var target = factory.CreateVariable("array", type);
        if (oversized)
        {
            Action allocation = () =>
            {
                builder.Allocate(
                    entry,
                    factory.CreateOperation(),
                    type,
                    target,
                    factory.Integer(factory.GetOrCreateIntegerType(64, signed: true), (long)int.MaxValue + 1)
                );
            };
            Assert.Throws<ArgumentException>(allocation);
            return;
        }
        builder.Allocate(entry, factory.CreateOperation(), type, target, factory.Integer(1));
        builder.Return(entry, factory.CreateOperation());
        var result = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Bounds, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo("MemoryAllocationUnsupported"));
    }

    [TestCase("add")]
    [TestCase("sub")]
    [TestCase("mul")]
    [TestCase("div")]
    [TestCase("negate")]
    [TestCase("shift-or")]
    public void ConstantArithmeticAndNegationFoldForAllocationLengthsAndGuards(string operation)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var a = factory.CreateVariable("a", factory.IntegerType);
        var b = factory.CreateVariable("b", factory.IntegerType);
        var three = factory.CreateVariable("three", factory.IntegerType);
        var n = factory.CreateVariable("n", factory.IntegerType);
        IrTerm lengthTerm = operation switch
        {
            "add" => factory.Binary(IrBinaryOperator.Add, factory.Variable(a), factory.Variable(b)),
            "sub" => factory.Binary(IrBinaryOperator.Subtract, factory.Integer(5), factory.Variable(b)),
            "mul" => factory.Binary(IrBinaryOperator.Multiply, factory.Variable(a), factory.Variable(three)),
            "div" => factory.Binary(IrBinaryOperator.Divide, factory.Integer(6), factory.Variable(b)),
            "negate" => factory.Unary(IrUnaryOperator.Negate, factory.Unary(IrUnaryOperator.Negate, factory.Variable(three))),
            "shift-or" => factory.Binary(
                IrBinaryOperator.BitwiseOr,
                factory.Binary(IrBinaryOperator.ShiftLeft, factory.Variable(a), factory.Variable(a)),
                factory.Variable(a)
            ),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        builder.Assign(entry, factory.CreateOperation(), a, factory.Integer(1));
        builder.Assign(entry, factory.CreateOperation(), b, factory.Integer(2));
        builder.Assign(entry, factory.CreateOperation(), three, factory.Integer(3));
        builder.Assign(entry, factory.CreateOperation(), n, lengthTerm);
        var array = factory.GetOrCreateSequenceType(factory.IntegerType);
        var output = factory.CreateVariable("output", array);
        builder.Allocate(entry, factory.CreateOperation(), array, output, factory.Variable(n));
        builder.Return(entry, factory.CreateOperation(), factory.Variable(output));
        var program = builder.Build();
        var token = TestContext.CurrentContext.CancellationToken;
        var result = ResourceMemoryProgram.Evaluate(program, Layout, token);

        Assert.That(result.Verified, Is.True, result.UnknownReason);
        Assert.That(result.Bounds, Is.EqualTo(new ResourceMemoryBounds(40, 40, 0, 0, 40, 40)));

        var replay = new ResourceMemoryReplay(program);
        var options = new IrProgramReplayOptions(static _ => null) { CompletedInstructionObserver = replay.Observe };
        var execution = new IrProgramInterpreter(factory).Execute(program, null, 1000, options, token);
        Assert.That(replay.Complete(execution, Layout, token).Bounds, Is.EqualTo(result.Bounds));
    }

    [TestCase("div-zero")]
    [TestCase("rem-zero")]
    [TestCase("byte-shift")]
    [TestCase("unknown-add")]
    [TestCase("unknown-negate")]
    public void DivisionByZeroUnsupportedShiftAndUnknownArithmeticStayUnresolved(string operation)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var input = factory.CreateVariable("input", factory.IntegerType);
        var zero = factory.CreateVariable("zero", factory.IntegerType);
        var small = factory.GetOrCreateIntegerType(8, signed: false);
        var byteVal = factory.CreateVariable("byteVal", small);
        var target = operation == "byte-shift"
            ? factory.CreateVariable("target", small)
            : factory.CreateVariable("target", factory.IntegerType);
        IrTerm expr = operation switch
        {
            "div-zero" => factory.Binary(IrBinaryOperator.Divide, factory.Integer(6), factory.Variable(zero)),
            "rem-zero" => factory.Binary(IrBinaryOperator.Remainder, factory.Integer(6), factory.Variable(zero)),
            "byte-shift" => factory.Binary(IrBinaryOperator.ShiftLeft, factory.Variable(byteVal), factory.Integer(small, 1)),
            "unknown-add" => factory.Binary(IrBinaryOperator.Add, factory.Variable(input), factory.Integer(1)),
            "unknown-negate" => factory.Unary(IrUnaryOperator.Negate, factory.Variable(input)),
            _ => throw new ArgumentOutOfRangeException(nameof(operation))
        };
        if (operation is "div-zero" or "rem-zero")
        {
            builder.Assign(entry, factory.CreateOperation(), zero, factory.Integer(0));
        }
        if (operation == "byte-shift")
        {
            builder.Assign(entry, factory.CreateOperation(), byteVal, factory.Integer(small, 1));
        }
        builder.Assign(entry, factory.CreateOperation(), target, expr);
        builder.Return(entry, factory.CreateOperation());
        var result = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Verified, Is.False);
        Assert.That(result.Bounds, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo("MemoryScalarEffectUnsupported"));
    }

    [TestCase("false-and-unknown", 40)]
    [TestCase("true-or-unknown", 32)]
    [TestCase("true-and-not-false", 32)]
    [TestCase("false-or-arith-true", 32)]
    [TestCase("true-and-arith-false", 40)]
    [TestCase("true-and-unknown", null)]
    [TestCase("false-or-unknown", null)]
    public void ShortCircuitAndCompoundBooleanGuardsPreserveSoundness(string shape, int? expectedRetained)
    {
        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var yes = builder.CreateBlock();
        var no = builder.CreateBlock();
        var unknown = factory.CreateVariable("unknown", factory.BooleanType);
        var t = factory.CreateVariable("t", factory.BooleanType);
        var f = factory.CreateVariable("f", factory.BooleanType);
        var two = factory.CreateVariable("two", factory.IntegerType);
        builder.Assign(entry, factory.CreateOperation(), t, factory.Boolean(true));
        builder.Assign(entry, factory.CreateOperation(), f, factory.Boolean(false));
        builder.Assign(entry, factory.CreateOperation(), two, factory.Integer(2));
        var twoPlusOne = factory.Binary(IrBinaryOperator.Add, factory.Variable(two), factory.Integer(1));
        IrTerm condition = shape switch
        {
            "false-and-unknown" => factory.Binary(IrBinaryOperator.AndAlso, factory.Variable(f), factory.Variable(unknown)),
            "true-or-unknown" => factory.Binary(IrBinaryOperator.OrElse, factory.Variable(t), factory.Variable(unknown)),
            "true-and-not-false" => factory.Binary(IrBinaryOperator.AndAlso, factory.Variable(t), factory.Unary(IrUnaryOperator.Not, factory.Variable(f))),
            "false-or-arith-true" => factory.Binary(IrBinaryOperator.OrElse, factory.Variable(f), factory.Binary(IrBinaryOperator.Equal, twoPlusOne, factory.Integer(3))),
            "true-and-arith-false" => factory.Binary(IrBinaryOperator.AndAlso, factory.Variable(t), factory.Binary(IrBinaryOperator.Equal, twoPlusOne, factory.Integer(4))),
            "true-and-unknown" => factory.Binary(IrBinaryOperator.AndAlso, factory.Variable(t), factory.Variable(unknown)),
            "false-or-unknown" => factory.Binary(IrBinaryOperator.OrElse, factory.Variable(f), factory.Variable(unknown)),
            _ => throw new ArgumentOutOfRangeException(nameof(shape))
        };
        builder.Branch(entry, factory.CreateOperation(), condition, yes, no);
        var array = factory.GetOrCreateSequenceType(factory.IntegerType);
        var output = factory.CreateVariable("output", array);
        builder.Allocate(yes, factory.CreateOperation(), array, output, factory.Integer(1));
        builder.Return(yes, factory.CreateOperation(), factory.Variable(output));
        builder.Allocate(no, factory.CreateOperation(), array, output, factory.Integer(3));
        builder.Return(no, factory.CreateOperation(), factory.Variable(output));
        var result = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        if (expectedRetained is null)
        {
            Assert.That(result.Verified, Is.False);
            Assert.That(result.Bounds, Is.Null);
            Assert.That(result.UnknownReason, Is.EqualTo("MemoryControlFlowUnsupported"));
            return;
        }

        Assert.That(result.Verified, Is.True, result.UnknownReason);
        Assert.That(result.Bounds, Is.EqualTo(new ResourceMemoryBounds(expectedRetained.Value, expectedRetained.Value, 0, 0, expectedRetained.Value, expectedRetained.Value)));
    }
}
