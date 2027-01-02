using System.Collections.Immutable;
using System.Reflection;
using System.Runtime.Loader;
using System.Text.Json;
using System.Text.Json.Nodes;
using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Ir;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
internal sealed class NativeExceptionConstraintTests
{
    [TestCase("System.OverflowException", false)]
    [TestCase("System.DivideByZeroException", false)]
    [TestCase("System.ArithmeticException", true)]
    [TestCase("System.SystemException", true)]
    [TestCase("System.Exception", true)]
    [TestCase("System.ArgumentException", false)]
    public async Task BoundAllowedTypesControlJoinedFaultsAndAgreeWithRuntime(string allowedType, bool proven)
    {
        ArgumentNullException.ThrowIfNull(allowedType);

        var source =
            "using SharpProof.Attributes; public static class C { [AllowedExceptions(typeof("
            + allowedType
            + "))] public static int Target(int x) { if (x == 0) return 10 / x; return checked(x + 1); } }";
        var preparation = RoundTrip(source);
        var result = await NativeExceptionEffectVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, proven ? Is.TypeOf<ProvenOutcome>() : Is.TypeOf<RefutedOutcome>(), result.Reason.ToString());
        if (result.Outcome is RefutedOutcome)
        {
            var input = (int)result.EntryModel.Values.Single().IntegerNumericValue;
            var actual = RuntimeException(source, input);
            var allowed = typeof(Exception).Assembly.GetType(allowedType)!;
            Assert.That(allowed.IsAssignableFrom(actual.GetType()), Is.False);
        }
    }

    [TestCase(
        "public static class C { [DoesNotThrow] public static bool Target<T>(Node<T> node) => node == null; } public class Node<T> {}",
        WorkerClaimReason.EffectSummaryIncomplete
    )]
    [TestCase(
        "public static class C<T> { [DoesNotThrow] public static int Target(int x) => x; }",
        WorkerClaimReason.EffectSummaryIncomplete
    )]
    public async Task GenericDeclarationsWithSupportedValueDomainsRetainNativeExceptionConstraints(
        string declaration,
        WorkerClaimReason compilerReason
    )
    {
        ArgumentNullException.ThrowIfNull(declaration);

        var preparation = RoundTrip("using SharpProof.Attributes; " + declaration);

        Assert.That(preparation.EffectClaims.Single().Reason, Is.EqualTo(compilerReason));
        Assert.That(preparation.Total, Is.Not.Null);
        Assert.That(preparation.Total!.ExceptionConstraints.Single().AllowedKinds, Is.Empty);

        var result = await NativeExceptionEffectVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.TypeOf<ProvenOutcome>(), result.Reason.ToString());
    }

    [Test]
    public void CompiledGenericNullChecksAgreeAcrossValueAndReferenceTypeArguments()
    {
        const string source =
            "public static class C { public static bool Target<T>(Node<T> node) => node == null; } public class Node<T> {}";
        using var image = new MemoryStream();

        Assert.That(TestCompilation.Create("GenericNullOracle", source).Emit(image).Success, Is.True);
        image.Position = 0;
        var context = new AssemblyLoadContext("GenericNullOracle", isCollectible: true);
        try
        {
            var assembly = context.LoadFromStream(image);
            foreach (var argument in ImmutableArray.Create(typeof(int), typeof(string)))
            {
                var target = assembly.GetType("C")!.GetMethod("Target")!.MakeGenericMethod(argument);
                var node = Activator.CreateInstance(assembly.GetType("Node`1")!.MakeGenericType(argument));
                Assert.That(target.Invoke(null, [null]), Is.True);
                Assert.That(target.Invoke(null, [node]), Is.False);
            }
        }
        finally
        {
            context.Unload();
        }
    }

    [Test]
    public async Task UserDefinedGenericEqualityCannotBorrowReferenceIdentitySemantics()
    {
        var preparation = RoundTrip(
            """
            using SharpProof.Attributes;
            public static class C { [DoesNotThrow] public static bool Target<T>(Node<T> node) => node == null; }
            public class Node<T> {
                public static bool operator ==(Node<T> left, Node<T> right) => throw new System.NotSupportedException();
                public static bool operator !=(Node<T> left, Node<T> right) => throw new System.NotSupportedException();
                public override bool Equals(object other) => object.ReferenceEquals(this, other);
                public override int GetHashCode() => 0;
            }
            """
        );
        var result = await NativeExceptionEffectVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.Not.TypeOf<ProvenOutcome>());
    }

    [TestCase("public static class C { [DoesNotThrow] public static object Target(dynamic node) => node; }")]
    [TestCase("public static class C { [DoesNotThrow] public static object Target(dynamic node) => (object)node; }")]
    [TestCase("public static class C { [DoesNotThrow] public static object Target(object value) { dynamic x = value; return x; } }")]
    [TestCase("public static class C { [DoesNotThrow] public static dynamic Target(dynamic node, dynamic fallback) => node ?? fallback; }")]
    public async Task ReadingDynamicStorageAsObjectCannotThrow(string declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);

        var preparation = RoundTrip("using SharpProof.Attributes; " + declaration);
        var result = await NativeExceptionEffectVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.TypeOf<ProvenOutcome>(), result.Reason.ToString());
    }

    [TestCase("public static class C { [DoesNotThrow] public static dynamic Target(dynamic x) => +x; }")]
    [TestCase("public static class C { [DoesNotThrow] public static dynamic Target(dynamic x) => !x; }")]
    [TestCase("public static class C { [DoesNotThrow] public static object Target(dynamic node) => node.Read(); }")]
    [TestCase("public static class C { [DoesNotThrow] public static dynamic Target(dynamic x) => x + 1; }")]
    [TestCase("public static class C { [DoesNotThrow] public static dynamic Target(dynamic x) => x == null; }")]
    [TestCase("public static class C { [DoesNotThrow] public static object Target(object value) { dynamic x = value; return x.Member; } }")]
    [TestCase("public static class C { [DoesNotThrow] public static System.Version Target(dynamic node) => new System.Version(1, node); }")]
    [TestCase("public static class C { [DoesNotThrow] public static int Target(dynamic node) => (int)(node.id ?? node.Id); }")]
    [TestCase("public static class C { [DoesNotThrow] public static object Target(dynamic node) => node.Value; }")]
    [TestCase("public static class C { [DoesNotThrow] public static void Target(dynamic node) { node[0] = 42; } }")]
    [TestCase("public static class C { [DoesNotThrow] public static bool Target(dynamic node) => (bool)node; }")]
    [TestCase("public static class C<T> { [DoesNotThrow] public static int Target(int x) => System.Environment.TickCount; }")]
    public async Task UnsupportedGenericDomainsAndOperationsRemainUnknown(string declaration)
    {
        ArgumentNullException.ThrowIfNull(declaration);

        var preparation = RoundTrip("using SharpProof.Attributes; " + declaration);
        var result = await NativeExceptionEffectVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.Not.TypeOf<ProvenOutcome>());
        Assert.That(result.Outcome, Is.Not.TypeOf<RefutedOutcome>());
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task InvalidAllowanceRemainsUnknownWhenLegacyAdmissionRejectsAGenericDeclaration(bool contradictory)
    {
        var preparation = RoundTrip(
            "using SharpProof.Attributes; public static class C { [AllowedExceptions(typeof(string))] "
                + "public static int Target<T>(int x) { "
                + (contradictory ? "Contract.Requires(false); " : "")
                + "return x; } }"
        );

        Assert.That(preparation.Total, Is.Not.Null);
        Assert.That(preparation.Total!.ExceptionConstraints, Is.Empty);

        var result = await NativeExceptionEffectVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Reason, Is.EqualTo(WorkerClaimReason.UnsupportedContract));
    }

    [Test]
    public async Task MultipleExceptionClaimsUseTheirOwnConstraintInOneSession()
    {
        var preparation = RoundTrip(
            """
            using SharpProof.Attributes;
            public static class C {
                [DoesNotThrow, AllowedExceptions(typeof(System.ArithmeticException))]
                public static int Target(int x) { return checked(10 / x); }
            }
            """
        );
        var checks = await NativeExceptionEffectVerifier.VerifyClaimsAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(checks.Keys, Is.EquivalentTo(preparation.EffectClaims.Select(claim => claim.ClaimId)));
        foreach (var claim in preparation.EffectClaims)
        {
            Assert.That(
                checks[claim.ClaimId].Outcome,
                claim.ContractKind == WorkerEffectContractKind.DoesNotThrow ? Is.TypeOf<RefutedOutcome>() : Is.TypeOf<ProvenOutcome>()
            );
        }
    }

    [Test]
    public async Task SourceLookalikeCannotAllowCoreLibraryOverflow()
    {
        const string source = """
            using SharpProof.Attributes;
            namespace System { public class OverflowException : Exception {} }
            public static class C {
                [AllowedExceptions(typeof(System.OverflowException))]
                public static int Target(int x) { return checked(x + 1); }
            }
            """;
        var preparation = RoundTrip(source);

        Assert.That(preparation.Total!.ExceptionConstraints.Single().AllowedKinds, Is.Empty);

        var result = await NativeExceptionEffectVerifier.VerifyAsync(
            preparation,
            new WorkerBudgets(),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.That(result.Outcome, Is.TypeOf<RefutedOutcome>(), result.Reason.ToString());
        Assert.That(RuntimeException(source, (int)result.EntryModel.Values.Single().IntegerNumericValue), Is.TypeOf<OverflowException>());
    }

    [TestCase("unknown-kind")]
    [TestCase("duplicate-kind")]
    [TestCase("unordered-kinds")]
    [TestCase("duplicate-claim")]
    [TestCase("foreign-claim")]
    [TestCase("entry-constraint")]
    [TestCase("null-kinds")]
    public void DecoderRejectsMalformedOrForeignConstraints(string mutation)
    {
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(
            """
            using SharpProof.Attributes;
            public static class C {
                [AllowedExceptions(typeof(System.Exception))]
                public static int Target(int x) { return x; }
            }
            """
        );
        var total = artifact.Callables.Single().Total!;
        var row = total.ExceptionConstraints.Single();
        if (mutation == "unknown-kind")
        {
            var node = JsonNode.Parse(
                CompilerManifestArtifactJson.SerializeProducerValidated(
                    artifact,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            )!;
            node["callables"]![0]!["total"]!["exceptionConstraints"]![0]!["allowedKinds"] = new JsonArray(JsonValue.Create(99));
            Assert.Throws<JsonException>(
                new Action(() =>
                    CompilerManifestArtifactJson.DeserializePrepared(
                        node.ToJsonString(),
                        out _,
                        cancellationToken: TestContext.CurrentContext.CancellationToken
                    )
                )
            );
            return;
        }
        switch (mutation)
        {
            case "duplicate-kind":
                {
                    row = row with { AllowedKinds = [IrExceptionKind.Overflow, IrExceptionKind.Overflow] };
                    total = total with
                    {
                        ExceptionConstraints = total.ExceptionConstraints.ReplaceReference(total.ExceptionConstraints.Single(), row),
                    };
                    artifact = artifact with
                    {
                        Callables = artifact.Callables.ReplaceReference(
                            artifact.Callables.Single(),
                            artifact.Callables.Single() with
                            {
                                Total = total,
                            }
                        ),
                    };
                }
                break;
            case "unordered-kinds":
                {
                    row = row with { AllowedKinds = [IrExceptionKind.Overflow, IrExceptionKind.DivideByZero] };
                    total = total with
                    {
                        ExceptionConstraints = total.ExceptionConstraints.ReplaceReference(total.ExceptionConstraints.Single(), row),
                    };
                    artifact = artifact with
                    {
                        Callables = artifact.Callables.ReplaceReference(
                            artifact.Callables.Single(),
                            artifact.Callables.Single() with
                            {
                                Total = total,
                            }
                        ),
                    };
                }
                break;
            case "duplicate-claim":
                {
                    total = total with { ExceptionConstraints = [row, row] };
                    artifact = artifact with
                    {
                        Callables = artifact.Callables.ReplaceReference(
                            artifact.Callables.Single(),
                            artifact.Callables.Single() with
                            {
                                Total = total,
                            }
                        ),
                    };
                }
                break;
            case "foreign-claim":
                {
                    row = row with { ClaimId = "foreign" };
                    total = total with
                    {
                        ExceptionConstraints = total.ExceptionConstraints.ReplaceReference(total.ExceptionConstraints.Single(), row),
                    };
                    artifact = artifact with
                    {
                        Callables = artifact.Callables.ReplaceReference(
                            artifact.Callables.Single(),
                            artifact.Callables.Single() with
                            {
                                Total = total,
                            }
                        ),
                    };
                }
                break;
            case "entry-constraint":
                {
                    artifact = artifact with
                    {
                        Callables = artifact.Callables.ReplaceReference(
                            artifact.Callables.Single(),
                            artifact.Callables.Single() with
                            {
                                TotalEntry = artifact.Callables.Single().TotalEntry! with { ExceptionConstraints = [row] },
                            }
                        ),
                    };
                }
                break;
            case "null-kinds":
                {
                    row = row with { AllowedKinds = default };
                    total = total with
                    {
                        ExceptionConstraints = total.ExceptionConstraints.ReplaceReference(total.ExceptionConstraints.Single(), row),
                    };
                    artifact = artifact with
                    {
                        Callables = artifact.Callables.ReplaceReference(
                            artifact.Callables.Single(),
                            artifact.Callables.Single() with
                            {
                                Total = total,
                            }
                        ),
                    };
                }
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(mutation));
        }
        var json = CompilerManifestArtifactJson.SerializeProducerValidated(
            artifact,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.Throws<JsonException>(
            new Action(() =>
                CompilerManifestArtifactJson.DeserializePrepared(
                    json,
                    out _,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            )
        );
    }

    [TestCase(false)]
    [TestCase(true)]
    public async Task MissingOptionalConstraintAbstainsInsteadOfAssumingDoesNotThrow(bool contradictory)
    {
        var preparation = RoundTrip(
            "using SharpProof.Attributes; public static class C { [DoesNotThrow] public static int Target(int x) { "
                + (contradictory ? "Contract.Requires(x > 0 && x < 0); " : "")
                + "return x; } }"
        );
        preparation = preparation with { Total = preparation.Total! with { ExceptionConstraints = [] } };

        Assert.That(
            (
                await NativeExceptionEffectVerifier.VerifyAsync(
                    preparation,
                    new WorkerBudgets(),
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            ).Reason,
            Is.EqualTo(WorkerClaimReason.UnsupportedContract)
        );
    }

    [Test]
    public void DoesNotThrowCannotCarryAnAllowance()
    {
        var artifact = CompilerTotalCallableArtifactTests.CreateArtifact(
            "using SharpProof.Attributes; public static class C { [DoesNotThrow] public static int Target(int x) { return x; } }"
        );
        {
            artifact = artifact with
            {
                Callables = artifact.Callables.ReplaceReference(
                    artifact.Callables.Single(),
                    artifact.Callables.Single() with
                    {
                        Total = artifact.Callables.Single().Total! with
                        {
                            ExceptionConstraints = artifact
                                .Callables.Single()
                                .Total!.ExceptionConstraints.ReplaceReference(
                                    artifact.Callables.Single().Total!.ExceptionConstraints.Single(),
                                    artifact.Callables.Single().Total!.ExceptionConstraints.Single() with
                                    {
                                        AllowedKinds = [IrExceptionKind.Overflow],
                                    }
                                ),
                        },
                    }
                ),
            };
        }
        var json = CompilerManifestArtifactJson.SerializeProducerValidated(
            artifact,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );

        Assert.Throws<JsonException>(
            new Action(() =>
                CompilerManifestArtifactJson.DeserializePrepared(
                    json,
                    out _,
                    cancellationToken: TestContext.CurrentContext.CancellationToken
                )
            )
        );
    }

    private static CompilerCallablePreparation RoundTrip(string source)
    {
        ArgumentNullException.ThrowIfNull(source);
        var json = CompilerManifestArtifactJson.SerializeProducerValidated(
            CompilerTotalCallableArtifactTests.CreateArtifact(source),
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        CompilerManifestArtifactJson.DeserializePrepared(
            json,
            out var preparations,
            cancellationToken: TestContext.CurrentContext.CancellationToken
        );
        return preparations.Single();
    }

    private static Exception RuntimeException(string source, int input)
    {
        ArgumentNullException.ThrowIfNull(source);
        using var image = new MemoryStream();
        Assert.That(TestCompilation.Create("NativeConstraintOracle", source).Emit(image).Success, Is.True);
        image.Position = 0;
        var context = new AssemblyLoadContext("NativeConstraintOracle", isCollectible: true);
        try
        {
            var target = context.LoadFromStream(image).GetType("C")!.GetMethod("Target")!;
            return Assert.Throws<TargetInvocationException>(new Action(() => target.Invoke(null, [input])))!.InnerException!;
        }
        finally
        {
            context.Unload();
        }
    }
}
