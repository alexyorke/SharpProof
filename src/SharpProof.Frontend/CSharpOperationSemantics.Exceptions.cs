namespace SharpProof.Frontend;

internal static partial class CSharpOperationSemantics
{
    private static readonly ImmutableArray<IrExceptionKind> RuntimeExceptionKinds =
        Enum.GetValues(typeof(IrExceptionKind)).Cast<IrExceptionKind>().ToImmutableArray();

    private static INamedTypeSymbol? CoreType(IAssemblySymbol core, string metadataName)
    {
        return core.GetTypeByMetadataName(metadataName) ?? core.ResolveForwardedType(metadataName);
    }

    private static INamedTypeSymbol? ExceptionBound(ITypeSymbol? type, INamedTypeSymbol? systemException)
    {
        if (systemException == null)
        { return null; }
        if (type is INamedTypeSymbol { TypeKind: TypeKind.Class } concrete)
        { return DerivesFrom(concrete, systemException) ? concrete : null; }
        if (type is not ITypeParameterSymbol parameter)
        { return null; }
        INamedTypeSymbol? resolved = null;
        var visited = new HashSet<ITypeParameterSymbol>(SymbolEqualityComparer.Default);
        var pending = new Stack<ITypeParameterSymbol>();
        if (visited.Add(parameter))
        { pending.Push(parameter); }
        var steps = 0;
        while (pending.Count != 0)
        {
            if (++steps > 64)
            { return null; }
            var current = pending.Pop();
            foreach (var constraint in current.ConstraintTypes)
            {
                if (constraint is INamedTypeSymbol { TypeKind: TypeKind.Class } named)
                {
                    if (!DerivesFrom(named, systemException))
                    { return null; }
                    if (resolved == null || DerivesFrom(named, resolved))
                    { resolved = named; }
                    else if (!DerivesFrom(resolved, named))
                    { return null; }
                }
                else if (constraint is ITypeParameterSymbol next && visited.Add(next))
                { pending.Push(next); }
            }
        }
        return resolved;
    }

    internal static bool TryCatchKinds(Compilation compilation, ITypeSymbol? catchType,
        out ImmutableArray<IrExceptionKind> kinds, out ITypeSymbol? effective)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        var core = compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly;
        var systemException = CoreType(core, "System.Exception");
        effective = catchType is null or { SpecialType: SpecialType.System_Object }
            ? catchType : ExceptionBound(catchType, systemException);
        if (catchType != null && effective == null)
        {
            kinds = default;
            return false;
        }
        var matched = ImmutableArray.CreateBuilder<IrExceptionKind>();
        foreach (var kind in RuntimeExceptionKinds)
        {
            var runtime = CoreType(core, IrExceptionKindFacts.MetadataName(kind));
            if (runtime == null)
            {
                kinds = default;
                return false;
            }
            for (var ancestor = runtime; ancestor != null; ancestor = ancestor.BaseType)
            {
                if (effective == null || SymbolEqualityComparer.Default.Equals(ancestor, effective))
                {
                    matched.Add(kind);
                    break;
                }
            }
        }
        kinds = matched.ToImmutable();
        return true;
    }

    internal static bool DerivesFrom(ITypeSymbol? type, ITypeSymbol? ancestor)
    {
        for (var current = type; current != null && ancestor != null; current = current.BaseType)
        {
            if (SymbolEqualityComparer.Default.Equals(current, ancestor))
            { return true; }
        }
        return false;
    }

    internal static IOperation ThrownOperand(IOperation thrown)
    {
        thrown = RepositoryParameterGuard.NotNull(thrown, nameof(thrown));
        while (thrown is IConversionOperation { IsImplicit: true, OperatorMethod: null, Conversion.IsReference: true } conversion)
        { thrown = conversion.Operand; }
        return thrown;
    }

    internal static INamedTypeSymbol? ThrownType(Compilation compilation, IOperation operand)
    {
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        operand = RepositoryParameterGuard.NotNull(operand, nameof(operand));
        var core = compilation.GetSpecialType(SpecialType.System_Object).ContainingAssembly;
        return ExceptionBound(operand.Type, CoreType(core, "System.Exception"));
    }

    internal static bool IsCoreExceptionCreation(IObjectCreationOperation creation, IMethodSymbol? target = null)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        target ??= creation.Constructor;
        if (creation.Initializer != null || target == null ||
            (creation.Arguments.Length != target.Parameters.Length && ExceptionConstructorMessageGuard(target) != -1) ||
            CoreException(creation.Type) is not { } exception ||
            !SymbolEqualityComparer.Default.Equals(target.ContainingAssembly, exception.ContainingAssembly) &&
                !IsAuditedMessageExceptionDeclaration(target))
        { return false; }
        var aggregate = SymbolEqualityComparer.Default.Equals(target.ContainingType,
            exception.ContainingAssembly.GetTypeByMetadataName("System.AggregateException"));
        return target.Parameters.All(parameter => parameter.RefKind == RefKind.None &&
                (parameter.Type.SpecialType == SpecialType.System_String || SymbolEqualityComparer.Default.Equals(parameter.Type, exception))) &&
            creation.Arguments.All(argument => argument is { ArgumentKind: ArgumentKind.Explicit or ArgumentKind.DefaultValue, Parameter: { } parameter } &&
                (!aggregate || !SymbolEqualityComparer.Default.Equals(parameter.Type, exception) ||
                    ThrownOperand(argument.Value) is IObjectCreationOperation));
    }

    internal static IMethodSymbol? ForwardedCoreExceptionConstructor(IObjectCreationOperation creation, Compilation? compilation,
        CancellationToken cancellationToken)
    {
        creation = RepositoryParameterGuard.NotNull(creation, nameof(creation));
        if (compilation == null || creation.Constructor is not { DeclaringSyntaxReferences.Length: 1 } constructor ||
            !compilation.ContainsSyntaxTree(constructor.DeclaringSyntaxReferences[0].SyntaxTree) || HasSynchronizedEntry(constructor) ||
            !HasNoInitializationMembers(constructor.ContainingType, cancellationToken))
        { return null; }
        var model = Frontend.Host.CompilationModelProvider.GetSemanticModel(compilation, constructor.DeclaringSyntaxReferences[0].SyntaxTree);
        if (model.GetOperation(constructor.DeclaringSyntaxReferences[0].GetSyntax(cancellationToken), cancellationToken) is not IConstructorBodyOperation
            {
                BlockBody.Operations.IsEmpty: true,
                Initializer: IExpressionStatementOperation { Operation: IInvocationOperation { Instance: IInstanceReferenceOperation } call }
            } || !IsConstructorOnType(call.TargetMethod, constructor.ContainingType.BaseType) ||
            !IsCoreExceptionCreation(creation, call.TargetMethod))
        { return null; }
        // Callback-free base constructors read no argument position downstream (guard -1
        // returns before any positional use); other paths keep count/ordinal forwarding.
        var callbackFree = ExceptionConstructorMessageGuard(call.TargetMethod) == -1 && constructor.Parameters.All(parameter => parameter.RefKind == RefKind.None);
        return (callbackFree || call.Arguments.Length == constructor.Parameters.Length) && call.Arguments.All(argument => argument is
                { ArgumentKind: ArgumentKind.Explicit, Parameter: { } formal, Value: IParameterReferenceOperation { Parameter: { RefKind: RefKind.None } source } } &&
                (callbackFree || source.Ordinal == formal.Ordinal) &&
                SymbolEqualityComparer.Default.Equals(source.ContainingSymbol, constructor.OriginalDefinition) &&
                SymbolEqualityComparer.Default.Equals(source.Type, formal.Type)) ? call.TargetMethod : null;
    }

    private static bool HasNoInitializationMembers(INamedTypeSymbol type, CancellationToken cancellationToken)
    {
        foreach (var member in type.GetMembers())
        {
            if (member is IMethodSymbol { MethodKind: MethodKind.StaticConstructor or MethodKind.Destructor } or IPropertySymbol { IsOverride: true })
            { return false; }
            if (member is IFieldSymbol { IsStatic: false } field)
            {
                var references = field.IsImplicitlyDeclared ? field.AssociatedSymbol?.DeclaringSyntaxReferences ?? default : field.DeclaringSyntaxReferences;
                if (references.IsDefaultOrEmpty || !references.All(reference =>
                    reference.GetSyntax(cancellationToken) is Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax { Initializer: null } or
                        Microsoft.CodeAnalysis.CSharp.Syntax.PropertyDeclarationSyntax { Initializer: null }))
                { return false; }
            }
            else if (member is IEventSymbol { IsStatic: false } ev &&
                (ev.DeclaringSyntaxReferences.IsDefaultOrEmpty || ev.DeclaringSyntaxReferences.Any(reference =>
                    reference.GetSyntax(cancellationToken) is Microsoft.CodeAnalysis.CSharp.Syntax.VariableDeclaratorSyntax { Initializer: not null })))
            { return false; }
        }
        return true;
    }

    internal static bool IsAuditedMessageExceptionDeclaration(ISymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        return symbol is IMethodSymbol { MethodKind: MethodKind.Constructor } constructor &&
            IsFrameworkCollectionMember(constructor) && constructor.OriginalDefinition.GetDocumentationCommentId() is
                "M:System.Collections.Generic.KeyNotFoundException.#ctor(System.String)" or
                "M:System.ArgumentException.#ctor(System.String)" or "M:System.ArgumentException.#ctor(System.String,System.String)";
    }

    internal static bool IsExceptionResourceLockDeclaration(ISymbol symbol)
    {
        symbol = RepositoryParameterGuard.NotNull(symbol, nameof(symbol));
        return symbol is IMethodSymbol constructor && constructor.ContainingAssembly.Identity.Version == new Version(10, 0, 0, 0) &&
            ExceptionInitializationKind(constructor) != null;
    }

    internal static int? ExceptionConstructorMessageGuard(IMethodSymbol constructor)
    {
        constructor = RepositoryParameterGuard.NotNull(constructor, nameof(constructor));
        if (constructor.MethodKind != MethodKind.Constructor || !IsFrameworkCollectionMember(constructor))
        { return null; }
        var id = constructor.OriginalDefinition.GetDocumentationCommentId();
        if (id != null && CallbackFreeExceptionConstructors.Contains(id))
        { return -1; }
        return id != null && NullMessageExceptionConstructors.TryGetValue(id, out var ordinal) ? ordinal : null;
    }

    internal static string? ExceptionInitializationKind(IMethodSymbol constructor)
    {
        constructor = RepositoryParameterGuard.NotNull(constructor, nameof(constructor));
        if (constructor.MethodKind != MethodKind.Constructor || !IsFrameworkCollectionMember(constructor))
        { return null; }
        return constructor.OriginalDefinition.GetDocumentationCommentId() switch
        {
            "M:System.ArgumentException.#ctor" => "Argument",
            "M:System.ArgumentNullException.#ctor" => "ArgumentNull",
            "M:System.ArgumentNullException.#ctor(System.String)" => "ArgumentNullName",
            "M:System.ArgumentOutOfRangeException.#ctor" => "ArgumentRange",
            "M:System.ArgumentOutOfRangeException.#ctor(System.String)" => "ArgumentRangeName",
            "M:System.InvalidOperationException.#ctor" => "InvalidOperation",
            "M:System.InvalidOperationException.#ctor(System.String)" => "InvalidOperationNull",
            "M:System.DivideByZeroException.#ctor" => "DivideByZero",
            "M:System.NotSupportedException.#ctor" => "NotSupported",
            "M:System.NotImplementedException.#ctor" => "NotImplemented",
            "M:System.IO.IOException.#ctor" => "IOException",
            "M:System.ObjectDisposedException.#ctor(System.String)" => "ObjectDisposedName",
            "M:System.AggregateException.#ctor" => "Aggregate",
            "M:System.AggregateException.#ctor(System.String)" => "AggregateNull",
            "M:System.Collections.Generic.KeyNotFoundException.#ctor(System.String)" => "KeyNotFoundNull",
            _ => null
        };
    }

    private static readonly ImmutableHashSet<string> CallbackFreeExceptionConstructors =
        ImmutableHashSet.Create(StringComparer.Ordinal,
            "M:System.ApplicationException.#ctor(System.String,System.Exception)",
            "M:System.ApplicationException.#ctor(System.String)",
            "M:System.ArgumentException.#ctor(System.String,System.Exception)",
            "M:System.ArgumentException.#ctor(System.String,System.String,System.Exception)",
            "M:System.ArgumentException.#ctor(System.String,System.String)",
            "M:System.ArgumentException.#ctor(System.String)",
            "M:System.BadImageFormatException.#ctor(System.String,System.Exception)",
            "M:System.BadImageFormatException.#ctor(System.String,System.String,System.Exception)",
            "M:System.BadImageFormatException.#ctor(System.String,System.String)",
            "M:System.BadImageFormatException.#ctor(System.String)",
            "M:System.ComponentModel.Win32Exception.#ctor",
            "M:System.ContextMarshalException.#ctor(System.String,System.Exception)",
            "M:System.ContextMarshalException.#ctor(System.String)",
            "M:System.Exception.#ctor",
            "M:System.Exception.#ctor(System.String,System.Exception)",
            "M:System.Exception.#ctor(System.String)",
            "M:System.InsufficientMemoryException.#ctor",
            "M:System.InsufficientMemoryException.#ctor(System.String,System.Exception)",
            "M:System.InsufficientMemoryException.#ctor(System.String)",
            "M:System.InvalidTimeZoneException.#ctor",
            "M:System.InvalidTimeZoneException.#ctor(System.String,System.Exception)",
            "M:System.InvalidTimeZoneException.#ctor(System.String)",
            "M:System.IO.FileLoadException.#ctor(System.String,System.Exception)",
            "M:System.IO.FileLoadException.#ctor(System.String,System.String,System.Exception)",
            "M:System.IO.FileLoadException.#ctor(System.String,System.String)",
            "M:System.IO.FileLoadException.#ctor(System.String)",
            "M:System.IO.FileNotFoundException.#ctor(System.String,System.Exception)",
            "M:System.IO.FileNotFoundException.#ctor(System.String,System.String,System.Exception)",
            "M:System.IO.FileNotFoundException.#ctor(System.String,System.String)",
            "M:System.IO.FileNotFoundException.#ctor(System.String)",
            "M:System.IO.IOException.#ctor(System.String,System.Exception)",
            "M:System.IO.IOException.#ctor(System.String)",
            "M:System.OutOfMemoryException.#ctor",
            "M:System.OutOfMemoryException.#ctor(System.String,System.Exception)",
            "M:System.OutOfMemoryException.#ctor(System.String)",
            "M:System.Reflection.TargetException.#ctor",
            "M:System.Reflection.TargetException.#ctor(System.String,System.Exception)",
            "M:System.Reflection.TargetException.#ctor(System.String)",
            "M:System.SystemException.#ctor(System.String,System.Exception)",
            "M:System.SystemException.#ctor(System.String)",
            "M:System.Text.DecoderFallbackException.#ctor(System.String,System.Exception)",
            "M:System.Text.DecoderFallbackException.#ctor(System.String)",
            "M:System.Text.EncoderFallbackException.#ctor(System.String,System.Exception)",
            "M:System.Text.EncoderFallbackException.#ctor(System.String)",
            "M:System.Threading.LockRecursionException.#ctor",
            "M:System.Threading.LockRecursionException.#ctor(System.String,System.Exception)",
            "M:System.Threading.LockRecursionException.#ctor(System.String)",
            "M:System.Threading.ThreadInterruptedException.#ctor",
            "M:System.Threading.ThreadInterruptedException.#ctor(System.String,System.Exception)",
            "M:System.Threading.ThreadInterruptedException.#ctor(System.String)",
            "M:System.TimeZoneNotFoundException.#ctor",
            "M:System.TimeZoneNotFoundException.#ctor(System.String,System.Exception)",
            "M:System.TimeZoneNotFoundException.#ctor(System.String)",
            "M:System.TypeLoadException.#ctor(System.String,System.Exception)",
            "M:System.TypeLoadException.#ctor(System.String)");

    private static readonly ImmutableDictionary<string, int> NullMessageExceptionConstructors =
        CreateNullMessageExceptionConstructors();

    private static ImmutableDictionary<string, int> CreateNullMessageExceptionConstructors()
    {
        var constructors = ImmutableDictionary.CreateBuilder<string, int>(StringComparer.Ordinal);
        constructors["M:System.AccessViolationException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.AccessViolationException.#ctor(System.String)"] = 0;
        constructors["M:System.AggregateException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.AggregateException.#ctor(System.String)"] = 0;
        constructors["M:System.AppDomainUnloadedException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.AppDomainUnloadedException.#ctor(System.String)"] = 0;
        constructors["M:System.ArgumentNullException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.ArgumentNullException.#ctor(System.String,System.String)"] = 1;
        constructors["M:System.ArgumentOutOfRangeException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.ArgumentOutOfRangeException.#ctor(System.String,System.String)"] = 1;
        constructors["M:System.ArithmeticException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.ArithmeticException.#ctor(System.String)"] = 0;
        constructors["M:System.ArrayTypeMismatchException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.ArrayTypeMismatchException.#ctor(System.String)"] = 0;
        constructors["M:System.CannotUnloadAppDomainException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.CannotUnloadAppDomainException.#ctor(System.String)"] = 0;
        constructors["M:System.Collections.Generic.KeyNotFoundException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Collections.Generic.KeyNotFoundException.#ctor(System.String)"] = 0;
        constructors["M:System.ComponentModel.Win32Exception.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.ComponentModel.Win32Exception.#ctor(System.String)"] = 0;
        constructors["M:System.DataMisalignedException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.DataMisalignedException.#ctor(System.String)"] = 0;
        constructors["M:System.Diagnostics.Tracing.EventSourceException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Diagnostics.Tracing.EventSourceException.#ctor(System.String)"] = 0;
        constructors["M:System.Diagnostics.UnreachableException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Diagnostics.UnreachableException.#ctor(System.String)"] = 0;
        constructors["M:System.DivideByZeroException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.DivideByZeroException.#ctor(System.String)"] = 0;
        constructors["M:System.DllNotFoundException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.DllNotFoundException.#ctor(System.String)"] = 0;
        constructors["M:System.DuplicateWaitObjectException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.DuplicateWaitObjectException.#ctor(System.String,System.String)"] = 1;
        constructors["M:System.EntryPointNotFoundException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.EntryPointNotFoundException.#ctor(System.String)"] = 0;
        constructors["M:System.ExecutionEngineException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.ExecutionEngineException.#ctor(System.String)"] = 0;
        constructors["M:System.FieldAccessException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.FieldAccessException.#ctor(System.String)"] = 0;
        constructors["M:System.FormatException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.FormatException.#ctor(System.String)"] = 0;
        constructors["M:System.Globalization.CultureNotFoundException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Globalization.CultureNotFoundException.#ctor(System.String,System.String,System.Exception)"] = 0;
        constructors["M:System.Globalization.CultureNotFoundException.#ctor(System.String,System.String,System.String)"] = 2;
        constructors["M:System.Globalization.CultureNotFoundException.#ctor(System.String,System.String)"] = 1;
        constructors["M:System.Globalization.CultureNotFoundException.#ctor(System.String)"] = 0;
        constructors["M:System.IndexOutOfRangeException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.IndexOutOfRangeException.#ctor(System.String)"] = 0;
        constructors["M:System.InsufficientExecutionStackException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.InsufficientExecutionStackException.#ctor(System.String)"] = 0;
        constructors["M:System.InvalidCastException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.InvalidCastException.#ctor(System.String)"] = 0;
        constructors["M:System.InvalidOperationException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.InvalidOperationException.#ctor(System.String)"] = 0;
        constructors["M:System.InvalidProgramException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.InvalidProgramException.#ctor(System.String)"] = 0;
        constructors["M:System.IO.DirectoryNotFoundException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.IO.DirectoryNotFoundException.#ctor(System.String)"] = 0;
        constructors["M:System.IO.EndOfStreamException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.IO.EndOfStreamException.#ctor(System.String)"] = 0;
        constructors["M:System.IO.InvalidDataException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.IO.InvalidDataException.#ctor(System.String)"] = 0;
        constructors["M:System.IO.PathTooLongException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.IO.PathTooLongException.#ctor(System.String)"] = 0;
        constructors["M:System.MemberAccessException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.MemberAccessException.#ctor(System.String)"] = 0;
        constructors["M:System.MethodAccessException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.MethodAccessException.#ctor(System.String)"] = 0;
        constructors["M:System.MissingFieldException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.MissingFieldException.#ctor(System.String)"] = 0;
        constructors["M:System.MissingMemberException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.MissingMemberException.#ctor(System.String)"] = 0;
        constructors["M:System.MissingMethodException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.MissingMethodException.#ctor(System.String)"] = 0;
        constructors["M:System.MulticastNotSupportedException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.MulticastNotSupportedException.#ctor(System.String)"] = 0;
        constructors["M:System.NotFiniteNumberException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.NotFiniteNumberException.#ctor(System.String)"] = 0;
        constructors["M:System.NotImplementedException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.NotImplementedException.#ctor(System.String)"] = 0;
        constructors["M:System.NotSupportedException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.NotSupportedException.#ctor(System.String)"] = 0;
        constructors["M:System.NullReferenceException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.NullReferenceException.#ctor(System.String)"] = 0;
        constructors["M:System.ObjectDisposedException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.ObjectDisposedException.#ctor(System.String,System.String)"] = 1;
        constructors["M:System.OperationCanceledException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.OperationCanceledException.#ctor(System.String)"] = 0;
        constructors["M:System.OverflowException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.OverflowException.#ctor(System.String)"] = 0;
        constructors["M:System.PlatformNotSupportedException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.PlatformNotSupportedException.#ctor(System.String)"] = 0;
        constructors["M:System.RankException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.RankException.#ctor(System.String)"] = 0;
        constructors["M:System.Reflection.AmbiguousMatchException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Reflection.AmbiguousMatchException.#ctor(System.String)"] = 0;
        constructors["M:System.Reflection.CustomAttributeFormatException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Reflection.CustomAttributeFormatException.#ctor(System.String)"] = 0;
        constructors["M:System.Reflection.InvalidFilterCriteriaException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Reflection.InvalidFilterCriteriaException.#ctor(System.String)"] = 0;
        constructors["M:System.Reflection.TargetInvocationException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Reflection.TargetParameterCountException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Reflection.TargetParameterCountException.#ctor(System.String)"] = 0;
        constructors["M:System.Resources.MissingManifestResourceException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Resources.MissingManifestResourceException.#ctor(System.String)"] = 0;
        constructors["M:System.Resources.MissingSatelliteAssemblyException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Resources.MissingSatelliteAssemblyException.#ctor(System.String,System.String)"] = 0;
        constructors["M:System.Resources.MissingSatelliteAssemblyException.#ctor(System.String)"] = 0;
        constructors["M:System.Runtime.AmbiguousImplementationException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Runtime.AmbiguousImplementationException.#ctor(System.String)"] = 0;
        constructors["M:System.Runtime.CompilerServices.SwitchExpressionException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Runtime.CompilerServices.SwitchExpressionException.#ctor(System.String)"] = 0;
        constructors["M:System.Runtime.InteropServices.COMException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Runtime.InteropServices.COMException.#ctor(System.String)"] = 0;
        constructors["M:System.Runtime.InteropServices.ExternalException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Runtime.InteropServices.ExternalException.#ctor(System.String)"] = 0;
        constructors["M:System.Runtime.InteropServices.InvalidComObjectException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Runtime.InteropServices.InvalidComObjectException.#ctor(System.String)"] = 0;
        constructors["M:System.Runtime.InteropServices.InvalidOleVariantTypeException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Runtime.InteropServices.InvalidOleVariantTypeException.#ctor(System.String)"] = 0;
        constructors["M:System.Runtime.InteropServices.MarshalDirectiveException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Runtime.InteropServices.MarshalDirectiveException.#ctor(System.String)"] = 0;
        constructors["M:System.Runtime.InteropServices.SafeArrayRankMismatchException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Runtime.InteropServices.SafeArrayRankMismatchException.#ctor(System.String)"] = 0;
        constructors["M:System.Runtime.InteropServices.SafeArrayTypeMismatchException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Runtime.InteropServices.SafeArrayTypeMismatchException.#ctor(System.String)"] = 0;
        constructors["M:System.Runtime.InteropServices.SEHException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Runtime.InteropServices.SEHException.#ctor(System.String)"] = 0;
        constructors["M:System.Runtime.Serialization.SerializationException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Runtime.Serialization.SerializationException.#ctor(System.String)"] = 0;
        constructors["M:System.Security.Cryptography.CryptographicException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Security.Cryptography.CryptographicException.#ctor(System.String)"] = 0;
        constructors["M:System.Security.SecurityException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Security.SecurityException.#ctor(System.String)"] = 0;
        constructors["M:System.Security.VerificationException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Security.VerificationException.#ctor(System.String)"] = 0;
        constructors["M:System.StackOverflowException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.StackOverflowException.#ctor(System.String)"] = 0;
        constructors["M:System.Threading.AbandonedMutexException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Threading.AbandonedMutexException.#ctor(System.String)"] = 0;
        constructors["M:System.Threading.SemaphoreFullException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Threading.SemaphoreFullException.#ctor(System.String)"] = 0;
        constructors["M:System.Threading.SynchronizationLockException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Threading.SynchronizationLockException.#ctor(System.String)"] = 0;
        constructors["M:System.Threading.Tasks.TaskCanceledException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Threading.Tasks.TaskCanceledException.#ctor(System.String)"] = 0;
        constructors["M:System.Threading.Tasks.TaskSchedulerException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Threading.Tasks.TaskSchedulerException.#ctor(System.String)"] = 0;
        constructors["M:System.Threading.ThreadStateException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Threading.ThreadStateException.#ctor(System.String)"] = 0;
        constructors["M:System.Threading.WaitHandleCannotBeOpenedException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.Threading.WaitHandleCannotBeOpenedException.#ctor(System.String)"] = 0;
        constructors["M:System.TimeoutException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.TimeoutException.#ctor(System.String)"] = 0;
        constructors["M:System.TypeAccessException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.TypeAccessException.#ctor(System.String)"] = 0;
        constructors["M:System.TypeUnloadedException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.TypeUnloadedException.#ctor(System.String)"] = 0;
        constructors["M:System.UnauthorizedAccessException.#ctor(System.String,System.Exception)"] = 0;
        constructors["M:System.UnauthorizedAccessException.#ctor(System.String)"] = 0;
        return constructors.ToImmutable();
    }

    private static INamedTypeSymbol? CoreException(ITypeSymbol? type)
    {
        INamedTypeSymbol? exception = null;
        for (var current = type as INamedTypeSymbol; current != null; current = current.BaseType)
        {
            if (current.SpecialType == SpecialType.System_Object)
            {
                return exception != null && SymbolEqualityComparer.Default.Equals(exception.ContainingAssembly, current.ContainingAssembly)
                    ? exception : null;
            }
            if (current is { Name: "Exception", Arity: 0, ContainingType: null, ContainingNamespace: { Name: "System", ContainingNamespace.IsGlobalNamespace: true } })
            { exception = current; }
        }
        return null;
    }

    internal static bool IsNullThrow(IOperation? expression)
    {
        var depth = 0;
        while (expression is IConversionOperation { OperatorMethod: null } conversion && depth++ < 256)
        { expression = conversion.Operand; }
        return expression is { ConstantValue.HasValue: true } && expression.ConstantValue.Value == null &&
            expression.Kind is OperationKind.Literal or OperationKind.DefaultValue;
    }
}
