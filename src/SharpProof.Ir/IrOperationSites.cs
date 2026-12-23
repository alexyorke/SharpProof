using System.Collections.Concurrent;

namespace SharpProof.Ir;

// The text of an operation says what kind of site it is. Every text something
// reads back is written and recognized here, or beside it: a write in
// IrWriteSites, an opaque call and a framework check in IrOpaqueCallSite. A
// portable program carries the text, so changing one changes the artifact.
internal static class IrOperationSites
{
    private const string FieldReadPrefix = "FieldReference@";
    private const string StaticFieldReadPrefix = "StaticFieldReference@";
    private const string StateReadPrefix = "StateReference@";
    private const string IncompletePrefix = "candidate:cfg:";
    private const string ThrowPrefix = "explicit-throw:";
    private const string ExactThrowPrefix = ThrowPrefix + "exact:";

    // The sites whose approximated value may come from state: a field, element
    // or property read, and the read inside an increment or a compound
    // assignment. A read site missing here hides a state read from every claim
    // that forbids one.
    internal static readonly ImmutableArray<string> StateReadPrefixes =
        [FieldReadPrefix, StaticFieldReadPrefix, StateReadPrefix, "PropertyReference@", "ArrayElementReference@",
            "Increment@", "Decrement@", "CompoundAssignment@"];

    // One head per kind, for every site of it.
    private static readonly ConcurrentDictionary<string, string> s_heads = new(StringComparer.Ordinal);

    // The site of an operation of the given kind at a source position.
    internal static IrOperationLabel At(string kind, int position)
    {
        kind = RepositoryParameterGuard.NotNull(kind, nameof(kind));
        return new(s_heads.GetOrAdd(kind, static value => value + "@"), position);
    }

    internal static IrOperationLabel FieldRead(int position)
    {
        return new(FieldReadPrefix, position);
    }

    // A read of ambient state.
    internal static IrOperationLabel StaticFieldRead(int position)
    {
        return new(StaticFieldReadPrefix, position);
    }

    // A read of the current instance's state through something that does not name a field.
    internal static IrOperationLabel StateRead(int position)
    {
        return new(StateReadPrefix, position);
    }

    // A read of a static holding an object no code can change, which reads no state.
    internal static IrOperationLabel ImmutableStaticRead(int position)
    {
        return At("ImmutableStaticReference", position);
    }

    internal static IrOperationLabel StructUpdate(int position)
    {
        return At("StructUpdate", position);
    }

    // The index-th struct value a read of an initialized static materializes.
    internal static string InitializedStatic(int position, int index)
    {
        return At("InitializedStatic", position).Text + "#" + index.ToString(CultureInfo.InvariantCulture);
    }

    // Where a lowering that gave up as a whole did so.
    internal static string Incomplete(string site)
    {
        site = RepositoryParameterGuard.NotNull(site, nameof(site));
        return IncompletePrefix + site;
    }

    internal static string? IncompleteSite(IrFactory factory, OperationId site)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        var description = Describe(factory, site);
        return description.StartsWith(IncompletePrefix, StringComparison.Ordinal) ? description.Substring(IncompletePrefix.Length) : null;
    }

    // An explicit throw lists the thrown static type and its base classes, most
    // derived first. A freshly created exception is exact: its static type is
    // its runtime type.
    internal static string ExplicitThrow(ImmutableArray<string> types, bool exact)
    {
        RepositoryParameterGuard.RequireInitialized(types.IsDefault, nameof(types), "Array must be initialized.");
        return (exact ? ExactThrowPrefix : ThrowPrefix) + string.Join(";", types);
    }

    internal static bool IsExactThrow(IrFactory factory, OperationId site)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        return Label(factory, site).StartsWith(ExactThrowPrefix);
    }

    internal static ImmutableArray<string> ThrownTypes(IrFactory factory, OperationId site)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        var description = Describe(factory, site);
        if (!description.StartsWith(ThrowPrefix, StringComparison.Ordinal))
        { return []; }
        var exact = description.StartsWith(ExactThrowPrefix, StringComparison.Ordinal);
        var types = description.Substring((exact ? ExactThrowPrefix : ThrowPrefix).Length);
        return [.. types.Split(';').Where(static name => name.Length != 0)];
    }

    internal static bool ReadsState(IrFactory factory, OperationId site)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        var label = Label(factory, site);
        foreach (var prefix in StateReadPrefixes)
        {
            if (label.StartsWith(prefix))
            { return true; }
        }
        return false;
    }

    internal static bool ReadsStaticField(IrFactory factory, OperationId site)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        return Label(factory, site).StartsWith(StaticFieldReadPrefix);
    }

    // The site's text, or nothing when it has none.
    internal static string Describe(IrFactory factory, OperationId site)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        return Label(factory, site).Text ?? "";
    }

    internal static IrOperationLabel Label(IrFactory factory, OperationId site)
    {
        factory = RepositoryParameterGuard.NotNull(factory, nameof(factory));
        RepositoryParameterGuard.ThrowIfInvalid(site.IsDefault, nameof(site));
        return factory.GetOperationInfo(site).Label;
    }
}
