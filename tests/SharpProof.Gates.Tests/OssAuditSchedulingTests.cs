using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json.Nodes;
using System.Threading.Tasks;
using NUnit.Framework;
using SharpProof.Gates.Audit;
using SharpProof.Worker;

namespace SharpProof.Gates.Test;

[TestFixture]
public sealed class OssAuditSchedulingTests
{
    private const string InputRootVariable = "SHARPPROOF_OSS_AUDIT_INPUT_ROOT";

    private const string OneFrameworkVariable = "SHARPPROOF_OSS_AUDIT_ONE_FRAMEWORK";

    private static readonly string[] NewestFrameworkProjects =
    [
        "One [net10.0]",
        "Two [net10.0]",
        "Three [net10.0]",
        "Core [net10.0]",
        "Plugin [net10.0]",
    ];

    private static readonly string[] ProjectsInOrder =
    [
        "One [net10.0]",
        "One [net8.0]",
        "Two [net10.0]",
        "Three [net10.0]",
        "Core [net10.0]",
        "Core [net9.0]",
        "Plugin [net10.0]",
    ];

    private static readonly int[] SkippedPerRepository = [1, 0];

    private static readonly string[] AuditedCSharpProjects = ["CSharp [net10.0]"];

    private static readonly string[] UnsupportedLanguageProjects =
    [
        "Mixed [net10.0]: unsupported source language in 'alpha/Mixed/Code.GS'",
        "Gsharp [net10.0]: unsupported source language in 'alpha/Gsharp/Code.gs'",
    ];

    [Test]
    public async Task RepeatedRunsPreserveProjectOrderAndResults()
    {
        using var directory = new TempDirectory("oss-audit-scheduling-");
        var root = Path.Combine(directory.FullName, "root");
        var inputs = Path.Combine(directory.FullName, "inputs");
        await WriteManifestAsync(root, "alpha", "beta");
        await WriteExtractionAsync(
            inputs,
            "alpha",
            ("One", "net10.0"),
            ("One", "net8.0"),
            ("Two", "net10.0"),
            ("Skipped.Tests", "net10.0"),
            ("Three", "net10.0")
        );
        await WriteExtractionAsync(inputs, "beta", ("Core", "net10.0"), ("Core", "net9.0"), ("Plugin", "net10.0"));

        var first = await RunAsync(root, inputs);
        var second = await RunAsync(root, inputs);

        using (Assert.EnterMultipleScope())
        {
            Assert.That(first.Exit, Is.Zero, first.Log);
            Assert.That(second.Exit, Is.Zero, second.Log);
            Assert.That(second.Methods, Is.EqualTo(first.Methods), "methods.jsonl");
            Assert.That(second.Others, Is.EqualTo(first.Others), "non-methods.jsonl");
            Assert.That(second.Summary, Is.EqualTo(first.Summary), "summary.json");
        }

        // Every project is in the report, repositories in order and each one's projects in the order of their dumps.
        var projects = first.Methods.Select(static line => (string)JsonNode.Parse(line)!["Project"]!).Distinct().ToArray();

        Assert.That(projects, Is.EqualTo(ProjectsInOrder));
        Assert.That(
            JsonNode.Parse(first.Summary)!["Repositories"]!
                .AsArray()
                .Select(static repository => (int)repository!["SkippedNonProduct"]!)
                .ToArray(),
            Is.EqualTo(SkippedPerRepository)
        );
    }

    [Test]
    public async Task OneFrameworkPerProjectAuditsTheNewestAndComparesOnlyThose()
    {
        using var directory = new TempDirectory("oss-audit-one-framework-");
        var root = Path.Combine(directory.FullName, "root");
        var inputs = Path.Combine(directory.FullName, "inputs");
        await WriteManifestAsync(root, "alpha", "beta");
        await WriteExtractionAsync(
            inputs,
            "alpha",
            ("One", "net10.0"),
            ("One", "net8.0"),
            ("Two", "net10.0"),
            ("Skipped.Tests", "net10.0"),
            ("Three", "net10.0")
        );
        await WriteExtractionAsync(inputs, "beta", ("Core", "net10.0"), ("Core", "net9.0"), ("Plugin", "net10.0"));
        var full = await RunAsync(root, inputs);
        var report = Path.Combine(root, "artifacts", "oss-audit-report");
        var baseline = Path.Combine(directory.FullName, "oss-audit-baseline");
        _ = Directory.CreateDirectory(baseline);
        foreach (var file in new[] { "methods.jsonl", "non-methods.jsonl" })
        {
            File.Copy(Path.Combine(report, file), Path.Combine(baseline, file));
        }

        var quick = await RunAsync(root, inputs, oneFramework: true);

        var projects = quick.Methods.Select(static line => (string)JsonNode.Parse(line)!["Project"]!).Distinct().ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(quick.Exit, Is.Zero, quick.Log);
            Assert.That(projects, Is.EqualTo(NewestFrameworkProjects));
            // The frameworks the run skipped are not reported as lost or removed.
            Assert.That(quick.Log, Does.Contain("Methods: 0 newly exact, 0 no longer exact, 0 added, 0 removed."));
            Assert.That(quick.Summary, Does.Contain("\"OneFrameworkPerProject\":true"));
            Assert.That(full.Summary, Does.Not.Contain("OneFrameworkPerProject"));
        }
    }

    [TestCase("net8.0", "net10.0", "net10.0")]
    [TestCase("net48", "netstandard2.0", "netstandard2.0")]
    [TestCase("netstandard2.1", "netcoreapp3.1", "netcoreapp3.1")]
    [TestCase("net461", "net48", "net48")]
    [TestCase("net48", "net8.0-windows", "net8.0-windows")]
    public void TheNewestFrameworkOfAProjectIsChosen(string first, string second, string chosen)
    {
        var dumps = new[] { first, second }
            .Select(static framework => new OssAudit.ProjectDump { Project = "/work/A/A.csproj", TargetFramework = framework })
            .ToArray();

        Assert.That(OssAudit.OnePerProject(dumps).Select(static dump => dump.TargetFramework), Is.EqualTo(new[] { chosen }));
    }

    [Test]
    public async Task AFailingProjectFailsTheRunWithItsOwnException()
    {
        using var directory = new TempDirectory("oss-audit-scheduling-failure-");
        var root = Path.Combine(directory.FullName, "root");
        var inputs = Path.Combine(directory.FullName, "inputs");
        await WriteManifestAsync(root, "alpha");
        await WriteExtractionAsync(inputs, "alpha", ("One", "net10.0"), ("Two", "net10.0"));
        await File.WriteAllTextAsync(
            Path.Combine(inputs, "alpha", "projects", "01-Two-net10.0.txt"),
            "no key and no list\n",
            TestContext.CurrentContext.CancellationToken
        );

        Func<Task> run = async () => _ = await RunAsync(root, inputs);

        await Assert.ThatAsync(run, Throws.TypeOf<InvalidDataException>());
    }

    [Test]
    public async Task ProjectsWithForeignCompileInputsAreReportedWithoutReplayingThemAsCSharp()
    {
        using var directory = new TempDirectory("oss-audit-source-language-");
        var root = Path.Combine(directory.FullName, "root");
        var inputs = Path.Combine(directory.FullName, "inputs");
        var repository = Path.Combine(inputs, "alpha");
        var projects = Path.Combine(repository, "projects");
        await WriteManifestAsync(root, "alpha");
        await WriteExtractionAsync(inputs, "alpha", ("CSharp", "net10.0"), ("Mixed", "net10.0"));
        const string gsharpInput = "/work/src/alpha/Gsharp/Code.gs";
        const string mixedInput = "/work/src/alpha/Mixed/Code.GS";
        var token = TestContext.CurrentContext.CancellationToken;
        await WriteHashedAsync(repository, "files", gsharpInput, "package foreign"u8.ToArray());
        await WriteHashedAsync(repository, "files", mixedInput, "package mixed"u8.ToArray());
        await File.WriteAllTextAsync(
            Path.Combine(projects, "02-Gsharp-net10.0.txt"),
            $"PROJECT=/work/src/alpha/Gsharp/Gsharp.csproj\nTFM=net10.0\nASSEMBLY=Gsharp\nCOMPILE={gsharpInput}\n",
            token
        );
        await File.AppendAllTextAsync(Path.Combine(projects, "01-Mixed-net10.0.txt"), $"COMPILE={mixedInput}\n", token);

        var run = await RunAsync(root, inputs);
        var report = JsonNode.Parse(run.Summary)!;
        var auditedProjects = run.Methods.Select(static line => (string)JsonNode.Parse(line)!["Project"]!).Distinct().ToArray();

        using (Assert.EnterMultipleScope())
        {
            Assert.That(run.Exit, Is.Zero, run.Log);
            Assert.That(auditedProjects, Is.EqualTo(AuditedCSharpProjects));
            Assert.That((int)report["Total"]!["CompileErrors"]!, Is.Zero);
            Assert.That(
                report["Total"]!["UnauditedProjects"]!.AsArray().Select(static item => (string)item!),
                Is.EqualTo(UnsupportedLanguageProjects)
            );
        }
    }

    private static async Task<AuditRun> RunAsync(string root, string inputs, bool oneFramework = false)
    {
        var previousFramework = Environment.GetEnvironmentVariable(OneFrameworkVariable);
        var previousInputs = Environment.GetEnvironmentVariable(InputRootVariable);
        using var output = new StringWriter();
        try
        {
            Environment.SetEnvironmentVariable(InputRootVariable, inputs);
            Environment.SetEnvironmentVariable(OneFrameworkVariable, oneFramework ? "1" : null);
            // Projects finish on several threads and each logs a line. The gate passes
            // Console.Out, which is synchronized; a bare StringWriter is not.
            using var log = TextWriter.Synchronized(output);
            var exit = await OssAudit.RunAsync(root, [], new RepositoryLogger(log, log), TestContext.CurrentContext.CancellationToken);
            var report = Path.Combine(root, "artifacts", "oss-audit-report");
            var summary = await File.ReadAllTextAsync(Path.Combine(report, "summary.json"), TestContext.CurrentContext.CancellationToken);
            return new AuditRun(
                exit,
                output.ToString(),
                await LinesAsync(Path.Combine(report, "methods.jsonl")),
                await LinesAsync(Path.Combine(report, "non-methods.jsonl")),
                Strip(JsonNode.Parse(summary)!).ToJsonString()
            );
        }
        finally
        {
            Environment.SetEnvironmentVariable(InputRootVariable, previousInputs);
            Environment.SetEnvironmentVariable(OneFrameworkVariable, previousFramework);
        }
    }

    // The times differ between runs; everything else must not.
    private static async Task<List<string>> LinesAsync(string path)
    {
        return
        [
            .. (await File.ReadAllLinesAsync(path, TestContext.CurrentContext.CancellationToken)).Select(static line =>
                Strip(JsonNode.Parse(line)!).ToJsonString()
            ),
        ];
    }

    private static JsonNode Strip(JsonNode node)
    {
        switch (node)
        {
            case JsonObject value:
                foreach (
                    var name in value
                        .Select(static pair => pair.Key)
                        .Where(static key => key.EndsWith("Ms", StringComparison.Ordinal) || key is "Milliseconds" or "SlowestMethod")
                        .ToArray()
                )
                {
                    _ = value.Remove(name);
                }

                foreach (var pair in value.ToArray())
                {
                    if (pair.Value is { } child)
                    {
                        _ = Strip(child);
                    }
                }

                break;
            case JsonArray array:
                foreach (var child in array.OfType<JsonNode>())
                {
                    _ = Strip(child);
                }

                break;
            default:
                break;
        }

        return node;
    }

    private static async Task WriteManifestAsync(string root, params string[] ids)
    {
        var directory = Path.Combine(root, "tests", "oss-corpus");
        _ = Directory.CreateDirectory(directory);
        await File.WriteAllTextAsync(
            Path.Combine(directory, "sources.json"),
            "{ \"sources\": [" + string.Join(",", ids.Select(static id => "{ \"id\": \"" + id + "\" }")) + "] }",
            TestContext.CurrentContext.CancellationToken
        );
    }

    // Each project compiles its own files, so the repositories differ in what they report, and a
    // project has several, whose results must be joined in their order.
    private static async Task WriteExtractionAsync(string inputs, string id, params (string Name, string Framework)[] projects)
    {
        var repository = Path.Combine(inputs, id);
        var dumps = Path.Combine(repository, "projects");
        _ = Directory.CreateDirectory(dumps);
        await File.WriteAllTextAsync(
            Path.Combine(repository, "build-status.txt"),
            "build\t0\n",
            TestContext.CurrentContext.CancellationToken
        );
        const string corePath = "/refs/Core.dll";
        await WriteHashedAsync(
            repository,
            "refs",
            corePath,
            await File.ReadAllBytesAsync(typeof(object).Assembly.Location, TestContext.CurrentContext.CancellationToken)
        );
        for (var index = 0; index < projects.Length; index++)
        {
            var (name, framework) = projects[index];
            var source = $"/work/src/{id}/{name}/{framework}/Code.cs";
            var body = new StringBuilder(string.Create(CultureInfo.InvariantCulture, $"namespace N{index} {{ public static class C {{\n"));
            for (var method = 0; method <= index; method++)
            {
                _ = body.Append(CultureInfo.InvariantCulture, $"public static int M{method}(int x) {{ return x + {method}; }}\n");
            }

            _ = body.Append(
                "public static int Loop(int x) { var total = 0; for (var i = 0; i < x; i++) { total += i; } return total; } } }\n"
            );
            await WriteHashedAsync(repository, "files", source, Encoding.UTF8.GetBytes(body.ToString()));
            var others = new StringBuilder();
            for (var file = 0; file < 8; file++)
            {
                var other = $"/work/src/{id}/{name}/{framework}/Other{file}.cs";
                await WriteHashedAsync(
                    repository,
                    "files",
                    other,
                    Encoding.UTF8.GetBytes(
                        string.Create(
                            CultureInfo.InvariantCulture,
                            $"namespace N{index} {{ public static class D{file} {{ public static int M(int x) {{ return x * {file}; }} }} }}\n"
                        )
                    )
                );
                _ = others.Append(CultureInfo.InvariantCulture, $"COMPILE={other}\n");
            }

            await File.WriteAllTextAsync(
                Path.Combine(dumps, $"{index:D2}-{name}-{framework}.txt"),
                $"PROJECT=/work/src/{id}/{name}/{name}.csproj\nTFM={framework}\nASSEMBLY={name}\nLANG=default\nCOMPILE={source}\n{others}REF={corePath}\n",
                TestContext.CurrentContext.CancellationToken
            );
        }
    }

    private static async Task WriteHashedAsync(string repository, string folder, string logicalPath, byte[] bytes)
    {
        var target = Path.Combine(repository, folder);
        _ = Directory.CreateDirectory(target);
        await File.WriteAllBytesAsync(
            Path.Combine(target, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(logicalPath)))),
            bytes,
            TestContext.CurrentContext.CancellationToken
        );
    }

    private sealed record AuditRun(int Exit, string Log, List<string> Methods, List<string> Others, string Summary);
}
