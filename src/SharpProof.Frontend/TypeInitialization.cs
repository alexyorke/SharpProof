using System.Collections.Concurrent;
using System.Runtime.CompilerServices;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;

namespace SharpProof.Frontend;

internal enum InitializationEffect
{
    None,
    FreshValues,
    Effectful
}

internal static class TypeInitialization
{
    private const int MaximumWork = 4096;

    private sealed class Results
    {
        internal ConcurrentDictionary<INamedTypeSymbol, InitializationEffect> Types { get; } = new(SymbolEqualityComparer.Default);
        internal ConcurrentDictionary<INamedTypeSymbol, InitializationEffect> DeclaringTypes { get; } = new(SymbolEqualityComparer.Default);
        internal ConcurrentDictionary<INamedTypeSymbol, InitializationEffect> ThreadStaticDeclaringTypes { get; } = new(SymbolEqualityComparer.Default);
        internal ConcurrentDictionary<IFieldSymbol, InitializedStatic?> Statics { get; } = new(SymbolEqualityComparer.Default);
        internal ConcurrentDictionary<IFieldSymbol, bool> ImmutableStatics { get; } = new(SymbolEqualityComparer.Default);
    }

    private static readonly ConditionalWeakTable<Compilation, Results> Cache = new();

    internal static InitializationEffect Classify(CSharpCompilation compilation, INamedTypeSymbol type,
        CancellationToken cancellationToken, bool includeContainingTypes = true, bool admitThreadStaticFields = false)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        type = RepositoryParameterGuard.NotNull(type, nameof(type));
        var cache = Cache.GetValue(compilation, static _ => new());
        var results = admitThreadStaticFields ? cache.ThreadStaticDeclaringTypes
            : includeContainingTypes ? cache.Types : cache.DeclaringTypes;
        if (results.TryGetValue(type, out var known))
        { return known; }
        var classifier = new TypeInitializerClassifier(compilation, cancellationToken, admitThreadStaticFields);
        var effect = InitializationEffect.None;
        for (var current = type; current != null && effect != InitializationEffect.Effectful;
            current = includeContainingTypes ? current.ContainingType : null)
        { effect = Max(effect, classifier.Classify(current)); }
        return results.GetOrAdd(type, effect);
    }

    internal static InitializedStatic? InitializedStatic(CSharpCompilation compilation, IFieldSymbol field,
        CancellationToken cancellationToken)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        field = RepositoryParameterGuard.NotNull(field, nameof(field)).OriginalDefinition;
        if (!TypeInitializerClassifier.IsInitializedOnly(field))
        { return null; }
        var results = Cache.GetValue(compilation, static _ => new()).Statics;
        if (results.TryGetValue(field, out var known))
        { return known; }
        var value = new ClosedInitializerEvaluator(compilation, cancellationToken).ReadInitializedStatic(field);
        return results.GetOrAdd(field, value);
    }

    internal static bool HoldsImmutableValue(CSharpCompilation compilation, IFieldSymbol field,
        CancellationToken cancellationToken)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        field = RepositoryParameterGuard.NotNull(field, nameof(field)).OriginalDefinition;
        if (!TypeInitializerClassifier.IsInitializedOnly(field) || !field.Type.IsReferenceType || field.Type is IArrayTypeSymbol)
        { return false; }
        var results = Cache.GetValue(compilation, static _ => new()).ImmutableStatics;
        if (results.TryGetValue(field, out var known))
        { return known; }
        var immutable = CheckImmutableValue(compilation, field, cancellationToken);
        return results.GetOrAdd(field, immutable);
    }

    private static bool CheckImmutableValue(CSharpCompilation compilation, IFieldSymbol field,
        CancellationToken cancellationToken)
    {
        var declared = field.AssociatedSymbol is IPropertySymbol property ? (ISymbol)property : field;
        if (declared.DeclaringSyntaxReferences.Length != 1 ||
            Initializer(compilation, declared.DeclaringSyntaxReferences[0], cancellationToken) is not { } initializer ||
            !IsImmutableValue(compilation, initializer.Value, field, cancellationToken))
        { return false; }
        foreach (var member in field.ContainingType.GetMembers())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (!member.IsStatic || member is IFieldSymbol { IsConst: true } ||
                member is IMethodSymbol { MethodKind: not MethodKind.StaticConstructor })
            { continue; }
            foreach (var reference in member.DeclaringSyntaxReferences)
            {
                var operation = member is IMethodSymbol
                    ? Host.CompilationModelProvider.GetSemanticModel(compilation, reference.SyntaxTree)
                        .GetOperation(reference.GetSyntax(cancellationToken), cancellationToken)
                    : Initializer(compilation, reference, cancellationToken);
                if (operation != null && operation.Descendants().Any(child => MayStore(child, field, declared)))
                { return false; }
            }
        }
        return true;
    }

    private static ISymbolInitializerOperation? Initializer(CSharpCompilation compilation, SyntaxReference reference,
        CancellationToken cancellationToken)
    {
        var syntax = reference.GetSyntax(cancellationToken);
        var clause = InstanceInitializerClauses.MemberInitializerClause(syntax);
        return clause == null ? null
            : Host.CompilationModelProvider.GetSemanticModel(compilation, reference.SyntaxTree)
                .GetOperation(clause, cancellationToken) as ISymbolInitializerOperation;
    }

    private static bool IsImmutableValue(CSharpCompilation compilation, IOperation value, IFieldSymbol field,
        CancellationToken cancellationToken)
    {
        if (value.ConstantValue.HasValue)
        { return value.ConstantValue.Value is null or string; }
        switch (value)
        {
            case IConversionOperation { OperatorMethod: null, IsTryCast: false } conversion
                when !conversion.GetConversion().IsUserDefined:
                var converted = conversion.GetConversion();
                if (converted.IsBoxing)
                {
                    return conversion.Operand.ConstantValue.HasValue && conversion.Operand.Type is { } operandType &&
                        (CSharpOperationSemantics.IsScalar(operandType) || operandType.TypeKind == TypeKind.Enum ||
                            operandType.SpecialType is SpecialType.System_Char or SpecialType.System_Single or SpecialType.System_Double);
                }
                return converted.IsImplicit && (converted.IsIdentity || converted.IsReference ||
                    converted.IsObjectCreation && conversion.Operand is IObjectCreationOperation &&
                    SymbolEqualityComparer.Default.Equals(conversion.Type, conversion.Operand.Type)) &&
                    IsImmutableValue(compilation, conversion.Operand, field, cancellationToken);
            case IObjectCreationOperation creation:
                return CSharpOperationSemantics.IsCoreObjectCreation(creation) ||
                    new TypeInitializerClassifier(compilation, cancellationToken).IsImmutableConstruction(creation, field);
            default:
                return false;
        }
    }

    private static bool MayStore(IOperation operation, IFieldSymbol field, ISymbol declared)
    {
        var named = operation switch
        {
            IFieldReferenceOperation reference => SymbolEqualityComparer.Default.Equals(reference.Field.OriginalDefinition, field),
            IPropertyReferenceOperation reference => SymbolEqualityComparer.Default.Equals(reference.Property.OriginalDefinition, declared),
            _ => false
        };
        if (!named)
        { return false; }
        return operation.Parent switch
        {
            IAssignmentOperation assignment => assignment.Target == operation,
            IIncrementOrDecrementOperation or IAddressOfOperation or ITupleOperation or IDeconstructionAssignmentOperation => true,
            IArgumentOperation argument => argument.Parameter is not { RefKind: RefKind.None },
            _ => operation.Syntax.Parent is RefExpressionSyntax
        };
    }

    internal static bool CanLoadArrayElement(CSharpCompilation compilation, ITypeSymbol elementType, CancellationToken cancellationToken)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        elementType = RepositoryParameterGuard.NotNull(elementType, nameof(elementType));
        return new TypeInitializerClassifier(compilation, cancellationToken).IsLoadedType(elementType);
    }

    // The runtime boxes a static struct that holds references when it first prepares the type.
    internal static bool IsBoxedStatic(ISymbol member)
    {
        return member is IFieldSymbol { IsStatic: true, IsConst: false, Type: { IsReferenceType: false, IsUnmanagedType: false } };
    }

    internal static bool CanEvaluateFrameworkCreation(CSharpCompilation compilation, IObjectCreationOperation creation,
        CancellationToken cancellationToken)
    {
        var classifier = new TypeInitializerClassifier(compilation, cancellationToken);
        return classifier.TryFrameworkCreation(creation, out var stored) && stored.All(IsInitializerDelegate) &&
            creation.Type is INamedTypeSymbol type && type.TypeArguments.All(classifier.IsLoadedType);
    }

    private static bool IsInitializerDelegate(IOperation operation)
    {
        return operation is IDelegateCreationOperation
        {
            Target: IAnonymousFunctionOperation or IFlowAnonymousFunctionOperation or IMethodReferenceOperation
            {
                Instance: null, Method: { IsStatic: true, IsAbstract: false, IsVirtual: false, MethodKind: MethodKind.Ordinary }
            }
        };
    }

    private static InitializationEffect Max(InitializationEffect left, InitializationEffect right)
    { return left >= right ? left : right; }

    private sealed class TypeInitializerClassifier(CSharpCompilation compilation, CancellationToken cancellationToken,
        bool admitThreadStaticFields = false)
    {
        private const long MaximumArrayLength = 1 << 16;

        // System.Runtime.InteropServices.LayoutKind values pinned from the
        // runtime definition (LayoutKind.Sequential = 0, Explicit = 1,
        // Auto = 2). The value 3 is not a runtime member and is preserved
        // verbatim from the previous HasExplicitLayout admission.
        private const int SequentialLayoutKind = 0;
        private const int AutoLayoutKind = 2;

        private readonly CSharpCompilation _compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        private readonly ClosedInitializerEvaluator _evaluator = new(compilation, cancellationToken);
        private readonly Dictionary<INamedTypeSymbol, InitializationEffect> _types = new(SymbolEqualityComparer.Default);
        private readonly HashSet<INamedTypeSymbol> _activeTypes = new(SymbolEqualityComparer.Default);
        private readonly HashSet<IMethodSymbol> _activeConstructors = new(SymbolEqualityComparer.Default);
        private int _baseConstructors;
        private int _remaining = MaximumWork;

        private bool Spend()
        {
            cancellationToken.ThrowIfCancellationRequested();
            return --_remaining >= 0;
        }

        internal InitializationEffect Classify(INamedTypeSymbol type)
        {
            type = RepositoryParameterGuard.NotNull(type, nameof(type)).OriginalDefinition;
            var exhausted = !Spend();
            var known = InitializationEffect.Effectful;
            if (exhausted || _types.TryGetValue(type, out known))
            { return exhausted ? InitializationEffect.Effectful : known; }
            if (!IsSource(type) || !_activeTypes.Add(type))
            { return InitializationEffect.Effectful; }
            var effect = InitializationEffect.Effectful;
            try
            {
                effect = ClassifyMembers(type);
                if (effect == InitializationEffect.Effectful)
                { effect = _evaluator.Classify(type); }
                if (type.GetMembers().Any(IsBoxedStatic))
                { effect = Max(effect, InitializationEffect.FreshValues); }
            }
            finally
            {
                _activeTypes.Remove(type);
                _types[type] = effect;
            }
            return effect;
        }

        private bool IsSource(INamedTypeSymbol type)
        {
            return !type.DeclaringSyntaxReferences.IsEmpty &&
                type.DeclaringSyntaxReferences.All(reference => _compilation.ContainsSyntaxTree(reference.SyntaxTree));
        }

        private InitializationEffect ClassifyMembers(INamedTypeSymbol owner)
        {
            var effect = InitializationEffect.None;
            foreach (var member in owner.GetMembers())
            {
                cancellationToken.ThrowIfCancellationRequested();
                effect = Max(effect, member switch
                {
                    IMethodSymbol { MethodKind: MethodKind.StaticConstructor, IsImplicitlyDeclared: false } constructor =>
                        StaticConstructor(constructor, owner),
                    IFieldSymbol { IsStatic: true, IsConst: false } field =>
                        StaticInitializers(field, owner, IsStaticTarget(field, owner), IsMutableStaticTarget(field, owner)),
                    IPropertySymbol { IsStatic: true } property =>
                        StaticInitializers(property, owner, IsStaticTarget(property, owner), IsMutableStaticTarget(property, owner)),
                    IEventSymbol { IsStatic: true } staticEvent => StaticInitializers(staticEvent, owner, admitted: false, mutable: false),
                    _ => InitializationEffect.None
                });
                if (effect == InitializationEffect.Effectful)
                { return effect; }
            }
            return effect;
        }

        private bool IsStaticTarget(ISymbol member, INamedTypeSymbol owner)
        {
            return SymbolEqualityComparer.Default.Equals(member.ContainingType, owner) &&
                (member is IFieldSymbol field
                    ? IsInitializedOnly(field) || IsMutableStaticTarget(field, owner) ||
                        admitThreadStaticFields && CSharpOperationSemantics.HasThreadStaticAttribute(field)
                    : member is IPropertySymbol { IsStatic: true, SetMethod: null } property
                        ? IsAutoProperty(property)
                        : IsMutableStaticTarget(member, owner));
        }

        private bool IsMutableStaticTarget(ISymbol member, INamedTypeSymbol owner)
        {
            return SymbolEqualityComparer.Default.Equals(member.ContainingType, owner) && member switch
            {
                IFieldSymbol { IsStatic: true, IsConst: false, IsReadOnly: false, AssociatedSymbol: null } field =>
                    !CSharpOperationSemantics.HasThreadStaticAttribute(field),
                IPropertySymbol { IsStatic: true, SetMethod: not null } property => IsAutoProperty(property) &&
                    !CSharpOperationSemantics.HasThreadStaticAttribute(property),
                _ => false
            };
        }

        internal static bool IsInitializedOnly(IFieldSymbol field)
        {
            field = RepositoryParameterGuard.NotNull(field, nameof(field));
            return field is { IsStatic: true, IsConst: false, IsReadOnly: true, IsVolatile: false } &&
                !CSharpOperationSemantics.HasThreadStaticAttribute(field);
        }

        private bool IsAutoProperty(IPropertySymbol property)
        {
            return !property.IsAbstract && !property.IsExtern && !property.IsIndexer && property.DeclaringSyntaxReferences.Length == 1 &&
                property.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is PropertyDeclarationSyntax
                {
                    ExpressionBody: null, AccessorList: { } accessors
                } declaration && !declaration.Modifiers.Any(SyntaxKind.PartialKeyword) &&
                accessors.Accessors.All(static accessor => accessor.Body == null && accessor.ExpressionBody == null) &&
                (property.GetMethod == null || !CSharpOperationSemantics.HasSynchronizedEntry(property.GetMethod)) &&
                (property.SetMethod == null || !CSharpOperationSemantics.HasSynchronizedEntry(property.SetMethod));
        }

        // The per-reference step shared by StaticInitializers and
        // InstanceInitializers: partial syntax fails, a member without an
        // initializer clause is skipped (rejected = false), and a member whose
        // clause must not be consumed (rejectWithClause: unadmitted statics,
        // instance events) fails without consulting the semantic model, as
        // does a clause that does not bind to ISymbolInitializerOperation.
        // Budget accounting (Spend per reference vs per member), Value
        // classification, and effect accumulation stay with the callers.
        private (bool Rejected, ISymbolInitializerOperation? Initializer) InitializerOperation(
            SyntaxReference reference, bool rejectWithClause)
        {
            var syntax = reference.GetSyntax(cancellationToken);
            if (InstanceInitializerClauses.IsPartialPropertyDeclaration(syntax))
            { return (true, null); }
            var clause = InstanceInitializerClauses.MemberInitializerClause(syntax);
            if (clause == null)
            { return (false, null); }
            if (rejectWithClause)
            { return (true, null); }
            var initializer = SemanticOperation(clause, reference.SyntaxTree) as ISymbolInitializerOperation;
            return (initializer == null, initializer);
        }

        private InitializationEffect StaticInitializers(ISymbol member, INamedTypeSymbol owner, bool admitted, bool mutable)
        {
            var effect = InitializationEffect.None;
            foreach (var reference in member.DeclaringSyntaxReferences)
            {
                if (!Spend())
                { return InitializationEffect.Effectful; }
                var (rejected, initializer) = InitializerOperation(reference, !admitted);
                if (initializer == null)
                {
                    if (rejected)
                    { return InitializationEffect.Effectful; }
                    continue;
                }
                effect = Max(effect, Value(initializer.Value, owner, constructor: null));
                if (mutable)
                { effect = Max(effect, InitializationEffect.FreshValues); }
                if (effect == InitializationEffect.Effectful)
                { return effect; }
            }
            return effect;
        }

        private InitializationEffect StaticConstructor(IMethodSymbol constructor, INamedTypeSymbol owner)
        {
            return Body(constructor) is { Initializer: null } body
                ? Statements(body, owner, constructor: null) : InitializationEffect.Effectful;
        }

        private IConstructorBodyOperation? Body(IMethodSymbol constructor)
        {
            if (constructor.IsExtern || constructor.DeclaringSyntaxReferences.Length != 1)
            { return null; }
            var reference = constructor.DeclaringSyntaxReferences[0];
            return reference.GetSyntax(cancellationToken) is ConstructorDeclarationSyntax declaration &&
                SemanticOperation(declaration, reference.SyntaxTree) is IConstructorBodyOperation { Locals.IsEmpty: true } body
                ? body : null;
        }

        private InitializationEffect Statements(IConstructorBodyOperation body, INamedTypeSymbol owner, IMethodSymbol? constructor,
            bool immutableValues = false)
        {
            var effect = InitializationEffect.None;
            foreach (var block in new[] { body.BlockBody, body.ExpressionBody })
            {
                if (block != null)
                { effect = Max(effect, Statement(block, owner, constructor, immutableValues)); }
            }
            return effect;
        }

        private InitializationEffect Statement(IOperation statement, INamedTypeSymbol owner, IMethodSymbol? constructor,
            bool immutableValues)
        {
            if (!Spend())
            { return InitializationEffect.Effectful; }
            switch (statement)
            {
                case IEmptyOperation or IReturnOperation { ReturnedValue: null }:
                    return InitializationEffect.None;
                case IBlockOperation { Locals.IsEmpty: true } block:
                    var effect = InitializationEffect.None;
                    foreach (var child in block.Operations)
                    {
                        effect = Max(effect, Statement(child, owner, constructor, immutableValues));
                        if (effect == InitializationEffect.Effectful)
                        { break; }
                    }
                    return effect;
                case IExpressionStatementOperation { Operation: ISimpleAssignmentOperation { IsRef: false } assignment }
                    when constructor == null ? IsStaticStore(assignment.Target, owner) : IsInstanceStore(assignment.Target, constructor.ContainingType):
                    var stored = Value(assignment.Value, owner, constructor, immutableValues);
                    return constructor == null && IsMutableStore(assignment.Target, owner) ? Max(stored, InitializationEffect.FreshValues) : stored;
                default:
                    return InitializationEffect.Effectful;
            }
        }

        private bool IsMutableStore(IOperation target, INamedTypeSymbol owner)
        { return IsStaticStoreTarget(target, owner, mutable: true); }

        private bool IsStaticStore(IOperation target, INamedTypeSymbol owner)
        { return IsStaticStoreTarget(target, owner, mutable: false); }

        private bool IsStaticStoreTarget(IOperation target, INamedTypeSymbol owner, bool mutable)
        {
            return target is IFieldReferenceOperation { Instance: null } field
                ? mutable ? IsMutableStaticTarget(field.Field, owner) : IsStaticTarget(field.Field, owner)
                : target is IPropertyReferenceOperation { Instance: null, Arguments.IsEmpty: true } property &&
                    (mutable ? IsMutableStaticTarget(property.Property, owner) : IsStaticTarget(property.Property, owner));
        }

        private bool IsInstanceStore(IOperation target, INamedTypeSymbol type)
        {
            return target switch
            {
                IFieldReferenceOperation
                {
                    Field.IsStatic: false, Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }
                } field => SymbolEqualityComparer.Default.Equals(field.Field.ContainingType, type),
                IPropertyReferenceOperation
                {
                    Property.IsStatic: false, Arguments.IsEmpty: true,
                    Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ContainingTypeInstance }
                } property => SymbolEqualityComparer.Default.Equals(property.Property.ContainingType, type) &&
                    IsAutoProperty(property.Property) &&
                    (_baseConstructors == 0 || property.Property is { IsVirtual: false, IsAbstract: false, IsOverride: false }),
                _ => false
            };
        }

        private InitializationEffect Value(IOperation? value, INamedTypeSymbol owner, IMethodSymbol? constructor,
            bool immutableValues = false)
        {
            if (value == null || !Spend())
            { return InitializationEffect.Effectful; }
            if (value.ConstantValue.HasValue)
            {
                return IsConstant(value.Type, value.ConstantValue.Value) ? InitializationEffect.None
                    : value.ConstantValue.Value is decimal ? InitializationEffect.FreshValues : InitializationEffect.Effectful;
            }
            if (CSharpOperationSemantics.FrameworkInitializerValue(value) is { } framework &&
                (framework == InitializationEffect.None || !immutableValues))
            { return framework; }
            if (!immutableValues && CSharpOperationSemantics.ExtendedFrameworkValue(value) is { } extended)
            { return extended; }
            if (!immutableValues && CSharpOperationSemantics.EncodingOrLockValue(value) is { } encoding)
            { return encoding; }
            switch (value)
            {
                case IConversionOperation { OperatorMethod: null, IsTryCast: false } conversion:
                    var converted = conversion.GetConversion();
                    if (converted.IsDefaultLiteral && conversion.Operand is IDefaultValueOperation)
                    { return InitializationEffect.None; }
                    if (converted.IsEnumeration && conversion.Operand.Type is INamedTypeSymbol { EnumUnderlyingType: { } storage } &&
                        SymbolEqualityComparer.Default.Equals(storage, conversion.Type))
                    { return Value(conversion.Operand, owner, constructor, immutableValues); }
                    return !converted.IsImplicit || converted.IsUserDefined ? InitializationEffect.Effectful
                        : converted.IsIdentity || converted.IsReference || converted.IsNumeric ||
                            converted.IsCollectionExpression && conversion.Operand is ICollectionExpressionOperation ||
                            converted.IsObjectCreation && conversion.Operand is IObjectCreationOperation &&
                            SymbolEqualityComparer.Default.Equals(conversion.Type, conversion.Operand.Type)
                            ? Value(conversion.Operand, owner, constructor, immutableValues)
                        : converted.IsBoxing && !immutableValues ? Max(InitializationEffect.FreshValues, Value(conversion.Operand, owner, constructor))
                        : InitializationEffect.Effectful;
                case IDefaultValueOperation:
                    return InitializationEffect.None;
                case IParameterReferenceOperation { Parameter: { RefKind: RefKind.None } parameter } when constructor != null &&
                    SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, constructor):
                    return InitializationEffect.None;
                case IArrayCreationOperation array when !immutableValues:
                    return Array(array, owner, constructor);
                case ITupleOperation tuple when !immutableValues && CSharpOperationSemantics.TupleLiteral(tuple) != null:
                    return Tuple(tuple, owner, constructor);
                case ICollectionExpressionOperation collection when !immutableValues &&
                    CSharpOperationSemantics.IsCallbackFreeEmptyCollectionExpression(collection):
                    return InitializationEffect.FreshValues;
                case ICollectionExpressionOperation collection when !immutableValues &&
                    CSharpOperationSemantics.IsCallbackFreeStringSetExpression(collection):
                    return Elements(collection.Elements, owner, constructor);
                case ICollectionExpressionOperation { Type: IArrayTypeSymbol { Rank: 1 } arrayType, ConstructMethod: null } collection
                    when !immutableValues && collection.Elements.Length <= MaximumArrayLength && CanCreateArray(arrayType, owner, constructor):
                    return Elements(collection.Elements, owner, constructor);
                case ITypeOfOperation typeOf when !immutableValues && IsAdmittedTypeOf(typeOf, owner, constructor):
                    return InitializationEffect.FreshValues;
                case IBinaryOperation { OperatorKind: BinaryOperatorKind.Equals or BinaryOperatorKind.NotEquals, LeftOperand: ITypeOfOperation leftType, RightOperand: ITypeOfOperation rightType } typeCompare
                    when !immutableValues &&
                        (typeCompare.OperatorMethod == null || CSharpOperationSemantics.IsBoundFrameworkType(typeCompare.OperatorMethod.ContainingType, "System.Type", _compilation)) &&
                        IsAdmittedTypeOf(leftType, owner, constructor) && IsAdmittedTypeOf(rightType, owner, constructor):
                    return InitializationEffect.FreshValues;
                case IConditionalOperation
                {
                    Type.SpecialType: SpecialType.System_String,
                    Condition: IBinaryOperation { LeftOperand: ITypeOfOperation, RightOperand: ITypeOfOperation } condition
                } choice when !immutableValues:
                    return Max(Value(condition, owner, constructor),
                        Max(Value(choice.WhenTrue, owner, constructor), Value(choice.WhenFalse, owner, constructor)));
                // Bound System.Type instance queries taking a System.Type
                // argument and returning bool (IsAssignableFrom, IsSubclassOf,
                // IsEquivalentTo, Equals(Type), and IsAssignableTo where the
                // runtime provides it) are pure metadata relations. The
                // parameter type selects them without a method-name literal;
                // object-argument queries such as IsInstanceOfType stay out.
                case IInvocationOperation
                {
                    Instance: ITypeOfOperation targetType, Arguments.Length: 1,
                    TargetMethod: { IsStatic: false, ReturnType.SpecialType: SpecialType.System_Boolean, Parameters.Length: 1 } assignable
                } assignCall when !immutableValues &&
                    CSharpOperationSemantics.IsBoundFrameworkType(assignable.ContainingType, "System.Type", _compilation) &&
                    SymbolEqualityComparer.Default.Equals(assignable.Parameters[0].Type, assignable.ContainingType) &&
                    assignCall.Arguments[0] is { ArgumentKind: ArgumentKind.Explicit, Parameter.RefKind: RefKind.None, Value: ITypeOfOperation argType } &&
                    IsAdmittedTypeOf(targetType, owner, constructor) && IsAdmittedTypeOf(argType, owner, constructor):
                    return InitializationEffect.FreshValues;
                case IPropertyReferenceOperation
                {
                    Instance: ITypeOfOperation named, Arguments.IsEmpty: true, Property: { IsStatic: false } nameProperty
                } when !immutableValues &&
                    CSharpOperationSemantics.IsTypeNameProperty(nameProperty, _compilation) &&
                    IsAdmittedTypeOf(named, owner, constructor):
                    return InitializationEffect.FreshValues;
                case IInvocationOperation
                {
                    Instance: null, Arguments.IsEmpty: true,
                    TargetMethod: { IsStatic: true, ReturnType.SpecialType: SpecialType.System_Boolean, IsGenericMethod: true, TypeArguments.Length: 1, Parameters.IsEmpty: true } isRefMethod
                } when !immutableValues &&
                    CSharpOperationSemantics.IsBoundFrameworkType(isRefMethod.ContainingType, "System.Runtime.CompilerServices.RuntimeHelpers", _compilation) &&
                    (IsOwnTypeParameter(isRefMethod.TypeArguments[0], owner, constructor) || IsLoadedType(isRefMethod.TypeArguments[0])):
                    return InitializationEffect.None;
                case IObjectCreationOperation creation when !immutableValues:
                    return Creation(creation, owner, constructor);
                case IInvocationOperation invocation when !immutableValues && constructor == null &&
                    DirectFactory(invocation, owner, out var nonNullParameter) is { } created:
                    return Creation(created, owner, invocation.TargetMethod, nonNullParameter);
                case IInvocationOperation invocation when !immutableValues && constructor == null &&
                    DirectDelegateFactory(invocation, owner):
                    return InitializationEffect.FreshValues;
                case IInvocationOperation
                {
                    Instance: null, Arguments.IsEmpty: true,
                    TargetMethod: { IsStatic: true, IsGenericMethod: true, Parameters.IsEmpty: true, ContainingType.SpecialType: SpecialType.System_Array },
                    Type: IArrayTypeSymbol emptyArray
                } when !immutableValues && CanCreateArray(emptyArray, owner, constructor):
                    return InitializationEffect.FreshValues;
                case IInvocationOperation invocation when !immutableValues &&
                    CSharpOperationSemantics.IsUninitializedArrayAllocation(invocation, out var elementType) &&
                    IsLoadedType(elementType!):
                    return InitializationEffect.FreshValues;
                case IInvocationOperation invocation when !immutableValues &&
                    CSharpOperationSemantics.IsCallbackFreeImmutableStringSetCreation(invocation):
                    return InitializationEffect.FreshValues;
                case IDelegateCreationOperation creation when constructor == null:
                    return IsInitializerDelegate(creation) ? InitializationEffect.FreshValues : InitializationEffect.Effectful;
                case IFieldReferenceOperation { Field.IsStatic: true, Instance: null } field when !immutableValues &&
                    CSharpOperationSemantics.IsImmutableEmptyCollection(field, out var immutableType):
                    return immutableType!.TypeArguments.All(argument => IsLoadedType(argument))
                        ? InitializationEffect.FreshValues : InitializationEffect.Effectful;
                case IFieldReferenceOperation { Field.IsStatic: true, Instance: null } field when !immutableValues:
                    return InitializedStaticEffect(field.Field, field.Field.ContainingType, owner);
                case IPropertyReferenceOperation { Instance: null, Arguments.IsEmpty: true, Property: { IsStatic: true, SetMethod: null } property }
                    when !immutableValues && (AutoPropertyBackingField(property) ?? StaticFieldReturningProperty(property)) is { } backing:
                    return InitializedStaticEffect(backing, property.ContainingType, owner);
                default:
                    return InitializationEffect.Effectful;
            }
        }

        // The shared tail of the static-field and static-property arms of
        // Value: an initialized-only backing field of the owner contributes
        // nothing, of another type contributes that type's classification.
        private InitializationEffect InitializedStaticEffect(IFieldSymbol field, INamedTypeSymbol containingType, INamedTypeSymbol owner)
        {
            return !IsInitializedOnly(field) ? InitializationEffect.Effectful
                : SymbolEqualityComparer.Default.Equals(containingType, owner)
                ? InitializationEffect.None : Classify(containingType);
        }

        private IOperation? SemanticOperation(SyntaxNode node, SyntaxTree tree)
        {
            return Host.CompilationModelProvider.GetSemanticModel(_compilation, tree)
                .GetOperation(node, cancellationToken);
        }

        // The guard prefix shared by DirectFactory and DirectDelegateFactory:
        // a source, ordinary, static, non-async, non-abstract, non-virtual,
        // non-extern method with a single declaration. DirectFactory's extra
        // non-generic-method / non-generic-containing-type / class-or-struct
        // checks stay at its call site.
        private MethodDeclarationSyntax? SourceFactoryDeclaration(IInvocationOperation invocation)
        {
            var method = invocation.TargetMethod;
            return invocation.Instance == null && method.IsStatic && method.MethodKind == MethodKind.Ordinary &&
                !method.IsAsync && !method.IsAbstract && !method.IsVirtual && !method.IsExtern &&
                method.RefKind == RefKind.None && IsSource(method.ContainingType) &&
                !CSharpOperationSemantics.HasSynchronizedEntry(method) && method.DeclaringSyntaxReferences.Length == 1 &&
                method.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) is MethodDeclarationSyntax declaration
                ? declaration : null;
        }

        // A direct factory may allocate a separate wrapper and return it through a reference conversion.
        // A forwarded delegate literal proves only its corresponding constructor argument non-null.
        private IObjectCreationOperation? DirectFactory(IInvocationOperation invocation, INamedTypeSymbol owner,
            out IParameterSymbol? nonNullParameter)
        {
            nonNullParameter = null;
            var method = invocation.TargetMethod;
            if (method.IsGenericMethod || method.ContainingType.IsGenericType ||
                method.ContainingType.TypeKind is not (TypeKind.Class or TypeKind.Struct) ||
                SourceFactoryDeclaration(invocation) is not { } declaration)
            { return null; }
            IParameterSymbol? delegateParameter = null;
            foreach (var input in invocation.Arguments)
            {
                if (!Spend() || input.Parameter?.RefKind != RefKind.None ||
                    input.ArgumentKind is not (ArgumentKind.Explicit or ArgumentKind.DefaultValue))
                { return null; }
                if (input.Value is IDelegateCreationOperation { Target: IAnonymousFunctionOperation })
                { delegateParameter = input.Parameter; }
                else if (!input.Value.ConstantValue.HasValue)
                { return null; }
            }
            var expression = SingleReturnedExpression(declaration);
            if (expression == null || SemanticOperation(expression, declaration.SyntaxTree)
                is not IObjectCreationOperation { Initializer: null, Type: { } createdType } creation ||
                _compilation.ClassifyConversion(createdType, method.ReturnType) is not { IsImplicit: true } conversion ||
                !conversion.IsIdentity && !conversion.IsReference)
            { return null; }
            if (!SymbolEqualityComparer.Default.Equals(method.ContainingType, owner) &&
                Classify(method.ContainingType) == InitializationEffect.Effectful)
            { return null; }
            foreach (var argument in creation.Arguments)
            {
                if (!Spend() || !argument.Value.ConstantValue.HasValue && argument.Value is not IParameterReferenceOperation)
                { return null; }
                if (argument.Value is IParameterReferenceOperation forwarded &&
                    SymbolEqualityComparer.Default.Equals(delegateParameter, forwarded.Parameter))
                { nonNullParameter = argument.Parameter; }
            }
            return creation;
        }

        // Shared prefix of StaticFieldReturningProperty and
        // AutoPropertyBackingField: the original definition of a
        // non-virtual, non-override property on a source class or struct.
        // The remaining per-caller conditions stay at the call sites.
        private IPropertySymbol? SourcePropertyDefinition(IPropertySymbol property)
        {
            var definition = property.OriginalDefinition;
            return definition.ContainingType is { TypeKind: TypeKind.Class or TypeKind.Struct } type && IsSource(type) &&
                !definition.IsVirtual && !definition.IsOverride ? definition : null;
        }

        private static ExpressionSyntax? SingleReturnedExpression(MethodDeclarationSyntax declaration)
        {
            return declaration.ExpressionBody?.Expression ??
                (declaration.Body is { Statements.Count: 1 } body ? (body.Statements[0] as ReturnStatementSyntax)?.Expression : null);
        }

        private IFieldSymbol? StaticFieldReturningProperty(IPropertySymbol property)
        {
            if (SourcePropertyDefinition(property) is not { } definition || definition.IsAbstract || definition.IsExtern)
            { return null; }
            return CSharpOperationSemantics.GetterField(definition, admits: IsInitializedOnly);
        }

        // A source helper that only returns a closure delegate over its arguments
        // allocates the closure and delegate without executing the lambda body.
        private bool DirectDelegateFactory(IInvocationOperation invocation, INamedTypeSymbol owner)
        {
            var method = invocation.TargetMethod;
            if (SourceFactoryDeclaration(invocation) is not { } declaration)
            { return false; }
            if (!SymbolEqualityComparer.Default.Equals(method.ContainingType.OriginalDefinition, owner) &&
                Classify(method.ContainingType) == InitializationEffect.Effectful)
            { return false; }
            foreach (var input in invocation.Arguments)
            {
                if (!Spend() || Argument(input, owner, constructor: null) == InitializationEffect.Effectful)
                { return false; }
            }
            var expression = SingleReturnedExpression(declaration);
            var returned = expression == null ? null
                : SemanticOperation(expression, declaration.SyntaxTree);
            return returned is IAnonymousFunctionOperation or IDelegateCreationOperation { Target: IAnonymousFunctionOperation };
        }

        private IFieldSymbol? AutoPropertyBackingField(IPropertySymbol property)
        {
            if (SourcePropertyDefinition(property) is not { } definition || !IsAutoProperty(definition))
            { return null; }
            return CSharpOperationSemantics.StaticGetOnlyAutoPropertyField(definition);
        }

        private static bool IsOwnTypeParameter(ITypeSymbol type, INamedTypeSymbol owner, IMethodSymbol? constructor)
        {
            return type is ITypeParameterSymbol { TypeParameterKind: TypeParameterKind.Type } parameter &&
                (Declares(owner, parameter) || constructor != null && Declares(constructor.ContainingType, parameter));

            static bool Declares(INamedTypeSymbol type, ITypeParameterSymbol parameter)
            {
                var current = type.OriginalDefinition;
                while (current != null && !SymbolEqualityComparer.Default.Equals(parameter.ContainingSymbol, current))
                { current = current.ContainingType; }
                return current != null;
            }
        }

        private bool IsAdmittedTypeOf(ITypeOfOperation typeOf, INamedTypeSymbol owner, IMethodSymbol? constructor)
        { return IsOwnTypeParameter(typeOf.TypeOperand, owner, constructor) || IsLoadedTypeOf(typeOf); }

        private bool IsLoadedTypeOf(ITypeOfOperation typeOf)
        {
            return IsLoadedType(typeOf.TypeOperand) ||
                typeOf.TypeOperand is INamedTypeSymbol structure && IsSingleLongBuffer(structure);
        }

        private bool IsSingleLongBuffer(INamedTypeSymbol structure)
        {
            if (structure is not
                {
                    TypeKind: TypeKind.Struct, IsGenericType: false, IsRecord: false, IsRefLikeType: false,
                    ContainingType: null, Interfaces.IsEmpty: true
                } || !IsSource(structure) || !Spend() || structure.GetAttributes().Length != 1)
            { return false; }
            var layout = structure.GetAttributes()[0];
            if (!CSharpOperationSemantics.IsBoundFrameworkType(layout.AttributeClass, "System.Runtime.InteropServices.StructLayoutAttribute", _compilation) ||
                layout.ConstructorArguments.Length != 1 || layout.ConstructorArguments[0].Value is not AutoLayoutKind ||
                layout.NamedArguments.Length != 1 || layout.NamedArguments[0] is not { Key: "Size", Value.Value: int size })
            { return false; }
            var fields = structure.GetMembers().OfType<IFieldSymbol>().Where(static field => !field.IsStatic).ToArray();
            if (fields.Length != 1 || fields[0] is not
                {
                    IsFixedSizeBuffer: true, FixedSize: > 0 and <= 8192,
                    Type: IPointerTypeSymbol { PointedAtType.SpecialType: SpecialType.System_Int64 }
                } buffer || size != buffer.FixedSize * sizeof(long) || buffer.GetAttributes().Length != 1)
            { return false; }
            var offset = buffer.GetAttributes()[0];
            return CSharpOperationSemantics.IsBoundFrameworkType(offset.AttributeClass, "System.Runtime.InteropServices.FieldOffsetAttribute", _compilation) &&
                offset.ConstructorArguments.Length == 1 && offset.ConstructorArguments[0].Value is 0 && offset.NamedArguments.IsEmpty;
        }

        internal bool IsLoadedType(ITypeSymbol type)
        {
            type = RepositoryParameterGuard.NotNull(type, nameof(type));
            return !ContainsTypeParameter(type) && IsLoadedType(type, new HashSet<ITypeSymbol>(SymbolEqualityComparer.Default));
        }

        private static bool ContainsTypeParameter(ITypeSymbol type)
        {
            return type switch
            {
                ITypeParameterSymbol => true,
                IArrayTypeSymbol array => ContainsTypeParameter(array.ElementType),
                INamedTypeSymbol named => !named.IsUnboundGenericType && named.TypeArguments.Any(ContainsTypeParameter) ||
                    named.ContainingType != null && ContainsTypeParameter(named.ContainingType),
                _ => false
            };
        }

        private bool IsLoadedType(ITypeSymbol type, HashSet<ITypeSymbol> visited)
        {
            if (!Spend())
            { return false; }
            switch (type)
            {
                case IArrayTypeSymbol array:
                    return IsLoadedType(array.ElementType, visited);
                case INamedTypeSymbol { TypeKind: not TypeKind.Error } named:
                    var definition = named.OriginalDefinition;
                    if (!visited.Add(named))
                    { return true; }
                    if (!named.IsUnboundGenericType && (!MeetsConstraints(named) || !named.TypeArguments.All(argument => IsLoadedType(argument, visited))))
                    { return false; }
                    if (SymbolEqualityComparer.Default.Equals(definition.ContainingAssembly,
                        _compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly))
                    { return true; }
                    return IsSource(definition) && IsLoadableSourceDefinition(definition, visited);
                case ITypeParameterSymbol:
                    return true;
                default:
                    return false;
            }
        }

        private static bool MeetsConstraints(INamedTypeSymbol type)
        {
            for (var index = 0; index < type.TypeParameters.Length; index++)
            {
                var parameter = type.TypeParameters[index];
                var argument = type.TypeArguments[index];
                if (parameter.HasReferenceTypeConstraint || parameter.HasUnmanagedTypeConstraint || parameter.HasConstructorConstraint ||
                    !parameter.ConstraintTypes.IsEmpty)
                { return false; }
                if (parameter.HasValueTypeConstraint && (argument is ITypeParameterSymbol || !argument.IsValueType ||
                    argument.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T))
                { return false; }
            }
            return true;
        }

        private bool IsLoadableSourceDefinition(INamedTypeSymbol definition, HashSet<ITypeSymbol> visited)
        {
            if (definition.TypeKind is not (TypeKind.Class or TypeKind.Struct or TypeKind.Interface or TypeKind.Enum) ||
                HasExplicitLayout(definition) ||
                definition.TypeKind == TypeKind.Class && definition.BaseType is { } baseType &&
                    (baseType.IsSealed || baseType.IsStatic || baseType.TypeKind != TypeKind.Class) ||
                definition.TypeKind == TypeKind.Struct && !HasAcyclicLayout(definition, new HashSet<INamedTypeSymbol>(SymbolEqualityComparer.Default)) ||
                definition.ContainingType != null && !IsLoadedType(definition.ContainingType, visited) ||
                definition.BaseType != null && !IsLoadedType(definition.BaseType, visited) ||
                !definition.Interfaces.All(face => IsLoadedType(face, visited)))
            { return false; }
            foreach (var member in definition.GetMembers())
            {
                if (member is IFieldSymbol { IsConst: false } field &&
                    (field.GetAttributes().Any(attribute => CSharpOperationSemantics.IsBoundFrameworkType(
                        attribute.AttributeClass, "System.Runtime.InteropServices.FieldOffsetAttribute", _compilation)) ||
                        field.IsFixedSizeBuffer || field.Type.IsValueType && !IsLoadedType(field.Type, visited)))
                { return false; }
            }
            return true;
        }

        private static bool HasAcyclicLayout(INamedTypeSymbol type, HashSet<INamedTypeSymbol> laying)
        {
            if (!laying.Add(type.OriginalDefinition))
            { return false; }
            foreach (var member in type.GetMembers())
            {
                if (member is IFieldSymbol { IsStatic: false, Type: INamedTypeSymbol { TypeKind: TypeKind.Struct } inner } &&
                    !inner.DeclaringSyntaxReferences.IsEmpty && !HasAcyclicLayout(inner, laying))
                { return false; }
            }
            laying.Remove(type.OriginalDefinition);
            return true;
        }

        // The runtime honors only the bound framework
        // System.Runtime.InteropServices.StructLayoutAttribute /
        // FieldOffsetAttribute (System.Private.CoreLib); a source-defined
        // type with the same namespace and name has no layout effect. The
        // previous namespace/name gate therefore admitted such fakes as
        // explicit layout; IsSingleLongBuffer already used the bound check
        // for the same attributes, and both gates now share it.
        private bool HasExplicitLayout(INamedTypeSymbol type)
        {
            return type.GetAttributes().Any(attribute =>
                CSharpOperationSemantics.IsBoundFrameworkType(attribute.AttributeClass,
                    "System.Runtime.InteropServices.StructLayoutAttribute", _compilation) &&
                (attribute.ConstructorArguments.Length != 1 || attribute.ConstructorArguments[0].Value is not (SequentialLayoutKind or 3)));
        }

        private static bool IsConstant(ITypeSymbol? type, object? value)
        {
            if (value == null)
            {
                return type == null || type.IsReferenceType ||
                    type.OriginalDefinition.SpecialType == SpecialType.System_Nullable_T;
            }
            return type != null && (CSharpOperationSemantics.IsScalar(type) || type.TypeKind == TypeKind.Enum ||
                type.SpecialType is SpecialType.System_Char or SpecialType.System_Single or SpecialType.System_Double or SpecialType.System_String);
        }

        private bool CanCreateArray(IArrayTypeSymbol array, INamedTypeSymbol owner, IMethodSymbol? constructor)
        {
            return IsOwnTypeParameter(array.ElementType, owner, constructor) || IsLoadedType(array.ElementType);
        }

        private InitializationEffect Array(IArrayCreationOperation array, INamedTypeSymbol owner, IMethodSymbol? constructor)
        {
            if (array.Type is not IArrayTypeSymbol arrayType || !CanCreateArray(arrayType, owner, constructor) ||
                array.DimensionSizes.Length != 1 || array.DimensionSizes[0].ConstantValue is not { HasValue: true, Value: { } size } ||
                size is not (int or long or uint or ulong or short or ushort or byte or sbyte) ||
                Convert.ToDecimal(size, CultureInfo.InvariantCulture) is var length && (length < 0 || length > MaximumArrayLength))
            { return InitializationEffect.Effectful; }
            return array.Initializer == null ? InitializationEffect.FreshValues
                : Elements(array.Initializer.ElementValues, owner, constructor);
        }

        private InitializationEffect Tuple(ITupleOperation tuple, INamedTypeSymbol owner, IMethodSymbol? constructor)
        {
            var effect = InitializationEffect.None;
            foreach (var element in tuple.Elements)
            {
                effect = Max(effect, Value(element, owner, constructor));
                if (effect == InitializationEffect.Effectful)
                { break; }
            }
            return effect;
        }

        private InitializationEffect Elements(ImmutableArray<IOperation> elements, INamedTypeSymbol owner, IMethodSymbol? constructor)
        {
            RepositoryParameterGuard.ThrowIfInvalid(elements.IsDefault, nameof(elements));
            var effect = InitializationEffect.FreshValues;
            foreach (var element in elements)
            {
                effect = element is IArrayInitializerOperation or ISpreadOperation
                    ? InitializationEffect.Effectful : Max(effect, Value(element, owner, constructor));
                if (effect == InitializationEffect.Effectful)
                { break; }
            }
            return effect;
        }

        internal bool IsImmutableConstruction(IObjectCreationOperation creation, IFieldSymbol cache)
        {
            creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
            cache = RepositoryParameterGuard.NotNull(cache, nameof(cache));
            if (creation.Initializer != null || creation.Constructor is not { } created ||
                created.ContainingType is not { IsSealed: true, TypeKind: TypeKind.Class, ContainingType: null } type ||
                cache is not { DeclaredAccessibility: Accessibility.Private, ContainingType.ContainingType: null } ||
                CSharpOperationSemantics.HasSynchronizedEntry(created))
            { return false; }

            var definition = type.OriginalDefinition;
            var owner = cache.ContainingType;
            if (definition.GetMembers().OfType<IFieldSymbol>().Any(static field => !field.IsStatic &&
                (field is not { IsReadOnly: true, DeclaredAccessibility: Accessibility.Private, RefKind: RefKind.None } ||
                    field.AssociatedSymbol is IPropertySymbol { SetMethod: not null } ||
                    !CSharpOperationSemantics.HasIndependentFieldStorage(field))))
            { return false; }
            foreach (var argument in creation.Arguments)
            {
                if (Argument(argument, owner, constructor: null, immutableValues: true) == InitializationEffect.Effectful)
                { return false; }
            }
            return Constructor(created.OriginalDefinition, owner, immutableValues: true) != InitializationEffect.Effectful &&
                HasNoReferenceAliases(definition) &&
                (SymbolEqualityComparer.Default.Equals(definition, owner) || HasNoReferenceAliases(owner));
        }

        private bool HasNoReferenceAliases(INamedTypeSymbol type)
        {
            if (type.StaticConstructors.Any(CSharpOperationSemantics.HasSynchronizedEntry))
            { return false; }
            foreach (var reference in type.DeclaringSyntaxReferences)
            {
                var model = Host.CompilationModelProvider.GetSemanticModel(_compilation, reference.SyntaxTree);
                foreach (var node in reference.GetSyntax(cancellationToken).DescendantNodes())
                {
                    if (!Spend() || node is RefExpressionSyntax or RefTypeSyntax or FixedStatementSyntax or UnsafeStatementSyntax or
                        MakeRefExpressionSyntax or RefValueExpressionSyntax or
                        ThisExpressionSyntax { Parent: not MemberAccessExpressionSyntax } ||
                        CSharpOperationSemantics.IsPointerTypeSyntax(node) ||
                        node is MemberDeclarationSyntax member && member.Modifiers.Any(SyntaxKind.ExternKeyword) ||
                        node.IsKind(SyntaxKind.AddressOfExpression))
                    { return false; }
                    if (node is ArgumentSyntax argument && (argument.RefKindKeyword.RawKind != 0 ||
                        model.GetOperation(argument, cancellationToken) is IArgumentOperation { Parameter.RefKind: not RefKind.None }))
                    { return false; }
                    if (node is not ExpressionSyntax expression)
                    { continue; }
                    var symbol = model.GetSymbolInfo(expression, cancellationToken).Symbol;
                    if (HasReferenceSignature(model.GetConversion(expression, cancellationToken).MethodSymbol) ||
                        UsesUntrackedStorage(symbol) ||
                        expression is MemberAccessExpressionSyntax { Expression: ThisExpressionSyntax } &&
                            symbol is IMethodSymbol { ReducedFrom: not null })
                    { return false; }
                }
            }
            return true;
        }

        private static bool HasReferenceSignature(ISymbol? symbol)
        {
            return symbol is IPropertySymbol { RefKind: not RefKind.None } ||
                symbol is IMethodSymbol method && (method.ReducedFrom ?? method) is var target &&
                    (target.RefKind != RefKind.None || target.Parameters.Any(static parameter => parameter.RefKind != RefKind.None));
        }

        private static bool UsesUntrackedStorage(ISymbol? symbol)
        {
            // Pinned to metadata (framework) methods in System.Reflection:
            // runtime reflection entry points live there, while a source
            // method merely declared in that namespace is ordinary code and
            // creates no untracked storage by its location alone.
            return HasReferenceSignature(symbol) ||
                symbol is IMethodSymbol
                {
                    DeclaringSyntaxReferences.IsEmpty: true,
                    ContainingNamespace: { Name: "Reflection", ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } }
                };
        }

        // The two-argument ResourceManager constructor stores the resource
        // name and assembly. Resource lookup remains a separate call. Limit
        // this to non-null metadata of the same loaded, closed source type.
        // The argument properties are selected by type, not name: ordinal 0
        // takes a string property reachable on a System.Type instance
        // (FullName, AssemblyQualifiedName, Namespace declared on System.Type;
        // Name declared on its base System.Reflection.MemberInfo) and ordinal 1
        // the bound System.Reflection.Assembly property, the only
        // Assembly-typed property on System.Type.
        private bool IsResourceManagerCreation(IObjectCreationOperation creation, INamedTypeSymbol owner)
        {
            if (creation is not { Initializer: null, Constructor: { Parameters.Length: 2 } constructor, Arguments.Length: 2 } ||
                !CSharpOperationSemantics.IsBoundFrameworkType(constructor.ContainingType, "System.Resources.ResourceManager", _compilation) ||
                owner.IsGenericType || !IsSource(owner) ||
                _compilation.Assembly.GetAttributes().Any(attribute =>
                    CSharpOperationSemantics.IsBoundFrameworkType(attribute.AttributeClass,
                        "System.Resources.NeutralResourcesLanguageAttribute", _compilation) &&
                    (attribute.ConstructorArguments.Length != 1 || attribute.ConstructorArguments[0].Value is not ("" or "en"))))
            { return false; }
            foreach (var argument in creation.Arguments)
            {
                if (argument is not
                    {
                        ArgumentKind: ArgumentKind.Explicit, Parameter: { RefKind: RefKind.None } parameter,
                        Value: IPropertyReferenceOperation
                        {
                            Arguments.IsEmpty: true, Property: { IsStatic: false } property,
                            Instance: ITypeOfOperation typeOf
                        }
                    } ||
                    !SymbolEqualityComparer.Default.Equals(typeOf.TypeOperand, owner) || !IsLoadedTypeOf(typeOf) ||
                    (!CSharpOperationSemantics.IsBoundFrameworkType(property.ContainingType, "System.Type", _compilation) &&
                        !CSharpOperationSemantics.IsBoundFrameworkType(property.ContainingType, "System.Reflection.MemberInfo", _compilation)) ||
                    (parameter.Ordinal == 0 ? property.Type.SpecialType != SpecialType.System_String
                        : !CSharpOperationSemantics.IsBoundFrameworkType(property.Type, "System.Reflection.Assembly", _compilation)))
                { return false; }
            }
            return true;
        }

        internal bool TryFrameworkCreation(IObjectCreationOperation creation, out ImmutableArray<IOperation> stored)
        {
            return CSharpOperationSemantics.IsCallbackFreeCollectionCreation(creation, out stored, IsLoadedTypeOf, _compilation) ||
                CSharpOperationSemantics.IsFrameworkValueCreation(creation, out var framework, out stored, _compilation) &&
                framework!.TypeArguments.All(IsLoadedType);
        }

        private InitializationEffect Creation(IObjectCreationOperation creation, INamedTypeSymbol owner, IMethodSymbol? constructor,
            IParameterSymbol? nonNullParameter = null)
        {
            if (CSharpOperationSemantics.IsCoreObjectCreation(creation) || IsResourceManagerCreation(creation, owner))
            { return InitializationEffect.FreshValues; }
            if (TryFrameworkCreation(creation, out var stored))
            { return Stored(stored, owner, constructor); }
            if (creation.Constructor is not { } created)
            { return InitializationEffect.Effectful; }
            var type = created.ContainingType;
            var effect = type.IsReferenceType ? InitializationEffect.FreshValues : InitializationEffect.None;
            if (!SymbolEqualityComparer.Default.Equals(type.OriginalDefinition, owner) || constructor != null)
            { effect = Max(effect, Classify(type)); }
            foreach (var argument in creation.Arguments)
            {
                if (effect == InitializationEffect.Effectful)
                { return effect; }
                effect = Max(effect, Argument(argument, owner, constructor));
            }
            if (effect == InitializationEffect.Effectful)
            { return effect; }
            effect = Max(effect, Constructor(created.OriginalDefinition, owner, nonNullParameter: nonNullParameter));
            if (effect == InitializationEffect.Effectful || creation.Initializer == null)
            { return effect; }
            return ObjectInitializer(creation.Initializer, type, owner, constructor, effect);
        }

        private InitializationEffect ObjectInitializer(IObjectOrCollectionInitializerOperation initializer, INamedTypeSymbol createdType,
            INamedTypeSymbol owner, IMethodSymbol? constructor, InitializationEffect effect)
        {
            foreach (var entry in initializer.Initializers)
            {
                if (!Spend() || entry is not ISimpleAssignmentOperation { IsRef: false } assignment ||
                    !IsCreatedObjectStore(assignment.Target, createdType))
                { return InitializationEffect.Effectful; }
                effect = Max(effect, Value(assignment.Value, owner, constructor));
                if (effect == InitializationEffect.Effectful)
                { return effect; }
            }
            return effect;
        }

        private bool IsCreatedObjectStore(IOperation target, INamedTypeSymbol createdType)
        {
            return target switch
            {
                IFieldReferenceOperation
                {
                    Field: { IsStatic: false, IsVolatile: false },
                    Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver }
                } field => IsOwnerOrSourceBase(createdType, field.Field.ContainingType),
                IPropertyReferenceOperation
                {
                    Property: { IsStatic: false, IsVirtual: false, IsAbstract: false, IsOverride: false } property,
                    Arguments.IsEmpty: true,
                    Instance: IInstanceReferenceOperation { ReferenceKind: InstanceReferenceKind.ImplicitReceiver }
                } => IsOwnerOrSourceBase(createdType, property.ContainingType) && IsAutoProperty(property),
                _ => false
            };
        }

        private bool IsOwnerOrSourceBase(INamedTypeSymbol derived, INamedTypeSymbol target)
        {
            var expected = target.OriginalDefinition;
            for (INamedTypeSymbol? current = derived; current != null; current = current.BaseType)
            {
                if (SymbolEqualityComparer.Default.Equals(current.OriginalDefinition, expected))
                { return IsSource(current.OriginalDefinition); }
            }
            return false;
        }

        private InitializationEffect Stored(ImmutableArray<IOperation> values, INamedTypeSymbol owner, IMethodSymbol? constructor)
        {
            var collected = InitializationEffect.FreshValues;
            foreach (var value in values)
            {
                collected = Max(collected, Value(value, owner, constructor));
                if (collected == InitializationEffect.Effectful)
                { break; }
            }
            return collected;
        }

        private InitializationEffect Argument(IArgumentOperation argument, INamedTypeSymbol owner, IMethodSymbol? constructor,
            bool immutableValues = false)
        {
            return argument.ArgumentKind is ArgumentKind.Explicit or ArgumentKind.DefaultValue &&
                argument.Parameter is { RefKind: RefKind.None }
                ? Value(argument.Value, owner, constructor, immutableValues) : InitializationEffect.Effectful;
        }

        private InitializationEffect Constructor(IMethodSymbol constructor, INamedTypeSymbol owner, bool immutableValues = false,
            bool asBase = false, IParameterSymbol? nonNullParameter = null)
        {
            var type = constructor.ContainingType;
            var sourceBase = type.TypeKind == TypeKind.Class && type.BaseType?.SpecialType != SpecialType.System_Object;
            if (!IsSource(type) || type.IsAbstract && !asBase || type.IsStatic || type.IsRecord && immutableValues ||
                type.TypeKind is not (TypeKind.Class or TypeKind.Struct) ||
                sourceBase && (immutableValues || !CSharpOperationSemantics.HasSourceBaseChain(type, cancellationToken)) ||
                type.GetMembers().Any(static member => member is IMethodSymbol { MethodKind: MethodKind.Destructor }) ||
                !_activeConstructors.Add(constructor))
            { return InitializationEffect.Effectful; }
            if (asBase)
            { _baseConstructors++; }
            try
            {
                var effect = InstanceInitializers(type, constructor, immutableValues, nonNullParameter);
                if (effect == InitializationEffect.Effectful)
                { return effect; }
                if (constructor.IsImplicitlyDeclared)
                {
                    return !constructor.Parameters.IsEmpty ? InitializationEffect.Effectful
                        : ImplicitBaseEffect(effect, sourceBase, mayUseImplicitBase: true, type, owner, constructor);
                }
                var syntax = constructor.DeclaringSyntaxReferences.Length == 1
                    ? constructor.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken) : null;
                if (syntax is TypeDeclarationSyntax { ParameterList: not null } primary)
                {
                    return ImplicitBaseEffect(effect, sourceBase,
                        mayUseImplicitBase: primary.BaseList?.Types.OfType<PrimaryConstructorBaseTypeSyntax>().Any() != true,
                        type, owner, constructor);
                }
                if (syntax is not ConstructorDeclarationSyntax declaration ||
                    declaration.Initializer is { } chained && (!CSharpOperationSemantics.HasBaseConstructorInitializer(declaration) ||
                        !sourceBase && chained.ArgumentList.Arguments.Count != 0) ||
                    Body(constructor) is not { } body)
                { return InitializationEffect.Effectful; }
                if (!sourceBase)
                {
                    return body.Initializer is not (null or IExpressionStatementOperation
                    {
                        Operation: IInvocationOperation
                        {
                            Arguments.IsEmpty: true, TargetMethod: { MethodKind: MethodKind.Constructor, ContainingType.SpecialType: SpecialType.System_Object }
                        }
                    })
                        ? InitializationEffect.Effectful : Max(effect, Statements(body, type, constructor, immutableValues));
                }
                if (body.Initializer is not IExpressionStatementOperation
                    {
                        Operation: IInvocationOperation
                        {
                            Instance: IInstanceReferenceOperation, TargetMethod: { MethodKind: MethodKind.Constructor } chainedBase
                        } call
                    } ||
                    !SymbolEqualityComparer.Default.Equals(chainedBase.ContainingType.OriginalDefinition, type.BaseType!.OriginalDefinition))
                { return InitializationEffect.Effectful; }
                effect = Max(effect, BaseConstructor(chainedBase, type, owner, call.Arguments, constructor));
                return effect == InitializationEffect.Effectful ? effect : Max(effect, Statements(body, type, constructor, immutableValues));
            }
            finally
            {
                if (asBase)
                { _baseConstructors--; }
                _activeConstructors.Remove(constructor);
            }
        }

        // Shared implicit-base step of the implicitly declared and primary
        // constructor paths in Constructor: without a source base the
        // collected effect stands, with an admitted implicit base it is
        // widened by that base constructor, and otherwise it is effectful.
        private InitializationEffect ImplicitBaseEffect(InitializationEffect effect, bool sourceBase, bool mayUseImplicitBase,
            INamedTypeSymbol type, INamedTypeSymbol owner, IMethodSymbol constructor)
        {
            return !sourceBase ? effect
                : mayUseImplicitBase &&
                    CSharpOperationSemantics.TryImplicitBaseConstructor(type, cancellationToken, out var implicitBase) && implicitBase != null
                ? Max(effect, BaseConstructor(implicitBase, type, owner, [], constructor))
                : InitializationEffect.Effectful;
        }

        private InitializationEffect BaseConstructor(IMethodSymbol baseConstructor, INamedTypeSymbol derived, INamedTypeSymbol owner,
            ImmutableArray<IArgumentOperation> arguments, IMethodSymbol constructor)
        {
            var baseType = baseConstructor.ContainingType.OriginalDefinition;
            var effect = SymbolEqualityComparer.Default.Equals(baseType, owner) ? InitializationEffect.None : Classify(baseType);
            foreach (var argument in arguments)
            {
                if (effect == InitializationEffect.Effectful)
                { return effect; }
                effect = Max(effect, Argument(argument, derived, constructor));
            }
            return effect == InitializationEffect.Effectful ? effect
                : Max(effect, Constructor(baseConstructor.OriginalDefinition, owner, asBase: true));
        }

        private InitializationEffect InstanceInitializers(INamedTypeSymbol type, IMethodSymbol constructor, bool immutableValues,
            IParameterSymbol? nonNullParameter)
        {
            var effect = InitializationEffect.None;
            foreach (var member in type.GetMembers())
            {
                if (!Spend())
                { return InitializationEffect.Effectful; }
                if (member.IsStatic || member is not (IFieldSymbol { IsConst: false } or IPropertySymbol or IEventSymbol))
                { continue; }
                foreach (var reference in member.DeclaringSyntaxReferences)
                {
                    var (rejected, initializer) = InitializerOperation(reference, member is IEventSymbol);
                    if (initializer == null)
                    {
                        if (rejected)
                        { return InitializationEffect.Effectful; }
                        continue;
                    }
                    var value = initializer.Value;
                    if (value is ICoalesceOperation { Value: IParameterReferenceOperation input, ValueConversion.IsIdentity: true } &&
                        SymbolEqualityComparer.Default.Equals(input.Parameter, nonNullParameter))
                    { value = input; }
                    effect = Max(effect, Value(value, type, constructor, immutableValues));
                    if (effect == InitializationEffect.Effectful)
                    { return effect; }
                }
            }
            return effect;
        }
    }
}
