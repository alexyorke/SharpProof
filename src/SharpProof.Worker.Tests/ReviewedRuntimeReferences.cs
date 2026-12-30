using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using SharpProof.Attributes;

namespace SharpProof.Worker.Test;

internal static class ReviewedRuntimeReferences
{
    private static readonly string PackDirectory = DotnetRoot.Path + "/packs/Microsoft.NETCore.App.Ref/8.0.34/ref/net8.0";

    private static readonly Lazy<ImmutableArray<MetadataReference>> s_net8 = new(static () =>
        [
            .. Directory
                .GetFiles(PackDirectory, "*.dll")
                .Append(typeof(ResourceUpperBoundAttribute).Assembly.Location)
                .Select(static path => (MetadataReference)MetadataReference.CreateFromFile(path)),
        ]
    );

    internal static ImmutableArray<MetadataReference> Net8 => s_net8.Value;
}
