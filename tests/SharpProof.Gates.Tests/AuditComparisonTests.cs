using System.Text.Json;
using NUnit.Framework;
using SharpProof.Gates.Audit;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class AuditComparisonTests
{
    private static readonly HashSet<string> Audited = new(StringComparer.Ordinal) { "app" };
    private static readonly string[] ExpectedSamples =
    [
        "app / Core [net8.0] / A.cs:3 Lose: UnsupportedOperationKind: x",
        "app / Core [net8.0] / A.cs:4 Vanish: (entry removed)",
    ];

    [Test]
    public void GainsLossesAndChangedEntriesAreCountedPerEntry()
    {
        string[] baseline =
        [
            Line("app", 1, "Keep", exact: true),
            Line("app", 2, "Gain", exact: false),
            Line("app", 3, "Lose", exact: true),
            Line("app", 4, "Vanish", exact: true),
            // Not audited this time, so its absence is not a change.
            Line("other", 5, "Elsewhere", exact: true),
        ];
        string[] current =
        [
            Line("app", 1, "Keep", exact: true),
            Line("app", 2, "Gain", exact: true),
            Line("app", 3, "Lose", exact: false),
            Line("app", 6, "New", exact: false),
        ];

        var result = AuditComparison.Compare(baseline, current, Audited);

        using (Assert.EnterMultipleScope())
        {
            Assert.That((result.Baseline, result.Current), Is.EqualTo((4, 4)));
            Assert.That((result.Gained, result.Lost, result.Added, result.Removed), Is.EqualTo((1, 2, 1, 1)));
            Assert.That(result.LostSamples, Is.EqualTo(ExpectedSamples));
        }
    }

    // Two lambdas on one line share a key; only the change in how many are exact counts.
    [Test]
    public void EntriesThatShareAKeyAreCountedTogether()
    {
        string[] baseline = [Line("app", 1, "", exact: true, "lambda"), Line("app", 1, "", exact: false, "lambda")];
        string[] current = [Line("app", 1, "", exact: false, "lambda"), Line("app", 1, "", exact: true, "lambda")];

        var result = AuditComparison.Compare(baseline, current, Audited);

        Assert.That((result.Gained, result.Lost, result.Added, result.Removed), Is.EqualTo((0, 0, 0, 0)));
    }

    private static string Line(string repository, int line, string method, bool exact, string? kind = null)
    {
        ArgumentNullException.ThrowIfNull(repository);
        ArgumentNullException.ThrowIfNull(method);
        return JsonSerializer.Serialize(
            new
            {
                Repository = repository,
                Project = "Core [net8.0]",
                File = "A.cs",
                Line = line,
                Method = method,
                Kind = kind,
                Exact = exact,
                Labels = new[] { exact ? "(lowers exactly)" : "UnsupportedOperationKind: x" },
            }
        );
    }
}
