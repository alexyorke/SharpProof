namespace SharpProof.Attributes;

/// <summary>Requires the reference to stay within its caller's lifetime.</summary>
[AttributeUsage(SharpProofAttributeTargets.ParameterOrReturn, Inherited = false)]
public sealed class LocalAttribute : Attribute
{
    /// <summary>Declares a borrowed reference.</summary>
    public LocalAttribute()
    {
    }
}

/// <summary>Requires exclusive ownership of a resource and deterministic release or transfer.</summary>
[AttributeUsage(SharpProofAttributeTargets.ParameterOrReturn, Inherited = false)]
public sealed class UniqueAttribute : Attribute
{
    /// <summary>Declares an exclusively owned reference.</summary>
    public UniqueAttribute()
    {
    }
}

/// <summary>Requires synchronized access to mutable state shared by a callable.</summary>
[AttributeUsage(AttributeTargets.Method, Inherited = false)]
public sealed class SyncAttribute : Attribute
{
    /// <summary>Declares a callable suitable for concurrent invocation.</summary>
    public SyncAttribute()
    {
    }
}

/// <summary>Requires execution on the specified thread apartment.</summary>
[AttributeUsage(AttributeTargets.Method | AttributeTargets.Class | AttributeTargets.Interface, Inherited = false)]
public sealed class ThreadAffineAttribute : Attribute
{
    /// <summary>Declares the required apartment.</summary>
    /// <param name="apartment">The required apartment, currently STA.</param>
    public ThreadAffineAttribute(string apartment)
    {
        if (!string.Equals(apartment, "STA", StringComparison.Ordinal))
        { throw new ArgumentException("Only STA is supported.", nameof(apartment)); }
        Apartment = apartment;
    }

    /// <summary>Gets the required apartment.</summary>
    /// <value>The apartment name, currently STA.</value>
    public string Apartment { get; }
}
