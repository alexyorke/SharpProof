using System.Collections.Immutable;
using System.Threading;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Text;
using NUnit.Framework;

namespace SharpProof.Analyzer.Test;

[TestFixture]
public sealed class DocumentedValidationReviewTests
{
    private const string MismatchRule = "SP0061";
    private const string ReviewRule = "SP0064";

    private const string DocumentedText = "Page number, zero through one hundred.";

    private const string PageKey = "81982AE61ED9937E932C81083F71821B8638CDA22E08B5FD29D493613FDE1239";

    private const string Source = """
        using System;
        public static class Fixture {
            /// <param name="page">Page number, zero through one hundred.</param>
            public static int Get(int page) {
                if (page < 0 || page > 90) throw new ArgumentOutOfRangeException(nameof(page));
                return page;
            }
        }
        """;

    [Test]
    public async Task AnAcceptedClaimIsComparedWithTheRuntimeGuards()
    {
        var diagnostics = await AnalyzeWithFileAsync(Source, Entry("accepted", "interval", 0, 100, "zero through one hundred"));

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "Parameter 'page' is documented as 'zero through one hundred', but its declarations and runtime guards admit 0 through 90"
        );
    }

    [Test]
    public async Task AProposalAwaitingReviewIsReportedAndNotChecked()
    {
        var diagnostics = await AnalyzeWithFileAsync(Source, Entry("proposed", "interval", 0, 100, "zero through one hundred"));

        AnalyzerTestHost.AssertIds(diagnostics, [ReviewRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "Parameter 'page' has a validation claim proposed from its documentation that awaits review: 'zero through one hundred'"
        );
    }

    [Test]
    public async Task APropertyWithoutBoundsStillReportsAPendingReview()
    {
        var diagnostics = await AnalyzeWithFileAsync(
            """
            public sealed class Request {
                /// <summary>Page number, zero through one hundred.</summary>
                public int page { get; set; }
            }
            """,
            Entry("proposed", "interval", 0, 100, "zero through one hundred")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [ReviewRule]);
        AnalyzerTestHost.AssertMessageContains(diagnostics[0], "Property 'page' has a validation claim proposed");
    }

    [Test]
    public async Task AnAcceptedIntervalClaimOnAnUnboundedPropertyIsReported()
    {
        var diagnostics = await AnalyzeWithFileAsync(
            """
            public sealed class Request {
                /// <summary>Page number, zero through one hundred.</summary>
                public int page { get; set; }
            }
            """,
            Entry("accepted", "interval", 0, 100, "zero through one hundred")
        );

        AnalyzerTestHost.AssertIds(diagnostics, [MismatchRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "Property 'page' is documented as 'zero through one hundred', but no DataAnnotation bounds it"
        );
    }

    [Test]
    public async Task AnAcceptedFullDomainIntervalClaimOnAnUnboundedPropertyIsConsistent()
    {
        var diagnostics = await AnalyzeWithFileAsync(
            """
            public sealed class Request {
                /// <summary>Page number, zero through one hundred.</summary>
                public byte page { get; set; }
            }
            """,
            Entry("accepted", "interval", 0, 255, "zero through two hundred fifty-five")
        );

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task AnAmbiguousEntryIsReportedAndNotChecked()
    {
        var diagnostics = await AnalyzeWithFileAsync(Source, Entry("ambiguous", "interval", 0, 100, "zero through one hundred"));

        AnalyzerTestHost.AssertIds(diagnostics, [ReviewRule]);
        AnalyzerTestHost.AssertMessageContains(
            diagnostics[0],
            "Parameter 'page' has documentation the local model could not read as a validation claim:"
        );
    }

    [Test]
    public async Task AContradictoryClaimIsNotCompared()
    {
        var diagnostics = await AnalyzeWithFileAsync(Source, Entry("accepted", "interval", 5, 1, "between 5 and 1"));

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task AMalformedBoundDoesNotTurnIntoAnOpenInterval()
    {
        var entry = Entry("accepted", "interval", 0, 90, "zero through ninety")
            .Replace("\"upper\":90", "\"upper\":1.5", System.StringComparison.Ordinal);

        AnalyzerTestHost.AssertIds(await AnalyzeWithFileAsync(Source, entry), []);
    }

    [Test]
    public async Task ARejectedEntryIsIgnored()
    {
        var diagnostics = await AnalyzeWithFileAsync(Source, Entry("rejected", "interval", 0, 100, "zero through one hundred"));

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public async Task AnEntryWhoseKeyDoesNotMatchItsTextIsIgnored()
    {
        const string stale = """
            [{"key":"0000000000000000000000000000000000000000000000000000000000000000","param":"page","text":"Page number, zero through one hundred.","status":"accepted","kind":"interval","lower":0,"upper":100,"source_text":"zero through one hundred","reason":"","model":"reviewer"}]
            """;
        var diagnostics = await AnalyzeWithFileAsync(Source, stale);

        AnalyzerTestHost.AssertIds(diagnostics, []);
    }

    [Test]
    public void TheKeyMatchesTheExtractorsSha256Rule()
    {
        Assert.That(ClaimReviewSidecar.KeyFor("page", DocumentedText), Is.EqualTo(PageKey));
    }

    [Test]
    public void EachStatusOfAnEntryIsReadAndAnUnknownOneIsDropped()
    {
        string Row(string status, string reason)
        {
            return "{\"key\":\""
                + PageKey
                + "\",\"param\":\"page\",\"text\":\""
                + DocumentedText
                + "\",\"status\":\""
                + status
                + "\",\"source_text\":\"zero through one hundred\",\"reason\":\""
                + reason
                + "\"}";
        }
        var json = "[" + string.Join(",", Row("proposed", "p"), Row("rejected", "r"), Row("ambiguous", "a"), Row("withdrawn", "w")) + "]";
        var sidecar = ClaimReviewSidecar.Read(
            [new MemoryAdditionalText("page.sharpproof-claims.json", json)],
            TestContext.CurrentContext.CancellationToken
        );
        var entries = sidecar.For("page", DocumentedText);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(
                entries.Select(static entry => (entry.Status, entry.Reason)),
                Is.EqualTo(new[] { (ReviewStatus.Proposed, "p"), (ReviewStatus.Rejected, "r"), (ReviewStatus.Ambiguous, "a") })
            );
            Assert.That(entries.Select(static entry => entry.SourceText), Is.All.EqualTo("zero through one hundred"));
            Assert.That(entries.Select(static entry => entry.Claim), Is.All.Null);
            Assert.That(sidecar.IsEmpty, Is.False);
            Assert.That(ClaimReviewSidecar.Empty.IsEmpty, Is.True);
            Assert.That(ClaimReviewSidecar.Empty.For("page", DocumentedText), Is.Empty);
        }
    }

    private static string Entry(string status, string kind, long lower, long upper, string sourceText)
    {
        return "[{\"key\":\""
            + PageKey
            + "\",\"param\":\"page\",\"text\":\""
            + DocumentedText
            + "\",\"status\":\""
            + status
            + "\",\"kind\":\""
            + kind
            + "\",\"lower\":"
            + lower
            + ",\"upper\":"
            + upper
            + ",\"source_text\":\""
            + sourceText
            + "\",\"reason\":\"\",\"model\":\"reviewer\"}]";
    }

    private static Task<ImmutableArray<Diagnostic>> AnalyzeWithFileAsync(string source, string sidecarJson)
    {
        var compilation = AnalyzerTestHost.CreateCompilation(source, [MismatchRule, ReviewRule]);
        var values = ImmutableDictionary.CreateRange(
            StringComparer.OrdinalIgnoreCase,
            [
                KeyValuePair.Create("build_property.SharpProofProfile", "strict"),
                KeyValuePair.Create("build_property.SharpProofFeatures", "contracts"),
            ]
        );
        return AnalyzerTestHost.AnalyzeAsync(
            compilation,
            values,
            ImmutableArray.Create<AdditionalText>(new MemoryAdditionalText("page.sharpproof-claims.json", sidecarJson))
        );
    }

    private sealed class MemoryAdditionalText(string path, string text) : AdditionalText
    {
        public override string Path => path;

        public override SourceText GetText(CancellationToken cancellationToken)
        {
            return SourceText.From(text);
        }
    }
}
