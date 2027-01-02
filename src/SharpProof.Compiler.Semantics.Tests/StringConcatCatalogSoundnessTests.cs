using System.Collections.Immutable;
using SharpProof.Ir;
using SharpProof.Specs;

namespace SharpProof.Compiler.Semantics.Test;

[TestFixture]
public sealed class StringConcatCatalogSoundnessTests
{
    private static Compilation CreateCompilation()
    {
        var paths = (
            (string?)AppContext.GetData("TRUSTED_PLATFORM_ASSEMBLIES")
            ?? throw new InvalidOperationException("Runtime references unavailable.")
        )
            .Split(Path.PathSeparator)
            .ToImmutableArray();
        return CSharpCompilation.Create(
            "StringConcatCatalogSoundness",
            references: paths
                .Append(typeof(Contract).Assembly.Location)
                .Distinct(StringComparer.Ordinal)
                .Select(path => MetadataReference.CreateFromFile(path))
        );
    }

    [Test]
    public void TwoStringConcatCatalogRowDoesNotClaimDoesNotThrow()
    {
        var compilation = CreateCompilation();
        var stringType = compilation.GetSpecialType(SpecialType.System_String);
        var concat = stringType
            .GetMembers("Concat")
            .OfType<IMethodSymbol>()
            .Single(static method =>
                method.Parameters.Length == 2
                && method.Parameters[0].Type.SpecialType == SpecialType.System_String
                && method.Parameters[1].Type.SpecialType == SpecialType.System_String
            );

        var resolved = new ApiSpecResolver(ApiSpecTable.Default).Resolve(compilation);
        var summary = new ExternalEffectResolver(compilation, resolved).Resolve(concat);

        Assert.That(resolved.TryGet(concat, out var spec), Is.True);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(spec!.Template.Facets.Throws.Behavior, Is.Not.EqualTo(SpecThrowBehavior.DoesNotThrow));
            Assert.That(resolved.IsNonThrowingAndTerminating(concat), Is.False);
            Assert.That(summary.Throws.IsEmpty, Is.False);
            Assert.That(
                (TotalBodyLowering.ApiSpecEffects(spec.Template.Facets) & IrOpaqueCallEffects.Throws) != 0,
                Is.True
            );
            Assert.That(spec.Template.Facets.Effects.Effects, Is.EqualTo(SpecEffect.None));
            Assert.That(spec.Template.Facets.Allocation.Behavior, Is.EqualTo(SpecAllocationBehavior.MayAllocate));
            Assert.That(spec.Template.Facets.Nullness.Result, Is.EqualTo(SpecNullness.NonNull));
        }
    }

    [Test]
    public void PureNonThrowingStringHelpersRetainDoesNotThrow()
    {
        var compilation = CreateCompilation();
        var stringType = compilation.GetSpecialType(SpecialType.System_String);
        var compareOrdinal = stringType
            .GetMembers("CompareOrdinal")
            .OfType<IMethodSymbol>()
            .Single(static method =>
                method.Parameters.Length == 2
                && method.Parameters[0].Type.SpecialType == SpecialType.System_String
                && method.Parameters[1].Type.SpecialType == SpecialType.System_String
            );
        var isNullOrEmpty = stringType
            .GetMembers("IsNullOrEmpty")
            .OfType<IMethodSymbol>()
            .Single(static method => method.Parameters.Length == 1);

        var resolved = new ApiSpecResolver(ApiSpecTable.Default).Resolve(compilation);
        var resolver = new ExternalEffectResolver(compilation, resolved);

        using (Assert.EnterMultipleScope())
        {
            foreach (var method in (ImmutableArray<IMethodSymbol>)[compareOrdinal, isNullOrEmpty])
            {
                var summary = resolver.Resolve(method);
                Assert.That(resolved.IsNonThrowingAndTerminating(method), Is.True, method.ToDisplayString());
                Assert.That(summary.Throws.IsEmpty, Is.True, method.ToDisplayString());
                Assert.That(summary.Completeness, Is.EqualTo(EffectCompleteness.Complete), method.ToDisplayString());
            }
        }
    }
}
