using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Ir;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class ReuseKeyGeneralizationTests
{
    [Test]
    public void ArrayReceiverSpecializationIsKeyedInsteadOfGated()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(System.Collections.Generic.IList<int> xs) => xs.Count;");
        var unspecialized = NewContext(subject);
        var specialized = NewContext(subject);
        var differentlySpecialized = NewContext(subject);
        var intArray = subject.Compilation.CreateArrayTypeSymbol(
            subject.Compilation.GetSpecialType(SpecialType.System_Int32), 1, NullableAnnotation.None);
        var stringArray = subject.Compilation.CreateArrayTypeSymbol(
            subject.Compilation.GetSpecialType(SpecialType.System_String), 1, NullableAnnotation.None);

        specialized.SpecializeArrayParameter(specialized.Parameters[0].Parameter, intArray);
        differentlySpecialized.SpecializeArrayParameter(differentlySpecialized.Parameters[0].Parameter, stringArray);

        var unspecializedKey = unspecialized.ReuseKey();
        var specializedKey = specialized.ReuseKey();
        var matchingKey = NewContext(subject).ReuseKey();
        using (Assert.EnterMultipleScope())
        {
            Assert.That(unspecializedKey, Is.Not.Null);
            Assert.That(specializedKey, Is.Not.Null);
        }
        var sameSpecialized = NewContext(subject);
        sameSpecialized.SpecializeArrayParameter(sameSpecialized.Parameters[0].Parameter, intArray);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(specializedKey, Is.EqualTo(sameSpecialized.ReuseKey()));
            Assert.That(specializedKey, Is.Not.EqualTo(differentlySpecialized.ReuseKey()));
            Assert.That(specializedKey, Is.Not.EqualTo(unspecializedKey));
            Assert.That(matchingKey, Is.EqualTo(unspecializedKey));
        }
    }

    [Test]
    public void DefaultComparerSpecializationIsKeyedInsteadOfGated()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(System.Collections.Generic.IComparer<int> comparer) => comparer.Compare(0, 1);");
        var unspecialized = NewContext(subject);
        var nonNull = NewContext(subject);
        var nullable = NewContext(subject);

        nonNull.SpecializeDefaultComparerParameter(nonNull.Parameters[0].Parameter);
        nullable.SpecializeNullableDefaultComparerParameter(nullable.Parameters[0].Parameter);

        var unspecializedKey = unspecialized.ReuseKey();
        var nonNullKey = nonNull.ReuseKey();
        var nullableKey = nullable.ReuseKey();
        var againNonNull = NewContext(subject);
        againNonNull.SpecializeDefaultComparerParameter(againNonNull.Parameters[0].Parameter);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(nonNullKey, Is.Not.Null);
            Assert.That(nullableKey, Is.Not.Null);
            Assert.That(nonNullKey, Is.EqualTo(againNonNull.ReuseKey()));
            Assert.That(nonNullKey, Is.Not.EqualTo(nullableKey));
            Assert.That(nonNullKey, Is.Not.EqualTo(unspecializedKey));
        }
    }

    [Test]
    public void CollectionOriginSpecializationIsKeyedInsteadOfGated()
    {
        using var subject = TypedProgramSubject.Create(
            "int Target(System.Collections.Generic.List<int> xs) => xs.Count;");
        var unspecialized = NewContext(subject);
        var listOrigin = NewContext(subject);
        var dictionaryOrigin = NewContext(subject);

        listOrigin.SpecializeListParameter(listOrigin.Parameters[0].Parameter);
        dictionaryOrigin.SpecializeDictionaryOriginParameter(dictionaryOrigin.Parameters[0].Parameter);

        var unspecializedKey = unspecialized.ReuseKey();
        var listKey = listOrigin.ReuseKey();
        var againList = NewContext(subject);
        againList.SpecializeListParameter(againList.Parameters[0].Parameter);
        using (Assert.EnterMultipleScope())
        {
            Assert.That(listKey, Is.Not.Null);
            Assert.That(listKey, Is.EqualTo(againList.ReuseKey()));
            Assert.That(listKey, Is.Not.EqualTo(dictionaryOrigin.ReuseKey()));
            Assert.That(listKey, Is.Not.EqualTo(unspecializedKey));
        }
    }

    [Test]
    public void CaptureOwnerStillSuppressesReuse()
    {
        using var subject = TypedProgramSubject.Create("int Target(int value) => value;");
        var captured = NewContext(subject);
        captured.CaptureOwner = NewContext(subject);

        Assert.That(captured.ReuseKey(), Is.Null);
    }

    private static TotalLoweringContext NewContext(TypedProgramSubject subject)
    {
        ArgumentNullException.ThrowIfNull(subject);
        return new(subject.Factory, subject.Context.Target);
    }
}
