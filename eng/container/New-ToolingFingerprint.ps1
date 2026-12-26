[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$OutputPath,

    [string]$SourceRoot = '',

    [string]$LintRoot = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Get-NormalizedSha256([string]$Path) {
    $raw = [IO.File]::ReadAllText($Path, [Text.UTF8Encoding]::new($false))
    $normalized = $raw.Replace("`r`n", "`n")
    $bytes = [Text.Encoding]::UTF8.GetBytes($normalized)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $hash = $sha.ComputeHash($bytes)
        return ([BitConverter]::ToString($hash)).Replace('-', '').ToLowerInvariant()
    }
    finally {
        $sha.Dispose()
    }
}

$entries = if ([string]::IsNullOrWhiteSpace($SourceRoot)) {
    [ordered]@{
        'Dockerfile'                 = '/opt/sharpproof/Dockerfile'
        'Install-ScriptTools.ps1'    = '/opt/sharpproof/Install-ScriptTools.ps1'
        'New-ContainerContract.ps1'  = '/opt/sharpproof/New-ContainerContract.ps1'
        'New-ToolingFingerprint.ps1' = '/opt/sharpproof/New-ToolingFingerprint.ps1'
        'Prepare-NativePayload.ps1'  = '/opt/sharpproof/Prepare-NativePayload.ps1'
        'dev-command.sh'             = '/usr/local/bin/sp'
        'dev-init.sh'                = '/usr/local/bin/sharpproof-dev-init'
        'entrypoint.sh'              = '/usr/local/bin/sharpproof-container'
        'hybrid-command.sh'          = '/usr/local/bin/sharpproof-hybrid'
        'lease-exec.sh'              = '/usr/local/bin/sharpproof-lease-exec'
        'lint/package-lock.json'     = '/opt/sharpproof/lint/package-lock.json'
        'lint/package.json'          = '/opt/sharpproof/lint/package.json'
        'loop-command.sh'            = '/usr/local/bin/sharpproof-loop'
        'toolchain.json'             = '/opt/sharpproof/toolchain.json'
    }
}
else {
    $root = [IO.Path]::GetFullPath($SourceRoot)
    $resolvedLintRoot = if (-not [string]::IsNullOrWhiteSpace($LintRoot)) {
        [IO.Path]::GetFullPath($LintRoot)
    }
    else {
        Join-Path (Split-Path -Parent $root) 'lint'
    }
    [ordered]@{
        'Dockerfile'                 = Join-Path $root 'Dockerfile'
        'Install-ScriptTools.ps1'    = Join-Path $root 'Install-ScriptTools.ps1'
        'New-ContainerContract.ps1'  = Join-Path $root 'New-ContainerContract.ps1'
        'New-ToolingFingerprint.ps1' = Join-Path $root 'New-ToolingFingerprint.ps1'
        'Prepare-NativePayload.ps1'  = Join-Path $root 'Prepare-NativePayload.ps1'
        'dev-command.sh'             = Join-Path $root 'dev-command.sh'
        'dev-init.sh'                = Join-Path $root 'dev-init.sh'
        'entrypoint.sh'              = Join-Path $root 'entrypoint.sh'
        'hybrid-command.sh'          = Join-Path $root 'hybrid-command.sh'
        'lease-exec.sh'              = Join-Path $root 'lease-exec.sh'
        'lint/package-lock.json'     = Join-Path $resolvedLintRoot 'package-lock.json'
        'lint/package.json'          = Join-Path $resolvedLintRoot 'package.json'
        'loop-command.sh'            = Join-Path $root 'loop-command.sh'
        'toolchain.json'             = Join-Path $root 'toolchain.json'
    }
}

$files = [ordered]@{}
$lines = [Collections.Generic.List[string]]::new()
foreach ($key in ($entries.Keys | Sort-Object)) {
    $path = [string]$entries[$key]
    if (-not (Test-Path -LiteralPath $path -PathType Leaf)) {
        throw "Tooling fingerprint input is missing: $path"
    }
    $digest = Get-NormalizedSha256 -Path $path
    $files[$key] = $digest
    $lines.Add("${key}=${digest}")
}

$combinedBytes = [Text.Encoding]::UTF8.GetBytes(($lines -join "`n") + "`n")
$sha = [Security.Cryptography.SHA256]::Create()
try {
    $fingerprintSha256 = ([BitConverter]::ToString($sha.ComputeHash($combinedBytes))).Replace('-', '').ToLowerInvariant()
}
finally {
    $sha.Dispose()
}

$catalog = Get-Content -LiteralPath ([string]$entries['toolchain.json']) -Raw | ConvertFrom-Json
$manifest = [ordered]@{
    schemaVersion         = 1
    fingerprintSha256     = $fingerprintSha256
    dotnetSdkVersion      = [string]$catalog.dotnet.sdkVersion
    dotnetBaseImageDigest = [string]$catalog.dotnet.baseImageDigest
    powershellVersion     = [string]$catalog.powershell.version
    z3Version             = [string]$catalog.z3.version
    z3LibraryBytes        = [int64]$catalog.z3.libraryBytes
    z3LibrarySha256       = [string]$catalog.z3.librarySha256
    files                 = $files
}

$parent = Split-Path -Parent ([IO.Path]::GetFullPath($OutputPath))
[IO.Directory]::CreateDirectory($parent) | Out-Null
$json = ($manifest | ConvertTo-Json -Depth 4) + "`n"
[IO.File]::WriteAllText($OutputPath, $json, [Text.UTF8Encoding]::new($false))
