using System.Reflection;
using System.Security;
using System.Security.Cryptography;
using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;

namespace SharpProof.Frontend;

internal sealed class ContractApiPayloadPolicy
{
    private readonly ImmutableArray<(byte[] Sha256, Guid ModuleVersionId)> _payloads;

    private ContractApiPayloadPolicy(Assembly owner)
    {
        // Read only assemblies embedded in the analyzer, never the consumer's output directory.
        var payloads = ImmutableArray.CreateBuilder<(byte[], Guid)>();
        using var algorithm = SHA256.Create();
        foreach (var name in owner.GetManifestResourceNames())
        {
            if (!name.StartsWith("SharpProof.Attributes.", StringComparison.Ordinal) ||
                !name.EndsWith(".dll", StringComparison.Ordinal))
            {
                continue;
            }

            using var stream = owner.GetManifestResourceStream(name)!;
            using var reader = new PEReader(stream, PEStreamOptions.LeaveOpen);
            var metadata = reader.GetMetadataReader();
            var mvid = metadata.GetGuid(metadata.GetModuleDefinition().Mvid);
            stream.Position = 0;
            payloads.Add((algorithm.ComputeHash(stream), mvid));
        }
        _payloads = payloads.ToImmutable();
        ExpectedAssemblyVersion = owner.GetName().Version ??
            throw new InvalidOperationException("SharpProof.Frontend has no assembly version.");
    }

    internal Version ExpectedAssemblyVersion { get; }

    internal static ContractApiPayloadPolicy FromRuntimeOwner(Assembly owner)
    {
        owner = RepositoryParameterGuard.NotNull(owner, nameof(owner));
        return new(owner);
    }

    internal bool HasTrustedPayload(
        Compilation compilation, IAssemblySymbol assembly, out string? unreadableReason)
    {
        assembly = RepositoryParameterGuard.NotNull(assembly, nameof(assembly));
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        unreadableReason = null;
        if (_payloads.IsEmpty)
        {
            return false;
        }

        var matches = ImmutableArray.CreateBuilder<PortableExecutableReference>();
        foreach (var reference in compilation.References)
        {
            if (!SymbolEqualityComparer.Default.Equals(
                    assembly,
                    compilation.GetAssemblyOrModuleSymbol(reference)))
            {
                continue;
            }

            if (reference is PortableExecutableReference portable)
            {
                matches.Add(portable);
            }
        }
        if (matches.Count == 0)
        {
            return false;
        }

        var trusted = true;
        foreach (var match in matches.ToImmutable())
        {
            var current = match.FilePath is { Length: > 0 } path
                ? MatchesBoundFilePayload(path, match, out var currentReason)
                : MatchesImagePayload(match, out currentReason);
            trusted &= current;
            unreadableReason ??= currentReason;
        }

        return trusted;
    }

    /// <summary>
    /// Returns the metadata of the module that the payload check accepted, so a caller
    /// reads the same bytes it authenticated. Null unless exactly one reference maps to the
    /// assembly and it has a single module.
    /// </summary>
    internal static MetadataReader? TryGetTrustedMetadataReader(
        Compilation compilation, IAssemblySymbol assembly)
    {
        assembly = RepositoryParameterGuard.NotNull(assembly, nameof(assembly));
        compilation = RepositoryParameterGuard.NotNull(compilation, nameof(compilation));
        PortableExecutableReference? match = null;
        var count = 0;
        foreach (var reference in compilation.References)
        {
            if (reference is PortableExecutableReference portable &&
                SymbolEqualityComparer.Default.Equals(
                    assembly,
                    compilation.GetAssemblyOrModuleSymbol(reference)))
            {
                match = portable;
                count++;
            }
        }

        return count == 1 &&
            match!.GetMetadata() is AssemblyMetadata metadata &&
            metadata.GetModules() is { Length: 1 } modules
                ? modules[0].GetMetadataReader()
                : null;
    }

    /// <summary>
    /// Distinguishes a payload that does not match from a payload that could not
    /// be read at all. Both disable contract analysis, but only the second is an
    /// environment fault the user can act on, and reporting it is the difference
    /// between an explained failure and the analyzer silently doing nothing.
    /// </summary>
    internal bool MatchesBoundFilePayload(string path, PortableExecutableReference reference, out string? unreadableReason)
    {
        unreadableReason = null;
        try
        {
            using var stream = File.Open(
                path,
                FileMode.Open,
                FileAccess.Read,
                FileShare.Read);
            using var reader = new PEReader(stream, PEStreamOptions.LeaveOpen);
            if (!reader.HasMetadata)
            {
                return false;
            }
            var metadataReader = reader.GetMetadataReader();
            if (metadataReader.GetGuid(metadataReader.GetModuleDefinition().Mvid) !=
                GetBoundModuleVersionId(reference))
            {
                return false;
            }
            stream.Position = 0;
            using var algorithm = SHA256.Create();
            var computed = algorithm.ComputeHash(stream);
            return _payloads.Any(entry => computed.SequenceEqual(entry.Sha256));
        }
        catch (Exception exception) when (
            exception is ArgumentException or
                BadImageFormatException or
                IOException or
                InvalidOperationException or
                NotSupportedException or
                UnauthorizedAccessException or
                SecurityException or
                CryptographicException)
        {
            unreadableReason = exception.Message;
            return false;
        }
    }

    private static Guid GetBoundModuleVersionId(PortableExecutableReference reference)
    {
        return reference.GetMetadata() is AssemblyMetadata metadata &&
            metadata.GetModules() is { Length: 1 } modules
                ? modules[0].GetModuleVersionId()
                : Guid.Empty;
    }

    internal bool MatchesImagePayload(
        PortableExecutableReference reference,
        out string? unreadableReason)
    {
        unreadableReason = null;
        try
        {
            if (reference.GetMetadata() is not AssemblyMetadata metadata ||
                metadata.GetModules() is not { Length: 1 } modules)
            {
                return false;
            }

            var mvid = modules[0].GetModuleVersionId();
            return mvid != Guid.Empty && _payloads.Any(entry => entry.ModuleVersionId == mvid);
        }
        catch (Exception exception) when (
            exception is BadImageFormatException or
                IOException or
                InvalidOperationException or
                NotSupportedException)
        {
            unreadableReason = exception.Message;
            return false;
        }
    }
}
