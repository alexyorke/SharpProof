# Pure host-parity helper functions shared by Invoke-SharpProof.ps1 and tests.
# Compatible with Windows PowerShell 5.1+ and PowerShell 7+.

function Get-SharpProofComposeProjectName {
    param(
        [Parameter(Mandatory = $true)][string]$RepositoryRoot,
        [AllowEmptyString()][string]$ExplicitProjectName = ''
    )

    if (-not [string]::IsNullOrWhiteSpace($ExplicitProjectName)) {
        return $ExplicitProjectName
    }
    $leaf = Split-Path -Leaf $RepositoryRoot
    return [regex]::Replace($leaf.ToLowerInvariant(), '[^a-z0-9_-]', '')
}

function ConvertTo-SharpProofDockerHostPath {
    param([Parameter(Mandatory = $true)][string]$Path)

    return $Path.Replace('\', '/')
}

function Get-SharpProofWorktreeMountPlan {
    param(
        [Parameter(Mandatory = $true)][string]$GitCommonDirectory,
        [Parameter(Mandatory = $true)][string]$GitDirectory,
        [bool]$IsWindowsHost = ($env:OS -eq 'Windows_NT')
    )

    $normalizedCommon = $GitCommonDirectory.Replace('\', '/').TrimEnd('/')
    $normalizedGit = $GitDirectory.Replace('\', '/').TrimEnd('/')
    $comparison = if ($IsWindowsHost) { [StringComparison]::OrdinalIgnoreCase } else { [StringComparison]::Ordinal }

    if ([string]::Equals($normalizedGit, $normalizedCommon, $comparison)) {
        return [ordered]@{
            IsWorktree         = $false
            CommonHostPath     = $normalizedCommon
            PointerContents    = ''
            CommonVolumeArg    = ''
            PointerMountTarget = '/workspace/SharpProof/.git:ro'
        }
    }

    $commonPrefix = $normalizedCommon + '/'
    if (-not $normalizedGit.StartsWith($commonPrefix, $comparison)) {
        throw 'Worktree metadata must be contained in the resolved Git common directory.'
    }
    $relative = $normalizedGit.Substring($commonPrefix.Length)
    return [ordered]@{
        IsWorktree         = $true
        CommonHostPath     = $normalizedCommon
        PointerContents    = "gitdir: /git-common/$relative`n"
        CommonVolumeArg    = "${normalizedCommon}:/git-common:ro"
        PointerMountTarget = '/workspace/SharpProof/.git:ro'
    }
}

function Get-SharpProofCiParityEnvironment {
    param(
        [AllowEmptyString()][string]$ExistingPackageVersion = ''
    )

    $packageVersion = if (-not [string]::IsNullOrWhiteSpace($ExistingPackageVersion)) {
        $ExistingPackageVersion
    }
    else {
        '0.0.0-ci.1.1'
    }
    return [ordered]@{
        SHARPPROOF_CONTAINER_CPU_LIMIT    = '4'
        SHARPPROOF_CONTAINER_MEMORY_LIMIT = '12g'
        SHARPPROOF_TMPFS_SIZE             = '4g'
        GITHUB_ACTIONS                    = 'true'
        SHARPPROOF_CONCURRENCY_LEASE      = '0'
        SHARPPROOF_CI_PACKAGE_VERSION     = $packageVersion
    }
}

function Get-SharpProofCleanCacheSpec {
    param(
        [Parameter(Mandatory = $true)][string]$ProjectName,
        [AllowEmptyString()][string]$RunId = ''
    )

    $suffix = if (-not [string]::IsNullOrWhiteSpace($RunId)) {
        $RunId
    }
    else {
        [Guid]::NewGuid().ToString('N').Substring(0, 12)
    }
    return [ordered]@{
        ComposeOverride = 'eng/ci/compose.clean-cache.yaml'
        NuGetVolume     = "${ProjectName}-clean-nuget-${suffix}"
        DotNetVolume    = "${ProjectName}-clean-dotnet-${suffix}"
    }
}

function Get-SharpProofDevWorkflowPlan {
    param(
        [Parameter(Mandatory = $true)][string]$Command,
        [AllowEmptyString()][string]$ExplicitMode = '',
        [AllowEmptyString()][string]$EnvMode = '',
        [AllowEmptyString()][string]$ExplicitStorage = '',
        [AllowEmptyString()][string]$EnvStorage = '',
        [AllowNull()][object]$ExplicitSharedNuGetCache = $null,
        [AllowEmptyString()][string]$EnvSharedNuGetCache = '',
        [AllowNull()][object]$ExplicitMsbuildMaxCpuCount = $null,
        [AllowEmptyString()][string]$EnvMsbuildMaxCpuCount = '',
        [bool]$CiParity = $false,
        [bool]$CleanCache = $false,
        [bool]$IsGithubActions = $false,
        [bool]$UpdateGolden = $false
    )

    $isCiOrParity = $CiParity -or $IsGithubActions
    $iterativeCommands = @('build', 'test', 'test-changed', 'quick', 'worker-tests', 'portable-tests', 'restore')
    $inPlaceSourceCommands = @('corpus-update')

    $requestedMode = if (-not [string]::IsNullOrWhiteSpace($ExplicitMode)) {
        $ExplicitMode
    }
    elseif (-not [string]::IsNullOrWhiteSpace($EnvMode)) {
        $EnvMode
    }
    else {
        'auto'
    }
    if ($requestedMode -notin @('auto', 'tooling', 'hybrid', 'loop')) {
        throw "Unsupported mode '$requestedMode'. Expected auto, tooling, hybrid, or loop."
    }

    if ($isCiOrParity) {
        $effectiveMode = 'tooling'
    }
    elseif ($requestedMode -ne 'auto') {
        $effectiveMode = $requestedMode
    }
    elseif ($Command -in $inPlaceSourceCommands) {
        $effectiveMode = 'hybrid'
    }
    elseif ($Command -in $iterativeCommands) {
        $effectiveMode = if ($UpdateGolden) { 'hybrid' } else { 'loop' }
    }
    else {
        $effectiveMode = 'tooling'
    }

    $requestedStorage = if (-not [string]::IsNullOrWhiteSpace($ExplicitStorage)) {
        $ExplicitStorage
    }
    elseif (-not [string]::IsNullOrWhiteSpace($EnvStorage)) {
        $EnvStorage
    }
    else {
        if ($isCiOrParity) { 'ext4' } else { 'ram' }
    }
    if ($requestedStorage -notin @('ext4', 'ram')) {
        throw "Unsupported storage '$requestedStorage'. Expected ext4 or ram."
    }
    $effectiveStorage = if ($isCiOrParity) { 'ext4' } else { $requestedStorage }

    if ($CleanCache -or $isCiOrParity) {
        $effectiveSharedNuGet = $false
    }
    elseif ($null -ne $ExplicitSharedNuGetCache) {
        $effectiveSharedNuGet = [bool]$ExplicitSharedNuGetCache
    }
    elseif (-not [string]::IsNullOrWhiteSpace($EnvSharedNuGetCache)) {
        $effectiveSharedNuGet = ($EnvSharedNuGetCache -cne '0' -and $EnvSharedNuGetCache -ine 'false')
    }
    else {
        $effectiveSharedNuGet = $true
    }

    $effectiveMsbuildMaxCpu = 0
    if (-not $isCiOrParity) {
        if ($null -ne $ExplicitMsbuildMaxCpuCount) {
            $effectiveMsbuildMaxCpu = [int]$ExplicitMsbuildMaxCpuCount
        }
        elseif (-not [string]::IsNullOrWhiteSpace($EnvMsbuildMaxCpuCount)) {
            $parsed = 0
            if (-not [int]::TryParse($EnvMsbuildMaxCpuCount, [ref]$parsed) -or $parsed -lt 0 -or $parsed -gt 256) {
                throw "SHARPPROOF_MSBUILD_MAX_CPU_COUNT must be an integer from 0 to 256."
            }
            $effectiveMsbuildMaxCpu = $parsed
        }
        elseif ($effectiveMode -in @('hybrid', 'loop')) {
            $effectiveMsbuildMaxCpu = 4
        }
    }

    return [ordered]@{
        Mode               = $effectiveMode
        Storage            = $effectiveStorage
        SharedNuGetCache   = $effectiveSharedNuGet
        MsbuildMaxCpuCount = $effectiveMsbuildMaxCpu
    }
}
