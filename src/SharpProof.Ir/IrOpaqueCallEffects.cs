namespace SharpProof.Ir;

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
    ReadsAmbient = 512,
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
    internal const long AnyStateReadsMask = 0x1FL;
    internal const long AnyStateWritesMask = 0x3E0L;
    internal const long AllEffectsMask = 0xFFFFL;

    internal static long ProjectEffectBits(IrOpaqueCallEffects effects)
    {
        if ((effects & IrOpaqueCallEffects.All) == IrOpaqueCallEffects.All)
        { return AllEffectsMask; }
        var projected = 0L;
        if ((effects & IrOpaqueCallEffects.Writes) != 0)
        { projected |= AnyStateWritesMask; }
        if ((effects & IrOpaqueCallEffects.Reads) != 0)
        { projected |= AnyStateReadsMask; }
        if ((effects & IrOpaqueCallEffects.ReadsAmbient) != 0)
        { projected |= 1L << 4; }
        if ((effects & IrOpaqueCallEffects.Allocates) != 0)
        { projected |= 1L << 10; }
        if ((effects & IrOpaqueCallEffects.Throws) != 0)
        { projected |= 1L << 11; }
        if ((effects & IrOpaqueCallEffects.Synchronizes) != 0)
        { projected |= 1L << 12; }
        if ((effects & IrOpaqueCallEffects.InputOutput) != 0)
        { projected |= (1L << 4) | (1L << 9); }
        if ((effects & IrOpaqueCallEffects.Nondeterminism) != 0)
        { projected |= 1L << 13; }
        if ((effects & IrOpaqueCallEffects.NativeCode) != 0)
        { projected |= 1L << 14; }
        if ((effects & IrOpaqueCallEffects.Reflection) != 0)
        { projected |= 1L << 15; }
        return projected;
    }

    internal static int ProjectCapabilityBits(IrOpaqueCallEffects effects)
    {
        if (Capabilities(effects) is { } declared)
        { return declared; }
        if ((effects & IrOpaqueCallEffects.All) == IrOpaqueCallEffects.All)
        { return CapabilityMask; }
        var capabilities = 0;
        if ((effects & IrOpaqueCallEffects.InputOutput) != 0)
        { capabilities |= 1 << 0; }
        if ((effects & IrOpaqueCallEffects.Nondeterminism) != 0)
        { capabilities |= 1 << 9; }
        if ((effects & IrOpaqueCallEffects.Reflection) != 0)
        { capabilities |= 1 << 10; }
        if ((effects & IrOpaqueCallEffects.Synchronizes) != 0)
        { capabilities |= 1 << 11; }
        if ((effects & IrOpaqueCallEffects.NativeCode) != 0)
        { capabilities |= 1 << 12; }
        return capabilities;
    }

    internal static IrOpaqueCallEffects WithCapabilities(IrOpaqueCallEffects effects, int capabilities)
    {
        if ((capabilities & ~CapabilityMask) != 0)
        {
            return IrOpaqueCallEffects.All | IrOpaqueCallEffects.ReadsAmbient |
                IrOpaqueCallEffects.DeclaredCapabilities |
                (IrOpaqueCallEffects)(CapabilityMask << CapabilityShift);
        }
        return (effects & (IrOpaqueCallEffects.All | IrOpaqueCallEffects.ReadsAmbient)) | IrOpaqueCallEffects.DeclaredCapabilities |
            (IrOpaqueCallEffects)(capabilities << CapabilityShift);
    }

    internal static bool IsObservablyImpure(IrOpaqueCallEffects effects)
    {
        const IrOpaqueCallEffects Impure = IrOpaqueCallEffects.Writes | IrOpaqueCallEffects.Synchronizes |
            IrOpaqueCallEffects.InputOutput | IrOpaqueCallEffects.NativeCode | IrOpaqueCallEffects.Reflection |
            IrOpaqueCallEffects.Nondeterminism | IrOpaqueCallEffects.ReadsAmbient;
        return effects == IrOpaqueCallEffects.All || (effects & Impure) != 0 || Capabilities(effects) is not (null or 0);
    }

    internal static int? Capabilities(IrOpaqueCallEffects effects)
    {
        return (effects & IrOpaqueCallEffects.DeclaredCapabilities) != 0
            ? ((int)effects >> CapabilityShift) & CapabilityMask : null;
    }

    internal const string BeyondMaximumArrayLength = "array:beyond-maximum-length";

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

    internal static IrOpaqueCallEffects Effects(IrFactory factory, OperationId site)
    {
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        ArgumentNullGuard.NotNull(factory, nameof(factory));
        var label = IrOperationSites.Label(factory, site);
        if (!label.StartsWith(Prefix))
        { return IrOpaqueCallEffects.All; }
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
