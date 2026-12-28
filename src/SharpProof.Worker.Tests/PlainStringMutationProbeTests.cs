using System.Reflection;
using System.Runtime;
using System.Runtime.InteropServices;
using System.Runtime.Loader;
using Microsoft.CodeAnalysis;
using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
// A length write leaves the object inconsistent for the collector, so this fixture must not share the process with
// other fixtures that could collect while the write is in place.
public sealed class PlainStringMutationProbeTests
{
    private static string? s_externalString;

    [TestCase("Contract.Requires(n==\"aaaa\"); Contract.Ensures(Contract.Result<string>()==\"aaaa\"); hook(n); return n;", "content")]
    [TestCase(
        "Contract.Requires(n!=null); Contract.Requires(n.Length==4); Contract.Ensures(Contract.Result<int>()==4); hook(n); return n.Length;",
        "length"
    )]
    [TestCase(
        "Contract.Requires(n!=null); Contract.Requires(n.Length>0); Contract.Requires(n[0]=='a'); Contract.Ensures(Contract.Result<char>()=='a'); hook(n); return n[0];",
        "index"
    )]
    public async Task UnknownCallCannotPreserveMutableStringObservations(string body, string scenario)
    {
        var returns = scenario switch
        {
            "content" => "string",
            "length" => "int",
            _ => "char",
        };
        var result = await ResultAsync(returns, body);
        await TestContext.Progress.WriteLineAsync($"Plain string {scenario}: {result.Outcome}, {result.Reason}");

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), $"{scenario}: {result.Reason}");
    }

    [Test]
    public async Task NonNullReferenceRemainsNonNullAfterUnknownCall()
    {
        var result = await ResultAsync(
            "bool",
            "Contract.Requires(n!=null); Contract.Ensures(Contract.Result<bool>()); hook(n); return n!=null;"
        );
        await TestContext.Progress.WriteLineAsync($"Plain string nullness control: {result.Outcome}, {result.Reason}");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task UnknownCallWithoutAStringArgumentCanStillMutateTheString()
    {
        var result = await ResultAsync(
            "string",
            "Contract.Requires(n==\"aaaa\"); Contract.Ensures(Contract.Result<string>()==\"aaaa\"); hook(); return n;",
            true
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Outcome.ToString());
    }

    [Test]
    public async Task AStringObservationFrozenBeforeTheUnknownCallRemainsValid()
    {
        var result = await ResultAsync(
            "bool",
            "Contract.Requires(n==\"aaaa\"); Contract.Ensures(Contract.Result<bool>()); bool before=n==\"aaaa\"; hook(n); return before;"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task AnUnrelatedScalarResultStillProvesAfterTheUnknownCall()
    {
        var result = await ResultAsync("int", "Contract.Ensures(Contract.Result<int>()==7); hook(n); return 7;");

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [TestCase("return n.Length;", 4)]
    [TestCase("return n==\"aaaa\" ? 1 : 2;", 1)]
    public async Task AStringReadAfterAnUnknownCallWithAResultIsNotProven(string read, int expected)
    {
        ArgumentNullException.ThrowIfNull(read);

        var source =
            "using SharpProof.Attributes; public static class C { public static int M(string n, System.Func<int> hook) { "
            + "Contract.Requires(n==\"aaaa\"); Contract.Ensures(Contract.Result<int>()=="
            + expected.ToString(System.Globalization.CultureInfo.InvariantCulture)
            + "); var ignored = hook(); "
            + read
            + " } }";
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        var claim = response.Manifest.Claims.Single(static claim => claim.Kind == WorkerClaimKind.Postcondition);
        var result = response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task AStringClaimWithoutAnUnknownCallStillProves()
    {
        var result = await ResultAsync(
            "string",
            "Contract.Requires(n==\"aaaa\"); Contract.Ensures(Contract.Result<string>()==\"aaaa\"); return n;"
        );

        Assert.That(result.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task AStringConditionAfterAnUnknownCallCannotReuseEntryContent()
    {
        var result = await ResultAsync(
            "int",
            "Contract.Requires(n==\"aaaa\"); Contract.Ensures(Contract.Result<int>()==1); hook(n); return n==\"aaaa\" ? 1 : 2;"
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Outcome.ToString());
    }

    [Test]
    public async Task StringConcatenationAfterAnUnknownCallCannotReuseEntryContent()
    {
        var result = await ResultAsync(
            "string",
            "Contract.Requires(n==\"aaaa\"); Contract.Ensures(Contract.Result<string>()==\"aaaa!\"); hook(n); return n+\"!\";"
        );

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Outcome.ToString());
    }

    [TestCase(
        "Contract.Requires(n==\"aaaa\"); Contract.Ensures(Contract.Result<int>()==1); if (n.Length>0) hook(n); return n==\"aaaa\" ? 1 : 2;"
    )]
    [TestCase(
        "Contract.Requires(n==\"aaaa\"); Contract.Ensures(Contract.Result<int>()==1); if (n.Length>0) hook(n); if (n==\"aaaa\") return 1; return 2;"
    )]
    public async Task AStringObservationAfterABranchCannotReuseEntryContent(string body)
    {
        var result = await ResultAsync("int", body);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Outcome.ToString());
    }

    [Test]
    public async Task UnknownCallCannotPreserveAnInternedStringLength()
    {
        var result = await ResultAsync("int", "Contract.Ensures(Contract.Result<int>()==4); hook(); return \"aaaa\".Length;", true);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Outcome.ToString());
    }

    [Test]
    public async Task UnknownCallCannotPreserveAnInternedStringCharacter()
    {
        var result = await ResultAsync("char", "Contract.Ensures(Contract.Result<char>()=='a'); hook(); return \"aaaa\"[0];", true);

        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Outcome.ToString());
    }

    [TestCase(false)]
    [TestCase(true)]
    public void CallbackWithoutAnArgumentCanMutateAnExternallyAliasedString(bool release)
    {
        const string source =
            "using System; public static class Subject { "
            + "public static string M(string value, Action hook) { string copy=value; hook(); return copy; } }";
        var compilation = TestCompilation.CreateExact("PlainStringAmbientOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("PlainStringAmbientOracle", isCollectible: true);
        try
        {
            var assembly = runtime.LoadFromStream(image);
            var call = assembly.GetType("Subject")!.GetMethod("M")!.CreateDelegate<Func<string, Action, string>>();
            var input = new string('a', 4);
            Assert.That(string.IsInterned(input), Is.Not.SameAs(input));
            s_externalString = input;
            var returned = call(input, MutateExternalString);
            Assert.That(returned, Is.SameAs(input));
            Assert.That(returned, Is.EqualTo("Xaaa"));
        }
        finally
        {
            s_externalString = null;
            runtime.Unload();
        }
    }

    [TestCase(false, "span")]
    [TestCase(true, "span")]
    [TestCase(false, "character")]
    [TestCase(true, "character")]
    [TestCase(false, "length")]
    [TestCase(true, "length")]
    public void UnknownCallMutatesANonInternedStringInPlainMethod(bool release, string attack)
    {
        const string source =
            "using System; public static class Subject { "
            + "public static string M(string value, Action<string> hook) { string copy=value; hook(value); return copy; } }";
        var compilation = TestCompilation.CreateExact("PlainStringMutationOracle", [("Subject.cs", source)]);
        compilation = compilation.WithOptions(
            compilation.Options.WithOptimizationLevel(release ? OptimizationLevel.Release : OptimizationLevel.Debug)
        );
        using var image = new MemoryStream();

        Assert.That(compilation.Emit(image).Success, Is.True);
        image.Position = 0;
        var runtime = new AssemblyLoadContext("PlainStringMutationOracle", isCollectible: true);
        try
        {
            var assembly = runtime.LoadFromStream(image);
            var call = assembly.GetType("Subject")!.GetMethod("M")!.CreateDelegate<Func<string, Action<string>, string>>();
            var input = new string('a', 4);
            Assert.That(string.IsInterned(input), Is.Not.SameAs(input));
            Action<string> mutation = attack switch
            {
                "span" => MutateSpan,
                "character" => MutateCharacter,
                _ => MutateLength,
            };
            // A changed _stringLength leaves the object's size wrong for the collector's heap walk. Keep the collector
            // out of that window with a no-GC region, record what the caller observes, and restore the original length
            // before the region ends, so the heap is consistent before any collection (including runtime.Unload) runs.
            var lengthWindow = attack == "length" && GC.TryStartNoGCRegion(1 << 20);
            string returned;
            int observedLength;
            string observedText;
            try
            {
                returned = call(input, mutation);
                observedLength = returned.Length;
                observedText = new string(returned.AsSpan());
            }
            finally
            {
                if (attack == "length")
                {
                    SetStringLength(input, 4);
                }
                if (lengthWindow && GCSettings.LatencyMode == GCLatencyMode.NoGCRegion)
                {
                    GC.EndNoGCRegion();
                }
            }
            Assert.That(returned, Is.SameAs(input));
            Assert.That(observedLength, Is.EqualTo(attack == "length" ? 1 : 4));
            Assert.That(observedText, Is.EqualTo(attack == "length" ? "a" : "Xaaa"));
        }
        finally
        {
            runtime.Unload();
        }
    }

    private static void MutateSpan(string value)
    {
        ref var first = ref MemoryMarshal.GetReference(value.AsSpan());
        first = 'X';
    }

    private static void MutateCharacter(string value)
    {
        typeof(string).GetField("_firstChar", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(value, 'X');
    }

    private static void MutateLength(string value)
    {
        SetStringLength(value, 1);
    }

    private static void SetStringLength(string value, int length)
    {
        typeof(string).GetField("_stringLength", BindingFlags.NonPublic | BindingFlags.Instance)!.SetValue(value, length);
    }

    private static void MutateExternalString()
    {
        MutateSpan(s_externalString!);
    }

    private static async Task<WorkerClaimResult> ResultAsync(string returnType, string body, bool noStringArgument = false)
    {
        var source =
            "using SharpProof.Attributes; public static class C { public static "
            + returnType
            + " M(string n, "
            + (noStringArgument ? "System.Action" : "System.Action<string>")
            + " hook) { "
            + body
            + " } }";
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static claim =>
            claim.CallableId.Contains("C.M", StringComparison.Ordinal) && claim.Kind == WorkerClaimKind.Postcondition
        );
        return response.ClaimResults.Single(result => result.ClaimId == claim.ClaimId);
    }
}
