namespace SharpProof.Compiler.Semantics;

internal static class ApiSpecAssemblyMatching
{
    internal static bool Matches(ApiSpecAssemblyIdentity approved, AssemblyIdentity identity)
    {
        approved = ArgumentNullGuard.NotNull(approved, nameof(approved));
        identity = ArgumentNullGuard.NotNull(identity, nameof(identity));
        var token = identity.PublicKeyToken.IsDefaultOrEmpty ? string.Empty : HashEncoding.ToLowerHex(identity.PublicKeyToken);
        return string.Equals(approved.Name, identity.Name, StringComparison.Ordinal) &&
            string.Equals(approved.PublicKeyToken, token, StringComparison.OrdinalIgnoreCase);
    }
}
