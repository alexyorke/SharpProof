namespace SharpProof.Attributes;

/// <summary>Declares that the annotated method is programmatically equivalent to other methods sharing the same identifier.</summary>
/// <remarks>
/// Place this attribute with the same identifier on two or more methods with matching signatures to verify that they
/// produce identical observable outcomes (return values and exceptions) for all valid inputs. Multiple attributes may be
/// applied to the same method to participate in more than one equivalence group.
/// Verification yields a three-valued verdict: Proven when equivalent for all inputs, Refuted with concrete counterexample
/// inputs and differing outcomes when not equivalent, or Unknown when undecidable, unmodeled, or solver limits are reached.
/// </remarks>
[AttributeUsage(AttributeTargets.Method, AllowMultiple = true, Inherited = false)]
public sealed class EquivalentToAttribute : Attribute
{
    /// <summary>Creates a programmatic equivalence group declaration.</summary>
    /// <param name="id">The nonempty identifier shared by methods declared to be equivalent.</param>
    /// <exception cref="ArgumentException"><paramref name="id"/> is null, empty, or whitespace.</exception>
    public EquivalentToAttribute(string id)
    {
        Id = SharpProofAttributeValidation.RequireNonWhiteSpace(
            id,
            nameof(id),
            "An equivalence identifier is required.");
    }

    /// <summary>Gets the identifier of the equivalence group.</summary>
    /// <value>The equivalence group identifier.</value>
    public string Id { get; }
}
