[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$PackagePath
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$resolvedPackagePath = [IO.Path]::GetFullPath($PackagePath)
if (-not (Test-Path -LiteralPath $resolvedPackagePath -PathType Leaf)) {
    throw "Package archive does not exist: $resolvedPackagePath"
}

$directory = Split-Path -Parent $resolvedPackagePath
$temporaryPath = Join-Path $directory ('.optimize-' + [Guid]::NewGuid().ToString('N') + '.nupkg.tmp')
try {
    $sourceArchive = [IO.Compression.ZipFile]::OpenRead($resolvedPackagePath)
    try {
        $targetStream = [IO.FileStream]::new(
            $temporaryPath,
            [IO.FileMode]::CreateNew,
            [IO.FileAccess]::Write,
            [IO.FileShare]::None)
        try {
            $targetArchive = [IO.Compression.ZipArchive]::new($targetStream, [IO.Compression.ZipArchiveMode]::Create, $false)
            try {
                foreach ($sourceEntry in $sourceArchive.Entries) {
                    $compressionLevel = if ($sourceEntry.FullName.EndsWith('.br', [StringComparison]::OrdinalIgnoreCase)) {
                        [IO.Compression.CompressionLevel]::NoCompression
                    }
                    else {
                        [IO.Compression.CompressionLevel]::SmallestSize
                    }
                    $targetEntry = $targetArchive.CreateEntry($sourceEntry.FullName, $compressionLevel)
                    $targetEntry.LastWriteTime = $sourceEntry.LastWriteTime
                    $targetEntry.ExternalAttributes = $sourceEntry.ExternalAttributes
                    $inputStream = $sourceEntry.Open()
                    try {
                        $outputStream = $targetEntry.Open()
                        try {
                            $inputStream.CopyTo($outputStream)
                        }
                        finally {
                            $outputStream.Dispose()
                        }
                    }
                    finally {
                        $inputStream.Dispose()
                    }
                }
            }
            finally {
                $targetArchive.Dispose()
            }
        }
        finally {
            $targetStream.Dispose()
        }
    }
    finally {
        $sourceArchive.Dispose()
    }
    [IO.File]::Move($temporaryPath, $resolvedPackagePath, $true)
}
finally {
    if (Test-Path -LiteralPath $temporaryPath -PathType Leaf) {
        Remove-Item -LiteralPath $temporaryPath -Force
    }
}
