using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Operations;
using NUnit.Framework;
using SharpProof.CompilerCollector;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class CompilerPatternIdentityCollisionTests
{
    [Test]
    public async Task RelationalPatternPredicatesHaveDistinctFingerprintsAndClaimIds()
    {
        var greater = await CapturePredicateAsync("public static void Root(int x) { Contract.Ensures(x is > 0); }");
        var less = await CapturePredicateAsync("public static void Root(int x) { Contract.Ensures(x is < 0); }");
        var renamed = await CapturePredicateAsync("public static void Root(int value) { Contract.Ensures(value is > 0); }");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(renamed, Is.EqualTo(greater));
            Assert.That(less.Fingerprint, Is.Not.EqualTo(greater.Fingerprint));
            Assert.That(less.ClaimId, Is.Not.EqualTo(greater.ClaimId));
        }
    }

    [Test]
    public async Task BinaryPatternPredicatesHaveDistinctFingerprintsAndClaimIds()
    {
        var both = await CapturePredicateAsync("public static void Root(int x) { Contract.Ensures(x is > 0 and < 10); }");
        var either = await CapturePredicateAsync("public static void Root(int x) { Contract.Ensures(x is > 0 or < 10); }");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(either.Fingerprint, Is.Not.EqualTo(both.Fingerprint));
            Assert.That(either.ClaimId, Is.Not.EqualTo(both.ClaimId));
        }
    }

    [Test]
    public async Task TypePatternPredicatesHaveDistinctFingerprintsAndClaimIds()
    {
        var notInt = await CapturePredicateAsync("public static void Root(object x) { Contract.Ensures(x is not int); }");
        var notString = await CapturePredicateAsync("public static void Root(object x) { Contract.Ensures(x is not string); }");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(notString.Fingerprint, Is.Not.EqualTo(notInt.Fingerprint));
            Assert.That(notString.ClaimId, Is.Not.EqualTo(notInt.ClaimId));
        }
    }

    [Test]
    public async Task DeclarationPatternPredicatesHaveDistinctFingerprintsAndClaimIds()
    {
        var isInt = await CapturePredicateAsync("public static void Root(object x) { Contract.Ensures(x is int _); }");
        var isString = await CapturePredicateAsync("public static void Root(object x) { Contract.Ensures(x is string _); }");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(isString.Fingerprint, Is.Not.EqualTo(isInt.Fingerprint));
            Assert.That(isString.ClaimId, Is.Not.EqualTo(isInt.ClaimId));
        }
    }

    [Test]
    public async Task SizeOfGenericTypeOperandPredicatesHaveDistinctFingerprintsAndClaimIds()
    {
        var first = await CapturePredicateAsync("public static unsafe void Root<T, U>() where T : unmanaged where U : unmanaged { Contract.Ensures(sizeof(T) == 4); }", allowUnsafe: true);
        var second = await CapturePredicateAsync("public static unsafe void Root<T, U>() where T : unmanaged where U : unmanaged { Contract.Ensures(sizeof(U) == 4); }", allowUnsafe: true);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(second.Fingerprint, Is.Not.EqualTo(first.Fingerprint));
            Assert.That(second.ClaimId, Is.Not.EqualTo(first.ClaimId));
        }
    }

    [Test]
    public async Task IllFormedUtf16StringPredicatesHaveDistinctFingerprintsAndMatchIdenticalLiterals()
    {
        var highSurrogate0 = await CapturePredicateAsync("public static void Root(string s) { Contract.Ensures(s == \"\\uD800\"); }");
        var highSurrogate0Renamed = await CapturePredicateAsync("public static void Root(string value) { Contract.Ensures(value == \"\\uD800\"); }");
        var highSurrogate1 = await CapturePredicateAsync("public static void Root(string s) { Contract.Ensures(s == \"\\uD801\"); }");
        var sentinelLiteral = await CapturePredicateAsync("public static void Root(string s) { Contract.Ensures(s == \"ill-formed-utf16\"); }");
        var sentinelLiteralRenamed = await CapturePredicateAsync("public static void Root(string value) { Contract.Ensures(value == \"ill-formed-utf16\"); }");

        using (Assert.EnterMultipleScope())
        {
            Assert.That(highSurrogate0Renamed, Is.EqualTo(highSurrogate0));
            Assert.That(sentinelLiteralRenamed, Is.EqualTo(sentinelLiteral));
            Assert.That(highSurrogate1.Fingerprint, Is.Not.EqualTo(highSurrogate0.Fingerprint));
            Assert.That(highSurrogate1.ClaimId, Is.Not.EqualTo(highSurrogate0.ClaimId));
            Assert.That(sentinelLiteral.Fingerprint, Is.Not.EqualTo(highSurrogate0.Fingerprint));
            Assert.That(sentinelLiteral.ClaimId, Is.Not.EqualTo(highSurrogate0.ClaimId));
            Assert.That(sentinelLiteral.Fingerprint, Is.Not.EqualTo(highSurrogate1.Fingerprint));
            Assert.That(sentinelLiteral.ClaimId, Is.Not.EqualTo(highSurrogate1.ClaimId));
        }
    }

    private static async Task<(string Fingerprint, string ClaimId)> CapturePredicateAsync(string methodSource, bool allowUnsafe = false)
    {
        var compilation = AnalyzerTestHost.CreateCompilation(
            $$"""
            #define SHARPPROOF_CONTRACTS
            using SharpProof.Attributes;
            public static class Subject {
                {{methodSource}}
            }
            """,
            [],
            filePath: "pattern-identity.cs"
        );
        if (allowUnsafe)
        {
            compilation = compilation.WithOptions(compilation.Options.WithAllowUnsafe(true));
        }
        CompilationAssert.NoErrors(compilation);

        var tree = compilation.SyntaxTrees.Single();
        var model = compilation.GetSemanticModel(tree);
        var rootSyntax = (await tree.GetRootAsync(TestContext.CurrentContext.CancellationToken))
            .DescendantNodes()
            .OfType<MethodDeclarationSyntax>()
            .Single();
        var owner = (IMethodSymbol)model.GetDeclaredSymbol(rootSyntax)!;
        var clauseSyntax = rootSyntax
            .DescendantNodes()
            .OfType<InvocationExpressionSyntax>()
            .Single(static syntax => syntax.Expression.ToString() == "Contract.Ensures");
        var clause = (IInvocationOperation)model.GetOperation(clauseSyntax)!;
        var fingerprint = SemanticClaimIdentity.CreateInvocationFingerprint(clause, owner, owner, usesCompanion: false);
        var callableId = SemanticClaimIdentity.CreateCallableId(owner);
        var claimId = SemanticClaimIdentity.Create(compilation.AssemblyName!, callableId, fingerprint, duplicateRank: 0);
        return (fingerprint, claimId);
    }
}
