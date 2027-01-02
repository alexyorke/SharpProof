using NUnit.Framework;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class SourceConstructorReferenceTests
{
    [TestCase("ref", "new Change(d, ref x); return x;", false)]
    [TestCase("out", "new Change(d, out x); return x;", false)]
    [TestCase("ref", "try { new Change(d, ref x); } catch { return x; } return n;", false)]
    [TestCase("out", "try { new Change(d, out x); } catch { return x; } return n;", false)]
    [TestCase("out", "return new Change(d, out x) { Value = x }.Value;", false)]
    [TestCase("ref", "new Change(d, ref x); return n;", true)]
    [TestCase("ref", "new Change(d, ref x); return n;", true, "struct")]
    [TestCase("ref", "new Change(d, ref x); return x;", false, "struct")]
    [TestCase("ref", "try { new Change(d, ref x); } catch { return x; } return n;", false, "struct")]
    [TestCase("out", "new Change(d, out x); return n;", true, "struct")]
    [TestCase("out", "new Change(d, out x); return x;", false, "struct")]
    public async Task DynamicConstructorsExposeWritesBeforeInitializersAndExceptionalExits(
        string kind, string body, bool proven, string declaration = "sealed class")
    {
        var source = $$"""
            using SharpProof.Attributes;
            public {{declaration}} Change
            {
                public int Value;
                public Change(object d, {{kind}} int x)
                {
                    x = 0;
                    if (d == null) throw new System.InvalidOperationException();
                }
            }
            public static class Subject
            {
                public static int Target(dynamic d, int n)
                {
                    Contract.Ensures(Contract.Result<int>() == n);
                    int x = n;
                    {{body}}
                }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        Assert.That(project.Snapshot.Callables.Single(item => item.Entry.CallableId.Contains("Subject.Target", StringComparison.Ordinal))
            .Total?.IsBodyAbstraction, Is.False);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.ClaimResults.Single();
        Assert.That(claim.Outcome == WorkerClaimOutcome.Proven, Is.EqualTo(proven), claim.Reason.ToString());
    }

    [TestCase("try { new Change(ref x, true); } catch { return 10 / x; } return 0;")]
    [TestCase("try { new Change(ref x, false); } catch { return 0; } return 10 / x;")]
    [TestCase("try { new Change(out x); } catch { return 0; } return 10 / x;")]
    public async Task AConstructorCanInvalidateTheDivisorBeforeEitherExit(string body)
    {
        var source = $$"""
            using SharpProof.Attributes;
            public sealed class Change : System.Exception
            {
                public Change(ref int x, bool fail) : base("write")
                {
                    x = 0;
                    if (fail) throw new System.Exception();
                }
                public Change(out int x) : base("output") { x = 0; }
            }
            public static class C
            {
                [DoesNotThrow] public static int M() { int x = 1; {{body}} }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.RunStatus, Is.EqualTo(WorkerRunStatus.Complete));
        var claim = response.Manifest.Claims.Single(static item =>
            item.CallableId.Contains("C.M", StringComparison.Ordinal) && item.Kind == WorkerClaimKind.Effect);
        var result = response.ClaimResults.Single(item => item.ClaimId == claim.ClaimId);
        Assert.That(result.Reason, Is.Not.EqualTo(WorkerClaimReason.UnsupportedCallable));
        Assert.That(result.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), result.Reason.ToString());
    }

    [Test]
    public async Task ChainedUnmodeledStructConstructorLowersAsExactWithoutProvingPurityOrNoThrow()
    {
        var source = """
            using SharpProof.Attributes;
            public struct Holder
            {
                private readonly System.DateTimeOffset stamp;
                [DoesNotThrow]
                [EnforcePure]
                public Holder(ref int x) : this(ref x, 0) { }
                private Holder(ref int x, int tag) { x = 0; stamp = default; }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        var target = project.Snapshot.Callables.Single(item =>
            item.Entry.CallableId.Contains("Holder.#ctor(System.Int32@)", StringComparison.Ordinal));
        Assert.That(target.Total?.IsBodyAbstraction, Is.False);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claims = response.ClaimResults.Where(item =>
            response.Manifest.Claims.Single(c => c.ClaimId == item.ClaimId).CallableId.Contains("Holder.#ctor(System.Int32@)", StringComparison.Ordinal)).ToArray();
        Assert.That(claims, Has.Length.EqualTo(2));
        Assert.That(claims.All(static claim => claim.Outcome != WorkerClaimOutcome.Proven), Is.True);
    }

    [TestCase("ref", "ref x", "x = 99;", "System.Int32@")]
    [TestCase("in", "in x", "System.Runtime.CompilerServices.Unsafe.AsRef(in x) = 99;", "System.Int32@")]
    [TestCase("ref readonly", "in x", "System.Runtime.CompilerServices.Unsafe.AsRef(in x) = 99;", "System.Int32@")]
    public async Task ChainedUnmodeledStructConstructorMutatingByRefArgumentDoesNotProveUnchanged(
        string paramKind, string callArg, string mutation, string signatureArg)
    {
        var source = $$"""
            using SharpProof.Attributes;
            public struct Holder
            {
                private readonly System.DateTimeOffset stamp;
                public Holder({{paramKind}} int x) : this({{callArg}}, 0)
                {
                    Contract.Requires(x == 1);
                    Contract.Ensures(x == 1);
                }
                private Holder({{paramKind}} int x, int tag) { {{mutation}} stamp = default; }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        var target = project.Snapshot.Callables.Single(item =>
            item.Entry.CallableId.Contains($"Holder.#ctor({signatureArg})", StringComparison.Ordinal));
        Assert.That(target.Total?.IsBodyAbstraction, Is.False);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.ClaimResults.Single(item =>
            response.Manifest.Claims.Single(c => c.ClaimId == item.ClaimId).CallableId.Contains($"Holder.#ctor({signatureArg})", StringComparison.Ordinal));
        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), $"{paramKind}: {claim.Outcome} ({claim.Reason})");
    }

    [Test]
    public async Task ChainedRefFieldConstructorMutatingInArgumentDoesNotProveUnchanged()
    {
        var source = """
            using SharpProof.Attributes;
            public readonly ref struct Holder
            {
                private readonly ref readonly int slot;
                private readonly ref int other;
                public Holder(in int x) : this(in x, ref System.Runtime.CompilerServices.Unsafe.NullRef<int>())
                {
                    Contract.Requires(x == 1);
                    Contract.Ensures(x == 1);
                }
                private Holder(in int x, ref int second)
                {
                    slot = ref x;
                    other = ref second;
                    System.Runtime.CompilerServices.Unsafe.AsRef(in x) = 99;
                }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        var target = project.Snapshot.Callables.Single(item =>
            item.Entry.CallableId.Contains("Holder.#ctor(System.Int32@)", StringComparison.Ordinal));
        Assert.That(target.Total?.IsBodyAbstraction, Is.False);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.ClaimResults.Single(item =>
            response.Manifest.Claims.Single(c => c.ClaimId == item.ClaimId).CallableId.Contains("Holder.#ctor(System.Int32@)", StringComparison.Ordinal));
        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), $"{claim.Outcome} ({claim.Reason})");
    }

    [Test]
    public async Task ChainedUnmodeledStructConstructorPreservesUnrelatedParameter()
    {
        var source = """
            using SharpProof.Attributes;
            public struct Holder
            {
                private readonly System.DateTimeOffset stamp;
                public Holder(ref int x, int unrelated) : this(ref x, 0, true)
                {
                    Contract.Requires(unrelated == 7);
                    Contract.Ensures(unrelated == 7);
                }
                private Holder(ref int x, int tag, bool flag) { x = 99; stamp = default; }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.ClaimResults.Single(item =>
            response.Manifest.Claims.Single(c => c.ClaimId == item.ClaimId).CallableId.Contains("Holder.#ctor(System.Int32@,System.Int32)", StringComparison.Ordinal));
        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public async Task ChainedRefFieldConstructorPreservesUnrelatedParameter()
    {
        var source = """
            using SharpProof.Attributes;
            public readonly ref struct Holder
            {
                private readonly ref readonly int slot;
                private readonly ref int other;
                public Holder(in int x, int unrelated) : this(in x, ref System.Runtime.CompilerServices.Unsafe.NullRef<int>())
                {
                    Contract.Requires(unrelated == 7);
                    Contract.Ensures(unrelated == 7);
                }
                private Holder(in int x, ref int second) { slot = ref x; other = ref second; }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.ClaimResults.Single(item =>
            response.Manifest.Claims.Single(c => c.ClaimId == item.ClaimId).CallableId.Contains("Holder.#ctor(System.Int32@,System.Int32)", StringComparison.Ordinal));
        Assert.That(claim.Outcome, Is.EqualTo(WorkerClaimOutcome.Proven), claim.Reason.ToString());
    }

    [Test]
    public async Task ChainedUnmodeledStructConstructorMutatingStructParameterFieldDoesNotProveUnchanged()
    {
        var source = """
            using SharpProof.Attributes;
            public struct Pair { public int Value; }
            public struct Holder
            {
                private readonly System.DateTimeOffset stamp;
                public Holder(Pair p) : this(ref p.Value, 0)
                {
                    Contract.Requires(p.Value == 1);
                    Contract.Ensures(p.Value == 1);
                }
                private Holder(ref int x, int tag) { x = 99; stamp = default; }
            }
            """;
        using var project = await ShadowTestProject.CreateAsync(source, cacheEnabled: false);
        using var worker = SharpProofWorker.CreateNative(project.Request.Budgets);
        var response = await worker.VerifyAsync(project.Request, project.Snapshot, TestContext.CurrentContext.CancellationToken);
        Assert.That(response.Errors, Is.Empty);
        var claim = response.ClaimResults.Single(item =>
            response.Manifest.Claims.Single(c => c.ClaimId == item.ClaimId).CallableId.Contains("Holder.#ctor(Pair)", StringComparison.Ordinal));
        Assert.That(claim.Outcome, Is.Not.EqualTo(WorkerClaimOutcome.Proven), $"{claim.Outcome} ({claim.Reason})");
    }
}
