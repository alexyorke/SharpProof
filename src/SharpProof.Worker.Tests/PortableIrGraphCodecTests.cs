using System.Collections.Immutable;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Ir;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class PortableIrGraphCodecTests
{
    [TestCase(-1, false, true)]
    [TestCase(1, false, true)]
    [TestCase(0, false, false)]
    [TestCase(2, false, false)]
    [TestCase(1, true, false)]
    public void HavocReferenceDomainRoundTripsOnlyCanonicalRows(int domain, bool scalar, bool valid)
    {
        var factory = new IrFactory();
        var variable = factory.CreateVariable("value", scalar ? factory.IntegerType : factory.ObjectType);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        builder.Havoc(entry, factory.CreateOperation(), IrHavocKind.Variables, variable);
        builder.Return(entry, factory.CreateOperation(), factory.Variable(variable));
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var graph = PortableIrGraphCodec.Encode(factory, builder.Build(), [], variables: null, cancellationToken: cancellation).Graph;
        var row = graph.Blocks.Single().Instructions[0];
        Assert.That(row.B, Is.EqualTo(-1));
        graph = graph.ReplaceRow(row, row with { B = domain });
        if (!valid)
        {
            Assert.Throws<InvalidDataException>(() => PortableIrGraphCodec.Decode(graph, externalVariableIndices: null,
                cancellationToken: cancellation));
            return;
        }
        var bytes = JsonSerializer.SerializeToUtf8Bytes(graph, WorkerProtocolJson.Options);
        var decoded = PortableIrGraphCodec.Decode(JsonSerializer.Deserialize<PortableIrGraph>(bytes, WorkerProtocolJson.Options)!,
            externalVariableIndices: null, cancellationToken: cancellation);
        var reencoded = PortableIrGraphCodec.Encode(decoded.Factory, decoded.Program, decoded.Roots, variables: null,
            cancellationToken: cancellation).Graph;
        AssertGraphJsonEqual(graph, reencoded);

        var replay = new IrProgramInterpreter(decoded.Factory).Execute(decoded.Program!, null, 16,
            new IrProgramReplayOptions(request => decoded.Factory.CreateNullValue(
                decoded.Factory.GetVariableInfo(request.Variable).Type)), cancellation);
        Assert.That(replay.Status, Is.EqualTo(domain == -1 ? IrProgramExecutionStatus.Returned : IrProgramExecutionStatus.Unsupported));
    }

    [TestCase(false)]
    [TestCase(true)]
    public void ValueStructStorageRoundTripsWithAnOptionalCertificate(bool marked)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Cell");
        if (marked)
        { factory.RegisterValueStructType(type); }
        var token = TestContext.CurrentContext.CancellationToken;
        var graph = PortableIrGraphCodec.Encode(factory, null, [factory.Null(type)], variables: null, cancellationToken: token).Graph;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(graph, WorkerProtocolJson.Options);
        var decoded = PortableIrGraphCodec.Decode(JsonSerializer.Deserialize<PortableIrGraph>(bytes, WorkerProtocolJson.Options)!,
            externalVariableIndices: null, cancellationToken: token);
        var second = PortableIrGraphCodec.Encode(decoded.Factory, null, decoded.Roots, variables: null, cancellationToken: token).Graph;

        Assert.That(decoded.Factory.IsValueStructType(decoded.Roots.Single().Type), Is.EqualTo(marked));
        Assert.That(JsonSerializer.SerializeToUtf8Bytes(second, WorkerProtocolJson.Options), Is.EqualTo(bytes));
    }

    [Test]
    public void ValueStructStorageRejectsBuiltInAndClassMetadata()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Box");
        factory.RegisterClosedClassReferenceType(type, null);
        var token = TestContext.CurrentContext.CancellationToken;
        var graph = PortableIrGraphCodec.Encode(factory, null, [factory.Null(type)], variables: null, cancellationToken: token).Graph;
        foreach (var row in graph.Types)
        {
            var corrupted = graph with { Types = graph.Types.SetItem(graph.Types.IndexOf(row), row with { ValueStruct = true }) };
            Assert.Throws<InvalidDataException>(() => PortableIrGraphCodec.Decode(corrupted, externalVariableIndices: null, cancellationToken: token));
        }
    }

    [TestCase(false, false)]
    [TestCase(false, true)]
    [TestCase(true, false)]
    [TestCase(true, true)]
    public void ClosedClassBaseRejectsSealedBaseAndAcceptsUnsealedBase(bool sealedBase, bool reverseOrder)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var factory = new IrFactory();
        var baseType = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Base");
        var derivedType = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Derived");
        factory.RegisterClosedClassReferenceType(baseType, null);
        if (sealedBase)
        {
            factory.RegisterClosedSealedReferenceType(baseType);
        }
        factory.RegisterClosedClassReferenceType(derivedType, baseType);
        if (!sealedBase)
        {
            factory.RegisterClosedSealedReferenceType(derivedType);
        }
        var roots = reverseOrder
            ? ImmutableArray.Create<IrTerm>(factory.Null(baseType), factory.Null(derivedType))
            : ImmutableArray.Create<IrTerm>(factory.Null(derivedType), factory.Null(baseType));
        var graph = PortableIrGraphCodec.Encode(factory, null, roots, variables: null, cancellationToken: token).Graph;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(graph, WorkerProtocolJson.Options);
        var wire = JsonSerializer.Deserialize<PortableIrGraph>(bytes, WorkerProtocolJson.Options)!;

        if (sealedBase)
        {
            Assert.Throws<InvalidDataException>(
                () => PortableIrGraphCodec.Decode(wire, externalVariableIndices: null, cancellationToken: token)
            );
            return;
        }

        var decoded = PortableIrGraphCodec.Decode(wire, externalVariableIndices: null, cancellationToken: token);
        var decodedDerived = decoded.Roots[reverseOrder ? 1 : 0].Type;
        var decodedBase = decoded.Roots[reverseOrder ? 0 : 1].Type;
        Assert.That(decoded.Factory.IsClosedSealedReferenceType(decodedBase), Is.False);
        Assert.That(decoded.Factory.IsClosedSealedReferenceType(decodedDerived), Is.True);
        Assert.That(decoded.Factory.TryGetClosedClassReferenceBase(decodedDerived, out var parent), Is.True);
        Assert.That(parent, Is.EqualTo(decodedBase));
        var reencoded = PortableIrGraphCodec.Encode(decoded.Factory, null, decoded.Roots, variables: null, cancellationToken: token).Graph;
        Assert.That(JsonSerializer.SerializeToUtf8Bytes(reencoded, WorkerProtocolJson.Options), Is.EqualTo(bytes));
    }

    [Test]
    public void CompleteObjectStorageSurvivesPortableRoundTrip()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "StoredObject");
        factory.RegisterClosedClassReferenceType(type, null);
        factory.RegisterObjectStorageType(type, [ResourceStorageKind.Word32, ResourceStorageKind.Reference]);
        var target = factory.CreateVariable("object", type);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        builder.Allocate(entry, factory.CreateOperation(), type, target);
        builder.Return(entry, factory.CreateOperation(), factory.Variable(target));
        var graph = PortableIrGraphCodec
            .Encode(factory, builder.Build(), [], variables: null, cancellationToken: TestContext.CurrentContext.CancellationToken)
            .Graph;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(graph, WorkerProtocolJson.Options);
        var decoded = PortableIrGraphCodec.Decode(
            JsonSerializer.Deserialize<PortableIrGraph>(bytes, WorkerProtocolJson.Options)!,
            externalVariableIndices: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var result = new IrProgramInterpreter(decoded.Factory).Execute(decoded.Program!);

        Assert.That(decoded.Factory.TryGetObjectStorageType(result.ReturnValue!.Type, out var fields), Is.True);
        Assert.That(fields, Has.Length.EqualTo(2));

        var second = PortableIrGraphCodec
            .Encode(decoded.Factory, decoded.Program, [], variables: null, cancellationToken: TestContext.CurrentContext.CancellationToken)
            .Graph;

        Assert.That(JsonSerializer.SerializeToUtf8Bytes(second, WorkerProtocolJson.Options), Is.EqualTo(bytes));
    }

    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(5)]
    [TestCase(6)]
    public void CompleteObjectStorageRejectsMalformedRows(int kind)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "StoredObject");
        factory.RegisterClosedClassReferenceType(type, null);
        var graph = PortableIrGraphCodec
            .Encode(
                factory,
                null,
                [factory.Variable(factory.CreateVariable("object", type))],
                variables: null,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            )
            .Graph;
        var row = kind == 6 ? graph.Types[0] : graph.Types.Single(static item => item.Name == "StoredObject");
        var rowIndex = graph.Types.IndexOf(row);
        row = row with { ObjectStorageFields = kind == 1 ? [ResourceStorageKind.Unspecified] : [] };
        if (kind == 2)
        {
            row = row with { ClosedClassBase = null };
        }
        if (kind == 3)
        {
            row = row with { InterfaceReference = true };
        }
        if (kind == 4)
        {
            row = row with { DelegateReference = true };
        }
        if (kind == 5)
        {
            row = row with { ClosureFrameFields = [ResourceStorageKind.Word32] };
        }
        graph = graph with { Types = graph.Types.SetItem(rowIndex, row) };

        Assert.Throws<InvalidDataException>(
            () =>
                    PortableIrGraphCodec.Decode(
                        graph,
                        externalVariableIndices: null,
                        cancellationToken: TestContext.CurrentContext.CancellationToken
                    )
        );
    }

    [Test]
    public void ClosureFrameStorageSurvivesPortableRoundTrip()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Frame");
        factory.RegisterClosureFrameType(type, [ResourceStorageKind.Word32, ResourceStorageKind.Reference]);
        var target = factory.CreateVariable("frame", type);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        builder.Allocate(entry, factory.CreateOperation(), type, target);
        builder.Return(entry, factory.CreateOperation(), factory.Variable(target));
        var encoded = PortableIrGraphCodec.Encode(
            factory,
            builder.Build(),
            [],
            variables: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var bytes = JsonSerializer.SerializeToUtf8Bytes(encoded.Graph, WorkerProtocolJson.Options);
        var graph = JsonSerializer.Deserialize<PortableIrGraph>(bytes, WorkerProtocolJson.Options)!;
        var decoded = PortableIrGraphCodec.Decode(
            graph,
            externalVariableIndices: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var result = new IrProgramInterpreter(decoded.Factory).Execute(decoded.Program!);

        Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Returned));
        Assert.That(decoded.Factory.TryGetClosureFrameType(result.ReturnValue!.Type, out var fields), Is.True);
        Assert.That(fields, Is.EqualTo(new[] { ResourceStorageKind.Word32, ResourceStorageKind.Reference }));

        var second = PortableIrGraphCodec.Encode(
            decoded.Factory,
            decoded.Program,
            [],
            variables: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(JsonSerializer.SerializeToUtf8Bytes(second.Graph, WorkerProtocolJson.Options), Is.EqualTo(bytes));
    }

    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    [TestCase(5)]
    [TestCase(6)]
    public void ClosureFrameStorageRejectsNonCanonicalRows(int kind)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Frame");
        var target = factory.CreateVariable("frame", type);
        var graph = PortableIrGraphCodec
            .Encode(
                factory,
                null,
                [factory.Variable(target)],
                variables: null,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            )
            .Graph;
        var row = kind == 6 ? graph.Types[0] : graph.Types.Single(static row => row.Name == "Frame");
        var rowIndex = graph.Types.IndexOf(row);
        row = row with
        {
            ClosureFrameFields =
                kind == 1 ? []
                : kind == 2 ? [ResourceStorageKind.Unspecified]
                : [ResourceStorageKind.Word32],
        };
        if (kind == 3)
        {
            row = row with { DelegateReference = true };
        }
        if (kind == 4)
        {
            row = row with { ClosedSealedReference = true };
        }
        if (kind == 5)
        {
            row = row with { ClosedClassBase = -1 };
        }
        graph = graph with { Types = graph.Types.SetItem(rowIndex, row) };

        Assert.Throws<InvalidDataException>(
            () =>
                {
                    PortableIrGraphCodec.Decode(
                        graph,
                        externalVariableIndices: null,
                        cancellationToken: TestContext.CurrentContext.CancellationToken
                    );
                }
        );
    }

    [TestCase(0, false)]
    [TestCase(1, true)]
    [TestCase(2, true)]
    [TestCase(3, true)]
    [TestCase(4, true)]
    [TestCase(5, true)]
    [TestCase(6, true)]
    public void ValueStructCertificatesRoundTripOnlyOnNominalRows(int kind, bool rejected)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Value");
        factory.RegisterValueStructType(type);
        var graph = PortableIrGraphCodec
            .Encode(
                factory,
                null,
                [factory.Variable(factory.CreateVariable("value", type))],
                variables: null,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            )
            .Graph;
        var index = graph.Types.IndexOf(graph.Types.Single(static row => row.ValueStruct));
        var changed = kind == 5 ? 3 : index;
        var row = graph.Types[changed];
        row = kind switch
        {
            1 => row with { InterfaceReference = true },
            2 => row with { DelegateReference = true },
            3 => row with { ClosedClassBase = -1 },
            4 => row with { ClosureFrameFields = [ResourceStorageKind.Word32] },
            5 => row with { ValueStruct = true },
            6 => row with { ClosedSealedReference = true },
            _ => row,
        };
        graph = graph with { Types = graph.Types.SetItem(changed, row) };
        DecodedPortableIrGraph Decode() =>
            PortableIrGraphCodec.Decode(graph, externalVariableIndices: null, cancellationToken: TestContext.CurrentContext.CancellationToken);

        if (rejected)
        {
            Assert.Throws<InvalidDataException>(() => Decode());
            return;
        }
        var decoded = Decode();
        Assert.That(decoded.Factory.IsValueStructType(decoded.Factory.GetVariableInfo(decoded.Variables.Single()).Type), Is.True);
    }

    [Test]
    public void DelegateCertificatesRoundTripWithFreshAllocationTypes()
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Delegate");
        factory.RegisterDelegateReferenceType(type);
        var target = factory.CreateVariable("target", type);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        builder.Allocate(entry, factory.CreateOperation(), type, target);
        builder.Return(entry, factory.CreateOperation(), factory.Variable(target));
        var encoded = PortableIrGraphCodec.Encode(
            factory,
            builder.Build(),
            [],
            variables: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var bytes = JsonSerializer.SerializeToUtf8Bytes(encoded.Graph, WorkerProtocolJson.Options);
        var graph = JsonSerializer.Deserialize<PortableIrGraph>(bytes, WorkerProtocolJson.Options)!;
        var decoded = PortableIrGraphCodec.Decode(
            graph,
            externalVariableIndices: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var allocation = decoded.Program!.Blocks.SelectMany(static block => block.Instructions).OfType<IrAllocationInstruction>().Single();

        Assert.That(decoded.Factory.IsDelegateReferenceType(allocation.AllocatedType), Is.True);
        Assert.That(
            new IrProgramInterpreter(decoded.Factory).Execute(decoded.Program).Status,
            Is.EqualTo(IrProgramExecutionStatus.Returned)
        );

        var second = PortableIrGraphCodec.Encode(
            decoded.Factory,
            decoded.Program,
            [],
            variables: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(JsonSerializer.SerializeToUtf8Bytes(second.Graph, WorkerProtocolJson.Options), Is.EqualTo(bytes));
    }

    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    public void DelegateCertificatesRejectNonCanonicalTypeRows(int kind)
    {
        var factory = new IrFactory();
        var type = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Delegate");
        var target = factory.CreateVariable("target", type);
        var graph = PortableIrGraphCodec
            .Encode(
                factory,
                null,
                [factory.Variable(target)],
                variables: null,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            )
            .Graph;
        var row = kind == 4 ? graph.Types[0] : graph.Types.Single(static row => row.Name == "Delegate");
        var rowIndex = graph.Types.IndexOf(row);
        row = row with { DelegateReference = true };
        if (kind == 1)
        {
            row = row with { InterfaceReference = true };
        }
        if (kind == 2)
        {
            row = row with { ClosedClassBase = -1 };
        }
        if (kind == 3)
        {
            row = row with { Kind = IrTypeKind.Integer };
            row = row with { Width = 32 };
            row = row with { Signed = true };
        }
        graph = graph with { Types = graph.Types.SetItem(rowIndex, row) };

        Assert.Throws<InvalidDataException>(
            () =>
                {
                    PortableIrGraphCodec.Decode(
                        graph,
                        externalVariableIndices: null,
                        cancellationToken: TestContext.CurrentContext.CancellationToken
                    );
                }
        );
    }

    [Test]
    public void BuiltInTypeRejectsPresentDefaultInterfaceMetadata()
    {
        var error = AssertDecoderRejects(graph =>
        {
            ArgumentNullException.ThrowIfNull(graph);
            var malformedType = graph.Types[0] with { ImplementedInterfaces = default(ImmutableArray<int>) };
            Assert.That(malformedType.ImplementedInterfaces.HasValue, Is.True);
            return graph with { Types = graph.Types.SetItem(0, malformedType) };
        });

        Assert.That(error.Message, Is.EqualTo("Portable IR built-in type metadata is invalid."));
    }

    [Test]
    public void PortableArrayConverterRejectsNonArrayTokens()
    {
        Assert.Throws<JsonException>(
            () => JsonSerializer.Deserialize<PortableIrMember>("{\"parameterTypes\":1}", WorkerProtocolJson.Options)
        );
    }

    [Test]
    public void PortableArrayConverterRejectsIncompleteReader()
    {
        var options = WorkerProtocolJson.Options;
        var converter = (System.Text.Json.Serialization.JsonConverter<ImmutableArray<int>>)
            new SharpProof.Worker.Protocol.ProtocolArrayJsonConverter().CreateConverter(typeof(ImmutableArray<int>), options);

        Assert.Throws<JsonException>(
            () =>
                {
                    var reader = new Utf8JsonReader("[1"u8, isFinalBlock: false, state: default);
                    Assert.That(reader.Read(), Is.True);
                    _ = converter.Read(ref reader, typeof(ImmutableArray<int>), options);
                }
        );
    }

    [Test]
    public void WireArraysPreserveOmittedEmptyAndExplicitNull()
    {
        var omitted = JsonSerializer.Deserialize<PortableIrMember>("{}", WorkerProtocolJson.Options)!;
        var empty = JsonSerializer.Deserialize<PortableIrMember>("{\"parameterTypes\":[]}", WorkerProtocolJson.Options)!;
        var explicitNull = JsonSerializer.Deserialize<PortableIrMember>("{\"parameterTypes\":null}", WorkerProtocolJson.Options)!;

        using (Assert.EnterMultipleScope())
        {
            Assert.That(omitted.ParameterTypes.IsDefault, Is.False);
            Assert.That(omitted.ParameterTypes, Is.Empty);
            Assert.That(empty.ParameterTypes.IsDefault, Is.False);
            Assert.That(empty.ParameterTypes, Is.Empty);
            Assert.That(explicitNull.ParameterTypes.IsDefault, Is.True);
            Assert.That(JsonSerializer.SerializeToNode(explicitNull, WorkerProtocolJson.Options)!["parameterTypes"], Is.Null);
        }
    }

    [Test]
    public void ArgumentOutOfRangeFaultSurvivesPortableRoundTripWithStableOlderCodes()
    {
        Assert.That((int)IrExceptionKind.Unknown, Is.EqualTo(6));
        Assert.That((int)IrExceptionKind.Explicit, Is.EqualTo(7));

        var factory = new IrFactory();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock();
        var exceptional = builder.CreateBlock();
        builder.Throw(entry, factory.CreateOperation("interface-bounds"), IrExceptionKind.ArgumentOutOfRange, exceptional);
        builder.ExceptionalExit(exceptional, factory.CreateOperation("exceptional-exit"));
        var encoded = PortableIrGraphCodec.Encode(
            factory,
            builder.Build(),
            [],
            variables: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var decoded = PortableIrGraphCodec.Decode(
            encoded.Graph,
            externalVariableIndices: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var result = new IrProgramInterpreter(decoded.Factory).Execute(decoded.Program!);

        Assert.That(result.Status, Is.EqualTo(IrProgramExecutionStatus.Exception));
        Assert.That(result.Exception!.Kind, Is.EqualTo(IrExceptionKind.ArgumentOutOfRange));
        Assert.That(PortableIrGraphCodec.HasCompleteWireEnumCatalogs, Is.True);
    }

    [Test]
    public void EncodingRejectsProgramFromAnotherFactory()
    {
        var fixture = CreateFixture();

        Assert.Throws<ArgumentException>(
            () =>
                    PortableIrGraphCodec.Encode(
                        new IrFactory(),
                        fixture.Program,
                        fixture.Roots,
                        variables: null,
                        cancellationToken: TestContext.CurrentContext.CancellationToken
                    )
        );
        Assert.DoesNotThrow(
            () =>
                    PortableIrGraphCodec.Encode(
                        fixture.Factory,
                        fixture.Program,
                        fixture.Roots,
                        variables: null,
                        cancellationToken: TestContext.CurrentContext.CancellationToken
                    )
        );
    }

    [Test]
    public void ParallelManifestDecodeRoundTripsAndPropagatesCallableErrors()
    {
        const string source = """
            using SharpProof.Attributes;
            public static class Subject {
                [ZeroAllocations] public static int M0(int x) => x + 0;
                [ZeroAllocations] public static int M1(int x) => x + 1;
                [ZeroAllocations] public static int M2(int x) => x + 2;
                [ZeroAllocations] public static int M3(int x) => x + 3;
                [ZeroAllocations] public static int M4(int x) => x + 4;
                [ZeroAllocations] public static int M5(int x) => x + 5;
                [ZeroAllocations] public static int M6(int x) => x + 6;
                [ZeroAllocations] public static int M7(int x) => x + 7;
            }
            """;
        var token = TestContext.CurrentContext.CancellationToken;
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(source);

        Assert.That(artifact.Callables, Has.Length.EqualTo(8));

        var payload = CompilerManifestArtifactJson.SerializeProducerValidated(artifact, cancellationToken: token);
        _ = CompilerManifestArtifactJson.DeserializePrepared(payload, out var callables, cancellationToken: token);

        Assert.That(callables, Has.Length.EqualTo(8));

        var corrupted = artifact with
        {
            Callables = artifact.Callables.SetItem(
                0,
                artifact.Callables[0] with
                {
                    Total = artifact.Callables[0].Total! with { Graph = artifact.Callables[0].Total!.Graph with { Types = default } },
                }
            ),
        };
        var corruptedJson = JsonSerializer.Serialize(corrupted, WorkerProtocolJson.SharedOptions);

        var error = Assert.Throws<JsonException>(
            () => CompilerManifestArtifactJson.DeserializePrepared(corruptedJson, out _, cancellationToken: token)
        );
        Assert.That(error!.InnerException, Is.TypeOf<InvalidDataException>());
    }

    [Test]
    public void RoundTripPreservesSubstitutedStringAllocationIdentity()
    {
        var factory = new IrFactory();
        var input = factory.CreateVariable("input", factory.StringType);
        var term = factory.Cast(
            factory.ObjectType,
            factory.Binary(IrBinaryOperator.StringConcat, factory.Variable(input), factory.String("suffix"))
        );
        var substituted = IrSubstitution.Substitute(factory, term, input, factory.String("prefix"));
        var encoded = PortableIrGraphCodec.Encode(
            factory,
            null,
            [substituted],
            variables: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var decoded = PortableIrGraphCodec.Decode(
            encoded.Graph,
            externalVariableIndices: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(new IrInterpreter(decoded.Factory).Evaluate(decoded.Roots[0]).Status, Is.EqualTo(IrEvaluationStatus.Unsupported));
        AssertGraphJsonEqual(
            encoded.Graph,
            PortableIrGraphCodec
                .Encode(
                    decoded.Factory,
                    null,
                    decoded.Roots,
                    variables: null,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
                .Graph
        );
    }

    [Test]
    public void RoundTripPreservesEveryTermInstructionAndLocationShape()
    {
        var fixture = CreateFixture(includeAllocation: true);

        var encoded = PortableIrGraphCodec.Encode(
            fixture.Factory,
            fixture.Program,
            fixture.Roots,
            variables: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var decoded = PortableIrGraphCodec.Decode(
            encoded.Graph,
            externalVariableIndices: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var encodedAgain = PortableIrGraphCodec.Encode(
            decoded.Factory,
            decoded.Program,
            decoded.Roots,
            variables: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var totalFactory = new IrFactory();
        var empty = totalFactory.EmptyArray(totalFactory.GetOrCreateSequenceType(totalFactory.IntegerType));
        var encodedEmpty = PortableIrGraphCodec.Encode(
            totalFactory,
            null,
            [empty],
            variables: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var decodedEmpty = PortableIrGraphCodec.Decode(
            encodedEmpty.Graph,
            externalVariableIndices: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(decodedEmpty.Roots.Single(), Is.TypeOf<IrEmptyArrayTerm>());
        AssertGraphJsonEqual(
            encodedEmpty.Graph,
            PortableIrGraphCodec
                .Encode(
                    decodedEmpty.Factory,
                    null,
                    decodedEmpty.Roots,
                    variables: null,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
                .Graph
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                encoded.Graph.Terms.Concat(encodedEmpty.Graph.Terms).Select(static row => row.Kind).Distinct(),
                Is.EquivalentTo(Enum.GetValues<IrTermKind>())
            );
            Assert.That(
                encoded.Graph.Blocks.SelectMany(static block => block.Instructions).Select(static row => row.Kind).Distinct(),
                Is.EquivalentTo(Enum.GetValues<IrInstructionKind>())
            );
            Assert.That(
                encoded
                    .Graph.Blocks.SelectMany(static block => block.Instructions)
                    .Where(static row => row.Location != null)
                    .Select(static row => row.Location!.Kind)
                    .Distinct(),
                Is.EquivalentTo(Enum.GetValues<IrLocationKind>())
            );
            Assert.That(decoded.Program, Is.Not.Null);
            Assert.That(decoded.Roots, Has.Length.EqualTo(fixture.Roots.Length));
            Assert.That(decoded.Variables, Has.Length.EqualTo(encoded.Graph.Variables.Length));
            Assert.That(decoded.Program!.Blocks, Has.Length.EqualTo(encoded.Graph.Blocks.Length));
            Assert.That(decoded.Instructions, Has.Length.EqualTo(encoded.Graph.Blocks.Sum(static block => block.Instructions.Length)));
            AssertGraphJsonEqual(encoded.Graph, encodedAgain.Graph);
        }

        var decodedConditional = (IrConditionalTerm)decoded.Roots[fixture.ConditionalRoot];
        var decodedFlag = (IrVariableTerm)decoded.Roots[fixture.FlagRoot];

        Assert.That(decodedConditional.Condition, Is.SameAs(decodedFlag));

        var call = decoded.Program!.Blocks.SelectMany(static block => block.Instructions).OfType<IrCallInstruction>().Single();
        var memberLoad = decoded
            .Program.Blocks.SelectMany(static block => block.Instructions)
            .OfType<IrLoadInstruction>()
            .Select(static load => load.Location)
            .OfType<IrMemberLocation>()
            .Single();

        Assert.That(
            decoded.Factory.GetMemberInfo(call.Member).Identity,
            Is.EqualTo(decoded.Factory.GetMemberInfo(memberLoad.Member).Identity)
        );
        Assert.That(
            decoded.Instructions.Select(static instruction => instruction.Operation).Distinct().Count(),
            Is.EqualTo(decoded.Instructions.Length)
        );
    }

    [TestCase(0)]
    [TestCase(1)]
    [TestCase(2)]
    [TestCase(3)]
    [TestCase(4)]
    public void ImmutableInputsRejectDefaultWhileRetainingDecodeFailureClassification(int shape)
    {
        var fixture = CreateFixture();
        var cancellationToken = TestContext.CurrentContext.CancellationToken;
        var encoded = PortableIrGraphCodec.Encode(
            fixture.Factory,
            fixture.Program,
            fixture.Roots,
            variables: null,
            cancellationToken: cancellationToken
        );
        ImmutableArray<IrVarId>? invalidVariables = default(ImmutableArray<IrVarId>);
        ImmutableArray<int>? invalidIndices = default(ImmutableArray<int>);

        Assert.That(invalidVariables.HasValue, Is.True);
        Assert.That(invalidIndices.HasValue, Is.True);

        Action operation = shape switch
        {
            0 => () =>
                PortableIrGraphCodec.Encode(
                    fixture.Factory,
                    fixture.Program,
                    default,
                    variables: null,
                    cancellationToken: cancellationToken
                ),
            1 => () =>
                PortableIrGraphCodec.Encode(
                    fixture.Factory,
                    fixture.Program,
                    fixture.Roots,
                    invalidVariables,
                    cancellationToken: cancellationToken
                ),
            2 => () =>
                PortableIrGraphCodec.Encode(
                    fixture.Factory,
                    fixture.Program,
                    fixture.Roots,
                    variables: null,
                    operations: default,
                    cancellationToken: cancellationToken
                ),
            3 => () => PortableIrGraphCodec.Decode(encoded.Graph, invalidIndices, cancellationToken),
            4 => () =>
                PortableIrGraphCodec.Decode(
                    encoded.Graph,
                    externalVariableIndices: null,
                    externalOperationIndices: default,
                    cancellationToken: cancellationToken
                ),
            _ => throw new ArgumentOutOfRangeException(nameof(shape)),
        };
        if (shape is 3 or 4)
        {
            Assert.That(Assert.Throws<InvalidDataException>(operation)!.Message, Is.EqualTo("The portable IR graph is malformed."));
        }
        else
        {
            var expectedParameter = shape switch
            {
                0 => "roots",
                1 => "variables",
                _ => "operations",
            };
            Assert.That(Assert.Throws<ArgumentException>(operation)!.ParamName, Is.EqualTo(expectedParameter));
        }
    }

    [Test]
    public void RoundTripPreservesExplicitExtraVariables()
    {
        var fixture = CreateFixture();
        var unused = fixture.Factory.CreateVariable("unused", fixture.Factory.IntegerType);

        var encoded = PortableIrGraphCodec.Encode(
            fixture.Factory,
            fixture.Program,
            fixture.Roots,
            ImmutableArray.Create(unused),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var decoded = PortableIrGraphCodec.Decode(
            encoded.Graph,
            ImmutableArray.Create(encoded.VariableIndices[unused]),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var reencoded = PortableIrGraphCodec.Encode(
            decoded.Factory,
            decoded.Program,
            decoded.Roots,
            decoded.Variables,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(decoded.Variables, Has.Length.EqualTo(encoded.Graph.Variables.Length));
            AssertGraphJsonEqual(encoded.Graph, reencoded.Graph);
        }
    }

    [Test]
    public void MetadataRowsProjectEveryDeclaredValue()
    {
        var factory = new IrFactory();
        var sequenceType = factory.GetOrCreateSequenceType(factory.CreateIdentity(), factory.IntegerType, "Numbers");
        var items = factory.CreateVariable("items", sequenceType);
        var member = factory.GetOrCreateMember(
            factory.CreateIdentity(),
            factory.ObjectType,
            "Transform",
            factory.IntegerType,
            isStatic: true,
            sequenceType
        );
        ImmutableArray<IrTerm> roots =
        [
            factory.ImpureOpaque(factory.CreateOperation(), member, null, factory.Variable(items)),
            factory.ImpureOpaque(factory.CreateOperation("described"), member, null, factory.Variable(items)),
        ];

        var graph = PortableIrGraphCodec
            .Encode(
                factory,
                program: null,
                roots,
                ImmutableArray.Create(items),
                cancellationToken: TestContext.CurrentContext.CancellationToken
            )
            .Graph;
        var sequenceIndex = PortableGraphChanges.FindIndex(graph.Types, static row => row.Name == "Numbers");
        var integerIndex = PortableGraphChanges.FindIndex(graph.Types, static row => row.Kind == IrTypeKind.Integer);
        var variable = graph.Variables.Single(static row => row.Name == "items");
        var memberRow = graph.Members.Single();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(sequenceIndex, Is.GreaterThanOrEqualTo(0));
            Assert.That(graph.Types[sequenceIndex].Kind, Is.EqualTo(IrTypeKind.Sequence));
            Assert.That(graph.Types[sequenceIndex].Element, Is.EqualTo(integerIndex));
            Assert.That(variable.Type, Is.EqualTo(sequenceIndex));
            Assert.That(memberRow.Identity, Is.Zero);
            Assert.That(memberRow.DeclaringType, Is.GreaterThanOrEqualTo(0));
            Assert.That(memberRow.Name, Is.EqualTo("Transform"));
            Assert.That(memberRow.ReturnType, Is.EqualTo(integerIndex));
            Assert.That(memberRow.IsStatic, Is.True);
            Assert.That(memberRow.ParameterTypes, Is.EqualTo([sequenceIndex]));
            Assert.That(
                graph.Operations.Select(static row => row.Description),
                Is.EqualTo(ImmutableArray.Create<string?>(null, "described"))
            );
        }
    }

    [Test]
    public void RoundTripPreservesEveryWireEnumVariant()
    {
        var factory = new IrFactory();
        var boolVariable = factory.CreateVariable("flag", factory.BooleanType);
        var integerVariable = factory.CreateVariable("number", factory.IntegerType);
        var stringVariable = factory.CreateVariable("text", factory.StringType);
        var boolTerm = factory.Variable(boolVariable);
        var integerTerm = factory.Variable(integerVariable);
        var stringTerm = factory.Variable(stringVariable);
        var unaryTerms = Enum.GetValues<IrUnaryOperator>()
            .Select(@operator => factory.Unary(@operator, @operator == IrUnaryOperator.Not ? boolTerm : integerTerm))
            .ToImmutableArray();
        var binaryTerms = Enum.GetValues<IrBinaryOperator>()
            .Select(@operator =>
            {
                var operands =
                    @operator is IrBinaryOperator.AndAlso or IrBinaryOperator.OrElse ? (boolTerm, boolTerm)
                    : @operator is IrBinaryOperator.StringConcat or IrBinaryOperator.StringEquals ? (stringTerm, stringTerm)
                    : (integerTerm, integerTerm);
                return factory.Binary(@operator, operands.Item1, operands.Item2);
            })
            .ToImmutableArray();
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock("entry");
        foreach (var havocKind in Enum.GetValues<IrHavocKind>())
        {
            builder.Havoc(
                entry,
                factory.CreateOperation($"havoc-{havocKind}"),
                havocKind,
                havocKind == IrHavocKind.Memory ? [] : [boolVariable, integerVariable]
            );
        }

        builder.Return(entry, factory.CreateOperation("return"), integerTerm);
        var roots = unaryTerms.Concat(binaryTerms).ToImmutableArray();
        var encoded = PortableIrGraphCodec.Encode(
            factory,
            builder.Build(),
            roots,
            variables: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                encoded.Graph.Terms.Where(static row => row.Kind == IrTermKind.Unary).Select(static row => row.A),
                Is.EqualTo(Enumerable.Range(0, Enum.GetValues<IrUnaryOperator>().Length))
            );
            Assert.That(
                encoded.Graph.Terms.Where(static row => row.Kind == IrTermKind.Binary).Select(static row => row.A),
                Is.EqualTo(Enumerable.Range(0, Enum.GetValues<IrBinaryOperator>().Length))
            );
            Assert.That(
                encoded
                    .Graph.Blocks.SelectMany(static block => block.Instructions)
                    .Where(static row => row.Kind == IrInstructionKind.Havoc)
                    .Select(static row => row.A),
                Is.EqualTo(Enumerable.Range(0, Enum.GetValues<IrHavocKind>().Length))
            );
        }

        var decoded = PortableIrGraphCodec.Decode(
            encoded.Graph,
            externalVariableIndices: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var reencoded = PortableIrGraphCodec.Encode(
            decoded.Factory,
            decoded.Program,
            decoded.Roots,
            variables: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        AssertGraphJsonEqual(encoded.Graph, reencoded.Graph);
    }

    [Test]
    public void EncoderReturnsStableDenseMappingsForPreparationMetadata()
    {
        var fixture = CreateFixture();

        var encoded = PortableIrGraphCodec.Encode(
            fixture.Factory,
            fixture.Program,
            fixture.Roots,
            variables: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var instructions = fixture
            .Program.Blocks.OrderBy(static block => block.Id.Value)
            .SelectMany(static block => block.Instructions)
            .ToImmutableArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(encoded.VariableIndices.Values, Is.EquivalentTo(Enumerable.Range(0, encoded.Graph.Variables.Length)));
            Assert.That(
                instructions.Select(instruction => encoded.InstructionIndices[instruction.Id]),
                Is.EqualTo(Enumerable.Range(0, instructions.Length))
            );
        }
    }

    [Test]
    public void WireEnumCatalogsAreExhaustive()
    {
        Assert.That(PortableIrGraphCodec.HasCompleteWireEnumCatalogs, Is.True);
    }

    [Test]
    public void CanonicalGoldenWireRoundTripsWithoutChangingBytes()
    {
        var fixture = CreateFixture(includeExceptionEdges: false);
        var encoded = PortableIrGraphCodec.Encode(
            fixture.Factory,
            fixture.Program,
            fixture.Roots,
            variables: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var bytes = JsonSerializer.SerializeToUtf8Bytes(encoded.Graph, WorkerProtocolJson.Options).ToImmutableArray();
        var hash = Convert.ToHexString(SHA256.HashData(bytes.AsSpan()));

        Assert.That(encoded.Graph.Operations.Select(operation => operation.SourceSpan), Has.All.Null);
        Assert.That(
            encoded.Graph.Blocks.SelectMany(block => block.Instructions).Select(instruction => instruction.Origin),
            Has.All.EqualTo(IrHavocOrigin.Approximation)
        );

        Assert.That(hash, Does.Match("^[0-9A-F]{64}$"));

        var previous = JsonNode.Parse(bytes.AsSpan())!;
        foreach (var operation in previous["operations"]!.AsArray())
        {
            operation!.AsObject().Remove("sourceSpan");
        }
        foreach (var block in previous["blocks"]!.AsArray())
        {
            foreach (var instruction in block!["instructions"]!.AsArray())
            {
                instruction!.AsObject().Remove("origin");
            }
        }
        var previousBytes = JsonSerializer.SerializeToUtf8Bytes(previous, WorkerProtocolJson.Options).ToImmutableArray();

        var previousHash = Convert.ToHexString(SHA256.HashData(previousBytes.AsSpan()));
        Assert.That(previousHash, Does.Match("^[0-9A-F]{64}$"));
        Assert.That(previousHash, Is.Not.EqualTo(hash));
        TestContext.Out.WriteLine(
            $"Canonical wire: {bytes.Length} bytes; previous {previousBytes.Length}; "
                + $"{encoded.Graph.Types.Length} types; {encoded.Graph.Terms.Length} terms."
        );

        var decodedGraph = JsonSerializer.Deserialize<PortableIrGraph>(bytes.AsSpan(), WorkerProtocolJson.Options)!;
        var decoded = PortableIrGraphCodec.Decode(
            decodedGraph,
            externalVariableIndices: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var reencoded = PortableIrGraphCodec.Encode(
            decoded.Factory,
            decoded.Program,
            decoded.Roots,
            variables: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var roundTripBytes = JsonSerializer.SerializeToUtf8Bytes(reencoded.Graph, WorkerProtocolJson.Options).ToImmutableArray();

        Assert.That(roundTripBytes, Is.EqualTo(bytes));
    }

    [Test]
    public void DecoderRejectsDocumentationOnlyCallIdentitySpoof()
    {
        var graph = CreateCallIdentityGraph();
        var callMember = graph.Members.Single();
        graph = graph.ReplaceRow(callMember, callMember with { DocumentationCommentId = "M:System.Linq.Enumerable.Empty``1" });

        Assert.Throws<InvalidDataException>(
            () =>
                    PortableIrGraphCodec.Decode(
                        graph,
                        externalVariableIndices: null,
                        cancellationToken: TestContext.CurrentContext.CancellationToken
                    )
        );
    }

    [Test]
    public void DecoderPreservesSuffixBoundCallIdentityRoundTrip()
    {
        var graph = CreateCallIdentityGraph();
        graph = graph.ReplaceRow(
            graph.Members.Single(),
            graph.Members.Single() with
            {
                DocumentationCommentId = "M:Subject.Transform(System.Int32)",
            }
        );

        var bytes = JsonSerializer.SerializeToUtf8Bytes(graph, WorkerProtocolJson.Options).ToImmutableArray();
        var serialized = JsonSerializer.Deserialize<PortableIrGraph>(bytes.AsSpan(), WorkerProtocolJson.Options)!;

        var decoded = PortableIrGraphCodec.Decode(
            serialized,
            externalVariableIndices: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(decoded.Program, Is.Not.Null);
        Assert.That(serialized.Members.Single().DocumentationCommentId, Is.EqualTo("M:Subject.Transform(System.Int32)"));
    }

    [Test]
    public void DecoderCanonicalizesCallIdentityDisplaySuffix()
    {
        var graph = CreateCallIdentityGraph("call:SubjectAssembly::M:Subject.Transform(System.Int32)~display");
        graph = graph.ReplaceRow(
            graph.Members.Single(),
            graph.Members.Single() with
            {
                DocumentationCommentId = "M:Subject.Transform(System.Int32)",
            }
        );

        Assert.DoesNotThrow(
            () =>
                    PortableIrGraphCodec.Decode(
                        graph,
                        externalVariableIndices: null,
                        cancellationToken: TestContext.CurrentContext.CancellationToken
                    )
        );
    }

    [Test]
    public void DecoderAcceptsCallNameWithoutDocumentationDelimiter()
    {
        var graph = CreateCallIdentityGraph("call:SubjectAssembly");

        Assert.That(graph.Members.Single().DocumentationCommentId, Is.Null);
        Assert.DoesNotThrow(
            () =>
                    PortableIrGraphCodec.Decode(
                        graph,
                        externalVariableIndices: null,
                        cancellationToken: TestContext.CurrentContext.CancellationToken
                    )
        );
    }

    private static void AssertGraphJsonEqual(PortableIrGraph expected, PortableIrGraph actual)
    {
        ArgumentNullException.ThrowIfNull(actual);
        ArgumentNullException.ThrowIfNull(expected);
        Assert.That(JsonSerializer.Serialize(actual), Is.EqualTo(JsonSerializer.Serialize(expected)));
    }

    private static PortableIrGraph CreateCallIdentityGraph(string name = "call:SubjectAssembly::M:Subject.Transform(System.Int32)")
    {
        ArgumentNullException.ThrowIfNull(name);
        var factory = new IrFactory();
        var member = factory.GetOrCreateMember(
            factory.CreateIdentity(),
            factory.ObjectType,
            name,
            factory.IntegerType,
            isStatic: true,
            factory.IntegerType
        );
        var argument = factory.CreateVariable("value", factory.IntegerType);
        var result = factory.CreateVariable("result", factory.IntegerType);
        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock("entry");
        builder.SetEntry(entry);
        builder.Call(entry, factory.CreateOperation("call"), result, member, receiver: null, factory.Variable(argument));
        builder.Return(entry, factory.CreateOperation("return"), factory.Variable(result));
        return PortableIrGraphCodec
            .Encode(
                factory,
                builder.Build(),
                [factory.Variable(argument)],
                variables: null,
                cancellationToken: TestContext.CurrentContext.CancellationToken
            )
            .Graph;
    }

    [Test]
    public void DecoderRejectsNonCanonicalOptionalSentinels()
    {
        AssertDecoderRejects(graph =>
        {
            ArgumentNullException.ThrowIfNull(graph);
            var call = graph
                .Blocks.SelectMany(static block => block.Instructions)
                .First(static instruction => instruction.Kind == IrInstructionKind.Call);
            graph = graph.ReplaceRow(call, call with { A = -2 });
            return graph;
        });
    }

    [TestCase(UnreachableMetadataMutation.Type)]
    [TestCase(UnreachableMetadataMutation.Identity)]
    [TestCase(UnreachableMetadataMutation.Variable)]
    [TestCase(UnreachableMetadataMutation.Member)]
    [TestCase(UnreachableMetadataMutation.Operation)]
    [TestCase(UnreachableMetadataMutation.Term)]
    [TestCase(UnreachableMetadataMutation.ReorderedOperations)]
    public void DecoderRejectsMetadataOutsideTheCanonicalEncoderImage(UnreachableMetadataMutation mutation)
    {
        AssertDecoderRejects(graph =>
        {
            ArgumentNullException.ThrowIfNull(graph);
            switch (mutation)
            {
                case UnreachableMetadataMutation.Type:
                    graph = graph with { Types = [.. graph.Types, new PortableIrType(IrTypeKind.Reference, "Unused", -1)] };
                    break;
                case UnreachableMetadataMutation.Identity:
                    graph = graph with { Identities = [.. graph.Identities, graph.Identities.Length] };
                    break;
                case UnreachableMetadataMutation.Variable:
                    graph = graph with { Variables = [.. graph.Variables, new PortableIrVariable("unused", 1)] };
                    break;
                case UnreachableMetadataMutation.Member:
                    graph = graph with { Identities = [.. graph.Identities, graph.Identities.Length] };
                    graph = graph with
                    {
                        Members = [.. graph.Members, new PortableIrMember(graph.Identities.Length - 1, 3, "Unused", 1, true, [])],
                    };
                    break;
                case UnreachableMetadataMutation.Operation:
                    graph = graph with { Operations = [.. graph.Operations, new PortableIrOperation("unused")] };
                    break;
                case UnreachableMetadataMutation.Term:
                    graph = graph with { Terms = [.. graph.Terms, new PortableIrTerm(IrTermKind.Integer, 1, number: 42, items: [])] };
                    break;
                case UnreachableMetadataMutation.ReorderedOperations:
                    graph = graph with { Operations = graph.Operations.SetItem(0, graph.Operations[1]).SetItem(1, graph.Operations[0]) };
                    foreach (var instruction in graph.Blocks.SelectMany(static block => block.Instructions))
                    {
                        graph = graph.ReplaceRow(
                            instruction,
                            instruction with
                            {
                                Operation = instruction.Operation switch
                                {
                                    0 => 1,
                                    1 => 0,
                                    _ => instruction.Operation,
                                },
                            }
                        );
                    }
                    foreach (var term in graph.Terms.Where(static term => term.Kind == IrTermKind.Opaque && term.C != 0))
                    {
                        graph = graph.ReplaceRow(
                            term,
                            term with
                            {
                                D = term.D switch
                                {
                                    0 => 1,
                                    1 => 0,
                                    _ => term.D,
                                },
                            }
                        );
                    }
                    break;
                default:
                    throw new AssertionException("Unknown metadata mutation.");
            }
            return graph;
        });
    }

    [TestCase(CanonicalSlotMutation.TermUnusedIndex)]
    [TestCase(CanonicalSlotMutation.TermUnusedNumber)]
    [TestCase(CanonicalSlotMutation.TermUnusedText)]
    [TestCase(CanonicalSlotMutation.TermEmptyItems)]
    [TestCase(CanonicalSlotMutation.InstructionUnusedIndex)]
    [TestCase(CanonicalSlotMutation.InstructionEmptyItems)]
    [TestCase(CanonicalSlotMutation.InstructionUnusedLocation)]
    public void DecoderRejectsNonCanonicalSlotsAfterSerialization(CanonicalSlotMutation mutation)
    {
        var exception = AssertDecoderRejects(
            graph =>
            {
                ArgumentNullException.ThrowIfNull(graph);
                switch (mutation)
                {
                    case CanonicalSlotMutation.TermUnusedIndex:
                        graph = graph.ReplaceRow(
                            graph.Terms.First(static row => row.Kind == IrTermKind.Boolean),
                            graph.Terms.First(static row => row.Kind == IrTermKind.Boolean) with
                            {
                                B = 0,
                            }
                        );
                        break;
                    case CanonicalSlotMutation.TermUnusedNumber:
                        graph = graph.ReplaceRow(
                            graph.Terms.First(static row => row.Kind == IrTermKind.Boolean),
                            graph.Terms.First(static row => row.Kind == IrTermKind.Boolean) with
                            {
                                Number = 1,
                            }
                        );
                        break;
                    case CanonicalSlotMutation.TermUnusedText:
                        graph = graph.ReplaceRow(
                            graph.Terms.First(static row => row.Kind == IrTermKind.Boolean),
                            graph.Terms.First(static row => row.Kind == IrTermKind.Boolean) with
                            {
                                Text = "tampered",
                            }
                        );
                        break;
                    case CanonicalSlotMutation.TermEmptyItems:
                        graph = graph.ReplaceRow(
                            graph.Terms.First(static row => row.Kind == IrTermKind.Null),
                            graph.Terms.First(static row => row.Kind == IrTermKind.Null) with
                            {
                                Items = [0],
                            }
                        );
                        break;
                    case CanonicalSlotMutation.InstructionUnusedIndex:
                        graph = graph.ReplaceRow(
                            graph
                                .Blocks.SelectMany(static block => block.Instructions)
                                .First(static row => row.Kind == IrInstructionKind.Assign),
                            graph
                                .Blocks.SelectMany(static block => block.Instructions)
                                .First(static row => row.Kind == IrInstructionKind.Assign) with
                            {
                                C = 0,
                            }
                        );
                        break;
                    case CanonicalSlotMutation.InstructionEmptyItems:
                        graph = graph.ReplaceRow(
                            graph
                                .Blocks.SelectMany(static block => block.Instructions)
                                .First(static row => row.Kind == IrInstructionKind.Assign),
                            graph
                                .Blocks.SelectMany(static block => block.Instructions)
                                .First(static row => row.Kind == IrInstructionKind.Assign) with
                            {
                                Items = [0],
                            }
                        );
                        break;
                    case CanonicalSlotMutation.InstructionUnusedLocation:
                        graph = graph.ReplaceRow(
                            graph
                                .Blocks.SelectMany(static block => block.Instructions)
                                .First(static row => row.Kind == IrInstructionKind.Call),
                            graph
                                .Blocks.SelectMany(static block => block.Instructions)
                                .First(static row => row.Kind == IrInstructionKind.Call) with
                            {
                                Location = new(),
                            }
                        );
                        break;
                    default:
                        throw new AssertionException("Unknown mutation.");
                }
                return graph;
            },
            serialize: true
        );
        if (mutation == CanonicalSlotMutation.TermUnusedIndex)
        {
            Assert.That(exception.Message, Is.EqualTo("Portable IR Boolean slots are not canonical."));
        }
    }

    [TestCase(WireEnumMutation.OpaquePurity)]
    [TestCase(WireEnumMutation.UnaryOperator)]
    [TestCase(WireEnumMutation.BinaryOperator)]
    [TestCase(WireEnumMutation.HavocKind)]
    public void DecoderRejectsUnknownWireEnumCodes(WireEnumMutation mutation)
    {
        var exception = AssertDecoderRejects(graph =>
        {
            ArgumentNullException.ThrowIfNull(graph);
            switch (mutation)
            {
                case WireEnumMutation.OpaquePurity:
                    graph = graph.ReplaceRow(
                        graph.Terms.First(static row => row.Kind == IrTermKind.Opaque),
                        graph.Terms.First(static row => row.Kind == IrTermKind.Opaque) with
                        {
                            C = 999,
                        }
                    );
                    break;
                case WireEnumMutation.UnaryOperator:
                    graph = graph.ReplaceRow(
                        graph.Terms.First(static row => row.Kind == IrTermKind.Unary),
                        graph.Terms.First(static row => row.Kind == IrTermKind.Unary) with
                        {
                            A = 999,
                        }
                    );
                    break;
                case WireEnumMutation.BinaryOperator:
                    graph = graph.ReplaceRow(
                        graph.Terms.First(static row => row.Kind == IrTermKind.Binary),
                        graph.Terms.First(static row => row.Kind == IrTermKind.Binary) with
                        {
                            A = 999,
                        }
                    );
                    break;
                case WireEnumMutation.HavocKind:
                    graph = graph.ReplaceRow(
                        graph
                            .Blocks.SelectMany(static block => block.Instructions)
                            .First(static row => row.Kind == IrInstructionKind.Havoc),
                        graph
                            .Blocks.SelectMany(static block => block.Instructions)
                            .First(static row => row.Kind == IrInstructionKind.Havoc) with
                        {
                            A = 999,
                        }
                    );
                    break;
                default:
                    throw new AssertionException("Unknown mutation.");
            }
            return graph;
        });

        Assert.That(exception.Message, Is.EqualTo("Portable IR contains an unknown enum value."));
    }

    [Test]
    public void DecoderRejectsPureOpaqueTermWithImpureOperation()
    {
        var failure = AssertDecoderRejects(graph =>
        {
            ArgumentNullException.ThrowIfNull(graph);
            var opaque = graph.Terms.Single(static row => row.Kind == IrTermKind.Opaque && row.C != 0);
            Assert.That(opaque.D, Is.GreaterThanOrEqualTo(0));
            graph = graph.ReplaceRow(opaque, opaque with { C = 0 });
            return graph;
        });

        Assert.That(failure.Message, Is.EqualTo("Portable IR term metadata is invalid."));
    }

    [Test]
    public void DecoderRejectsNonBooleanScalarPayload()
    {
        var failure = AssertDecoderRejects(graph =>
        {
            ArgumentNullException.ThrowIfNull(graph);
            graph = graph.ReplaceRow(
                graph.Terms.First(static row => row.Kind == IrTermKind.Boolean),
                graph.Terms.First(static row => row.Kind == IrTermKind.Boolean) with
                {
                    A = 2,
                }
            );
            return graph;
        });

        Assert.That(failure.Message, Is.EqualTo("Portable IR term metadata is invalid."));
    }

    [Test]
    public void RootsOnlyGraphDoesNotFabricateAProgram()
    {
        var factory = new IrFactory();
        ImmutableArray<IrTerm> roots = [factory.Integer(42)];

        var encoded = PortableIrGraphCodec.Encode(
            factory,
            null,
            roots,
            variables: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        var decoded = PortableIrGraphCodec.Decode(
            encoded.Graph,
            externalVariableIndices: null,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        using (Assert.EnterMultipleScope())
        {
            Assert.That(encoded.Graph.HasProgram, Is.False);
            Assert.That(encoded.Graph.Entry, Is.EqualTo(-1));
            Assert.That(encoded.Graph.Blocks, Is.Empty);
            Assert.That(decoded.Program, Is.Null);
            Assert.That(((IrIntegerTerm)decoded.Roots.Single()).Value, Is.EqualTo(42));
        }
    }

    [TestCase(MalformedMutation.TermIndex)]
    [TestCase(MalformedMutation.TermCycle)]
    [TestCase(MalformedMutation.TypeCycle)]
    [TestCase(MalformedMutation.TermKind)]
    [TestCase(MalformedMutation.TermType)]
    [TestCase(MalformedMutation.InstructionKind)]
    [TestCase(MalformedMutation.NullTopLevelArray)]
    [TestCase(MalformedMutation.NullMemberParameters)]
    [TestCase(MalformedMutation.NonCanonicalIdentity)]
    [TestCase(MalformedMutation.CollapsedMemberPartition)]
    [TestCase(MalformedMutation.CollapsedTermPartition)]
    [TestCase(MalformedMutation.NullInstructionItems)]
    [TestCase(MalformedMutation.LocationKind)]
    [TestCase(MalformedMutation.ProgramShape)]
    [TestCase(MalformedMutation.DuplicateHavocVariable)]
    [TestCase(MalformedMutation.WhitespaceOperationDescription)]
    [TestCase(MalformedMutation.WhitespaceBlockName)]
    public void DecoderRejectsMalformedGraphs(MalformedMutation mutation)
    {
        var exception = AssertDecoderRejects(graph =>
        {
            ArgumentNullException.ThrowIfNull(graph);
            switch (mutation)
            {
                case MalformedMutation.TermIndex:
                    graph = graph with { Roots = graph.Roots.SetItem(0, graph.Terms.Length) };
                    break;
                case MalformedMutation.TermCycle:
                    var unaryIndex = PortableGraphChanges.FindIndex(graph.Terms, static row => row.Kind == IrTermKind.Unary);
                    graph = graph with { Terms = graph.Terms.SetItem(unaryIndex, graph.Terms[unaryIndex] with { B = unaryIndex }) };
                    break;
                case MalformedMutation.TypeCycle:
                    var sequenceIndex = PortableGraphChanges.FindIndex(graph.Types, static row => row.Kind == IrTypeKind.Sequence);
                    graph = graph with
                    {
                        Types = graph.Types.SetItem(sequenceIndex, graph.Types[sequenceIndex] with { Element = sequenceIndex }),
                    };
                    break;
                case MalformedMutation.TermKind:
                    graph = graph with { Terms = graph.Terms.SetItem(0, graph.Terms[0] with { Kind = (IrTermKind)999 }) };
                    break;
                case MalformedMutation.TermType:
                    var booleanIndex = PortableGraphChanges.FindIndex(graph.Terms, static row => row.Kind == IrTermKind.Boolean);
                    graph = graph with { Terms = graph.Terms.SetItem(booleanIndex, graph.Terms[booleanIndex] with { Type = 1 }) };
                    break;
                case MalformedMutation.InstructionKind:
                    graph = graph with
                    {
                        Blocks = graph.Blocks.SetItem(
                            0,
                            graph.Blocks[0] with
                            {
                                Instructions = graph
                                    .Blocks[0]
                                    .Instructions.SetItem(0, graph.Blocks[0].Instructions[0] with { Kind = (IrInstructionKind)999 }),
                            }
                        ),
                    };
                    break;
                case MalformedMutation.NullTopLevelArray:
                    graph = graph with { Roots = default };
                    break;
                case MalformedMutation.NullMemberParameters:
                    graph = graph with { Members = graph.Members.SetItem(0, graph.Members[0] with { ParameterTypes = default }) };
                    break;
                case MalformedMutation.NonCanonicalIdentity:
                    graph = graph with { Identities = graph.Identities.SetItem(0, 1) };
                    break;
                case MalformedMutation.CollapsedMemberPartition:
                    graph = graph with { Members = graph.Members.SetItem(1, graph.Members[0]) };
                    break;
                case MalformedMutation.CollapsedTermPartition:
                    graph = graph with { Terms = graph.Terms.SetItem(1, graph.Terms[0]) };
                    break;
                case MalformedMutation.NullInstructionItems:
                    graph = graph with
                    {
                        Blocks = graph.Blocks.SetItem(
                            0,
                            graph.Blocks[0] with
                            {
                                Instructions = graph
                                    .Blocks[0]
                                    .Instructions.SetItem(0, graph.Blocks[0].Instructions[0] with { Items = default }),
                            }
                        ),
                    };
                    break;
                case MalformedMutation.LocationKind:
                    graph = graph.ReplaceRow(
                        graph.Blocks[0].Instructions.First(static instruction => instruction.Location != null).Location!,
                        graph.Blocks[0].Instructions.First(static instruction => instruction.Location != null).Location! with
                        {
                            Kind = (IrLocationKind)999,
                        }
                    );
                    break;
                case MalformedMutation.ProgramShape:
                    graph = graph with { HasProgram = false };
                    break;
                case MalformedMutation.DuplicateHavocVariable:
                    var havoc = graph
                        .Blocks.SelectMany(static block => block.Instructions)
                        .First(static row => row.Kind == IrInstructionKind.Havoc);
                    graph = graph.ReplaceRow(havoc, havoc with { Items = [havoc.Items[0], havoc.Items[0]] });
                    break;
                case MalformedMutation.WhitespaceOperationDescription:
                    graph = graph with { Operations = graph.Operations.SetItem(0, graph.Operations[0] with { Description = " " }) };
                    break;
                case MalformedMutation.WhitespaceBlockName:
                    graph = graph with { Blocks = graph.Blocks.SetItem(0, graph.Blocks[0] with { Name = "\t" }) };
                    break;
                default:
                    throw new AssertionException("Unknown mutation.");
            }
            return graph;
        });

        if (mutation == MalformedMutation.WhitespaceOperationDescription)
        {
            Assert.That(exception!.Message, Is.EqualTo("Portable IR operation description cannot be whitespace."));
        }
        if (mutation == MalformedMutation.DuplicateHavocVariable)
        {
            Assert.That(exception.Message, Is.EqualTo("Portable IR havoc variables are not canonical."));
        }
    }

    [TestCase(DeepGraphKind.Terms, false)]
    [TestCase(DeepGraphKind.Terms, true)]
    [TestCase(DeepGraphKind.Types, false)]
    [TestCase(DeepGraphKind.Types, true)]
    public void DecoderRejectsVeryDeepAcyclicAndCyclicGraphs(DeepGraphKind kind, bool cyclic)
    {
        var graph = DeepGraph(kind, cyclic, 4096);

        Assert.Throws<InvalidDataException>(
            () =>
                    PortableIrGraphCodec.Decode(
                        graph,
                        externalVariableIndices: null,
                        cancellationToken: TestContext.CurrentContext.CancellationToken
                    )
        );
    }

    [TestCase(DeepGraphKind.Terms)]
    [TestCase(DeepGraphKind.Types)]
    public void EncoderRejectsValuesDeeperThanTheDecoderLimit(DeepGraphKind kind)
    {
        var factory = new IrFactory();
        var term = kind switch
        {
            DeepGraphKind.Terms => DeepTerm(factory),
            DeepGraphKind.Types => DeepTypeTerm(factory),
            _ => throw new AssertionException("Unknown graph kind."),
        };

        Assert.Throws<InvalidDataException>(
            () =>
                    PortableIrGraphCodec.Encode(
                        factory,
                        null,
                        [term],
                        variables: null,
                        cancellationToken: TestContext.CurrentContext.CancellationToken
                    )
        );
    }

    private static IrTerm DeepTerm(IrFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        IrTerm term = factory.Variable(factory.CreateVariable("value", factory.BooleanType));
        for (var index = 0; index < PortableIrGraphCodec.MaximumGraphDepth; index++)
        {
            term = factory.Unary(IrUnaryOperator.Not, term);
        }
        return term;
    }

    private static IrVariableTerm DeepTypeTerm(IrFactory factory)
    {
        ArgumentNullException.ThrowIfNull(factory);
        var type = factory.IntegerType;
        for (var index = 0; index < PortableIrGraphCodec.MaximumGraphDepth; index++)
        {
            type = factory.GetOrCreateSequenceType(type);
        }
        return factory.Variable(factory.CreateVariable("value", type));
    }

    private static InvalidDataException AssertDecoderRejects(Func<PortableIrGraph, PortableIrGraph> mutate, bool serialize = false)
    {
        ArgumentNullException.ThrowIfNull(mutate);
        var fixture = CreateFixture();
        var graph = PortableIrGraphCodec
            .Encode(fixture.Program, fixture.Roots, cancellationToken: TestContext.CurrentContext.CancellationToken)
            .Graph;
        if (serialize)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(graph, WorkerProtocolJson.Options).ToImmutableArray();
            graph = JsonSerializer.Deserialize<PortableIrGraph>(bytes.AsSpan(), WorkerProtocolJson.Options)!;
        }

        graph = mutate(graph);
        return Assert.Throws<InvalidDataException>(
            () =>
                    PortableIrGraphCodec.Decode(
                        graph,
                        externalVariableIndices: null,
                        cancellationToken: TestContext.CurrentContext.CancellationToken
                    )
        )!;
    }

    private static PortableIrGraph DeepGraph(DeepGraphKind kind, bool cyclic, int depth)
    {
        if (depth < 0)
        {
            throw new System.ArgumentException("Value must be initialized.", nameof(depth));
        }

        var graph = new PortableIrGraph
        {
            Types =
            [
                new() { Kind = IrTypeKind.Boolean, Name = "bool" },
                new()
                {
                    Kind = IrTypeKind.Integer,
                    Name = "int",
                    Signed = true,
                },
                new() { Kind = IrTypeKind.String, Name = "string" },
                new() { Kind = IrTypeKind.Reference, Name = "object" },
            ],
        };
        if (kind == DeepGraphKind.Types)
        {
            var types = graph.Types.ToBuilder();
            types.AddRange(Enumerable.Repeat<PortableIrType>(null!, depth));
            for (var index = 4; index < types.Count; index++)
            {
                types[index] = new PortableIrType
                {
                    Kind = IrTypeKind.Sequence,
                    Name = $"sequence-{index}",
                    Element =
                        index == types.Count - 1
                            ? cyclic
                                ? 4
                                : 0
                            : index + 1,
                };
            }
            graph = graph with { Types = types.ToImmutable() };
            graph = graph with { Variables = [new PortableIrVariable("deep", 4)] };
            graph = graph with { Terms = [new PortableIrTerm(IrTermKind.Variable, 4, a: 0, items: [])] };
            graph = graph with { Roots = [0] };
        }
        else
        {
            var terms = ImmutableArray.CreateBuilder<PortableIrTerm>(depth);
            terms.AddRange(Enumerable.Repeat<PortableIrTerm>(null!, depth));
            for (var index = 0; index < terms.Count; index++)
            {
                terms[index] =
                    index == terms.Count - 1 && !cyclic
                        ? new PortableIrTerm
                        {
                            Kind = IrTermKind.Boolean,
                            Type = 0,
                            A = 1,
                        }
                        : new PortableIrTerm
                        {
                            Kind = IrTermKind.Unary,
                            Type = 0,
                            A = (int)IrUnaryOperator.Not,
                            B = index == terms.Count - 1 ? 0 : index + 1,
                        };
            }
            graph = graph with { Terms = terms.ToImmutable() };
            graph = graph with { Roots = [0] };
        }
        return graph;
    }

    private static CodecFixture CreateFixture(bool includeExceptionEdges = true, bool includeAllocation = false)
    {
        var factory = new IrFactory();
        var boxType = factory.GetOrCreateReferenceType(factory.CreateIdentity(), "Box");
        var sequenceType = factory.GetOrCreateSequenceType(factory.CreateIdentity(), factory.IntegerType, "Numbers");
        var flag = factory.CreateVariable("flag", factory.BooleanType);
        var number = factory.CreateVariable("number", factory.IntegerType);
        var result = factory.CreateVariable("result", factory.IntegerType);
        var box = factory.CreateVariable("box", boxType);
        var sequence = factory.CreateVariable("sequence", sequenceType);
        var memberIdentity = factory.CreateIdentity();
        var valueMember = factory.GetOrCreateMember(memberIdentity, boxType, "Value", factory.IntegerType, isStatic: false);
        var callMember = factory.GetOrCreateMember(
            memberIdentity,
            boxType,
            "Transform",
            factory.IntegerType,
            isStatic: false,
            factory.IntegerType
        );

        var flagTerm = factory.Variable(flag);
        var numberTerm = factory.Variable(number);
        var boxTerm = factory.Variable(box);
        var sequenceTerm = factory.Variable(sequence);
        var conditional = factory.Conditional(flagTerm, numberTerm, factory.Integer(7));
        ImmutableArray<IrTerm> roots =
        [
            factory.Boolean(true),
            factory.Integer(5),
            factory.String("text"),
            factory.Null(boxType),
            flagTerm,
            factory.PureOpaque(callMember, boxTerm, numberTerm),
            factory.ImpureOpaque(factory.CreateOperation("opaque"), callMember, boxTerm, numberTerm),
            factory.Unary(IrUnaryOperator.Not, flagTerm),
            factory.Binary(IrBinaryOperator.Add, numberTerm, factory.Integer(1)),
            conditional,
            factory.Cast(factory.ObjectType, boxTerm),
            factory.Length(sequenceTerm),
            factory.SequenceAccess(sequenceTerm, numberTerm),
            .. (includeAllocation ? [factory.TypeTest(boxTerm, boxTerm.Type, exact: false)] : ImmutableArray<IrTerm>.Empty),
        ];

        var builder = new IrProgramBuilder(factory);
        var entry = builder.CreateBlock("entry");
        var whenTrue = builder.CreateBlock("true");
        var whenFalse = builder.CreateBlock("false");
        var exit = builder.CreateBlock("exit");
        var exceptionalExit = includeExceptionEdges ? builder.CreateBlock("exceptional-exit") : (IrBlockId?)null;
        var memberLocation = builder.MemberLocation(valueMember, boxTerm);
        var sequenceLocation = builder.SequenceLocation(sequenceTerm, numberTerm);
        builder.Assign(entry, factory.CreateOperation("same"), result, numberTerm);
        builder.Load(entry, factory.CreateOperation("same"), result, memberLocation);
        builder.Store(entry, factory.CreateOperation("store-member"), memberLocation, numberTerm);
        builder.Load(entry, factory.CreateOperation("load-sequence"), result, sequenceLocation);
        builder.Store(entry, factory.CreateOperation("store-sequence"), sequenceLocation, numberTerm);
        if (includeAllocation)
        {
            builder.Allocate(entry, factory.CreateOperation("allocate"), factory.ObjectType);
            factory.RegisterRuntimeType(boxTerm.Type);
            factory.RegisterRuntimeConversion(boxTerm.Type, boxTerm.Type, converts: true);
            var typed = factory.CreateOperation("allocate-typed");
            factory.RegisterAllocationRuntimeType(typed, boxTerm.Type);
            builder.Allocate(entry, typed, boxTerm.Type);
            builder.Allocate(entry, factory.CreateOperation("allocate-string"), factory.StringType);
            builder.Allocate(entry, factory.CreateOperation("allocate-value"), boxType, box);
            builder.Lock(entry, factory.CreateOperation("synchronize"), boxTerm);
            foreach (var region in Enum.GetValues<IrWriteRegion>())
            {
                builder.Write(entry, factory.CreateOperation("write:" + region), region);
            }
        }
        builder.Call(entry, factory.CreateOperation("call"), result, callMember, boxTerm, numberTerm);
        builder.Assume(entry, factory.CreateOperation("assume"), flagTerm);
        builder.Assert(entry, factory.CreateOperation("assert"), flagTerm);
        builder.Havoc(entry, factory.CreateOperation("havoc"), IrHavocKind.VariablesAndMemory, result);
        builder.Branch(entry, factory.CreateOperation("branch"), flagTerm, whenTrue, whenFalse);
        builder.Goto(whenTrue, factory.CreateOperation("goto"), exit);
        builder.Return(whenFalse, factory.CreateOperation("return-false"), numberTerm);
        if (exceptionalExit is { } exceptional)
        {
            builder.Throw(exit, factory.CreateOperation("throw"), IrExceptionKind.DivideByZero, exceptional);
            builder.ExceptionalExit(exceptional, factory.CreateOperation("exceptional-exit"));
        }
        else
        {
            builder.Return(exit, factory.CreateOperation("return"), numberTerm);
        }
        var program = builder.Build();
        return new CodecFixture(factory, program, roots, roots.IndexOf(conditional), roots.IndexOf(flagTerm));
    }

    public enum MalformedMutation
    {
        TermIndex,
        TermCycle,
        TypeCycle,
        TermKind,
        TermType,
        InstructionKind,
        NullTopLevelArray,
        NullMemberParameters,
        NonCanonicalIdentity,
        CollapsedMemberPartition,
        CollapsedTermPartition,
        NullInstructionItems,
        LocationKind,
        ProgramShape,
        DuplicateHavocVariable,
        WhitespaceOperationDescription,
        WhitespaceBlockName,
    }

    public enum CanonicalSlotMutation
    {
        TermUnusedIndex,
        TermUnusedNumber,
        TermUnusedText,
        TermEmptyItems,
        InstructionUnusedIndex,
        InstructionEmptyItems,
        InstructionUnusedLocation,
    }

    public enum DeepGraphKind
    {
        Terms,
        Types,
    }

    public enum WireEnumMutation
    {
        OpaquePurity,
        UnaryOperator,
        BinaryOperator,
        HavocKind,
    }

    public enum UnreachableMetadataMutation
    {
        Type,
        Identity,
        Variable,
        Member,
        Operation,
        Term,
        ReorderedOperations,
    }

    private sealed record CodecFixture(
        IrFactory Factory,
        IrProgram Program,
        ImmutableArray<IrTerm> Roots,
        int ConditionalRoot,
        int FlagRoot
    )
    {
        public IrFactory Factory { get; init; } = Factory ?? throw new System.ArgumentNullException(nameof(Factory));
        public IrProgram Program { get; init; } = Program ?? throw new System.ArgumentNullException(nameof(Program));
        public ImmutableArray<IrTerm> Roots { get; init; } =
            Roots.IsDefault ? throw new ArgumentException("Array must be initialized.", nameof(Roots)) : Roots;
    }
}
