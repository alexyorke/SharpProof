using System.Reflection;
using System.Runtime.InteropServices;

namespace SharpProof.Host;

internal static class ContainerNativeLibrary
{
    private const string Z3ImportName = "libz3";
    private static Assembly? s_z3Assembly;
    private static IntPtr s_z3Handle;
    private static InstallationAttempt? s_installation;

    private sealed class InstallationAttempt
    {
        public InstallationAttempt(Assembly assembly)
        {
            Assembly = assembly;
            Completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        }

        public Assembly Assembly { get; }
        public TaskCompletionSource Completion { get; }
    }

    public static async Task InstallZ3ResolverRequiredAsync(Assembly z3Assembly, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(z3Assembly);

        while (true)
        {
            var existing = Volatile.Read(ref s_installation);
            if (existing is not null)
            {
                if (existing.Completion.Task.IsCompletedSuccessfully)
                {
                    if (!ReferenceEquals(existing.Assembly, z3Assembly))
                    {
                        throw new InvalidOperationException(
                            "The verified Z3 resolver is already bound to another assembly.");
                    }
                    return;
                }

                if (!ReferenceEquals(existing.Assembly, z3Assembly))
                {
                    await existing.Completion.Task.ContinueWith(
                        static _ => { },
                        cancellationToken,
                        TaskContinuationOptions.ExecuteSynchronously,
                        TaskScheduler.Default).ConfigureAwait(false);
                    continue;
                }

                try
                {
                    await existing.Completion.Task.WaitAsync(cancellationToken).ConfigureAwait(false);
                    return;
                }
                catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
                {
                    continue;
                }
            }

            var attempt = new InstallationAttempt(z3Assembly);
            if (Interlocked.CompareExchange(ref s_installation, attempt, null) is not null)
            {
                continue;
            }

            var handle = IntPtr.Zero;
            var resolverInstalled = false;
            try
            {
                handle = await ContainerContract.LoadZ3LibraryRequiredAsync(cancellationToken).ConfigureAwait(false);
                Volatile.Write(ref s_z3Assembly, z3Assembly);
                Volatile.Write(ref s_z3Handle, handle);
                NativeLibrary.SetDllImportResolver(
                    z3Assembly,
                    ResolveZ3Import);
                resolverInstalled = true;
                attempt.Completion.TrySetResult();
                return;
            }
            catch (OperationCanceledException exception)
            {
                if (!resolverInstalled)
                {
                    ResetFailedAttempt(attempt, handle);
                }
                attempt.Completion.TrySetCanceled(exception.CancellationToken);
                throw;
            }
            catch (Exception exception)
            {
                if (!resolverInstalled)
                {
                    ResetFailedAttempt(attempt, handle);
                }
                attempt.Completion.TrySetException(exception);
                _ = attempt.Completion.Task.Exception;
                throw;
            }
        }
    }

    private static void ResetFailedAttempt(InstallationAttempt attempt, IntPtr handle)
    {
        Volatile.Write(ref s_z3Handle, IntPtr.Zero);
        Volatile.Write(ref s_z3Assembly, null);
        if (handle != IntPtr.Zero)
        {
            NativeLibrary.Free(handle);
        }
        Interlocked.CompareExchange(ref s_installation, null, attempt);
    }

    private static IntPtr ResolveZ3Import(
        string libraryName,
        Assembly assembly,
        DllImportSearchPath? searchPath)
    {
        _ = assembly;
        _ = searchPath;
        if (!string.Equals(
                libraryName,
                Z3ImportName,
                StringComparison.Ordinal))
        {
            throw new DllNotFoundException(
                "The SharpProof verifier refuses ambient native libraries.");
        }
        return Volatile.Read(ref s_z3Handle);
    }
}
