[CmdletBinding()]
param(
    [string]$RepositoryRoot = '',
    [string]$BaseRef = '',
    [string]$UpstreamRef = 'origin/master',
    [switch]$Full,
    [switch]$NoFetch,
    [ValidateSet('Json', 'Text', 'Shell')]
    [string]$Format = 'Json'
)

# Compatible with Windows PowerShell 5.1+ and PowerShell 7+.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

if ([string]::IsNullOrWhiteSpace($RepositoryRoot)) {
    $RepositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
}
else {
    $RepositoryRoot = (Resolve-Path -LiteralPath $RepositoryRoot).Path
}

function Invoke-GitCapture {
    param(
        [Parameter(Mandatory = $true)][string[]]$Arguments,
        [int]$TimeoutMilliseconds = 15000
    )

    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.FileName = 'git'
    $startInfo.WorkingDirectory = $RepositoryRoot
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.CreateNoWindow = $true
    $startInfo.EnvironmentVariables['GIT_TERMINAL_PROMPT'] = '0'

    $escapedArgs = New-Object 'System.Collections.Generic.List[string]'
    $allArgs = @('-C', $RepositoryRoot, '-c', 'core.quotePath=false') + $Arguments
    foreach ($arg in $allArgs) {
        if ($arg -match '[\s"]') {
            $escapedArgs.Add('"' + $arg.Replace('"', '\"') + '"')
        }
        else {
            $escapedArgs.Add($arg)
        }
    }
    $startInfo.Arguments = ($escapedArgs -join ' ')

    $process = New-Object System.Diagnostics.Process
    $process.StartInfo = $startInfo
    try {
        [void]$process.Start()
        $stdoutTask = $process.StandardOutput.ReadToEndAsync()
        $stderrTask = $process.StandardError.ReadToEndAsync()
        $exited = $process.WaitForExit($TimeoutMilliseconds)
        if (-not $exited) {
            try { $process.Kill() } catch { $null = $_ }
            return [pscustomobject]@{
                ExitCode = 124
                Stdout   = ''
                Stderr   = 'git timed out'
            }
        }
        return [pscustomobject]@{
            ExitCode = $process.ExitCode
            Stdout   = $stdoutTask.GetAwaiter().GetResult()
            Stderr   = $stderrTask.GetAwaiter().GetResult()
        }
    }
    finally {
        $process.Dispose()
    }
}

function Test-GitRef([string]$RefName) {
    if ([string]::IsNullOrWhiteSpace($RefName)) { return $false }
    $probe = Invoke-GitCapture -Arguments @('rev-parse', '--verify', '--quiet', $RefName)
    return $probe.ExitCode -eq 0
}

# 1. Optional non-blocking fetch of origin/master for drift detection.
$fetchStatus = 'skipped'
$noFetchEnv = [Environment]::GetEnvironmentVariable('SHARPPROOF_PREFLIGHT_NO_FETCH')
if (-not $NoFetch -and $noFetchEnv -ne '1' -and $UpstreamRef -eq 'origin/master') {
    $remoteProbe = Invoke-GitCapture -Arguments @('remote', 'get-url', 'origin')
    if ($remoteProbe.ExitCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($remoteProbe.Stdout)) {
        $fetchResult = Invoke-GitCapture -Arguments @('fetch', '--quiet', '--no-tags', 'origin', 'master') -TimeoutMilliseconds 15000
        if ($fetchResult.ExitCode -eq 0) {
            $fetchStatus = 'fetched'
        }
        else {
            $fetchStatus = 'offline'
        }
    }
}

# 2. Resolve base ref for changed-file comparison.
$requestedBase = $BaseRef
$resolvedBase = ''
if (-not [string]::IsNullOrWhiteSpace($BaseRef)) {
    if (-not (Test-GitRef $BaseRef)) {
        throw "Could not resolve base ref '$BaseRef'."
    }
    $mb = Invoke-GitCapture -Arguments @('merge-base', 'HEAD', $BaseRef)
    if ($mb.ExitCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($mb.Stdout)) {
        $resolvedBase = $mb.Stdout.Trim()
    }
    else {
        $rev = Invoke-GitCapture -Arguments @('rev-parse', $BaseRef)
        $resolvedBase = $rev.Stdout.Trim()
    }
}
elseif (Test-GitRef $UpstreamRef) {
    $requestedBase = $UpstreamRef
    $mb = Invoke-GitCapture -Arguments @('merge-base', 'HEAD', $UpstreamRef)
    if ($mb.ExitCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($mb.Stdout)) {
        $resolvedBase = $mb.Stdout.Trim()
    }
    else {
        $resolvedBase = (Invoke-GitCapture -Arguments @('rev-parse', $UpstreamRef)).Stdout.Trim()
    }
}
elseif (Test-GitRef 'master') {
    $requestedBase = 'master'
    $mb = Invoke-GitCapture -Arguments @('merge-base', 'HEAD', 'master')
    $resolvedBase = if ($mb.ExitCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($mb.Stdout)) {
        $mb.Stdout.Trim()
    }
    else {
        (Invoke-GitCapture -Arguments @('rev-parse', 'HEAD')).Stdout.Trim()
    }
}
elseif (Test-GitRef 'HEAD^') {
    $requestedBase = 'HEAD^'
    $resolvedBase = (Invoke-GitCapture -Arguments @('rev-parse', 'HEAD^')).Stdout.Trim()
}
else {
    $requestedBase = 'HEAD'
    $resolvedBase = (Invoke-GitCapture -Arguments @('rev-parse', 'HEAD')).Stdout.Trim()
}

# 3. Collect changed files and structural additions/deletions.
$changedSet = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
$structuralSet = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)

$diffResult = Invoke-GitCapture -Arguments @('diff', '--name-status', '--no-renames', $resolvedBase, '--')
if ($diffResult.ExitCode -ne 0) {
    throw "git diff against '$resolvedBase' failed: $($diffResult.Stderr)"
}
foreach ($rawLine in ($diffResult.Stdout -split "`r?`n")) {
    if ([string]::IsNullOrWhiteSpace($rawLine)) { continue }
    $parts = $rawLine -split "`t", 2
    if ($parts.Count -lt 2) { continue }
    $status = $parts[0].Trim()
    $path = $parts[1].Trim().Replace('\', '/')
    if ([string]::IsNullOrWhiteSpace($path)) { continue }
    [void]$changedSet.Add($path)
    if ($status -match '^[ADR]') {
        [void]$structuralSet.Add($path)
    }
}

$untrackedResult = Invoke-GitCapture -Arguments @('ls-files', '--others', '--exclude-standard')
if ($untrackedResult.ExitCode -eq 0) {
    foreach ($rawLine in ($untrackedResult.Stdout -split "`r?`n")) {
        $path = $rawLine.Trim().Replace('\', '/')
        if ([string]::IsNullOrWhiteSpace($path)) { continue }
        [void]$changedSet.Add($path)
        [void]$structuralSet.Add($path)
    }
}

$changedFiles = @($changedSet | Sort-Object)
$structuralFiles = @($structuralSet | Sort-Object)

# 4. Stale-base & corpus-drift analysis against UpstreamRef.
$upstreamAvailable = Test-GitRef $UpstreamRef
$behindCount = 0
$overlappingFiles = @()
$sensitiveDriftFiles = @()
$driftSeverity = 'none'
$driftMessage = "Upstream ref '$UpstreamRef' is not available locally."

$sensitivePatterns = @(
    '^tests/SharpProof\.Gates/Corpus/',
    '^eng/container/(toolchain\.json|Dockerfile)$',
    '^eng/lint/package(-lock)?\.json$',
    '^(eng/Versions\.props|Directory\.Packages\.props|global\.json)$',
    '^eng/acceptance/(contract|perf-baseline)\.json$',
    '^eng/lint/(api-baseline\.txt|audit-exceptions\.json)$',
    '^src/SharpProof\.Architecture\.Tests/ProjectDagTests\.cs$'
)

if ($upstreamAvailable) {
    $upstreamMergeBaseResult = Invoke-GitCapture -Arguments @('merge-base', 'HEAD', $UpstreamRef)
    if ($upstreamMergeBaseResult.ExitCode -eq 0 -and -not [string]::IsNullOrWhiteSpace($upstreamMergeBaseResult.Stdout)) {
        $upstreamMergeBase = $upstreamMergeBaseResult.Stdout.Trim()
        $countResult = Invoke-GitCapture -Arguments @('rev-list', '--count', "${upstreamMergeBase}..${UpstreamRef}")
        if ($countResult.ExitCode -eq 0) {
            $behindCount = [int]$countResult.Stdout.Trim()
        }
        if ($behindCount -eq 0) {
            $driftSeverity = 'none'
            $driftMessage = "Branch is up to date with $UpstreamRef."
        }
        else {
            $upstreamDiff = Invoke-GitCapture -Arguments @('diff', '--name-only', '--no-renames', "${upstreamMergeBase}..${UpstreamRef}")
            $upstreamFiles = New-Object 'System.Collections.Generic.List[string]'
            foreach ($line in ($upstreamDiff.Stdout -split "`r?`n")) {
                $path = $line.Trim().Replace('\', '/')
                if (-not [string]::IsNullOrWhiteSpace($path)) {
                    $upstreamFiles.Add($path)
                }
            }
            $overlapList = New-Object 'System.Collections.Generic.List[string]'
            $sensitiveList = New-Object 'System.Collections.Generic.List[string]'
            foreach ($uPath in $upstreamFiles) {
                if ($changedSet.Contains($uPath)) {
                    $overlapList.Add($uPath)
                }
                foreach ($pattern in $sensitivePatterns) {
                    if ($uPath -match $pattern) {
                        $sensitiveList.Add($uPath)
                        break
                    }
                }
            }
            $overlappingFiles = @($overlapList | Sort-Object -Unique)
            $sensitiveDriftFiles = @($sensitiveList | Sort-Object -Unique)

            $branchTouchesCodeOrBuild = @($changedFiles | Where-Object {
                    $_ -match '^(src|tests|eng)/' -or
                    $_ -match '^Directory\.' -or
                    $_ -in @('global.json', 'NuGet.config', 'SharpProof.slnx', 'ci.sh', 'ci.ps1', 'compose.yaml')
                }).Count -gt 0
            $upstreamMovedToolchain = @($sensitiveDriftFiles | Where-Object {
                    $_ -match '^eng/container/(toolchain\.json|Dockerfile)$' -or
                    $_ -match '^eng/lint/package(-lock)?\.json$' -or
                    $_ -eq 'global.json'
                }).Count -gt 0

            if ($overlappingFiles.Count -gt 0) {
                $driftSeverity = 'error'
                $driftMessage = "$UpstreamRef is $behindCount commit(s) ahead and modified file(s) also changed on this branch: $($overlappingFiles -join ', '). Rebase on $UpstreamRef before pushing."
            }
            elseif ($upstreamMovedToolchain -or ($sensitiveDriftFiles.Count -gt 0 -and $branchTouchesCodeOrBuild)) {
                $driftSeverity = 'error'
                $driftMessage = "$UpstreamRef is $behindCount commit(s) ahead on sensitive shared gate file(s): $($sensitiveDriftFiles -join ', '). Rebase on $UpstreamRef before pushing."
            }
            else {
                $driftSeverity = 'warning'
                $driftMessage = "$UpstreamRef is $behindCount commit(s) ahead on unrelated file(s); consider rebasing before pushing."
            }
        }
    }
}

# 5. Select impacted gates (or full CI lanes).
$gates = New-Object 'System.Collections.Generic.List[object]'
function Add-Gate([string]$Id, [string]$Reason) {
    foreach ($existing in $gates) {
        if ($existing.id -ceq $Id) { return }
    }
    $gates.Add([ordered]@{
            id     = $Id
            reason = $Reason
        })
}

$fullLanes = @(
    'build',
    'worker-a4', 'worker-b', 'projects', 'gates-corpus-b', 'gates-shards',
    'package-0', 'package-1', 'package-2', 'package-3',
    'self-apply', 'repository', 'coverage'
)

if ($Full) {
    foreach ($lane in $fullLanes) {
        Add-Gate $lane '--full mirrors all CI lanes and merged 100% coverage'
    }
}
elseif ($changedFiles.Count -gt 0) {
    $hasStructural = $structuralFiles.Count -gt 0
    $layoutMatches = @($changedFiles | Where-Object {
            $_ -match '\.(csproj|slnx|slnf|props|targets|nuspec)$' -or
            $_ -in @('global.json', 'NuGet.config', 'eng/arcade-source.json') -or
            $_ -match '^eng/scripts/[^/]+\.(ps1|psm1)$' -or
            $_ -match '^eng/container/' -or
            $_ -match '^src/SharpProof\.(Package|Verifier)/'
        })
    if ($hasStructural -or $layoutMatches.Count -gt 0) {
        $reason = if ($hasStructural) {
            "File additions/deletions detected ($($structuralFiles.Count) path(s))"
        }
        else {
            "Project, packaging, or layout-audited file changed ($($layoutMatches[0]))"
        }
        Add-Gate 'layout' $reason
    }

    $docsMatches = @($changedFiles | Where-Object {
            $_ -match '\.md$' -or
            $_ -match '^docs/' -or
            $_ -in @('eng/scripts/Test-SharpProofDocumentation.ps1', 'eng/scripts/Update-OssAuditStatus.ps1')
        })
    if ($docsMatches.Count -gt 0) {
        Add-Gate 'docs' "Documentation changed ($($docsMatches[0]))"
    }

    $formatMatches = @($changedFiles | Where-Object {
            $_ -match '\.(cs|ps1|psm1|psd1|sh|bash)$' -or
            $_ -in @('ci.sh', '.editorconfig', '.globalconfig', 'eng/PowerShellFormatting.psd1', 'eng/PSScriptAnalyzerSettings.psd1')
        })
    if ($formatMatches.Count -gt 0) {
        Add-Gate 'format-check' "C# or script source changed ($($formatMatches[0]))"
    }

    $lintMatches = @($changedFiles | Where-Object {
            $_ -match '^(\.github|eng|docs)/' -or
            $_ -match '\.(md|sh|bash|ps1|psm1|psd1|nuspec)$' -or
            $_ -in @('ci.sh', 'ci.ps1', 'compose.yaml', 'cspell.json', '.markdownlint.json', 'lychee.toml', '.grype.yaml') -or
            $_ -match 'PublicAPI\.(Shipped|Unshipped)\.txt$'
        })
    if ($lintMatches.Count -gt 0) {
        Add-Gate 'lint' "Workflows, engineering, docs, scripts, or public API changed ($($lintMatches[0]))"
    }

    $toolingMatches = @($changedFiles | Where-Object {
            $_ -in @('ci.sh', 'ci.ps1', 'compose.yaml') -or
            $_ -match '^(eng/scripts|eng/ci|eng/container|tests/tooling)/'
        })
    if ($toolingMatches.Count -gt 0) {
        Add-Gate 'tooling-regressions' "Container, CI, or tooling script changed ($($toolingMatches[0]))"
    }

    $buildMatches = @($changedFiles | Where-Object {
            ($_ -match '^(src|tests)/' -and $_ -notmatch '\.md$' -and $_ -notmatch '^tests/tooling/') -or
            $_ -match '\.(cs|csproj|slnx|slnf|props|targets)$' -or
            $_ -match 'packages\.lock\.json$' -or
            $_ -in @('global.json', 'NuGet.config', '.editorconfig', '.globalconfig') -or
            $_ -match '^eng/(analyzers|testing|SharpProofNUnit)/'
        })
    if ($buildMatches.Count -gt 0) {
        Add-Gate 'build-analyzers' "Source or build graph changed ($($buildMatches[0])); full Release build with analyzers"
    }

    $changedSrcCs = @($changedFiles | Where-Object {
            $_ -match '^src/([^/]+)/.+\.cs$' -and
            $_ -notmatch '^src/samples/' -and
            $_ -notmatch '^src/[^/]+\.(Tests|UnitTests|IntegrationTests|PerformanceTests)/'
        })
    $coverageProjects = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    $editedSuites = @($changedFiles | ForEach-Object {
            if ($_ -match '^src/([^/]+\.(Tests|UnitTests|IntegrationTests|PerformanceTests))/.+\.cs$') {
                "src/$($Matches[1])/$($Matches[1]).csproj"
            }
        } | Sort-Object -Unique)
    $testedDependencies = New-Object 'System.Collections.Generic.HashSet[string]' ([StringComparer]::Ordinal)
    foreach ($suite in $editedSuites) {
        $path = Join-Path $RepositoryRoot $suite
        if (-not (Test-Path -LiteralPath $path)) { continue }
        $projectXml = [xml](Get-Content -LiteralPath $path -Raw)
        foreach ($reference in $projectXml.SelectNodes('//ProjectReference[@Include]')) {
            [void]$testedDependencies.Add([IO.Path]::GetFileNameWithoutExtension($reference.GetAttribute('Include').Replace('\', '/')))
        }
    }
    $attributesChanged = $false
    foreach ($csPath in $changedSrcCs) {
        $projectName = $csPath.Split('/')[1]
        if ($projectName -ceq 'SharpProof.Attributes') {
            $attributesChanged = $true
            continue
        }
        if ($testedDependencies.Contains($projectName)) {
            [void]$coverageProjects.Add($projectName)
            continue
        }
        foreach ($candidate in @("src/$projectName.Tests/$projectName.Tests.csproj", "tests/$projectName.Tests/$projectName.Tests.csproj")) {
            if (Test-Path -LiteralPath (Join-Path $RepositoryRoot $candidate) -PathType Leaf) {
                [void]$coverageProjects.Add($projectName)
                break
            }
        }
    }
    if ($coverageProjects.Count -gt 0) {
        Add-Gate 'coverage-changed' "Modified production src/ C# in: $((@($coverageProjects | Sort-Object)) -join ', ')"
    }
    if ($attributesChanged) {
        Add-Gate 'isolated-coverage' 'Modified src/SharpProof.Attributes/ (collected in isolated host)'
    }

    $architectureMatches = @($changedFiles | Where-Object {
            $_ -match '\.(csproj|slnx|slnf|props|targets)$' -or
            $_ -match 'packages\.lock\.json$' -or
            $_ -match '^src/SharpProof\.Architecture\.Tests/'
        })
    if ($architectureMatches.Count -gt 0) {
        Add-Gate 'architecture' "Project graph or lockfiles changed ($($architectureMatches[0]))"
    }

    $semanticEdgeMatches = @($changedFiles | Where-Object {
            $_ -match '^src/(SharpProof\.(Frontend|Worker|Smt|Ir|Specs|Dataflow|Compiler\.Semantics|CompilerArtifact|CompilerCollector|Analyzer|Analysis|Solver)|Shared)/' -or
            $_ -match '^tests/SharpProof\.Fuzz(\.Tests)?/'
        })
    if ($semanticEdgeMatches.Count -gt 0) {
        Add-Gate 'fixed-semantic-edges' "Core frontend/semantic/solver/worker logic changed ($($semanticEdgeMatches[0]))"
    }

    $corpusMatches = @($changedFiles | Where-Object {
            $_ -match '^src/(SharpProof\.(Frontend|Worker|Smt|Ir|Specs|Dataflow|Compiler\.Semantics|CompilerArtifact|CompilerCollector|Analyzer|Analysis|Solver|Host|Worker\.Protocol)|Shared)/' -or
            $_ -match '^tests/SharpProof\.Gates(\.Tests)?/'
        })
    if ($corpusMatches.Count -gt 0) {
        Add-Gate 'corpus' "Core verification or corpus gate code changed ($($corpusMatches[0]))"
    }

    $apiEvidenceMatches = @($changedFiles | Where-Object {
            $_ -match '^src/SharpProof\.(Specs|Frontend|Compiler\.Semantics|Dataflow|Analyzer|Analysis)/' -or
            $_ -eq 'eng/container/toolchain.json'
        })
    if ($apiEvidenceMatches.Count -gt 0) {
        Add-Gate 'api-evidence' "API specs or inventory inputs changed ($($apiEvidenceMatches[0]))"
    }

    $packagingMatches = @($changedFiles | Where-Object {
            $_ -match '\.nuspec$' -or
            $_ -in @(
                'eng/Packaging.props', 'eng/CustomNuspec.props', 'eng/Versions.props',
                'eng/scripts/package-projects.json', 'eng/scripts/Pack-SharpProofTool.ps1',
                'eng/scripts/Prepare-SharpProofTemplates.ps1', 'eng/scripts/Publish-BundledWorker.ps1'
            ) -or
            $_ -match '^src/(SharpProof\.(Package|Verifier|BuildTasks|Templates|Tool)|samples)/'
        })
    if ($packagingMatches.Count -gt 0) {
        Add-Gate 'packaging' "Packaging, nuspec, build tasks, or samples changed ($($packagingMatches[0]))"
    }
}

$gateArray = $gates.ToArray()
$plan = [ordered]@{
    schemaVersion = 1
    mode          = if ($Full) { 'full' } else { 'impacted' }
    requestedBase = $requestedBase
    resolvedBase  = $resolvedBase
    changedFiles  = [string[]]$changedFiles
    drift         = [ordered]@{
        upstreamRef         = $UpstreamRef
        upstreamAvailable   = [bool]$upstreamAvailable
        fetchStatus         = $fetchStatus
        behindCount         = $behindCount
        severity            = $driftSeverity
        message             = $driftMessage
        overlappingFiles    = [string[]]$overlappingFiles
        sensitiveDriftFiles = [string[]]$sensitiveDriftFiles
    }
    gates         = $gateArray
}

if ($Format -eq 'Json') {
    ConvertTo-Json -InputObject $plan -Depth 6
}
elseif ($Format -eq 'Shell') {
    Write-Output ("MODE`t$($plan.mode)")
    Write-Output ("REQUESTED_BASE`t$($plan.requestedBase)")
    Write-Output ("RESOLVED_BASE`t$($plan.resolvedBase)")
    Write-Output ("CHANGED_COUNT`t$($plan.changedFiles.Count)")
    Write-Output ("FETCH_STATUS`t$($plan.drift.fetchStatus)")
    Write-Output ("BEHIND_COUNT`t$($plan.drift.behindCount)")
    Write-Output ("DRIFT_SEVERITY`t$($plan.drift.severity)")
    Write-Output ("DRIFT_MESSAGE`t$($plan.drift.message)")
    foreach ($gate in $plan.gates) {
        Write-Output ("GATE`t$($gate.id)`t$($gate.reason)")
    }
}
else {
    Write-Output "SharpProof preflight plan ($($plan.mode))"
    Write-Output "  Base ref:       $($plan.requestedBase) ($($plan.resolvedBase))"
    Write-Output "  Changed files:  $($plan.changedFiles.Count)"
    Write-Output "  Upstream drift: [$($plan.drift.severity)] $($plan.drift.message) (fetch: $($plan.drift.fetchStatus))"
    if ($plan.gates.Count -eq 0) {
        Write-Output '  Selected gates: (none)'
    }
    else {
        Write-Output "  Selected gates: $($plan.gates.Count)"
        foreach ($gate in $plan.gates) {
            Write-Output "    - $($gate.id): $($gate.reason)"
        }
    }
}
