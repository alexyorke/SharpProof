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
