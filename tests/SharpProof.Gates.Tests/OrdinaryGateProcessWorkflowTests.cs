using System.Diagnostics;
using NUnit.Framework;

namespace SharpProof.Gates.Test;

[TestFixture]
[Platform("Linux")]
public sealed class OrdinaryGateProcessWorkflowTests
{
    [Test]
    public void ActualClrRefusalToTerminateCallingProcessIsHandled()
    {
        using var process = Process.GetCurrentProcess();
        var processId = process.Id;
        TestContext.Out.WriteLine($"Runtime: {System.Runtime.InteropServices.RuntimeInformation.FrameworkDescription}");

        Assert.That(process.HasExited, Is.False);

        var refusal = Assert.Throws<InvalidOperationException>(() => process.Kill(entireProcessTree: true));
        Assert.That(refusal, Is.Not.Null);
        TestContext.Out.WriteLine($"Actual CLR refusal: {refusal!.Message}");

        Assert.DoesNotThrow(() => GateProcess.KillTree(process));

        using (Assert.EnterMultipleScope())
        {
            Assert.That(process.Id, Is.EqualTo(processId));
            Assert.That(process.Id, Is.EqualTo(Environment.ProcessId));
            Assert.That(process.HasExited, Is.False);
        }
    }

    [Test]
    public async Task CompletedOrdinaryProcessNeedsNoTermination()
    {
        var start = GateProcess.CreateCaptured("dotnet", RepositoryLayout.FindRoot());
        start.ArgumentList.Add("--version");
        using var process = Process.Start(start)!;
        var output = process.StandardOutput.ReadToEndAsync(TestContext.CurrentContext.CancellationToken);
        var error = process.StandardError.ReadToEndAsync(TestContext.CurrentContext.CancellationToken);
        await process.WaitForExitAsync(TestContext.CurrentContext.CancellationToken);

        GateProcess.KillTree(process);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(process.HasExited, Is.True);
            Assert.That(process.ExitCode, Is.Zero);
            Assert.That(await output, Is.Not.Empty);
            Assert.That(await error, Is.Empty);
        }
    }
}
