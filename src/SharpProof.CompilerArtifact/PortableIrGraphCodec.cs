using System.Collections.Immutable;
using SharpProof.Ir;
using SharpProof.Worker.Protocol;

namespace SharpProof.CompilerArtifact;

internal static partial class PortableIrGraphCodec
{
    internal const int MaximumGraphDepth = IrTypeInfo.MaximumDepth;
    private static readonly ImmutableArray<IrOpaquePurity> OpaquePurities =
        PortableIrWireCatalog.OpaquePurities;
    private static readonly ImmutableArray<IrUnaryOperator> UnaryOperators =
        PortableIrWireCatalog.UnaryOperators;
    private static readonly ImmutableArray<IrBinaryOperator> BinaryOperators =
        PortableIrWireCatalog.BinaryOperators;
    private static readonly ImmutableArray<IrHavocKind> HavocKinds =
        PortableIrWireCatalog.HavocKinds;
    internal static bool HasCompleteWireEnumCatalogs =>
        ImmutableArray.Create(
            IsComplete(OpaquePurities),
            IsComplete(UnaryOperators),
            IsComplete(BinaryOperators),
            IsComplete(HavocKinds),
            IsComplete(PortableIrWireCatalog.HavocOrigins),
            IsComplete(PortableIrWireCatalog.ExceptionKinds)
        ).All(static complete => complete);

    private static bool IsComplete<T>(ImmutableArray<T> values) where T : struct, Enum
    {
        return values.SequenceEqual(Enum.GetValues(typeof(T)).Cast<T>());
    }

    internal static EncodedPortableIrGraph Encode(
        IrProgram program,
        ImmutableArray<IrTerm> roots,
        CancellationToken cancellationToken)
    {
        RepositoryParameterGuard.RequireInitialized(roots.IsDefault, nameof(roots), "Array must be initialized.");
        program = ArgumentNullGuard.NotNull(program, nameof(program));

        return Encode(program.Factory, program, roots, variables: null, cancellationToken: cancellationToken);
    }

    internal static EncodedPortableIrGraph Encode(
        IrFactory factory, IrProgram? program, ImmutableArray<IrTerm> roots,
        ImmutableArray<IrVarId>? variables,
        CancellationToken cancellationToken)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.RequireInitialized(roots.IsDefault, nameof(roots), "Array must be initialized.");
        return Encode(factory, program, roots, variables, [], cancellationToken);
    }

    internal static EncodedPortableIrGraph Encode(
        IrFactory factory, IrProgram? program, ImmutableArray<IrTerm> roots,
        ImmutableArray<IrVarId>? variables, ImmutableArray<OperationId> operations,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        factory = ArgumentNullGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.RequireInitialized(roots.IsDefault, nameof(roots), "Array must be initialized.");
        RepositoryParameterGuard.RequireInitialized(operations.IsDefault, nameof(operations), "Array must be initialized.");

        RepositoryParameterGuard.RequireInitialized(variables is { IsDefault: true }, nameof(variables), "Array must be initialized.");

        if (program != null && !ReferenceEquals(factory, program.Factory))
        {
            throw new ArgumentException("The program belongs to a different IR factory.", nameof(program));
        }

        return new Encoder(
            factory,
            program,
            roots,
            variables ?? [],
            operations,
            cancellationToken).Encode();
    }

    private static EncodedPortableIrGraph EncodeGraph(
        IrFactory factory,
        IrProgram? program,
        ImmutableArray<IrTerm> roots,
        ImmutableArray<IrVarId> variables,
        ImmutableArray<OperationId> operations,
        CancellationToken cancellationToken)
    {
        RepositoryParameterGuard.RequireInitialized(operations.IsDefault, nameof(operations), "Array must be initialized.");
        RepositoryParameterGuard.RequireInitialized(roots.IsDefault, nameof(roots), "Array must be initialized.");
        RepositoryParameterGuard.RequireInitialized(variables.IsDefault, nameof(variables), "Array must be initialized.");
        return new Encoder(
            factory,
            program,
            roots,
            variables,
            operations,
            cancellationToken).Encode(includeInstructionIndices: false);
    }

    internal static DecodedPortableIrGraph Decode(
        PortableIrGraph graph,
        ImmutableArray<int>? externalVariableIndices,
        CancellationToken cancellationToken)
    {
        graph = RepositoryParameterGuard.NotNull(graph, nameof(graph));
        return Decode(graph, externalVariableIndices, [], cancellationToken);
    }

    internal static DecodedPortableIrGraph Decode(
        PortableIrGraph graph, ImmutableArray<int>? externalVariableIndices,
        ImmutableArray<int> externalOperationIndices, CancellationToken cancellationToken)
    {
        graph = ArgumentNullGuard.NotNull(graph, nameof(graph));
        cancellationToken.ThrowIfCancellationRequested();

        try
        {
            var decoded = new Decoder(graph, cancellationToken).Decode();
            RequireCanonicalEncoderImage(
                graph,
                decoded,
                externalVariableIndices ?? [],
                externalOperationIndices,
                cancellationToken);
            cancellationToken.ThrowIfCancellationRequested();
            return decoded;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception exception) when (exception is
            ArgumentException or InvalidOperationException or NullReferenceException)
        {
            throw Bad("The portable IR graph is malformed.", exception);
        }
    }

    private static void RequireCanonicalEncoderImage(
        PortableIrGraph graph,
        DecodedPortableIrGraph decoded,
        ImmutableArray<int> externalVariableIndices,
        ImmutableArray<int> externalOperationIndices,
        CancellationToken cancellationToken)
    {
        RepositoryParameterGuard.RequireInitialized(externalOperationIndices.IsDefault, nameof(externalOperationIndices), "Array must be initialized.");
        RepositoryParameterGuard.RequireInitialized(externalVariableIndices.IsDefault, nameof(externalVariableIndices), "Array must be initialized.");
        var previous = -1;
        var externalVariables = ImmutableArray.CreateBuilder<IrVarId>();
        foreach (var index in externalVariableIndices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(
                index >= 0 && index < decoded.Variables.Length && index > previous,
                "Portable IR external variable metadata is not canonical.");
            previous = index;
            externalVariables.Add(decoded.Variables[index]);
        }

        previous = -1;
        var externalOperations = ImmutableArray.CreateBuilder<OperationId>();
        foreach (var index in externalOperationIndices)
        {
            cancellationToken.ThrowIfCancellationRequested();
            Require(index >= 0 && index < decoded.Operations.Length && index > previous,
                "Portable IR external operation metadata is not canonical.");
            previous = index;
            externalOperations.Add(decoded.Operations[index]);
        }
        var canonical = EncodeGraph(
            decoded.Factory,
            decoded.Program,
            decoded.Roots,
            externalVariables.ToImmutable(),
            externalOperations.ToImmutable(),
            cancellationToken).Graph;
        canonical = canonical with
        {
            Members = canonical.Members.Select(member =>
            {
                member = RepositoryParameterGuard.NotNull(member, nameof(member));
                cancellationToken.ThrowIfCancellationRequested();
                return member with { DocumentationCommentId = CallDocumentationCommentId(member.Name) };
            }).ToImmutableArray()
        };
        cancellationToken.ThrowIfCancellationRequested();
        Require(
            GraphsEqual(graph, canonical),
            "Portable IR metadata is not the canonical encoder image.");
    }

    private static bool GraphsEqual(PortableIrGraph left, PortableIrGraph right)
    {
        return left.HasProgram == right.HasProgram &&
            left.Entry == right.Entry &&
            ArraysEqual(left.Types, right.Types, TypesEqual) &&
            ArraysEqual(left.Identities, right.Identities) &&
            ArraysEqual(left.Variables, right.Variables) &&
            ArraysEqual(left.Members, right.Members, MembersEqual) &&
            ArraysEqual(left.Operations, right.Operations) &&
            ArraysEqual(left.Terms, right.Terms, TermsEqual) &&
            ArraysEqual(left.Blocks, right.Blocks, BlocksEqual) &&
            ArraysEqual(left.Roots, right.Roots) &&
            NullableArraysEqual(left.RuntimeTypes, right.RuntimeTypes) &&
            NullableArraysEqual(left.RuntimeConversions, right.RuntimeConversions);
    }

    private static bool TypesEqual(PortableIrType left, PortableIrType right)
    {
        return left.Kind == right.Kind &&
            string.Equals(left.Name, right.Name, StringComparison.Ordinal) &&
            left.Element == right.Element &&
            left.Width == right.Width &&
            left.Signed == right.Signed &&
            left.ClosedSealedReference == right.ClosedSealedReference &&
            left.ClosedClassBase == right.ClosedClassBase &&
            left.InterfaceReference == right.InterfaceReference &&
            NullableArraysEqual(left.ImplementedInterfaces, right.ImplementedInterfaces) &&
            left.DelegateReference == right.DelegateReference &&
            left.ValueStruct == right.ValueStruct &&
            NullableArraysEqual(left.ClosureFrameFields, right.ClosureFrameFields) &&
            NullableArraysEqual(left.ObjectStorageFields, right.ObjectStorageFields);
    }

    private static bool MembersEqual(PortableIrMember left, PortableIrMember right)
    {
        return left.Identity == right.Identity &&
            left.DeclaringType == right.DeclaringType &&
            string.Equals(left.Name, right.Name, StringComparison.Ordinal) &&
            left.ReturnType == right.ReturnType &&
            left.IsStatic == right.IsStatic &&
            ArraysEqual(left.ParameterTypes, right.ParameterTypes) &&
            string.Equals(left.DocumentationCommentId, right.DocumentationCommentId, StringComparison.Ordinal);
    }

    private static bool TermsEqual(PortableIrTerm left, PortableIrTerm right)
    {
        return left.Kind == right.Kind &&
            left.Type == right.Type &&
            left.A == right.A &&
            left.B == right.B &&
            left.C == right.C &&
            left.D == right.D &&
            left.Number == right.Number &&
            left.Bits == right.Bits &&
            string.Equals(left.Text, right.Text, StringComparison.Ordinal) &&
            ArraysEqual(left.Items, right.Items);
    }

    private static bool LocationsEqual(PortableIrLocation? left, PortableIrLocation? right)
    {
        return ReferenceEquals(left, right) ||
            left is not null && right is not null &&
            left.Kind == right.Kind &&
            left.Type == right.Type &&
            left.A == right.A &&
            left.B == right.B &&
            ArraysEqual(left.Items, right.Items);
    }

    private static bool InstructionsEqual(PortableIrInstruction left, PortableIrInstruction right)
    {
        return left.Kind == right.Kind &&
            left.Operation == right.Operation &&
            left.A == right.A &&
            left.B == right.B &&
            left.C == right.C &&
            left.Origin == right.Origin &&
            ArraysEqual(left.Items, right.Items) &&
            LocationsEqual(left.Location, right.Location);
    }

    private static bool BlocksEqual(PortableIrBlock left, PortableIrBlock right)
    {
        return string.Equals(left.Name, right.Name, StringComparison.Ordinal) &&
            ArraysEqual(left.Instructions, right.Instructions, InstructionsEqual);
    }

    private static bool ArraysEqual<T>(ImmutableArray<T> left, ImmutableArray<T> right)
    {
        var equal = left.Length == right.Length;
        var comparer = EqualityComparer<T>.Default;
        for (var index = 0; equal && index < left.Length; index++)
        { equal = comparer.Equals(left[index], right[index]); }
        return equal;
    }

    private static bool ArraysEqual<T>(ImmutableArray<T> left, ImmutableArray<T> right, Func<T, T, bool> equals)
    {
        var equal = left.Length == right.Length;
        for (var index = 0; equal && index < left.Length; index++)
        { equal = equals(left[index], right[index]); }
        return equal;
    }

    private static bool NullableArraysEqual<T>(ImmutableArray<T>? left, ImmutableArray<T>? right)
    {
        return left.HasValue == right.HasValue &&
            (!left.HasValue || ArraysEqual(left.Value, right!.Value));
    }

    private static string? CallDocumentationCommentId(string name)
    {
        const string prefix = "call:";
        const string delimiter = "::";
        if (!name.StartsWith(prefix, StringComparison.Ordinal))
        {
            return null;
        }

        var delimiterIndex = name.IndexOf(
            delimiter,
            prefix.Length,
            StringComparison.Ordinal);
        if (delimiterIndex <= prefix.Length)
        {
            return null;
        }

        var documentationCommentId = name.Substring(
            delimiterIndex + delimiter.Length);
        var displaySuffix = documentationCommentId.IndexOf('~');
        if (displaySuffix >= 0)
        {
            documentationCommentId = documentationCommentId.Substring(0, displaySuffix);
        }
        return documentationCommentId.StartsWith("M:", StringComparison.Ordinal) &&
            documentationCommentId.Length > 2
            ? documentationCommentId
            : null;
    }

    private static InvalidDataException Bad(string message, Exception? inner = null)
    {
        return new(message, inner);
    }

    private static void Require(bool condition, string message)
    {
        if (!condition)
        {
            throw Bad(message);
        }
    }

    private static int Wire<T>(T value, ImmutableArray<T> values) where T : struct, Enum
    {

        RepositoryParameterGuard.RequireInitialized(values.IsDefault, nameof(values), "Array must be initialized.");
        var index = values.IndexOf(value);
        return index >= 0 ? index : throw Bad("Portable IR contains an unknown enum value.");
    }

    private static T Wire<T>(int value, ImmutableArray<T> values) where T : struct, Enum
    {
        return value >= 0 && value < values.Length
            ? values[value]
            : throw Bad("Portable IR contains an unknown enum value.");
    }

    private static ImmutableDictionary<T, int> Dense<T>(IEnumerable<T> values) where T : notnull
    {
        var result = ImmutableDictionary.CreateBuilder<T, int>();
        foreach (var value in values)
        {
            result.AddUnique(value, result.Count);
        }

        return result.ToImmutable();
    }

    private sealed class EncodingTable<TSource, TRow>(
        Func<TSource, int, TRow> encode) where TSource : notnull
    {
        private readonly Dictionary<TSource, int> _indices = encode is null ? throw new System.ArgumentNullException(nameof(encode)) : [];
        private readonly ImmutableArray<TRow>.Builder _rows = ImmutableArray.CreateBuilder<TRow>();

        internal ImmutableDictionary<TSource, int> Indices => _indices.ToImmutableDictionary();
        internal ImmutableArray<TRow> Rows => _rows.ToImmutable();

        internal bool TryGetValue(TSource source, out int index)
        {
            source = RepositoryParameterGuard.NotNull(source, nameof(source));
            return _indices.TryGetValue(source, out index);
        }

        internal int Add(TSource source)
        {
            if (_indices.TryGetValue(source, out var existing))
            {
                return existing;
            }

            var index = _rows.Count;
            _indices.Add(source, index);
            _rows.Add(default!);
            var row = encode(source, index);
            _rows[index] = row;
            return index;
        }
    }

    private sealed partial class Encoder
    {
        private readonly IrFactory _factory;
        private readonly IrProgram? _program;
        private readonly ImmutableArray<IrTerm> _roots;
        private readonly ImmutableArray<IrVarId> _extraVariables;
        private readonly ImmutableArray<OperationId> _extraOperations;
        private readonly CancellationToken _cancellationToken;
        private readonly EncodingTable<IrTypeId, PortableIrType> _types;
        private readonly EncodingTable<IrIdentityId, int> _identities;
        private readonly EncodingTable<IrVarId, PortableIrVariable> _variables;
        private readonly EncodingTable<IrMemberId, PortableIrMember> _members;
        private readonly EncodingTable<OperationId, PortableIrOperation> _operations;
        private readonly EncodingTable<IrId, PortableIrTerm> _terms;
        private readonly Dictionary<IrId, int> _termDepths = [];
        private ImmutableArray<IrBasicBlock> _blocks = [];
        private readonly Dictionary<IrBlockId, int> _blockIndices = [];
        private ImmutableDictionary<IrInstructionId, int> _instructionIndices = ImmutableDictionary<IrInstructionId, int>.Empty;

        internal Encoder(
            IrFactory factory,
            IrProgram? program,
            ImmutableArray<IrTerm> roots,
            ImmutableArray<IrVarId> extraVariables,
            ImmutableArray<OperationId> extraOperations,
            CancellationToken cancellationToken)
        {
            RepositoryParameterGuard.RequireInitialized(extraOperations.IsDefault, nameof(extraOperations), "Array must be initialized.");
            RepositoryParameterGuard.RequireInitialized(extraVariables.IsDefault, nameof(extraVariables), "Array must be initialized.");
            factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
            RepositoryParameterGuard.RequireInitialized(roots.IsDefault, nameof(roots), "Array must be initialized.");
            (_factory, _program, _roots, _extraVariables, _cancellationToken) =
                (factory, program, roots, extraVariables, cancellationToken);
            _extraOperations = extraOperations;
            _types = new((id, _) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : (TypeRow(id)));
            _identities = new(static (_, index) => index);
            _variables = new((id, _) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : (VariableRow(id)));
            _members = new((id, _) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : (MemberRow(id)));
            _operations = new((id, _) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : (OperationRow(id)));
            _terms = new((id, _) => id.IsDefault ? throw new System.ArgumentOutOfRangeException(nameof(id)) : (TermRow(id)));
        }

        internal EncodedPortableIrGraph Encode(bool includeInstructionIndices = true)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            TypeIndex(_factory.BooleanType);
            TypeIndex(_factory.IntegerType);
            TypeIndex(_factory.StringType);
            TypeIndex(_factory.ObjectType);
            var roots = _roots.Select(TermIndex).ToImmutableArray();
            foreach (var variable in _extraVariables)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                VariableIndex(variable);
            }
            foreach (var operation in _extraOperations)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                OperationIndex(operation);
            }

            if (_program == null)
            {
                _blocks = [];
            }
            else
            {
                _blocks = [.. _program.Blocks.OrderBy(static block => block.Id.Value)];
            }
            for (var index = 0; index < _blocks.Length; index++)
            {
                _blockIndices.Add(_blocks[index].Id, index);
            }
            if (includeInstructionIndices)
            {
                _instructionIndices = Dense(_blocks
                    .SelectMany(static block => block.Instructions)
                    .Select(static instruction => instruction.Id));
            }
            var blocks = _blocks.Select(BlockRow).ToImmutableArray();
            _cancellationToken.ThrowIfCancellationRequested();
            var runtimeTypes = ImmutableArray.CreateBuilder<int>();
            var conversions = ImmutableArray.CreateBuilder<PortableIrRuntimeConversion>();
            foreach (var runtime in _factory.RuntimeTypes)
            {
                if (!_types.TryGetValue(runtime, out var runtimeIndex))
                { continue; }
                runtimeTypes.Add(runtimeIndex);
                foreach (var (target, converts) in _factory.GetRuntimeConversions(runtime))
                {
                    if (_types.TryGetValue(target, out var targetIndex))
                    { conversions.Add(new() { Runtime = runtimeIndex, Target = targetIndex, Converts = converts }); }
                }
            }
            var graph = new PortableIrGraph
            {
                HasProgram = _program != null,
                Types = _types.Rows,
                Identities = _identities.Rows,
                Variables = _variables.Rows,
                Members = _members.Rows,
                Operations = _operations.Rows,
                Terms = _terms.Rows,
                Blocks = blocks,
                Entry = _program == null ? -1 : BlockIndex(_program.Entry),
                Roots = roots,
                RuntimeTypes = runtimeTypes.Count == 0 ? null : runtimeTypes.ToImmutable(),
                RuntimeConversions = conversions.Count == 0 ? null
                    : [.. conversions.OrderBy(static row => row.Runtime).ThenBy(static row => row.Target)]
            };
            return new EncodedPortableIrGraph(
                graph, _variables.Indices, _instructionIndices, _operations.Indices);
        }

        private PortableIrTerm TermRow(
            IrTerm term, int a = -1, int b = -1, int c = -1, int d = -1,
            long number = 0, string? text = null, ImmutableArray<int>? items = null)
        {
            return new(term.Kind, TypeIndex(term.Type), a, b, c, d, number, text) { Items = items ?? [] };
        }

        private PortableIrBlock BlockRow(IrBasicBlock block)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            return new(
                block.Name.HasValue ? _factory.GetString(block.Name.Value) : null)
            {
                Instructions = block.Instructions.Select(InstructionRow).ToImmutableArray()
            };
        }

        private static PortableIrInstruction InstructionRow(
            IrInstruction instruction, int operation, int a = -1, int b = -1, int c = -1,
            ImmutableArray<int>? items = null, PortableIrLocation? location = null)
        {
            return new(
                instruction.Kind, operation,
                a, b, c, location: location)
            {
                Items = items ?? [],
                Origin = instruction is IrHavocInstruction havoc ? havoc.Origin : IrHavocOrigin.Approximation
            };
        }

        private int TypeIndex(IrTypeId id)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            if (_types.TryGetValue(id, out var existing))
            {
                return existing;
            }

            var depth = 0;
            for (var current = id; ;)
            {
                depth++;
                if (depth > MaximumGraphDepth)
                {
                    throw Bad("Portable IR type depth exceeds the supported limit.");
                }
                var info = _factory.GetTypeInfo(current);
                if (info.Kind != IrTypeKind.Sequence ||
                    !info.ElementType.HasValue)
                {
                    break;
                }
                current = info.ElementType.Value;
            }
            return _types.Add(id);
        }

        private int VariableIndex(IrVarId id)
        {
            RepositoryParameterGuard.ThrowIfInvalid(id.IsDefault, nameof(id));
            return _variables.Add(id);
        }

        private int MemberIndex(IrMemberId id)
        {
            RepositoryParameterGuard.ThrowIfInvalid(id.IsDefault, nameof(id));
            return _members.Add(id);
        }

        private int OperationIndex(OperationId id)
        {
            RepositoryParameterGuard.ThrowIfInvalid(id.IsDefault, nameof(id));
            return _operations.Add(id);
        }

        private int TermIndex(IrTerm term)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            _factory.EnsureTerm(term, nameof(term));
            if (_terms.TryGetValue(term.Id, out var existing))
            {
                return existing;
            }
            if (IrTermAnalysis.GetDepth(term, _termDepths) > MaximumGraphDepth)
            {
                throw Bad("Portable IR term depth exceeds the supported limit.");
            }
            return _terms.Add(term.Id);
        }

        private int OptionalTermIndex(IrTerm? term)
        {
            return term == null ? -1 : TermIndex(term);
        }

        private ImmutableArray<int> TermIndices(IEnumerable<IrTerm> terms)
        {
            return [.. terms.Select(TermIndex)];
        }

        private int BlockIndex(IrBlockId id)
        {
            return _blockIndices.TryGetValue(id, out var index)
                    ? index : throw Bad("The IR graph references missing metadata.");
        }
    }

    private sealed partial class Decoder(
        PortableIrGraph _graph,
        CancellationToken _cancellationToken)
    {
        private readonly IrFactory _factory = _graph is null ? throw new System.ArgumentNullException(nameof(_graph)) : new(singleThreaded: true);
        private readonly HashSet<IrMemberId> _distinctMembers = [];
        private readonly HashSet<IrId> _distinctTerms = [];
        private IrTypeId[] _types = [];
        private ImmutableArray<IrIdentityId> _identities = [];
        private ImmutableArray<IrVarId> _variables = [];
        private ImmutableArray<IrMemberId> _members = [];
        private ImmutableArray<OperationId> _operations = [];
        private IrTerm?[] _terms = [];
        private byte[] _typeState = [];
        private byte[] _termState = [];

        internal DecodedPortableIrGraph Decode()
        {
            _cancellationToken.ThrowIfCancellationRequested();
            RequireGraphShape();
            DecodeTypes();
            DecodeRuntimeTypes();
            DecodeIdentities();
            _variables = DecodeRows(_graph.Variables, "variable",
                row => _factory.CreateVariable(row.Name, Type(row.Type)));
            _members = DecodeRows(_graph.Members, "member", DecodeMember);
            _operations = DecodeRows(_graph.Operations, "operation",
                DecodeOperation);
            _terms = new IrTerm?[_graph.Terms.Length];
            _termState = new byte[_terms.Length];
            for (var index = 0; index < _terms.Length; index++)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                DecodeTerm(index);
            }

            ImmutableArray<IrTerm> roots = [.. _graph.Roots.Select(Term)];
            var (program, instructions) = DecodeProgram();
            _cancellationToken.ThrowIfCancellationRequested();
            _factory.EnableThreadSafety();
            return new DecodedPortableIrGraph(
                _factory, program, roots, _variables, instructions, _operations);
        }

        private void DecodeRuntimeTypes()
        {
            var runtimeTypes = _graph.RuntimeTypes ?? [];
            Require(!runtimeTypes.IsDefault && runtimeTypes.Distinct().Count() == runtimeTypes.Length,
                "Portable IR runtime types must be distinct.");
            foreach (var index in runtimeTypes)
            {
                var type = Type(index);
                Require(_factory.GetTypeInfo(type).Kind is IrTypeKind.Reference or IrTypeKind.Sequence,
                    "A runtime type is a reference or sequence type.");
                _factory.RegisterRuntimeType(type);
            }
            var conversions = _graph.RuntimeConversions ?? [];
            Require(!conversions.IsDefault, "Portable IR runtime conversions cannot be null.");
            foreach (var conversion in conversions)
            {
                Required(conversion, "runtime conversion");
                Require(runtimeTypes.Contains(conversion.Runtime), "A runtime conversion starts at a runtime type.");
                _factory.RegisterRuntimeConversion(Type(conversion.Runtime), Type(conversion.Target), conversion.Converts);
            }
        }

        private void RequireGraphShape()
        {
            Require(!_graph.Types.IsDefault && !_graph.Identities.IsDefault &&
                !_graph.Variables.IsDefault && !_graph.Members.IsDefault &&
                !_graph.Operations.IsDefault && !_graph.Terms.IsDefault &&
                !_graph.Blocks.IsDefault && !_graph.Roots.IsDefault,
                "Portable IR arrays cannot be null.");
            Require(
                _graph.HasProgram == (_graph.Blocks.Length != 0) &&
                (_graph.HasProgram || _graph.Entry == -1),
                "The portable IR program shape is invalid.");
        }

        private void DecodeTypes()
        {
            Require(_graph.Types.Length >= 4, "Portable IR is missing built-in types.");
            _types = new IrTypeId[_graph.Types.Length];
            _typeState = new byte[_types.Length];
            var builtIns = ImmutableArray.Create(
                (_factory.BooleanType, IrTypeKind.Boolean, "bool"),
                (_factory.IntegerType, IrTypeKind.Integer, "int"),
                (_factory.StringType, IrTypeKind.String, "string"),
                (_factory.ObjectType, IrTypeKind.Reference, "object"));
            for (var index = 0; index < builtIns.Length; index++)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var (id, kind, name) = builtIns[index];
                var row = Required(_graph.Types[index], "type row");
                Require(
                    row.Kind == kind && row.Name == name && row.Element == -1 && !row.ClosedSealedReference && row.ClosedClassBase == null && !row.InterfaceReference && !row.DelegateReference && !row.ValueStruct && row.ClosureFrameFields is null && row.ObjectStorageFields is null && row.ImplementedInterfaces is null &&
                    row.Width == _factory.GetTypeInfo(id).Width && row.Signed == _factory.GetTypeInfo(id).Signed,
                    "Portable IR built-in type metadata is invalid.");
                _types[index] = id;
                _typeState[index] = 2;
            }
            for (var index = builtIns.Length; index < _types.Length; index++)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                DecodeType(index);
            }
        }

        private IrTypeId DecodeType(int index, int depth = 0)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            Check(index, _types.Length, "type");
            if (_typeState[index] == 2)
            {
                return _types[index];
            }

            Require(_typeState[index] != 1, "Portable IR type metadata contains a cycle.");
            Require(depth < MaximumGraphDepth, "Portable IR type depth exceeds the supported limit.");
            _typeState[index] = 1;
            var row = Required(_graph.Types[index], "type row");
            Require(!string.IsNullOrWhiteSpace(row.Name), "Portable IR type metadata is invalid.");
            Require(!row.ClosedSealedReference || row.Kind == IrTypeKind.Reference,
                "Only Total nominal reference types may carry closed sealed certificates.");
            Require(!row.DelegateReference || row.Kind == IrTypeKind.Reference &&
                !row.InterfaceReference && row.ClosedClassBase == null,
                "Only Total nominal delegates may carry delegate certificates.");
            Require(!row.ValueStruct || row.Kind == IrTypeKind.Reference && !row.InterfaceReference &&
                !row.DelegateReference && !row.ClosedSealedReference && row.ClosedClassBase == null &&
                row.ImplementedInterfaces is null && row.ClosureFrameFields is null && row.ObjectStorageFields is null,
                "A value struct cannot also describe reference storage.");
            Require(row.ClosureFrameFields is null || !row.ClosureFrameFields.Value.IsDefault && row.Kind == IrTypeKind.Reference &&
                !row.InterfaceReference && !row.DelegateReference && !row.ClosedSealedReference && row.ClosedClassBase == null &&
                row.ImplementedInterfaces is null && row.ClosureFrameFields.Value.Length is > 0 and <= ResourceAllocationShape.MaximumFields &&
                row.ClosureFrameFields.Value.All(static storage => storage != ResourceStorageKind.Unspecified && Enum.IsDefined(typeof(ResourceStorageKind), storage)),
                "Only Total nominal closure frames may carry valid storage fields.");
            Require(row.ObjectStorageFields is null || !row.ObjectStorageFields.Value.IsDefault && row.Kind == IrTypeKind.Reference &&
                !row.InterfaceReference && !row.DelegateReference && row.ClosureFrameFields is null &&
                row.ClosedClassBase == -1 && row.ObjectStorageFields.Value.Length <= ResourceAllocationShape.MaximumFields &&
                row.ObjectStorageFields.Value.All(static storage => storage != ResourceStorageKind.Unspecified && Enum.IsDefined(typeof(ResourceStorageKind), storage)),
                "Only Total direct nominal classes may carry complete object storage.");
            Require(!row.ValueStruct || row.Kind == IrTypeKind.Reference && !row.InterfaceReference && !row.DelegateReference &&
                !row.ClosedSealedReference && row.ClosedClassBase == null && row.ImplementedInterfaces is null &&
                row.ClosureFrameFields is null && row.ObjectStorageFields is null,
                "Only modeled struct values may carry value struct certificates.");
            Require(row.Element >= -1, "Portable IR type metadata is invalid.");
            var decodedType = row.Kind switch
            {
                IrTypeKind.Integer when row.Element == -1 && row.Width is 8 or 16 or 32 or 64 =>
                    _factory.GetOrCreateIntegerType(row.Width, row.Signed),
                IrTypeKind.Reference when row.Element == -1 =>
                    _factory.GetOrCreateReferenceType(_factory.CreateIdentity(), row.Name),
                IrTypeKind.Sequence => _factory.GetOrCreateSequenceType(
                    _factory.CreateIdentity(), DecodeType(row.Element, depth + 1), row.Name),
                _ => throw Bad("Portable IR contains a non-canonical scalar type.")
            };
            _types[index] = decodedType;
            var info = _factory.GetTypeInfo(_types[index]);
            if (row.ClosedSealedReference)
            { _factory.RegisterClosedSealedReferenceType(_types[index]); }
            if (row.ClosureFrameFields is not null)
            { _factory.RegisterClosureFrameType(_types[index], row.ClosureFrameFields.Value); }
            if (row.ValueStruct)
            { _factory.RegisterValueStructType(_types[index]); }
            if (row.DelegateReference)
            { _factory.RegisterDelegateReferenceType(_types[index]); }
            if (row.ValueStruct)
            { _factory.RegisterValueStructType(_types[index]); }
            if (row.InterfaceReference)
            {
                Require(row.Kind == IrTypeKind.Reference && !row.ClosedSealedReference && row.ClosedClassBase == null,
                    "Only Total nominal interfaces may carry interface certificates.");
                _factory.RegisterInterfaceReferenceType(_types[index]);
            }
            if (row.ClosedClassBase.HasValue)
            {
                Require(row.Kind == IrTypeKind.Reference && row.ClosedClassBase >= -1,
                    "Only Total nominal reference types may carry class certificates.");
                var parent = row.ClosedClassBase == -1 ? (IrTypeId?)null : DecodeType(row.ClosedClassBase.Value, depth + 1);
                Require(!parent.HasValue ||
                    _factory.TryGetClosedClassReferenceBase(parent.Value, out _) &&
                    !_factory.IsClosedSealedReferenceType(parent.Value),
                    "A class certificate requires a certified unsealed base.");
                _factory.RegisterClosedClassReferenceType(_types[index], parent);
            }
            if (row.ObjectStorageFields is { } storage)
            { _factory.RegisterObjectStorageType(_types[index], storage); }
            if (row.ImplementedInterfaces is { } implementedInterfaces)
            {
                Require(row.Kind == IrTypeKind.Reference && !implementedInterfaces.IsDefault && implementedInterfaces.Length is > 0 and <= 128,
                    "Implemented interface metadata requires a bounded nominal reference type.");
                var previous = -1;
                foreach (var implemented in implementedInterfaces)
                {
                    Require(implemented > previous, "Implemented interfaces must be ordered distinct type indices.");
                    var interfaceType = DecodeType(implemented, depth + 1);
                    Require(_factory.IsInterfaceReferenceType(interfaceType), "Implemented interfaces require certified interface types.");
                    _factory.RegisterImplementedReferenceInterface(_types[index], interfaceType);
                    previous = implemented;
                }
            }
            Require(
                info.Kind == row.Kind &&
                info.Width == row.Width && info.Signed == row.Signed &&
                (info.Kind != IrTypeKind.Integer || _factory.GetString(info.Name) == row.Name) &&
                info.ElementType == (row.Element == -1 ? null : _types[row.Element]),
                "Portable IR type metadata is inconsistent.");
            _typeState[index] = 2;
            return _types[index];
        }

        private void DecodeIdentities()
        {
            var identities = ImmutableArray.CreateBuilder<IrIdentityId>(_graph.Identities.Length);
            for (var index = 0; index < _graph.Identities.Length; index++)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                Require(
                    _graph.Identities[index] == index,
                    "Portable IR identities are not canonical.");
                identities.Add(_factory.CreateIdentity());
            }
            _identities = identities.MoveToImmutable();
        }

        private IrMemberId DecodeMember(PortableIrMember row)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            var name = row.Name ?? throw Bad("Portable IR member metadata is invalid.");
            Require(!row.ParameterTypes.IsDefault, "Portable IR member parameters cannot be null.");
            var member = _factory.GetOrCreateMemberSnapshot(
                Item(row.Identity, _identities, "identity"),
                Type(row.DeclaringType), name,
                Type(row.ReturnType), row.IsStatic, row.ParameterTypes.Select(Type).ToImmutableArray());
            Require(!_distinctMembers.Contains(member), "Portable IR member equality partitions collapse.");
            _distinctMembers.Add(member);
            return member;
        }

        private IrTerm DecodeTerm(int index, int depth = 0)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            Check(index, _terms.Length, "term");
            if (_termState[index] == 2)
            {
                return _terms[index]!;
            }

            Require(_termState[index] != 1, "Portable IR terms contain a cycle.");
            Require(depth < MaximumGraphDepth, "Portable IR term depth exceeds the supported limit.");
            _termState[index] = 1;
            var row = Required(_graph.Terms[index], "term row");
            Require(!row.Items.IsDefault, "Portable IR term metadata is invalid.");
            RequireCanonicalTermSlots(row);
            var term = DecodeTermRow(row, depth);
            Require(
                term.Kind == row.Kind &&
                term.Type == Type(row.Type) &&
                !_distinctTerms.Contains(term.Id),
                "Portable IR term equality or type metadata is inconsistent.");
            _distinctTerms.Add(term.Id);
            _terms[index] = term;
            _termState[index] = 2;
            return term;
        }

        private (IrProgram? Program, ImmutableArray<IrInstruction> Instructions) DecodeProgram()
        {
            if (!_graph.HasProgram)
            {
                return (null, []);
            }

            var builder = new IrProgramBuilder(_factory);
            var blockBuilder = ImmutableArray.CreateBuilder<IrBlockId>();
            for (var index = 0; index < _graph.Blocks.Length; index++)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                var row = Required(_graph.Blocks[index], "block row");
                Require(!row.Instructions.IsDefault, "Portable IR instruction arrays cannot be null.");
                RequireCanonicalOptionalText(row.Name, "block name");
                blockBuilder.Add(builder.CreateBlock(row.Name));
            }
            var blocks = blockBuilder.ToImmutable();
            builder.SetEntry(Block(_graph.Entry, blocks));
            var instructions = ImmutableArray.CreateBuilder<IrInstruction>();
            for (var index = 0; index < _graph.Blocks.Length; index++)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                foreach (var row in _graph.Blocks[index].Instructions)
                {
                    _cancellationToken.ThrowIfCancellationRequested();
                    instructions.Add(Instruction(builder, blocks[index], blocks, row));
                }
            }

            return (builder.Build(), instructions.ToImmutable());
        }

        private IrInstruction Instruction(
            IrProgramBuilder builder, IrBlockId block, ImmutableArray<IrBlockId> blocks,
            PortableIrInstruction? row)
        {
            RepositoryParameterGuard.RequireInitialized(blocks.IsDefault, nameof(blocks), "Array must be initialized.");
            RepositoryParameterGuard.ThrowIfInvalid(block.IsDefault, nameof(block));
            _cancellationToken.ThrowIfCancellationRequested();
            row = Required(row, "instruction row");
            Require(!row.Items.IsDefault, "Portable IR instruction metadata is invalid.");
            RequireCanonicalInstructionSlots(row);
            if (row.Kind == IrInstructionKind.Havoc)
            {
                RequireCanonicalVariableIndices(row.Items!);
            }
            return DecodeInstructionRow(builder, block, blocks, row);
        }

        private IrLocation Location(IrProgramBuilder builder, PortableIrLocation? row)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            row = Required(row, "location row");
            Require(!row.Items.IsDefault, "Portable IR location metadata is invalid.");
            RequireCanonicalLocationSlots(row);
            var location = DecodeLocationRow(builder, row);
            Require(
                location.Type == Type(row.Type),
                "Portable IR location type metadata is inconsistent.");
            return location;
        }

        private ImmutableArray<TResult> DecodeRows<TRow, TResult>(
            ImmutableArray<TRow> rows,
            string kind,
            Func<TRow, TResult> decode) where TRow : class
        {
            var result = ImmutableArray.CreateBuilder<TResult>();
            for (var index = 0; index < rows.Length; index++)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                result.Add(decode(Required(rows[index], $"{kind} row")));
            }

            return result.ToImmutable();
        }

        private OperationId DecodeOperation(PortableIrOperation row)
        {
            _cancellationToken.ThrowIfCancellationRequested();
            RequireCanonicalOptionalText(row.Description, "operation description");
            var operation = _factory.CreateOperation(row.Description, row.SourceSpan is { } span
                ? new IrSourceSpan(span.Document, span.Start, span.Length, span.Line, span.Column) : null);
            if (row.RuntimeType is { } runtime)
            {
                var type = Type(runtime);
                Require(_factory.RuntimeTypeTag(type) != 0, "An allocation's runtime type must be a runtime type.");
                _factory.RegisterAllocationRuntimeType(operation, type);
            }
            return operation;
        }

        private static void RequireCanonicalOptionalText(string? value, string kind)
        {
            Require(
                value == null || !string.IsNullOrWhiteSpace(value),
                $"Portable IR {kind} cannot be whitespace.");
        }

        private void RequireCanonicalVariableIndices(ImmutableArray<int> indices)
        {
            RepositoryParameterGuard.RequireInitialized(indices.IsDefault, nameof(indices), "Array must be initialized.");
            var previous = -1;
            foreach (var index in indices)
            {
                _cancellationToken.ThrowIfCancellationRequested();
                Check(index, _variables.Length, "variable");
                Require(
                    index > previous,
                    "Portable IR havoc variables are not canonical.");
                previous = index;
            }
        }

        private static T Required<T>(T? value, string kind) where T : class
        {
            return value ?? throw Bad($"Portable IR {kind}s cannot be null.");
        }

        private IrTypeId Type(int index)
        {
            Check(index, _types.Length, "type");
            return DecodeType(index);
        }

        private IrVarId Variable(int index)
        {
            return Item(index, _variables, "variable");
        }

        private IrMemberId Member(int index)
        {
            return Item(index, _members, "member");
        }

        private OperationId Operation(int index)
        {
            return Item(index, _operations, "operation");
        }

        private IrTerm Term(int index)
        {
            return DecodeTerm(index);
        }

        private IrTerm? OptionalTerm(int index, int depth = 0)
        {
            Require(index >= -1, "Portable IR contains an invalid optional term index.");
            return index == -1 ? null : DecodeTerm(index, depth + 1);
        }

        private IrVarId? OptionalVariable(int index)
        {
            Require(index >= -1, "Portable IR contains an invalid optional variable index.");
            return index == -1 ? null : Variable(index);
        }

        private static IrBlockId Block(int index, ImmutableArray<IrBlockId> blocks)
        {
            RepositoryParameterGuard.RequireInitialized(blocks.IsDefault, nameof(blocks), "Array must be initialized.");
            return Item(index, blocks, "block");
        }

        private static T Item<T>(int index, ImmutableArray<T> values, string kind)
        {
            RepositoryParameterGuard.RequireInitialized(values.IsDefault, nameof(values), "Array must be initialized.");
            Check(index, values.Length, kind);
            return values[index];
        }

        private static void Check(int index, int length, string kind)
        {
            Require(
                index >= 0 && index < length,
                $"Portable IR references an invalid {kind} index.");
        }
    }
}
