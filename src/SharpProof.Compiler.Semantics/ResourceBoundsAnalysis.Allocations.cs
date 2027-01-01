namespace SharpProof.Compiler.Semantics;

internal sealed partial class ResourceBoundsAnalysis
{
    private Cost DelegateCreation(IDelegateCreationOperation creation, int depth)
    {
        creation = ArgumentNullGuard.NotNull(creation, nameof(creation));
        if (_rootClosures.Values.Any(closure => closure.Matches(creation)))
        { return Cost.ProgramOnly(ResourceProgram.Managed(ResourceAllocationShape.Delegate())); }
        if (!CSharpOperationSemantics.IsExplicitDelegateCreation(creation))
        { return Unknown("UnsupportedDelegateAllocation"); }
        var target = (IMethodReferenceOperation)creation.Target;
        var receiver = target.Instance is { } instance ? Visit(instance, depth + 1) : Cost.Zero;
        if (CSharpOperationSemantics.DelegateValueIsErased(creation, _compilation))
        { return receiver; }
        if (HasStaticConstructors(target.Method.ContainingType))
        { return Unknown("DelegateTypeInitializationUnknown"); }
        if (target.Method.IsExtern || target.Method.DeclaringSyntaxReferences.IsEmpty || _compilation is null ||
            target.Method.DeclaringSyntaxReferences.Any(reference => !_compilation.ContainsSyntaxTree(reference.SyntaxTree)))
        { return Unknown("DelegateTargetBindingUnknown"); }
        return receiver.Add(Cost.ProgramOnly(ResourceProgram.Managed(ResourceAllocationShape.Delegate())));
    }

    private Cost ObjectCreation(IObjectCreationOperation creation, int depth)
    {
        creation = ArgumentNullGuard.NotNull(creation, nameof(creation));
        if (CSharpOperationSemantics.IsRepeatedCharacterStringCreation(creation))
        {
            var stringArguments = Sequence(creation.Arguments.Select(static argument => argument.Value), depth + 1);
            var count = RepeatedStringCount(creation);
            var size = Size(count, charged: true);
            if (size is null)
            { return Unknown("UnsupportedStringAllocationSize"); }
            var allocation = count.ConstantValue is { HasValue: true, Value: int constant } && constant <= 0
                ? ResourceProgram.Zero
                : ResourceProgram.Choice(ResourceProgram.Zero, ResourceProgram.Managed(ResourceAllocationShape.String(size.Expression)));
            return stringArguments.Add(Cost.ProgramOnly(allocation));
        }
        if (CSharpOperationSemantics.IsCoreObjectCreation(creation))
        { return Cost.ProgramOnly(ResourceProgram.Managed(ResourceAllocationShape.Object([]))); }
        if (_compilation is null || creation.Type is not INamedTypeSymbol { TypeKind: TypeKind.Class } type ||
            type.IsRecord || type.IsAnonymousType || type.IsGenericType || type.IsComImport || type.BaseType?.SpecialType != SpecialType.System_Object ||
            type.DeclaringSyntaxReferences.IsEmpty || creation.Constructor is not { } constructor ||
            constructor.Parameters.Any(static parameter => parameter.RefKind != RefKind.None || !SupportedType(parameter.Type)))
        { return Unknown("UnsupportedManagedConstructor"); }
        if (HasStaticConstructors(type))
        { return Unknown("ConstructorTypeInitializationUnknown"); }
        if (_activeMethods.Contains(constructor))
        { return Unknown("RecursiveConstructorCostUnknown"); }
        if (type.GetAttributes().Any(CSharpOperationSemantics.IsStructLayoutAttribute))
        { return Unknown("UnsupportedManagedLayout"); }
        var compilation = ArgumentNullGuard.NotNull(_compilation, nameof(_compilation));
        var members = type.GetMembers();
        _remaining -= members.Length;
        if (_remaining < 0)
        { return Unknown("AnalysisBudgetExceeded"); }
        var fields = ImmutableArray.CreateBuilder<ResourceStorageKind>();
        var initializers = new List<IOperation>();
        foreach (var member in members)
        {
            _cancellation.ThrowIfCancellationRequested();
            if (member is IEventSymbol or IMethodSymbol { MethodKind: MethodKind.Destructor })
            { return Unknown("UnsupportedManagedLayout"); }
            // Physical slots come from fields, including compiler backing fields.
            // Preserve the conservative declared slot for unbacked extern properties.
            var slot = member switch
            {
                IFieldSymbol { IsStatic: false, IsConst: false } field => field.Type,
                IPropertySymbol { IsStatic: false, IsExtern: true } property when
                    !members.OfType<IFieldSymbol>().Any(field => SymbolEqualityComparer.Default.Equals(field.AssociatedSymbol, property)) => property.Type,
                _ => null
            };
            if (slot is not null && (member is IFieldSymbol { IsFixedSizeBuffer: true } || !TryAddDeclaredStorage(slot, fields)))
            { return Unknown("UnsupportedManagedFieldStorage"); }

            // Visit each source initializer once, through the property for a
            // backing field. Accessor bodies run only when the member is used.
            if (member is not (IFieldSymbol { IsStatic: false, IsConst: false, AssociatedSymbol: null } or IPropertySymbol { IsStatic: false }))
            { continue; }
            foreach (var reference in member.DeclaringSyntaxReferences)
            {
                var declaration = reference.GetSyntax(_cancellation);
                if (Frontend.InstanceInitializerClauses.IsPartialPropertyDeclaration(declaration))
                { return Unknown("UnsupportedManagedLayout"); }
                if (Frontend.InstanceInitializerClauses.MemberInitializerClause(declaration)?.Value is { } value)
                { AddFieldInitializer(compilation, value, initializers); }
            }
        }
        var arguments = Cost.Zero;
        foreach (var argument in creation.Arguments)
        {
            arguments = arguments.Add(Visit(argument.Value, depth + 1));
        }
        foreach (var argument in creation.Arguments)
        {
            if (argument.Parameter is not { } parameter)
            { return Unknown("UnboundConstructorArgument"); }
            BindArgumentBounds(parameter, argument.Value);
        }
        _activeMethods.Add(constructor);
        try
        {
            var allocation = Cost.ProgramOnly(ResourceProgram.Managed(ResourceAllocationShape.Object(fields.ToImmutable())));
            var effects = Sequence(initializers, depth + 1);
            IOperation? constructorBody = null;
            if (!constructor.IsImplicitlyDeclared)
            {
                if (constructor.DeclaringSyntaxReferences.Length != 1 ||
                    constructor.DeclaringSyntaxReferences[0].GetSyntax(_cancellation) is not ConstructorDeclarationSyntax declaration ||
                    declaration.Initializer is { } initializer &&
                        (!initializer.IsKind(SyntaxKind.BaseConstructorInitializer) || initializer.ArgumentList.Arguments.Count != 0))
                { return Unknown("UnsupportedManagedConstructor"); }
                var model = Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, declaration.SyntaxTree);
                var body = declaration.Body is { } block ? model.GetOperation(block, _cancellation) :
                    declaration.ExpressionBody is { } arrow ? model.GetOperation(arrow.Expression, _cancellation) : null;
                if (body is null)
                { return Unknown("MissingConstructorBody"); }
                constructorBody = body;
                effects = effects.Add(CallableBodyCore(constructor, body, depth + 1));
            }
            effects = WithActivation(constructor, constructorBody, effects);
            if (creation.Initializer is { } objectInitializer)
            { effects = effects.Add(Sequence(objectInitializer.Initializers, depth + 1)); }
            return arguments.Add(allocation).Add(effects);
        }
        finally
        {
            _activeMethods.Remove(constructor);
            foreach (var parameter in constructor.Parameters)
            {
                RemoveArgumentBounds(parameter);
            }
        }

    }

    private void AddFieldInitializer(Compilation compilation, ExpressionSyntax value, List<IOperation> initializers)
    {
        compilation = ArgumentNullGuard.NotNull(compilation, nameof(compilation));
        value = ArgumentNullGuard.NotNull(value, nameof(value));
        initializers = ArgumentNullGuard.NotNull(initializers, nameof(initializers));
        var model = Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, value.SyntaxTree);
        if (model.GetOperation(value, _cancellation) is { } operation)
        { initializers.Add(operation); }
        else
        { _unknown ??= "MissingFieldInitializer"; }
    }

    private static bool TryAddDeclaredStorage(ITypeSymbol type, ImmutableArray<ResourceStorageKind>.Builder kinds)
    {
        kinds = ArgumentNullGuard.NotNull(kinds, nameof(kinds));
        if (!SupportedType(type))
        { return false; }
        kinds.Add(type.IsReferenceType ? ResourceStorageKind.Reference : Storage(type));
        return true;
    }
}
