using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;

namespace SharpProof.Frontend;

/// <summary>
/// Following a source call uses tens of kilobytes of stack, and running out ends the whole compiler process.
/// Windows and Alpine give compiler threads 1.5 MB, so long call chains continue on a thread of their own.
/// </summary>
internal static class RemainingStack
{
    private const int ThreadBytes = 4 * 1024 * 1024;

    // The runtime's own check only promises 128 KB (64 KB in 32-bit processes),
    // so ask again from further down the stack. Each step has to stay below that.
    private const int StepBytes = 32 * 1024;
    private const int Steps = 6;

    internal static T Run<T>(Func<T> followCall)
    {
        followCall = RepositoryParameterGuard.NotNull(followCall, nameof(followCall));
        if (CanFollowCall())
        { return followCall(); }
        T result = default!;
        ExceptionDispatchInfo? failure = null;
        var thread = new Thread(() =>
        {
            try
            { result = followCall(); }
            catch (Exception exception)
            { failure = ExceptionDispatchInfo.Capture(exception); }
        }, ThreadBytes)
        { IsBackground = true };
        thread.Start();
        thread.Join();
        failure?.Throw();
        return result;
    }

    private static bool CanFollowCall()
    {
        try
        {
            Probe(Steps);
            return true;
        }
        catch (InsufficientExecutionStackException)
        { return false; }
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static byte Probe(int steps)
    {
        RuntimeHelpers.EnsureSufficientExecutionStack();
        if (steps == 0)
        { return 0; }
        Span<byte> used = stackalloc byte[StepBytes];
        used[steps] = Probe(steps - 1);
        return used[steps];
    }
}
