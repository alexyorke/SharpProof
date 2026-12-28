[CmdletBinding()]
param(
    [string]$ConfigPath = '.grype.yaml',
    [string]$OutputPath = 'artifacts/toolchain-vulnerabilities.json'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
Import-Module (Join-Path $PSScriptRoot 'SharpProof.ContainerExecution.psm1') -Force
. (Join-Path $PSScriptRoot 'Resolve-SharpProofContainedPath.ps1')
Assert-SharpProofContainer 'Image vulnerability scanning requires the canonical Linux amd64 tooling container.'

$resolvedConfig = Resolve-SharpProofContainedPath -Root $repositoryRoot -Path $ConfigPath -ParameterName 'ConfigPath'
if (-not (Test-Path -LiteralPath $resolvedConfig -PathType Leaf)) {
    throw "Grype configuration file was not found: $resolvedConfig"
}
$resolvedOutput = Resolve-SharpProofContainedPath -Root $repositoryRoot -Path $OutputPath -ParameterName 'OutputPath'
$outputDirectory = Split-Path -Parent $resolvedOutput
if (-not [string]::IsNullOrWhiteSpace($outputDirectory)) {
    [void][IO.Directory]::CreateDirectory($outputDirectory)
}

# The scanners are not part of the image, which every CI lane pulls. A scan
# fetches the pinned release into its scratch directory under /tmp, which the
# catalog below excludes. A copy already on PATH is used as it is.
function Resolve-ScanTool {
    param([string]$Name, [string]$Root)
    $installed = Get-Command $Name -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
    if ($null -ne $installed) {
        return $installed.Source
    }
    $pins = Get-Content -LiteralPath (Join-Path $repositoryRoot 'eng/security/scan-tools.json') -Raw | ConvertFrom-Json
    $pin = $pins.$Name
    $directory = Join-Path $Root $Name
    [void][IO.Directory]::CreateDirectory($directory)
    $archive = Join-Path $directory 'release.tar.gz'
    Invoke-WebRequest -Uri $pin.url -OutFile $archive -MaximumRetryCount 4 -RetryIntervalSec 10 `
        -ConnectionTimeoutSeconds 30 -OperationTimeoutSeconds 120
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ine $pin.sha256) {
        throw "$Name $($pin.version) does not match its pinned checksum."
    }
    & tar -xzf $archive -C $directory $Name
    if ($LASTEXITCODE -ne 0) {
        throw "Cannot extract $Name $($pin.version)."
    }
    return Join-Path $directory $Name
}

# Grype expands and migrates its database alongside the downloaded archive.
# Their combined peak can exceed the CI lane's 4 GiB /tmp mount. Use the
# container's writable home directory, outside the separate tmpfs mounts
# for .dotnet and .nuget. Each scan owns and removes its private directory.
$scanTempRoot = Join-Path $HOME ('sharpproof-image-scan-' + [Guid]::NewGuid().ToString('N'))
$syftCacheRoot = Join-Path $scanTempRoot 'syft-cache'
$dbCacheRoot = Join-Path $scanTempRoot 'grype-db'
$sbomPath = Join-Path $scanTempRoot 'rootfs.syft.json'
[void][IO.Directory]::CreateDirectory($syftCacheRoot)
[void][IO.Directory]::CreateDirectory($dbCacheRoot)

$previousEnv = @{
    SYFT_CHECK_FOR_APP_UPDATE              = $env:SYFT_CHECK_FOR_APP_UPDATE
    SYFT_CACHE_DIR                         = $env:SYFT_CACHE_DIR
    SYFT_GOLANG_CAPTURE_SYMBOLS            = $env:SYFT_GOLANG_CAPTURE_SYMBOLS
    SYFT_DOTNET_EXCLUDE_PROJECT_REFERENCES = $env:SYFT_DOTNET_EXCLUDE_PROJECT_REFERENCES
    GRYPE_DB_CACHE_DIR                     = $env:GRYPE_DB_CACHE_DIR
    GRYPE_CHECK_FOR_APP_UPDATE             = $env:GRYPE_CHECK_FOR_APP_UPDATE
}

try {
    $syftPath = Resolve-ScanTool 'syft' $scanTempRoot
    $grypePath = Resolve-ScanTool 'grype' $scanTempRoot
    $env:SYFT_CHECK_FOR_APP_UPDATE = 'false'
    $env:SYFT_CACHE_DIR = $syftCacheRoot
    $env:SYFT_GOLANG_CAPTURE_SYMBOLS = 'extended-stdlib'
    $env:SYFT_DOTNET_EXCLUDE_PROJECT_REFERENCES = 'false'
    $env:GRYPE_DB_CACHE_DIR = $dbCacheRoot
    $env:GRYPE_CHECK_FOR_APP_UPDATE = 'false'

    # Catalog the assembled container rootfs with Syft's full `image` cataloger
    # preset (matching `docker:<image>` / `oci-archive:` coverage across dpkg,
    # .NET, npm, Go, Rust, and ELF binaries) without mounting the Docker socket
    # or pulling a second container image. Exclude runtime virtual filesystems,
    # host bind mounts, task scratch under /tmp, and per-run user caches.
    $syftArguments = @(
        'scan', 'dir:/',
        '--override-default-catalogers', 'image',
        '--exclude', './proc/**',
        '--exclude', './sys/**',
        '--exclude', './dev/**',
        '--exclude', './run/**',
        '--exclude', './tmp/**',
        '--exclude', './workspace/**',
        '--exclude', './home/sharpproof/**',
        '--exclude', './git-common/**',
        '--exclude', './mnt/**',
        '--exclude', './media/**',
        '--exclude', './lost+found/**',
        '--output', "syft-json=$sbomPath"
    )
    & $syftPath @syftArguments
    if ($LASTEXITCODE -ne 0) {
        throw "Syft rootfs SBOM generation failed with exit code $LASTEXITCODE."
    }
    if (-not (Test-Path -LiteralPath $sbomPath -PathType Leaf) -or (Get-Item -LiteralPath $sbomPath).Length -eq 0) {
        throw "Syft did not write a rootfs SBOM to $sbomPath."
    }
    $sbom = Get-Content -LiteralPath $sbomPath -Raw | ConvertFrom-Json
    $sbomDistro = if ($null -ne $sbom -and $null -ne $sbom.PSObject.Properties['distro']) { $sbom.distro } else { $null }
    $sbomDistroId = if ($null -ne $sbomDistro -and $null -ne $sbomDistro.PSObject.Properties['id']) { [string]$sbomDistro.id } else { '' }
    if ([string]::IsNullOrWhiteSpace($sbomDistroId)) {
        throw 'Syft rootfs SBOM is missing container OS distro detection; refusing an incomplete scan.'
    }
    if ($null -eq $sbom.PSObject.Properties['artifacts'] -or @($sbom.artifacts).Count -eq 0) {
        throw 'Syft rootfs SBOM contains zero artifacts; refusing an incomplete scan.'
    }

    $grypeArguments = @(
        "sbom:$sbomPath",
        '--config', $resolvedConfig,
        '--only-fixed',
        '--fail-on', 'high',
        '--output', 'table',
        '--output', "json=$resolvedOutput"
    )
    & $grypePath @grypeArguments
    $scanExitCode = $LASTEXITCODE

    if (-not (Test-Path -LiteralPath $resolvedOutput -PathType Leaf) -or (Get-Item -LiteralPath $resolvedOutput).Length -eq 0) {
        throw "Grype did not write a vulnerability report to $resolvedOutput."
    }
    $report = Get-Content -LiteralPath $resolvedOutput -Raw | ConvertFrom-Json
    $reportDistro = if ($null -ne $report -and $null -ne $report.PSObject.Properties['distro']) { $report.distro } else { $null }
    $reportDistroName = if ($null -ne $reportDistro -and $null -ne $reportDistro.PSObject.Properties['name']) { [string]$reportDistro.name } else { '' }
    if ([string]::IsNullOrWhiteSpace($reportDistroName)) {
        throw 'Grype report is missing container OS distro detection; refusing an incomplete scan.'
    }
    if ($null -eq $report.PSObject.Properties['matches']) {
        throw 'Grype report is missing the matches array.'
    }

    if ($scanExitCode -ne 0) {
        throw "Toolchain image vulnerability scan failed with exit code $scanExitCode."
    }
}
finally {
    foreach ($entry in $previousEnv.GetEnumerator()) {
        [Environment]::SetEnvironmentVariable($entry.Key, $entry.Value)
    }
    if (Test-Path -LiteralPath $scanTempRoot) {
        Remove-Item -LiteralPath $scanTempRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
