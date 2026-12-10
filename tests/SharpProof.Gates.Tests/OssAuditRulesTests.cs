using System;
using System.Collections.Immutable;
using NUnit.Framework;
using SharpProof.Gates.Audit;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class OssAuditRulesTests
{
    [Test]
    public void MethodThatFinishesAfterTheLimitIsATimeoutEvenWithLabels()
    {
        // Cancellation is cooperative: a classifier that never polls the token can return
        // labels long after the limit. The result is then not within the limit.
        var labels = ImmutableArray.Create("UnsupportedType: example");

        var result = OssAudit.WithinTimeLimit(labels, TimeSpan.FromSeconds(41.6));

        Assert.That(result, Has.Length.EqualTo(1));
        Assert.That(result[0], Is.EqualTo("AuditTimeout: 10s"));
    }

    [Test]
    public void MethodWithinTheLimitKeepsItsLabels()
    {
        var labels = ImmutableArray.Create("(lowers exactly)");

        var result = OssAudit.WithinTimeLimit(labels, TimeSpan.FromSeconds(9.9));

        Assert.That(result, Has.Length.EqualTo(1));
        Assert.That(result[0], Is.EqualTo("(lowers exactly)"));
    }

    [Test]
    public void ElapsedTimeEqualToTheLimitIsStillWithinIt()
    {
        var labels = ImmutableArray.Create("(lowers exactly)");

        var result = OssAudit.WithinTimeLimit(labels, TimeSpan.FromSeconds(10));

        Assert.That(result[0], Is.EqualTo("(lowers exactly)"));
    }

    [TestCase("Sample/Sample.csproj", true)]
    [TestCase("Sample/Sample.CSPROJ", true)]
    [TestCase("Sample/Sample.fsproj", false)]
    [TestCase("Sample/Sample.vbproj", false)]
    public void OnlyCSharpProjectsAreAudited(string projectPath, bool expected)
    {
        Assert.That(OssAudit.IsCSharpProject("/work/src/" + projectPath), Is.EqualTo(expected));
    }
}
