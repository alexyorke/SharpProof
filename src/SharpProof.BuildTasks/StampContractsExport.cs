using System.Reflection.Metadata;
using System.Reflection.PortableExecutable;
using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Build.Framework;

namespace SharpProof.BuildTasks;

// Binds the compiler collector's contract export to the images this
// compilation produced. A caller accepts the stamped export only for the
// exact reference image it compiled against, so an export that survives a
// later compilation of other sources no longer matches anything.
public sealed class StampContractsExport : CancelableBuildTask
{
    // CompilerContractsExportVersions in SharpProof.CompilerArtifact.
    private const string ExportSchema = "SharpProof.ContractsExport";
    private const string StampedSchema = "SharpProof.ContractsExport.Stamped";
    private const int Version = 1;
    private const int MaximumBytes = 16 * 1024 * 1024;

    [Required]
    public string UnstampedPath { get; set; } = string.Empty;

    [Required]
    public string OutputPath { get; set; } = string.Empty;

    [Required]
    public string ImplementationAssembly { get; set; } = string.Empty;

    public string? ReferenceAssembly { get; set; }

    // True only when the collector completed this very compilation. Otherwise
    // the previous export is removed: it describes sources that may be gone.
    public bool CaptureCompleted { get; set; }

    public string? ProjectDirectory { get; set; }

    protected override bool ExecuteCore(CancellationToken cancellationToken) =>
        ExecuteAsync(cancellationToken).GetAwaiter().GetResult();

    internal async Task<bool> ExecuteAsync(CancellationToken cancellationToken)
    {
        try
        {
            var output = ResolveProjectRelativePath(ProjectDirectory, OutputPath);
            var unstamped = ResolveProjectRelativePath(ProjectDirectory, UnstampedPath);
            if (File.Exists(output))
            { File.Delete(output); }
            if (!CaptureCompleted || !File.Exists(unstamped))
            { return true; }
            var info = new FileInfo(unstamped);
            if (info.Length is <= 0 or > MaximumBytes)
            {
                Log.LogWarning(BuildTaskResources.GetString(nameof(BuildTaskResources.Stamp_SizeLimitExceeded)), unstamped);
                return true;
            }
            var export = await File.ReadAllBytesAsync(unstamped, cancellationToken).ConfigureAwait(false);
            using (var document = JsonDocument.Parse(export))
            {
                if (document.RootElement.ValueKind != JsonValueKind.Object ||
                    !document.RootElement.TryGetProperty("schema", out var schema) || schema.GetString() != ExportSchema ||
                    !document.RootElement.TryGetProperty("version", out var version) || version.GetInt32() != Version)
                {
                    Log.LogWarning(BuildTaskResources.GetString(nameof(BuildTaskResources.Stamp_UnknownSchema)), unstamped);
                    return true;
                }
            }
            cancellationToken.ThrowIfCancellationRequested();
            var images = new List<(string Role, string Mvid, string Sha256)>
            { await ImageAsync("implementation", ResolveProjectRelativePath(ProjectDirectory, ImplementationAssembly), cancellationToken).ConfigureAwait(false) };
            if (!string.IsNullOrWhiteSpace(ReferenceAssembly) &&
                ResolveProjectRelativePath(ProjectDirectory, ReferenceAssembly) is var reference && File.Exists(reference))
            { images.Add(await ImageAsync("reference", reference, cancellationToken).ConfigureAwait(false)); }
            cancellationToken.ThrowIfCancellationRequested();
            using var buffer = new MemoryStream();
            using (var writer = new Utf8JsonWriter(buffer))
            {
                writer.WriteStartObject();
                writer.WriteString("schema", StampedSchema);
                writer.WriteNumber("version", Version);
                writer.WriteStartArray("images");
                foreach (var (role, mvid, sha256) in images)
                {
                    writer.WriteStartObject();
                    writer.WriteString("role", role);
                    writer.WriteString("mvid", mvid);
                    writer.WriteString("sha256", sha256);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
                writer.WritePropertyName("export");
                writer.WriteRawValue(export);
                writer.WriteEndObject();
            }
            buffer.WriteByte((byte)'\n');
            var temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
            Directory.CreateDirectory(Path.GetDirectoryName(output)!);
            try
            {
                await File.WriteAllBytesAsync(temporary, buffer.ToArray(), cancellationToken).ConfigureAwait(false);
                File.Move(temporary, output, overwrite: true);
            }
            finally
            {
                if (File.Exists(temporary))
                { File.Delete(temporary); }
            }
            return true;
        }
        catch (OperationCanceledException)
        {
            return false;
        }
        catch (Exception exception) when (exception is
            ArgumentException or IOException or UnauthorizedAccessException or JsonException or
            BadImageFormatException or InvalidOperationException)
        {
            Log.LogErrorFromException(exception, showStackTrace: false);
            return false;
        }
    }

    // The module version id and SHA-256 of one produced image.
    private static async Task<(string Role, string Mvid, string Sha256)> ImageAsync(string role, string path, CancellationToken cancellationToken)
    {
        var bytes = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        cancellationToken.ThrowIfCancellationRequested();
        using var pe = new PEReader(new MemoryStream(bytes, writable: false));
        if (!pe.HasMetadata)
        { throw new BadImageFormatException("The produced assembly has no metadata.", path); }
        var reader = pe.GetMetadataReader();
        var mvid = reader.GetGuid(reader.GetModuleDefinition().Mvid).ToString("D");
        return (role, mvid, FormatLowerHex(SHA256.HashData(bytes)));
    }

    private static string FormatLowerHex(byte[] hash)
    {
        return string.Create(hash.Length * 2, hash, static (span, bytes) =>
        {
            const string Hex = "0123456789abcdef";
            for (var index = 0; index < bytes.Length; index++)
            {
                span[index * 2] = Hex[bytes[index] >> 4];
                span[(index * 2) + 1] = Hex[bytes[index] & 0xF];
            }
        });
    }
}
