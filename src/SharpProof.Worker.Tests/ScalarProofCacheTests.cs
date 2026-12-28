using NUnit.Framework;
using SharpProof.Ir;
using SharpProof.Smt;

namespace SharpProof.Worker.Test;

internal sealed partial class WorkerTests
{
    [Test]
    public async Task InvalidScalarCacheContentsAndUnavailableStorageFailClosed()
    {
        using var project = TestProject.Create("public class Subject {}");
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var store = new ScalarProofStore();
        store.Remember("query", [0]);
        var path = Path.Combine(project.CacheDirectory, "file");
        Directory.CreateDirectory(project.CacheDirectory);
        await File.WriteAllTextAsync(path, "file", cancellation);
        var inaccessible = new VerificationCache(path, 1024 * 1024);
        await inaccessible.WriteScalarProofsAsync(store, 1000, cancellation);
        Assert.That((await inaccessible.ReadScalarProofsAsync(1000, cancellation)).Read("query").IsDefault, Is.True);
        var cache = new VerificationCache(project.CacheDirectory, 1024 * 1024);
        await cache.WriteScalarProofsAsync(store, 1000, cancellation);
        var file = Directory.GetFiles(project.CacheDirectory, "*.scalar-proof-cache").Single();
        var scope = Path.GetFileNameWithoutExtension(file);
        foreach (var payload in new[] { "{", "null" })
        {
            var checksum = Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                System.Runtime.InteropServices.MemoryMarshal.AsBytes((scope + payload).AsSpan())));
            await File.WriteAllTextAsync(file, checksum + payload, cancellation);
            var loaded = await cache.ReadScalarProofsAsync(1000, cancellation);
            Assert.That(loaded.Read("query").IsDefault, Is.True);
        }
    }

    [Test]
    public async Task ANewFactoryCanReuseOnlyTheSameTypedProofAndRemapItsEvidence()
    {
        using var project = TestProject.Create("public class Subject {}");
        var cache = new VerificationCache(project.CacheDirectory, 1024 * 1024);
        var cancellation = TestContext.CurrentContext.CancellationToken;
        var options = new IrSmtBackendOptions();
        var store = await cache.ReadScalarProofsAsync(options.QueryRlimit, cancellation);
        async Task Check(ScalarProofStore proofs, bool isSigned, bool reverse, int expectedHits)
        {
            ArgumentNullException.ThrowIfNull(proofs);
            var factory = new IrFactory();
            if (reverse)
            { factory.GetOrCreateIntegerType(16, false); }
            var type = factory.GetOrCreateIntegerType(32, isSigned);
            var variable = factory.Variable(factory.CreateVariable(reverse ? "y" : "x", type));
            var constant = factory.IntegerBits(type, uint.MaxValue);
            var less = factory.Binary(IrBinaryOperator.LessThan, variable, factory.IntegerBits(type, 0));
            var equality = factory.Binary(IrBinaryOperator.Equal, variable, constant);
            var bound = factory.Binary(IrBinaryOperator.LessThanOrEqual, variable, constant);
            var exact = new Assumption(factory, equality, new LoweredJustification(factory.CreateOperation()));
            var weaker = new Assumption(factory, bound, new LoweredJustification(factory.CreateOperation()));
            var query = new VerificationQuery(factory, reverse ? [exact, weaker] : [weaker, exact],
                new Goal(factory, less, ProofDiagnosticKind.Postcondition, new SourceLocationId(0)));
            using var solver = new CallableSolverSession(factory, options) { SharedProofs = proofs };
            var result = await solver.CheckAsync(query, cancellation);
            Assert.That(solver.ProofCacheHits, Is.EqualTo(expectedHits));
            Assert.That(result.Status, Is.EqualTo(isSigned ? BackendCheckStatus.Unsatisfiable : BackendCheckStatus.Satisfiable));
            if (isSigned)
            { Assert.That(result.UnsatCore.Single(), Is.EqualTo(reverse ? 0 : 1)); }
        }
        await Check(store, true, false, 0);
        await cache.WriteScalarProofsAsync(store, options.QueryRlimit, cancellation);
        var loaded = await cache.ReadScalarProofsAsync(options.QueryRlimit, cancellation);
        await Check(loaded, true, true, 1);
        await Check(loaded, false, true, 0);
        var differentBudget = await cache.ReadScalarProofsAsync(options.QueryRlimit + 1, cancellation);
        await Check(differentBudget, true, true, 0);
        var path = Directory.GetFiles(project.CacheDirectory, "*.scalar-proof-cache").Single();
        await File.AppendAllTextAsync(path, "invalid", cancellation);
        var damaged = await cache.ReadScalarProofsAsync(options.QueryRlimit, cancellation);
        await Check(damaged, true, true, 0);
    }
}
