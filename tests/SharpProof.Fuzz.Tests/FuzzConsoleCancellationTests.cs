using System.Diagnostics;
using System.Globalization;
using NUnit.Framework;
using SharpProof.Fuzz;

namespace SharpProof.Fuzz.Test;

[TestFixture]
public sealed class FuzzConsoleCancellationTests
{
    [Test]
    [Category("Coverage")]
    public async Task ConsoleInterruptCancelsOfficialExecutableEntryPoint()
    {
        TestRepository.RequireCanonicalContainer();

        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        start.ArgumentList.Add("exec");
        start.ArgumentList.Add(typeof(FuzzRunner).Assembly.Location);
        start.ArgumentList.Add("--cases");
        start.ArgumentList.Add("1000");
        start.ArgumentList.Add("--seed");
        start.ArgumentList.Add("12345");

        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        using var child = Process.Start(start) ?? throw new InvalidOperationException("Could not start SharpProof.Fuzz executable.");
        var stdoutTask = child.StandardOutput.ReadToEndAsync(timeout.Token);
        var stderrTask = child.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            await SendInterruptAsync(child.Id, timeout.Token);
            await child.WaitForExitAsync(timeout.Token);
            var output = await stdoutTask;
            var error = await stderrTask;

            Assert.That(child.ExitCode, Is.EqualTo(130));
            Assert.That(output, Is.Empty);
            Assert.That(error, Is.EqualTo("SharpProof fuzz run cancelled." + Environment.NewLine));
        }
        finally
        {
            if (!child.HasExited)
            {
                child.Kill(entireProcessTree: true);
            }
        }
    }

    private static async Task SendInterruptAsync(int processId, CancellationToken cancellationToken)
    {
        await Task.Delay(TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        var start = new ProcessStartInfo("/bin/bash") { UseShellExecute = false };
        start.ArgumentList.Add("-c");
        start.ArgumentList.Add("kill -INT \"$1\"");
        start.ArgumentList.Add("fuzz-console-interrupt");
        start.ArgumentList.Add(processId.ToString(CultureInfo.InvariantCulture));
        using var signal = Process.Start(start) ?? throw new InvalidOperationException("Could not start the child process interrupt.");
        await signal.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        Assert.That(signal.ExitCode, Is.Zero);
    }
}
