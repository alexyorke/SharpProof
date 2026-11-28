namespace SharpProof.Analyzer;

// The kind of validation a documented claim states. A claim exists only when a
// person accepted it from documentation text (see ClaimReviewSidecar). The analyzer
// reads no sentence of documentation itself.
internal enum DocumentedClaimKind
{
    NonNull,
    Interval
}

// An accepted claim. For an Interval claim a null bound is open on that side. The
// sentence is the reviewed source text, quoted in diagnostics.
internal sealed class DocumentedClaim
{
    public DocumentedClaim(
        DocumentedClaimKind kind,
        string sentence,
        long? lower = null,
        long? upper = null)
    {
        Kind = kind;
        Sentence = RepositoryParameterGuard.NotNull(sentence, nameof(sentence));
        Lower = lower;
        Upper = upper;
    }

    public DocumentedClaimKind Kind { get; }

    public string Sentence { get; }

    public long? Lower { get; }

    public long? Upper { get; }
}
