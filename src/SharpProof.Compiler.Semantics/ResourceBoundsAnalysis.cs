using System.Numerics;

namespace SharpProof.Compiler.Semantics;

internal sealed partial class ResourceBoundsAnalysis
{
    internal sealed record Bound
    {
        internal ResourceExpression Expression { get; }
        internal ResourceExpression Lower { get; }
        internal string Text => Expression.ToDisplayString();
        internal BigInteger? Constant => Expression.Constant;
        internal BigInteger? Maximum => Expression.Maximum;
        internal Bound(ResourceExpression expression, ResourceExpression? lower = null)
        {
            Expression = ArgumentNullGuard.NotNull(expression, nameof(expression));
            Lower = lower ?? expression;
        }
        internal static readonly Bound Zero = Number(0);
        internal static readonly Bound One = Number(1);
        internal static Bound Number(BigInteger value)
        {
            return new(ResourceExpression.Literal(value));
        }
        internal static Bound NonNegativeNumber(BigInteger value)
        {
            return Number(BigInteger.Max(0, value));
        }
        internal static Bound Parameter(IParameterSymbol parameter, ResourceInputKind kind)
        {
            parameter = ArgumentNullGuard.NotNull(parameter, nameof(parameter));
            var maximum = kind == ResourceInputKind.NonNegativeScalar && parameter.Type.SpecialType == SpecialType.System_Int64
                ? new BigInteger(long.MaxValue) : new BigInteger(int.MaxValue);
            return new(ResourceExpression.InputSize(new ResourceInput(parameter.Ordinal, kind, parameter.Name, maximum)));
        }
        internal static Bound Add(Bound left, Bound right)
        {
            left = ArgumentNullGuard.NotNull(left, nameof(left));
            right = ArgumentNullGuard.NotNull(right, nameof(right));
            return new(ResourceExpression.Add(left.Expression, right.Expression), ResourceExpression.Add(left.Lower, right.Lower));
        }
        internal static Bound Multiply(Bound left, Bound right)
        {
            left = ArgumentNullGuard.NotNull(left, nameof(left));
            right = ArgumentNullGuard.NotNull(right, nameof(right));
            return new(ResourceExpression.Multiply(left.Expression, right.Expression), ResourceExpression.Multiply(left.Lower, right.Lower));
        }
        internal static Bound Max(Bound left, Bound right)
        {
            left = ArgumentNullGuard.NotNull(left, nameof(left));
            right = ArgumentNullGuard.NotNull(right, nameof(right));
            return new(ResourceExpression.Max(left.Expression, right.Expression), ResourceExpression.Max(left.Lower, right.Lower));
        }
    }

    internal sealed record Cost
    {
        internal Bound LoopIterations { get; }
        internal Bound Arrays { get; }
        internal Bound Elements { get; }
        internal ResourceProgram Program { get; }
        internal Cost(Bound loopIterations, Bound arrays, Bound elements, ResourceProgram program)
        {
            LoopIterations = ArgumentNullGuard.NotNull(loopIterations, nameof(loopIterations));
            Arrays = ArgumentNullGuard.NotNull(arrays, nameof(arrays));
            Elements = ArgumentNullGuard.NotNull(elements, nameof(elements));
            Program = ArgumentNullGuard.NotNull(program, nameof(program));
        }
        internal static readonly Cost Zero = new(Bound.Zero, Bound.Zero, Bound.Zero, ResourceProgram.Zero);
        internal static Cost ProgramOnly(ResourceProgram program)
        {
            program = ArgumentNullGuard.NotNull(program, nameof(program));
            return new(Bound.Zero, Bound.Zero, Bound.Zero, program);
        }
        internal Cost Add(Cost other)
        {
            other = ArgumentNullGuard.NotNull(other, nameof(other));
            return new(Bound.Add(LoopIterations, other.LoopIterations),
                Bound.Add(Arrays, other.Arrays), Bound.Add(Elements, other.Elements), ResourceProgram.Sequence(Program, other.Program));
        }
        internal Cost Max(Cost other)
        {
            other = ArgumentNullGuard.NotNull(other, nameof(other));
            return new(Bound.Max(LoopIterations, other.LoopIterations),
                Bound.Max(Arrays, other.Arrays), Bound.Max(Elements, other.Elements), ResourceProgram.Choice(Program, other.Program));
        }
        internal Cost Scale(Bound count, ResourceLoopRank rank, ResourceRepeatKind kind)
        {
            count = ArgumentNullGuard.NotNull(count, nameof(count));
            rank = ArgumentNullGuard.NotNull(rank, nameof(rank));
            var entries = kind == ResourceRepeatKind.Loop ? Bound.Add(Bound.One, LoopIterations) : LoopIterations;
            return new(Bound.Multiply(count, entries),
                Bound.Multiply(count, Arrays), Bound.Multiply(count, Elements), ResourceProgram.Repeat(rank, kind, Program));
        }
    }

    internal sealed record Result(Cost? Bounds, string? UnknownReason)
    {
        internal bool Proven => Bounds is not null;
        internal ImmutableArray<string> Assumptions { get; init; } = [];
    }

    private readonly CancellationToken _cancellation;
    private readonly Dictionary<ISymbol, Bound> _counters = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ISymbol, Bound> _localProgress = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<ISymbol, BigInteger> _localInitialConstants = new(SymbolEqualityComparer.Default);
    private readonly Dictionary<IParameterSymbol, Bound?> _argumentBounds = new(SymbolEqualityComparer.Default);
    private readonly HashSet<ISymbol> _activeMethods = new(SymbolEqualityComparer.Default);
    private readonly HashSet<string> _assumptions = new(StringComparer.Ordinal);
    private ResolvedApiSpecTable? _resourceSpecifications;
    private CSharpInvocationEmissionPolicy? _resourceEmission;
    private readonly Compilation? _compilation;
    private string? _unknown;
    private readonly Dictionary<IMethodSymbol, RootParameterClosurePlan> _rootClosures = new(SymbolEqualityComparer.Default);
    private const int MaximumDepth = 128;
    private int _remaining = 4096;

    private ResourceBoundsAnalysis(Compilation? compilation, CancellationToken cancellation)
    {
        _cancellation = cancellation;
        _compilation = compilation;
    }

    internal static Result Analyze(IMethodSymbol method, IOperation? body, CancellationToken cancellation)
    {
        ArgumentNullGuard.NotNull(method, nameof(method));
        cancellation.ThrowIfCancellationRequested();
        if (method.IsAsync || method.IsVirtual || method.IsAbstract || method.IsExtern ||
            method.ReturnsByRef || method.ReturnsByRefReadonly ||
            (!SupportedType(method.ReturnType) && !method.ReturnsVoid) ||
            method.Parameters.Any(parameter => parameter.RefKind != RefKind.None || string.IsNullOrEmpty(parameter.Name) || !SupportedType(parameter.Type)))
        {
            return new(null, "UnsupportedCallable");
        }
        if (body is null)
        {
            return new(null, "MissingBody");
        }
        if (HasStaticConstructors(method.ContainingType))
        {
            return new(null, "EntryTypeInitializationUnknown");
        }
        return AnalyzeInputModel(method, body, cancellation);
    }

    private static Result AnalyzeCase(IMethodSymbol method, IOperation body, CancellationToken cancellation,
        IParameterSymbol? modeledBoolean = null, bool modeledValue = false)
    {
        method = ArgumentNullGuard.NotNull(method, nameof(method));
        body = ArgumentNullGuard.NotNull(body, nameof(body));
        var analysis = new ResourceBoundsAnalysis(body.SemanticModel?.Compilation, cancellation)
        {
            _modeledBoolean = modeledBoolean,
            _modeledBooleanValue = modeledValue
        };
        analysis._activeMethods.Add(method);
        try
        {
            var cost = analysis.CallableBody(method, body, 0);
            if (ExceedsTextBudget(cost))
            { analysis._unknown ??= "AnalysisBudgetExceeded"; }
            return analysis._unknown is { } reason ? new(null, reason) : new(cost, null)
            {
                Assumptions = [.. analysis._assumptions.OrderBy(static value => value, StringComparer.Ordinal)]
            };
        }
        catch (ResourceExpressionLimitException)
        {
            return new(null, "AnalysisBudgetExceeded");
        }
    }

    private static bool Primitive(ITypeSymbol? type)
    {
        return (CSharpOperationSemantics.IsScalar(type) && !CSharpOperationSemantics.IsEnum(type)) ||
            type?.SpecialType is SpecialType.System_Single or SpecialType.System_Double;
    }

    private static ResourceStorageKind Storage(ITypeSymbol type)
    {
        type = ArgumentNullGuard.NotNull(type, nameof(type));
        var storage = ResourceStorageKinds.Primitive(type.SpecialType, includeFloatingPoint: true);
        return storage != ResourceStorageKind.Unspecified ? storage
            : throw new InvalidOperationException("Unsupported primitive array storage.");
    }

    private static bool SupportedType(ITypeSymbol type)
    {
        type = ArgumentNullGuard.NotNull(type, nameof(type));
        return Primitive(type) || type.IsReferenceType;
    }

    private static bool IsCounterInteger(SpecialType type)
    {
        return type is SpecialType.System_Int32 or SpecialType.System_Int64;
    }

    private static int CounterIntegerWidth(SpecialType type)
    {
        return type == SpecialType.System_Int32 ? 32 : 64;
    }

    private static BigInteger CounterIntegerMaximum(SpecialType type)
    {
        return type == SpecialType.System_Int32 ? new BigInteger(int.MaxValue) : new BigInteger(long.MaxValue);
    }

    private static bool HasStaticConstructors(INamedTypeSymbol type)
    {
        type = ArgumentNullGuard.NotNull(type, nameof(type));
        return !type.StaticConstructors.IsEmpty;
    }

    private bool BudgetExhausted(int depth)
    {
        return --_remaining < 0 || depth > MaximumDepth;
    }

    private static bool ExceedsTextBudget(Cost cost)
    {
        cost = ArgumentNullGuard.NotNull(cost, nameof(cost));
        return cost.LoopIterations.Text.Length + cost.Arrays.Text.Length + cost.Elements.Text.Length > ResourceExpression.MaximumTextLength;
    }

    private Cost Unknown(string reason)
    {
        reason = ArgumentNullGuard.NotNull(reason, nameof(reason));
        _unknown ??= reason;
        return Cost.Zero;
    }

    private Cost Visit(IOperation operation, int depth)
    {
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        _cancellation.ThrowIfCancellationRequested();
        if (_unknown is not null)
        { return Cost.Zero; }
        if (BudgetExhausted(depth))
        { return Unknown("AnalysisBudgetExceeded"); }
        Cost result;
        switch (operation)
        {
            case IBlockOperation block:
                result = Sequence(block.Operations, depth);
                break;
            case IVariableDeclarationGroupOperation group:
                result = Sequence(group.Declarations, depth);
                break;
            case IVariableDeclarationOperation declaration:
                result = Sequence(declaration.Declarators, depth);
                break;
            case IVariableDeclaratorOperation variable:
                ForgetLocalProgress(variable.Symbol);
                if (IsCounterInteger(variable.Symbol.Type.SpecialType) &&
                    variable.Initializer is { } progressInitializer)
                {
                    var constant = IntegerConstant(progressInitializer.Value);
                    if (constant is { } exact)
                    { _localInitialConstants[variable.Symbol] = exact; }
                    var progress = constant is { } integer ? Bound.NonNegativeNumber(integer) : Size(progressInitializer.Value, charged: true);
                    if (progress is not null)
                    { _localProgress[variable.Symbol] = progress; }
                }
                result = variable.Symbol.RefKind != RefKind.None || !SupportedType(variable.Symbol.Type)
                    ? Unknown("UnsupportedLocal")
                    : variable.Initializer is { } variableInitializer ? Visit(variableInitializer, depth + 1) : Cost.Zero;
                break;
            case IVariableInitializerOperation initializer:
                result = Visit(initializer.Value, depth + 1);
                break;
            case IExpressionStatementOperation expression:
                result = Visit(expression.Operation, depth + 1);
                break;
            case IReturnOperation returned:
                result = returned.ReturnedValue is { } value ? Visit(value, depth + 1) : Cost.Zero;
                break;
            case IForLoopOperation loop:
                result = Sequence(loop.Before, depth);
                if (_unknown is null)
                { result = result.Add(Loop(loop.Condition, BodyOperations(loop.Body).AddRange(loop.AtLoopBottom), depth)); }
                break;
            case IWhileLoopOperation loop:
                result = loop.ConditionIsTop && !loop.ConditionIsUntil
                    ? Loop(loop.Condition, BodyOperations(loop.Body), depth) : Unknown("UnsupportedLoop");
                break;
            case IInvocationOperation invocation:
                result = Call(invocation, depth);
                break;
            case IConditionalOperation modeled when !modeled.IsRef && FixedBoolean(modeled.Condition) is { } selected:
                result = Visit(modeled.Condition, depth + 1).Add(selected ? Visit(modeled.WhenTrue, depth + 1)
                    : modeled.WhenFalse is { } other ? Visit(other, depth + 1) : Cost.Zero);
                break;
            case IConditionalOperation conditional when !conditional.IsRef:
                result = Visit(conditional.Condition, depth + 1).Add(
                    Visit(conditional.WhenTrue, depth + 1).Max(
                        conditional.WhenFalse is { } alternative ? Visit(alternative, depth + 1) : Cost.Zero));
                break;
            case IAnonymousFunctionOperation anonymous when _rootClosures.Values.Any(closure => SymbolEqualityComparer.Default.Equals(closure.Lambda, anonymous.Symbol)):
                result = Cost.ProgramOnly(ResourceProgram.Managed(ResourceAllocationShape.Delegate()));
                break;
            case IDelegateCreationOperation delegateCreation:
                result = DelegateCreation(delegateCreation, depth);
                break;
            case IObjectCreationOperation creation:
                result = ObjectCreation(creation, depth);
                break;
            case IFieldReferenceOperation field when !field.Field.IsStatic:
                result = field.Instance is { } receiver ? Visit(receiver, depth + 1) : Unknown("MissingFieldReceiver");
                break;
            case IInstanceReferenceOperation:
            case ILiteralOperation { ConstantValue.HasValue: true, ConstantValue.Value: null }:
            case IDefaultValueOperation { Type.IsReferenceType: true }:
                result = Cost.Zero;
                break;
            case IArrayCreationOperation array when array.Type is IArrayTypeSymbol { Rank: 1, IsSZArray: true } type &&
                Primitive(type.ElementType) && (array.Parent is not IArgumentOperation input || !TotalSourceCallSession.IsEmptyParamsArray(input)):
                var size = Size(array, charged: true);
                if (size is null)
                { return Unknown("UnsupportedAllocationSize"); }
                var allocation = ResourceProgram.TypedArray(ResourceAllocationShape.Array(Storage(type.ElementType), size.Expression), size.Lower);
                result = new Cost(Bound.Zero, Bound.One, size, allocation).Add(Sequence(array.Initializer?.ElementValues ?? [], depth));
                break;
            case ISimpleAssignmentOperation { IsRef: false, Target: IDiscardOperation } discarded:
                result = Visit(discarded.Value, depth + 1);
                break;
            case ISimpleAssignmentOperation assignment when !assignment.IsRef:
                result = Writable(assignment.Target)
                    ? Visit(assignment.Target, depth + 1).Add(Visit(assignment.Value, depth + 1))
                    : Unknown("UnstableInputOrCounter");
                break;
            case ICompoundAssignmentOperation assignment when assignment.OperatorMethod is null &&
                Primitive(assignment.Type) && !assignment.InConversion.IsUserDefined && !assignment.OutConversion.IsUserDefined:
                result = Writable(assignment.Target)
                    ? Visit(assignment.Target, depth + 1).Add(Visit(assignment.Value, depth + 1))
                    : Unknown("UnstableInputOrCounter");
                break;
            case IIncrementOrDecrementOperation increment when increment.OperatorMethod is null && Primitive(increment.Type):
                result = Writable(increment.Target) ? Visit(increment.Target, depth + 1) : Unknown("UnstableInputOrCounter");
                break;
            case IBinaryOperation binary when binary.OperatorMethod is null && Primitive(binary.Type):
                result = Visit(binary.LeftOperand, depth + 1).Add(Visit(binary.RightOperand, depth + 1));
                if (binary.OperatorKind is BinaryOperatorKind.ConditionalAnd or BinaryOperatorKind.ConditionalOr)
                { result = new(result.LoopIterations, result.Arrays, result.Elements, ResourceProgram.UpperEnvelope(result.Program)); }
                break;
            case IUnaryOperation unary when unary.OperatorMethod is null && Primitive(unary.Type):
                result = Visit(unary.Operand, depth + 1);
                break;
            case IConversionOperation boxing when CSharpOperationSemantics.IsScalarBoxing(boxing):
                result = Visit(boxing.Operand, depth + 1).Add(Cost.ProgramOnly(
                    ResourceProgram.Managed(ResourceAllocationShape.Box(Storage(boxing.Operand.Type!)))));
                break;
            case IConversionOperation conversion when !conversion.Conversion.IsUserDefined &&
                (conversion.Conversion.IsIdentity || conversion.Conversion.IsNumeric || conversion.Conversion.IsReference || conversion.Operand.ConstantValue is { HasValue: true, Value: null }) &&
                conversion.Type is { } converted && SupportedType(converted):
                result = Visit(conversion.Operand, depth + 1);
                break;
            case IArrayElementReferenceOperation element when Primitive(element.Type):
                result = Visit(element.ArrayReference, depth + 1).Add(Sequence(element.Indices, depth));
                break;
            case IPropertyReferenceOperation property when IsSequenceLength(property):
                result = Visit(property.Instance!, depth + 1);
                break;
            case IPropertyReferenceOperation
                {
                    Instance: { } instance, Arguments.IsEmpty: true,
                    Property: { IsStatic: false, GetMethod: { IsExtern: false, RefKind: RefKind.None } getter }
                } property when CSharpOperationSemantics.GetterField(property.Property) != null:
                result = Visit(instance, depth + 1).Add(WithActivation(getter, null, Cost.Zero));
                break;
            case ILocalReferenceOperation local when SupportedType(local.Local.Type):
            case IParameterReferenceOperation parameter when SupportedType(parameter.Parameter.Type):
            case ILiteralOperation literal when literal.Type is { } literalType && SupportedType(literalType):
            case IEmptyOperation:
                result = Cost.Zero;
                break;
            default:
                result = Unknown("UnsupportedOperation:" + operation.Kind);
                break;
        }
        return ExceedsTextBudget(result)
            ? Unknown("AnalysisBudgetExceeded") : result;
    }

    private Cost Sequence(IEnumerable<IOperation> operations, int depth)
    {
        operations = ArgumentNullGuard.NotNull(operations, nameof(operations));
        var result = Cost.Zero;
        foreach (var operation in operations)
        {
            result = result.Add(Visit(operation, depth + 1));
            if (_unknown is not null)
            { break; }
            if (ExceedsTextBudget(result))
            { return Unknown("AnalysisBudgetExceeded"); }
        }
        return result;
    }

    private void ForgetLocalProgress(ILocalSymbol local)
    {
        local = ArgumentNullGuard.NotNull(local, nameof(local));
        _localProgress.Remove(local);
        _localInitialConstants.Remove(local);
    }

    private bool Writable(IOperation target)
    {
        target = ArgumentNullGuard.NotNull(target, nameof(target));
        if (target is ILocalReferenceOperation written)
        {
            ForgetLocalProgress(written.Local);
        }
        return target switch
        {
            ILocalReferenceOperation local => local.Local.RefKind == RefKind.None && !_counters.ContainsKey(local.Local),
            IArrayElementReferenceOperation element => Primitive(element.Type),
            IFieldReferenceOperation field => !field.Field.IsStatic,
            _ => false
        };
    }

    private static bool IsSequenceLength(IPropertyReferenceOperation property)
    {
        property = ArgumentNullGuard.NotNull(property, nameof(property));
        return property.Type?.SpecialType == SpecialType.System_Int32 &&
            property.Instance?.Type is not IArrayTypeSymbol { IsSZArray: false } &&
            CompilerIdentityBridge.IsIntrinsicSequenceLength(property);
    }

    private Bound? Size(IOperation operation, bool charged = false)
    {
        operation = ArgumentNullGuard.NotNull(operation, nameof(operation));
        return operation switch
        {
            ILiteralOperation { ConstantValue: { HasValue: true, Value: int value } } => Bound.NonNegativeNumber(value),
            ILiteralOperation { ConstantValue: { HasValue: true, Value: long value } } => Bound.NonNegativeNumber(value),
            IUnaryOperation
            {
                OperatorKind: UnaryOperatorKind.Minus, OperatorMethod: null,
                Operand: ILiteralOperation, ConstantValue: { HasValue: true, Value: int value }
            } => Bound.NonNegativeNumber(value),
            IParameterReferenceOperation parameter when _argumentBounds.TryGetValue(parameter.Parameter, out var argument) => argument,
            IParameterReferenceOperation { Parameter: { Type: IArrayTypeSymbol } arrayParameter } =>
                Bound.Parameter(arrayParameter, ResourceInputKind.ArrayLength),
            IParameterReferenceOperation { Parameter: { Type.SpecialType: SpecialType.System_String } stringParameter } =>
                Bound.Parameter(stringParameter, ResourceInputKind.StringLength),
            IParameterReferenceOperation parameter when IsCounterInteger(parameter.Parameter.Type.SpecialType) =>
                Bound.Parameter(parameter.Parameter, ResourceInputKind.NonNegativeScalar),
            { Type.SpecialType: SpecialType.System_String, ConstantValue: { HasValue: true } constant } =>
                constant.Value is string text ? Bound.Number(text.Length) : constant.Value is null ? Bound.Zero : null,
            IPropertyReferenceOperation { Instance: { } instance } property when IsSequenceLength(property) => Size(instance, charged),
            IArrayCreationOperation { DimensionSizes.Length: 1 } array when charged => Size(array.DimensionSizes[0]),
            ILocalReferenceOperation local when _counters.TryGetValue(local.Local, out var bound) => bound,
            IConversionOperation conversion when conversion.Conversion.IsNumeric && !conversion.Conversion.IsUserDefined &&
                conversion.Type?.SpecialType == SpecialType.System_Int64 &&
                conversion.Operand.Type?.SpecialType == SpecialType.System_Int32 => Size(conversion.Operand, charged),
            _ => null
        };
    }
}
