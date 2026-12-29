using NUnit.Framework;
using SharpProof.CompilerArtifact;
using SharpProof.Ir;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Test;

[TestFixture]
public sealed class WorkerTargetSelectionTests
{
    [Test]
    public void CompilerAbstentionsSkipTheSolver()
    {
        var unsupported = Preparation(WorkerClaimReason.UnsupportedBody);
        var successful = Preparation(WorkerClaimReason.None);

        Assert.That(SharpProofWorker.CanVerifyTarget(unsupported), Is.False);
        Assert.That(SharpProofWorker.CanVerifyTarget(successful), Is.True);
    }

    private static CompilerCallablePreparation Preparation(WorkerClaimReason reason)
    {
        return new CompilerCallablePreparation(new WorkerCallableManifestEntry { CallableId = Guid.NewGuid().ToString("N") }, reason);
    }
}
