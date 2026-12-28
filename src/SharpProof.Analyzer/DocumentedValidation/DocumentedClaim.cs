namespace SharpProof.Analyzer;

internal enum DocumentedClaimKind
{
    NonNull,
    Interval
}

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
