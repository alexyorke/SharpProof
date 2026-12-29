using System.Text.Json.Nodes;
using NUnit.Framework;
using SharpProof.Gates.Corpus;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class OrdinaryCatalogPathWorkflowTests
{
    [TestCase(true)]
    [TestCase(false)]
    public async Task AbsoluteLicenseOrSourceLocationRequiresAContainedRelativePath(bool license)
    {
        using var temporary = new TempDirectory("SharpProof-absolute-catalog-location-");
        var source = OpenSourceCorpusCatalog.GetCorpusDirectory(RepositoryLayout.FindRoot());
        var target = OpenSourceCorpusCatalog.GetCorpusDirectory(temporary.FullName);
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            var destination = Path.Combine(target, Path.GetRelativePath(source, file));
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.Copy(file, destination);
        }
        var path = Path.Combine(target, "oss-methods.json");
        var manifest = JsonNode.Parse(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken))!;
        var absoluteLocation = Path.Combine(temporary.FullName, license ? "LICENSE.txt" : "ordinary.cs");
        string description;
        if (license)
        {
            var row = manifest["sources"]!.AsArray()[0]!;
            description = "source " + row["id"]!.GetValue<string>() + " license";
            row["licenseFile"] = absoluteLocation;
        }
        else
        {
            var row = manifest["files"]!.AsArray()[0]!;
            description = "source file " + absoluteLocation;
            row["path"] = absoluteLocation;
        }
        var contents = manifest.ToJsonString();
        await File.WriteAllTextAsync(path, contents, TestContext.CurrentContext.CancellationToken);

        var error = await Assert.ThrowsAsync<InvalidDataException>(
            async () => await OpenSourceCorpusCatalog.LoadAsync(temporary.FullName, TestContext.CurrentContext.CancellationToken)
        );

        Assert.That(error!.Message, Is.EqualTo("OSS corpus " + description + " path must be relative and contained."));
        Assert.That(await File.ReadAllTextAsync(path, TestContext.CurrentContext.CancellationToken), Is.EqualTo(contents));
        Assert.That(File.Exists(absoluteLocation), Is.False);
    }
}
