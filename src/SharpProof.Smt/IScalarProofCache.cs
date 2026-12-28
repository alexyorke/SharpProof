namespace SharpProof.Smt;

// Only canonical UNSAT cores cross a solver boundary. Source locations,
// source-level assumption IDs and counterexample models remain query-local.
internal interface IScalarProofCache
{
    ImmutableArray<int> Read(string key);
    void Remember(string key, ImmutableArray<int> positions);
}
