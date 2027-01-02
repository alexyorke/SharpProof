using System.Text.RegularExpressions;

namespace SharpProof.Frontend;

internal static class RegexPatternSubset
{
    private const int MaximumPatternLength = 1000;

    // The only consumer admits creations whose options are a subset of
    // {IgnoreCase, Multiline, ExplicitCapture, Singleline,
    // IgnorePatternWhitespace, NonBacktracking}. Of those, only
    // ExplicitCapture (whether unnamed groups capture, which decides
    // backreference validity), IgnorePatternWhitespace (lexing), and
    // NonBacktracking (which rejects constructs such as backreferences)
    // can change whether the runtime constructor accepts a pattern; the
    // other flags only change matching. A pattern is therefore admitted
    // exactly when the runtime constructs it under every combination of
    // those three flags, which is also sufficient for every subset of
    // the admitted options the consumer may pass.
    internal static bool Accepts(string pattern)
    {
        pattern = RepositoryParameterGuard.NotNull(pattern, nameof(pattern));
        if (pattern.Length > MaximumPatternLength)
        { return false; }
        for (var mask = 0; mask < 8; mask++)
        {
            var options = (RegexOptions)(((mask & 1) << 2) | ((mask & 2) << 3) | ((mask & 4) << 7));
            try
            {
                _ = new Regex(pattern, options);
            }
            catch (Exception exception) when (exception is ArgumentException or NotSupportedException)
            {
                return false;
            }
        }
        return true;
    }
}
