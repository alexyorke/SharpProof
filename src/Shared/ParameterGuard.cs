#if SHARPPROOF_WORKER_PROTOCOL
namespace SharpProof.Worker.Protocol;
#elif SHARPPROOF_DATAFLOW_ARGUMENT_GUARD
namespace SharpProof.Dataflow;
#else
namespace SharpProof;
#endif

// Shared argument validation keeps exception contracts consistent across
// repository assemblies. Callers retain their parameter names and conditions.
internal static class RepositoryParameterGuard
{
    internal static T NotNull<T>(T? value, string parameterName)
    {
        ValidateName(parameterName);
        if (value is null)
        {
            throw new System.ArgumentNullException(parameterName);
        }
        return value;
    }

    internal static void ThrowIfMissing(bool missing, string parameterName)
    {
        ValidateName(parameterName);
        if (missing)
        {
            throw new System.ArgumentNullException(parameterName);
        }
    }

    internal static void ThrowIfInvalid(bool invalid, string parameterName)
    {
        ValidateName(parameterName);
        if (invalid)
        {
            throw new System.ArgumentOutOfRangeException(parameterName);
        }
    }

    internal static void RequireInitialized(bool invalid, string parameterName, string? message)
    {
        ValidateName(parameterName);
        if (invalid)
        {
            throw new System.ArgumentException(message, parameterName);
        }
    }

    internal static T ValidateInitialized<T>(
        T /* SPINT001: all values valid - the caller supplies the invalid-state predicate and the validated input is preserved */ value,
        bool invalid, string parameterName, string? message)
    {
        RequireInitialized(invalid, parameterName, message);
        return value;
    }

    internal static void RequireUniqueKey<T>(
        bool duplicate,
        T /* SPINT001: all values valid - the caller supplies duplicate membership and formatting is deferred until failure */ key)
    {
        if (duplicate)
        {
            throw new System.ArgumentException("An item with the same key has already been added. Key: " + key);
        }
    }

    private static void ValidateName(string parameterName)
    {
        if (string.IsNullOrEmpty(parameterName))
        {
            throw new System.ArgumentException("Parameter name cannot be empty.", nameof(parameterName));
        }
    }
}
