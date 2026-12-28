[CmdletBinding()]
param(
    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Debug',

    [switch]$NoBuild,

    [switch]$Fast,

    [switch]$Quiet,

    [switch]$ArchitectureOnly,

    [int]$TimeoutSeconds,

    [string]$TestFilter = '',

    [ValidateSet('All', 'Remaining', 'Gates')]
    [string]$SemanticCohort = 'All',

    [string]$TestResultsDirectory = '',

    [string]$CoverageSettings = '',

    [string]$CoverageResultsDirectory = '',

    [switch]$AttributesCollectedSeparately,

    # Coverage may split the original corpus selection into snapshot workflows
    # and its complete complement. ProjectsA and ProjectsB partition the
    # Projects group, and WorkerA4 and WorkerB partition Worker.
    # Legacy groups and All preserve the existing local task selections.
    [ValidateSet('All', 'GatesCorpus', 'GatesCorpusA', 'GatesCorpusB', 'GatesShards', 'GatesShardsWithFuzz',
        'GatesRepositoryCI', 'GatesShardsCI',
        'Worker', 'WorkerA', 'WorkerA4', 'WorkerB', 'Projects', 'ProjectsA', 'ProjectsB', 'ProjectsWithoutFuzz')]
    [string]$TaskGroup = 'All'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
. (Join-Path $PSScriptRoot 'SharpProof.SemanticBuildPlan.ps1')

$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
Import-Module (Join-Path `
        $PSScriptRoot 'SharpProof.ContainerExecution.psm1') -Force
Assert-SharpProofContainer `
    'Semantic test sharding requires the canonical Linux container.'
Assert-SharpProofTestSwitches -Fast:$Fast -NoBuild:$NoBuild

$TimeoutSeconds = Resolve-SharpProofSolutionTestTimeoutSeconds `
    -RepositoryRoot $repositoryRoot `
    -TimeoutSeconds $TimeoutSeconds `
    -WasSpecified $PSBoundParameters.ContainsKey('TimeoutSeconds')
$parallelism = Get-SharpProofSemanticTestParallelism `
    -RepositoryRoot $repositoryRoot
$semanticSolutionFilter = Join-Path `
    $repositoryRoot 'SharpProof.Semantic.Tests.slnf'
$semanticSolution = Get-Content -LiteralPath $semanticSolutionFilter -Raw |
    ConvertFrom-Json
$semanticProjects = [Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@($semanticSolution.solution.projects |
            ForEach-Object { ([string]$_).Replace('\', '/') }))
$gatesProject = 'tests/SharpProof.Gates.Tests/SharpProof.Gates.Tests.csproj'
$partitionFilter = ''
if ($SemanticCohort -ne 'All') {
    if ($TestFilter -cne 'TestCategory!=Performance&TestCategory!=Coverage&TestCategory!=Corpus') {
        throw 'Canonical partitions require the unchanged canonical test filter.'
    }
    if ($ArchitectureOnly -or
        -not [string]::IsNullOrWhiteSpace($CoverageSettings) -or
        -not [string]::IsNullOrWhiteSpace($CoverageResultsDirectory) -or
        [string]::IsNullOrWhiteSpace($TestResultsDirectory)) {
        throw 'Canonical partitioning requires retained TRX results and does not support coverage or architecture-only selection.'
    }
    if (@($semanticProjects | Where-Object { $_ -ceq $gatesProject }).Count -ne 1) {
        throw 'The canonical semantic project list must contain exactly one Gates project.'
    }
    $semanticProjects = [Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@($semanticProjects | Where-Object {
                if ($SemanticCohort -eq 'Gates') { $_ -ceq $gatesProject }
                else { $_ -cne $gatesProject }
            }))
    $partitionFilter = Join-Path $repositoryRoot (
        '.sharpproof-canonical-' + [Guid]::NewGuid().ToString('N') + '.slnf')
    ([ordered]@{ solution = ([ordered]@{
                path = 'SharpProof.slnx'; projects = $semanticProjects
            }).AsReadOnly()
    }).AsReadOnly() | ConvertTo-Json -Depth 4 |
        Set-Content -LiteralPath $partitionFilter -Encoding utf8NoBOM
    $semanticSolutionFilter = $partitionFilter
}
$coverageRequested =
-not [string]::IsNullOrWhiteSpace($CoverageSettings) -or
-not [string]::IsNullOrWhiteSpace($CoverageResultsDirectory)
if ($ArchitectureOnly -and $coverageRequested) {
    throw 'Architecture-only sharding does not support coverage collection.'
}
$coverage = New-SharpProofCoverageContext `
    -RepositoryRoot $repositoryRoot `
    -CoverageSettings $CoverageSettings `
    -CoverageResultsDirectory $CoverageResultsDirectory `
    -CreateResultsDirectory
$coverageEnabled = [bool]$coverage.Enabled
$resolvedCoverageSettings = [string]$coverage.Settings
$resolvedCoverageResults = [string]$coverage.Results
$isolatedOutputRoot = [string]$coverage.IsolatedOutputRoot

if ($AttributesCollectedSeparately -and -not $coverageEnabled) {
    throw 'Separate Attributes collection requires coverage collection.'
}
if ($TaskGroup -ne 'All' -and -not $coverageEnabled -and
    -not (($SemanticCohort -eq 'Remaining' -and $TaskGroup -in @('Worker', 'WorkerA', 'WorkerB', 'Projects')) -or
        ($SemanticCohort -eq 'Gates' -and $TaskGroup -in @('GatesCorpus', 'GatesShards')))) {
    throw 'Without coverage, task groups must select an existing Remaining or Gates task partition.'
}
if ($coverageEnabled -and $TaskGroup -eq 'Worker') {
    throw 'Coverage selects the Worker remainder shards as WorkerA and WorkerB.'
}
if ($coverageEnabled) {
    # Gates runs as its own task set below; its corpus verifier task reserves
    # every slot. Attributes has its own collector stage.
    # Architecture XML/DAG checks retain a separate strict noninstrumented TRX task.
    $semanticProjects = [Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@($semanticProjects | Where-Object {
                $_ -cne $gatesProject -and
                $_ -cne 'src/SharpProof.Architecture.Tests/SharpProof.Architecture.Tests.csproj' -and
                (-not $AttributesCollectedSeparately -or
                $_ -cne 'src/SharpProof.Attributes.Tests/SharpProof.Attributes.Tests.csproj')
            }))
    $partitionFilter = Join-Path $repositoryRoot (
        '.sharpproof-coverage-' + [Guid]::NewGuid().ToString('N') + '.slnf')
    ([ordered]@{ solution = ([ordered]@{
                path = 'SharpProof.slnx'; projects = $semanticProjects
            }).AsReadOnly()
    }).AsReadOnly() | ConvertTo-Json -Depth 4 |
        Set-Content -LiteralPath $partitionFilter -Encoding utf8NoBOM
    $semanticSolutionFilter = $partitionFilter
}

$timingDirectory = Join-Path $repositoryRoot 'artifacts/timings'
[IO.Directory]::CreateDirectory($timingDirectory) | Out-Null
$timingStem = 'semantic-tests-' + $Configuration.ToLowerInvariant()
$timingSuffix =
$(if ($ArchitectureOnly) { '-architecture-only' } else { '' }) +
$(if ($TaskGroup -ne 'All') { '-' + $TaskGroup.ToLowerInvariant() } else { '' }) +
$(if ($coverageEnabled) { '-coverage' } else { '' })
$canonicalTimingOutput = Join-Path $timingDirectory (
    $timingStem + $timingSuffix + '.json')
$timingOutput = Join-Path $timingDirectory (
    $timingStem + $(if ($Fast) { '-fast' } else { '' }) +
    $timingSuffix + '.json')
$priorDurationBuilder = [Collections.Immutable.ImmutableDictionary]::CreateBuilder[string, long]([StringComparer]::OrdinalIgnoreCase)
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
        $prior = Get-Content -LiteralPath $priorTimingPath -Raw |
            ConvertFrom-Json
        foreach ($task in @($prior.tasks)) {
            $elapsed = [long]$task.elapsedMilliseconds
            if ($elapsed -gt 0) {
                $priorDurationBuilder[[string]$task.name] = $elapsed
            }
        }
    }
    catch {
        Write-Warning (
            "Ignoring malformed semantic timing '$priorTimingPath': " +
            $_.Exception.Message)
    }
}

$priorDurations = $priorDurationBuilder.ToImmutable()

$mainParallelism = [Math]::Max(
    1,
    [Math]::Floor($parallelism / 2))
$architectureShardingEnabled =
$coverageEnabled -or $ArchitectureOnly -or (
    -not $coverageEnabled -and
    [string]::IsNullOrWhiteSpace($TestFilter))
# Separate project results roots also prevent cross-project VSTest collector attachment races.
$semanticProjectShardingEnabled =
$architectureShardingEnabled -and -not $ArchitectureOnly
$workerClassPrefix = 'SharpProof.Worker.Test.'
New-Variable -Name workerDedicatedClasses -Option Constant -Value (
    [System.Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@(
            'ClaimManifestBuilderTests',
            'CompilerManifestArtifactTests')))
$claimFilter =
'FullyQualifiedName~' + $workerClassPrefix + $workerDedicatedClasses[0]
$manifestFilter =
'FullyQualifiedName~' + $workerClassPrefix + $workerDedicatedClasses[1]
New-Variable -Name workerCoreClasses -Option Constant -Value (
    [System.Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@(
            'WorkerTests',
            'WorkerProgramTests',
            'CompilerCallableLowererTests'
        )))
$workerCoreFilter = @($workerCoreClasses | ForEach-Object {
        'FullyQualifiedName~' + $workerClassPrefix + $_
    }) -join '|'
$workerRemainderFilter = @(
    @($workerDedicatedClasses) + @($workerCoreClasses) |
        ForEach-Object {
            'FullyQualifiedName!~' + $workerClassPrefix + $_
        }) -join '&'
# Preserve the measured upstream class-prefix partition, with an immutable
# outer vector and immutable ordered prefix groups. The final filter is the
# complement, so every current and future remainder class selects one shard.
$workerPrefixGroupBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
$workerPrefixGroupBuilder.Add([Collections.Immutable.ImmutableArray]::Create[string]('NativeA'))
$workerPrefixGroupBuilder.Add([Collections.Immutable.ImmutableArray]::Create[string]('NativeS', 'C'))
$workerPrefixGroupBuilder.Add([Collections.Immutable.ImmutableArray]::Create[string]('W', 'T', 'G', 'F'))
$workerPrefixGroupBuilder.Add([Collections.Immutable.ImmutableArray]::Create[string]('NativeR', 'NativeW', 'NativeT', 'NativeP', 'NativeE', 'NativeM'))
$workerPrefixGroupBuilder.Add([Collections.Immutable.ImmutableArray]::Create[string]('A', 'L', 'R', 'E'))
$workerRemainderShardPrefixes = $workerPrefixGroupBuilder.ToImmutable()
$workerShardFilterBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
$workerComplementFilterBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
foreach ($prefixes in $workerRemainderShardPrefixes) {
    $includedPrefixes = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
    foreach ($prefix in $prefixes) {
        $includedPrefixes.Add('FullyQualifiedName~' + $workerClassPrefix + $prefix)
        $workerComplementFilterBuilder.Add('FullyQualifiedName!~' + $workerClassPrefix + $prefix)
    }
    $workerShardFilterBuilder.Add('(' + ($includedPrefixes.ToImmutable() -join '|') + ')')
}
$workerShardFilterBuilder.Add($workerComplementFilterBuilder.ToImmutable() -join '&')
$workerRemainderShardFilters = $workerShardFilterBuilder.ToImmutable()

$testProject = Join-Path $repositoryRoot (
    'src/SharpProof.Worker.Tests/SharpProof.Worker.Tests.csproj')
$semanticFilter = if ([string]::IsNullOrWhiteSpace($TestFilter)) {
    'TestCategory!=Performance&TestCategory!=Coverage&TestCategory!=Corpus'
}
else {
    $TestFilter
}
$claimTaskFilter = "($claimFilter)&($semanticFilter)"
$manifestTaskFilter = "($manifestFilter)&($semanticFilter)"
$workerCoreTaskFilter = "($workerCoreFilter)&($semanticFilter)"
$workerRemainderTaskFilter = "($workerRemainderFilter)&($semanticFilter)"
$checksumMethod = $workerClassPrefix +
'FixedChecksumNormalWorkerEntryTests.FrozenChecksumUsesActualDefaultNativeWorker'
$checksumTaskFilter = "($workerRemainderTaskFilter)&(FullyQualifiedName=$checksumMethod)"
if ($coverageEnabled) {
    $workerRemainderTaskFilter = [string]::Concat($workerRemainderTaskFilter, "&(FullyQualifiedName!=$checksumMethod)")
}
$workerRemainderNameBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
for ($index = 1; $index -le $workerRemainderShardFilters.Length; $index++) {
    $workerRemainderNameBuilder.Add('worker-remainder-' + $index)
}
$workerRemainderTaskNames = $workerRemainderNameBuilder.ToImmutable()
# Preserve the upstream Gates partition with immutable prefix groups and filters.
$gatesShardingEnabled =
$semanticProjectShardingEnabled -or $SemanticCohort -eq 'Gates'
$gatesClassPrefix = 'SharpProof.Gates.Test.'
$gatesCorpusClasses = [Collections.Immutable.ImmutableArray]::Create[string](
    'CorpusSnapshotWorkflowTests', 'GatesCommandWorkflowTests')
$gatesCorpusFilterBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
$gatesRemainderFilterBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
foreach ($gatesCorpusClass in $gatesCorpusClasses) {
    $gatesCorpusFilterBuilder.Add('FullyQualifiedName~' + $gatesClassPrefix + $gatesCorpusClass)
    $gatesRemainderFilterBuilder.Add('FullyQualifiedName!~' + $gatesClassPrefix + $gatesCorpusClass)
}
$gatesCorpusFilterBuilder.Add('TestCategory=Corpus')
$gatesRemainderFilterBuilder.Add('TestCategory!=Corpus')
$gatesCorpusFilter = $gatesCorpusFilterBuilder.ToImmutable() -join '|'
$unpartitionedCorpusFilter = "($gatesCorpusFilter)&($semanticFilter)"
if ($TaskGroup -in @('GatesCorpusA', 'GatesRepositoryCI')) {
    $gatesCorpusFilter = "($gatesCorpusFilter)&(FullyQualifiedName~SharpProof.Gates.Test.CorpusSnapshotWorkflowTests.)"
}
elseif ($TaskGroup -eq 'GatesCorpusB') {
    $gatesCorpusFilter = "($gatesCorpusFilter)&(FullyQualifiedName!~SharpProof.Gates.Test.CorpusSnapshotWorkflowTests.)"
}
$gatesRemainderFilter = $gatesRemainderFilterBuilder.ToImmutable() -join '&'
$gatesPrefixGroupBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
$gatesPrefixGroupBuilder.Add([Collections.Immutable.ImmutableArray]::Create[string]('NativeEffectOracleGate'))
$gatesPrefixGroupBuilder.Add([Collections.Immutable.ImmutableArray]::Create[string]('NativeEffectOracleSelection', 'CorpusGate'))
$gatesRemainderShardPrefixes = $gatesPrefixGroupBuilder.ToImmutable()
$gatesShardFilterBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
$gatesComplementFilterBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
foreach ($prefixes in $gatesRemainderShardPrefixes) {
    $includedPrefixes = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
    foreach ($prefix in $prefixes) {
        $includedPrefixes.Add('FullyQualifiedName~' + $gatesClassPrefix + $prefix)
        $gatesComplementFilterBuilder.Add('FullyQualifiedName!~' + $gatesClassPrefix + $prefix)
    }
    $gatesShardFilterBuilder.Add('(' + ($includedPrefixes.ToImmutable() -join '|') + ')')
}
$gatesShardFilterBuilder.Add($gatesComplementFilterBuilder.ToImmutable() -join '&')
$gatesRemainderShardFilters = $gatesShardFilterBuilder.ToImmutable()
$gatesRemainderNameBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
for ($index = 1; $index -le $gatesRemainderShardFilters.Length; $index++) {
    $gatesRemainderNameBuilder.Add('gates-remainder-' + $index)
}
$gatesRemainderTaskNames = $gatesRemainderNameBuilder.ToImmutable()
$taskBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
if (-not $ArchitectureOnly) {
    if ($semanticProjectShardingEnabled) {
        # Measured on 4-CPU coverage runners: only SharpProof.Analyzer.Tests
        # exhibits multi-core internal parallelism (~3.4x); the other semantic
        # test projects run single-threaded (<1.0x), so reserving 1 slot lets
        # them fill all 4 runner CPUs and schedules the heaviest projects first.
        $semanticProjectDefaults = @{
            'semantic-sharpproof.fuzz.tests'                = 112000L
            'semantic-sharpproof.frontend.tests'            = 98000L
            'semantic-sharpproof.analyzer.tests'            = 92000L
            'semantic-sharpproof.developerexperience.tests' = 84000L
            'semantic-sharpproof.tool.tests'                = 49000L
            'semantic-sharpproof.compiler.semantics.tests'  = 40000L
            'semantic-sharpproof.smt.tests'                 = 38000L
            'semantic-sharpproof.codefixes.tests'           = 25000L
            'semantic-sharpproof.testing.tests'             = 13000L
            'semantic-sharpproof.specs.tests'               = 10000L
            'semantic-sharpproof.ir.tests'                  = 7000L
            'semantic-sharpproof.dataflow.tests'            = 6000L
            'semantic-consolelogginganalyzer.tests'         = 5000L
        }
        foreach ($project in $semanticProjects) {
            if ($project -ceq $gatesProject -or $project -eq (
                    'src/SharpProof.Architecture.Tests/' +
                    'SharpProof.Architecture.Tests.csproj')) {
                continue
            }
            $taskName = 'semantic-' + (
                [IO.Path]::GetFileNameWithoutExtension(
                    $project)).ToLowerInvariant()
            $projectSlots = if ($taskName -ceq 'semantic-sharpproof.analyzer.tests') {
                [Math]::Min($parallelism, 2)
            }
            else {
                1
            }
            $projectEstimate = if ($semanticProjectDefaults.ContainsKey($taskName)) {
                [long]$semanticProjectDefaults[$taskName]
            }
            else {
                30000L
            }
            $taskBuilder.Add(([ordered]@{
                        Name                         = $taskName
                        Target                       = Join-Path $repositoryRoot $project
                        Filter                       = $semanticFilter
                        ProjectParallelism           = 0
                        IsolateOutput                = $false
                        Slots                        = $projectSlots
                        DefaultEstimatedMilliseconds = $projectEstimate
                    }).AsReadOnly())
        }
    }
    elseif ($SemanticCohort -ne 'Gates') {
        $taskBuilder.Add(
            ([ordered]@{
                Name                         = 'semantic-projects'
                Target                       = $semanticSolutionFilter
                Filter                       = $semanticFilter
                ProjectParallelism           = $mainParallelism
                IsolateOutput                = $false
                # On a four-CPU coverage runner, reserve two slots so this
                # solution can overlap independent worker shards. Other
                # coverage widths retain their existing reservation.
                Slots                        = $(if ($coverageEnabled -and $parallelism -eq 4) { 2 } elseif ($coverageEnabled) { $parallelism } else { $mainParallelism })
                DefaultEstimatedMilliseconds = $(if ($coverageEnabled -and $parallelism -eq 4) { 500000L } else { 60000L })
            }).AsReadOnly())
    }
    # The corpus task reserves the verifier pool and its host; coverage
    # reserves every slot. Other shards retain upstream process isolation.
    $gatesDescriptorBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
    # The corpus tests run one after another and leave most of a wide machine
    # idle, so a coverage run there overlaps the two halves CI runs as separate
    # jobs, each on half of the slots.
    if ($coverageEnabled -and $TaskGroup -eq 'All' -and $parallelism -ge 16) {
        foreach ($half in @(@('gates-corpus', '~'), @('gates-corpus-rest', '!~'))) {
            $gatesDescriptorBuilder.Add(([ordered]@{
                        Name                         = $half[0]
                        Filter                       = "($gatesCorpusFilter)&(FullyQualifiedName$($half[1])SharpProof.Gates.Test.CorpusSnapshotWorkflowTests.)&($semanticFilter)"
                        Slots                        = [int][Math]::Floor($parallelism / 2)
                        DefaultEstimatedMilliseconds = 250000L
                    }).AsReadOnly())
        }
    }
    else {
        $gatesDescriptorBuilder.Add(([ordered]@{
                    Name                         = 'gates-corpus'
                    Filter                       = "($gatesCorpusFilter)&($semanticFilter)"
                    Slots                        = $(if ($coverageEnabled) { $parallelism } else { [Math]::Min($parallelism, 3) })
                    DefaultEstimatedMilliseconds = 250000L
                }).AsReadOnly())
    }
    $gatesRemainderDefaults = @(150000L, 162000L, 74000L)
    for ($index = 0; $index -lt $gatesRemainderShardFilters.Length; $index++) {
        # Only gates-remainder-1 saturates multiple cores (~2.9x); remainders 2
        # and 3 are ~1x and run concurrently beside it on a 4-CPU runner.
        $gatesShardSlots = if ($coverageEnabled -and $index -eq 0) {
            [Math]::Min($parallelism, 2)
        }
        else {
            1
        }
        $gatesEstimate = if ($index -lt $gatesRemainderDefaults.Length) {
            $gatesRemainderDefaults[$index]
        }
        else {
            100000L
        }
        $gatesDescriptorBuilder.Add(([ordered]@{
                    Name                         = $gatesRemainderTaskNames[$index]
                    Filter                       = "($gatesRemainderFilter)&($semanticFilter)&$($gatesRemainderShardFilters[$index])"
                    Slots                        = $gatesShardSlots
                    DefaultEstimatedMilliseconds = $gatesEstimate
                }).AsReadOnly())
    }
    $gatesTaskDescriptors = $gatesDescriptorBuilder.ToImmutable()
    if ($gatesShardingEnabled) {
        foreach ($descriptor in $gatesTaskDescriptors) {
            $taskBuilder.Add(([ordered]@{
                        Name                         = $descriptor.Name
                        Target                       = Join-Path $repositoryRoot $gatesProject
                        Filter                       = $descriptor.Filter
                        ProjectParallelism           = 0
                        IsolateOutput                = $true
                        Slots                        = $descriptor.Slots
                        DefaultEstimatedMilliseconds = $descriptor.DefaultEstimatedMilliseconds
                    }).AsReadOnly())
        }
    }
    $workerDescriptorBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
    $workerDescriptorBuilder.AddRange([object[]]@(
            ([ordered]@{
                Name                         = 'worker-claim-manifest'
                Filter                       = $claimTaskFilter
                Slots                        = [Math]::Min($parallelism, 2)
                DefaultEstimatedMilliseconds = 40000L
            }).AsReadOnly(),
            ([ordered]@{
                Name                         = 'worker-compiler-manifest'
                Filter                       = $manifestTaskFilter
                Slots                        = [Math]::Min($parallelism, 2)
                DefaultEstimatedMilliseconds = 15000L
            }).AsReadOnly(),
            ([ordered]@{
                Name                         = 'worker-core'
                Filter                       = $workerCoreTaskFilter
                Slots                        = [Math]::Min($parallelism, 2)
                DefaultEstimatedMilliseconds = 56000L
            }).AsReadOnly()))
    if ($coverageEnabled) {
        # The fixed-deadline native check retains its existing process hint,
        # while reserving the scheduler so competing test processes cannot overlap.
        $workerDescriptorBuilder.Add(([ordered]@{
                    Name                         = 'worker-fixed-checksum'
                    Filter                       = $checksumTaskFilter
                    Slots                        = $parallelism
                    ProcessSlots                 = [Math]::Min($parallelism, 2)
                    DefaultEstimatedMilliseconds = 24000L
                }).AsReadOnly())
    }
    # Start shards 5 and 6 together. They took longer than 4 in each of
    # the last five timed coverage runs, including on the slowest runners.
    $workerRemainderDefaults = @(32000L, 191000L, 192000L, 115000L, 145000L, 150000L)
    # Retain the upstream remainder shard policy and memory-aware slot reservation.
    for ($index = 0; $index -lt $workerRemainderShardFilters.Length; $index++) {
        $workerShardFilter = "($workerRemainderTaskFilter)&$($workerRemainderShardFilters[$index])"
        $workerEstimate = if ($index -lt $workerRemainderDefaults.Length) {
            $workerRemainderDefaults[$index]
        }
        else {
            150000L
        }
        $workerDescriptorBuilder.Add(([ordered]@{
                    Name                         = $workerRemainderTaskNames[$index]
                    Filter                       = $workerShardFilter
                    Slots                        = $(if ($coverageEnabled) { [Math]::Min($parallelism, 2) } else { 1 })
                    DefaultEstimatedMilliseconds = $workerEstimate
                }).AsReadOnly())
    }
    $workerTaskDescriptors = $workerDescriptorBuilder.ToImmutable()
    foreach ($descriptor in $(if ($SemanticCohort -ne 'Gates') { $workerTaskDescriptors } else { @() })) {
        $taskBuilder.Add(([ordered]@{
                    Name                         = $descriptor.Name
                    Target                       = $testProject
                    Filter                       = $descriptor.Filter
                    ProjectParallelism           = 0
                    IsolateOutput                = $true
                    Slots                        = $descriptor.Slots
                    ProcessSlots                 = $(if ((($descriptor -is [Collections.IDictionary] -and $descriptor.Keys -contains 'ProcessSlots') -or ($descriptor -isnot [Collections.IDictionary] -and $descriptor.PSObject.Properties.Name -contains 'ProcessSlots'))) {
                            $descriptor.ProcessSlots
                        }
                        else { $descriptor.Slots })
                    DefaultEstimatedMilliseconds = $descriptor.DefaultEstimatedMilliseconds
                }).AsReadOnly())
    }
}
if ($architectureShardingEnabled) {
    $taskBuilder.Add(([ordered]@{
                Name                         = 'architecture'
                EvidenceKind                 = 'ArchitectureOnly'
                Target                       = Join-Path $repositoryRoot (
                    'src/SharpProof.Architecture.Tests/SharpProof.Architecture.Tests.csproj')
                Filter                       = $semanticFilter
                ProjectParallelism           = 0
                IsolateOutput                = $false
                Slots                        = 1
                DefaultEstimatedMilliseconds = 10000L
            }).AsReadOnly())
}
if ($TaskGroup -ne 'All') {
    $workerTaskNameBuilder = $workerRemainderTaskNames.ToBuilder()
    $workerTaskNameBuilder.Add('worker-claim-manifest')
    $workerTaskNameBuilder.Add('worker-compiler-manifest')
    $workerTaskNameBuilder.Add('worker-core')
    $workerTaskNameBuilder.Add('worker-fixed-checksum')
    $workerTaskNames = $workerTaskNameBuilder.ToImmutable()
    # WorkerA4 runs two pairs of remainder shards. WorkerB takes the shorter
    # remainder group and the manifest, core and fixed-checksum tasks.
    $workerA4TaskNames = [Collections.Immutable.ImmutableArray]::Create[string](
        'worker-remainder-4', 'worker-remainder-5', 'worker-remainder-6',
        'worker-remainder-1')
    # ProjectsA takes the four slowest suites outside Worker and Gates;
    # ProjectsB takes the rest of Projects, so a new suite runs exactly once.
    $projectsATaskNames = [Collections.Immutable.ImmutableArray]::Create[string](
        'semantic-sharpproof.analyzer.tests', 'semantic-sharpproof.fuzz.tests',
        'semantic-sharpproof.developerexperience.tests', 'semantic-sharpproof.tool.tests')
    # Fuzz and the two named Gates shards fill all four runner slots. Run
    # the catch-all shard with the snapshot workflows on the repository
    # runner, which already builds Gates. Keep standalone groups intact.
    $repositoryShard = $gatesRemainderTaskNames[$gatesRemainderTaskNames.Length - 1]
    $fuzzTaskName = 'semantic-sharpproof.fuzz.tests'
    # Capture the name first: inside switch, $_ is the switch value.
    $taskSnapshot = $taskBuilder.ToImmutable()
    if ($TaskGroup -in @('ProjectsWithoutFuzz', 'GatesShardsWithFuzz', 'GatesShardsCI') -and
        @($taskSnapshot | Where-Object { $_.Name -ceq $fuzzTaskName }).Count -ne 1) {
        throw 'CI coverage requires exactly one Fuzz test task.'
    }
    $selectedTasks = [Collections.Immutable.ImmutableArray]::CreateRange[object]([object[]]@($taskSnapshot | Where-Object {
                $taskName = [string]$_.Name
                $isProject = $taskName -cne 'gates-corpus' -and $taskName -cnotin $gatesRemainderTaskNames -and $taskName -cnotin $workerTaskNames
                switch ($TaskGroup) {
                    'GatesCorpus' { $taskName -ceq 'gates-corpus' }
                    'GatesCorpusA' { $taskName -ceq 'gates-corpus' }
                    'GatesCorpusB' { $taskName -ceq 'gates-corpus' }
                    'GatesShards' { $taskName -cin $gatesRemainderTaskNames }
                    'GatesShardsWithFuzz' { $taskName -cin $gatesRemainderTaskNames -or $taskName -ceq $fuzzTaskName }
                    'GatesRepositoryCI' { $taskName -ceq 'gates-corpus' -or $taskName -ceq $repositoryShard }
                    'GatesShardsCI' { $taskName -ceq $fuzzTaskName -or ($taskName -cin $gatesRemainderTaskNames -and $taskName -cne $repositoryShard) }
                    'Worker' { $taskName -cin $workerTaskNames }
                    'WorkerA' { $taskName -cin $workerA4TaskNames }
                    'WorkerB' { $taskName -cin $workerTaskNames -and $taskName -cnotin $workerA4TaskNames }
                    'WorkerA4' { $taskName -cin $workerA4TaskNames }
                    'Projects' { $isProject }
                    'ProjectsWithoutFuzz' { $isProject -and $taskName -cne $fuzzTaskName }
                    'ProjectsA' { $taskName -cin $projectsATaskNames }
                    'ProjectsB' { $isProject -and $taskName -cnotin $projectsATaskNames }
                }
            }))
    $taskBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
    foreach ($selectedTask in $selectedTasks) { $taskBuilder.Add($selectedTask) }
    if ($taskBuilder.Count -eq 0) {
        throw "Task group '$TaskGroup' selected no tasks."
    }
}
# TaskGroup selection must precede restore/build so each runner compiles only
# the test roots it will execute. MSBuild retains their complete dependencies.
$semanticBuildProjects = Get-SharpProofSemanticBuildProjects `
    -Tasks ($taskBuilder.ToImmutable()) -RepositoryRoot $repositoryRoot `
    -SemanticSolutionFilter $semanticSolutionFilter -SemanticProjects $semanticProjects
if (-not $NoBuild) {
    $semanticBuildFilter = Join-Path $repositoryRoot (
        '.sharpproof-semantic-build-' +
        [Guid]::NewGuid().ToString('N') + '.slnf')
    try {
        ([ordered]@{
            solution = ([ordered]@{
                    path     = 'SharpProof.slnx'
                    projects = $semanticBuildProjects
                }).AsReadOnly()
        }).AsReadOnly() | ConvertTo-Json -Depth 4 |
            Set-Content `
                -LiteralPath $semanticBuildFilter `
                -Encoding utf8NoBOM
        Invoke-SharpProofRequiredDotnet `
            -Arguments @('restore', $semanticBuildFilter, '--locked-mode') `
            -TimeoutSeconds $TimeoutSeconds `
            -Quiet:$Quiet
        $buildArgumentBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
        $buildArgumentBuilder.AddRange([string[]]@(
                'build', $semanticBuildFilter,
                '-c', $Configuration, '--no-restore'))
        if ($Fast) {
            $buildArgumentBuilder.Add('-p:RunAnalyzersDuringBuild=false')
        }
        Invoke-SharpProofRequiredDotnet `
            -Arguments ([string[]]@($buildArgumentBuilder.ToImmutable())) `
            -TimeoutSeconds $TimeoutSeconds `
            -Quiet:$Quiet
    }
    finally {
        if (Test-Path -LiteralPath $semanticBuildFilter) {
            Remove-Item -LiteralPath $semanticBuildFilter -Force
        }
    }
}

& (Join-Path $PSScriptRoot 'Export-SharpProofEmbeddedSymbols.ps1') -RepositoryRoot $repositoryRoot -Configuration $Configuration

$estimatedTaskBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
foreach ($task in $taskBuilder) {
    $properties = [Collections.Immutable.ImmutableDictionary]::CreateBuilder[string, object]([StringComparer]::OrdinalIgnoreCase)
    foreach ($key in $task.Keys) { $properties[$key] = $task[$key] }
    $properties['EstimatedMilliseconds'] = if ($priorDurations.ContainsKey($task.Name)) {
        [long]$priorDurations[$task.Name]
    }
    else {
        [long]$task.DefaultEstimatedMilliseconds
    }
    $estimatedTaskBuilder.Add($properties.ToImmutable())
}
$taskSnapshot = $estimatedTaskBuilder.ToImmutable()
$orderedTaskBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
foreach ($orderedTask in ($taskSnapshot | Sort-Object `
        @{ Expression = { $_.EstimatedMilliseconds }; Descending = $true }, `
        @{ Expression = { $_.Name }; Descending = $false }) ) {
    $orderedTaskBuilder.Add($orderedTask)
}
$tasks = $orderedTaskBuilder.ToImmutable()

$retainCanonicalResults = -not [string]::IsNullOrWhiteSpace($TestResultsDirectory)
if ($retainCanonicalResults -and $coverageEnabled) {
    throw 'Canonical TRX retention does not alter coverage result handling.'
}
$temporaryResults = -not $coverageEnabled -and -not $retainCanonicalResults
$resultsRoot = if ($coverageEnabled) {
    $resolvedCoverageResults
}
elseif ($retainCanonicalResults) {
    $canonicalRoot = [IO.Path]::GetFullPath($TestResultsDirectory, $repositoryRoot)
    if ([IO.Directory]::Exists($canonicalRoot) -and
        @(Get-ChildItem -LiteralPath $canonicalRoot -Force).Count) {
        throw 'Canonical cohort results require a new empty directory.'
    }
    $canonicalRoot
}
else {
    Join-Path ([IO.Path]::GetTempPath()) (
        'sharpproof-semantic-tests-' + [Guid]::NewGuid().ToString('N'))
}
[IO.Directory]::CreateDirectory($resultsRoot) | Out-Null
$retainCorpusDiscovery = $coverageEnabled -and $TaskGroup -in @('GatesCorpusA', 'GatesCorpusB', 'GatesRepositoryCI')
$discoverySettings = ''
if ($retainCanonicalResults -or $retainCorpusDiscovery) {
    $discoverySettings = Join-Path $resultsRoot 'discovery.runsettings'
    '<RunSettings><NUnit><DumpXmlTestDiscovery>true</DumpXmlTestDiscovery></NUnit></RunSettings>' |
        Set-Content -LiteralPath $discoverySettings -Encoding utf8NoBOM
}
$timings = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
$failureBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
$campaign = [Diagnostics.Stopwatch]::StartNew()
$campaignFailure = $null

try {
    $prepareSemanticTest = {
        param([object]$task)

        $processSlots = if ((($task -is [Collections.IDictionary] -and $task.Keys -contains 'ProcessSlots') -or ($task -isnot [Collections.IDictionary] -and $task.PSObject.Properties.Name -contains 'ProcessSlots'))) {
            $task.ProcessSlots
        }
        else { $task.Slots }
        $environment = ([ordered]@{
                SHARPPROOF_TEST_PROJECT_PARALLELISM = $processSlots.ToString(
                    [Globalization.CultureInfo]::InvariantCulture)
            }).AsReadOnly()
        if ($retainCanonicalResults -or ($retainCorpusDiscovery -and $task.Name -ceq 'gates-corpus')) {
            $taskRoot = Join-Path $resultsRoot $task.Name
            [IO.Directory]::CreateDirectory($taskRoot) | Out-Null
            $discoveryProjectBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
            if ($task.Target.EndsWith('.slnf', [StringComparison]::Ordinal)) {
                foreach ($project in (Get-Content -LiteralPath $task.Target -Raw | ConvertFrom-Json).solution.projects) {
                    $discoveryProjectBuilder.Add([string]$project)
                }
            }
            else { $discoveryProjectBuilder.Add([string]$task.Target) }
            $discoveryProjects = $discoveryProjectBuilder.ToImmutable()
            $discoveryArgumentBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
            $discoveryArgumentBuilder.AddRange([string[]]@('vstest'))
            $discoveryAssemblyBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
            foreach ($project in $discoveryProjects) {
                $projectPath = [IO.Path]::GetFullPath(([string]$project).Replace('\', '/'), $repositoryRoot)
                $discoveryAssemblyBuilder.Add((Get-SharpProofTestAssemblyPath `
                            -ProjectPath $projectPath -Configuration $Configuration))
            }
            $discoveryAssemblies = $discoveryAssemblyBuilder.ToImmutable()
            $discoveryArgumentBuilder.AddRange($discoveryAssemblies)
            $discoveryArgumentBuilder.AddRange([string[]]@(
                    '/ListFullyQualifiedTests',
                    ('/Settings:' + $discoverySettings),
                    ('/ListTestsTargetPath:' + (Join-Path $taskRoot 'discovered-tests.txt')),
                    ('/TestCaseFilter:' + $(if ($retainCorpusDiscovery) { $unpartitionedCorpusFilter } else { $task.Filter }))))
            Invoke-SharpProofRequiredDotnet -Arguments ([string[]]@($discoveryArgumentBuilder.ToImmutable())) `
                -TimeoutSeconds $TimeoutSeconds -Quiet:$Quiet | Out-Host
            $dumpRoot = Join-Path $taskRoot 'discovery'
            [IO.Directory]::CreateDirectory($dumpRoot) | Out-Null
            foreach ($assembly in $discoveryAssemblies) {
                $name = [IO.Path]::GetFileName($assembly)
                $dump = Join-Path (Split-Path -Parent $assembly) ('Dump/D_' + $name + '.dump')
                if (-not (Test-Path -LiteralPath $dump -PathType Leaf)) {
                    throw 'Canonical NUnit discovery did not produce its actual per-case XML dump.'
                }
                Copy-Item -LiteralPath $dump -Destination (Join-Path $dumpRoot ($name + '.discovery.dump'))
            }
        }
        $isolatedOutput = ''
        if ($coverageEnabled -and $task.IsolateOutput) {
            $isolatedOutput = New-SharpProofIsolatedTestOutput `
                -SourceDirectory (Split-Path -Parent (
                    Get-SharpProofTestAssemblyPath `
                        -ProjectPath $task.Target -Configuration $Configuration)) `
                -DestinationDirectory (Join-Path `
                    $isolatedOutputRoot (
                    $task.Name + '/' + $Configuration + '/net10.0'))
        }
        $directVstest = -not $coverageEnabled -and
        $task.Target.EndsWith(
            '.csproj', [StringComparison]::OrdinalIgnoreCase)
        if ($directVstest) {
            $assembly = Get-SharpProofTestAssemblyPath `
                -ProjectPath $task.Target `
                -Configuration $Configuration
            $argumentBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
            $argumentBuilder.AddRange([string[]]@('vstest', $assembly))
            $argumentBuilder.Add('/TestCaseFilter:' + $task.Filter)
            $argumentBuilder.Add('/logger:console;verbosity=minimal')
            $argumentBuilder.Add("/logger:trx;LogFilePrefix=$($task.Name)")
            $argumentBuilder.Add('/ResultsDirectory:' + (
                    Join-Path $resultsRoot $task.Name))
            if ((($task -is [Collections.IDictionary] -and $task.Keys -contains 'RunSettings') -or ($task -isnot [Collections.IDictionary] -and $task.PSObject.Properties.Name -contains 'RunSettings'))) {
                $argumentBuilder.Add('/Settings:' + $task.RunSettings)
            }
            $arguments = $argumentBuilder.ToImmutable()
        }
        else {
            $argumentBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
            $argumentBuilder.AddRange([string[]]@(
                    'test', $task.Target, '-c', $Configuration,
                    '--no-build', '--no-restore'))
            if (-not [string]::IsNullOrWhiteSpace($isolatedOutput)) {
                $argumentBuilder.Add('-p:OutDir=' + $isolatedOutput + '/')
            }
            $argumentBuilder.AddRange([string[]]@(
                    '--filter', $task.Filter,
                    '--logger', 'console;verbosity=minimal',
                    '--logger', "trx;LogFilePrefix=$($task.Name)",
                    '--results-directory', (Join-Path $resultsRoot $task.Name)))
            if ($task.ProjectParallelism -gt 0) {
                $argumentBuilder.Add("/m:$($task.ProjectParallelism)")
            }
            $coverageArguments = Add-SharpProofCoverageArguments `
                -ImmutableArguments $argumentBuilder.ToImmutable() `
                -Enabled ($coverageEnabled -and $task.Name -cne 'architecture') `
                -Settings $resolvedCoverageSettings
            $arguments = $coverageArguments
        }
        if ((Test-SharpProofConcurrencyCoordinationEnabled) -and
            (Get-SharpProofActiveLeaseCount -Kind 'job') -ge 2) {
            $arguments = Add-SharpProofNUnitWorkerArguments `
                -Arguments ([string[]]@($arguments)) `
                -Workers ([Math]::Max(1, [int]$processSlots))
        }
        return ([ordered]@{
                Arguments   = $arguments
                Environment = $environment
            }).AsReadOnly()
    }.GetNewClosure()
    $testRun = Invoke-SharpProofParallelDotnetTests `
        -Tests $tasks `
        -RepositoryRoot $repositoryRoot `
        -Parallelism $parallelism `
        -TimeoutSeconds $TimeoutSeconds `
        -Prepare $prepareSemanticTest `
        -Label 'Semantic test' `
        -Quiet:$Quiet
    foreach ($result in @($testRun.Completed)) {
        $timings.Add(([ordered]@{
                    name                = $result.Test.Name
                    elapsedMilliseconds = $result.ElapsedMilliseconds
                    exitCode            = $result.ExitCode
                }).AsReadOnly())
    }
    foreach ($failure in @($testRun.Completed | Where-Object {
                $_.ExitCode -ne 0
            })) {
        $failureBuilder.Add(
            "$($failure.Test.Name) exited $($failure.ExitCode).")
    }
}
catch {
    $campaignFailure = $_
    throw
}
finally {
    if ($temporaryResults -and [IO.Directory]::Exists($resultsRoot)) {
        [IO.Directory]::Delete($resultsRoot, $true)
    }
    Remove-SharpProofOwnedDirectory -Directory $isolatedOutputRoot
    if ($partitionFilter -and (Test-Path -LiteralPath $partitionFilter)) {
        Remove-Item -LiteralPath $partitionFilter -Force
    }
    $campaign.Stop()
    $timingSnapshot = $timings.ToImmutable()
    try {
        $temporaryTiming =
        $timingOutput + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
        ([ordered]@{
            schemaVersion            = 1
            command                  = 'semantic-tests'
            configuration            = $Configuration
            fast                     = [bool]$Fast
            architectureOnly         = [bool]$ArchitectureOnly
            semanticCohort           = $SemanticCohort
            taskGroup                = $TaskGroup
            buildProjects            = $semanticBuildProjects
            parallelism              = $parallelism
            totalElapsedMilliseconds = [long]$campaign.Elapsed.TotalMilliseconds
            tasks                    = [Collections.Immutable.ImmutableArray]::CreateRange[object]([object[]]@($timingSnapshot | Sort-Object { $_.name }))
        }).AsReadOnly() | ConvertTo-Json -Depth 5 |
            Set-Content -LiteralPath $temporaryTiming -Encoding utf8NoBOM
        Move-Item -LiteralPath $temporaryTiming -Destination $timingOutput -Force
    }
    catch {
        if ($null -eq $campaignFailure) {
            throw
        }
        Write-Warning ('Could not save semantic timing evidence: ' + $_.Exception.Message) -WarningAction Continue
    }
}

$failures = $failureBuilder.ToImmutable()
if ($failures.Length -ne 0) {
    throw "Parallel semantic tests failed:`n$($failures -join "`n")"
}
if (-not $Quiet) {
    Write-Host (
        "Semantic tests passed in $($tasks.Count) isolated task(s) with " +
        "$parallelism scheduler slot(s).")
    Write-Host "Timing evidence: $timingOutput"
}
