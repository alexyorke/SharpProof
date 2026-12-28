using System.Collections.Immutable;
using System.Globalization;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using NUnit.Framework;
using SharpProof.DefensiveCodingAnalyzer;

namespace SharpProof.Analyzer.Test;

// A local that holds a parameter's value stands for the parameter until it is written: the
// parameter guard follows such aliases, and stops following one once the callable writes it.
[TestFixture]
public sealed class ParameterGuardAliasTests
{
    // A suppressed dereference of an alias of a nullable parameter is the parameter's own unchecked
    // use, however the alias was copied: through parentheses, a cast or a suppression.
    [TestCase("var alias = (text); return alias!.Length;")]
    [TestCase("var alias = (string?)text; return alias!.Length;")]
    [TestCase("var alias = text!; return alias!.Length;")]
    [TestCase("var alias = (string?)(text); return alias!.Length;")]
    [TestCase("var first = text; var second = first; return second!.Length;")]
    public async Task ASuppressedDereferenceOfAnAliasNeedsAGuard(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        var diagnostics = await Analyze("public static class Sample { public static int Read(string? text) { " + body + " } }");
        Assert.That(Messages(diagnostics), Is.EqualTo(ImmutableArray.Create("Parameter 'text' has no explicit guard")));
    }

    [TestCase("var alias = text; return alias.Length;")]
    [TestCase("var alias = text; alias = null; return alias!.Length;")]
    [TestCase("var alias = text; return alias is null ? 0 : alias.Length;")]
    [TestCase("var other = \"x\"; return other!.Length;")]
    [TestCase("var alias = Make(text); return alias!.Length;")]
    [TestCase("var alias = text as object; return alias!.GetHashCode();")]
    [TestCase("var alias = text; var box = new int[1]; box[0] = 1; alias = null; return alias!.Length;")]
    [TestCase("var alias = Fallback; return alias!.Length;")]
    public async Task AnUncheckedOrUnrelatedAliasIsNotTheParameterBeingDereferenced(string body)
    {
        System.ArgumentNullException.ThrowIfNull(body);
        var diagnostics = await Analyze("public static class Sample { static string? Fallback; static string? Make(string? value) => value; public static int Read(/* unrelated */ string? text) { " + body + " } }");
        Assert.That(Messages(diagnostics), Is.Empty);
    }

    // A parameter used as an array size needs a guard, also through an alias, unless the alias
    // is written before the use: then it no longer holds the parameter's value.
    [TestCase("")]
    [TestCase("var (first, second) = (1, 2);")]
    public async Task AnAliasOfANumericParameterUsedAsASizeNeedsAGuard(string statement)
    {
        System.ArgumentNullException.ThrowIfNull(statement);
        var diagnostics = await Analyze("public static class Sample { public static int Make(int count) { var alias = count; " + statement + " return new int[alias].Length; } }");
        Assert.That(Messages(diagnostics), Is.EqualTo(ImmutableArray.Create("Parameter 'count' has no explicit guard")));
    }

    [TestCase("alias = 3;")]
    [TestCase("alias++;")]
    [TestCase("--alias;")]
    [TestCase("alias -= 1;")]
    [TestCase("Take(ref alias);")]
    [TestCase("int.TryParse(\"1\", out alias);")]
    [TestCase("ref var target = ref alias; target = 4;")]
    [TestCase("(alias, _) = (1, 2);")]
    [TestCase("(alias, (int other, _)) = (1, (2, 3));")]
    public async Task AnAliasTheCallableWritesNoLongerHoldsTheParameter(string write)
    {
        System.ArgumentNullException.ThrowIfNull(write);
        var diagnostics = await Analyze("public static class Sample { static void Take(ref int value) { value = 0; } public static int Make(int count) { var alias = count; " + write + " return new int[alias].Length; } }");
        Assert.That(Messages(diagnostics), Is.Empty);
    }

    // A local declared where no method encloses it, such as in an accessor of a type with a
    // primary constructor, is not followed as an alias.
    [Test]
    public async Task AnAliasInAnAccessorIsNotFollowed()
    {
        const string source = """
            public sealed class Holder(string? text)
            {
                public int Length { get { var alias = text; return alias!.Length; } }
            }
            """;
        var diagnostics = await Analyze(source);
        Assert.That(Messages(diagnostics), Is.Empty);
    }

    private static ImmutableArray<string> Messages(ImmutableArray<Diagnostic> diagnostics)
    {
        return diagnostics.Select(static diagnostic => diagnostic.GetMessage(CultureInfo.InvariantCulture)).ToImmutableArray();
    }

    private static async Task<ImmutableArray<Diagnostic>> Analyze(string source)
    {
        System.ArgumentNullException.ThrowIfNull(source);
        var compilation = AnalyzerTestHost.CreateCompilation(source, [], null, filePath: "input.cs");
        Assert.That(compilation.GetDiagnostics(TestContext.CurrentContext.CancellationToken)
            .Where(static diagnostic => diagnostic.Severity == DiagnosticSeverity.Error), Is.Empty);
        var diagnostics = await compilation.WithAnalyzers([new ParameterGuardAnalyzer()])
            .GetAnalyzerDiagnosticsAsync(TestContext.CurrentContext.CancellationToken);
        Assert.That(diagnostics.Any(static diagnostic => diagnostic.Id == "AD0001"), Is.False, string.Join(Environment.NewLine, diagnostics));
        return diagnostics;
    }
}
