using System.Globalization;
using SharpProof.Worker.Protocol;

namespace SharpProof.Worker.Launcher;

internal static partial class LauncherPresentation
{
    internal static string VariableName(WorkerClaimResult result, string variable)
    {
        ArgumentNullException.ThrowIfNull(result);
        ArgumentNullException.ThrowIfNull(variable);
        if (result.Presentation is { } presentation && variable.StartsWith(CallableClaimResultAssembler.ParameterVariablePrefix, StringComparison.Ordinal) &&
            int.TryParse(variable.AsSpan(CallableClaimResultAssembler.ParameterVariablePrefix.Length), NumberStyles.None, CultureInfo.InvariantCulture, out var ordinal) &&
            ordinal >= 0 && ordinal < presentation.ParameterNames.Length)
        {
            return presentation.ParameterNames[ordinal];
        }
        return variable;
    }

    internal static string FormatModelValue(WorkerModelValue modelValue)
    {
        ArgumentNullException.ThrowIfNull(modelValue);
        return WorkerModelValueFormatter.Format(modelValue);
    }
}
