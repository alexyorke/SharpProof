<#
.SYNOPSIS
Starts or updates parallel SharpProof Docker lane containers using a pre-existing image.

.DESCRIPTION
Reuses a pre-existing SharpProof Docker image (with warmed /workspace outputs and SDKs) and
a read-only NuGet volume, bind-mounting each worktree's src/ and tests/ read-only at
/source/src and /source/tests.

Defaults target spiky 20-container workloads: high CPU burst with fair-share weight
(--cpus=8 --cpu-shares=1024), paired with bounded memory burst
(--memory=4g --memory-swap=6g --memory-reservation=1536m and DOTNET_GCHeapHardLimit=1073741824)
so concurrent dotnet test spikes do not OOM the Docker host. Containers are launched with
`--rm` so they are automatically deleted on exit.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [string]$WorktreeRoot,

    [string[]]$SlotNames,

    [ValidateRange(1, 256)]
    [int]$Count = 20,

    [string]$NamePrefix = 'sg28',

    [string]$Image,

    [string]$NuGetVolume = 'sg-nuget',

    [ValidateRange(1, 128)]
    [int]$CpuBurst = 8,

    [ValidateRange(2, 262144)]
    [int]$CpuShares = 1024,

    [string]$MemoryCap = '4g',

    [string]$MemorySwap = '6g',

    [string]$MemoryReservation = '1536m',

    [string]$DotnetGcHeapHardLimit = '1073741824',

    [ValidateRange(1, 128)]
    [int]$DotnetProcessorCount = 6,

    [switch]$UpdateMemoryOnly
)

$ErrorActionPreference = 'Stop'

function ConvertTo-ByteCount {
    param([Parameter(Mandatory = $true)][string]$Value)

    $trimmed = $Value.Trim()
    if ($trimmed -notmatch '^(?<num>\d+(?:\.\d+)?)(?<unit>[bBkKmMgGtT]?)$') {
        throw "Invalid memory size format: '$Value'."
    }

    $number = [double]$Matches['num']
    switch ($Matches['unit'].ToLowerInvariant()) {
        '' { return [int64]$number }
        'b' { return [int64]$number }
        'k' { return [int64]($number * 1024) }
        'm' { return [int64]($number * 1024 * 1024) }
        'g' { return [int64]($number * 1024 * 1024 * 1024) }
        't' { return [int64]($number * 1024 * 1024 * 1024 * 1024) }
        default { throw "Unsupported memory unit in '$Value'." }
    }
}

if (-not $SlotNames -or $SlotNames.Count -eq 0) {
    $SlotNames = 1..$Count | ForEach-Object { 'slot-{0:D2}' -f $_ }
}

if (-not $UpdateMemoryOnly -and [string]::IsNullOrWhiteSpace($Image)) {
    $candidates = @(docker images --format '{{.Repository}}:{{.Tag}}' | Where-Object { $_ -like 'sharpproof-*:*' -and $_ -notlike '*:<none>' })
    if ($candidates.Count -eq 0) {
        throw 'No local sharpproof-* Docker image found. Pass -Image explicitly.'
    }

    $Image = $candidates[0]
    Write-Host "Auto-selected Docker image: $Image"
}

$infoLine = docker info --format '{{.NCPU}} {{.MemTotal}}'
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($infoLine)) {
    throw 'Failed to query Docker host capacity via docker info.'
}

$parts = $infoLine.Trim().Split(' ', [System.StringSplitOptions]::RemoveEmptyEntries)
$hostCpus = [int]$parts[0]
$hostMemBytes = [int64]$parts[1]
$hostMemGiB = [Math]::Round($hostMemBytes / 1GB, 1)

$reservationBytes = ConvertTo-ByteCount $MemoryReservation
$capBytes = ConvertTo-ByteCount $MemoryCap
$totalReservationBytes = $reservationBytes * $SlotNames.Count
$totalCapBytes = $capBytes * $SlotNames.Count

Write-Host ("Docker host: {0} CPUs, {1} GiB RAM; {2} slots -> reservation {3} GiB total, burst cap {4} GiB total" -f `
    $hostCpus, $hostMemGiB, $SlotNames.Count, `
    [Math]::Round($totalReservationBytes / 1GB, 1), `
    [Math]::Round($totalCapBytes / 1GB, 1))

if ($totalReservationBytes -gt ($hostMemBytes * 0.75)) {
    Write-Warning ("Combined memory reservations ({0} GiB) exceed 75% of Docker host RAM ({1} GiB). Lower -MemoryReservation or slot count." -f `
        [Math]::Round($totalReservationBytes / 1GB, 1), $hostMemGiB)
}

if ($capBytes -gt ($hostMemBytes * 0.5)) {
    Write-Warning ("Per-container memory cap ({0}) exceeds 50% of Docker host RAM ({1} GiB)." -f $MemoryCap, $hostMemGiB)
}

$normalizedRoot = $WorktreeRoot.Replace('\', '/').TrimEnd('/')

foreach ($slot in $SlotNames) {
    $containerName = "$NamePrefix-$slot"
    if ($UpdateMemoryOnly) {
        docker update --memory=$MemoryCap --memory-swap=$MemorySwap --memory-reservation=$MemoryReservation $containerName
        if ($LASTEXITCODE -ne 0) {
            throw "Failed updating memory limits for $containerName."
        }
        continue
    }

    $srcPath = "$normalizedRoot/$slot/src"
    $testsPath = "$normalizedRoot/$slot/tests"
    if (-not (Test-Path $srcPath)) {
        throw "Worktree src path not found: $srcPath"
    }

    docker rm -f $containerName 2>$null | Out-Null

    $dockerArgs = @(
        'run', '-d', '--rm',
        '--name', $containerName,
        "--cpus=$CpuBurst",
        "--cpu-shares=$CpuShares",
        "--memory=$MemoryCap",
        "--memory-swap=$MemorySwap",
        "--memory-reservation=$MemoryReservation",
        '-e', "DOTNET_GCHeapHardLimit=$DotnetGcHeapHardLimit",
        '-e', "DOTNET_PROCESSOR_COUNT=$DotnetProcessorCount",
        '--mount', "type=volume,src=$NuGetVolume,dst=/home/sharpproof/.nuget/packages,readonly",
        '--mount', "type=bind,src=$srcPath,dst=/source/src,readonly"
    )
    if (Test-Path $testsPath) {
        $dockerArgs += @('--mount', "type=bind,src=$testsPath,dst=/source/tests,readonly")
    }
    $dockerArgs += $Image

    docker @dockerArgs
    if ($LASTEXITCODE -ne 0) {
        throw "Failed starting $containerName."
    }
}

Write-Host ("{0} {1} lane container(s)." -f ($(if ($UpdateMemoryOnly) { 'Updated' } else { 'Started' })), $SlotNames.Count)
