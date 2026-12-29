using System.Collections.Concurrent;

namespace SharpProof.Ir;

internal static class IrOperationSites
{
    private const string FieldReadPrefix = "FieldReference@";
    private const string StaticFieldReadPrefix = "StaticFieldReference@";
    private const string StateReadPrefix = "StateReference@";
    private const string IncompletePrefix = "candidate:cfg:";
    private const string ThrowPrefix = "explicit-throw:";
    private const string ExactThrowPrefix = ThrowPrefix + "exact:";

    internal static readonly ImmutableArray<string> StateReadPrefixes =
        [FieldReadPrefix, StaticFieldReadPrefix, StateReadPrefix, "PropertyReference@", "ArrayElementReference@",
            "Increment@", "Decrement@", "CompoundAssignment@"];

    private static readonly ConcurrentDictionary<string, string> s_heads = new(StringComparer.Ordinal);

    internal static IrOperationLabel At(string kind, int position)
    {
        kind = RepositoryParameterGuard.NotNull(kind, nameof(kind));
        return new(s_heads.GetOrAdd(kind, static value => value + "@"), position);
    }

    internal static IrOperationLabel FieldRead(int position)
    {
        return new(FieldReadPrefix, position);
    }

    internal static IrOperationLabel StaticFieldRead(int position)
    {
        return new(StaticFieldReadPrefix, position);
    }

    internal static IrOperationLabel StateRead(int position)
    {
        return new(StateReadPrefix, position);
    }

    internal static IrOperationLabel ImmutableStaticRead(int position)
    {
        return At("ImmutableStaticReference", position);
    }

    internal static IrOperationLabel StructUpdate(int position)
    {
        return At("StructUpdate", position);
    }

    internal static string InitializedStatic(int position, int index)
    {
        return At("InitializedStatic", position).Text + "#" + index.ToString(CultureInfo.InvariantCulture);
    }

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
