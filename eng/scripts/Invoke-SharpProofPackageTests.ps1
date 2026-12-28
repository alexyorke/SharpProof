[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',

    [string]$TestFilter = '',

    [string]$PackageSource = '',

    [ValidateRange(0, 5)][int]$PackagePartition = 0,

    [ValidateSet(1, 4, 6)][int]$PackagePartitionCount = 1,

    [switch]$NoBuild,

    [switch]$ReuseTestHarness,

    [switch]$Fast,

    [int]$TimeoutSeconds,

    [switch]$Quiet,

    [string]$CoverageSettings = '',

    [string]$CoverageResultsDirectory = ''
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SharpProof.PackageTestDiscovery.ps1')
. (Join-Path $PSScriptRoot 'SharpProof.PackagePartitions.ps1')

$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
Import-Module (Join-Path `
        $PSScriptRoot 'SharpProof.ContainerExecution.psm1') -Force
Assert-SharpProofContainer `
    'Package tests require the canonical Linux container.'
Assert-SharpProofTestSwitches -Fast:$Fast -NoBuild:$NoBuild

$TimeoutSeconds = Resolve-SharpProofSolutionTestTimeoutSeconds `
    -RepositoryRoot $repositoryRoot `
    -TimeoutSeconds $TimeoutSeconds `
    -WasSpecified $PSBoundParameters.ContainsKey('TimeoutSeconds')
$parallelism = Get-SharpProofPackageTestParallelism `
    -RepositoryRoot $repositoryRoot
$buildParallelism = Get-SharpProofBuildParallelism `
    -RepositoryRoot $repositoryRoot
$dotnetCommand = Get-Command `
    dotnet `
    -CommandType Application `
    -ErrorAction Stop | Select-Object -First 1
$dotnetItem = Get-Item -LiteralPath $dotnetCommand.Source
$dotnetTarget = $dotnetItem.ResolveLinkTarget($true)
$resolvedDotnetHost = if ($null -eq $dotnetTarget) {
    $dotnetItem.FullName
}
else {
    $dotnetTarget.FullName
}
if (-not [IO.Path]::IsPathRooted($resolvedDotnetHost) -or
    -not (Test-Path -LiteralPath $resolvedDotnetHost -PathType Leaf)) {
    throw "Could not resolve the canonical dotnet host: $resolvedDotnetHost"
}
$testProject = Join-Path `
    $repositoryRoot 'src/SharpProof.Package.IntegrationTests/SharpProof.Package.IntegrationTests.csproj'
$coverage = New-SharpProofCoverageContext `
    -RepositoryRoot $repositoryRoot `
    -CoverageSettings $CoverageSettings `
    -CoverageResultsDirectory $CoverageResultsDirectory
$coverageEnabled = [bool]$coverage.Enabled
$resolvedCoverageSettings = [string]$coverage.Settings
$resolvedCoverageResults = [string]$coverage.Results
$testAssembly = if (($NoBuild -or $ReuseTestHarness) -and
    -not $coverageEnabled) {
    Get-SharpProofTestAssemblyPath `
        -ProjectPath $testProject `
        -Configuration $Configuration
}
else {
    ''
}
$isolatedOutputRoot = [string]$coverage.IsolatedOutputRoot

function ConvertTo-SharpProofTimingHistory {
    param([AllowNull()][object]$Value)
    $items = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
    foreach ($item in @($Value)) { $items.Add($item) }
    return , $items.ToImmutable()
}

function Set-SharpProofTimingEstimate {
    param(
        [Parameter(Mandatory = $true)][Collections.Generic.IDictionary[string, long]]$Estimates,
        [AllowEmptyString()][string]$Name,
        [long]$Milliseconds
    )
    $storedKey = [string]::Empty
    if ($Estimates.TryGetKey($Name, [ref]$storedKey)) {
        $Estimates[$storedKey] = $Milliseconds
    }
    else {
        $Estimates.Add($Name, $Milliseconds)
    }
}

function Invoke-RequiredBuilds {
    param([Parameter(Mandatory = $true)][Collections.Generic.IReadOnlyList[object]]$Builds)

    Invoke-SharpProofParallelDotnetBuilds `
        -Builds $Builds `
        -RepositoryRoot $repositoryRoot `
        -Parallelism $buildParallelism `
        -TimeoutSeconds $TimeoutSeconds `
        -Quiet:$Quiet
}

function New-SharpProofWeightedBuckets {
    param(
        [Parameter(Mandatory = $true)][Collections.Generic.IReadOnlyList[object]]$Methods,
        [Parameter(Mandatory = $true)][Collections.Generic.IReadOnlyDictionary[string, long]]$HistoricalMilliseconds,
        [Parameter(Mandatory = $true)][long]$DefaultMilliseconds,
        [Parameter(Mandatory = $true)][int]$BucketCount
    )

    $bucketBuilders = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
    $estimatedMilliseconds = [Collections.Immutable.ImmutableDictionary]::CreateBuilder[int, long]()
    for ($index = 0; $index -lt $BucketCount; $index++) {
        $bucketBuilders.Add(([ordered]@{
                    Index   = $index
                    Methods = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
                }).AsReadOnly())
        $estimatedMilliseconds.Add($index, 0L)
    }
    $orderedMethods = [Collections.Immutable.ImmutableArray]::CreateRange[object]([object[]]@(
            $Methods | Sort-Object -Property @(
                @{ Expression     = {
                        if ($HistoricalMilliseconds.ContainsKey($_)) {
                            [long]$HistoricalMilliseconds[$_]
                        }
                        else { $DefaultMilliseconds }
                    }; Descending = $true
                },
                @{ Expression = { $_ }; Descending = $false })))
    foreach ($method in $orderedMethods) {
        $bucket = $bucketBuilders | Sort-Object -Property @(
            @{ Expression = { $estimatedMilliseconds[$_.Index] } },
            @{ Expression = { $_.Methods.Count } },
            @{ Expression = { $_.Index } }) | Select-Object -First 1
        $bucket.Methods.Add($method)
        $estimatedMilliseconds[$bucket.Index] +=
        $(if ($HistoricalMilliseconds.ContainsKey($method)) {
                [long]$HistoricalMilliseconds[$method]
            }
            else { $DefaultMilliseconds })
    }

    $buckets = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
    foreach ($bucket in $bucketBuilders) {
        $buckets.Add(([ordered]@{
                    Index                 = $bucket.Index
                    Methods               = $bucket.Methods.ToImmutable()
                    EstimatedMilliseconds = $estimatedMilliseconds[$bucket.Index]
                }).AsReadOnly())
    }
    return , $buckets.ToImmutable()
}

function Get-SharpProofBucketMaximum {
    param(
        [Parameter(Mandatory = $true)][Collections.Generic.IReadOnlyList[object]]$Buckets,
        [Parameter(Mandatory = $true)][Collections.Generic.IReadOnlyDictionary[string, long]]$HistoricalMilliseconds,
        [Parameter(Mandatory = $true)][long]$DefaultMilliseconds
    )

    $maximum = 0L
    foreach ($bucket in $Buckets) {
        $estimate = 0L
        foreach ($method in $bucket.Methods) {
            $estimate += if ($HistoricalMilliseconds.ContainsKey($method)) {
                [long]$HistoricalMilliseconds[$method]
            }
            else {
                $DefaultMilliseconds
            }
        }
        if ($estimate -gt $maximum) {
            $maximum = $estimate
        }
    }
    return $maximum
}

$script:SharpProofTrxTimingRowsCache =
[Collections.Immutable.ImmutableDictionary]::Create[string, object](
    [StringComparer]::OrdinalIgnoreCase)

function Get-TestMethodTimings {
    param(
        [Parameter(Mandatory = $true)][string]$ResultsRoot,
        [Parameter(Mandatory = $true)][string]$ClassName
    )

    if (-not $script:SharpProofTrxTimingRowsCache.ContainsKey($ResultsRoot)) {
        $rowBuilders = [Collections.Immutable.ImmutableDictionary]::CreateBuilder[string, object](
            [StringComparer]::Ordinal)
        foreach ($trx in Get-ChildItem `
                -LiteralPath $ResultsRoot -Recurse -Filter *.trx) {
            [xml]$document = Get-Content -LiteralPath $trx.FullName -Raw
            $namespace = [Xml.XmlNamespaceManager]::new($document.NameTable)
            $namespace.AddNamespace(
                'trx',
                'http://microsoft.com/schemas/VisualStudio/TeamTest/2010')
            $definitionBuilder = [Collections.Immutable.ImmutableDictionary]::CreateBuilder[string, object](
                [StringComparer]::OrdinalIgnoreCase)
            foreach ($definition in @($document.SelectNodes(
                        '//trx:UnitTest', $namespace))) {
                $method = $definition.SelectSingleNode(
                    'trx:TestMethod', $namespace)
                if ($null -ne $method) {
                    $definitionBuilder[[string]$definition.id] = ([ordered]@{
                            ClassName  = [string]$method.className
                            MethodName = [string]$method.name
                        }).AsReadOnly()
                }
            }
            $definitions = $definitionBuilder.ToImmutable()
            foreach ($result in @($document.SelectNodes(
                        '//trx:UnitTestResult', $namespace))) {
                $testId = [string]$result.testId
                if (-not $definitions.ContainsKey($testId)) {
                    continue
                }
                $definition = $definitions[$testId]
                $classRows = $null
                if (-not $rowBuilders.TryGetValue(
                        $definition.ClassName,
                        [ref]$classRows)) {
                    $classRows = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
                    $rowBuilders.Add(
                        $definition.ClassName,
                        $classRows)
                }
                $classRows.Add(([ordered]@{
                            ClassName  = $definition.ClassName
                            MethodName = $definition.MethodName
                            Duration   = [string]$result.duration
                        }).AsReadOnly())
            }
        }
        $rowsByClassBuilder = [Collections.Immutable.ImmutableDictionary]::CreateBuilder[string, object](
            [StringComparer]::Ordinal)
        foreach ($entry in $rowBuilders.GetEnumerator()) {
            $rowsByClassBuilder.Add($entry.Key, $entry.Value.ToImmutable())
        }
        $cacheBuilder = $script:SharpProofTrxTimingRowsCache.ToBuilder()
        $cacheBuilder[$ResultsRoot] = $rowsByClassBuilder.ToImmutable()
        $script:SharpProofTrxTimingRowsCache = $cacheBuilder.ToImmutable()
    }

    $rowsByClass = $script:SharpProofTrxTimingRowsCache[$ResultsRoot]
    $rows = $null
    if (-not $rowsByClass.TryGetValue($ClassName, [ref]$rows)) {
        return [Collections.Immutable.ImmutableArray[object]]::Empty
    }
    $milliseconds = [Collections.Immutable.ImmutableDictionary]::CreateBuilder[string, long](
        [StringComparer]::OrdinalIgnoreCase)
    foreach ($row in $rows) {
        $match = [regex]::Match(
            $row.MethodName,
            '^(?<name>[A-Za-z_][A-Za-z0-9_]*)')
        if (-not $match.Success) {
            continue
        }
        $name = $match.Groups['name'].Value
        $elapsed = [TimeSpan]::Parse(
            $row.Duration,
            [Globalization.CultureInfo]::InvariantCulture)
        $canonicalName = $null
        if ($milliseconds.TryGetKey($name, [ref]$canonicalName)) {
            $name = $canonicalName
        }
        else {
            $milliseconds[$name] = 0L
        }
        $milliseconds[$name] += [long][Math]::Ceiling(
            $elapsed.TotalMilliseconds)
    }
    return [Collections.Immutable.ImmutableArray]::CreateRange[object]([object[]]@($milliseconds.ToImmutable().GetEnumerator() | ForEach-Object {
                ([ordered]@{
                    name                = [string]$_.Key
                    elapsedMilliseconds = [long]$_.Value
                }).AsReadOnly()
            } | Sort-Object { $_.name }))
}

function Get-DiscoveredTestMethods {
    param(
        [Parameter(Mandatory = $true)][string]$Assembly,
        [Parameter(Mandatory = $true)][string[]]$ClassNames,
        [Parameter(Mandatory = $true)][Collections.IDictionary]$MinimumCounts,
        [Parameter(Mandatory = $true)][Collections.IDictionary]$Descriptions
    )

    # Discovery must execute in the assembly's dotnet testhost. PowerShell may
    # run on an older runtime and cannot safely reflect a net10 test assembly.
    $listingPath = Join-Path ([IO.Path]::GetTempPath()) (
        'SharpProofPackageDiscovery.' + [Guid]::NewGuid().ToString('N') + '.txt')
    try {
        $list = & dotnet vstest $Assembly /ListFullyQualifiedTests "/ListTestsTargetPath:$listingPath" 2>&1 | Out-String
        if ($LASTEXITCODE -ne 0 -or -not (Test-Path -LiteralPath $listingPath -PathType Leaf)) {
            throw ('Could not discover package test methods: ' + $list)
        }
        return Get-SharpProofPackageMethodsFromDiscovery `
            -FullyQualifiedNames @(Get-Content -LiteralPath $listingPath) `
            -ClassNames $ClassNames -MinimumCounts $MinimumCounts -Descriptions $Descriptions
    }
    finally {
        [IO.File]::Delete($listingPath)
    }
}

$root = Join-Path ([IO.Path]::GetTempPath()) (
    'sharpproof-package-tests-' + [Guid]::NewGuid().ToString('N'))
$feed = if ([string]::IsNullOrWhiteSpace($PackageSource)) {
    Join-Path $root 'feed'
}
else {
    (Resolve-Path -LiteralPath $PackageSource -ErrorAction Stop).Path
}
$results = if ($coverageEnabled) {
    # Coverage callers may retain the results directory across selected and
    # default campaigns. Keep this run's TRX files in a private directory so
    # timing extraction cannot mix historical shard receipts into the new
    # scheduler profile. Coverage report collection is recursive, so the
    # additional campaign level remains part of the published evidence.
    Join-Path $resolvedCoverageResults (
        'campaign-' + [Guid]::NewGuid().ToString('N'))
}
else {
    Join-Path $root 'results'
}
if ([string]::IsNullOrWhiteSpace($PackageSource)) {
    [IO.Directory]::CreateDirectory($feed) | Out-Null
}
[IO.Directory]::CreateDirectory($results) | Out-Null
$campaign = [Diagnostics.Stopwatch]::StartNew()
$phaseTimings = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
$timingDirectory = Join-Path $repositoryRoot 'artifacts/timings'
[IO.Directory]::CreateDirectory($timingDirectory) | Out-Null
$canonicalPackageFilter =
'TestCategory!=Performance&TestCategory!=Coverage&TestCategory!=Corpus'
$useDefaultShardPlan = [string]::IsNullOrWhiteSpace($TestFilter) -or
$TestFilter -ceq $canonicalPackageFilter
$timingStem = 'package-tests-' + $Configuration.ToLowerInvariant() + $(if ($PackagePartitionCount -gt 1) { '-partition-' + $PackagePartition } else { '' })
if ($PackagePartitionCount -gt 1 -and -not $useDefaultShardPlan) { throw 'Package partitions require the default or canonical category filter.' }
if ($PackagePartition -ge $PackagePartitionCount) { throw 'Package partition index exceeds the partition count.' }
$timingSuffix = if ($coverageEnabled) { '-coverage' } else { '' }
$canonicalTimingOutput = Join-Path $timingDirectory (
    $timingStem + $timingSuffix + '.json')
$timingOutput = Join-Path $timingDirectory (
    $timingStem + $(if ($Fast) { '-fast' } else { '' }) +
    $(if ($useDefaultShardPlan) { '' } else { '-selected' }) +
    $timingSuffix + '.json')
$priorMethodMillisecondsBuilder = [Collections.Immutable.ImmutableDictionary]::CreateBuilder[string, long]([StringComparer]::OrdinalIgnoreCase)
$priorPackageLayoutMethodMillisecondsBuilder = [Collections.Immutable.ImmutableDictionary]::CreateBuilder[string, long]([StringComparer]::OrdinalIgnoreCase)
$priorFilterMillisecondsBuilder = [Collections.Immutable.ImmutableDictionary]::CreateBuilder[string, long]([StringComparer]::OrdinalIgnoreCase)
foreach ($priorTimingPath in $(if ($Fast) {
            @($canonicalTimingOutput, $timingOutput)
        }
        else {
            @($timingOutput)
        })) {
    if (-not (Test-Path -LiteralPath $priorTimingPath -PathType Leaf)) {
        continue
    }
    try {
        $priorTiming = Get-Content -LiteralPath $priorTimingPath -Raw |
            ConvertFrom-Json
        # Do not let a profile from another lane width distort the current
        # weighted partition.  This matters when a local run changes
        # SHARPPROOF_TEST_PROJECT_PARALLELISM and then returns to the normal
        # container width; method timings are not comparable under different
        # contention levels.
        if ($priorTiming.PSObject.Properties.Name -contains 'parallelism' -and
            [int]$priorTiming.parallelism -ne $parallelism) {
            continue
        }
        $hasScheduler =
        $priorTiming.PSObject.Properties.Name -contains 'scheduler'
        $methodHistory = if ($hasScheduler) {
            (ConvertTo-SharpProofTimingHistory -Value $priorTiming.scheduler.workerMethods)
        }
        else {
            (ConvertTo-SharpProofTimingHistory -Value $priorTiming.workerMethods)
        }
        foreach ($method in $methodHistory) {
            $elapsed = [long]$method.elapsedMilliseconds
            if ($elapsed -gt 0) {
                Set-SharpProofTimingEstimate -Estimates $priorMethodMillisecondsBuilder -Name ([string]$method.name) -Milliseconds $elapsed
            }
        }
        $packageLayoutMethodHistory = if ($hasScheduler -and
            $priorTiming.scheduler.PSObject.Properties.Name -contains
            'packageLayoutMethods') {
            (ConvertTo-SharpProofTimingHistory -Value $priorTiming.scheduler.packageLayoutMethods)
        }
        else {
            ([Collections.Immutable.ImmutableArray[object]]::Empty)
        }
        foreach ($method in $packageLayoutMethodHistory) {
            $elapsed = [long]$method.elapsedMilliseconds
            if ($elapsed -gt 0) {
                Set-SharpProofTimingEstimate -Estimates $priorPackageLayoutMethodMillisecondsBuilder -Name ([string]$method.name) -Milliseconds $elapsed
            }
        }
        $filterHistory = if ($hasScheduler) {
            (ConvertTo-SharpProofTimingHistory -Value $priorTiming.scheduler.filters)
        }
        else {
            (ConvertTo-SharpProofTimingHistory -Value $priorTiming.shards)
        }
        foreach ($shard in $filterHistory) {
            $elapsed = [long]$shard.elapsedMilliseconds
            if ($elapsed -gt 0) {
                Set-SharpProofTimingEstimate -Estimates $priorFilterMillisecondsBuilder -Name ([string]$shard.filter) -Milliseconds $elapsed
            }
        }
    }
    catch {
        Write-Warning (
            "Ignoring malformed package timing '$priorTimingPath': " +
            $_.Exception.Message)
    }
}

$caseSeconds = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'package-test-seconds.json') -Raw |
    ConvertFrom-Json -AsHashtable
$workerClass =
'SharpProof.Package.Test.WorkerMsBuildIntegrationTests'
$packageLayoutClass =
'SharpProof.Package.Test.PackageLayoutSmokeTests'
$verifierDefaultsClass =
'SharpProof.Package.Test.VerifierPackageDefaultsTests'
if ($priorMethodMillisecondsBuilder.Count -eq 0) {
    $workerPrefix = $workerClass + '.'
    foreach ($entry in $caseSeconds.GetEnumerator()) {
        $key = [string]$entry.Key
        if ($key.StartsWith($workerPrefix, [StringComparison]::Ordinal)) {
            $methodName = $key.Substring($workerPrefix.Length)
            Set-SharpProofTimingEstimate -Estimates $priorMethodMillisecondsBuilder -Name $methodName -Milliseconds ([long]$entry.Value * 1000L)
        }
    }
}
if ($priorPackageLayoutMethodMillisecondsBuilder.Count -eq 0) {
    $layoutPrefix = $packageLayoutClass + '.'
    foreach ($entry in $caseSeconds.GetEnumerator()) {
        $key = [string]$entry.Key
        if ($key.StartsWith($layoutPrefix, [StringComparison]::Ordinal)) {
            $methodName = $key.Substring($layoutPrefix.Length)
            Set-SharpProofTimingEstimate -Estimates $priorPackageLayoutMethodMillisecondsBuilder -Name $methodName -Milliseconds ([long]$entry.Value * 1000L)
        }
    }
}

$priorMethodMilliseconds = $priorMethodMillisecondsBuilder.ToImmutable()
$priorPackageLayoutMethodMilliseconds = $priorPackageLayoutMethodMillisecondsBuilder.ToImmutable()
$priorFilterMilliseconds = $priorFilterMillisecondsBuilder.ToImmutable()

$packageManifest = Get-Content -LiteralPath (Join-Path $PSScriptRoot 'package-projects.json') -Raw |
    ConvertFrom-Json
$packageProductProjects = [Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@($packageManifest.projects | ForEach-Object { ([string]$_).Replace('\', '/') }))

try {
    if (-not $NoBuild -and -not $ReuseTestHarness) {
        $restoreProjects = [Collections.Immutable.ImmutableHashSet]::CreateBuilder[string]([StringComparer]::Ordinal)
        [void]$restoreProjects.Add('src/SharpProof.Package.IntegrationTests/SharpProof.Package.IntegrationTests.csproj')
        foreach ($project in $packageProductProjects) { [void]$restoreProjects.Add($project) }
        $packageRestoreFilter = Join-Path $repositoryRoot ('.sharpproof-package-restore-' + [Guid]::NewGuid().ToString('N') + '.slnf')
        try {
            ([ordered]@{
                solution = ([ordered]@{
                        path     = 'SharpProof.slnx'
                        projects = [Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@($restoreProjects.ToImmutable() | Sort-Object -CaseSensitive))
                    }).AsReadOnly()
            }).AsReadOnly() | ConvertTo-Json -Depth 4 |
                Set-Content -LiteralPath $packageRestoreFilter -Encoding utf8NoBOM
            Invoke-SharpProofTimedPhase -Name 'restore' `
                -Timings $phaseTimings -RecordOnFailure -Action {
                Invoke-SharpProofRequiredDotnet `
                    -Arguments @(
                    'restore', $packageRestoreFilter, '--locked-mode',
                    '/nodeReuse:false') `
                    -TimeoutSeconds $TimeoutSeconds `
                    -Quiet:$Quiet
            }
        }
        finally {
            if (Test-Path -LiteralPath $packageRestoreFilter) {
                Remove-Item -LiteralPath $packageRestoreFilter -Force
            }
        }
    }

    $buildBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
    if (-not $NoBuild -and -not $ReuseTestHarness) {
        $testHarnessBuildArgumentBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
        $testHarnessBuildArgumentBuilder.AddRange([string[]]@(
                'build', $testProject, '-c', $Configuration,
                '--no-restore'))
        if ($Fast) {
            $testHarnessBuildArgumentBuilder.Add('-p:RunAnalyzersDuringBuild=false')
        }
        $buildBuilder.Add(([ordered]@{
                    Name      = 'test-harness-' + $Configuration.ToLowerInvariant()
                    Arguments = $testHarnessBuildArgumentBuilder.ToImmutable()
                }).AsReadOnly())
    }
    # The Release test-harness project references Verifier with no output
    # assembly, so its build already materializes the complete package
    # dependency closure. Keep the explicit product build for Debug, where
    # the harness is not built in the package's Release configuration.
    if ([string]::IsNullOrWhiteSpace($PackageSource) -and -not $NoBuild -and
        $Configuration -cne 'Release') {
        $packageProductBuildArgumentBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
        $packageProductBuildArgumentBuilder.AddRange([string[]]@(
                'build',
                'src/SharpProof.Verifier/SharpProof.Verifier.csproj',
                '-c', 'Release', '--no-restore',
                '-p:GeneratePackageOnBuild=false'))
        if ($Fast) {
            $packageProductBuildArgumentBuilder.Add('-p:RunAnalyzersDuringBuild=false')
        }
        $buildBuilder.Add(([ordered]@{
                    Name      = 'package-products-release'
                    Arguments = $packageProductBuildArgumentBuilder.ToImmutable()
                }).AsReadOnly())
    }
    $builds = $buildBuilder.ToImmutable()
    if ($builds.Length -gt 0) {
        Invoke-SharpProofTimedPhase -Name 'build-prerequisites' `
            -Timings $phaseTimings -RecordOnFailure -Action {
            if ($Configuration -ceq 'Release' -and $builds.Length -eq 2) {
                # The test harness builds the complete Release dependency
                # closure. Wait for it before building the empty Verifier
                # root, whose package payload consumes those outputs.
                $harnessBuilds = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
                $productBuilds = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
                foreach ($build in $builds) {
                    if ($build.Name -eq 'test-harness-release') { $harnessBuilds.Add($build) }
                    if ($build.Name -eq 'package-products-release') { $productBuilds.Add($build) }
                }
                Invoke-RequiredBuilds -Builds ($harnessBuilds.ToImmutable())
                Invoke-RequiredBuilds -Builds ($productBuilds.ToImmutable())
            }
            else {
                Invoke-RequiredBuilds -Builds $builds
            }
        }
    }

    & (Join-Path $PSScriptRoot 'Export-SharpProofEmbeddedSymbols.ps1') -RepositoryRoot $repositoryRoot -Configuration $Configuration
    if ($Configuration -ne 'Release') {
        & (Join-Path $PSScriptRoot 'Export-SharpProofEmbeddedSymbols.ps1') -RepositoryRoot $repositoryRoot -Configuration Release
    }
    if ([string]::IsNullOrWhiteSpace($PackageSource)) {
        $packagePackFilter = Join-Path $repositoryRoot ('.sharpproof-package-pack-' + [Guid]::NewGuid().ToString('N') + '.slnf')
        try {
            ([ordered]@{
                solution = ([ordered]@{
                        path     = 'SharpProof.slnx'
                        projects = $packageProductProjects
                    }).AsReadOnly()
            }).AsReadOnly() | ConvertTo-Json -Depth 4 |
                Set-Content -LiteralPath $packagePackFilter -Encoding utf8NoBOM
            Invoke-SharpProofTimedPhase -Name 'pack' `
                -Timings $phaseTimings -RecordOnFailure -Action {
                Invoke-SharpProofRequiredDotnet `
                    -Arguments @(
                    'pack', $packagePackFilter, '-c', 'Release',
                    '--no-restore', '--no-build', '--nologo',
                    '/nodeReuse:false', '--output', $feed,
                    '/p:GeneratePackageOnBuild=false') `
                    -TimeoutSeconds $TimeoutSeconds `
                    -Quiet:$Quiet
            }
        }
        finally {
            if (Test-Path -LiteralPath $packagePackFilter) {
                Remove-Item -LiteralPath $packagePackFilter -Force
            }
        }
    }

    function Get-SharpProofHistoricalFilterMilliseconds {
        param([Parameter(Mandatory = $true)][AllowEmptyString()][string]$Filter)

        $historyFilters = if ($TestFilter -ceq $canonicalPackageFilter) {
            , [Collections.Immutable.ImmutableArray]::Create[string]("($TestFilter)&($Filter)", $Filter)
        }
        else {
            , [Collections.Immutable.ImmutableArray]::Create[string]($Filter)
        }
        foreach ($historyFilter in $historyFilters) {
            if ($priorFilterMilliseconds.ContainsKey($historyFilter)) {
                return [long]$priorFilterMilliseconds[$historyFilter]
            }
        }
        return $null
    }

    function Get-SharpProofPackageShardFilter {
        param([Parameter(Mandatory = $true)][AllowEmptyString()][string]$Filter)

        if ($TestFilter -ceq $canonicalPackageFilter) {
            return "($TestFilter)&($Filter)"
        }
        return $Filter
    }

    $shardBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
    $partitionEvidence = ''
    $partitionDiscoveredTestsPath = ''
    if (-not $useDefaultShardPlan) {
        $shardBuilder.Add(([ordered]@{
                    Name                  = 'selected'
                    Filter                = Get-SharpProofPackageShardFilter ($TestFilter)
                    EstimatedMilliseconds =
                    $(if ($priorFilterMilliseconds.ContainsKey($TestFilter)) {
                            [long]$priorFilterMilliseconds[$TestFilter]
                        }
                        else {
                            1L
                        })
                }).AsReadOnly())
    }
    else {
        if ([string]::IsNullOrWhiteSpace($testAssembly)) {
            $testAssembly = Get-SharpProofTestAssemblyPath `
                -ProjectPath $testProject `
                -Configuration $Configuration
        }
        $discoveryMinimumCounts = ([ordered]@{
                $workerClass           = 40
                $packageLayoutClass    = 15
                $verifierDefaultsClass = 4
            }).AsReadOnly()
        $discoveryDescriptions = ([ordered]@{
                $workerClass           = 'Worker MSBuild integration'
                $packageLayoutClass    = 'package-layout'
                $verifierDefaultsClass = 'verifier-package defaults'
            }).AsReadOnly()
        if ($PackagePartitionCount -gt 1) {
            # Run NUnit XML + FQN discovery once and reuse the listing for both
            # class-method bucketing and partition planning.
            $partitionEvidence = if ($coverageEnabled) { Join-Path $resolvedCoverageResults 'partition-evidence' } else { Join-Path $repositoryRoot "artifacts/package-partitions/$PackagePartition" }
            [IO.Directory]::CreateDirectory($partitionEvidence) | Out-Null
            $settings = Join-Path $partitionEvidence 'discovery.runsettings'
            '<RunSettings><NUnit><DumpXmlTestDiscovery>true</DumpXmlTestDiscovery></NUnit></RunSettings>' | Set-Content -LiteralPath $settings -Encoding utf8NoBOM
            $partitionDiscoveredTestsPath = Join-Path $partitionEvidence 'discovered-tests.txt'
            Invoke-SharpProofRequiredDotnet -Arguments @('vstest', $testAssembly, '/ListFullyQualifiedTests', ('/Settings:' + $settings), ('/ListTestsTargetPath:' + $partitionDiscoveredTestsPath)) -TimeoutSeconds $TimeoutSeconds -Quiet:$Quiet | Out-Host
            Copy-Item -LiteralPath (Join-Path (Split-Path -Parent $testAssembly) ('Dump/D_' + [IO.Path]::GetFileName($testAssembly) + '.dump')) -Destination (Join-Path $partitionEvidence 'discovery.dump')
            $discoveredMethods = Get-SharpProofPackageMethodsFromDiscovery `
                -FullyQualifiedNames @(Get-Content -LiteralPath $partitionDiscoveredTestsPath) `
                -ClassNames @($workerClass, $packageLayoutClass, $verifierDefaultsClass) `
                -MinimumCounts $discoveryMinimumCounts `
                -Descriptions $discoveryDescriptions
        }
        else {
            $discoveredMethods = Get-DiscoveredTestMethods `
                -Assembly $testAssembly `
                -ClassNames @($workerClass, $packageLayoutClass, $verifierDefaultsClass) `
                -MinimumCounts $discoveryMinimumCounts `
                -Descriptions $discoveryDescriptions
        }
        $workerMethods = $discoveredMethods[$workerClass]
        $threeTargetWorkerMethod =
        'ThreeTargetAbsoluteSarifSurvivesSerialInitialAndParallelIncrementalAndCleanBuilds'
        New-Variable -Name threeTargetWorkerHistoryNames -Option Constant -Value (
            [System.Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@(
                    $threeTargetWorkerMethod,
                    'ThreeTargetAbsoluteSarifSurvivesSerialIncrementalAndCleanBuilds')))
        # This test performs one serial initial build followed by parallel
        # incremental and clean builds. At the normal wide package wave,
        # keeping it in a worker bucket lets its analyzer CPU compete with
        # every other worker and creates the tail. Reserve a bounded slice at
        # every useful multi-lane width; retain the bucketed path for 1-3
        # lanes where it would consume the wave.
        $isolateThreeTargetWorker =
        $parallelism -ge 4 -and
        $workerMethods -contains $threeTargetWorkerMethod
        $bucketWorkerMethodBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
        foreach ($method in $workerMethods) {
            if (-not $isolateThreeTargetWorker -or $method -cne $threeTargetWorkerMethod) {
                $bucketWorkerMethodBuilder.Add($method)
            }
        }
        $bucketWorkerMethods = $bucketWorkerMethodBuilder.ToImmutable()
        # Keep one worker bucket per available lane. Nested fixture workers
        # are charged separately through each shard's Slots reservation, so
        # reducing the bucket count only makes the heavy integration methods
        # share a process and creates a longer tail.
        $workerShardLimit = [Math]::Max(1, $parallelism)
        $workerShardCount = [Math]::Min(
            $bucketWorkerMethods.Count,
            $workerShardLimit)
        # Method durations include analyzer and nested-MSBuild contention, so
        # historical LPT is not always a better CI-width plan.  Build both
        # deterministic count-balanced and historical plans, and use history
        # only when it predicts a materially shorter worker tail.  Wider
        # containers retain the historical plan because their extra lanes make
        # those samples useful and the existing wide-wave tuning depends on it.
        $countBalancedBuckets = New-SharpProofWeightedBuckets `
            -Methods $bucketWorkerMethods `
            -HistoricalMilliseconds ([Collections.Immutable.ImmutableDictionary[string, long]]::Empty) `
            -DefaultMilliseconds 1L `
            -BucketCount $workerShardCount
        $weightedBuckets = New-SharpProofWeightedBuckets `
            -Methods $bucketWorkerMethods `
            -HistoricalMilliseconds $priorMethodMilliseconds `
            -DefaultMilliseconds 1L `
            -BucketCount $workerShardCount
        $countMaximum = Get-SharpProofBucketMaximum `
            -Buckets $countBalancedBuckets `
            -HistoricalMilliseconds $priorMethodMilliseconds `
            -DefaultMilliseconds 1L
        $weightedMaximum = Get-SharpProofBucketMaximum `
            -Buckets $weightedBuckets `
            -HistoricalMilliseconds $priorMethodMilliseconds `
            -DefaultMilliseconds 1L
        $workerBuckets = if ($parallelism -le 4) {
            if ($weightedMaximum + 1000L -lt $countMaximum) {
                , $weightedBuckets
            }
            else {
                , $countBalancedBuckets
            }
        }
        else {
            , $weightedBuckets
        }
        $packageLayoutMethods = $discoveredMethods[$packageLayoutClass]
        $packageLayoutFilter = "FullyQualifiedName~$packageLayoutClass"
        $defaultPackageLayoutMethodMilliseconds =
        if ($null -ne ($packageLayoutHistoricalMilliseconds =
                Get-SharpProofHistoricalFilterMilliseconds `
                    $packageLayoutFilter)) {
            [long][Math]::Max(
                1,
                [Math]::Ceiling(
                    [long]$packageLayoutHistoricalMilliseconds /
                    [double]$packageLayoutMethods.Count))
        }
        else {
            # A fresh CI-width run has no method history. The layout
            # host launches nested MSBuild processes and is substantially
            # heavier than a single worker method; give it a conservative
            # one-second estimate so it starts before the exclusive
            # postflight shards instead of becoming a cold-start tail.
            if ($parallelism -le 4) { 1000L } else { 1L }
        }
        # Split the layout fixture only on wider waves. Two hosts let the
        # uneven restore/build methods overlap while each host retains its
        # four-worker NUnit pool; a four-lane wave keeps one host so it does
        # not serialize two full pools or duplicate package-cache startup.
        $packageLayoutBucketCount = if ($parallelism -ge 8) { 2 } else { 1 }
        $packageLayoutBuckets = New-SharpProofWeightedBuckets `
            -Methods $packageLayoutMethods `
            -HistoricalMilliseconds $priorPackageLayoutMethodMilliseconds `
            -DefaultMilliseconds $defaultPackageLayoutMethodMilliseconds `
            -BucketCount $packageLayoutBucketCount
        New-Variable -Name fixtureClasses -Option Constant -Value (
            [System.Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@(
                    'CompilerCaptureFreshnessControlTests',
                    'CompilerCaptureFreshnessRegressionTests',
                    'CompilerProbeInputConsistencyTests|CompilerProbeSnapshotTests|SarifProjectionTests|CallPreconditionReportingTests|VerifierDiagnosticTransportTests|LauncherArgumentTests|LauncherWorkflowTests|LauncherResultPresentationTests|RefutedContractDiagnosticTests|RuntimeEnvironmentIsolationTests|StampContractsExportTests|OutOfProcessTaskBridgeTests|CrossPlatformConsumerCompatibilityTests|BuildTaskLocalizationTests|RuntimeGuardTests',
                    'NaNPublicBuildWorkflowAuditTests',
                    'VerifierPackageDefaultsTests',
                    'VerificationPublicationNullArgumentTests',
                    'PublicationRuntimeProtectionTests',
                    'FinalCompilationProbeTests')))
        $plannedFixtureBuilder = [Collections.Immutable.ImmutableHashSet]::CreateBuilder[string](
            [StringComparer]::Ordinal)
        foreach ($name in @($workerClass, $packageLayoutClass,
                'SharpProof.Package.Test.BuildTaskTests')) {
            [void]$plannedFixtureBuilder.Add($name)
        }
        foreach ($group in $fixtureClasses) {
            foreach ($name in ($group -split '\|')) {
                [void]$plannedFixtureBuilder.Add("SharpProof.Package.Test.$name")
            }
        }
        $plannedFixtures = $plannedFixtureBuilder.ToImmutable()
        # Inspect metadata without loading fixture dependencies into PowerShell's
        # runtime. Package fixtures follow the <Name>Tests naming convention.
        $fixtureStream = [IO.File]::OpenRead($testAssembly)
        $fixturePeReader = [Reflection.PortableExecutable.PEReader]::new($fixtureStream)
        try {
            $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader(
                $fixturePeReader, [Reflection.Metadata.MetadataReaderOptions]::None)
            foreach ($handle in $metadata.TypeDefinitions) {
                $definition = $metadata.GetTypeDefinition($handle)
                $namespace = $metadata.GetString($definition.Namespace)
                $name = $metadata.GetString($definition.Name)
                if ($namespace -ceq 'SharpProof.Package.Test' -and $name.EndsWith('Tests', [StringComparison]::Ordinal)) {
                    $fullName = "$namespace.$name"
                    if (-not $plannedFixtures.Contains($fullName)) {
                        throw "Package fixture is missing from the default shard plan: $fullName"
                    }
                }
            }
        }
        finally {
            $fixturePeReader.Dispose()
            $fixtureStream.Dispose()
        }
        foreach ($fixtureClass in $fixtureClasses) {
            $classNames = [Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]($fixtureClass -split '\|'))
            $classFilters = [Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@($classNames | ForEach-Object {
                        "FullyQualifiedName~SharpProof.Package.Test.$_"
                    }))
            $filter = $classFilters -join '|'
            $estimatedMilliseconds =
            Get-SharpProofHistoricalFilterMilliseconds $filter
            if ($null -eq $estimatedMilliseconds) {
                # Retain the individual-class lookup for timing files written
                # by older schedulers and fixture-specific test runs.
                $estimatedMilliseconds = [long](@($classFilters |
                            ForEach-Object {
                                if ($priorFilterMilliseconds.ContainsKey($_)) {
                                    [long]$priorFilterMilliseconds[$_]
                                }
                                else {
                                    1L
                                }
                            } | Measure-Object -Sum).Sum)
            }
            # Keep the shard directory short enough for TRX and coverage
            # output paths on Linux filesystems. The first fixture groups
            # several small classes, so its filter is intentionally long.
            $fixtureName = if ($classNames.Count -gt 1) {
                'fixture-core'
            }
            else {
                'fixture-' + $fixtureClass.ToLowerInvariant()
            }
            $shardBuilder.Add(([ordered]@{
                        Name                  = $fixtureName
                        Filter                = Get-SharpProofPackageShardFilter ($filter)
                        EstimatedMilliseconds = $estimatedMilliseconds
                        # FinalCompilationProbeTests runs up to four NUnit children
                        # concurrently, each launching an MSBuild process. Charge
                        # those internal workers to the outer wave scheduler so they
                        # do not consume untracked CPU alongside every worker shard.
                        Slots                 = if ($fixtureClass -ceq 'FinalCompilationProbeTests') {
                            [Math]::Min(4, $parallelism)
                        }
                        else {
                            1
                        }
                        ChildPool             = $fixtureClass -ceq 'FinalCompilationProbeTests'
                    }).AsReadOnly())
        }
        $shardBuilder.Add(([ordered]@{
                    Name                  = 'fixture-parameter-guards'
                    Filter                = Get-SharpProofPackageShardFilter 'FullyQualifiedName~SharpProof.TestSupport.ParameterGuardContractTests'
                    EstimatedMilliseconds = 1L
                    Slots                 = 1
                }).AsReadOnly())
        $buildTaskFilter = 'FullyQualifiedName~SharpProof.Package.Test.BuildTaskTests'
        $shardBuilder.Add(([ordered]@{
                    Name                  = 'postflight-buildtask'
                    Filter                = Get-SharpProofPackageShardFilter ($buildTaskFilter)
                    EstimatedMilliseconds =
                    $(if ($null -ne ($historicalMilliseconds =
                                Get-SharpProofHistoricalFilterMilliseconds `
                                    $buildTaskFilter)) {
                            $historicalMilliseconds
                        }
                        else {
                            10000L
                        })
                    # BuildTaskTests needs a fresh dotnet test host.
                    Slots                 = 1
                    Exclusive             = $true
                }).AsReadOnly())
        foreach ($bucket in $packageLayoutBuckets) {
            $filter = @($bucket.Methods | ForEach-Object {
                    "FullyQualifiedName~$packageLayoutClass.$_"
                }) -join '|'
            $shardBuilder.Add(([ordered]@{
                        Name                  = 'package-layout-' + ($bucket.Index + 1).ToString(
                            'D2', [Globalization.CultureInfo]::InvariantCulture)
                        Filter                = Get-SharpProofPackageShardFilter ($filter)
                        EstimatedMilliseconds =
                        $(if ($null -ne ($historicalMilliseconds =
                                    Get-SharpProofHistoricalFilterMilliseconds $filter)) {
                                $historicalMilliseconds
                            }
                            else {
                                $bucket.EstimatedMilliseconds
                            })
                        # PackageLayoutSmokeTests enables NUnit child parallelism up
                        # to four workers. Charge that nested pool to the outer
                        # scheduler so the package-layout host does not oversubscribe
                        # the integration-test wave alongside worker shards.
                        Slots                 = [Math]::Min(4, $parallelism)
                        ChildPool             = $true
                    }).AsReadOnly())
        }
        foreach ($bucket in @($workerBuckets | Where-Object {
                    $_.Methods.Count -gt 0
                })) {
            $shardBuilder.Add(([ordered]@{
                        Name                  = 'worker-' + ($bucket.Index + 1).ToString(
                            'D2', [Globalization.CultureInfo]::InvariantCulture)
                        Filter                = Get-SharpProofPackageShardFilter (@($bucket.Methods | ForEach-Object {
                                    "FullyQualifiedName~$workerClass.$_"
                                }) -join '|')
                        EstimatedMilliseconds = $bucket.EstimatedMilliseconds
                        Slots                 = 1
                    }).AsReadOnly())
        }
        if ($isolateThreeTargetWorker) {
            $threeTargetEstimatedMilliseconds = 1L
            foreach ($historyName in $threeTargetWorkerHistoryNames) {
                if ($priorMethodMilliseconds.ContainsKey($historyName)) {
                    $threeTargetEstimatedMilliseconds =
                    [long]$priorMethodMilliseconds[$historyName]
                    break
                }
            }
            $shardBuilder.Add(([ordered]@{
                        Name                  = 'worker-three-target'
                        Filter                = Get-SharpProofPackageShardFilter ("FullyQualifiedName~$workerClass.$threeTargetWorkerMethod")
                        EstimatedMilliseconds = $threeTargetEstimatedMilliseconds
                        # The test performs a complete analyzer pass for each
                        # framework. Reserve a bounded lane slice while allowing the
                        # independent worker shards to overlap its work.
                        Slots                 = [Math]::Min(3, $parallelism)
                    }).AsReadOnly())
        }
    }

    if ([string]::IsNullOrWhiteSpace($testAssembly) -and
        -not $coverageEnabled) {
        $testAssembly = Get-SharpProofTestAssemblyPath `
            -ProjectPath $testProject `
            -Configuration $Configuration
    }

    if ($PackagePartitionCount -gt 1) {
        $universe = @(Read-SharpProofPackageDiscovery -Dump (Join-Path $partitionEvidence 'discovery.dump') -Filter $TestFilter)
        $partitionFilters = @(Get-SharpProofPackagePartitionFilters -Cases $universe -Partition $PackagePartition -Count $PackagePartitionCount -Seconds $caseSeconds)
        if ($partitionFilters.Count -eq 0) { throw 'Package partition selected no cases.' }
        $partitionFilter = $partitionFilters -join '|'
        # List every shard's share of the partition at once; one listing is a
        # second of mostly testhost startup, and they ran one after another.
        $listings = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
        foreach ($shard in $shardBuilder) {
            $listings.Add(([ordered]@{
                        Name    = $shard.Name
                        Filter  = "($($shard.Filter))&($partitionFilter)"
                        Listing = Join-Path $partitionEvidence ($shard.Name + '.txt')
                    }).AsReadOnly())
        }
        $prepareListing = {
            param([object]$entry)
            return ([ordered]@{
                    Arguments = @('vstest', $testAssembly, '/ListFullyQualifiedTests', ('/ListTestsTargetPath:' + $entry.Listing), ('/TestCaseFilter:' + $entry.Filter))
                }).AsReadOnly()
        }.GetNewClosure()
        $listingRun = Invoke-SharpProofParallelDotnetTests -Tests $listings.ToImmutable() -RepositoryRoot $repositoryRoot `
            -Parallelism $parallelism -TimeoutSeconds $TimeoutSeconds -Prepare $prepareListing -Label 'Package listing' -Quiet
        if ($listingRun.Failures.Length -ne 0) { throw "Package partition listing failed: $($listingRun.Failures -join ' ')" }
        $secondsByName = [Collections.Generic.Dictionary[string, long]]::new([StringComparer]::Ordinal)
        foreach ($case in $universe) {
            $secondsByName[$case.name] = Get-SharpProofPackageCaseSeconds $caseSeconds $case.method $case.name
        }
        $partitionShards = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
        for ($index = 0; $index -lt $shardBuilder.Count; $index++) {
            $shard = $shardBuilder[$index]
            $listed = @(Get-Content -LiteralPath $listings[$index].Listing)
            $caseCount = $listed.Count
            if ($caseCount -eq 0) { continue }
            $copy = [ordered]@{}
            foreach ($entry in $shard.GetEnumerator()) { $copy[$entry.Key] = $entry.Value }
            $copy['Filter'] = $listings[$index].Filter
            # The estimate only orders the start: the longest shards of this
            # partition first, so none of them is left to run alone at the end.
            $copy['EstimatedMilliseconds'] = 1000L * [long](@($listed | ForEach-Object {
                        if ($secondsByName.ContainsKey($_)) { $secondsByName[$_] } else { 1L }
                    }) | Measure-Object -Sum).Sum
            # A partition often holds one or two cases of a fixture whose slots
            # reserve a four-worker NUnit pool; such a shard would otherwise wait
            # for an idle container and then run nearly alone.
            if ($copy.Contains('ChildPool') -and [bool]$copy['ChildPool']) {
                $copy['Slots'] = [Math]::Min([int]$copy['Slots'], $caseCount)
            }
            $partitionShards.Add($copy.AsReadOnly())
        }
        $shards = $partitionShards.ToImmutable()
    }
    else {
        $shards = $shardBuilder.ToImmutable()
    }

    # Start high-resource shards first so reserved lanes overlap their tails
    # instead of leaving the containment process as the final wave.
    $orderedShardBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
    foreach ($orderedShard in ($shards | Sort-Object `
            @{ Expression     = {
                    $slots = if ((($_ -is [Collections.IDictionary] -and $_.Keys -contains 'Slots') -or ($_ -isnot [Collections.IDictionary] -and $_.PSObject.Properties.Name -contains 'Slots'))) {
                        [long]$_.Slots
                    }
                    elseif ((($_ -is [Collections.IDictionary] -and $_.Keys -contains 'Exclusive') -or ($_ -isnot [Collections.IDictionary] -and $_.PSObject.Properties.Name -contains 'Exclusive')) -and
                        [bool]$_.Exclusive) {
                        [long]$parallelism
                    }
                    else {
                        1L
                    }
                    [long]$_.EstimatedMilliseconds * $slots
                }; Descending = $true
            }, `
            @{ Expression = { [long]$_.EstimatedMilliseconds }; Descending = $true }, `
            @{ Expression = { [string]$_.Name }; Descending = $false }) ) {
        $orderedShardBuilder.Add($orderedShard)
    }
    $orderedShards = $orderedShardBuilder.ToImmutable()
    $testPhase = [Diagnostics.Stopwatch]::StartNew()
    $preparePackageTest = {
        param([object]$shard)

        $nextIsExclusive =
        (($shard -is [Collections.IDictionary] -and $shard.Keys -contains 'Exclusive') -or ($shard -isnot [Collections.IDictionary] -and $shard.PSObject.Properties.Name -contains 'Exclusive')) -and
        [bool]$shard.Exclusive
        $environmentBuilder = [Collections.Immutable.ImmutableDictionary]::CreateBuilder[string, object]([StringComparer]::OrdinalIgnoreCase)
        $environmentBuilder.Add('SHARPPROOF_PACKAGE_SOURCE', $feed)
        # Each fixture reuses a single per-process VBCSCompiler pipe and shuts
        # it down deterministically in PackagedProductFeedLifecycle teardown,
        # avoiding both cold compiler startups and lingering per-workspace servers.
        $isolatedOutput = ''
        if ($coverageEnabled) {
            $isolatedOutput = New-SharpProofIsolatedTestOutput `
                -SourceDirectory (Join-Path $repositoryRoot (
                    'artifacts/bin/SharpProof.Package.IntegrationTests/' + $Configuration +
                    '/net10.0')) `
                -DestinationDirectory (Join-Path `
                    $isolatedOutputRoot (
                    $shard.Name + '/' + $Configuration + '/net10.0'))
        }
        $directVstest = -not $coverageEnabled -and
        -not $nextIsExclusive
        if ($directVstest) {
            $environmentBuilder.Add('DOTNET_HOST_PATH', $resolvedDotnetHost)
        }
        $argumentBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
        if ($directVstest) {
            $argumentBuilder.AddRange([string[]]@('vstest', $testAssembly))
        }
        else {
            $argumentBuilder.AddRange([string[]]@(
                    'test', $testProject, '-c', $Configuration,
                    '--no-build', '--no-restore'))
        }
        if (-not $directVstest -and
            -not [string]::IsNullOrWhiteSpace($isolatedOutput)) {
            $argumentBuilder.Add('-p:OutDir=' + $isolatedOutput + '/')
        }
        if ($directVstest) {
            $argumentBuilder.Add('/TestCaseFilter:' + $shard.Filter)
            $argumentBuilder.Add('/logger:console;verbosity=minimal')
            $argumentBuilder.Add("/logger:trx;LogFilePrefix=$($shard.Name)")
            $argumentBuilder.Add('/ResultsDirectory:' + (
                    Join-Path $results $shard.Name))
        }
        else {
            $argumentBuilder.AddRange([string[]]@(
                    '--filter', $shard.Filter,
                    '--logger', 'console;verbosity=minimal',
                    '--logger', "trx;LogFilePrefix=$($shard.Name)",
                    '--results-directory', (Join-Path $results $shard.Name)))
        }
        $coverageArguments = Add-SharpProofCoverageArguments `
            -ImmutableArguments $argumentBuilder.ToImmutable() `
            -Enabled $coverageEnabled `
            -Settings $resolvedCoverageSettings
        $arguments = $coverageArguments
        if ((Test-SharpProofConcurrencyCoordinationEnabled) -and
            (Get-SharpProofActiveLeaseCount -Kind 'job') -ge 2) {
            $shardWorkerSlots = if ((($shard -is [Collections.IDictionary] -and $shard.Keys -contains 'Slots') -or ($shard -isnot [Collections.IDictionary] -and $shard.PSObject.Properties.Name -contains 'Slots'))) {
                [Math]::Min(4, [Math]::Max(1, [int]$shard.Slots))
            }
            else {
                [Math]::Min(4, [Math]::Max(1, $parallelism))
            }
            $arguments = Add-SharpProofNUnitWorkerArguments `
                -Arguments ([string[]]@($coverageArguments)) `
                -Workers $shardWorkerSlots
        }
        return ([ordered]@{
                Arguments   = $arguments
                Environment = $environmentBuilder.ToImmutable()
            }).AsReadOnly()
    }.GetNewClosure()
    $testRun = Invoke-SharpProofParallelDotnetTests `
        -Tests $orderedShards `
        -RepositoryRoot $repositoryRoot `
        -Parallelism $parallelism `
        -TimeoutSeconds $TimeoutSeconds `
        -Prepare $preparePackageTest `
        -Label 'Package test' `
        -Quiet:$Quiet
    $shardTimings = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
    foreach ($result in @($testRun.Completed)) {
        $shardTimings.Add(([ordered]@{
                    name                = $result.Test.Name
                    filter              = $result.Test.Filter
                    elapsedMilliseconds = $result.ElapsedMilliseconds
                    exitCode            = $result.ExitCode
                }).AsReadOnly())
    }
    $failureBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
    foreach ($failure in @($testRun.Completed | Where-Object {
                $_.ExitCode -ne 0
            })) {
        $failureBuilder.Add(
            "$($failure.Test.Name) exited $($failure.ExitCode): " +
            $failure.Test.Filter)
    }
    $testPhase.Stop()
    $phaseTimings.Add(([ordered]@{
                name                = 'test-shards'
                elapsedMilliseconds = [long]$testPhase.Elapsed.TotalMilliseconds
            }).AsReadOnly())

    $campaign.Stop()
    $workerMethodTimings = Get-TestMethodTimings `
        -ResultsRoot $results `
        -ClassName $workerClass
    $packageLayoutMethodTimings = Get-TestMethodTimings `
        -ResultsRoot $results `
        -ClassName $packageLayoutClass
    foreach ($entry in $workerMethodTimings) {
        Set-SharpProofTimingEstimate -Estimates $priorMethodMillisecondsBuilder -Name ([string]$entry.name) -Milliseconds ([long]$entry.elapsedMilliseconds)
    }
    foreach ($entry in $packageLayoutMethodTimings) {
        Set-SharpProofTimingEstimate -Estimates $priorPackageLayoutMethodMillisecondsBuilder -Name ([string]$entry.name) -Milliseconds ([long]$entry.elapsedMilliseconds)
    }
    foreach ($entry in $shardTimings) {
        Set-SharpProofTimingEstimate -Estimates $priorFilterMillisecondsBuilder -Name ([string]$entry.filter) -Milliseconds ([long]$entry.elapsedMilliseconds)
    }
    $priorMethodMilliseconds = $priorMethodMillisecondsBuilder.ToImmutable()
    $priorPackageLayoutMethodMilliseconds = $priorPackageLayoutMethodMillisecondsBuilder.ToImmutable()
    $priorFilterMilliseconds = $priorFilterMillisecondsBuilder.ToImmutable()
    $temporaryTiming =
    $timingOutput + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
    ([ordered]@{
        schemaVersion            = 1
        command                  = 'package-tests'
        configuration            = $Configuration
        fast                     = [bool]$Fast
        parallelism              = $parallelism
        totalElapsedMilliseconds = [long]$campaign.Elapsed.TotalMilliseconds
        phases                   = $phaseTimings.ToImmutable()
        shards                   = [Collections.Immutable.ImmutableArray]::CreateRange[object]([object[]]@($shardTimings.ToImmutable() | Sort-Object { $_.name }))
        workerMethods            = $workerMethodTimings
        packageLayoutMethods     = $packageLayoutMethodTimings
        scheduler                = ([ordered]@{
                workerMethods            = [Collections.Immutable.ImmutableArray]::CreateRange[object]([object[]]@(
                        $priorMethodMilliseconds.GetEnumerator() |
                            ForEach-Object {
                                ([ordered]@{
                                    name                = [string]$_.Key
                                    elapsedMilliseconds = [long]$_.Value
                                }).AsReadOnly()
                            } | Sort-Object { $_.name }))
                    packageLayoutMethods = [Collections.Immutable.ImmutableArray]::CreateRange[object]([object[]]@(
                            $priorPackageLayoutMethodMilliseconds.GetEnumerator() |
                                ForEach-Object {
                                    ([ordered]@{
                                        name                = [string]$_.Key
                                        elapsedMilliseconds = [long]$_.Value
                                    }).AsReadOnly()
                                } | Sort-Object { $_.name }))
                        filters          = [Collections.Immutable.ImmutableArray]::CreateRange[object]([object[]]@(
                                $priorFilterMilliseconds.GetEnumerator() |
                                    ForEach-Object {
                                        ([ordered]@{
                                            filter              = [string]$_.Key
                                            elapsedMilliseconds = [long]$_.Value
                                        }).AsReadOnly()
                                    } | Sort-Object { $_.filter }))
                        }).AsReadOnly()
                }).AsReadOnly() | ConvertTo-Json -Depth 5 |
                    Set-Content -LiteralPath $temporaryTiming -Encoding utf8NoBOM
    Move-Item -LiteralPath $temporaryTiming -Destination $timingOutput -Force

    $failures = $failureBuilder.ToImmutable()
    if ($failures.Length -ne 0) {
        throw "Package test shards failed:`n$($failures -join "`n")"
    }
    if (-not $Quiet) {
        Write-Host (
            "Package tests passed in $($shards.Count) isolated shard(s) " +
            "with parallelism $parallelism.")
        Write-Host "Timing evidence: $timingOutput"
    }
}
finally {
    if ([IO.Directory]::Exists($root)) {
        [IO.Directory]::Delete($root, $true)
    }
    Remove-SharpProofOwnedDirectory -Directory $isolatedOutputRoot
}
