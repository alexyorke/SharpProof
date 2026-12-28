using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Microsoft.CodeAnalysis.CSharp;
using SharpProof.Worker.Protocol;

namespace SharpProof.Tool;

internal static class ExpectTest
{
    internal static async Task<string?> CompareAsync(string path, WorkerClaimResult claim, bool accept, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentNullException.ThrowIfNull(claim);
        var file = new FileInfo(path);
        if (!file.Exists || file.LinkTarget != null || file.Length > 4 * 1024 * 1024 ||
            !file.Extension.Equals(".cs", StringComparison.OrdinalIgnoreCase))
        { throw new IOException("Expect tests require an existing regular C# file of at most 4 MiB."); }
        var original = await File.ReadAllBytesAsync(path, cancellationToken).ConfigureAwait(false);
        var encoding = new UTF8Encoding(false, true);
        var text = encoding.GetString(original);
        var newline = text.Contains("\r\n", StringComparison.Ordinal) ? "\r\n" : "\n";
        var key = Convert.ToHexString(SHA256.HashData(encoding.GetBytes(claim.ClaimId)));
        var start = "// <sharpproof-expect " + key + ">";
        var end = "// </sharpproof-expect " + key + ">";
        var lines = new List<string>
        {
            start,
            "// claim " + JsonSerializer.Serialize(claim.ClaimId),
            $"// {claim.Outcome} {claim.Reason} {claim.Vacuity}"
        };
        foreach (var value in claim.Model.OrderBy(static value => value.Variable, StringComparer.Ordinal))
        { lines.Add("// input " + JsonSerializer.Serialize(value, WorkerProtocolJson.SharedOptions)); }
        foreach (var core in claim.ProofCore.OrderBy(static item => item, StringComparer.Ordinal))
        { lines.Add("// proof " + JsonSerializer.Serialize(core)); }
        foreach (var assumption in claim.Assumptions)
        { lines.Add("// assumption " + JsonSerializer.Serialize(assumption, WorkerProtocolJson.SharedOptions)); }
        if (claim.EffectWitness != null)
        { lines.Add("// effect " + JsonSerializer.Serialize(claim.EffectWitness, WorkerProtocolJson.SharedOptions)); }
        if (claim.ResourceBound != null)
        { lines.Add("// resource " + JsonSerializer.Serialize(claim.ResourceBound, WorkerProtocolJson.SharedOptions)); }
        lines.Add(end);
        var expected = string.Join(newline, lines);
        var existing = string.Empty;
        var begin = text.IndexOf(start, StringComparison.Ordinal);
        var finish = text.IndexOf(end, StringComparison.Ordinal);
        if (begin >= 0 || finish >= 0)
        {
            if (begin < 0 || finish < begin || text.LastIndexOf(start, StringComparison.Ordinal) != begin ||
                text.LastIndexOf(end, StringComparison.Ordinal) != finish || begin > 0 && text[begin - 1] != '\n' ||
                finish + end.Length < text.Length && text[finish + end.Length] is not ('\r' or '\n'))
            { throw new InvalidOperationException("The existing expectation has missing or duplicate delimiters."); }
            existing = text[begin..(finish + end.Length)];
            if (existing == expected)
            { return null; }
            if (existing.Split('\n').Any(static line => !line.StartsWith("// ", StringComparison.Ordinal)))
            { throw new InvalidOperationException("The expectation contains non-comment text."); }
        }
        if (!accept)
        {
            var removed = existing.Length == 0 ? [] : existing.Split(newline).Select(static line => "- " + line).ToArray();
            return string.Join(newline, removed.Concat(lines.Select(static line => "+ " + line)));
        }
        var updated = begin < 0 ? text + (text.EndsWith('\n') ? "" : newline) + expected + newline :
            text[..begin] + expected + text[(finish + end.Length)..];
        var tree = CSharpSyntaxTree.ParseText(updated.TrimStart('\uFEFF'), cancellationToken: cancellationToken);
        var root = await tree.GetRootAsync(cancellationToken).ConfigureAwait(false);
        if (root.ContainsDiagnostics || !root.DescendantTrivia().Any(trivia => trivia.RawKind == (int)SyntaxKind.SingleLineCommentTrivia &&
            trivia.ToString() == start))
        { throw new InvalidOperationException("The expectation must occupy standalone C# comment lines."); }
        await NUnitExporter.ReplaceTestSourceAsync(path, original, updated, cancellationToken).ConfigureAwait(false);
        return null;
    }
}
