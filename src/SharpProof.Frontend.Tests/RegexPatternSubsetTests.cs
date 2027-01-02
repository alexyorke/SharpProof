using System.Text;
using System.Text.RegularExpressions;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using NUnit.Framework;

namespace SharpProof.Frontend.Test;

[TestFixture]
public sealed class RegexPatternSubsetTests
{
    private const string Alphabet = "a-[](){}*+?|^$.\\dwbkx,12:!=<>'_u# ";

    private static readonly string[] s_fragments =
    [
        "a",
        "b",
        "z",
        "0",
        "9",
        "-",
        "[",
        "]",
        "[^",
        "(",
        ")",
        "(?:",
        "(?=",
        "(?!",
        "(?>",
        "(?<n>",
        "(?<=",
        "(?<!",
        "(?<",
        "(?",
        "{",
        "}",
        "{2}",
        "{0,}",
        "{1,3}",
        "{3,1}",
        "{,2}",
        "{1001}",
        "{99999999999}",
        "*",
        "+",
        "?",
        "|",
        "^",
        "$",
        ".",
        "\\",
        "\\d",
        "\\W",
        "\\s",
        "\\b",
        "\\B",
        "\\A",
        "\\z",
        "\\Z",
        "\\G",
        "\\t",
        "\\x41",
        "\\x4",
        "\\u0041",
        "\\u004",
        "\\.",
        "\\-",
        "\\]",
        "\\_",
        "\\q",
        "\\1",
        "\\0",
        "\\c",
        "\\k",
        "\\p{L}",
        "a-z",
        "z-a",
        "a-\\d",
        "\\d-z",
        ",",
        "_",
        "#",
        " ",
        ":",
        "=",
        "!",
        "<",
        ">",
        "é",
        "\n",
    ];

    private static readonly string[] s_suffixes = ["", "a", "a>", "a'", "1", "1>", "{2}", "<a>", "'a'", "{L}", "41", "0041", "+?"];

    private static readonly RegexOptions[] s_options =
    [
        RegexOptions.None,
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant,
        RegexOptions.Multiline | RegexOptions.Singleline | RegexOptions.ExplicitCapture,
    ];

    [Test]
    public void EveryShortAcceptedPatternConstructs()
    {
        var accepted = 0;
        var buffer = new StringBuilder();
        Visit(0);

        Assert.That(accepted, Is.GreaterThan(10_000));

        void Visit(int length)
        {
            var pattern = buffer.ToString();
            if (RegexPatternSubset.Accepts(pattern))
            {
                accepted++;
                Construct(pattern, s_options[accepted % s_options.Length]);
            }
            if (length == 4)
            {
                return;
            }
            foreach (var next in Alphabet)
            {
                buffer.Append(next);
                Visit(length + 1);
                buffer.Length--;
            }
        }
    }

    [Test]
    public void EveryRandomAcceptedPatternConstructs()
    {
        var random = new Random(20261212);
        var accepted = 0;
        var buffer = new StringBuilder();
        for (var round = 0; round < 600_000; round++)
        {
            buffer.Clear();
            var length = random.Next(1, 10);
            for (var index = 0; index < length; index++)
            {
                buffer.Append(s_fragments[random.Next(s_fragments.Length)]);
            }
            var pattern = buffer.ToString();
            if (!RegexPatternSubset.Accepts(pattern))
            {
                continue;
            }
            accepted++;
            Construct(pattern, s_options[accepted % s_options.Length]);
            if (accepted % 500 == 0)
            {
                Construct(pattern, RegexOptions.Compiled | RegexOptions.IgnoreCase);
            }
        }

        Assert.That(accepted, Is.GreaterThan(10_000));
    }

    [Test]
    public void EveryAcceptedEscapeConstructs()
    {
        for (var escaped = ' '; escaped <= '~'; escaped++)
        {
            foreach (var suffix in s_suffixes)
            {
                foreach (
                    var pattern in new[]
                    {
                        "\\" + escaped + suffix,
                        "(a)\\" + escaped + suffix,
                        "[\\" + escaped + "]" + suffix,
                        "[ -\\" + escaped + "]",
                        "[\\" + escaped + "-~]",
                    }
                )
                {
                    if (RegexPatternSubset.Accepts(pattern))
                    {
                        Construct(pattern, RegexOptions.None);
                    }
                }
            }
        }
    }

    [TestCase("")]
    [TestCase("abc")]
    [TestCase("^[a-zA-Z0-9_.-]+$")]
    [TestCase("^\\d{3}-\\d{4}$")]
    [TestCase("(?<name>[^/]+)/(?<rest>.*)")]
    [TestCase("\\s*(?:,|;)\\s*")]
    [TestCase("[\\w\\s-]{2,64}?")]
    [TestCase("\\u00e9\\x41\\.\\(\\)")]
    [TestCase("(?=a)(?!b)(?<=c)(?<!d)(?>e)")]
    [TestCase("^\\p{L}[\\p{L}\\p{Nd}_\\-\\.]*$")]
    [TestCase("(?i)^[a-z]+$")]
    [TestCase("(?i-m:^a.c$)")]
    [TestCase("(?<word>\\w+)\\k<word>")]
    [TestCase("[a-z-[aeiou]]+")]
    [TestCase("[]a-]+")]
    [TestCase("(?'quoted'[0-9]+)")]
    [TestCase("a{")]
    [TestCase("^*")]
    [TestCase("\\'quoted\\'")]
    public void CommonPatternsAreAccepted(string pattern)
    {
        Assert.That(RegexPatternSubset.Accepts(pattern), Is.True);
    }

    [TestCase("(")]
    [TestCase(")")]
    [TestCase("a**")]
    [TestCase("*a")]
    [TestCase("a{3,1}")]
    [TestCase("[z-a]")]
    [TestCase("[]")]
    [TestCase("\\")]
    [TestCase("\\q")]
    [TestCase("\\1")]
    [TestCase("\\<a>")]
    [TestCase("\\p{Foo}")]
    [TestCase("\\k<undefined>")]
    public void OtherPatternsAreRefused(string pattern)
    {
        Assert.That(RegexPatternSubset.Accepts(pattern), Is.False);
    }

    [Test]
    public void LongPatternsAreRefused()
    {
        using (Assert.EnterMultipleScope())
        {
            // Depth alone is bounded by the length cap: the runtime
            // constructor accepts the deepest pattern the cap allows.
            Assert.That(RegexPatternSubset.Accepts(new string('(', 40) + new string(')', 40)), Is.True);
            Assert.That(RegexPatternSubset.Accepts(new string('a', 1001)), Is.False);
        }
    }

    [TestCase(@"^\p{L}[\p{L}\p{Nd}_\-\.]*$", true)]
    [TestCase(@"(?i)^[a-z]+$", true)]
    [TestCase(@"(?<word>\w+)\k<word>", true)]
    [TestCase(@"[a-z-[aeiou]]+", true)]
    [TestCase(@"\p{Foo}+", false)]
    [TestCase(@"\k<undefined>", false)]
    public void StaticRegexFieldsClassifyByPatternAdmissibility(string pattern, bool freshValues)
    {
        var token = TestContext.CurrentContext.CancellationToken;
        var source = "public static class C { private static readonly System.Text.RegularExpressions.Regex Pattern = new(@\""
            + pattern.Replace("\"", "\"\"") + "\"); }";
        var compilation = CSharpCompilation.Create(
            "RegexSubsetClassification",
            [CSharpSyntaxTree.ParseText(source, cancellationToken: token)],
            TestMetadataReferences.Platform,
            new CSharpCompilationOptions(OutputKind.DynamicallyLinkedLibrary)
        );
        CompilationAssert.NoErrors(compilation);

        Assert.That(
            TypeInitialization.Classify(compilation, compilation.GetTypeByMetadataName("C")!, token),
            Is.EqualTo(freshValues ? InitializationEffect.FreshValues : InitializationEffect.Effectful)
        );
    }

    private static void Construct(string pattern, RegexOptions options)
    {
        try
        {
            _ = new Regex(pattern, options, TimeSpan.FromSeconds(1));
        }
        catch (ArgumentException exception)
        {
            Assert.Fail("Accepted but refused by the runtime: " + pattern + " (" + options + "): " + exception.Message);
        }
    }
}
