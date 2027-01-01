using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
internal sealed class WorkerVcStringEqualityTests
{
    private const string Source = """
        #nullable enable
        using SharpProof.Attributes;
        public static class Subject {
            public static string? Identity(string? value) {
                Contract.Ensures(Contract.Result<string?>() == value);
                return value;
            }
            public static string? NotTheLiteral(string? value) {
                Contract.Ensures(Contract.Result<string?>() == "abc");
                return value;
            }
            public static string LengthFromContent(string value) {
                Contract.Requires(value == "abc");
                Contract.Ensures(Contract.Result<string>().Length == 3);
                return value;
            }
            public static bool DistinctLiterals(string value) {
                Contract.Requires(value == "abc");
                Contract.Ensures(Contract.Result<bool>());
                return value != "abd";
            }
            public static string ContentIsNotIdentity(string value) {
                Contract.Requires(value == "abc");
                Contract.Ensures((object)Contract.Result<string>() == (object)"abc");
                return value;
            }
            public static bool AppendEmpty(string? value) {
                Contract.Ensures(Contract.Result<bool>());
                return value + "" == value;
            }
            public static bool Prefixed(string name) {
                Contract.Requires(name != null);
                Contract.Ensures(Contract.Result<bool>());
                return "hi " + name != "hi";
            }
            public static string Greeting(string name) {
                Contract.Requires(name != null);
                Contract.Ensures(Contract.Result<string>() == "hi " + name);
                Contract.Ensures(Contract.Result<string>().Length == name.Length + 3);
                return "hi " + name;
            }
            public static string WrongGreeting(string name) {
                Contract.Ensures(Contract.Result<string>() == name + "!");
                return name + "?";
            }
            public static bool StaticEquals(string? left, string? right) {
                Contract.Ensures(Contract.Result<bool>() == (left == right));
                return string.Equals(left, right);
            }
            public static string EqualsInClause(string value) {
                Contract.Requires(string.Equals(value, "abc"));
                Contract.Ensures(Contract.Result<string>().Length == 3);
                return value;
            }
            public static bool InstanceEquals(string left, string? right) {
                Contract.Ensures(Contract.Result<bool>() == (left == right));
                return left.Equals(right);
            }
            public static bool StaticOrdinal(string? left, string? right) {
                Contract.Ensures(Contract.Result<bool>() == (left == right));
                return string.Equals(left, right, System.StringComparison.Ordinal);
            }
            public static bool InstanceOrdinal(string left, string? right) {
                Contract.Requires(left != null);
                Contract.Ensures(Contract.Result<bool>() == (left == right));
                const System.StringComparison mode = System.StringComparison.Ordinal;
                return left.Equals(right, mode);
            }
            public static int OrdinalClauseLength(string value) {
                Contract.Requires(string.Equals(value, "abc", System.StringComparison.Ordinal));
                Contract.Ensures(Contract.Result<int>() == 3);
                return value.Length;
            }
            public static bool OrdinalReceiverBeforeAssignment(string value) {
                Contract.Requires(value == "before");
                Contract.Ensures(!Contract.Result<bool>());
                return value.Equals(value = "after", System.StringComparison.Ordinal);
            }
            public static bool WrongOrdinalEquality(string? left, string? right) {
                Contract.Ensures(Contract.Result<bool>() != (left == right));
                return string.Equals(left, right, System.StringComparison.Ordinal);
            }
            [DoesNotThrow]
            public static bool NullOrdinalReceiver(string? value) => value!.Equals("x", System.StringComparison.Ordinal);
            public static bool CaseInsensitive(string value) {
                Contract.Requires(value == "A");
                Contract.Ensures(!Contract.Result<bool>());
                return value.Equals("a", System.StringComparison.OrdinalIgnoreCase);
            }
            public static bool RuntimeMode(string left, string right, System.StringComparison mode) {
                Contract.Ensures(Contract.Result<bool>() == (left == right));
                return string.Equals(left, right, mode);
            }
            [DoesNotThrow]
            public static bool InstanceEqualsMayThrow(string left) => left.Equals("x");
            [DoesNotThrow]
            public static bool InstanceEqualsOnNonNull([NonNull] string left) => left.Equals("x");
            public static string InstanceEqualsInClause(string value) {
                Contract.Requires(value.Equals("abc"));
                Contract.Ensures(Contract.Result<string>().Length == 3);
                return value;
            }
            public static bool PrefixedLength(string name) {
                Contract.Requires(name == "ab");
                Contract.Ensures(Contract.Result<bool>());
                return "hi " + name == "hi ab";
            }
        }
        """;

    private static WorkerVerifyResponse? s_response;

    [OneTimeSetUp]
    public async Task Verify()
    {
        using var project = await WorkerTests.TestProject.CreateAsync(Source);
        var request = await project.CreateRequestAsync(cacheEnabled: false);
        using var worker = SharpProofWorker.Create(request.Budgets);
        s_response = await worker.VerifyAsync(request, cancellationToken: TestContext.CurrentContext.CancellationToken);
        Assert.That(s_response.Errors, Is.Empty);
    }

    [TestCase("Identity", WorkerClaimOutcome.Proven)]
    [TestCase("NotTheLiteral", WorkerClaimOutcome.Refuted)]
    [TestCase("LengthFromContent", WorkerClaimOutcome.Proven)]
    [TestCase("DistinctLiterals", WorkerClaimOutcome.Proven)]
    [TestCase("AppendEmpty", WorkerClaimOutcome.Refuted)]
    [TestCase("Prefixed", WorkerClaimOutcome.Proven)]
    [TestCase("PrefixedLength", WorkerClaimOutcome.Proven)]
    [TestCase("WrongGreeting", WorkerClaimOutcome.Refuted)]
    [TestCase("StaticEquals", WorkerClaimOutcome.Proven)]
    [TestCase("EqualsInClause", WorkerClaimOutcome.Proven)]
    [TestCase("InstanceEquals", WorkerClaimOutcome.Proven)]
    [TestCase("InstanceEqualsMayThrow", WorkerClaimOutcome.Refuted)]
    [TestCase("InstanceEqualsOnNonNull", WorkerClaimOutcome.Proven)]
    [TestCase("InstanceEqualsInClause", WorkerClaimOutcome.Proven)]
    [TestCase("StaticOrdinal", WorkerClaimOutcome.Proven)]
    [TestCase("InstanceOrdinal", WorkerClaimOutcome.Proven)]
    [TestCase("OrdinalClauseLength", WorkerClaimOutcome.Proven)]
    [TestCase("OrdinalReceiverBeforeAssignment", WorkerClaimOutcome.Proven)]
    [TestCase("WrongOrdinalEquality", WorkerClaimOutcome.Refuted)]
    [TestCase("NullOrdinalReceiver", WorkerClaimOutcome.Refuted)]
    public void ContentEqualityIsDecided(string method, WorkerClaimOutcome expected)
    {
        ArgumentNullException.ThrowIfNull(method);

        var claim = Claim(method);

        Assert.That(claim.Outcome, Is.EqualTo(expected), claim.Reason.ToString());
    }

    [TestCase("CaseInsensitive")]
    [TestCase("RuntimeMode")]
    public void NonOrdinalComparisonsDoNotInheritOrdinalEquality(string method)
    {
        Assert.That(Claim(method).Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    [Test]
    public void ContractConcatenationDescribesContentAndLength()
    {
        var response = s_response!;
        var callable = response.Manifest.Callables.Single(callable => callable.CallableId.Contains(".Greeting(", StringComparison.Ordinal));
        var claims = response.ClaimResults.Where(result => callable.ClaimIds.Contains(result.ClaimId)).ToImmutableArray();

        Assert.That(
            claims.Select(claim => claim.Outcome).ToImmutableArray(),
            Has.Length.EqualTo(2).And.All.EqualTo(WorkerClaimOutcome.Proven),
            string.Join(", ", claims.Select(claim => claim.Reason))
        );
    }

    [Test]
    public void ContentEqualityDoesNotProveReferenceIdentity()
    {
        Assert.That(Claim("ContentIsNotIdentity").Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven));
    }

    private static WorkerClaimResult Claim(string method)
    {
        ArgumentNullException.ThrowIfNull(method);
        var response = s_response!;
        var callable = response.Manifest.Callables.Single(callable =>
            callable.CallableId.Contains("." + method + "(", StringComparison.Ordinal)
        );
        return response.ClaimResults.Single(result => callable.ClaimIds.Contains(result.ClaimId));
    }
}
