[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$NativeRoot,

    [Parameter(Mandatory = $true)]
    [string]$OutputRoot,

    [Parameter(Mandatory = $true)]
    [string]$CatalogPath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$resolvedNativeRoot = [IO.Path]::GetFullPath($NativeRoot)
$resolvedOutputRoot = [IO.Path]::GetFullPath($OutputRoot)
$resolvedCatalogPath = [IO.Path]::GetFullPath($CatalogPath)

$catalog = Get-Content -LiteralPath $resolvedCatalogPath -Raw | ConvertFrom-Json
$z3 = $catalog.z3
$version = [string]$z3.version

$entries = @(
    @{ Rid = 'linux-x64'; FileName = 'libz3.so'; Bytes = [int64]$z3.libraryBytes; Sha256 = [string]$z3.librarySha256 }
    @{ Rid = 'linux-arm64'; FileName = 'libz3.so'; Bytes = [int64]$z3.linuxArm64.libraryBytes; Sha256 = [string]$z3.linuxArm64.librarySha256 }
    @{ Rid = 'linux-musl-x64'; FileName = 'libz3.so'; Bytes = [int64]$z3.linuxMuslX64.libraryBytes; Sha256 = [string]$z3.linuxMuslX64.librarySha256 }
    @{ Rid = 'linux-musl-arm64'; FileName = 'libz3.so'; Bytes = [int64]$z3.linuxMuslArm64.libraryBytes; Sha256 = [string]$z3.linuxMuslArm64.librarySha256 }
    @{ Rid = 'freebsd-x64'; FileName = 'libz3.so'; Bytes = [int64]$z3.freebsdX64.libraryBytes; Sha256 = [string]$z3.freebsdX64.librarySha256 }
    @{ Rid = 'freebsd-arm64'; FileName = 'libz3.so'; Bytes = [int64]$z3.freebsdArm64.libraryBytes; Sha256 = [string]$z3.freebsdArm64.librarySha256 }
    @{ Rid = 'win-x64'; FileName = 'libz3.dll'; Bytes = [int64]$z3.windows.libraryBytes; Sha256 = [string]$z3.windows.librarySha256 }
    @{ Rid = 'win-arm64'; FileName = 'libz3.dll'; Bytes = [int64]$z3.windowsArm64.libraryBytes; Sha256 = [string]$z3.windowsArm64.librarySha256 }
    @{ Rid = 'win-x86'; FileName = 'libz3.dll'; Bytes = [int64]$z3.windowsX86.libraryBytes; Sha256 = [string]$z3.windowsX86.librarySha256 }
    @{ Rid = 'osx-arm64'; FileName = 'libz3.dylib'; Bytes = [int64]$catalog.macos.arm64.libraryBytes; Sha256 = [string]$catalog.macos.arm64.librarySha256 }
    @{ Rid = 'osx-x64'; FileName = 'libz3.dylib'; Bytes = [int64]$catalog.macos.x64.libraryBytes; Sha256 = [string]$catalog.macos.x64.librarySha256 }
)

$pending = [Collections.Generic.List[hashtable]]::new()
foreach ($entry in $entries) {
    $sourcePath = Join-Path $resolvedNativeRoot "z3/$version/$($entry.Rid)/$($entry.FileName)"
    if (-not (Test-Path -LiteralPath $sourcePath -PathType Leaf)) {
        throw "Pinned native Z3 payload is missing: $sourcePath"
    }
    $targetDirectory = Join-Path $resolvedOutputRoot $entry.Rid
    $targetPath = Join-Path $targetDirectory "$($entry.FileName).br"
    $stampPath = "$targetPath.sha256"
    $cached = $false
    if ((Test-Path -LiteralPath $targetPath -PathType Leaf) -and
        (Test-Path -LiteralPath $stampPath -PathType Leaf)) {
        $existingStamp = (Get-Content -LiteralPath $stampPath -Raw).Trim()
        if ($existingStamp -ceq $entry.Sha256 -and (Get-Item -LiteralPath $targetPath).Length -gt 0) {
            $cached = $true
        }
    }
    if (-not $cached) {
        $pending.Add(@{
                Rid             = $entry.Rid
                SourcePath      = $sourcePath
                TargetDirectory = $targetDirectory
                TargetPath      = $targetPath
                StampPath       = $stampPath
                Bytes           = $entry.Bytes
                Sha256          = $entry.Sha256
            })
    }
}

if ($pending.Count -eq 0) {
    return
}

$throttle = [Math]::Max(1, [Math]::Min($pending.Count, [Environment]::ProcessorCount))
$pending | ForEach-Object -Parallel {
    $ErrorActionPreference = 'Stop'
    Set-StrictMode -Version Latest
    $item = $_
    $bytes = [IO.File]::ReadAllBytes($item.SourcePath)
    if ($bytes.LongLength -ne $item.Bytes) {
        throw "Pinned native Z3 payload length mismatch for $($item.Rid): expected $($item.Bytes), found $($bytes.LongLength)."
    }
    $actualSha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes)).ToLowerInvariant()
    if ($actualSha256 -cne $item.Sha256) {
        throw "Pinned native Z3 payload SHA-256 mismatch for $($item.Rid): expected $($item.Sha256), found $actualSha256."
    }
    [void][IO.Directory]::CreateDirectory($item.TargetDirectory)
    $tempPath = Join-Path $item.TargetDirectory ('.compress-' + [Guid]::NewGuid().ToString('N') + '.tmp')
    try {
        $output = [IO.FileStream]::new(
            $tempPath,
            [IO.FileMode]::CreateNew,
            [IO.FileAccess]::Write,
            [IO.FileShare]::None)
        try {
            $brotli = [IO.Compression.BrotliStream]::new(
                $output,
                [IO.Compression.CompressionLevel]::SmallestSize,
                $true)
            try {
                $brotli.Write($bytes, 0, $bytes.Length)
            }
            finally {
                $brotli.Dispose()
            }
            $output.Flush($true)
        }
        finally {
            $output.Dispose()
        }
        [IO.File]::Move($tempPath, $item.TargetPath, $true)
        [IO.File]::WriteAllText($item.StampPath, $item.Sha256 + "`n", [Text.UTF8Encoding]::new($false))
    }
    finally {
        if (Test-Path -LiteralPath $tempPath -PathType Leaf) {
            Remove-Item -LiteralPath $tempPath -Force
        }
    }
} -ThrottleLimit $throttle
