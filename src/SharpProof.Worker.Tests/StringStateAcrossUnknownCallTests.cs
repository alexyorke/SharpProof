using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.CompilerCollector;
using SharpProof.Smt;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

// A string's content and length can change through MemoryMarshal or reflection,
// so a delegate the analyzer cannot see into may change a string it was given.
// A claim that reads the string after that call must not be Proven from a value
// read before it.
[TestFixture]
public sealed class StringStateAcrossUnknownCallTests
{
    [Test]
    public async Task ContentEqualityAcrossUnknownMutationIsNotProven()
    {
        var claim = await VerifyAsync(
            """
            bool before = value == "abc";
            mutate(value);
            return (value == "abc") == before;
            """
        );

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public async Task LengthAcrossUnknownMutationIsNotProven()
    {
        var claim = await VerifyAsync(
            """
            int before = value.Length;
            mutate(value);
            return value.Length == before;
            """
        );

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public async Task ContentEqualityWithoutAnUnknownCallRemainsProven()
    {
        var claim = await VerifyAsync(
            """
            bool before = value == "abc";
            return (value == "abc") == before;
            """
        );

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public async Task ComputedStringContentAcrossUnknownMutationIsNotProven()
    {
        var claim = await VerifyAsync(
            """
            string joined = "a" + value;
            bool before = joined == "ab";
            mutate(joined);
            return (joined == "ab") == before;
            """
        );

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    // A field is state too: a delegate can rewrite it through reflection, so a read
    // of the field after such a call must not be Proven from a value read before it.
    [Test]
    public async Task FieldReadAcrossUnknownMutationIsNotProven()
    {
        var claim = await VerifyAsync(
            """
            int before = box.N;
            mutate();
            return box.N == before;
            """,
            parameters: "Box box, System.Action mutate",
            members: "public sealed class Box { public int N; }"
        );

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public async Task FieldReadWithoutAnUnknownCallRemainsProven()
    {
        var claim = await VerifyAsync(
            """
            int before = box.N;
            return box.N == before;
            """,
            parameters: "Box box, System.Action mutate",
            members: "public sealed class Box { public int N; }"
        );

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    // Calls that are unknown for other reasons than being a delegate: a type's
    // static constructor, an expanded params array, an interface, a disposal
    // and the text of an interpolation hole.
    [TestCase(
        "Explicit.Run();",
        "string value",
        "public sealed class Explicit { static Explicit() { System.Environment.SetEnvironmentVariable(\"a\", \"b\"); } public static void Run() { } }"
    )]
    [TestCase(
        "log.Write(\"{0}\", 1);",
        "string value, ILog log",
        "public interface ILog { void Write(string format, params object[] args); }"
    )]
    [TestCase("System.Console.WriteLine(\"{0}{1}{2}{3}\", 1, 2, 3, 4);", "string value", "")]
    [TestCase("using (resource) { }", "string value, System.IDisposable resource", "")]
    [TestCase("var text = $\"{item}\";", "string value, object item", "")]
    [TestCase(
        "Helper(log);",
        "string value, ILog log",
        "public interface ILog { void Write(); } private static void Helper(ILog log) { log.Write(); }"
    )]
    public async Task ContentAcrossOtherUnknownCallsIsNotProven(string call, string parameters, string members)
    {
        var claim = await VerifyAsync(
            "bool before = value == \"abc\"; " + call + " return (value == \"abc\") == before;",
            parameters,
            members
        );

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    // The same bodies still prove a value read before the call and kept in a
    // local, so the two tests above decline because of the string.
    [TestCase(
        "Explicit.Run();",
        "string value",
        "public sealed class Explicit { static Explicit() { System.Environment.SetEnvironmentVariable(\"a\", \"b\"); } public static void Run() { } }"
    )]
    [TestCase(
        "log.Write(\"{0}\", 1);",
        "string value, ILog log",
        "public interface ILog { void Write(string format, params object[] args); }"
    )]
    [TestCase("System.Console.WriteLine(\"{0}{1}{2}{3}\", 1, 2, 3, 4);", "string value", "")]
    [TestCase("using (resource) { }", "string value, System.IDisposable resource", "")]
    [TestCase("var text = $\"{item}\";", "string value, object item", "")]
    [TestCase(
        "Helper(log);",
        "string value, ILog log",
        "public interface ILog { void Write(); } private static void Helper(ILog log) { log.Write(); }"
    )]
    public async Task ScalarReadBeforeOtherUnknownCallsRemainsProven(string call, string parameters, string members)
    {
        var claim = await VerifyAsync("bool before = value == \"abc\"; " + call + " return before == before;", parameters, members);

        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [TestCase(
        "Explicit.Run();",
        "string value",
        "public sealed class Explicit { static Explicit() { System.Environment.SetEnvironmentVariable(\"a\", \"b\"); } public static void Run() { } }"
    )]
    [TestCase(
        "log.Write(\"{0}\", 1);",
        "string value, ILog log",
        "public interface ILog { void Write(string format, params object[] args); }"
    )]
    [TestCase("using (resource) { }", "string value, System.IDisposable resource", "")]
    public async Task LengthAcrossOtherUnknownCallsIsNotProven(string call, string parameters, string members)
    {
        var claim = await VerifyAsync("int before = value.Length; " + call + " return value.Length == before;", parameters, members);

        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    private static async Task<WorkerClaimResult> VerifyAsync(
        string body,
        string parameters = "string value, System.Action<string> mutate",
        string members = ""
    )
    {
        System.ArgumentNullException.ThrowIfNull(body);
        var source =
            """
                #undef SHARPPROOF_CONTRACTS
                using SharpProof.Attributes;
                public static class Subject {
                    __MEMBERS__
                    public static bool Target(__PARAMETERS__) {
                        Contract.Ensures(Contract.Result<bool>());
                        __BODY__
                    }
                }
                """.Replace("__MEMBERS__", members, StringComparison.Ordinal).Replace(
                "__PARAMETERS__",
                parameters,
                StringComparison.Ordinal
            ).Replace("__BODY__", body, StringComparison.Ordinal) + "\n";
        var compilation = TestCompilation.CreateExact("StringStateAcrossUnknownCall", [("Subject.cs", source)]);
        TestCompilation.AssertNoErrors(compilation);
        var discovery = new ClaimManifestBuilder(compilation).Build();
        var artifact = CompilerManifestArtifactProducer.Create(
            compilation,
            "/project",
            "net9.0",
            WorkerFeatureSet.All,
            discovery,
            WorkerBudgets.DefaultMaximumExpressionDepth,
            TestContext.CurrentContext.CancellationToken
        );
        Assert.That(artifact.Manifest.Claims, Has.Length.EqualTo(1));
        Assert.That(artifact.Callables.Single().Total, Is.Not.Null, "Expected admitted compiler-captured total body.");
        using var project = await ShadowTestProject.CreateAsync(artifact, cacheEnabled: false);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        Assert.That(WorkerProtocolJson.Validate(response, project.Bind().InputHash, response.Manifest).IsValid, Is.True);
        var claim = response.ClaimResults.Single();
        Assert.That(claim.Vacuity, Is.EqualTo(WorkerVacuityKind.None));
        return claim;
    }
}
