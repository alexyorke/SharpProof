namespace SharpProof.Ir;

// What an opaque call may do. The frontend records it in the call site's
// description; a call without an API specification may do all of it.
[Flags]
internal enum IrOpaqueCallEffects
{
    None = 0,
    Throws = 1,
    Allocates = 2,
    Writes = 4,
    Synchronizes = 8,
    InputOutput = 16,
    NativeCode = 32,
    Reflection = 64,
    Nondeterminism = 128,
    Reads = 256,
    All = 511,
    // Reads ambient state such as a clock or the environment; Reads covers it.
    ReadsAmbient = 512,
    // A callee whose trusted contract declares its capabilities carries them,
    // as SharpProofCapability flags, from bit CapabilityShift up.
    DeclaredCapabilities = 1 << 15
}

internal static class IrOpaqueCallSite
{
    private const string Prefix = "opaque-call:";
    private const string DefaultComparerReplayPrefix = "framework-default-comparer:";
    internal const string DefaultComparerValuePrefix = "framework-default-comparer-value:";

    internal static bool IsDefaultComparerValueView(IrFactory factory, IrTypeId declared, IrTypeId view)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.ThrowIfInvalid(declared.IsDefault, nameof(declared));
        RepositoryParameterGuard.ThrowIfInvalid(view.IsDefault, nameof(view));
        // Comparer<T> directly extends Object. Its observed implementation is
        // not evidence that it belongs to an arbitrary source-defined subtype.
        return view == declared || view == factory.ObjectType || factory.GetImplementedReferenceInterfaces(declared).Contains(view);
    }

    internal static bool IsDefaultComparerValueName(string name)
    {
        name = RepositoryParameterGuard.NotNull(name, nameof(name));
        if (!name.StartsWith(DefaultComparerValuePrefix, StringComparison.Ordinal))
        { return false; }
        var kind = name.Substring(DefaultComparerValuePrefix.Length);
        return kind == "symbolic" || IsDefaultComparerPrimitive(kind);
    }

    internal static string? DefaultComparerValuePrimitive(IrFactory factory, IrOpaqueTerm term)
    {
        var kind = DefaultComparerValueKind(factory, term);
        return kind != null && IsDefaultComparerPrimitive(kind) ? kind : null;
    }

    internal static string? DefaultComparerValueKind(IrFactory factory, IrOpaqueTerm term)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        term = RepositoryParameterGuard.NotNull(term, nameof(term));
        if (term.Purity != IrOpaquePurity.Pure || term.Receiver != null || !term.Arguments.IsEmpty ||
            factory.GetTypeInfo(term.Type).Kind != IrTypeKind.Reference)
        { return null; }
        var member = factory.GetMemberInfo(term.Member);
        if (!member.IsStatic || !member.ParameterTypes.IsEmpty || member.ReturnType != term.Type || member.DeclaringType != term.Type)
        { return null; }
        var name = factory.GetString(member.Name);
        if (!IsDefaultComparerValueName(name))
        { return null; }
        return name.Substring(DefaultComparerValuePrefix.Length);
    }

    internal static string DefaultComparerReplay(string primitive)
    {
        primitive = RepositoryParameterGuard.NotNull(primitive, nameof(primitive));
        if (!IsDefaultComparerPrimitive(primitive))
        { throw new ArgumentOutOfRangeException(nameof(primitive)); }
        return DefaultComparerReplayPrefix + primitive;
    }

    internal static string? DefaultComparerReplayPrimitive(IrFactory factory, OperationId site)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        var description = IrOperationSites.Describe(factory, site);
        if (!description.StartsWith(DefaultComparerReplayPrefix, StringComparison.Ordinal))
        { return null; }
        var primitive = description.Substring(DefaultComparerReplayPrefix.Length);
        return IsDefaultComparerPrimitive(primitive) ? primitive : null;
    }

    private const string DictionaryInitializationPrefix = "framework-scalar-dictionary-ready:";

    private const string ExceptionInitializationPrefix = "framework-invariant-exception-ready:";
    private const string ScalarExceptionInitializationPrefix = "framework-invariant-scalar-fault-ready:";
    internal const string ExceptionResourceLockPrefix = "framework-exception-resource-lock:";

    internal static string ScalarExceptionInitialization(string kind)
    {
        kind = RepositoryParameterGuard.NotNull(kind, nameof(kind));
        if (kind != "MathAbsInt32")
        { throw new ArgumentOutOfRangeException(nameof(kind)); }
        return ScalarExceptionInitializationPrefix + kind;
    }

    internal static string? ScalarExceptionInitializationKind(IrFactory factory, OperationId site)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        var description = IrOperationSites.Describe(factory, site);
        return description == ScalarExceptionInitializationPrefix + "MathAbsInt32" ? "MathAbsInt32" : null;
    }

    internal static string ExceptionResourceLock(string kind)
    {
        kind = RepositoryParameterGuard.NotNull(kind, nameof(kind));
        if (!IsExceptionInitializationKind(kind))
        { throw new ArgumentOutOfRangeException(nameof(kind)); }
        return ExceptionResourceLockPrefix + kind;
    }

    internal static string? ExceptionResourceLockKind(IrFactory factory, OperationId site)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        var description = IrOperationSites.Describe(factory, site);
        if (!description.StartsWith(ExceptionResourceLockPrefix, StringComparison.Ordinal))
        { return null; }
        var kind = description.Substring(ExceptionResourceLockPrefix.Length);
        return IsExceptionInitializationKind(kind) ? kind : null;
    }

    internal static bool IsExceptionInitializationKind(string kind)
    {
        kind = RepositoryParameterGuard.NotNull(kind, nameof(kind));
        return kind is "Argument" or "ArgumentNull" or "ArgumentNullName" or "ArgumentRange" or "ArgumentRangeName" or
            "InvalidOperation" or "InvalidOperationNull" or "DivideByZero" or "IOException" or "ObjectDisposedName" or
            "Aggregate" or "AggregateNull" or "KeyNotFoundNull" or "NotSupported" or "NotImplemented";
    }

    internal static string ExceptionInitialization(string kind)
    {
        kind = RepositoryParameterGuard.NotNull(kind, nameof(kind));
        if (!IsExceptionInitializationKind(kind))
        { throw new ArgumentOutOfRangeException(nameof(kind)); }
        return ExceptionInitializationPrefix + kind;
    }

    internal static string? ExceptionInitializationKind(IrFactory factory, OperationId site)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        var description = IrOperationSites.Describe(factory, site);
        if (!description.StartsWith(ExceptionInitializationPrefix, StringComparison.Ordinal))
        { return null; }
        var kind = description.Substring(ExceptionInitializationPrefix.Length);
        return IsExceptionInitializationKind(kind) ? kind : null;
    }

    internal static string DictionaryInitialization(string primitive)
    {
        primitive = RepositoryParameterGuard.NotNull(primitive, nameof(primitive));
        if (!IsDefaultComparerPrimitive(primitive))
        { throw new ArgumentOutOfRangeException(nameof(primitive)); }
        return DictionaryInitializationPrefix + primitive;
    }

    internal static string? DictionaryInitializationPrimitive(IrFactory factory, OperationId site)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        var description = IrOperationSites.Describe(factory, site);
        if (!description.StartsWith(DictionaryInitializationPrefix, StringComparison.Ordinal))
        { return null; }
        var primitive = description.Substring(DictionaryInitializationPrefix.Length);
        return IsDefaultComparerPrimitive(primitive) ? primitive : null;
    }

    private const string IntegralConvertInitializationPrefix = "framework-integral-convert-ready:";

    internal static string IntegralConvertInitialization(string primitive)
    {
        primitive = RepositoryParameterGuard.NotNull(primitive, nameof(primitive));
        if (primitive != "System_Boolean" && !IsDefaultComparerPrimitive(primitive))
        { throw new ArgumentOutOfRangeException(nameof(primitive)); }
        return IntegralConvertInitializationPrefix + primitive;
    }

    internal static string? IntegralConvertInitializationPrimitive(IrFactory factory, OperationId site)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        var description = IrOperationSites.Describe(factory, site);
        if (!description.StartsWith(IntegralConvertInitializationPrefix, StringComparison.Ordinal))
        { return null; }
        var primitive = description.Substring(IntegralConvertInitializationPrefix.Length);
        return primitive == "System_Boolean" || IsDefaultComparerPrimitive(primitive) ? primitive : null;
    }

    private static bool IsDefaultComparerPrimitive(string primitive)
    {
        return primitive is "System_SByte" or "System_Byte" or "System_Int16" or "System_UInt16" or "System_Char" or
            "System_Int32" or "System_UInt32" or "System_Int64" or "System_UInt64";
    }
    private const int CapabilityShift = 16;
    private const int CapabilityMask = 0x1FFF;

    internal static IrOpaqueCallEffects WithCapabilities(IrOpaqueCallEffects effects, int capabilities)
    {
        return (effects & (IrOpaqueCallEffects.All | IrOpaqueCallEffects.ReadsAmbient)) | IrOpaqueCallEffects.DeclaredCapabilities |
            (IrOpaqueCallEffects)((capabilities & CapabilityMask) << CapabilityShift);
    }

    // Observable purity excludes writes, synchronization, ambient reads, I/O,
    // native code, reflection, nondeterminism and any capability.
    internal static bool IsObservablyImpure(IrOpaqueCallEffects effects)
    {
        const IrOpaqueCallEffects Impure = IrOpaqueCallEffects.Writes | IrOpaqueCallEffects.Synchronizes |
            IrOpaqueCallEffects.InputOutput | IrOpaqueCallEffects.NativeCode | IrOpaqueCallEffects.Reflection |
            IrOpaqueCallEffects.Nondeterminism | IrOpaqueCallEffects.ReadsAmbient;
        return effects == IrOpaqueCallEffects.All || (effects & Impure) != 0 || Capabilities(effects) is not (null or 0);
    }

    // The declared capabilities, or null when they follow from the effects.
    internal static int? Capabilities(IrOpaqueCallEffects effects)
    {
        return (effects & IrOpaqueCallEffects.DeclaredCapabilities) != 0
            ? ((int)effects >> CapabilityShift) & CapabilityMask : null;
    }

    // What the site of an array allocation past the largest supported length may do.
    internal const string BeyondMaximumArrayLength = "array:beyond-maximum-length";

    // The name of the member an opaque call calls, which is not a site's text.
    internal static string MemberName(string member)
    { member = RepositoryParameterGuard.NotNull(member, nameof(member)); return Prefix + member; }

    internal static bool IsOpaqueCall(IrFactory factory, OperationId site)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        return IrOperationSites.Label(factory, site).StartsWith(Prefix);
    }

    internal static string Describe(IrOpaqueCallEffects effects, string member)
    { member = RepositoryParameterGuard.NotNull(member, nameof(member)); return Label(effects, member).Text!; }

    internal static IrOperationLabel Label(IrOpaqueCallEffects effects, string member)
    { member = RepositoryParameterGuard.NotNull(member, nameof(member)); return new(Prefix, (int)effects, member); }

    // A recursive call to the callable being verified. It may do anything:
    // every check but purity treats it as an unknown call. Purity alone may
    // skip it, by induction on recursion depth: if the body is pure whenever
    // its nested calls are, the first impure step of any execution would sit
    // in a frame whose nested calls had all been pure, which the proof
    // excludes.
    private const string InductiveRootMember = "inductive-root:";
    private static readonly string InductiveRootPrefix = Describe(IrOpaqueCallEffects.All, InductiveRootMember);

    internal static IrOperationLabel InductiveRootCall(string member)
    { member = RepositoryParameterGuard.NotNull(member, nameof(member)); return Label(IrOpaqueCallEffects.All, InductiveRootMember + member); }

    internal static bool IsInductiveRootCall(IrFactory factory, OperationId site)
    {
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        ArgumentNullGuard.NotNull(factory, nameof(factory));
        return IrOperationSites.Label(factory, site).StartsWith(InductiveRootPrefix);
    }

    // A call site that does not carry this description may do anything.
    internal static IrOpaqueCallEffects Effects(IrFactory factory, OperationId site)
    {
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        ArgumentNullGuard.NotNull(factory, nameof(factory));
        var label = IrOperationSites.Label(factory, site);
        if (!label.StartsWith(Prefix))
        { return IrOpaqueCallEffects.All; }
        // A lowered site keeps its number; a decoded one has only the text.
        return (label.NumberAfter(Prefix) ?? WrittenEffects(label.Text!)) is { } value &&
            (value & ~((int)IrOpaqueCallEffects.All | (int)IrOpaqueCallEffects.ReadsAmbient |
                (int)IrOpaqueCallEffects.DeclaredCapabilities | CapabilityMask << CapabilityShift)) == 0
            ? (IrOpaqueCallEffects)value : IrOpaqueCallEffects.All;
    }

    private static int? WrittenEffects(string description)
    {
        description = RepositoryParameterGuard.NotNull(description, nameof(description));
        var end = description.IndexOf(':', Prefix.Length);
        return end > Prefix.Length && int.TryParse(description.Substring(Prefix.Length, end - Prefix.Length),
            NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : null;
    }
}
