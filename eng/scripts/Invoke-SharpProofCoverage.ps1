[CmdletBinding()]
param(
    [Parameter()]
    [string]$ResultsDirectory = 'artifacts/coverage',

    # Instrumented semantic runs take about 20 minutes on hosted runners.
    [Parameter()]
    [ValidateRange(1, 86400)]
    [int]$TimeoutSeconds = 3600,

    [Parameter()]
    [string]$TestFilter = '',

    # Optional aggregate line-coverage floor; 0 only reports.
    [Parameter()]
    [ValidateRange(0, 100)]
    [double]$MinimumLinePercent = 0,

    # All collects and merges everything over the already-built Release
    # solution. CI shards the collection: Semantic (one task group) and
    # Package (one partition) build their own closures, Isolated runs the
    # separate Attributes and Fuzz-console hosts, and Merge combines every
    # shard's lines.tsv under ResultsDirectory into one summary.
    [Parameter()]
    # Changed runs the matching tests and edited cross-project suites (or
    # -Target) and fails on an added or edited line that they did not run. It is
    # feedback before a push: another test project may still cover such a line,
    # and only Merge decides the floor.
    [ValidateSet('All', 'Semantic', 'Package', 'Isolated', 'Merge', 'Changed')]
    [string]$Part = 'All',

    # Changed only: the test project to run instead of the matching ones.
    [string]$Target = '',

    # Changed only: compare with this commit instead of the merge base of HEAD
    # and the origin's master.
    [string]$ComparisonRef = '',

    [Parameter()]
    [ValidateSet('All', 'WorkerA', 'WorkerA4', 'WorkerB', 'Projects', 'ProjectsA', 'ProjectsB', 'ProjectsWithoutFuzz',
        'GatesCorpus', 'GatesCorpusA', 'GatesCorpusB', 'GatesShards', 'GatesShardsWithFuzz', 'GatesRepositoryCI', 'GatesShardsCI')]
    [string]$TaskGroup = 'All',

    [Parameter()]
    [ValidateRange(0, 5)]
    [int]$PackagePartition = 0,

    [Parameter()]
    [ValidateSet(1, 3, 4, 6)]
    [int]$PackagePartitionCount = 1
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

# Collects Cobertura line coverage of the C# sources with the Microsoft
# collector, reduces each run to repository-relative line hits, then reports
# one merged summary. A line counts as covered when any report hit it.
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
. (Join-Path $PSScriptRoot 'Resolve-SharpProofContainedPath.ps1')
$results = Resolve-SharpProofContainedPath -Root $repositoryRoot -Path $ResultsDirectory -ParameterName 'ResultsDirectory'
if ($TaskGroup -ne 'All' -and $Part -ne 'Semantic') { throw '-TaskGroup is supported only for the Semantic part.' }
if ($PackagePartitionCount -ne 1 -and $Part -ne 'Package') { throw 'Package partitions are supported only for the Package part.' }
if ($Part -eq 'Semantic' -and $TaskGroup -eq 'All') { throw 'The Semantic part requires a task group.' }
if ($Part -ne 'Changed' -and ($Target -ne '' -or $ComparisonRef -ne '')) { throw '-Target and -ComparisonRef are supported only for the Changed part.' }

function Invoke-ChangedGit {
    $output = @(& git -C $repositoryRoot -c core.quotePath=false @args)
    if ($LASTEXITCODE -ne 0) { throw "git $($args -join ' ') failed with exit code $LASTEXITCODE." }
    return $output
}

# The added and edited lines of the C# sources, as the keys of lines.tsv.
function Get-ChangedSourceLine {
    $base = $ComparisonRef
    if ($base -eq '') {
        # A task clone's origin/master is the host's local master, which may be
        # stale, so ask the origin first.
        $env:GIT_TERMINAL_PROMPT = '0'
        & git -C $repositoryRoot fetch --quiet --no-tags origin master 2> $null
        $upstream = 'FETCH_HEAD'
        if ($LASTEXITCODE -ne 0) {
            Write-Warning 'Could not fetch master from origin; comparing with origin/master.'
            $upstream = 'origin/master'
        }
        $base = @(Invoke-ChangedGit merge-base HEAD $upstream)[0]
    }
    Write-Host "Comparing with $base."
    # Match the preflight plan. Renames and deletions need not have a
    # destination header in the line diff below.
    foreach ($path in Invoke-ChangedGit diff --name-only --no-renames $base -- 'src/*.cs') {
        if ($path -match '^src/([^/]+\.(Tests|UnitTests|IntegrationTests|PerformanceTests))/') {
            [void]$crossSuites.Add("src/$($Matches[1])/$($Matches[1]).csproj")
        }
    }
    $file = $null
    foreach ($line in Invoke-ChangedGit diff --unified=0 --no-color --no-ext-diff --src-prefix=a/ --dst-prefix=b/ $base -- 'src/*.cs') {
        if ($line.StartsWith('+++ ', [StringComparison]::Ordinal)) {
            $file = if ($line.StartsWith('+++ b/', [StringComparison]::Ordinal)) { $line.Substring(6).TrimEnd("`t") } else { $null }
            if ($file -match '^src/([^/]+\.(Tests|UnitTests|IntegrationTests|PerformanceTests))/') {
                $file = $null
            }
        }
        elseif ($null -ne $file -and $line -match '^@@ -\S+ \+(\d+)(?:,(\d+))? @@') {
            $first = [int]$Matches[1]
            $count = if ($Matches.ContainsKey(2)) { [int]$Matches[2] } else { 1 }
            for ($number = $first; $number -lt $first + $count; $number++) { "${file}:$number" }
        }
    }
}

if ($Part -eq 'Changed') {
    $crossSuites = [System.Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $changedLines = @(Get-ChangedSourceLine)
    if ($changedLines.Count -eq 0) {
        Write-Host 'No C# source lines under src/ changed.'
        return
    }
    $changedTargets = @($Target | Where-Object { $_ -ne '' })
    if ($changedTargets.Count -eq 0) {
        $changedProjects = @($changedLines | ForEach-Object { $_.Split('/')[1] } | Sort-Object -Unique)
        $changedTargets = @(foreach ($name in $changedProjects) {
                foreach ($candidate in @("src/$name.Tests/$name.Tests.csproj", "tests/$name.Tests/$name.Tests.csproj")) {
                    if (Test-Path -LiteralPath (Join-Path $repositoryRoot $candidate) -PathType Leaf) { $candidate }
                }
            })
        # A regression can exercise another project's code, including
        # projects without a same-named suite. Keep all normal targets.
        foreach ($suite in ($crossSuites | Sort-Object)) {
            if ($changedTargets -contains $suite) { continue }
            $path = Join-Path $repositoryRoot $suite
            if (-not (Test-Path -LiteralPath $path)) { continue }
            $projectXml = [xml](Get-Content -LiteralPath $path -Raw)
            foreach ($reference in $projectXml.SelectNodes('//ProjectReference[@Include]')) {
                $dependency = [IO.Path]::GetFileNameWithoutExtension($reference.GetAttribute('Include').Replace('\', '/'))
                if ($changedProjects -ccontains $dependency) {
                    $changedTargets += $suite
                    break
                }
            }
        }
        if ($changedTargets.Count -eq 0) {
            throw "No test project is named after $($changedProjects -join ', '); pass -Target <test project>."
        }
    }
}

if ($Part -ne 'Merge') {
    Import-Module (Join-Path $PSScriptRoot 'SharpProof.ContainerExecution.psm1') -Force
    # Each shard owns a subdirectory, so shards run in one workspace merge too.
    $mergeRoot = $results
    $results = switch ($Part) {
        'All' { $mergeRoot }
        'Semantic' { Join-Path $mergeRoot ('semantic-' + $TaskGroup.ToLowerInvariant()) }
        'Package' { Join-Path $mergeRoot ('package-' + $PackagePartition) }
        'Isolated' { Join-Path $mergeRoot 'isolated' }
        # Kept apart from the shards, which a later Merge reads.
        'Changed' { $mergeRoot + '-changed' }
    }
    if (Test-Path -LiteralPath $results) { Remove-Item -LiteralPath $results -Recurse -Force }
    [void][IO.Directory]::CreateDirectory($results)
    $dotnetWrapper = Get-SharpProofDotnetWrapperPath
    $managedSettings = Join-Path $repositoryRoot 'eng/coverage/SharpProof.Managed.runsettings'
    $broadFilter = 'TestCategory!=Performance&TestCategory!=Coverage'
    if (-not [string]::IsNullOrWhiteSpace($TestFilter)) {
        $broadFilter = "($broadFilter)&($TestFilter)"
    }
    # All runs over the prebuilt solution; shards build only what they run.
    $buildSwitch = if ($Part -eq 'All') { @{ NoBuild = $true } } else { @{ Fast = $true } }

    if ($Part -eq 'Changed') {
        foreach ($changedTarget in $changedTargets) {
            $project = Join-Path $repositoryRoot $changedTarget
            & $dotnetWrapper -TimeoutSeconds $TimeoutSeconds restore $project --locked-mode
            if ($LASTEXITCODE -ne 0) { throw "Restoring $changedTarget failed with exit code $LASTEXITCODE." }
            & $dotnetWrapper -TimeoutSeconds $TimeoutSeconds build $project -c Release --no-restore '-p:RunAnalyzersDuringBuild=false'
            if ($LASTEXITCODE -ne 0) { throw "Building $changedTarget failed with exit code $LASTEXITCODE." }
            & (Join-Path $PSScriptRoot 'Export-SharpProofEmbeddedSymbols.ps1') -RepositoryRoot $repositoryRoot -Configuration Release
            $filter = @(if (-not [string]::IsNullOrWhiteSpace($TestFilter)) { '--filter', $TestFilter })
            & $dotnetWrapper -TimeoutSeconds $TimeoutSeconds test $project -c Release --no-build @filter `
                --settings $managedSettings `
                --collect 'Code Coverage;Format=Cobertura' `
                --results-directory (Join-Path $results ([IO.Path]::GetFileNameWithoutExtension($project)))
            if ($LASTEXITCODE -ne 0) { throw "Tests of $changedTarget failed with exit code $LASTEXITCODE." }
        }
    }

    if ($Part -in @('All', 'Semantic')) {
        & (Join-Path $PSScriptRoot 'Invoke-SharpProofSemanticTests.ps1') `
            -Configuration Release @buildSwitch -TimeoutSeconds $TimeoutSeconds `
            -TestFilter $broadFilter -TaskGroup $TaskGroup `
            -CoverageSettings $managedSettings `
            -CoverageResultsDirectory (Join-Path $results 'semantic') `
            -AttributesCollectedSeparately
        if ($LASTEXITCODE -ne 0) { throw "Semantic coverage failed with exit code $LASTEXITCODE." }
    }

    if ($Part -eq 'Package' -or ($Part -eq 'All' -and [string]::IsNullOrWhiteSpace($TestFilter))) {
        & (Join-Path $PSScriptRoot 'Invoke-SharpProofPackageTests.ps1') `
            -Configuration Release @buildSwitch -TimeoutSeconds $TimeoutSeconds `
            -TestFilter $TestFilter `
            -PackagePartition $PackagePartition -PackagePartitionCount $PackagePartitionCount `
            -CoverageSettings $managedSettings `
            -CoverageResultsDirectory (Join-Path $results 'package')
        if ($LASTEXITCODE -ne 0) { throw "Package coverage failed with exit code $LASTEXITCODE." }
    }

    if ($Part -in @('All', 'Isolated')) {
        # Consumer compilations load SharpProof.Attributes, so the broad runs exclude
        # it; collect it in its own test host.
        [xml]$attributesSettings = Get-Content -LiteralPath $managedSettings -Raw
        $attributesSettings.SelectSingleNode('//ModulePaths').InnerXml =
        '<Include><ModulePath>.*SharpProof\.Attributes\.dll$</ModulePath></Include>'
        $attributesSettingsPath = Join-Path $results 'coverage-attributes.runsettings'
        $attributesSettings.Save($attributesSettingsPath)
        & $dotnetWrapper -TimeoutSeconds $TimeoutSeconds `
            test (Join-Path $repositoryRoot 'src/SharpProof.Attributes.Tests/SharpProof.Attributes.Tests.csproj') `
            -c Release --no-build `
            --settings $attributesSettingsPath `
            --collect 'Code Coverage;Format=Cobertura' `
            --results-directory (Join-Path $results 'attributes')
        if ($LASTEXITCODE -ne 0) { throw "Attributes coverage failed with exit code $LASTEXITCODE." }

        # The real Console interrupt and default campaign need their own testhost,
        # outside the broad suites (Coverage category), over a private output copy.
        [xml]$fuzzSettings = Get-Content -LiteralPath $managedSettings -Raw
        $fuzzSettings.SelectSingleNode('//ModulePaths').InnerXml =
        '<Include><ModulePath>.*SharpProof\.Fuzz\.dll$</ModulePath></Include>'
        $fuzzSettingsPath = Join-Path $results 'coverage-fuzz-console.runsettings'
        $fuzzSettings.Save($fuzzSettingsPath)
        $fuzzOutputRoot = Join-Path ([IO.Path]::GetTempPath()) ('sharpproof-fuzz-console-' + [Guid]::NewGuid().ToString('N'))
        $previousIsolation = [Environment]::GetEnvironmentVariable('SHARPPROOF_FUZZ_CONSOLE_ISOLATED')
        try {
            $fuzzOutput = New-SharpProofIsolatedTestOutput `
                -SourceDirectory (Join-Path $repositoryRoot 'artifacts/bin/SharpProof.Fuzz.Tests/Release/net10.0') `
                -DestinationDirectory (Join-Path $fuzzOutputRoot 'net10.0')
            [Environment]::SetEnvironmentVariable('SHARPPROOF_FUZZ_CONSOLE_ISOLATED', '1')
            & $dotnetWrapper -TimeoutSeconds $TimeoutSeconds `
                test (Join-Path $repositoryRoot 'tests/SharpProof.Fuzz.Tests/SharpProof.Fuzz.Tests.csproj') `
                -c Release --no-build --no-restore "-p:OutDir=$fuzzOutput/" `
                --filter 'FullyQualifiedName~FuzzConsoleCancellationTests|FullyQualifiedName~FuzzDefaultCliCoverageTests' `
                --settings $fuzzSettingsPath `
                --collect 'Code Coverage;Format=Cobertura' `
                --results-directory (Join-Path $results 'fuzz-console')
            if ($LASTEXITCODE -ne 0) { throw "Isolated Fuzz console coverage failed with exit code $LASTEXITCODE." }
        }
        finally {
            [Environment]::SetEnvironmentVariable('SHARPPROOF_FUZZ_CONSOLE_ISOLATED', $previousIsolation)
            Remove-SharpProofOwnedDirectory -Directory $fuzzOutputRoot
        }
    }

    # Reduce this run's reports to repository-relative line hits, so shards
    # collected in different task workspaces merge by file and line.
    $reports = @(Get-ChildItem -LiteralPath $results -Recurse -Filter '*.cobertura.xml' -File)
    # The reports run to hundreds of megabytes: a streaming reader reads them
    # in seconds, where a document walked line by line here takes about a minute.
    Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Xml;

public static class SharpProofCoberturaReport
{
    // VSTest also copies a collector report into the TRX attachments. Names
    // and lengths can coincide across hosts, so compare the bytes before
    // skipping a parse. Keep the buffers independent of the report size.
    public static IEnumerable<string> DistinctReports(FileInfo[] reports)
    {
        var prior = new Dictionary<(string, long), string>();
        foreach (var report in reports)
        {
            var key = (report.Name, report.Length);
            if (prior.TryGetValue(key, out var path) && SameContents(path, report.FullName)) { continue; }
            prior[key] = report.FullName;
            yield return report.FullName;
        }
    }

    private static bool SameContents(string first, string second)
    {
        using var left = File.OpenRead(first);
        using var right = File.OpenRead(second);
        var a = new byte[32768];
        var b = new byte[a.Length];
        while (true)
        {
            var count = left.Read(a);
            if (count != right.Read(b) || !a.AsSpan(0, count).SequenceEqual(b.AsSpan(0, count))) { return false; }
            if (count == 0) { return true; }
        }
    }

    // Keep Sort-Object's case-insensitive ordering, but sort references to the
    // existing keys and stream each row without building a second set of strings.
    public static void Write(string path, HashSet<string> seen, HashSet<string> hit)
    {
        var keys = new string[seen.Count];
        seen.CopyTo(keys);
        Array.Sort(keys, StringComparer.CurrentCultureIgnoreCase);
        using var writer = new StreamWriter(path, false, new UTF8Encoding(false));
        foreach (var key in keys)
        {
            writer.Write(key);
            writer.WriteLine(hit.Contains(key) ? "\t1" : "\t0");
        }
    }

    // Adds one report's lines under sourcePrefix + "src/", and those that ran,
    // keyed by the path after sourcePrefix. A class lists its lines again
    // under each method; only the class's own list is read.
    public static void Read(string report, string sourcePrefix, HashSet<string> seen, HashSet<string> hit)
    {
        using var reader = XmlReader.Create(report, new XmlReaderSettings { DtdProcessing = DtdProcessing.Ignore });
        string source = null;
        string file = null;
        var inSource = false;
        var inMethods = false;
        while (reader.Read())
        {
            if (reader.NodeType == XmlNodeType.Text && inSource && source == null)
            { source = reader.Value.Replace('\\', '/').TrimEnd('/') + "/"; }
            if (reader.NodeType == XmlNodeType.EndElement)
            {
                inSource = false;
                if (reader.Name == "methods") { inMethods = false; }
                continue;
            }
            if (reader.NodeType != XmlNodeType.Element) { continue; }
            if (reader.Name == "source") { inSource = !reader.IsEmptyElement; }
            else if (reader.Name == "methods") { inMethods = !reader.IsEmptyElement; }
            else if (reader.Name == "class")
            {
                file = reader.GetAttribute("filename").Replace('\\', '/');
                if (!file.StartsWith("/", StringComparison.Ordinal) && source != null) { file = source + file; }
                file = file.StartsWith(sourcePrefix + "src/", StringComparison.Ordinal) ? file.Substring(sourcePrefix.Length) : null;
            }
            else if (reader.Name == "line" && !inMethods && file != null)
            {
                var key = file + ":" + reader.GetAttribute("number");
                seen.Add(key);
                if (long.Parse(reader.GetAttribute("hits")) > 0) { hit.Add(key); }
            }
        }
    }
}
'@
    $sourcePrefix = $repositoryRoot.Replace('\', '/').TrimEnd('/') + '/'
    $seenLines = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    $hitLines = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($path in [SharpProofCoberturaReport]::DistinctReports([IO.FileInfo[]]$reports)) {
        [SharpProofCoberturaReport]::Read($path, $sourcePrefix, $seenLines, $hitLines)
    }
    if ($seenLines.Count -eq 0) { throw 'Coverage collection produced no source lines.' }
    [SharpProofCoberturaReport]::Write((Join-Path $results 'lines.tsv'), $seenLines, $hitLines)
    # lines.tsv is all that is read from here on. Remove the reports, about a
    # gigabyte of them, so the task does not copy them out of the container.
    foreach ($report in $reports) { Remove-Item -LiteralPath $report.FullName -Force }
}

if ($Part -eq 'Changed') {
    $missed = @($changedLines | Where-Object { $seenLines.Contains($_) -and -not $hitLines.Contains($_) })
    # A file with no line in any report either has nothing executable or belongs
    # to an assembly these tests do not load, so say which were not judged.
    $measuredFiles = @{}
    foreach ($key in $seenLines) { $measuredFiles[$key.Substring(0, $key.LastIndexOf(':'))] = $true }
    foreach ($file in @($changedLines | ForEach-Object { $_.Substring(0, $_.LastIndexOf(':')) } | Sort-Object -Unique)) {
        if (-not $measuredFiles.ContainsKey($file)) { Write-Warning "Not measured by these tests: $file" }
    }
    if ($missed.Count -gt 0) {
        $missed | ForEach-Object { Write-Host "Not run: $_" }
        throw "$($missed.Count) changed lines were not run by $($changedTargets -join ', ')."
    }
    Write-Host 'Every measured changed line was run.'
    return
}

if ($Part -notin @('All', 'Merge')) { return }

# Merge every shard's line hits by repository-relative file and line.
$shards = @(Get-ChildItem -LiteralPath $results -Recurse -Filter 'lines.tsv' -File)
if ($shards.Count -eq 0) { throw "No coverage shards (lines.tsv) were found under $results." }

# Keep per-line work out of the PowerShell pipeline. Only project totals and
# uncovered lines need to cross back into PowerShell for reporting.
Add-Type -TypeDefinition @'
using System;
using System.Collections.Generic;
using System.IO;

public sealed class SharpProofCoverageMerge
{
    public sealed class Project
    {
        public int Count;
        public int Hits;
    }

    public readonly Dictionary<string, Project> Projects = new(StringComparer.CurrentCultureIgnoreCase);
    public readonly List<string> Uncovered = new();
    public int Count;
    public int Hits;

    public SharpProofCoverageMerge(string[] shards)
    {
        var covered = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var shard in shards)
        {
            foreach (var entry in File.ReadLines(shard))
            {
                int tab = entry.IndexOf('\t');
                var key = entry.Substring(0, tab);
                if (entry.AsSpan(tab + 1).SequenceEqual("1"))
                    covered[key] = true;
                else
                    covered.TryAdd(key, false);
            }
        }

        Count = covered.Count;
        foreach (var line in covered)
        {
            int start = line.Key.IndexOf('/') + 1;
            var name = line.Key.Substring(start, line.Key.IndexOf('/', start) - start);
            if (!Projects.TryGetValue(name, out var project))
                Projects.Add(name, project = new Project());
            project.Count++;
            if (line.Value)
            {
                project.Hits++;
                Hits++;
            }
            else
            {
                Uncovered.Add(line.Key);
            }
        }
    }
}
'@
$coverage = [SharpProofCoverageMerge]::new([string[]]$shards.FullName)

$summary = [Text.StringBuilder]::new()
[void]$summary.Append("# Line coverage`n`n| Project | Covered | Lines | Percent |`n| --- | ---: | ---: | ---: |`n")
foreach ($name in ($coverage.Projects.Keys | Sort-Object)) {
    $project = $coverage.Projects[$name]
    [void]$summary.AppendFormat([Globalization.CultureInfo]::InvariantCulture,
        "| {0} | {1} | {2} | {3:N2} |`n", $name, $project.Hits, $project.Count, 100.0 * $project.Hits / $project.Count)
}
$totalPercent = 100.0 * $coverage.Hits / $coverage.Count
[void]$summary.AppendFormat([Globalization.CultureInfo]::InvariantCulture,
    "| **Total** | {0} | {1} | {2:N2} |`n", $coverage.Hits, $coverage.Count, $totalPercent)
[IO.File]::WriteAllText((Join-Path $results 'summary.md'), $summary.ToString(), [Text.UTF8Encoding]::new($false))
Write-Host $summary.ToString()
# Every line no shard covered, so a run below the floor says what to cover.
$uncovered = @($coverage.Uncovered | Sort-Object)
[IO.File]::WriteAllLines((Join-Path $results 'uncovered-lines.txt'), $uncovered, [Text.UTF8Encoding]::new($false))
if ($totalPercent -lt $MinimumLinePercent) {
    Write-Host ('{0} lines are uncovered; the files with the most (all of them are in uncovered-lines.txt):' -f $uncovered.Count)
    $uncovered | Group-Object { $_.Substring(0, $_.LastIndexOf(':')) } | Sort-Object Count -Descending | Select-Object -First 25 |
        ForEach-Object { Write-Host ('  {0,5}  {1}' -f $_.Count, $_.Name) }
    throw ('Line coverage {0:N2}% ({1} of {2} lines) is below the {3}% floor.' -f $totalPercent, $coverage.Hits, $coverage.Count, $MinimumLinePercent)
}
