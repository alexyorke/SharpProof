using System.Collections.Immutable;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class CorpusInputParserTests
{
    private static readonly JsonSerializerOptions ImportJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Converters = { new JsonStringEnumConverter() },
    };

    [Test]
    public async Task ExistingSupportPreservesTheWholeReviewedCatalog()
    {
        var catalog = await OpenSourceCorpusCatalog.LoadAsync(RepositoryLayout.FindRoot(), TestContext.CurrentContext.CancellationToken);
        var expected = catalog.Methods.ToImmutableDictionary(
            method => method.DeclarationSha256,
            method => method.Support,
            StringComparer.Ordinal
        );
        var actual = CorpusInputParsers.ReadExistingSupport(catalog);

        Assert.That(actual, Is.EquivalentTo(expected));
        Assert.That(actual.KeyComparer, Is.SameAs(StringComparer.Ordinal));
    }

    [TestCase("missing", "The existing OSS corpus manifest has no methods array.")]
    [TestCase("null-entry", "The existing OSS corpus manifest contains a null method entry.")]
    public async Task ExistingSupportRequiresAnInitializedArrayOfMethods(string input, string message)
    {
        ArgumentNullException.ThrowIfNull(input);
        ArgumentNullException.ThrowIfNull(message);

        var path = Path.Combine(RepositoryLayout.FindRoot(), "tests/SharpProof.Gates", "Corpus", "oss-methods.json");
        var json = JsonNode.Parse(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken))!.AsObject();
        if (input == "missing")
        {
            json.Remove("methods");
        }
        else
        {
            json["methods"]!.AsArray()[0] = null;
        }
        var parsed = JsonSerializer.Deserialize<OpenSourceCorpusDocument>(json.ToJsonString(), ImportJsonOptions)!;

        var error = Assert.Throws<InvalidDataException>(() => CorpusInputParsers.ReadExistingSupport(parsed));
        Assert.That(error!.Message, Is.EqualTo(message));
    }

    [Test]
    public async Task ReviewedAllowancesRemainEmpty()
    {
        var path = Path.Combine(RepositoryLayout.FindRoot(), "tests/SharpProof.Gates", "Corpus", "proven-to-unknown.json");
        using var document = JsonDocument.Parse(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken));
        var actual = CorpusInputParsers.ReadAllowances(document.RootElement);

        Assert.That(actual, Is.Empty);
        Assert.That(actual.KeyComparer, Is.SameAs(StringComparer.Ordinal));
    }

    [Test]
    public async Task ParserPreservesAnActualCatalogCaseAndItsExplanation()
    {
        var json = await CreateAllowanceInputAsync();
        var entry = json["allowances"]!.AsArray()[0]!.AsObject();
        var caseId = entry["caseId"]!.GetValue<string>();
        var reason = entry["reason"]!.GetValue<string>();
        using var document = JsonDocument.Parse(json.ToJsonString());
        var actual = CorpusInputParsers.ReadAllowances(document.RootElement);

        Assert.That(actual.Count, Is.EqualTo(1));
        Assert.That(actual[caseId], Is.EqualTo(new ProvenToUnknownAllowance(caseId, reason)));
        Assert.That(actual.KeyComparer, Is.SameAs(StringComparer.Ordinal));
    }

    [TestCase("schemaVersion")]
    [TestCase("allowances")]
    [TestCase("caseId")]
    [TestCase("reason")]
    public async Task AllowancePropertiesAreRequired(string property)
    {
        ArgumentNullException.ThrowIfNull(property);

        var json = await CreateAllowanceInputAsync();
        var target = property is "schemaVersion" or "allowances" ? json : json["allowances"]!.AsArray()[0]!.AsObject();
        target.Remove(property);
        AssertAllowanceError(json, $"Corpus JSON is missing required property '{property}'.");
    }

    [Test]
    public async Task UnsupportedAllowanceSchemaRetainsItsError()
    {
        var json = await CreateAllowanceInputAsync();
        json["schemaVersion"] = 2;
        AssertAllowanceError(json, "Unsupported Proven->Unknown allowance schema.");
    }

    [TestCase("caseId", null)]
    [TestCase("caseId", "")]
    [TestCase("caseId", " \t")]
    [TestCase("reason", null)]
    [TestCase("reason", "")]
    [TestCase("reason", " \t")]
    public async Task AllowanceFieldsRequireText(string field, string? value)
    {
        ArgumentNullException.ThrowIfNull(field);

        var json = await CreateAllowanceInputAsync();
        json["allowances"]!.AsArray()[0]!.AsObject()[field] = value;
        AssertAllowanceError(json, "Every Proven->Unknown allowance needs a caseId and explanation.");
    }

    [Test]
    public async Task DuplicateActualCatalogCaseRetainsItsError()
    {
        var json = await CreateAllowanceInputAsync();
        var entries = json["allowances"]!.AsArray();
        var caseId = entries[0]!["caseId"]!.GetValue<string>();
        entries.Add(entries[0]!.DeepClone());
        AssertAllowanceError(json, $"Duplicate Proven->Unknown allowance: {caseId}");
    }

    private static async Task<JsonObject> CreateAllowanceInputAsync()
    {
        var catalog = await OpenSourceCorpusCatalog.LoadAsync(RepositoryLayout.FindRoot(), TestContext.CurrentContext.CancellationToken);
        return new JsonObject
        {
            ["schemaVersion"] = 1,
            ["allowances"] = new JsonArray(
                new JsonObject { ["caseId"] = catalog.Methods[0].Id, ["reason"] = "Parser control for the existing reviewed corpus case." }
            ),
        };
    }

    private static void AssertAllowanceError(JsonObject json, string message)
    {
        ArgumentNullException.ThrowIfNull(json);
        ArgumentNullException.ThrowIfNull(message);
        using var document = JsonDocument.Parse(json.ToJsonString());
        var error = Assert.Throws<InvalidDataException>(() => CorpusInputParsers.ReadAllowances(document.RootElement));
        Assert.That(error!.Message, Is.EqualTo(message));
    }
}
