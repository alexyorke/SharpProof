[CmdletBinding()]
param(
    [string]$RepositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path,
    [string]$ImageToolchainPath = '/opt/sharpproof/toolchain.json',
    [string]$ImageFingerprintPath = '/opt/sharpproof/tooling-fingerprint.json',
    [string]$ContainerContractPath = '',
    [string]$NativeRoot = '',
    [string]$ImageDockerfilePath = '/opt/sharpproof/Dockerfile',
    [string]$ImageEntrypointPath = '/usr/local/bin/sharpproof-container',
    [string]$ImageInstallScriptToolsPath = '/opt/sharpproof/Install-ScriptTools.ps1',
    [string]$ImagePrepareNativePayloadPath = '/opt/sharpproof/Prepare-NativePayload.ps1',
    [string]$ImageNewContainerContractPath = '/opt/sharpproof/New-ContainerContract.ps1',
    [switch]$AsJson
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Get-NormalizedFileSha256([string]$Path) {
    $raw = [IO.File]::ReadAllText($Path, [Text.UTF8Encoding]::new($false))
    $normalized = $raw.Replace("`r`n", "`n")
    $bytes = [Text.Encoding]::UTF8.GetBytes($normalized)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        return ([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-', '').ToLowerInvariant()
    }
    finally {
        $sha.Dispose()
    }
}

$remediation = "Run 'SHARPPROOF_IMAGE_REGISTRY=ghcr.io/alexyorke/sharpproof-tooling ./ci.sh image-pull' or './ci.sh image' (PowerShell: '.\ci.ps1 image-pull' or '.\ci.ps1 image')."
$resolvedRoot = (Resolve-Path -LiteralPath $RepositoryRoot).Path
$workspaceContainerDir = Join-Path $resolvedRoot 'eng/container'
$workspaceToolchainPath = Join-Path $workspaceContainerDir 'toolchain.json'

$checks = [Collections.Generic.List[object]]::new()
function Add-FreshnessCheck([string]$Name, [string]$Status, [string]$Message, [string]$Action = '') {
    $checks.Add(([ordered]@{
                name    = $Name
                status  = $Status
                message = $Message
                action  = $Action
            }).AsReadOnly())
}

if (-not (Test-Path -LiteralPath $workspaceToolchainPath -PathType Leaf)) {
    if ($AsJson) {
        ConvertTo-Json -InputObject @($checks) -Depth 6
    }
    else {
        @($checks)
    }
    return
}

$workspaceCatalog = Get-Content -LiteralPath $workspaceToolchainPath -Raw | ConvertFrom-Json

if ([string]::IsNullOrWhiteSpace($ContainerContractPath)) {
    $ContainerContractPath = if (-not [string]::IsNullOrWhiteSpace($env:SHARPPROOF_CONTAINER_CONTRACT)) {
        $env:SHARPPROOF_CONTAINER_CONTRACT
    }
    else {
        '/etc/sharpproof/container-contract.json'
    }
}
if ([string]::IsNullOrWhiteSpace($NativeRoot)) {
    $NativeRoot = if (-not [string]::IsNullOrWhiteSpace($env:SHARPPROOF_NATIVE_ROOT)) {
        $env:SHARPPROOF_NATIVE_ROOT
    }
    else {
        '/opt/sharpproof/native'
    }
}

# 1. Toolchain catalog & container-contract parity
$toolchainDrifts = [Collections.Generic.List[string]]::new()
if (-not (Test-Path -LiteralPath $ImageToolchainPath -PathType Leaf)) {
    $toolchainDrifts.Add("image toolchain manifest missing ($ImageToolchainPath)")
}
else {
    $workspaceToolchainHash = Get-NormalizedFileSha256 -Path $workspaceToolchainPath
    $imageToolchainHash = Get-NormalizedFileSha256 -Path $ImageToolchainPath
    if ($workspaceToolchainHash -cne $imageToolchainHash) {
        $imageCatalog = Get-Content -LiteralPath $ImageToolchainPath -Raw | ConvertFrom-Json
        if ([string]$imageCatalog.dotnet.sdkVersion -cne [string]$workspaceCatalog.dotnet.sdkVersion) {
            $toolchainDrifts.Add("dotnet.sdkVersion image=$($imageCatalog.dotnet.sdkVersion) workspace=$($workspaceCatalog.dotnet.sdkVersion)")
        }
        if ([string]$imageCatalog.dotnet.baseImageDigest -cne [string]$workspaceCatalog.dotnet.baseImageDigest) {
            $toolchainDrifts.Add('dotnet.baseImageDigest differs')
        }
        if ([string]$imageCatalog.powershell.version -cne [string]$workspaceCatalog.powershell.version) {
            $toolchainDrifts.Add("powershell.version image=$($imageCatalog.powershell.version) workspace=$($workspaceCatalog.powershell.version)")
        }
        if ([string]$imageCatalog.z3.version -cne [string]$workspaceCatalog.z3.version) {
            $toolchainDrifts.Add("z3.version image=$($imageCatalog.z3.version) workspace=$($workspaceCatalog.z3.version)")
        }
        if ([int64]$imageCatalog.z3.libraryBytes -ne [int64]$workspaceCatalog.z3.libraryBytes) {
            $toolchainDrifts.Add("z3.libraryBytes image=$($imageCatalog.z3.libraryBytes) workspace=$($workspaceCatalog.z3.libraryBytes)")
        }
        if ([string]$imageCatalog.z3.librarySha256 -cne [string]$workspaceCatalog.z3.librarySha256) {
            $toolchainDrifts.Add('z3.librarySha256 differs')
        }
        if ($toolchainDrifts.Count -eq 0) {
            $toolchainDrifts.Add('eng/container/toolchain.json content differs from image /opt/sharpproof/toolchain.json')
        }
    }
}

if (Test-Path -LiteralPath $ContainerContractPath -PathType Leaf) {
    $contract = Get-Content -LiteralPath $ContainerContractPath -Raw | ConvertFrom-Json
    if ([string]$contract.dotnetSdkVersion -cne [string]$workspaceCatalog.dotnet.sdkVersion) {
        $toolchainDrifts.Add("container-contract dotnetSdkVersion=$($contract.dotnetSdkVersion) workspace=$($workspaceCatalog.dotnet.sdkVersion)")
    }
    if ([string]$contract.dotnetBaseImageDigest -cne [string]$workspaceCatalog.dotnet.baseImageDigest) {
        $toolchainDrifts.Add('container-contract dotnetBaseImageDigest differs from workspace toolchain.json')
    }
    if ([int64]$contract.z3LibraryBytes -ne [int64]$workspaceCatalog.z3.libraryBytes) {
        $toolchainDrifts.Add("container-contract z3LibraryBytes=$($contract.z3LibraryBytes) workspace=$($workspaceCatalog.z3.libraryBytes)")
    }
    if ([string]$contract.z3LibrarySha256 -cne [string]$workspaceCatalog.z3.librarySha256) {
        $toolchainDrifts.Add('container-contract z3LibrarySha256 differs from workspace toolchain.json')
    }
}

if ($toolchainDrifts.Count -gt 0) {
    Add-FreshnessCheck 'tooling-toolchain' 'error' ("Tooling image toolchain drift detected: $($toolchainDrifts -join '; ').") $remediation
}
else {
    Add-FreshnessCheck 'tooling-toolchain' 'ok' "Tooling image toolchain matches workspace eng/container/toolchain.json (SDK $($workspaceCatalog.dotnet.sdkVersion), Z3 $($workspaceCatalog.z3.version))."
}

# 2. Dockerfile & container scripts fingerprint parity
$driftedFiles = [Collections.Generic.List[string]]::new()
if (Test-Path -LiteralPath $ImageFingerprintPath -PathType Leaf) {
    $fingerprint = Get-Content -LiteralPath $ImageFingerprintPath -Raw | ConvertFrom-Json
    foreach ($property in $fingerprint.files.PSObject.Properties) {
        $fileName = [string]$property.Name
        $imageHash = [string]$property.Value
        $isLintInput = $fileName.StartsWith('lint/', [StringComparison]::Ordinal)
        $workspacePath = if ($isLintInput) {
            Join-Path (Join-Path $resolvedRoot 'eng') $fileName
        }
        else {
            Join-Path $workspaceContainerDir $fileName
        }
        $displayName = if ($isLintInput) {
            "eng/$fileName"
        }
        else {
            "eng/container/$fileName"
        }
        if (-not (Test-Path -LiteralPath $workspacePath -PathType Leaf)) {
            $driftedFiles.Add("$displayName (missing in workspace)")
            continue
        }
        $workspaceHash = Get-NormalizedFileSha256 -Path $workspacePath
        if ($workspaceHash -cne $imageHash) {
            $driftedFiles.Add($displayName)
        }
    }
    if ($driftedFiles.Count -gt 0) {
        Add-FreshnessCheck 'tooling-fingerprint' 'error' ("Tooling image fingerprint mismatch in: $($driftedFiles -join ', ').") $remediation
    }
    else {
        $shortFingerprint = ([string]$fingerprint.fingerprintSha256).Substring(0, [Math]::Min(12, ([string]$fingerprint.fingerprintSha256).Length))
        Add-FreshnessCheck 'tooling-fingerprint' 'ok' "Tooling image fingerprint matches workspace eng/container/ ($shortFingerprint)."
    }
}
else {
    $fallbackPairs = [ordered]@{
        'Dockerfile'                = $ImageDockerfilePath
        'entrypoint.sh'             = $ImageEntrypointPath
        'Install-ScriptTools.ps1'   = $ImageInstallScriptToolsPath
        'Prepare-NativePayload.ps1' = $ImagePrepareNativePayloadPath
        'New-ContainerContract.ps1' = $ImageNewContainerContractPath
    }
    foreach ($fileName in $fallbackPairs.Keys) {
        $imagePath = [string]$fallbackPairs[$fileName]
        $workspacePath = Join-Path $workspaceContainerDir $fileName
        if ((Test-Path -LiteralPath $imagePath -PathType Leaf) -and
            (Test-Path -LiteralPath $workspacePath -PathType Leaf)) {
            if ((Get-NormalizedFileSha256 -Path $imagePath) -cne (Get-NormalizedFileSha256 -Path $workspacePath)) {
                $driftedFiles.Add("eng/container/$fileName")
            }
        }
    }
    if ($driftedFiles.Count -gt 0) {
        Add-FreshnessCheck 'tooling-fingerprint' 'error' ("Tooling image predates fingerprint manifest and differs in: $($driftedFiles -join ', ').") $remediation
    }
    else {
        Add-FreshnessCheck 'tooling-fingerprint' 'warning' 'Tooling image predates /opt/sharpproof/tooling-fingerprint.json; Dockerfile drift cannot be fully verified.' $remediation
    }
}

# 3. Installed native Linux x64 Z3 payload size parity
$z3Path = Join-Path $NativeRoot ("z3/$($workspaceCatalog.z3.version)/linux-x64/libz3.so")
if (-not (Test-Path -LiteralPath $z3Path -PathType Leaf)) {
    Add-FreshnessCheck 'tooling-native-z3' 'error' "Expected native Z3 payload not found at $z3Path." $remediation
}
else {
    $actualBytes = [int64](Get-Item -LiteralPath $z3Path).Length
    $expectedBytes = [int64]$workspaceCatalog.z3.libraryBytes
    if ($actualBytes -ne $expectedBytes) {
        Add-FreshnessCheck 'tooling-native-z3' 'error' "Installed libz3.so size ($actualBytes bytes) differs from workspace toolchain.json ($expectedBytes bytes)." $remediation
    }
    else {
        Add-FreshnessCheck 'tooling-native-z3' 'ok' "Installed libz3.so matches workspace toolchain.json ($actualBytes bytes)."
    }
}

if ($AsJson) {
    ConvertTo-Json -InputObject @($checks) -Depth 6
}
else {
    @($checks)
}
