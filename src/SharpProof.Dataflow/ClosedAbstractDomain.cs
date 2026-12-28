namespace SharpProof.Dataflow;

/// <summary>
/// Provides shared operations for SharpProof's closed abstract domains.
/// </summary>
internal abstract class ClosedAbstractDomain<T> : IAbstractDomain<T>
{
    public abstract T Bottom
    {
        get;
    }
    public abstract T Top
    {
        get;
    }
    public abstract bool LessThanOrEqual(T left, T right);
    public abstract T Join(T left, T right);
    public virtual T Widen(T previous, T candidate)
    {
        return Join(previous, candidate);
    }
    public abstract T Havoc(T value);

    public bool AreEquivalent(T left, T right)
    {
        return LessThanOrEqual(left, right) && LessThanOrEqual(right, left);
    }

}
