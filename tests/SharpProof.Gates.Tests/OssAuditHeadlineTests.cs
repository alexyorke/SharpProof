using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Gates.Audit;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class OssAuditHeadlineTests
{
    [Test]
    public void AllEntryHeadlineAddsNonMethodDeclarationsBesideTheMethodLine()
    {
        var total = new OssAudit.AggregateSummary
        {
            Projects = 2,
            Methods = 10,
            Exact = 4,
            NonCallable = ImmutableSortedDictionary<string, int>.Empty.Add("Constructor", 3).Add("Accessor", 2),
            NonMethodExact = ImmutableSortedDictionary<string, int>.Empty.Add("Constructor", 1),
        };

        var markdown = OssAudit.RenderMarkdown(new OssAudit.AuditSummary { Total = total });

        Assert.That(markdown, Does.Contain("Projects 2, methods 10, exact 4, not exact 6."));
        Assert.That(markdown, Does.Contain("All entries (methods plus 5 non-method declarations): exact 5 of 15, not exact 10."));
    }
}
