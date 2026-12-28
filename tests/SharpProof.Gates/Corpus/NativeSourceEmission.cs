using Microsoft.CodeAnalysis.CSharp;

namespace SharpProof.Gates.Corpus;

internal static class NativeSourceEmission
{
    internal static MemoryStream EmitImage(
        CSharpCompilation compilation,
        string errorPrefix,
        CancellationToken cancellationToken)
    {
        System.ArgumentNullException.ThrowIfNull(compilation);
        System.ArgumentNullException.ThrowIfNull(errorPrefix);
        var image = new MemoryStream();
        try
        {
            var emitted = compilation.Emit(image, cancellationToken: cancellationToken);
            if (!emitted.Success)
            {
                throw new InvalidDataException(
                    errorPrefix + string.Join("; ", emitted.Diagnostics.Take(CorpusExecutionDefaults.MaximumEmissionDiagnostics)));
            }
            image.Position = 0;
            return image;
        }
        catch
        {
            image.Dispose();
            throw;
        }
    }
}
