namespace SharpProof.Attributes;

/// <summary>Requires a decimal to be an exact multiple of the stated unit within a symmetric bound.</summary>
[AttributeUsage(SharpProofAttributeTargets.ParameterOrReturn, Inherited = false)]
public sealed class DecimalScaleAttribute : Attribute
{
    /// <summary>Declares a decimal scale and an absolute bound on the scaled integer.</summary>
    /// <param name="scale">The number of fractional digits, from zero through 28.</param>
    /// <param name="maximumUnits">The largest absolute coefficient in units of ten to the negative scale.</param>
    public DecimalScaleAttribute(int scale, long maximumUnits)
    {
        if (scale < 0 || scale > 28)
        { throw new ArgumentOutOfRangeException(nameof(scale)); }
#if NET8_0_OR_GREATER
        ArgumentOutOfRangeException.ThrowIfNegative(maximumUnits);
#else
        if (maximumUnits < 0)
        { throw new ArgumentOutOfRangeException(nameof(maximumUnits)); }
#endif
        Scale = scale;
        MaximumUnits = maximumUnits;
    }

    /// <summary>Gets the fractional scale.</summary>
    /// <value>The number of digits after the decimal point in the declared unit.</value>
    public int Scale { get; }

    /// <summary>Gets the absolute bound on the scaled coefficient.</summary>
    /// <value>The largest absolute coefficient admitted by the contract.</value>
    public long MaximumUnits { get; }
}
