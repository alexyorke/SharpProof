[CmdletBinding()]
param(
    # Regenerates builds/<id>/compose.yaml from sources.json. Without -Write, the
    # script only checks: it fails when a compose file is stale or a pin disagrees.
    [switch]$Write,
    [string]$RepositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$corpusRoot = Join-Path $RepositoryRoot 'tests/oss-corpus'
$manifestPath = Join-Path $corpusRoot 'sources.json'
$failures = [Collections.Generic.List[string]]::new()

function Add-Failure([string]$Message) { $failures.Add($Message) }

function Get-GitLines([string[]]$Arguments) {
    $output = & git -C $RepositoryRoot @Arguments
    if ($LASTEXITCODE -ne 0) { throw "git $($Arguments -join ' ') failed" }
    return @($output | Where-Object { $_ -ne '' })
}

$manifest = Get-Content -LiteralPath $manifestPath -Raw -Encoding utf8 | ConvertFrom-Json
if ($manifest.schemaVersion -ne 1) { throw "Unsupported sources.json schema version: $($manifest.schemaVersion)" }

$gitlinkLines = Get-GitLines @('ls-files', '--stage', '--', 'tests/oss-corpus/repos')
$gitlinks = @{}
foreach ($line in $gitlinkLines) {
    # Format: "<mode> <sha> <stage>\t<path>"
    if ($line -match '^160000 ([0-9a-f]{40}) 0\t(tests/oss-corpus/repos/([^/]+))$') {
        $gitlinks[$Matches[3]] = @{ Sha = $Matches[1]; Path = $Matches[2] }
    }
    elseif ($line -match '\ttests/oss-corpus/repos/') {
        Add-Failure "Tracked file or non-gitlink under tests/oss-corpus/repos: $line"
    }
}

$gitmodules = Join-Path $RepositoryRoot '.gitmodules'
$gitmodulesText = if (Test-Path -LiteralPath $gitmodules) { Get-Content -LiteralPath $gitmodules -Raw -Encoding utf8 } else { '' }

$seen = @{}
$lockRoot = Join-Path $corpusRoot 'locks'
$buildRoot = Join-Path $corpusRoot 'builds'
$generated = [Collections.Generic.List[string]]::new()

foreach ($source in $manifest.sources) {
    $id = [string]$source.id
    if ($id -notmatch '^[a-z0-9][a-z0-9-]*$') { Add-Failure "Invalid id: '$id'"; continue }
    if ($seen.ContainsKey($id)) { Add-Failure "Duplicate id: $id"; continue }
    $seen[$id] = $true

    if ([string]$source.repository -notmatch '^https://github\.com/[A-Za-z0-9_.-]+/[A-Za-z0-9_.-]+$') {
        Add-Failure "$id`: repository must be an https GitHub URL"
    }
    if ([string]$source.commit -notmatch '^[0-9a-f]{40}$') { Add-Failure "$id`: commit must be a full SHA" }
    # An optional suffix names a published image variant, such as 6.0.428-1-jammy-amd64, for an SDK that has no bare tag.
    if ([string]$source.sdk -notmatch '^\d+\.\d+\.\d{3}(-[0-9a-z.-]+)?$') { Add-Failure "$id`: sdk must be an exact SDK version such as 10.0.404, optionally with an image variant suffix" }
    if ([string]$source.sdkDigest -notmatch '^sha256:[0-9a-f]{64}$') { Add-Failure "$id`: sdkDigest must be a sha256 manifest digest" }
    if (@($source.targets).Count -eq 0) { Add-Failure "$id`: at least one build target is required" }

    $gitlink = $gitlinks[$id]
    if ($null -eq $gitlink) {
        Add-Failure "$id`: no gitlink at tests/oss-corpus/repos/$id; run git submodule add"
    }
    else {
        if ($gitlink.Sha -ne [string]$source.commit) {
            Add-Failure "$id`: gitlink is $($gitlink.Sha) but sources.json pins $($source.commit)"
        }
        $sectionPattern = "(?ms)^\[submodule `"$([regex]::Escape($gitlink.Path))`"\]\s*(?<body>.*?)(?=^\[|\z)"
        $section = [regex]::Match($gitmodulesText, $sectionPattern)
        if (-not $section.Success) {
            Add-Failure "$id`: .gitmodules has no section for $($gitlink.Path)"
        }
        else {
            $body = $section.Groups['body'].Value
            if ($body -notmatch '(?m)^\s*shallow\s*=\s*true\s*$') { Add-Failure "$id`: .gitmodules entry must set shallow = true" }
            # The gitlink pins one commit; a branch setting would let the checkout move.
            if ($body -match '(?m)^\s*branch\s*=') { Add-Failure "$id`: .gitmodules entry must not set branch; the gitlink pins the commit" }
            if ($body -notmatch "(?m)^\s*url\s*=\s*$([regex]::Escape([string]$source.repository))(\.git)?\s*$") {
                Add-Failure "$id`: .gitmodules url does not match $($source.repository)"
            }
        }

        $checkout = Join-Path $RepositoryRoot $gitlink.Path
        if (Test-Path -LiteralPath (Join-Path $checkout '.git')) {
            $head = (& git -C $checkout rev-parse HEAD).Trim()
            if ($head -ne [string]$source.commit) { Add-Failure "$id`: checkout HEAD is $head, not $($source.commit)" }
            foreach ($target in @($source.targets)) {
                if (-not (Test-Path -LiteralPath (Join-Path $checkout $target) -PathType Leaf)) {
                    Add-Failure "$id`: build target $target is missing from the checkout"
                }
            }
        }
        else {
            Write-Warning "$id`: submodule is not checked out; run git submodule update --init --depth 1 -- $($gitlink.Path)"
        }
    }

    $lockDirectory = Join-Path $lockRoot $id
    if (-not $Write -and
        (-not (Test-Path -LiteralPath $lockDirectory -PathType Container) -or
        @(Get-ChildItem -LiteralPath $lockDirectory -Recurse -Filter packages.lock.json -File).Count -eq 0)) {
        Add-Failure "$id`: no packages.lock.json under tests/oss-corpus/locks/$id; run the lock service"
    }

    $targets = (@($source.targets) | ForEach-Object { $_ }) -join ' '
    # Optional MSBuild properties for this repository, passed to every restore and build (see build-project.sh).
    $properties = @()
    if ($source.PSObject.Properties.Name -contains 'msbuildProperties') { $properties = @($source.msbuildProperties) }
    foreach ($property in $properties) {
        if ([string]$property -notmatch '^[A-Za-z_][A-Za-z0-9_.]*=[A-Za-z0-9_.:/\\-]+$') {
            Add-Failure "$id`: msbuildProperties entry '$property' must be Name=Value with no spaces or quotes"
        }
    }
    $propertyLine = if ($properties.Count -gt 0) { '      OSS_CORPUS_MSBUILD_PROPERTIES: "' + ($properties -join ' ') + '"' } else { $null }
    # Optional preparation script from build/prepare, sourced by build-project.sh before restore and build.
    $prepare = $null
    if ($source.PSObject.Properties.Name -contains 'prepare') {
        $prepare = [string]$source.prepare
        if ($prepare -notmatch '^[a-z0-9][a-z0-9-]*$' -or -not (Test-Path -LiteralPath (Join-Path $corpusRoot "build/prepare/$prepare.sh") -PathType Leaf)) {
            Add-Failure "$id`: prepare '$prepare' must name a script in tests/oss-corpus/build/prepare"
        }
    }
    $prepareLine = if ($null -ne $prepare) { '      OSS_CORPUS_PREPARE: "' + $prepare + '"' } else { $null }
    $ref = "mcr.microsoft.com/dotnet/sdk:$($source.sdk)@$($source.sdkDigest)"
    $lines = [Collections.Generic.List[string]]::new()
    foreach ($line in @(
            '# Generated by tests/oss-corpus/Update-OssCorpus.ps1 from tests/oss-corpus/sources.json.',
            '# Edit the manifest and rerun the generator; the -Check gate fails on a stale file.',
            '#',
            "# Pins: the source is the submodule at ../../repos/$id, whose commit the parent index",
            '# records and the generator checks. The SDK is the image digest below. NuGet packages',
            "# are restored only from the content-hashed lock files in ../../locks/$id.",
            '#',
            '#   docker compose run --rm lock    # regenerate the lock files (needs the network)',
            '#   docker compose run --rm build   # restore --locked-mode, then build',
            "name: sp-oss-$id",
            '',
            'services:')) { $lines.Add($line) }
    foreach ($mode in @('lock', 'build', 'audit')) {
        $lockMount = if ($mode -eq 'lock') { "../../locks/${id}:/lock-out" } else { "../../locks/${id}:/locks:ro" }
        # The audit writes what the SharpProof audit reads into artifacts/, which is
        # ignored by Git; the audit service is the only one that mounts it.
        $auditMount = if ($mode -eq 'audit') { "      - ../../../../artifacts/oss-audit/${id}:/audit-out" } else { $null }
        foreach ($line in @(
                "  ${mode}:",
                "    image: $ref",
                '    platform: linux/amd64',
                '    init: true',
                '    network_mode: bridge',
                '    mem_limit: 24g',
                '    command: ["/bin/bash", "/corpus/build-project.sh"]',
                '    environment:',
                '      DOTNET_CLI_TELEMETRY_OPTOUT: "1"',
                '      DOTNET_NOLOGO: "1"',
                '      DOTNET_SKIP_FIRST_TIME_EXPERIENCE: "1"',
                '      DOTNET_GENERATE_ASPNET_CERTIFICATE: "0"',
                '      NUGET_PACKAGES: /nuget/packages',
                "      OSS_CORPUS_ID: $id",
                "      OSS_CORPUS_MODE: $mode",
                ('      OSS_CORPUS_TARGETS: "' + $targets + '"'),
                '    volumes:',
                "      - ../../repos/${id}:/source:ro",
                '      - ../../build:/corpus:ro',
                "      - nuget-${id}:/nuget/packages",
                "      - $lockMount",
                '')) {
            $lines.Add($line)
            # Insert the audit output mount after the lock mount, inside the volumes list.
            if ($null -ne $auditMount -and $line -eq "      - $lockMount") { $lines.Add($auditMount) }
            # The properties line follows the targets line, and only repositories that set msbuildProperties get it.
            if ($null -ne $propertyLine -and $line -eq ('      OSS_CORPUS_TARGETS: "' + $targets + '"')) { $lines.Add($propertyLine) }
            if ($null -ne $prepareLine -and $line -eq ('      OSS_CORPUS_TARGETS: "' + $targets + '"')) { $lines.Add($prepareLine) }
        }
    }
    foreach ($line in @('volumes:', "  nuget-${id}:", "    name: sp-oss-nuget-${id}")) { $lines.Add($line) }
    $text = ($lines -join "`n") + "`n"
    $relative = "tests/oss-corpus/builds/$id/compose.yaml"
    $composePath = Join-Path $RepositoryRoot $relative
    $generated.Add($relative)
    if ($Write) {
        New-Item -ItemType Directory -Force -Path (Split-Path -Parent $composePath) | Out-Null
        [IO.File]::WriteAllText($composePath, $text, [Text.UTF8Encoding]::new($false))
    }
    elseif (-not (Test-Path -LiteralPath $composePath -PathType Leaf)) {
        Add-Failure "$id`: $relative is missing; run Update-OssCorpus.ps1 -Write"
    }
    elseif (([IO.File]::ReadAllText($composePath) -replace "`r`n", "`n") -ne $text) {
        Add-Failure "$id`: $relative is stale; run Update-OssCorpus.ps1 -Write"
    }
}

foreach ($path in $gitlinks.Keys) {
    if (-not $seen.ContainsKey($path)) { Add-Failure "Submodule $path is not listed in sources.json" }
}

if (-not $Write) {
    $builtDirectories = @()
    if (Test-Path -LiteralPath $buildRoot) {
        $builtDirectories = @(Get-ChildItem -LiteralPath $buildRoot -Directory | ForEach-Object { $_.Name })
    }
    foreach ($directory in $builtDirectories) {
        if (-not $seen.ContainsKey($directory)) { Add-Failure "builds/$directory has no entry in sources.json" }
    }
}

if ($failures.Count -gt 0) {
    $failures | ForEach-Object { Write-Host "error: $_" }
    throw "OSS corpus validation failed with $($failures.Count) issue(s)."
}

$mode = if ($Write) { 'wrote' } else { 'checked' }
Write-Host "OSS corpus ${mode}: $($generated.Count) repositories."
