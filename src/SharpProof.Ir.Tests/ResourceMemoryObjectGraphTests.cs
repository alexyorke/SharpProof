using System.Collections.Immutable;
using NUnit.Framework;

namespace SharpProof.Ir.Test;

[TestFixture]
public sealed class ResourceMemoryObjectGraphTests
{
    private static readonly ResourceRuntimeLayoutContext Layout = new("CoreCLR", "8.0.32", "x64", 8);

    [TestCase(false, 56)]
    [TestCase(true, 64)]
    public void OwnedFieldGraphsCountSharedArraysOnce(bool shared, int bytes)
    {
        var factory = new IrFactory();
        var node = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Node");
        factory.RegisterClosedClassReferenceType(node, null);
        factory.RegisterObjectStorageType(
            node,
            shared ? [ResourceStorageKind.Reference, ResourceStorageKind.Reference] : [ResourceStorageKind.Reference]
        );
        var array = factory.GetOrCreateSequenceType(factory.IntegerType);
        var first = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType, IrFieldSites.Prefix + "first", array, false);
        var second = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType, IrFieldSites.Prefix + "second", array, false);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var root = factory.CreateVariable("root", node);
        var child = factory.CreateVariable("child", array);
        builder.Allocate(entry, factory.CreateOperation(), node, root);
        builder.Allocate(entry, factory.CreateOperation(), array, child, factory.Integer(1));
        builder.FieldStore(
            entry,
            factory.CreateOperation(),
            IrWriteRegion.Field,
            factory.Cast(factory.ObjectType, factory.Variable(root)),
            first,
            factory.Variable(child)
        );
        if (shared)
        {
            builder.FieldStore(
                entry,
                factory.CreateOperation(),
                IrWriteRegion.Field,
                factory.Cast(factory.ObjectType, factory.Variable(root)),
                second,
                factory.Variable(child)
            );
        }
        builder.Return(entry, factory.CreateOperation(), factory.Variable(root));
        var program = builder.Build();
        var result = ResourceMemoryProgram.Evaluate(program, Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(Observed(program).Bounds, Is.EqualTo(result.Bounds));
        Assert.That(result.Verified, Is.True, result.UnknownReason);
        Assert.That(result.Bounds, Is.EqualTo(new ResourceMemoryBounds(bytes, bytes, 0, 0, bytes, bytes)));
    }

    [Test]
    public void ObjectCyclesRemainFiniteAndFieldOverwriteReleasesOldChildren()
    {
        var factory = new IrFactory();
        var node = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Node");
        factory.RegisterClosedClassReferenceType(node, null);
        factory.RegisterObjectStorageType(node, [ResourceStorageKind.Reference, ResourceStorageKind.Reference]);
        var array = factory.GetOrCreateSequenceType(factory.IntegerType);
        var next = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType, IrFieldSites.Prefix + "next", node, false);
        var data = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType, IrFieldSites.Prefix + "data", array, false);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var root = factory.CreateVariable("root", node);
        var child = factory.CreateVariable("child", array);
        builder.Allocate(entry, factory.CreateOperation(), node, root);
        var receiver = factory.Cast(factory.ObjectType, factory.Variable(root));
        builder.FieldStore(entry, factory.CreateOperation(), IrWriteRegion.Field, receiver, next, factory.Variable(root));
        builder.Allocate(entry, factory.CreateOperation(), array, child, factory.Integer(1));
        builder.FieldStore(entry, factory.CreateOperation(), IrWriteRegion.Field, receiver, data, factory.Variable(child));
        builder.Allocate(entry, factory.CreateOperation(), array, child, factory.Integer(3));
        builder.FieldStore(entry, factory.CreateOperation(), IrWriteRegion.Field, receiver, data, factory.Variable(child));
        builder.Return(entry, factory.CreateOperation(), factory.Variable(root));
        var program = builder.Build();
        var result = ResourceMemoryProgram.Evaluate(program, Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(Observed(program).Bounds, Is.EqualTo(result.Bounds));
        Assert.That(result.Bounds, Is.EqualTo(new ResourceMemoryBounds(104, 104, 32, 32, 72, 72)));
    }

    [Test]
    public void ReadFieldAliasSurvivesAnOverwriteAndKeepsItsIdentity()
    {
        var factory = new IrFactory();
        var node = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Node");
        factory.RegisterClosedClassReferenceType(node, null);
        factory.RegisterObjectStorageType(node, [ResourceStorageKind.Reference]);
        var array = factory.GetOrCreateSequenceType(factory.IntegerType);
        var field = factory.GetOrCreateMember(factory.CreateIdentity(), factory.ObjectType, IrFieldSites.Prefix + "data", array, false);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var root = factory.CreateVariable("root", node);
        var child = factory.CreateVariable("child", array);
        var saved = factory.CreateVariable("saved", array);
        var receiver = factory.Cast(factory.ObjectType, factory.Variable(root));
        builder.Allocate(entry, factory.CreateOperation(), node, root);
        builder.Allocate(entry, factory.CreateOperation(), array, child, factory.Integer(1));
        builder.FieldStore(entry, factory.CreateOperation(), IrWriteRegion.Field, receiver, field, factory.Variable(child));
        builder.Assign(entry, factory.CreateOperation(), saved, factory.PureOpaque(field, receiver));
        builder.Allocate(entry, factory.CreateOperation(), array, child, factory.Integer(3));
        builder.FieldStore(entry, factory.CreateOperation(), IrWriteRegion.Field, receiver, field, factory.Variable(child));
        builder.Return(entry, factory.CreateOperation(), factory.Variable(saved));
        var program = builder.Build();
        var result = ResourceMemoryProgram.Evaluate(program, Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Verified, Is.True, result.UnknownReason);
        Assert.That(result.Bounds, Is.EqualTo(new ResourceMemoryBounds(96, 96, 64, 64, 32, 32)));
        Assert.That(Observed(program).Bounds, Is.EqualTo(result.Bounds));
    }

    [Test]
    public void CompleteStorageIsImmutableAndRequiresADirectClass()
    {
        var factory = new IrFactory();
        var node = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Node");

        Assert.Throws<ArgumentException>((Action)(() => factory.RegisterObjectStorageType(node, [])));
        factory.RegisterClosedClassReferenceType(node, null);
        factory.RegisterObjectStorageType(node, [ResourceStorageKind.Word32, ResourceStorageKind.Reference]);

        Assert.That(factory.TryGetObjectStorageType(node, out var fields), Is.True);
        Assert.That(fields, Is.EqualTo(ImmutableArray.Create(ResourceStorageKind.Word32, ResourceStorageKind.Reference)));
        Assert.Throws<ArgumentException>((Action)(() => factory.RegisterObjectStorageType(node, [])));
        Assert.Throws<ArgumentException>((Action)(() => factory.RegisterObjectStorageType(factory.ObjectType, [])));
        Assert.Throws<ArgumentException>((Action)(() => factory.RegisterObjectStorageType(node, default)));
    }

    [TestCase("interface")]
    [TestCase("sequence-interface")]
    [TestCase("roundtrip-node")]
    [TestCase("roundtrip-empty-string")]
    [TestCase("base-class")]
    [TestCase("base-interface")]
    [TestCase("null-cast")]
    public void OwnedReferenceCastsPreserveIdentityAcrossHierarchyAndViews(string shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        var factory = new IrFactory();
        var iface = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "IMarker");
        var baseIface = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "IBaseMarker");
        factory.RegisterInterfaceReferenceType(iface);
        factory.RegisterInterfaceReferenceType(baseIface);
        var baseNode = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Base");
        factory.RegisterClosedClassReferenceType(baseNode, null);
        factory.RegisterImplementedReferenceInterface(baseNode, baseIface);
        var node = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Node");
        factory.RegisterClosedClassReferenceType(node, null);
        factory.RegisterImplementedReferenceInterface(node, iface);
        factory.RegisterObjectStorageType(node, [ResourceStorageKind.Reference]);
        var derived = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Derived");
        factory.RegisterClosedClassReferenceType(derived, baseNode);
        var array = factory.GetOrCreateSequenceType(factory.IntegerType);
        factory.RegisterRuntimeType(array);
        factory.RegisterRuntimeConversion(array, iface, converts: true);

        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        if (shape is "base-class" or "base-interface")
        {
            var target = shape == "base-class" ? baseNode : baseIface;
            var value = factory.CreateVariable("value", derived);
            var dictionary = new Dictionary<IrVarId, int> { [value] = 1 };
            var types = new Dictionary<int, IrTypeId> { [1] = derived };
            var admitted = ResourceMemoryProgram.TryReference(
                factory.Cast(target, factory.Variable(value)),
                factory,
                dictionary,
                out var identity,
                runtimeTypes: types
            );
            Assert.That(admitted, Is.True);
            Assert.That(identity, Is.EqualTo(1));
            return;
        }
        if (shape == "interface")
        {
            var root = factory.CreateVariable("root", node);
            var alias = factory.CreateVariable("alias", iface);
            var other = factory.CreateVariable("other", iface);
            var yes = builder.CreateBlock();
            var no = builder.CreateBlock();
            builder.Allocate(entry, factory.CreateOperation(), node, root);
            builder.Assign(entry, factory.CreateOperation(), alias, factory.Cast(iface, factory.Variable(root)));
            builder.Assign(entry, factory.CreateOperation(), other, factory.Cast(iface, factory.Variable(root)));
            builder.Branch(
                entry,
                factory.CreateOperation(),
                factory.Binary(IrBinaryOperator.Equal, factory.Variable(alias), factory.Variable(other)),
                yes,
                no
            );
            builder.Return(yes, factory.CreateOperation(), factory.Variable(alias));
            builder.Return(no, factory.CreateOperation(), factory.Null(iface));
            var program = builder.Build();
            var result = ResourceMemoryProgram.Evaluate(program, Layout, TestContext.CurrentContext.CancellationToken);
            Assert.That(result.Verified, Is.True, result.UnknownReason);
            Assert.That(result.Bounds, Is.EqualTo(new ResourceMemoryBounds(24, 24, 0, 0, 24, 24)));
            Assert.That(Observed(program).Bounds, Is.EqualTo(result.Bounds));
            return;
        }
        if (shape == "sequence-interface")
        {
            var items = factory.CreateVariable("items", array);
            builder.Allocate(entry, factory.CreateOperation(), array, items, factory.Integer(1));
            builder.Return(entry, factory.CreateOperation(), factory.Cast(iface, factory.Cast(factory.ObjectType, factory.Variable(items))));
            var program = builder.Build();
            var result = ResourceMemoryProgram.Evaluate(program, Layout, TestContext.CurrentContext.CancellationToken);
            Assert.That(result.Verified, Is.True, result.UnknownReason);
            Assert.That(result.Bounds, Is.EqualTo(new ResourceMemoryBounds(32, 32, 0, 0, 32, 32)));
            Assert.That(Observed(program).Bounds, Is.EqualTo(result.Bounds));
            return;
        }
        if (shape == "roundtrip-node")
        {
            var root = factory.CreateVariable("root", node);
            var view = factory.CreateVariable("view", factory.ObjectType);
            builder.Allocate(entry, factory.CreateOperation(), node, root);
            builder.Assign(entry, factory.CreateOperation(), view, factory.Cast(factory.ObjectType, factory.Variable(root)));
            builder.Return(entry, factory.CreateOperation(), factory.Cast(node, factory.Variable(view)));
            var program = builder.Build();
            var result = ResourceMemoryProgram.Evaluate(program, Layout, TestContext.CurrentContext.CancellationToken);
            Assert.That(result.Verified, Is.True, result.UnknownReason);
            Assert.That(result.Bounds, Is.EqualTo(new ResourceMemoryBounds(24, 24, 0, 0, 24, 24)));
            Assert.That(Observed(program).Bounds, Is.EqualTo(result.Bounds));
            return;
        }
        if (shape == "roundtrip-empty-string")
        {
            var view = factory.CreateVariable("view", factory.ObjectType);
            builder.Assign(entry, factory.CreateOperation(), view, factory.Cast(factory.ObjectType, factory.String(string.Empty)));
            builder.Return(entry, factory.CreateOperation(), factory.Cast(factory.StringType, factory.Variable(view)));
            var program = builder.Build();
            var result = ResourceMemoryProgram.Evaluate(program, Layout, TestContext.CurrentContext.CancellationToken);
            Assert.That(result.Verified, Is.True, result.UnknownReason);
            Assert.That(result.Bounds, Is.EqualTo(new ResourceMemoryBounds(0, 0, 0, 0, 0, 0)));
            Assert.That(Observed(program).Bounds, Is.EqualTo(result.Bounds));
            return;
        }
        var empty = factory.CreateVariable("empty", factory.ObjectType);
        builder.Assign(entry, factory.CreateOperation(), empty, factory.Null(factory.ObjectType));
        builder.Return(entry, factory.CreateOperation(), factory.Cast(factory.StringType, factory.Variable(empty)));
        var nullProgram = builder.Build();
        var nullResult = ResourceMemoryProgram.Evaluate(nullProgram, Layout, TestContext.CurrentContext.CancellationToken);
        Assert.That(nullResult.Verified, Is.True, nullResult.UnknownReason);
        Assert.That(nullResult.Bounds, Is.EqualTo(new ResourceMemoryBounds(0, 0, 0, 0, 0, 0)));
        Assert.That(Observed(nullProgram).Bounds, Is.EqualTo(nullResult.Bounds));
    }

    [TestCase("object-to-string")]
    [TestCase("array-to-node")]
    [TestCase("node-to-other")]
    [TestCase("borrowed-interface")]
    public void InvalidOrBorrowedReferenceCastsStayUnknown(string shape)
    {
        ArgumentNullException.ThrowIfNull(shape);
        var factory = new IrFactory();
        var iface = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "IMarker");
        factory.RegisterInterfaceReferenceType(iface);
        var node = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Node");
        factory.RegisterClosedClassReferenceType(node, null);
        factory.RegisterImplementedReferenceInterface(node, iface);
        factory.RegisterObjectStorageType(node, [ResourceStorageKind.Reference]);
        var other = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Other");
        factory.RegisterClosedClassReferenceType(other, null);
        var array = factory.GetOrCreateSequenceType(factory.IntegerType);

        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        switch (shape)
        {
            case "object-to-string":
                var obj = factory.CreateVariable("obj", factory.ObjectType);
                builder.Allocate(entry, factory.CreateOperation(), factory.ObjectType, obj);
                builder.Return(entry, factory.CreateOperation(), factory.Cast(factory.StringType, factory.Variable(obj)));
                break;
            case "array-to-node":
                var items = factory.CreateVariable("items", array);
                var box = factory.CreateVariable("box", factory.ObjectType);
                builder.Allocate(entry, factory.CreateOperation(), array, items, factory.Integer(1));
                builder.Assign(entry, factory.CreateOperation(), box, factory.Cast(factory.ObjectType, factory.Variable(items)));
                builder.Return(entry, factory.CreateOperation(), factory.Cast(node, factory.Variable(box)));
                break;
            case "node-to-other":
                var root = factory.CreateVariable("root", node);
                var view = factory.CreateVariable("view", factory.ObjectType);
                builder.Allocate(entry, factory.CreateOperation(), node, root);
                builder.Assign(entry, factory.CreateOperation(), view, factory.Cast(factory.ObjectType, factory.Variable(root)));
                builder.Return(entry, factory.CreateOperation(), factory.Cast(other, factory.Variable(view)));
                break;
            default:
                var borrowed = factory.CreateVariable("borrowed", node);
                builder.Return(entry, factory.CreateOperation(), factory.Cast(iface, factory.Variable(borrowed)));
                break;
        }
        var result = ResourceMemoryProgram.Evaluate(builder.Build(), Layout, TestContext.CurrentContext.CancellationToken);

        Assert.That(result.Verified, Is.False);
        Assert.That(result.Bounds, Is.Null);
        Assert.That(result.UnknownReason, Is.EqualTo("UnownedMemoryOutput"));
    }

    private static ResourceMemoryCheck Observed(IrProgram program)
    {
        ArgumentNullException.ThrowIfNull(program);
        var replay = new ResourceMemoryReplay(program);
        var options = new IrProgramReplayOptions(static _ => null) { CompletedInstructionObserver = replay.Observe };
        var execution = new IrProgramInterpreter(program.Factory).Execute(
            program,
            null,
            1000,
            options,
            TestContext.CurrentContext.CancellationToken
        );
        return replay.Complete(execution, Layout, TestContext.CurrentContext.CancellationToken);
    }
}
