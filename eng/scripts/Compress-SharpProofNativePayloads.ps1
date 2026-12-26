[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$NativeRoot,

    [Parameter(Mandatory = $true)]
    [string]$OutputRoot,

    [Parameter(Mandatory = $true)]
    [string]$CatalogPath,

    [Parameter()]
    [string]$CacheRoot = ''
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

function Resolve-SharpProofNativeBrCacheRoot {
    param([string]$ExplicitCacheRoot)

    $candidate = if (-not [string]::IsNullOrWhiteSpace($ExplicitCacheRoot)) {
        $ExplicitCacheRoot.Trim()
    }
    elseif (-not [string]::IsNullOrWhiteSpace($env:SHARPPROOF_NATIVE_BR_CACHE)) {
        $env:SHARPPROOF_NATIVE_BR_CACHE.Trim()
    }
    else {
        ''
    }

    if (-not [string]::IsNullOrWhiteSpace($candidate)) {
        if ($candidate -in @('none', '0', 'false', 'off')) {
            return ''
        }
        return [IO.Path]::GetFullPath($candidate)
    }

    # In CI, the workflow restores or prepares an ignored host cache directory
    # outside artifacts/ so it never enters source snapshots or evidence.
    $ciWorkspaceCache = '/workspace/SharpProof/.cache/sharpproof-native-br'
    if (Test-Path -LiteralPath $ciWorkspaceCache -PathType Container) {
        return $ciWorkspaceCache
    }

    # Locally in the canonical container, /home/sharpproof/.dotnet is backed by
    # the persistent dotnet-home volume even when dev overlays redirect
    # DOTNET_CLI_HOME to /tmp/dotnet-home, and is cleared by --clean-cache.
    if ($env:HOME -ceq '/home/sharpproof' -and
        (Test-Path -LiteralPath '/home/sharpproof/.dotnet' -PathType Container)) {
        return '/home/sharpproof/.dotnet/sharpproof-native-br'
    }

    if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_CLI_HOME)) {
        return Join-Path ([IO.Path]::GetFullPath($env:DOTNET_CLI_HOME)) 'sharpproof-native-br'
    }

    return ''
}

$resolvedNativeRoot = [IO.Path]::GetFullPath($NativeRoot)
$resolvedOutputRoot = [IO.Path]::GetFullPath($OutputRoot)
$resolvedCatalogPath = [IO.Path]::GetFullPath($CatalogPath)
$resolvedCacheRoot = Resolve-SharpProofNativeBrCacheRoot -ExplicitCacheRoot $CacheRoot
$cacheVersionRoot = if ([string]::IsNullOrWhiteSpace($resolvedCacheRoot)) {
    ''
}
else {
    Join-Path $resolvedCacheRoot 'v1'
}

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
        $cachePath = if ([string]::IsNullOrWhiteSpace($cacheVersionRoot)) {
            ''
        }
        else {
            Join-Path $cacheVersionRoot "$($entry.Sha256)-$($entry.Rid)-$($entry.FileName).br"
        }
        $pending.Add(@{
                Rid             = $entry.Rid
                SourcePath      = $sourcePath
                TargetDirectory = $targetDirectory
                TargetPath      = $targetPath
                StampPath       = $stampPath
                CacheDirectory  = $cacheVersionRoot
                CachePath       = $cachePath
                Bytes           = $entry.Bytes
                Sha256          = $entry.Sha256
            })
    }
}

if ($pending.Count -eq 0) {
    return
}

$stopwatch = [Diagnostics.Stopwatch]::StartNew()
$throttle = [Math]::Max(1, [Math]::Min($pending.Count, [Environment]::ProcessorCount))
$results = @($pending | ForEach-Object -Parallel {
        $ErrorActionPreference = 'Stop'
        Set-StrictMode -Version Latest
        $item = $_

        # Always verify the pinned source payload first so a cache entry can
        # never mask a tampered or mismatched native binary.
        $sourceInfo = [IO.FileInfo]::new($item.SourcePath)
        if ($sourceInfo.Length -ne $item.Bytes) {
            throw "Pinned native Z3 payload length mismatch for $($item.Rid): expected $($item.Bytes), found $($sourceInfo.Length)."
        }
        $sourceStream = [IO.File]::OpenRead($item.SourcePath)
        try {
            $actualSha256 = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($sourceStream)).ToLowerInvariant()
        }
        finally {
            $sourceStream.Dispose()
        }
        if ($actualSha256 -cne $item.Sha256) {
            throw "Pinned native Z3 payload SHA-256 mismatch for $($item.Rid): expected $($item.Sha256), found $actualSha256."
        }

        [void][IO.Directory]::CreateDirectory($item.TargetDirectory)
        $tempPath = Join-Path $item.TargetDirectory ('.compress-' + [Guid]::NewGuid().ToString('N') + '.tmp')
        $cacheHit = $false

        # Verify any candidate cached .br payload by streaming Brotli
        # decompression and checking the exact decompressed length and SHA-256.
        if (-not [string]::IsNullOrWhiteSpace($item.CachePath) -and
            (Test-Path -LiteralPath $item.CachePath -PathType Leaf)) {
            try {
                $cachedLength = [IO.FileInfo]::new($item.CachePath).Length
                if ($cachedLength -gt 0 -and $cachedLength -lt $item.Bytes) {
                    $decodedBytes = 0L
                    $hasher = [Security.Cryptography.IncrementalHash]::CreateHash(
                        [Security.Cryptography.HashAlgorithmName]::SHA256)
                    $cacheStream = [IO.File]::OpenRead($item.CachePath)
                    try {
                        $decoder = [IO.Compression.BrotliStream]::new(
                            $cacheStream,
                            [IO.Compression.CompressionMode]::Decompress,
                            $true)
                        try {
                            $buffer = [byte[]]::new(81920)
                            while ($true) {
                                $read = $decoder.Read($buffer, 0, $buffer.Length)
                                if ($read -le 0) {
                                    break
                                }
                                $decodedBytes += $read
                                if ($decodedBytes -gt $item.Bytes) {
                                    break
                                }
                                $hasher.AppendData($buffer, 0, $read)
                            }
                        }
                        finally {
                            $decoder.Dispose()
                        }
                        if ($decodedBytes -eq $item.Bytes) {
                            $decodedSha256 = [Convert]::ToHexString($hasher.GetHashAndReset()).ToLowerInvariant()
                            if ($decodedSha256 -ceq $item.Sha256) {
                                $cacheHit = $true
                            }
                        }
                    }
                    finally {
                        $cacheStream.Dispose()
                        $hasher.Dispose()
                    }
                }
                if (-not $cacheHit) {
                    Write-Warning "Ignoring unverified cached Brotli Z3 payload for $($item.Rid) at $($item.CachePath); recompressing from verified source."
                }
            }
            catch {
                Write-Warning "Ignoring unreadable cached Brotli Z3 payload for $($item.Rid) at $($item.CachePath): $($_.Exception.Message)"
                $cacheHit = $false
            }
        }

        try {
            if ($cacheHit) {
                [IO.File]::Copy($item.CachePath, $tempPath, $false)
                [IO.File]::Move($tempPath, $item.TargetPath, $true)
                [IO.File]::WriteAllText($item.StampPath, $item.Sha256 + "`n", [Text.UTF8Encoding]::new($false))
                return [pscustomobject]@{ Rid = $item.Rid; Status = 'cached' }
            }

            $bytes = [IO.File]::ReadAllBytes($item.SourcePath)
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

        if (-not [string]::IsNullOrWhiteSpace($item.CachePath)) {
            $cacheTempPath = ''
            try {
                [void][IO.Directory]::CreateDirectory($item.CacheDirectory)
                $cacheTempPath = Join-Path $item.CacheDirectory ('.cache-' + [Guid]::NewGuid().ToString('N') + '.tmp')
                [IO.File]::Copy($item.TargetPath, $cacheTempPath, $false)
                [IO.File]::Move($cacheTempPath, $item.CachePath, $true)
            }
            catch {
                Write-Warning "Could not populate native Z3 Brotli cache for $($item.Rid) at $($item.CachePath): $($_.Exception.Message)"
            }
            finally {
                if (-not [string]::IsNullOrWhiteSpace($cacheTempPath) -and
                    (Test-Path -LiteralPath $cacheTempPath -PathType Leaf)) {
                    Remove-Item -LiteralPath $cacheTempPath -Force -ErrorAction SilentlyContinue
                }
            }
        }

        return [pscustomobject]@{ Rid = $item.Rid; Status = 'compressed' }
    } -ThrottleLimit $throttle)

$stopwatch.Stop()
$cachedCount = @($results | Where-Object { $_.Status -ceq 'cached' }).Count
$compressedCount = @($results | Where-Object { $_.Status -ceq 'compressed' }).Count
Write-Host ("Native Z3 Brotli payloads ready ({0} cached, {1} compressed in {2:N1}s)." -f
    $cachedCount, $compressedCount, $stopwatch.Elapsed.TotalSeconds)
