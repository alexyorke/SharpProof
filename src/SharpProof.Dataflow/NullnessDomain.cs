namespace SharpProof.Dataflow;

/// <summary>
/// Four-point nullness domain.
/// </summary>
internal sealed class NullnessDomain : CanonicalAbstractDomain<NullnessValue>
{
    public static NullnessDomain Instance { get; } = new();

    private NullnessDomain()
    {
    }

    public override NullnessValue Bottom => NullnessValue.Bottom;
    public override NullnessValue Top => NullnessValue.MaybeNull;

    protected override bool IsCanonical(NullnessValue value)
    {
        Validate(value);
        return true;
    }

    public override bool LessThanOrEqual(NullnessValue left, NullnessValue right)
    {
        return Join(left, right) == right;
    }

    public override NullnessValue Join(NullnessValue left, NullnessValue right)
    {
        Validate(left);
        Validate(right);
        if (left == right)
        {
            return left;
        }

        if (left == NullnessValue.Bottom)
        {
            return right;
        }

        if (right == NullnessValue.Bottom)
        {
            return left;
        }

        return NullnessValue.MaybeNull;
    }

    public override NullnessValue Havoc(NullnessValue value)
    {
        Validate(value);
        return value == NullnessValue.Bottom ? Bottom : Top;
    }

    public NullnessValue AssumeNull(NullnessValue value)
    {
        return Assume(value, NullnessValue.Null);
    }

    public NullnessValue AssumeNonNull(NullnessValue value)
    {
        return Assume(value, NullnessValue.NonNull);
    }

    private NullnessValue Assume(NullnessValue value, NullnessValue expected)
    {
        Validate(value);
        return value switch
        {
            NullnessValue.Bottom => Bottom,
            NullnessValue.MaybeNull => expected,
            _ when value == expected => expected,
            _ => Bottom
        };
    }

    private static void Validate(NullnessValue value)
    {
        // Explicit membership test: identical acceptance to Enum.IsDefined over the four
        // NullnessValue members (keep in sync if a member is ever added).
        if (value is not (NullnessValue.Bottom or NullnessValue.Null or NullnessValue.NonNull or NullnessValue.MaybeNull))
        {
            throw new ArgumentOutOfRangeException(nameof(value));
        }
    }
}
