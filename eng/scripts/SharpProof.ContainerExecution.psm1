Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'SharpProof.Concurrency.psm1') -Force
New-Variable -Scope Script -Name SharpProofSolutionTestTimeoutFallbackSeconds -Option ReadOnly -Value 1800
$script:SharpProofAcceptanceContractCache = [Collections.Immutable.ImmutableDictionary[string, object]]::Empty.WithComparers([StringComparer]::OrdinalIgnoreCase)

function ConvertTo-SharpProofImmutableContractValue {
    param([AllowNull()][object]$Value)

    if ($Value -is [Collections.IDictionary]) {
        $items = [Collections.Immutable.ImmutableDictionary[string, object]]::Empty.WithComparers([StringComparer]::OrdinalIgnoreCase).ToBuilder()
        foreach ($entry in $Value.GetEnumerator()) {
            $key = [string]$entry.Key
            if ($items.ContainsKey($key)) {
                throw "Acceptance contract keys must be unique ignoring case: '$key'."
            }
            $items.Add($key, (ConvertTo-SharpProofImmutableContractValue -Value $entry.Value))
        }
        return , $items.ToImmutable()
    }
    if ($Value -is [array]) {
        $items = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
        foreach ($item in $Value) {
            $items.Add((ConvertTo-SharpProofImmutableContractValue -Value $item))
        }
        return , $items.ToImmutable()
    }
    return , $Value
}

function Get-SharpProofAcceptanceContract {
    param(
        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot
    )

    $path = [IO.Path]::GetFullPath((Join-Path `
                $RepositoryRoot 'eng/acceptance/contract.json'))
    if (-not $script:SharpProofAcceptanceContractCache.ContainsKey($path)) {
        $contract = Get-Content -LiteralPath $path -Raw | ConvertFrom-Json -AsHashtable
        $snapshot = ConvertTo-SharpProofImmutableContractValue -Value $contract
        $cacheBuilder = $script:SharpProofAcceptanceContractCache.ToBuilder()
        $cacheBuilder[$path] = $snapshot
        $script:SharpProofAcceptanceContractCache = $cacheBuilder.ToImmutable()
    }
    return , $script:SharpProofAcceptanceContractCache[$path]
}

function Assert-SharpProofContainer {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Message
    )

    if (-not $IsLinux -or $env:SHARPPROOF_CONTAINER -cne '1') {
        throw $Message
    }
}

function Assert-SharpProofTestSwitches {
    param([switch]$Fast, [switch]$NoBuild)

    if ($Fast -and $NoBuild) {
        throw '-Fast and -NoBuild cannot be combined.'
    }
}

function Get-SharpProofDotnetWrapperPath {
    param()

    return Join-Path $PSScriptRoot 'Invoke-SharpProofDotnet.ps1'
}

function Invoke-SharpProofDotnetInvocation {
    param(
        [Parameter(Mandatory = $true)]
        [string[]]$Arguments,

        [Parameter(Mandatory = $true)]
        [int]$TimeoutSeconds,

        [AllowEmptyString()]
        [string]$OutputPath,

        [Parameter(Mandatory = $true)]
        [ref]$ExitCode
    )

    if ([string]::IsNullOrEmpty($OutputPath)) {
        & (Get-SharpProofDotnetWrapperPath) `
            -TimeoutSeconds $TimeoutSeconds @Arguments
    }
    else {
        & (Get-SharpProofDotnetWrapperPath) `
            -TimeoutSeconds $TimeoutSeconds `
            -OutputPath $OutputPath @Arguments
    }
    $ExitCode.Value = $LASTEXITCODE
}

function Write-SharpProofFailureOutput {
    param(
        [AllowEmptyString()]
        [string]$Output
    )

    if ([string]::IsNullOrWhiteSpace($Output)) {
        return
    }

    # Quiet callers only need actionable diagnostics.  Dotnet's captured
    # output also contains static-graph, assembly-copy, and successful-test
    # progress; replaying that material makes a changed-test failure hard to
    # scan without adding information.  Keep failure lines and remove the
    # terminal colour escapes that otherwise make the summary noisy.
    $ansiPattern = [char]27 + '\[[0-?]*[ -/]*[@-~]'
    $normalized = [regex]::Replace($Output, $ansiPattern, '')
    New-Variable -Name progressPatterns -Option Constant -Value (
        [System.Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@(
                '^\s*Static graph loaded ',
                '^\s*[^:]+ -> .+\.(dll|exe|pdb)\s*$',
                '^\s*Test run for ',
                '^\s*VSTest version ',
                '^\s*Starting test execution',
                '^\s*A total of \d+ test files matched',
                '^\s*Passed!\s+- Failed:\s+0,',
                '^\s*Test Run Successful',
                '^\s*Results File:',
                '^\s*Attachments:',
                '^\s*(Determining projects to restore|All projects are up-to-date)',
                '^\s*(Build started|Build succeeded|Time Elapsed)'
            )))
    $summaryLineBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
    $normalized -split '\r?\n' |
        Where-Object {
            if ([string]::IsNullOrWhiteSpace($_)) {
                return $false
            }
            foreach ($pattern in $progressPatterns) {
                if ($_ -match $pattern) {
                    return $false
                }
            }
            return $true
        } |
        ForEach-Object { $summaryLineBuilder.Add($_.TrimEnd()) }
    $summaryLines = $summaryLineBuilder.ToImmutable()
    if ($summaryLines.Length -gt 0) {
        $Output = $summaryLines -join [Environment]::NewLine
    }

    $maximumLength = 6000
    if ($Output.Length -gt $maximumLength) {
        $headLength = [int]($maximumLength / 2)
        $tailLength = $maximumLength - $headLength
        $Output = $Output.Substring(0, $headLength) +
        "`n... failure output truncated ...`n" +
        $Output.Substring($Output.Length - $tailLength)
    }
    Write-Host $Output.TrimEnd()
}

function Invoke-SharpProofRequiredDotnet {
    param(
        [Parameter(Mandatory = $true)]
        [string[]]$Arguments,

        [ValidateRange(0, 86400)]
        [int]$TimeoutSeconds = 0,

        [switch]$Quiet
    )

    if ($TimeoutSeconds -eq 0 -and -not $Quiet) {
        $effectiveArguments = Add-SharpProofMsbuildParallelismArgument -Arguments (
            Add-SharpProofStaticGraphArgument -Arguments $Arguments)
        Invoke-SharpProofCheckedCommand -Command 'dotnet' -Arguments $effectiveArguments
        return
    }

    $outputPath = $null
    if ($Quiet) {
        $outputPath = Join-Path ([IO.Path]::GetTempPath()) (
            'sharpproof-dotnet-' + [Guid]::NewGuid().ToString('N') + '.log')
    }

    try {
        $exitCode = 0
        Invoke-SharpProofDotnetInvocation `
            -Arguments $Arguments `
            -TimeoutSeconds $TimeoutSeconds `
            -OutputPath $outputPath `
            -ExitCode ([ref]$exitCode)
        if ($exitCode -ne 0) {
            if ($Quiet -and
                (Test-Path -LiteralPath $outputPath -PathType Leaf)) {
                $output = Get-Content -LiteralPath $outputPath -Raw
                Write-SharpProofFailureOutput $output
            }
            throw "dotnet $($Arguments -join ' ') failed with exit code $exitCode."
        }
    }
    finally {
        if ($null -ne $outputPath) {
            Remove-Item -LiteralPath $outputPath `
                -Force -ErrorAction SilentlyContinue
        }
    }
}

function Start-SharpProofEncodedPowerShell {
    [CmdletBinding(DefaultParameterSetName = 'Arguments')]
    param(
        [Parameter(Mandatory = $true, Position = 0)]
        [string]$WrapperPath,

        [Parameter(Mandatory = $true, Position = 1)]
        [int]$TimeoutSeconds,

        [Parameter(Mandatory = $true, Position = 2, ParameterSetName = 'Arguments')]
        [string[]]$Arguments,

        [Parameter(Mandatory = $true, Position = 2, ParameterSetName = 'ImmutableArguments')]
        [Collections.Immutable.ImmutableArray[string]]$ImmutableArguments,

        [Parameter(Mandatory = $true, Position = 3)]
        [string]$WorkingDirectory,

        [Parameter(Position = 4)]
        [AllowEmptyString()]
        [string]$StandardOutput = '',

        [Parameter(Position = 5)]
        [AllowEmptyString()]
        [string]$StandardError = ''
    )

    if ($PSCmdlet.ParameterSetName -eq 'ImmutableArguments') {
        if ($ImmutableArguments.IsDefault) {
            throw [ArgumentException]::new('Arguments must be initialized.', 'ImmutableArguments')
        }
        $argumentSnapshot = $ImmutableArguments
    }
    else {
        $argumentSnapshot = [Collections.Immutable.ImmutableArray]::CreateRange[string]($Arguments)
    }
    $quotedArgumentBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
    foreach ($argument in $argumentSnapshot) {
        $quotedArgumentBuilder.Add("'" + $argument.Replace("'", "''") + "'")
    }
    $quotedArguments = $quotedArgumentBuilder.ToImmutable() -join ','
    $escapedWrapper = $WrapperPath.Replace("'", "''")
    $command = (
        "& '$escapedWrapper' -TimeoutSeconds " +
        [string]$TimeoutSeconds +
        " @($quotedArguments); exit " + '$LASTEXITCODE')
    $encodedCommand = [Convert]::ToBase64String(
        [Text.Encoding]::Unicode.GetBytes($command))
    $processArguments = [Collections.Immutable.ImmutableArray]::CreateBuilder[string](4)
    $processArguments.Add('-NoLogo')
    $processArguments.Add('-NoProfile')
    $processArguments.Add('-EncodedCommand')
    $processArguments.Add($encodedCommand)
    $startParameters = [ordered]@{
        FilePath         = 'pwsh'
        ArgumentList     = $processArguments.MoveToImmutable()
        WorkingDirectory = $WorkingDirectory
        Wait             = $true
        PassThru         = $true
    }
    if (-not [string]::IsNullOrWhiteSpace($StandardOutput)) {
        $startParameters.RedirectStandardOutput = $StandardOutput
    }
    if (-not [string]::IsNullOrWhiteSpace($StandardError)) {
        $startParameters.RedirectStandardError = $StandardError
    }
    $startSnapshot = $startParameters.AsReadOnly()
    return Start-Process @startSnapshot
}

function Invoke-SharpProofCheckedCommand {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Command,

        [Parameter(Mandatory = $true)]
        [string[]]$Arguments
    )

    & $Command @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "$Command $($Arguments -join ' ') failed with exit code $LASTEXITCODE."
    }
}

function Initialize-SharpProofFixtureRepository {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot,

        [AllowEmptyString()]
        [string]$UserEmail = 'fixture@sharpproof.test',

        [AllowEmptyString()]
        [string]$InitialBranch = '',

        [AllowEmptyCollection()]
        [string[]]$Paths = @(),

        [AllowEmptyString()]
        [string]$CommitMessage = ''
    )

    [IO.Directory]::CreateDirectory($RepositoryRoot) | Out-Null
    $initArguments = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
    if (-not [string]::IsNullOrEmpty($InitialBranch)) {
        $initArguments.Add('-c')
        $initArguments.Add("init.defaultBranch=$InitialBranch")
    }
    $initArguments.AddRange([string[]]@('-C', $RepositoryRoot, 'init', '--quiet'))
    Invoke-SharpProofCheckedCommand -Command 'git' -Arguments ([string[]]@($initArguments.ToImmutable()))
    Invoke-SharpProofCheckedCommand -Command 'git' -Arguments @(
        '-C', $RepositoryRoot, 'config', 'user.email', $UserEmail)
    Invoke-SharpProofCheckedCommand -Command 'git' -Arguments @(
        '-C', $RepositoryRoot, 'config', 'user.name', 'SharpProof Fixture')

    if (-not [string]::IsNullOrEmpty($CommitMessage)) {
        $addArguments = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
        $addArguments.AddRange([string[]]@('-C', $RepositoryRoot, 'add', '--'))
        if ($Paths.Count -eq 0) { $addArguments.Add('.') }
        else { $addArguments.AddRange($Paths) }
        Invoke-SharpProofCheckedCommand -Command 'git' -Arguments ([string[]]@($addArguments.ToImmutable()))
        Invoke-SharpProofCheckedCommand -Command 'git' -Arguments @(
            '-C', $RepositoryRoot, 'commit', '--quiet', '-m', $CommitMessage)
    }
}

function Invoke-SharpProofGitText {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot,

        [Parameter(Mandatory = $true)]
        [AllowEmptyCollection()]
        [string[]]$Arguments,

        [Parameter(Mandatory = $true)]
        [string]$FailureMessage,

        [switch]$MergeErrorOutput,

        [switch]$TrimOutput
    )

    $startInfo = [Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = 'git'
    $startInfo.WorkingDirectory = $RepositoryRoot
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.CreateNoWindow = $true
    $startInfo.ArgumentList.Add('-C')
    $startInfo.ArgumentList.Add($RepositoryRoot)
    foreach ($argument in $Arguments) {
        $startInfo.ArgumentList.Add($argument)
    }

    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $startInfo
    try {
        if (-not $process.Start()) {
            throw $FailureMessage
        }
        $outputTask = $process.StandardOutput.ReadToEndAsync()
        $errorTask = $process.StandardError.ReadToEndAsync()
        $process.WaitForExit()
        $output = $outputTask.GetAwaiter().GetResult()
        $errorOutput = $errorTask.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) {
            $detailBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
            if (-not [string]::IsNullOrWhiteSpace($output)) {
                $detailBuilder.Add($output.Trim())
            }
            if (-not [string]::IsNullOrWhiteSpace($errorOutput)) {
                $detailBuilder.Add($errorOutput.Trim())
            }
            $details = $detailBuilder.ToImmutable() -join [Environment]::NewLine
            if ([string]::IsNullOrWhiteSpace($details)) {
                throw $FailureMessage
            }
            throw "$FailureMessage $details"
        }
        $text = if ($MergeErrorOutput) {
            [string]$output + [string]$errorOutput
        }
        else {
            [string]$output
        }
        if ($TrimOutput) {
            return $text.Trim()
        }
        return $text
    }
    finally {
        $process.Dispose()
    }
}

function Invoke-SharpProofTimedPhase {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$Name,

        [Parameter(Mandatory = $true)]
        [scriptblock]$Action,

        [Parameter(Mandatory = $true)]
        [AllowEmptyCollection()]
        [Collections.Generic.IList[object]]$Timings,

        [switch]$RecordOnFailure
    )

    $timer = [Diagnostics.Stopwatch]::StartNew()
    $completed = $false
    try {
        & $Action
        $completed = $true
    }
    finally {
        $timer.Stop()
        if ($completed -or $RecordOnFailure) {
            $Timings.Add(([ordered]@{
                        name                = $Name
                        elapsedMilliseconds = [long]$timer.Elapsed.TotalMilliseconds
                    }).AsReadOnly())
        }
    }
}

function Add-SharpProofStaticGraphArgument {
    [CmdletBinding(DefaultParameterSetName = 'Native')]
    param(
        [Parameter(Mandatory = $true, ParameterSetName = 'Native')]
        [string[]]$Arguments,

        [Parameter(ParameterSetName = 'Immutable')]
        [AllowEmptyCollection()]
        [Collections.Immutable.ImmutableArray[string]]$ImmutableArguments
    )

    $argumentBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
    if ($PSCmdlet.ParameterSetName -ceq 'Immutable') {
        if ($ImmutableArguments.IsDefault) {
            throw [ArgumentNullException]::new('ImmutableArguments')
        }
        foreach ($argument in $ImmutableArguments) { $argumentBuilder.Add($argument) }
    }
    else {
        foreach ($argument in $Arguments) { $argumentBuilder.Add($argument) }
    }
    $commands = [Collections.Immutable.ImmutableArray]::Create[string]('build', 'test')
    $extensions = [Collections.Immutable.ImmutableArray]::Create[string]('.sln', '.slnx', '.slnf')
    if ($argumentBuilder.Count -ge 2 -and
        $argumentBuilder[0] -in $commands -and
        [IO.Path]::GetExtension($argumentBuilder[1]) -in $extensions -and
        $argumentBuilder -notcontains '-graphBuild' -and
        $argumentBuilder -notcontains '/graphBuild') {
        $argumentBuilder.Add('-graphBuild')
    }
    return , $argumentBuilder.ToImmutable()
}

function Add-SharpProofMsbuildParallelismArgument {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string[]]$Arguments
    )

    $argumentBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
    foreach ($argument in $Arguments) { $argumentBuilder.Add($argument) }
    $rawMaxCpu = [Environment]::GetEnvironmentVariable(
        'SHARPPROOF_MSBUILD_MAX_CPU_COUNT',
        [EnvironmentVariableTarget]::Process)
    if ([string]::IsNullOrWhiteSpace($rawMaxCpu) -or $rawMaxCpu.Trim() -ceq '0') {
        return , (Add-SharpProofDynamicMsBuildArguments -Arguments ([string[]]@($argumentBuilder.ToImmutable())))
    }
    $visibleProcessors = [Environment]::ProcessorCount
    $maxCpu = Get-SharpProofParallelismOverride `
        $rawMaxCpu $visibleProcessors 'SHARPPROOF_MSBUILD_MAX_CPU_COUNT'
    $commands = [Collections.Immutable.ImmutableArray]::Create[string]('build', 'restore', 'pack')
    $hasMaxCpu = $false
    foreach ($argument in $Arguments) {
        if ($argument -match '^[-/]m(axcpucount)?(:|$)') {
            $hasMaxCpu = $true
            break
        }
    }
    if ($argumentBuilder.Count -ge 1 -and
        $argumentBuilder[0] -in $commands -and
        -not $hasMaxCpu) {
        $argumentBuilder.Add("-m:$maxCpu")
    }
    return , $argumentBuilder.ToImmutable()
}

function Get-SharpProofRestoreInputFingerprint {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot,

        [string[]]$AdditionalPaths = @()
    )

    $resolvedRoot = [IO.Path]::GetFullPath($RepositoryRoot)
    $candidates = [Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
    foreach ($rootFile in @(
            'global.json', 'NuGet.config', 'Directory.Build.props',
            'Directory.Build.targets', 'Directory.Packages.props',
            'SharpProof.slnx',
            'eng/Versions.props', 'eng/Build.props', 'eng/arcade-source.json')) {
        $fullPath = Join-Path $resolvedRoot $rootFile
        if ([IO.File]::Exists($fullPath)) {
            [void]$candidates.Add($fullPath)
        }
    }
    # Walk only projects declared in SharpProof.slnx (plus their directory-level
    # lock/props/targets files) so we never scan massive third-party corpus trees.
    $slnxPath = Join-Path $resolvedRoot 'SharpProof.slnx'
    if ([IO.File]::Exists($slnxPath)) {
        [xml]$solutionDoc = Get-Content -LiteralPath $slnxPath -Raw
        foreach ($node in $solutionDoc.SelectNodes('//Project')) {
            $relProject = [string]$node.GetAttribute('Path')
            if ([string]::IsNullOrWhiteSpace($relProject)) { continue }
            $fullProject = [IO.Path]::GetFullPath((Join-Path $resolvedRoot $relProject.Replace('\', '/')))
            if (-not [IO.File]::Exists($fullProject)) { continue }
            [void]$candidates.Add($fullProject)
            $projectDir = Split-Path -Parent $fullProject
            foreach ($companion in @('packages.lock.json', 'Directory.Build.props', 'Directory.Build.targets')) {
                $companionPath = Join-Path $projectDir $companion
                if ([IO.File]::Exists($companionPath)) {
                    [void]$candidates.Add($companionPath)
                }
            }
        }
    }
    else {
        foreach ($subRoot in @('src', 'tests')) {
            $dir = Join-Path $resolvedRoot $subRoot
            if (-not [IO.Directory]::Exists($dir)) { continue }
            foreach ($pattern in @('*.csproj', '*.props', '*.targets', 'packages.lock.json')) {
                foreach ($file in [IO.Directory]::EnumerateFiles($dir, $pattern, [IO.SearchOption]::AllDirectories)) {
                    [void]$candidates.Add($file)
                }
            }
        }
    }
    foreach ($extra in $AdditionalPaths) {
        if ([string]::IsNullOrWhiteSpace($extra)) { continue }
        $fullExtra = if ([IO.Path]::IsPathRooted($extra)) {
            [IO.Path]::GetFullPath($extra)
        }
        else {
            [IO.Path]::GetFullPath((Join-Path $resolvedRoot $extra))
        }
        if ([IO.File]::Exists($fullExtra)) {
            [void]$candidates.Add($fullExtra)
        }
        elseif ([IO.Directory]::Exists($fullExtra)) {
            foreach ($file in [IO.Directory]::EnumerateFiles($fullExtra, '*', [IO.SearchOption]::AllDirectories)) {
                [void]$candidates.Add($file)
            }
        }
    }

    $hasher = [Security.Cryptography.IncrementalHash]::CreateHash([Security.Cryptography.HashAlgorithmName]::SHA256)
    try {
        foreach ($file in $candidates) {
            $relative = [IO.Path]::GetRelativePath($resolvedRoot, $file).Replace('\', '/')
            $header = [Text.Encoding]::UTF8.GetBytes($relative + "`0")
            $hasher.AppendData($header)
            $bytes = [IO.File]::ReadAllBytes($file)
            $hasher.AppendData($bytes)
            $hasher.AppendData([byte[]]@(0))
        }
        return [Convert]::ToHexString($hasher.GetHashAndReset()).ToLowerInvariant()
    }
    finally {
        $hasher.Dispose()
    }
}

function Get-SharpProofStampPath {
    param(
        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot,

        [Parameter(Mandatory = $true)]
        [string]$StampKey
    )

    $keyHash = [Convert]::ToHexString(
        [Security.Cryptography.SHA256]::HashData(
            [Text.Encoding]::UTF8.GetBytes($StampKey))).ToLowerInvariant()
    return Join-Path $RepositoryRoot ("artifacts/obj/.sharpproof-stamps/$keyHash.stamp")
}

function Test-SharpProofIncrementalStampUpToDate {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot,

        [Parameter(Mandatory = $true)]
        [string]$StampKey,

        [Parameter(Mandatory = $true)]
        [string]$Fingerprint,

        [string[]]$RequiredOutputs = @()
    )

    if ($env:SHARPPROOF_INCREMENTAL_RESTORE -cne '1') {
        return $false
    }
    $stampPath = Get-SharpProofStampPath -RepositoryRoot $RepositoryRoot -StampKey $StampKey
    if (-not [IO.File]::Exists($stampPath)) {
        return $false
    }
    foreach ($output in $RequiredOutputs) {
        if ([string]::IsNullOrWhiteSpace($output) -or -not [IO.File]::Exists($output)) {
            return $false
        }
    }
    $recorded = ([IO.File]::ReadAllText($stampPath)).Trim()
    return $recorded -ceq $Fingerprint
}

function Save-SharpProofIncrementalStamp {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot,

        [Parameter(Mandatory = $true)]
        [string]$StampKey,

        [Parameter(Mandatory = $true)]
        [string]$Fingerprint
    )

    if ($env:SHARPPROOF_INCREMENTAL_RESTORE -cne '1') {
        return
    }
    $stampPath = Get-SharpProofStampPath -RepositoryRoot $RepositoryRoot -StampKey $StampKey
    $stampDirectory = Split-Path -Parent $stampPath
    [IO.Directory]::CreateDirectory($stampDirectory) | Out-Null
    [IO.File]::WriteAllText($stampPath, $Fingerprint + "`n", [Text.UTF8Encoding]::new($false))
}

function Get-SharpProofParallelismOverride {
    param(
        [AllowEmptyString()][string]$Value,
        [Parameter(Mandatory = $true)][int]$VisibleProcessors,
        [Parameter(Mandatory = $true)][string]$VariableName
    )

    if ([string]::IsNullOrWhiteSpace($Value)) {
        return $null
    }
    $parsed = 0
    if (-not [int]::TryParse($Value, [Globalization.NumberStyles]::None,
            [Globalization.CultureInfo]::InvariantCulture, [ref]$parsed) -or
        $parsed -lt 1 -or $parsed -gt $VisibleProcessors) {
        throw (
            "$VariableName must be an integer between 1 and the " +
            "container-visible CPU count ($VisibleProcessors).")
    }
    return $parsed
}

function Get-SharpProofCpuBudget {
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)][Collections.Generic.IReadOnlyList[string]]$OverrideVariables,
        [string]$DivisorProperty,
        [string]$PercentProperty,
        [string]$InvalidMessage,
        [switch]$AllVisible
    )

    $visibleProcessors = [Environment]::ProcessorCount
    if ($visibleProcessors -lt 1) {
        throw 'The container did not expose a positive processor count.'
    }
    foreach ($variable in $OverrideVariables) {
        $value = [Environment]::GetEnvironmentVariable(
            $variable, [EnvironmentVariableTarget]::Process)
        $override = Get-SharpProofParallelismOverride `
            $value $visibleProcessors $variable
        if ($null -ne $override) {
            return $override
        }
    }
    $effectiveProcessors = Get-SharpProofEffectiveProcessorCount -VisibleProcessors $visibleProcessors
    if ($AllVisible) {
        return $effectiveProcessors
    }

    $contract = Get-SharpProofAcceptanceContract `
        -RepositoryRoot $RepositoryRoot
    if (-not [string]::IsNullOrWhiteSpace($DivisorProperty)) {
        $divisor = [int]$contract['automation'][$DivisorProperty]
        if ($divisor -lt 1) {
            throw $InvalidMessage
        }
        return [Math]::Max(
            1, [Math]::Floor($effectiveProcessors / $divisor))
    }

    $percent = [int]$contract['automation'][$PercentProperty]
    if ($percent -lt 1 -or $percent -gt 100) {
        throw $InvalidMessage
    }
    return [Math]::Max(
        1, [Math]::Floor($effectiveProcessors * $percent / 100.0))
}

function ConvertTo-SharpProofImmutablePolicy {
    param([Parameter(Mandatory = $true)][Collections.IDictionary]$Values)
    $result = [System.Collections.Immutable.ImmutableDictionary[string, object]]::Empty.WithComparers([StringComparer]::OrdinalIgnoreCase).ToBuilder()
    foreach ($entry in $Values.GetEnumerator()) {
        $immutableValue = if ($entry.Value -is [Collections.IDictionary]) {
            ConvertTo-SharpProofImmutablePolicy -Values $entry.Value
        }
        elseif ($entry.Value -is [array] -or $entry.Value -is [Collections.Immutable.ImmutableArray[string]]) {
            , ([System.Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]$entry.Value))
        }
        else { $entry.Value }
        $result.Add([string]$entry.Key, $immutableValue)
    }
    return , $result.ToImmutable()
}

New-Variable -Scope Script -Name SharpProofParallelismPolicies -Option Constant -Value (
    ConvertTo-SharpProofImmutablePolicy -Values ([ordered]@{
            'test-project' = ([ordered]@{
                    OverrideVariables = [Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@('SHARPPROOF_TEST_PROJECT_PARALLELISM'))
                    DivisorProperty   = 'testProjectCpuDivisor'
                    InvalidMessage    = 'The test-project CPU divisor must be positive.'
                }).AsReadOnly()
            semantic       = ([ordered]@{
                    OverrideVariables = [Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@(
                            'SHARPPROOF_SEMANTIC_TEST_PARALLELISM',
                            'SHARPPROOF_TEST_PROJECT_PARALLELISM'))
                    AllVisible        = $true
                }).AsReadOnly()
            package        = ([ordered]@{
                    OverrideVariables = [Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@('SHARPPROOF_TEST_PROJECT_PARALLELISM'))
                    PercentProperty   = 'packageTestCpuPercent'
                    InvalidMessage    =
                    'The package-test CPU percentage must be between 1 and 100.'
                }).AsReadOnly()
            build          = ([ordered]@{
                    OverrideVariables = [Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@('SHARPPROOF_TEST_PROJECT_PARALLELISM'))
                    PercentProperty   = 'buildCpuPercent'
                    InvalidMessage    =
                    'The build CPU percentage must be between 1 and 100.'
                }).AsReadOnly()
        }).AsReadOnly())

function Get-SharpProofConfiguredParallelism {
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [Parameter(Mandatory = $true)][string]$Policy
    )

    $policyValues = $script:SharpProofParallelismPolicies[$Policy]
    if ($policyValues.ContainsKey('AllVisible') -and [bool]$policyValues['AllVisible']) {
        return Get-SharpProofCpuBudget -RepositoryRoot $RepositoryRoot -OverrideVariables $policyValues['OverrideVariables'] -AllVisible
    }
    if ($policyValues.ContainsKey('DivisorProperty')) {
        return Get-SharpProofCpuBudget -RepositoryRoot $RepositoryRoot -OverrideVariables $policyValues['OverrideVariables'] -DivisorProperty ([string]$policyValues['DivisorProperty']) -InvalidMessage ([string]$policyValues['InvalidMessage'])
    }
    return Get-SharpProofCpuBudget -RepositoryRoot $RepositoryRoot -OverrideVariables $policyValues['OverrideVariables'] -PercentProperty ([string]$policyValues['PercentProperty']) -InvalidMessage ([string]$policyValues['InvalidMessage'])
}

function Get-SharpProofTestProjectParallelism {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true)][string]$RepositoryRoot)

    return Get-SharpProofConfiguredParallelism `
        $RepositoryRoot 'test-project'
}

function Get-SharpProofSemanticTestParallelism {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot
    )

    return Get-SharpProofConfiguredParallelism `
        $RepositoryRoot 'semantic'
}

function Get-SharpProofPackageTestParallelism {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot
    )

    $parallelism = Get-SharpProofConfiguredParallelism `
        $RepositoryRoot 'package'
    # The package wave reserves slots for nested NUnit/MSBuild workers. On a
    # small CI container, flooring the 90% budget from four to three leaves a
    # whole lane idle and lengthens the worker tail. Use every visible lane at
    # that width; explicit SHARPPROOF_TEST_PROJECT_PARALLELISM still wins.
    $visibleProcessors = [Environment]::ProcessorCount
    $override = [Environment]::GetEnvironmentVariable(
        'SHARPPROOF_TEST_PROJECT_PARALLELISM',
        [EnvironmentVariableTarget]::Process)
    if ([string]::IsNullOrWhiteSpace($override) -and
        $visibleProcessors -le 4) {
        return $visibleProcessors
    }
    return $parallelism
}

function Get-SharpProofBuildParallelism {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot
    )

    return Get-SharpProofConfiguredParallelism `
        $RepositoryRoot 'build'
}

function Resolve-SharpProofSolutionTestTimeoutSeconds {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot,

        [Parameter(Mandatory = $true)]
        [int]$TimeoutSeconds,

        [Parameter(Mandatory = $true)]
        [bool]$WasSpecified
    )

    if (-not $WasSpecified) {
        $contractPath = Join-Path $RepositoryRoot 'eng/acceptance/contract.json'
        if (Test-Path -LiteralPath $contractPath -PathType Leaf) {
            $contract = Get-SharpProofAcceptanceContract `
                -RepositoryRoot $RepositoryRoot
            $automation = $null
            $timeoutValue = $null
            $hasTimeout = if ($contract.TryGetValue('automation', [ref]$automation)) {
                if ($automation -is [Collections.Immutable.ImmutableDictionary[string, object]]) {
                    $automation.TryGetValue('solutionTestWallSeconds', [ref]$timeoutValue)
                }
                else {
                    $property = $automation.PSObject.Properties['solutionTestWallSeconds']
                    if ($null -ne $property) {
                        $timeoutValue = $property.Value
                        $true
                    }
                    else { $false }
                }
            }
            else { $false }
            if ($hasTimeout) {
                $TimeoutSeconds = [int]$timeoutValue
            }
            else {
                $TimeoutSeconds = $script:SharpProofSolutionTestTimeoutFallbackSeconds
            }
        }
        else {
            # Changed-test selection fixtures intentionally contain only the
            # files needed for dependency discovery, not the acceptance contract.
            $TimeoutSeconds = $script:SharpProofSolutionTestTimeoutFallbackSeconds
        }
    }
    if ($TimeoutSeconds -lt 1 -or $TimeoutSeconds -gt 86400) {
        throw 'Solution-test timeout must be between 1 and 86400 seconds.'
    }
    return $TimeoutSeconds
}

function Get-SharpProofTestAssemblyPath {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$ProjectPath,

        [Parameter(Mandatory = $true)]
        [ValidateSet('Debug', 'Release')]
        [string]$Configuration
    )

    $normalizedProjectPath = $ProjectPath.Replace('\', '/')
    $project = if ([IO.Path]::IsPathRooted($normalizedProjectPath)) {
        [IO.Path]::GetFullPath($normalizedProjectPath)
    }
    else {
        [IO.Path]::GetFullPath((Join-Path (Get-Location) $normalizedProjectPath))
    }
    if (-not (Test-Path -LiteralPath $project -PathType Leaf)) {
        throw "Test project was not found: '$ProjectPath'."
    }

    [xml]$document = Get-Content -LiteralPath $project -Raw
    $frameworkBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
    $document.SelectNodes("//*[local-name()='TargetFramework']") |
        ForEach-Object { [string]$_.InnerText } |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
        ForEach-Object { $frameworkBuilder.Add($_) }
    $frameworks = $frameworkBuilder.ToImmutable()
    if ($frameworks.Length -ne 1) {
        throw (
            'Direct vstest requires exactly one TargetFramework in ' +
            "'$ProjectPath'; use dotnet test for multi-target projects.")
    }
    $assemblyName = $document.SelectNodes("//*[local-name()='AssemblyName']") |
        ForEach-Object { [string]$_.InnerText } |
        Where-Object { -not [string]::IsNullOrWhiteSpace($_) } |
        Select-Object -First 1
    if ($null -eq $assemblyName) {
        $assemblyName = [IO.Path]::GetFileNameWithoutExtension($project)
    }
    $repositoryDirectory = [IO.DirectoryInfo]::new((Split-Path -Parent $project))
    while ($null -ne $repositoryDirectory -and
        -not (Test-Path -LiteralPath (Join-Path $repositoryDirectory.FullName 'global.json') -PathType Leaf)) {
        $repositoryDirectory = $repositoryDirectory.Parent
    }
    if ($null -eq $repositoryDirectory) {
        throw "Could not find the repository for '$ProjectPath'."
    }
    $projectName = [IO.Path]::GetFileNameWithoutExtension($project)
    $assembly = Join-Path $repositoryDirectory.FullName (
        'artifacts/bin/' + $projectName + '/' + $Configuration + '/' +
        $frameworks[0] + '/' + $assemblyName + '.dll')
    if (-not (Test-Path -LiteralPath $assembly -PathType Leaf)) {
        throw (
            "Built test assembly was not found at '$assembly'; run a " +
            'matching build before using -NoBuild.')
    }
    return [IO.Path]::GetFullPath($assembly)
}

function Stop-SharpProofCompilerServer {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$SharedCompilationId
    )

    $dotnetCommand = Get-Command `
        dotnet `
        -CommandType Application `
        -ErrorAction Stop | Select-Object -First 1
    $dotnetItem = Get-Item -LiteralPath $dotnetCommand.Source
    $dotnetTarget = $dotnetItem.ResolveLinkTarget($true)
    $dotnetPath = if ($null -eq $dotnetTarget) {
        $dotnetItem.FullName
    }
    else {
        $dotnetTarget.FullName
    }
    $sdkVersionBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
    & $dotnetPath --version | ForEach-Object { $sdkVersionBuilder.Add([string]$_) }
    $sdkVersionExitCode = $LASTEXITCODE
    $sdkVersionOutput = $sdkVersionBuilder.ToImmutable()
    if ($sdkVersionExitCode -ne 0 -or $sdkVersionOutput.Length -ne 1) {
        throw 'Could not resolve the active .NET SDK compiler server.'
    }
    $sdkVersion = ([string]$sdkVersionOutput[0]).Trim()
    if ([string]::IsNullOrWhiteSpace($sdkVersion)) {
        throw 'The active .NET SDK version was empty.'
    }
    $compilerServer = Join-Path `
    ([IO.Path]::GetDirectoryName($dotnetPath)) `
        "sdk/$sdkVersion/Roslyn/bincore/VBCSCompiler.dll"
    if (-not (Test-Path -LiteralPath $compilerServer -PathType Leaf)) {
        throw "The active Roslyn compiler server was not found: $compilerServer"
    }

    $startInfo = [Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $dotnetPath
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    foreach ($argument in @(
            'exec',
            $compilerServer,
            "-pipename:$SharedCompilationId",
            '-shutdown')) {
        [void]$startInfo.ArgumentList.Add($argument)
    }
    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $startInfo
    try {
        if (-not $process.Start()) {
            throw "Could not stop compiler server $SharedCompilationId."
        }
        $standardOutput = $process.StandardOutput.ReadToEndAsync()
        $standardError = $process.StandardError.ReadToEndAsync()
        if (-not $process.WaitForExit(10000)) {
            $process.Kill($true)
            $process.WaitForExit()
            throw "Compiler server $SharedCompilationId did not stop promptly."
        }
        $stdout = $standardOutput.GetAwaiter().GetResult()
        $stderr = $standardError.GetAwaiter().GetResult()
        if ($process.ExitCode -ne 0) {
            throw (
                "Compiler server $SharedCompilationId shutdown failed with " +
                "exit code $($process.ExitCode): $stdout$stderr")
        }
    }
    finally {
        $process.Dispose()
    }
}

function Invoke-SharpProofParallelDotnetBuilds {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [Collections.Generic.IReadOnlyList[object]]$Builds,

        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot,

        [Parameter(Mandatory = $true)]
        [ValidateRange(1, 1024)]
        [int]$Parallelism,

        [Parameter(Mandatory = $true)]
        [ValidateRange(1, 86400)]
        [int]$TimeoutSeconds,

        [switch]$Quiet
    )

    if ($Builds.Count -eq 0) {
        return
    }
    Assert-SharpProofContainer `
        'Parallel builds require the canonical Linux container.'

    $lanesPerBuild = [Math]::Max(
        1,
        [Math]::Floor($Parallelism / $Builds.Count))
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    $running = [Collections.Immutable.ImmutableList[object]]::Empty.ToBuilder()
    $compilerServerScope = [Guid]::NewGuid().ToString('N')
    try {
        foreach ($build in $Builds) {
            $name = [string]$build.Name
            $arguments = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
            $arguments.AddRange([string[]]@($build.Arguments))
            if ([string]::IsNullOrWhiteSpace($name) -or
                $arguments.Count -lt 2 -or
                [string]$arguments[0] -cne 'build') {
                throw 'Parallel build entries require a name and build arguments.'
            }
            $sharedCompilationId =
            "sharpproof-parallel-$compilerServerScope-$name"
            $arguments.AddRange([string[]]@(
                    "/m:$lanesPerBuild",
                    '/nodeReuse:false',
                    '-p:UseSharedCompilation=true',
                    "-p:SharedCompilationId=$sharedCompilationId"))
            $effectiveArguments = Add-SharpProofStaticGraphArgument -ImmutableArguments $arguments.ToImmutable()
            $startInfo = New-SharpProofParallelProcessStartInfo `
                -FileName 'dotnet' `
                -WorkingDirectory $RepositoryRoot `
                -Arguments $effectiveArguments `
                -Environment ([ordered]@{
                    UseSharedCompilation      = 'true'
                    SharedCompilationId       = $sharedCompilationId
                    'MSBUILDDISABLENODEREUSE' = '1'
                }).AsReadOnly()
            $started = Start-SharpProofParallelProcess `
                -StartInfo $startInfo `
                -FailureMessage "Could not start build $name."
            $running.Add(([ordered]@{
                        Name                = $name
                        Arguments           = $effectiveArguments
                        SharedCompilationId = $sharedCompilationId
                        Process             = $started.Process
                        StartedUtc          = $started.StartedUtc
                        StandardOutput      = $started.StandardOutput
                        StandardError       = $started.StandardError
                    }).AsReadOnly())
        }

        foreach ($active in $running.ToImmutable()) {
            $remaining = $deadline - [DateTime]::UtcNow
            if ($remaining -le [TimeSpan]::Zero -or
                -not $active.Process.WaitForExit(
                    [int][Math]::Ceiling($remaining.TotalMilliseconds))) {
                throw "Parallel builds exceeded $TimeoutSeconds seconds."
            }
        }

        $failures = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
        foreach ($active in $running.ToImmutable()) {
            $stdout = $active.StandardOutput.GetAwaiter().GetResult()
            $stderr = $active.StandardError.GetAwaiter().GetResult()
            $exitCode = $active.Process.ExitCode
            if (-not $Quiet -or $exitCode -ne 0) {
                Write-Host "--- Build $($active.Name) ---"
                if ($Quiet) {
                    Write-SharpProofFailureOutput (
                        [string]$stdout + [string]$stderr)
                }
                else {
                    if (-not [string]::IsNullOrWhiteSpace($stdout)) {
                        Write-Host $stdout.TrimEnd()
                    }
                    if (-not [string]::IsNullOrWhiteSpace($stderr)) {
                        Write-Host $stderr.TrimEnd()
                    }
                }
            }
            if ($exitCode -ne 0) {
                $failures.Add(
                    "$($active.Name) exited ${exitCode}: " +
                    ($active.Arguments -join ' '))
            }
        }
        if ($failures.Count -ne 0) {
            throw "Parallel builds failed:`n$($failures -join "`n")"
        }
        foreach ($active in $running.ToImmutable()) {
            Stop-SharpProofCompilerServer `
                -SharedCompilationId $active.SharedCompilationId
        }
    }
    finally {
        foreach ($active in $running.ToImmutable()) {
            Stop-SharpProofParallelProcess -Process $active.Process
        }
    }
}

function Invoke-SharpProofParallelDotnetTests {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [Collections.Generic.IReadOnlyList[object]]$Tests,

        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot,

        [Parameter(Mandatory = $true)]
        [ValidateRange(1, 1024)]
        [int]$Parallelism,

        [Parameter(Mandatory = $true)]
        [ValidateRange(1, 86400)]
        [int]$TimeoutSeconds,

        [Parameter(Mandatory = $true)]
        [scriptblock]$Prepare,

        [Parameter(Mandatory = $true)]
        [string]$Label,

        [switch]$Quiet
    )

    Assert-SharpProofContainer `
        'Parallel tests require the canonical Linux container.'
    $pending = [Collections.Immutable.ImmutableList[object]]::Empty.ToBuilder()
    foreach ($test in $Tests) {
        $name = [string]$test.Name
        $slots = if ((($test -is [Collections.IDictionary] -and $test.Keys -contains 'Slots') -or ($test -isnot [Collections.IDictionary] -and $test.PSObject.Properties.Name -contains 'Slots'))) {
            [int]$test.Slots
        }
        elseif ((($test -is [Collections.IDictionary] -and $test.Keys -contains 'Exclusive') -or ($test -isnot [Collections.IDictionary] -and $test.PSObject.Properties.Name -contains 'Exclusive')) -and
            [bool]$test.Exclusive) {
            $Parallelism
        }
        else {
            1
        }
        if ([string]::IsNullOrWhiteSpace($name) -or
            $slots -lt 1 -or $slots -gt $Parallelism) {
            throw (
                "Parallel $Label entries require a name and valid slot count.")
        }
        $pending.Add(([ordered]@{
                    Test  = $test
                    Slots = $slots
                }).AsReadOnly())
    }

    $running = [Collections.Immutable.ImmutableList[object]]::Empty.ToBuilder()
    $completed = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
    $failures = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
    $activeSlots = 0
    $deadline = [DateTime]::UtcNow.AddSeconds($TimeoutSeconds)
    try {
        while ($pending.Count -gt 0 -or $running.Count -gt 0) {
            while ($pending.Count -gt 0) {
                $liveParallelism = Get-SharpProofDynamicWaveParallelism -BaseParallelism $Parallelism
                $availableSlots = $liveParallelism - $activeSlots
                $next = $pending |
                    Where-Object { $_.Slots -le $availableSlots } |
                    Select-Object -First 1
                if ($null -eq $next -and $activeSlots -eq 0) {
                    $next = $pending | Select-Object -First 1
                }
                if ($null -eq $next) {
                    break
                }
                [void]$pending.Remove($next)
                $test = $next.Test
                $invocation = & $Prepare $test
                if ($null -eq $invocation -or
                    (($invocation -is [Collections.IDictionary] -and $invocation.Keys -notcontains 'Arguments') -or ($invocation -isnot [Collections.IDictionary] -and $invocation.PSObject.Properties.Name -notcontains 'Arguments'))) {
                    throw "The $Label preparation did not return arguments."
                }
                $startInfo = New-SharpProofParallelProcessStartInfo `
                    -FileName 'dotnet' `
                    -WorkingDirectory $RepositoryRoot `
                    -Arguments @($invocation.Arguments) `
                    -Environment $(if (
                        (($invocation -is [Collections.IDictionary] -and $invocation.Keys -contains 'Environment') -or ($invocation -isnot [Collections.IDictionary] -and $invocation.PSObject.Properties.Name -contains 'Environment'))) {
                        $invocation.Environment
                    }
                    else {
                        $null
                    })
                $started = Start-SharpProofParallelProcess `
                    -StartInfo $startInfo `
                    -FailureMessage "Could not start $Label '$($test.Name)'."
                $running.Add(([ordered]@{
                            Test           = $test
                            Slots          = $next.Slots
                            Process        = $started.Process
                            ExitTask       = $started.Process.WaitForExitAsync()
                            StartedUtc     = $started.StartedUtc
                            StandardOutput = $started.StandardOutput
                            StandardError  = $started.StandardError
                        }).AsReadOnly())
                $activeSlots += $next.Slots
            }

            if ([DateTime]::UtcNow -ge $deadline) {
                throw "Parallel $Label tests exceeded $TimeoutSeconds seconds."
            }
            if ($running.Count -gt 0) {
                $remaining = $deadline - [DateTime]::UtcNow
                $exitTasks = [Threading.Tasks.Task[]]@(
                    $running | ForEach-Object { $_.ExitTask })
                $remainingMilliseconds = [int][Math]::Max(
                    1,
                    [Math]::Ceiling($remaining.TotalMilliseconds))
                if ([Threading.Tasks.Task]::WaitAny(
                        $exitTasks,
                        $remainingMilliseconds) -lt 0) {
                    throw "Parallel $Label tests exceeded $TimeoutSeconds seconds."
                }
            }
            $finishedBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
            foreach ($active in $running.ToImmutable()) {
                if ($active.ExitTask.IsCompleted) {
                    $finishedBuilder.Add($active)
                }
            }
            $finished = $finishedBuilder.ToImmutable()
            foreach ($active in $finished) {
                $active.Process.WaitForExit()
                $stdout = $active.StandardOutput.GetAwaiter().GetResult()
                $stderr = $active.StandardError.GetAwaiter().GetResult()
                $exitCode = $active.Process.ExitCode
                $elapsed = [long](
                    ($active.Process.ExitTime.ToUniversalTime() -
                    $active.StartedUtc).TotalMilliseconds)
                if (-not $Quiet -or $exitCode -ne 0) {
                    Write-Host "--- $Label $($active.Test.Name) ---"
                    if ($Quiet) {
                        Write-SharpProofFailureOutput (
                            [string]$stdout + [string]$stderr)
                    }
                    else {
                        if (-not [string]::IsNullOrWhiteSpace($stdout)) {
                            Write-Host $stdout.TrimEnd()
                        }
                        if (-not [string]::IsNullOrWhiteSpace($stderr)) {
                            Write-Host $stderr.TrimEnd()
                        }
                    }
                }
                if ($exitCode -ne 0) {
                    $failures.Add(
                        "$($active.Test.Name) exited $exitCode.")
                }
                $completed.Add(([ordered]@{
                            Test                = $active.Test
                            ElapsedMilliseconds = $elapsed
                            ExitCode            = $exitCode
                            StandardOutput      = [string]$stdout
                            StandardError       = [string]$stderr
                        }).AsReadOnly())
                [void]$running.Remove($active)
                $activeSlots -= $active.Slots
                Stop-SharpProofParallelProcess -Process $active.Process
            }
        }
    }
    finally {
        foreach ($active in $running.ToImmutable()) {
            Stop-SharpProofParallelProcess -Process $active.Process
        }
    }

    return ([ordered]@{
            Completed = $completed.ToImmutable()
            Failures  = $failures.ToImmutable()
        }).AsReadOnly()
}

function New-SharpProofParallelProcessStartInfo {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$FileName,

        [Parameter(Mandatory = $true)]
        [string]$WorkingDirectory,

        [Parameter(Mandatory = $true)]
        [string[]]$Arguments,

        [System.Collections.IDictionary]$Environment
    )

    $startInfo = [Diagnostics.ProcessStartInfo]::new()
    $startInfo.FileName = $FileName
    $startInfo.WorkingDirectory = $WorkingDirectory
    $startInfo.UseShellExecute = $false
    $startInfo.CreateNoWindow = $true
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    if ($null -ne $Environment) {
        foreach ($entry in $Environment.GetEnumerator()) {
            $startInfo.Environment[[string]$entry.Key] = [string]$entry.Value
        }
    }
    foreach ($argument in $Arguments) {
        [void]$startInfo.ArgumentList.Add($argument)
    }
    return $startInfo
}

function Start-SharpProofParallelProcess {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [Diagnostics.ProcessStartInfo]$StartInfo,

        [Parameter(Mandatory = $true)]
        [string]$FailureMessage
    )

    $process = [Diagnostics.Process]::new()
    $process.StartInfo = $StartInfo
    if (-not $process.Start()) {
        $process.Dispose()
        throw $FailureMessage
    }
    return ([ordered]@{
            Process        = $process
            StartedUtc     = $process.StartTime.ToUniversalTime()
            StandardOutput = $process.StandardOutput.ReadToEndAsync()
            StandardError  = $process.StandardError.ReadToEndAsync()
        }).AsReadOnly()
}

function Stop-SharpProofParallelProcess {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [Diagnostics.Process]$Process
    )

    if (-not $Process.HasExited) {
        $Process.Kill($true)
        $Process.WaitForExit()
    }
    $Process.Dispose()
}

function New-SharpProofCoverageContext {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$RepositoryRoot,

        [AllowEmptyString()]
        [string]$CoverageSettings = '',

        [AllowEmptyString()]
        [string]$CoverageResultsDirectory = '',

        [switch]$CreateResultsDirectory
    )

    $hasCoverageSettings =
    -not [string]::IsNullOrWhiteSpace($CoverageSettings)
    $hasCoverageResults =
    -not [string]::IsNullOrWhiteSpace($CoverageResultsDirectory)
    $enabled = $hasCoverageSettings -or $hasCoverageResults
    if ($hasCoverageSettings -xor $hasCoverageResults) {
        throw (
            'CoverageSettings and CoverageResultsDirectory must be supplied ' +
            'together.')
    }
    $settings = if ($enabled) {
        (Resolve-Path -LiteralPath $CoverageSettings -ErrorAction Stop).Path
    }
    else {
        ''
    }
    $results = if ($enabled) {
        [IO.Path]::GetFullPath($CoverageResultsDirectory)
    }
    else {
        ''
    }
    if ($CreateResultsDirectory -and $enabled) {
        [IO.Directory]::CreateDirectory($results) | Out-Null
    }
    return ([ordered]@{
            Enabled            = $enabled
            Settings           = $settings
            Results            = $results
            IsolatedOutputRoot = if ($enabled) {
                Join-Path $RepositoryRoot (
                    '.sharpproof-coverage-output-' +
                    [Guid]::NewGuid().ToString('N'))
            }
            else {
                ''
            }
        }).AsReadOnly()
}

function Remove-SharpProofOwnedDirectory {
    [CmdletBinding()]
    param(
        [AllowEmptyString()]
        [string]$Directory
    )

    if (-not [string]::IsNullOrWhiteSpace($Directory) -and
        [IO.Directory]::Exists($Directory)) {
        [IO.Directory]::Delete($Directory, $true)
    }
}

function Add-SharpProofCoverageArguments {
    [CmdletBinding(DefaultParameterSetName = 'Native')]
    param(
        [Parameter(Mandatory = $true, ParameterSetName = 'Native')]
        [string[]]$Arguments,

        [Parameter(ParameterSetName = 'Immutable')]
        [AllowEmptyCollection()]
        [Collections.Immutable.ImmutableArray[string]]$ImmutableArguments,

        [Parameter(Mandatory = $true)]
        [bool]$Enabled,

        [AllowEmptyString()]
        [string]$Settings = ''
    )

    $argumentBuilder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
    if ($PSCmdlet.ParameterSetName -ceq 'Immutable') {
        if ($ImmutableArguments.IsDefault) {
            throw [ArgumentNullException]::new('ImmutableArguments')
        }
        foreach ($argument in $ImmutableArguments) { $argumentBuilder.Add($argument) }
    }
    else {
        foreach ($argument in $Arguments) { $argumentBuilder.Add($argument) }
    }
    if ($Enabled) {
        $argumentBuilder.Add('--settings')
        $argumentBuilder.Add($Settings)
        $argumentBuilder.Add('--collect')
        $argumentBuilder.Add('Code Coverage;Format=Cobertura')
    }
    return , $argumentBuilder.ToImmutable()
}

function Resolve-SharpProofCoverageLineCredits {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [AllowEmptyCollection()]
        [Collections.IEnumerable]$Ranges,

        [Parameter(Mandatory = $true)]
        [int]$Number,

        [Parameter(Mandatory = $true)]
        [string]$SourcePath
    )

    $Ranges = [Collections.Immutable.ImmutableArray]::CreateRange[object]([object[]]@($Ranges))
    $permitted = $false
    $credits = [Collections.Immutable.ImmutableHashSet[int]]::Empty.ToBuilder()
    foreach ($range in $Ranges) {
        if ($Number -ge $range.startLine -and
            $Number -le $range.endLine) {
            $permitted = $true
            if ($range.creditLine -gt 0) {
                [void]$credits.Add([int]$range.creditLine)
            }
        }
    }
    if (-not $permitted) {
        throw (
            'Coverage report sequence point is outside the authenticated ' +
            "PDB universe: '${SourcePath}:$Number'.")
    }
    # An empty array is a permitted line with no creditable start, not a miss.
    # Keep all overlapping starts; a single nearest range loses valid credit.
    return , [Collections.Immutable.ImmutableArray]::CreateRange[int]($credits.ToImmutable())
}

# Compile the line accumulator after module/source authentication. Each index
# retains the same range, integer, direct-hit, and MAX validation for one source.
function New-SharpProofCoverageLineCreditIndex {
    [CmdletBinding()]
    param([Parameter(Mandatory = $true)][AllowEmptyCollection()][Collections.IEnumerable]$Ranges)
    if ($null -eq ('SharpProof.Automation.CoverageLineCreditIndex' -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Xml;
namespace SharpProof.Automation
{
    public sealed class CoverageLineCreditIndex
    {
        private readonly int[][] ranges;
        public CoverageLineCreditIndex(int[][] ranges)
        {
            this.ranges = new int[ranges.Length][];
            for (int i = 0; i < ranges.Length; i++)
            {
                var range = ranges[i];
                if (range == null || range.Length != 3 || range[0] <= 0 || range[1] < range[0] || range[2] < 0)
                    throw new ArgumentException("Invalid authenticated coverage range.", nameof(ranges));
                this.ranges[i] = (int[])range.Clone();
            }
        }
        public sealed class ClassGroup
        {
            public string Module { get; }
            public string Filename { get; }
            public List<XmlElement> Classes { get; } = new List<XmlElement>();
            public ClassGroup(string module, string filename) { Module = module; Filename = filename; }
        }
        public List<ClassGroup> Group(XmlNodeList classes, IEnumerable<string> expectedAssemblies, string reportPath)
        {
            var expected = new HashSet<string>(expectedAssemblies, StringComparer.Ordinal);
            var groups = new Dictionary<string, ClassGroup>(StringComparer.Ordinal);
            foreach (XmlElement item in classes)
            {
                var package = item.ParentNode?.ParentNode as XmlElement;
                if (package == null || !package.HasAttribute("name"))
                    throw new InvalidOperationException("Coverage report class has no package identity: " + reportPath);
                string module = package.GetAttribute("name");
                if (!expected.Contains(module)) continue;
                if (!item.HasAttribute("filename"))
                    throw new InvalidOperationException("Coverage report class has no source filename: " + reportPath);
                string filename = item.GetAttribute("filename").Replace('\\', '/');
                string key = module + ":" + filename;
                if (!groups.TryGetValue(key, out ClassGroup group))
                {
                    group = new ClassGroup(module, filename);
                    groups.Add(key, group);
                }
                group.Classes.Add(item);
            }
            return new List<ClassGroup>(groups.Values);
        }
        public int[] MergeClasses(IEnumerable<XmlElement> classes, IDictionary<int, int> hits,
            IDictionary<int, int> reportedHits, IDictionary<int, object> creditCache,
            string sourcePath, string reportPath)
        {
            int lines = 0, validated = 0;
            foreach (var item in classes)
            {
                int count = Merge(item.SelectNodes(".//line"), hits, reportedHits, creditCache, sourcePath, reportPath);
                lines += count;
                validated++;
            }
            return new int[] { lines, validated };
        }
        public int Merge(XmlNodeList lines, IDictionary<int, int> hits, IDictionary<int, int> reportedHits,
            IDictionary<int, object> creditCache, string sourcePath, string reportPath)
        {
            foreach (XmlElement line in lines)
            {
                if (!int.TryParse(line.GetAttribute("number"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int number)
                    || !int.TryParse(line.GetAttribute("hits"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int count)
                    || number <= 0 || count < 0)
                    throw new InvalidOperationException("Coverage report contains a malformed sequence point: " + reportPath);
                if (!creditCache.TryGetValue(number, out object stored))
                {
                    stored = Resolve(number, sourcePath);
                    creditCache.Add(number, stored);
                }
                if (!reportedHits.TryGetValue(number, out int previous) || count > previous)
                    reportedHits[number] = count;
                if (count > 0)
                    foreach (int credit in (IEnumerable<int>)stored)
                        if (count > hits[credit]) hits[credit] = count;
            }
            return lines.Count;
        }
        public int[] Resolve(int number, string sourcePath)
        {
            bool permitted = false;
            var credits = new HashSet<int>();
            foreach (var range in ranges)
            {
                if (number < range[0] || number > range[1]) continue;
                permitted = true;
                if (range[2] > 0) credits.Add(range[2]);
            }
            if (!permitted)
                throw new InvalidOperationException("Coverage report sequence point is outside the authenticated PDB universe: '" + sourcePath + ":" + number + "'.");
            var result = new int[credits.Count];
            credits.CopyTo(result);
            return result;
        }
    }
}
"@
    }
    $values = [Collections.Immutable.ImmutableArray]::CreateBuilder[int[]]()
    foreach ($range in $Ranges) {
        $values.Add([int[]]@([int]$range.startLine, [int]$range.endLine, [int]$range.creditLine))
    }
    return [SharpProof.Automation.CoverageLineCreditIndex]::new([int[][]]@($values.ToImmutable()))
}

function New-SharpProofIsolatedTestOutput {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [string]$SourceDirectory,

        [Parameter(Mandatory = $true)]
        [string]$DestinationDirectory
    )

    Assert-SharpProofContainer `
        'Isolated test outputs require the canonical Linux container.'
    $source = (Resolve-Path `
            -LiteralPath $SourceDirectory `
            -ErrorAction Stop).Path
    if (-not (Test-Path -LiteralPath $source -PathType Container)) {
        throw "Test output source is not a directory: $source"
    }
    $destination = [IO.Path]::GetFullPath($DestinationDirectory)
    if (Test-Path -LiteralPath $destination) {
        throw "Isolated test output already exists: $destination"
    }
    [IO.Directory]::CreateDirectory(
        [IO.Path]::GetDirectoryName($destination)) | Out-Null

    & /bin/cp --archive --link -- $source $destination
    if ($LASTEXITCODE -ne 0) {
        throw (
            'Could not hard-link the isolated test output at ' +
            "$destination.")
    }

    # Static managed coverage replaces instrumented assemblies on disk. Keep
    # immutable dependencies hard-linked, but give every collector process its
    # own managed binaries and PDBs so instrumentation and restoration cannot
    # race another shard.
    foreach ($file in Get-ChildItem `
            -LiteralPath $destination `
            -Recurse `
            -File `
            -ErrorAction Stop | Where-Object {
            $_.Extension -in @('.dll', '.pdb')
        }) {
        $temporary =
        $file.FullName + '.' + [Guid]::NewGuid().ToString('N') + '.tmp'
        [IO.File]::Copy($file.FullName, $temporary, $false)
        Move-Item `
            -LiteralPath $temporary `
            -Destination $file.FullName `
            -Force
    }

    return $destination
}

Export-ModuleMember -Function @(
    'Assert-SharpProofContainer',
    'Assert-SharpProofTestSwitches',
    'Add-SharpProofStaticGraphArgument',
    'Add-SharpProofMsbuildParallelismArgument',
    'Add-SharpProofDynamicMsBuildArguments',
    'Add-SharpProofNUnitWorkerArguments',
    'Get-SharpProofConcurrencyLeaseDirectory',
    'Test-SharpProofConcurrencyCoordinationEnabled',
    'Get-SharpProofActiveLeaseCount',
    'Get-SharpProofEffectiveProcessorCount',
    'Get-SharpProofDynamicMsBuildMaxCpuCount',
    'Get-SharpProofDynamicWaveParallelism',
    'Get-SharpProofRestoreInputFingerprint',
    'Test-SharpProofIncrementalStampUpToDate',
    'Save-SharpProofIncrementalStamp',
    'Get-SharpProofBuildParallelism',
    'Get-SharpProofPackageTestParallelism',
    'Get-SharpProofSemanticTestParallelism',
    'Get-SharpProofTestProjectParallelism',
    'Resolve-SharpProofSolutionTestTimeoutSeconds',
    'Get-SharpProofTestAssemblyPath',
    'Get-SharpProofDotnetWrapperPath',
    'Start-SharpProofEncodedPowerShell',
    'Invoke-SharpProofCheckedCommand',
    'Write-SharpProofFailureOutput',
    'Invoke-SharpProofGitText',
    'Initialize-SharpProofFixtureRepository',
    'Invoke-SharpProofTimedPhase',
    'Invoke-SharpProofParallelDotnetBuilds',
    'Invoke-SharpProofParallelDotnetTests',
    'New-SharpProofParallelProcessStartInfo',
    'New-SharpProofCoverageContext',
    'Resolve-SharpProofCoverageLineCredits',
    'New-SharpProofCoverageLineCreditIndex',
    'Remove-SharpProofOwnedDirectory',
    'Add-SharpProofCoverageArguments',
    'Invoke-SharpProofRequiredDotnet',
    'New-SharpProofIsolatedTestOutput',
    'Stop-SharpProofCompilerServer')
