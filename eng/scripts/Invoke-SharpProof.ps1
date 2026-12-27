[CmdletBinding()]
param(
    [Parameter(Position = 0, ValueFromRemainingArguments = $true)]
    [string[]]$ToolingArguments = @('doctor')
)

# Host orchestration only: all repository tasks still execute in Linux amd64.
# Compatible with Windows PowerShell 5.1+ and PowerShell 7+.
Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
. (Join-Path $PSScriptRoot 'SharpProof.HostParity.ps1')

$project = Get-SharpProofComposeProjectName -RepositoryRoot $repositoryRoot -ExplicitProjectName ([string]$env:COMPOSE_PROJECT_NAME)
$env:COMPOSE_PROJECT_NAME = $project
$toolingImage = if (-not [string]::IsNullOrWhiteSpace($env:SHARPPROOF_TOOLING_IMAGE)) {
    $env:SHARPPROOF_TOOLING_IMAGE
}
else {
    "${project}-tooling:local"
}

$script:CleanCacheSpec = $null
$script:CiParityEnabled = $false
$script:SavedEnvironment = @{}
$script:LastCommandExitCode = 0
$script:ExplicitMode = ''
$script:ExplicitStorage = ''
$script:ExplicitSharedNuGetCache = $null
$script:ExplicitMsbuildMaxCpuCount = $null
$script:StopPersistent = $false
$script:EffectiveSharedNuGetCache = $false
$script:EffectiveMsbuildMaxCpuCount = 0
$script:UseHostPreflightManifest = $false

function Set-ScopedEnv([string]$Name, [string]$Value) {
    if (-not $script:SavedEnvironment.ContainsKey($Name)) {
        $script:SavedEnvironment[$Name] = [Environment]::GetEnvironmentVariable($Name, [EnvironmentVariableTarget]::Process)
    }
    [Environment]::SetEnvironmentVariable($Name, $Value, [EnvironmentVariableTarget]::Process)
}

function Restore-ScopedEnv {
    foreach ($name in $script:SavedEnvironment.Keys) {
        [Environment]::SetEnvironmentVariable($name, $script:SavedEnvironment[$name], [EnvironmentVariableTarget]::Process)
    }
}

function Enable-CiParity {
    $script:CiParityEnabled = $true
    $script:EffectiveSharedNuGetCache = $false
    $script:EffectiveMsbuildMaxCpuCount = 0
    $parityEnv = Get-SharpProofCiParityEnvironment -ExistingPackageVersion ([string]$env:SHARPPROOF_CI_PACKAGE_VERSION)
    foreach ($key in $parityEnv.Keys) {
        Set-ScopedEnv -Name $key -Value ([string]$parityEnv[$key])
    }
}

function Enable-CleanCache {
    if ($null -ne $script:CleanCacheSpec) { return }
    $script:EffectiveSharedNuGetCache = $false
    $script:CleanCacheSpec = Get-SharpProofCleanCacheSpec -ProjectName $project
    Set-ScopedEnv -Name 'SHARPPROOF_CLEAN_NUGET_VOLUME' -Value ([string]$script:CleanCacheSpec.NuGetVolume)
    Set-ScopedEnv -Name 'SHARPPROOF_CLEAN_DOTNET_VOLUME' -Value ([string]$script:CleanCacheSpec.DotNetVolume)
}

function Get-ToolingTreeTag {
    return Get-SharpProofToolingTreeTag -RepositoryRoot $repositoryRoot
}

function Get-HostWorktreeStateDirectory([string]$RootPath) {
    $bytes = [Text.Encoding]::UTF8.GetBytes($RootPath.ToLowerInvariant())
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        $hash = ([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-', '').ToLowerInvariant().Substring(0, 16)
    }
    finally {
        $sha.Dispose()
    }
    return Join-Path ([IO.Path]::GetTempPath()) "sharpproof-worktree-$hash"
}

function Get-HostSourceManifest([string]$RootPath) {
    $allBytes = New-Object System.IO.MemoryStream
    try {
        foreach ($gitArgs in @(
                @('diff', '--name-only', '--no-renames', '--no-ext-diff', '--ignore-submodules=all', '-z', 'HEAD', '--', '.'),
                @('ls-files', '-z', '--others', '--exclude-standard', '--'),
                @('ls-files', '-z', '--others', '--ignored', '--exclude-standard', '--', 'nupkgs/'))) {
            $startInfo = New-Object System.Diagnostics.ProcessStartInfo
            $startInfo.FileName = 'git'
            $startInfo.WorkingDirectory = $RootPath
            $startInfo.UseShellExecute = $false
            $startInfo.RedirectStandardOutput = $true
            $startInfo.RedirectStandardError = $true
            $startInfo.CreateNoWindow = $true
            $quoted = New-Object 'System.Collections.Generic.List[string]'
            foreach ($arg in $gitArgs) {
                if ($arg -match '[\s"]') {
                    $quoted.Add('"' + $arg.Replace('"', '\"') + '"')
                }
                else {
                    $quoted.Add($arg)
                }
            }
            $startInfo.Arguments = ($quoted.ToArray() -join ' ')
            $process = [Diagnostics.Process]::Start($startInfo)
            try {
                $process.StandardOutput.BaseStream.CopyTo($allBytes)
                $stderr = $process.StandardError.ReadToEnd()
                $process.WaitForExit()
                if ($process.ExitCode -ne 0) {
                    throw "Host git manifest scan failed: $stderr"
                }
            }
            finally {
                $process.Dispose()
            }
        }
        return , $allBytes.ToArray()
    }
    finally {
        $allBytes.Dispose()
    }
}

function Get-HostCleanSourceCommit([string]$RootPath) {
    # Check every invocation, including any ignored nupkgs inputs added by a
    # previous gate. A dirty tree needs the container's normal snapshot copy.
    $before = & git -C $RootPath rev-parse --verify HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve HEAD before the host source scan.' }
    if ((Get-HostSourceManifest -RootPath $RootPath).Length -ne 0) { return }
    $after = & git -C $RootPath rev-parse --verify HEAD
    if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve HEAD after the host source scan.' }
    if ($before -ceq $after) { return $before }
}

function Find-HostBash {
    if ($env:OS -eq 'Windows_NT') {
        $gitCommand = Get-Command git -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if ($null -ne $gitCommand) {
            $gitDir = Split-Path -Parent $gitCommand.Source
            $gitRoot = Split-Path -Parent $gitDir
            foreach ($candidate in @(
                    (Join-Path $gitRoot 'bin\bash.exe'),
                    (Join-Path $gitRoot 'usr\bin\bash.exe'),
                    'C:\Program Files\Git\bin\bash.exe'
                )) {
                if (Test-Path -LiteralPath $candidate -PathType Leaf) {
                    return $candidate
                }
            }
        }
    }
    $bashCommand = Get-Command bash -CommandType Application -ErrorAction Stop | Select-Object -First 1
    return $bashCommand.Source
}

function Invoke-ComposeRun {
    param(
        [Parameter(Mandatory = $true)][string]$Service,
        [string[]]$ServiceArguments = @(),
        [string[]]$ComposeOverrides = @(),
        [string[]]$ExtraEnvironment = @()
    )

    $commonDirectory = (& git -C $repositoryRoot rev-parse --path-format=absolute --git-common-dir).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Run this wrapper from a Git checkout.' }
    $gitDirectory = (& git -C $repositoryRoot rev-parse --absolute-git-dir).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve Git checkout metadata.' }
    $commonDirectory = (Resolve-Path -LiteralPath $commonDirectory).Path
    $gitDirectory = (Resolve-Path -LiteralPath $gitDirectory).Path

    $mountPlan = Get-SharpProofWorktreeMountPlan -GitCommonDirectory $commonDirectory -GitDirectory $gitDirectory
    $arguments = New-Object 'System.Collections.Generic.List[string]'
    $arguments.Add('compose')
    $arguments.Add('--project-directory')
    $arguments.Add($repositoryRoot)

    $effectiveOverrides = New-Object 'System.Collections.Generic.List[string]'
    foreach ($override in $ComposeOverrides) {
        $effectiveOverrides.Add($override)
    }
    if ($script:EffectiveSharedNuGetCache -and $null -eq $script:CleanCacheSpec -and -not $script:CiParityEnabled) {
        $effectiveOverrides.Add('eng/dev/compose.shared-cache.yaml')
    }
    if ($null -ne $script:CleanCacheSpec) {
        $effectiveOverrides.Add([string]$script:CleanCacheSpec.ComposeOverride)
    }

    if ($effectiveOverrides.Count -gt 0) {
        $arguments.Add('-f')
        $arguments.Add((Join-Path $repositoryRoot 'compose.yaml'))
        foreach ($override in $effectiveOverrides) {
            $arguments.Add('-f')
            $arguments.Add((Join-Path $repositoryRoot $override))
        }
    }

    $arguments.Add('run')
    $arguments.Add('--rm')

    $pointerPath = $null
    try {
        if ($mountPlan.IsWorktree) {
            $pointerPath = [IO.Path]::GetTempFileName()
            [IO.File]::WriteAllText($pointerPath, [string]$mountPlan.PointerContents, (New-Object System.Text.UTF8Encoding($false)))
            $pointerHost = ConvertTo-SharpProofDockerHostPath -Path $pointerPath
            $arguments.Add('--volume')
            $arguments.Add([string]$mountPlan.CommonVolumeArg)
            $arguments.Add('--volume')
            $arguments.Add("${pointerHost}:$($mountPlan.PointerMountTarget)")
        }

        foreach ($envVar in $ExtraEnvironment) {
            $arguments.Add('-e')
            $arguments.Add($envVar)
        }
        if (-not [string]::IsNullOrWhiteSpace($env:DOTNET_TieredPGO)) {
            $arguments.Add('-e')
            $arguments.Add('DOTNET_TieredPGO')
        }

        if ($script:UseHostPreflightManifest -and $Service -eq 'tooling' -and $ServiceArguments[0] -ne 'doctor') {
            $cleanCommit = Get-HostCleanSourceCommit -RootPath $repositoryRoot
            if ($cleanCommit) {
                $arguments.Add('-e')
                $arguments.Add("SHARPPROOF_PREFLIGHT_CLEAN_HEAD=$cleanCommit")
            }
        }

        $arguments.Add($Service)
        foreach ($arg in $ServiceArguments) {
            $arguments.Add($arg)
        }

        $nativeArgs = $arguments.ToArray()
        $previousErrorAction = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            & docker @nativeArgs
            $script:LastCommandExitCode = $LASTEXITCODE
        }
        finally {
            $ErrorActionPreference = $previousErrorAction
        }
    }
    finally {
        if ($null -ne $pointerPath -and (Test-Path -LiteralPath $pointerPath)) {
            Remove-Item -LiteralPath $pointerPath -Force -ErrorAction SilentlyContinue
        }
    }
}

function Stop-PersistentDevServices([string[]]$Services, [string]$Storage, [bool]$SharedNuGet) {
    $stateDir = Get-HostWorktreeStateDirectory -RootPath $repositoryRoot
    $overallExit = 0
    foreach ($mode in $Services) {
        $composeFiles = New-Object 'System.Collections.Generic.List[string]'
        $composeFiles.Add((Join-Path $repositoryRoot 'compose.yaml'))
        if ($mode -eq 'hybrid') {
            $composeFiles.Add((Join-Path $repositoryRoot 'eng/dev/compose.hybrid.yaml'))
        }
        if ($Storage -eq 'ram') {
            $composeFiles.Add((Join-Path $repositoryRoot 'eng/dev/compose.ram.yaml'))
        }
        if ($SharedNuGet) {
            $composeFiles.Add((Join-Path $repositoryRoot 'eng/dev/compose.shared-cache.yaml'))
        }
        $overrideFile = Join-Path $stateDir "compose.$mode.worktree.yaml"
        if (Test-Path -LiteralPath $overrideFile -PathType Leaf) {
            $composeFiles.Add($overrideFile)
        }
        $stopArgs = New-Object 'System.Collections.Generic.List[string]'
        $stopArgs.Add('compose')
        $stopArgs.Add('--project-directory')
        $stopArgs.Add($repositoryRoot)
        foreach ($file in $composeFiles) {
            $stopArgs.Add('-f')
            $stopArgs.Add($file)
        }
        $stopArgs.Add('rm')
        $stopArgs.Add('-sf')
        $stopArgs.Add($mode)
        $previousErrorAction = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            & docker @($stopArgs.ToArray())
            if ($LASTEXITCODE -ne 0) { $overallExit = $LASTEXITCODE }
        }
        finally {
            $ErrorActionPreference = $previousErrorAction
        }
    }
    if (Test-Path -LiteralPath $stateDir) {
        Remove-Item -LiteralPath $stateDir -Recurse -Force -ErrorAction SilentlyContinue
    }
    $script:LastCommandExitCode = $overallExit
}

function Invoke-PersistentDevMode {
    param(
        [Parameter(Mandatory = $true)][string]$Mode,
        [Parameter(Mandatory = $true)][string]$Storage,
        [Parameter(Mandatory = $true)][bool]$SharedNuGet,
        [Parameter(Mandatory = $true)][int]$MsbuildMaxCpuCount,
        [string[]]$CommandArgs = @()
    )

    $commonDirectory = (& git -C $repositoryRoot rev-parse --path-format=absolute --git-common-dir).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Run this wrapper from a Git checkout.' }
    $gitDirectory = (& git -C $repositoryRoot rev-parse --absolute-git-dir).Trim()
    if ($LASTEXITCODE -ne 0) { throw 'Cannot resolve Git checkout metadata.' }
    $commonDirectory = (Resolve-Path -LiteralPath $commonDirectory).Path
    $gitDirectory = (Resolve-Path -LiteralPath $gitDirectory).Path
    $mountPlan = Get-SharpProofWorktreeMountPlan -GitCommonDirectory $commonDirectory -GitDirectory $gitDirectory

    $composeFiles = New-Object 'System.Collections.Generic.List[string]'
    $composeFiles.Add((Join-Path $repositoryRoot 'compose.yaml'))
    if ($Mode -eq 'hybrid') {
        $composeFiles.Add((Join-Path $repositoryRoot 'eng/dev/compose.hybrid.yaml'))
    }
    if ($Storage -eq 'ram') {
        $composeFiles.Add((Join-Path $repositoryRoot 'eng/dev/compose.ram.yaml'))
    }
    if ($SharedNuGet -and $null -eq $script:CleanCacheSpec) {
        $composeFiles.Add((Join-Path $repositoryRoot 'eng/dev/compose.shared-cache.yaml'))
    }
    if ($null -ne $script:CleanCacheSpec) {
        $composeFiles.Add((Join-Path $repositoryRoot ([string]$script:CleanCacheSpec.ComposeOverride)))
    }

    if ([string]::IsNullOrWhiteSpace($env:SHARPPROOF_USE_MSBUILD_SERVER)) {
        Set-ScopedEnv -Name 'SHARPPROOF_USE_MSBUILD_SERVER' -Value '0'
    }
    if ([string]::IsNullOrWhiteSpace($env:SHARPPROOF_INCREMENTAL_RESTORE)) {
        Set-ScopedEnv -Name 'SHARPPROOF_INCREMENTAL_RESTORE' -Value '1'
    }
    if ($MsbuildMaxCpuCount -gt 0) {
        Set-ScopedEnv -Name 'SHARPPROOF_MSBUILD_MAX_CPU_COUNT' -Value ([string]$MsbuildMaxCpuCount)
    }

    $stateDir = Get-HostWorktreeStateDirectory -RootPath $repositoryRoot
    $overrideFile = Join-Path $stateDir "compose.$Mode.worktree.yaml"
    if ($mountPlan.IsWorktree) {
        [IO.Directory]::CreateDirectory($stateDir) | Out-Null
        $persistentPointer = Join-Path $stateDir 'git-pointer'
        [IO.File]::WriteAllText($persistentPointer, [string]$mountPlan.PointerContents, (New-Object System.Text.UTF8Encoding($false)))
        $gitMountTarget = if ($Mode -eq 'loop') { '/workspace/HostSource/.git' } else { '/workspace/SharpProof/.git' }
        $commonMount = [string]$mountPlan.CommonHostPath
        $pointerMount = ConvertTo-SharpProofDockerHostPath -Path $persistentPointer
        $overrideYaml = @(
            'services:'
            "  ${Mode}:"
            '    volumes:'
            "      - `"${commonMount}:/git-common:ro`""
            "      - `"${pointerMount}:${gitMountTarget}:ro`""
        ) -join "`n"
        [IO.File]::WriteAllText($overrideFile, $overrideYaml + "`n", (New-Object System.Text.UTF8Encoding($false)))
        $composeFiles.Add($overrideFile)
    }

    $baseComposeArgs = New-Object 'System.Collections.Generic.List[string]'
    $baseComposeArgs.Add('compose')
    $baseComposeArgs.Add('--project-directory')
    $baseComposeArgs.Add($repositoryRoot)
    foreach ($file in $composeFiles) {
        $baseComposeArgs.Add('-f')
        $baseComposeArgs.Add($file)
    }

    $upArgs = New-Object 'System.Collections.Generic.List[string]'
    foreach ($arg in $baseComposeArgs) { $upArgs.Add($arg) }
    $upArgs.Add('up')
    $upArgs.Add('-d')
    $upArgs.Add($Mode)

    $manifestHostPath = $null
    $previousErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & docker @($upArgs.ToArray())
        if ($LASTEXITCODE -ne 0) {
            $script:LastCommandExitCode = $LASTEXITCODE
            return
        }

        $execArgs = New-Object 'System.Collections.Generic.List[string]'
        foreach ($arg in $baseComposeArgs) { $execArgs.Add($arg) }
        $execArgs.Add('exec')
        $execArgs.Add('-T')
        if ($MsbuildMaxCpuCount -gt 0) {
            $execArgs.Add('-e')
            $execArgs.Add("SHARPPROOF_MSBUILD_MAX_CPU_COUNT=$MsbuildMaxCpuCount")
        }
        else {
            $execArgs.Add('-e')
            $execArgs.Add('SHARPPROOF_MSBUILD_MAX_CPU_COUNT=0')
        }
        $execArgs.Add('-e')
        $execArgs.Add("SHARPPROOF_INCREMENTAL_RESTORE=$($env:SHARPPROOF_INCREMENTAL_RESTORE)")
        if (-not [string]::IsNullOrWhiteSpace($env:SHARPPROOF_UPDATE_GOLDEN)) {
            $execArgs.Add('-e')
            $execArgs.Add("SHARPPROOF_UPDATE_GOLDEN=$($env:SHARPPROOF_UPDATE_GOLDEN)")
        }

        if ($Mode -eq 'loop') {
            $manifestName = '.sharpproof-loop-manifest.' + [Guid]::NewGuid().ToString('N')
            $manifestHostPath = Join-Path $repositoryRoot (Join-Path 'artifacts' $manifestName)
            [IO.Directory]::CreateDirectory((Split-Path -Parent $manifestHostPath)) | Out-Null
            [IO.File]::WriteAllBytes($manifestHostPath, (Get-HostSourceManifest -RootPath $repositoryRoot))
            $execArgs.Add('-e')
            $execArgs.Add("SHARPPROOF_LOOP_SOURCE_MANIFEST=/workspace/LoopArtifacts/$manifestName")
            $execArgs.Add($Mode)
            $execArgs.Add('sharpproof-loop')
        }
        else {
            $execArgs.Add($Mode)
            $execArgs.Add('sharpproof-hybrid')
        }
        foreach ($arg in $CommandArgs) {
            $execArgs.Add($arg)
        }
        & docker @($execArgs.ToArray())
        $script:LastCommandExitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorAction
        if ($null -ne $manifestHostPath -and (Test-Path -LiteralPath $manifestHostPath)) {
            Remove-Item -LiteralPath $manifestHostPath -Force -ErrorAction SilentlyContinue
        }
    }
}

function Invoke-Tooling([string[]]$Arguments) {
    $extraEnv = @('GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT', 'GITHUB_SHA')
    if (-not [string]::IsNullOrWhiteSpace($env:SHARPPROOF_REQUIRE_FRESH_IMAGE)) {
        $extraEnv += 'SHARPPROOF_REQUIRE_FRESH_IMAGE'
    }
    if ($script:EffectiveMsbuildMaxCpuCount -gt 0) {
        $extraEnv += 'SHARPPROOF_MSBUILD_MAX_CPU_COUNT'
    }
    Invoke-ComposeRun -Service 'tooling' -ServiceArguments $Arguments -ExtraEnvironment $extraEnv
}

function Invoke-VerifiedImagePull([string]$Registry, [string]$Tag, [string]$Destination) {
    if ([string]::IsNullOrWhiteSpace($Registry)) { return $false }
    $previousErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $remote = "${Registry}:${Tag}"
        $digest = (& docker buildx imagetools inspect $remote --format '{{.Manifest.Digest}}' 2>$null | Out-String).Trim()
        if ($LASTEXITCODE -ne 0 -or $digest -notmatch '^sha256:[a-f0-9]{64}$') { return $false }
        $ghCommand = Get-Command gh -CommandType Application -ErrorAction SilentlyContinue
        if ($null -eq $ghCommand) { return $false }
        $ghVersionLine = (& gh --version 2>$null | Select-Object -First 1)
        if ($ghVersionLine -notmatch '(\d+\.\d+\.\d+)') { return $false }
        if ([version]$Matches[1] -lt [version]'2.102.0') { return $false }
        if ([string]::IsNullOrWhiteSpace($env:GH_TOKEN) -and -not [string]::IsNullOrWhiteSpace($env:GITHUB_TOKEN)) {
            Set-ScopedEnv -Name 'GH_TOKEN' -Value $env:GITHUB_TOKEN
        }
        & gh attestation verify "oci://${Registry}@${digest}" --repo alexyorke/SharpProof `
            --signer-workflow alexyorke/SharpProof/.github/workflows/ci.yml `
            --source-ref refs/heads/master --deny-self-hosted-runners | Out-Host
        if ($LASTEXITCODE -ne 0) { return $false }
        & docker pull --quiet --platform linux/amd64 "${Registry}@${digest}" | Out-Host
        if ($LASTEXITCODE -ne 0) { return $false }
        & docker tag "${Registry}@${digest}" $Destination | Out-Host
        return ($LASTEXITCODE -eq 0)
    }
    finally {
        $ErrorActionPreference = $previousErrorAction
    }
}

function Invoke-BuildToolingImage {
    $treeTag = Get-ToolingTreeTag
    $previousErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & docker buildx build --platform linux/amd64 --file (Join-Path $repositoryRoot 'eng/container/Dockerfile') --target toolchain `
            --load --tag $toolingImage --label "io.sharpproof.tooling.tree=$treeTag" `
            --build-arg USER_UID=1000 --build-arg USER_GID=1000 --progress plain $repositoryRoot
        $script:LastCommandExitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorAction
    }
}

function Invoke-Lint {
    $extraEnv = @('GITHUB_RUN_ID', 'GITHUB_RUN_ATTEMPT', 'GITHUB_SHA')
    if (-not [string]::IsNullOrWhiteSpace($env:SHARPPROOF_REQUIRE_FRESH_IMAGE)) {
        $extraEnv += 'SHARPPROOF_REQUIRE_FRESH_IMAGE'
    }
    if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_TOKEN)) {
        $extraEnv += 'GITHUB_TOKEN'
    }
    Invoke-ComposeRun -Service 'tooling' -ServiceArguments @('lint') -ExtraEnvironment $extraEnv
}

function Invoke-ScanImage {
    Invoke-Tooling @('scan-image')
}

function Invoke-CoverageMerge {
    Invoke-Tooling @('coverage-merge', '-MinimumLinePercent', '100')
}

function ConvertTo-ProcessArgumentString([string[]]$Arguments) {
    $quoted = New-Object 'System.Collections.Generic.List[string]'
    foreach ($arg in $Arguments) {
        if ([string]::IsNullOrEmpty($arg)) {
            $quoted.Add('""')
        }
        elseif ($arg -match '[\s"]') {
            $quoted.Add('"' + $arg.Replace('"', '\"') + '"')
        }
        else {
            $quoted.Add($arg)
        }
    }
    return ($quoted.ToArray() -join ' ')
}

function Get-CurrentPowerShellExecutable {
    try {
        $mainModule = [Diagnostics.Process]::GetCurrentProcess().MainModule
        if ($null -ne $mainModule -and -not [string]::IsNullOrWhiteSpace($mainModule.FileName)) {
            return $mainModule.FileName
        }
    }
    catch {
        $null = $_
    }
    if ($PSVersionTable.PSEdition -eq 'Core') {
        return 'pwsh'
    }
    return 'powershell.exe'
}

function Invoke-CoverageShard([string[]]$ShardArguments) {
    $previousMem = [Environment]::GetEnvironmentVariable('SHARPPROOF_CONTAINER_MEMORY_LIMIT', [EnvironmentVariableTarget]::Process)
    $previousTmpfs = [Environment]::GetEnvironmentVariable('SHARPPROOF_TMPFS_SIZE', [EnvironmentVariableTarget]::Process)
    try {
        if ([string]::IsNullOrWhiteSpace($previousMem)) {
            [Environment]::SetEnvironmentVariable('SHARPPROOF_CONTAINER_MEMORY_LIMIT', '12g', [EnvironmentVariableTarget]::Process)
        }
        if ([string]::IsNullOrWhiteSpace($previousTmpfs)) {
            [Environment]::SetEnvironmentVariable('SHARPPROOF_TMPFS_SIZE', '4g', [EnvironmentVariableTarget]::Process)
        }
        Invoke-Tooling (@('coverage') + $ShardArguments)
    }
    finally {
        [Environment]::SetEnvironmentVariable('SHARPPROOF_CONTAINER_MEMORY_LIMIT', $previousMem, [EnvironmentVariableTarget]::Process)
        [Environment]::SetEnvironmentVariable('SHARPPROOF_TMPFS_SIZE', $previousTmpfs, [EnvironmentVariableTarget]::Process)
    }
}

function Invoke-ProjectCoverageLane {
    $reports = @(
        'artifacts/api-coverage/catalog-test-evidence.json',
        'artifacts/api-coverage/catalog-test-evidence.md',
        'artifacts/api-coverage/intrinsic-test-evidence.json',
        'artifacts/api-coverage/intrinsic-test-evidence.md'
    )
    foreach ($rel in $reports) {
        $full = Join-Path $repositoryRoot $rel
        if (Test-Path -LiteralPath $full) {
            Remove-Item -LiteralPath $full -Force
        }
    }
    Invoke-CoverageShard @('-CoveragePart', 'Semantic', '-TaskGroup', 'ProjectsWithoutFuzz')
    if ($script:LastCommandExitCode -ne 0) { return }
    foreach ($rel in $reports) {
        $full = Join-Path $repositoryRoot $rel
        if (-not (Test-Path -LiteralPath $full -PathType Leaf) -or (Get-Item -LiteralPath $full).Length -eq 0) {
            [Console]::Error.WriteLine("Missing or empty API evidence: $rel")
            $script:LastCommandExitCode = 1
            return
        }
    }
    if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_STEP_SUMMARY)) {
        foreach ($rel in @('artifacts/api-coverage/catalog-test-evidence.md', 'artifacts/api-coverage/intrinsic-test-evidence.md')) {
            Get-Content -LiteralPath (Join-Path $repositoryRoot $rel) -Raw | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
        }
    }
    $script:LastCommandExitCode = 0
}

function Invoke-HostBashScript([string]$RelativeScript, [string[]]$ScriptArguments = @()) {
    $bash = Find-HostBash
    Push-Location $repositoryRoot
    $previousErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & $bash $RelativeScript @ScriptArguments
        $script:LastCommandExitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorAction
        Pop-Location
    }
}

# One check of a lane that runs beside another, as ci.sh's side_by_side does.
function Start-SideCheck([string]$Name) {
    $startInfo = New-Object System.Diagnostics.ProcessStartInfo
    $startInfo.WorkingDirectory = $repositoryRoot
    $startInfo.UseShellExecute = $false
    $startInfo.RedirectStandardOutput = $true
    $startInfo.RedirectStandardError = $true
    $startInfo.CreateNoWindow = $true
    $bashScript = switch ($Name) {
        'tooling_regressions' { @('tests/tooling/run.sh', '-v') }
        'consumer_baseline' { @('eng/scripts/Test-SharpProofConsumerBaseline.sh') }
    }
    if ($null -ne $bashScript) {
        $startInfo.FileName = Find-HostBash
        $arguments = @($bashScript)
    }
    else {
        $startInfo.FileName = Get-CurrentPowerShellExecutable
        $arguments = @('-NoLogo', '-NoProfile', '-File', $PSCommandPath)
        if ($script:CiParityEnabled) { $arguments += '--ci-parity' }
        if ($null -ne $script:CleanCacheSpec) { $arguments += '--clean-cache' }
        $arguments += $Name.Replace('_', '-')
    }
    $startInfo.Arguments = ConvertTo-ProcessArgumentString -Arguments $arguments

    $process = [Diagnostics.Process]::Start($startInfo)
    return [pscustomobject]@{
        Name    = $Name
        Process = $process
        Output  = $process.StandardOutput.ReadToEndAsync()
        Failure = $process.StandardError.ReadToEndAsync()
    }
}

# Runs $Foreground here and the named checks beside it. Their output follows as
# a group each, and any failure fails the lane.
function Invoke-SideBySide([string[]]$SideChecks, [string]$ForegroundName, [scriptblock]$Foreground) {
    # One short container creates the shared volumes first: containers that
    # mount a new volume at the same time race to populate it.
    Invoke-Tooling @('dev', '-c', 'true')
    if ($script:LastCommandExitCode -ne 0) { return }

    $failed = New-Object 'System.Collections.Generic.List[string]'
    $running = New-Object 'System.Collections.Generic.List[object]'
    try {
        foreach ($name in $SideChecks) { $running.Add((Start-SideCheck $name)) }

        Write-Host "::group::$ForegroundName"
        & $Foreground
        Write-Host '::endgroup::'
        if ($script:LastCommandExitCode -ne 0) { $failed.Add($ForegroundName) }

        foreach ($check in $running) {
            $check.Process.WaitForExit()
            $stdout = $check.Output.GetAwaiter().GetResult()
            $stderr = $check.Failure.GetAwaiter().GetResult()
            Write-Host "::group::$($check.Name)"
            if (-not [string]::IsNullOrEmpty($stdout)) { Write-Host $stdout.TrimEnd() }
            if (-not [string]::IsNullOrEmpty($stderr)) { [Console]::Error.WriteLine($stderr.TrimEnd()) }
            Write-Host '::endgroup::'
            if ($check.Process.ExitCode -ne 0) { $failed.Add($check.Name) }
        }
    }
    finally {
        foreach ($check in $running) {
            if (-not $check.Process.HasExited) {
                try { $check.Process.Kill() } catch { $null = $_ }
            }
            $check.Process.Dispose()
        }
    }

    if ($failed.Count -gt 0) {
        [Console]::Error.WriteLine("Failed: $($failed -join ' ')")
        $script:LastCommandExitCode = 1
        return
    }
    $script:LastCommandExitCode = 0
}

function Invoke-RepositoryLane {
    # Lint mostly waits for the link check's requests, so the corpus and the
    # image scan run beside it.
    Invoke-SideBySide -SideChecks @('lint', 'scan_image') -ForegroundName 'gates_corpus_a' -Foreground {
        Invoke-CoverageShard @('-CoveragePart', 'Semantic', '-TaskGroup', 'GatesCorpusA')
    }

    if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_STEP_SUMMARY)) {
        $lintSummary = Join-Path $repositoryRoot 'artifacts/lint/summary.md'
        if (Test-Path -LiteralPath $lintSummary -PathType Leaf) {
            Get-Content -LiteralPath $lintSummary -Raw | Add-Content -LiteralPath $env:GITHUB_STEP_SUMMARY
        }
    }
}

function Invoke-CiLane([string]$Lane) {
    # A lane is one pass over many short-lived .NET processes: instrumenting them
    # for dynamic PGO costs more CPU than the reoptimized code gives back.
    Set-ScopedEnv -Name 'DOTNET_TieredPGO' -Value '0'
    switch -Regex ($Lane) {
        '^build$' {
            $failed = New-Object 'System.Collections.Generic.List[string]'
            Write-Host '::group::security_isolated'
            Invoke-Tooling @('security', '-Configuration', 'Release', '-IncludeIsolatedCoverage')
            Write-Host '::endgroup::'
            if ($script:LastCommandExitCode -ne 0) { $failed.Add('security_isolated') }

            Write-Host '::group::format_check'
            Invoke-Tooling @('format-check')
            Write-Host '::endgroup::'
            if ($script:LastCommandExitCode -ne 0) { $failed.Add('format_check') }

            if ($failed.Count -gt 0) {
                [Console]::Error.WriteLine("Failed: $($failed -join ' ')")
                $script:LastCommandExitCode = 1
            }
            else {
                $script:LastCommandExitCode = 0
            }
        }
        '^worker-a4$' { Invoke-CoverageShard @('-CoveragePart', 'Semantic', '-TaskGroup', 'WorkerA4') }
        '^worker-b$' { Invoke-CoverageShard @('-CoveragePart', 'Semantic', '-TaskGroup', 'WorkerB') }
        '^projects$' { Invoke-ProjectCoverageLane }
        '^self-apply$' {
            Write-Host '::group::self_apply_check'
            Invoke-Tooling @('self-apply', '-Configuration', 'Release')
            Write-Host '::endgroup::'
        }
        '^gates-shards$' { Invoke-CoverageShard @('-CoveragePart', 'Semantic', '-TaskGroup', 'GatesShardsWithFuzz') }
        '^package-([0-3])$' {
            Invoke-CoverageShard @('-CoveragePart', 'Package', '-PackagePartitionCount', '4', '-PackagePartition', $Matches[1])
        }
        '^gates-corpus-b$' {
            # The corpus tests run one after another and leave room for the
            # independent repository checks.
            Invoke-SideBySide -SideChecks @('docs', 'layout', 'tooling_regressions', 'consumer_baseline') `
                -ForegroundName 'gates_corpus_b' -Foreground {
                Invoke-CoverageShard @('-CoveragePart', 'Semantic', '-TaskGroup', 'GatesCorpusB')
            }
        }
        '^repository$' { Invoke-RepositoryLane }
        '^(coverage|coverage-merge)$' { Invoke-CoverageMerge }
        '^scan-image$' { Invoke-ScanImage }
        default {
            throw "Unknown CI lane '$Lane'. Supported: $((Get-SharpProofCiLanes) -join ' ') coverage"
        }
    }
}

function Invoke-HostCiWithMergeMaster {
    param(
        [string]$BaseRef,
        [bool]$NoFetch,
        [int]$ParallelLanes,
        [bool]$FailFast,
        [bool]$SkipImageBuild,
        [AllowEmptyCollection()][string[]]$RequestedLanes
    )

    $dirtyLines = @(& git -C $repositoryRoot status --porcelain --untracked-files=normal)
    if ($LASTEXITCODE -ne 0) { throw 'Could not inspect Git working tree status.' }
    if ($dirtyLines.Count -gt 0) {
        [Console]::Error.WriteLine('-MergeMaster requires a clean working tree (commit or stash changes first). Dirty paths:')
        foreach ($line in $dirtyLines) {
            [Console]::Error.WriteLine($line)
        }
        $script:LastCommandExitCode = 2
        return
    }

    if (-not $NoFetch -and $BaseRef -ceq 'origin/master') {
        $previousPrompt = [Environment]::GetEnvironmentVariable('GIT_TERMINAL_PROMPT', [EnvironmentVariableTarget]::Process)
        [Environment]::SetEnvironmentVariable('GIT_TERMINAL_PROMPT', '0', [EnvironmentVariableTarget]::Process)
        $previousErrorAction = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            & git -C $repositoryRoot fetch --quiet --no-tags origin master 2>$null
            if ($LASTEXITCODE -ne 0) {
                [Console]::Error.WriteLine('WARNING: Could not fetch origin/master; using local ref if available.')
            }
        }
        finally {
            $ErrorActionPreference = $previousErrorAction
            [Environment]::SetEnvironmentVariable('GIT_TERMINAL_PROMPT', $previousPrompt, [EnvironmentVariableTarget]::Process)
        }
    }

    $headSha = (& git -C $repositoryRoot rev-parse --verify 'HEAD^{commit}' 2>$null | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($headSha)) { throw 'Could not resolve HEAD commit.' }
    $baseSha = (& git -C $repositoryRoot rev-parse --verify "${BaseRef}^{commit}" 2>$null | Out-String).Trim()
    if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($baseSha)) {
        [Console]::Error.WriteLine("Could not resolve base ref '$BaseRef' for -MergeMaster.")
        $script:LastCommandExitCode = 2
        return
    }

    $mergeParent = Join-Path ([IO.Path]::GetTempPath()) ('sharpproof-ci-merge-' + [Guid]::NewGuid().ToString('N').Substring(0, 12))
    [IO.Directory]::CreateDirectory($mergeParent) | Out-Null
    $mergeWorktree = Join-Path $mergeParent 'repo'
    $previousErrorAction = $ErrorActionPreference
    try {
        & git -C $repositoryRoot worktree add --detach --quiet $mergeWorktree $baseSha
        if ($LASTEXITCODE -ne 0) { throw 'Could not create temporary detached merge worktree.' }

        $ErrorActionPreference = 'Continue'
        $mergeMsg = "Synthetic local CI merge of $($headSha.Substring(0, 12)) into $BaseRef ($($baseSha.Substring(0, 12)))"
        & git -C $mergeWorktree -c 'user.name=SharpProof Local CI' -c 'user.email=local-ci@sharpproof.invalid' `
            -c 'commit.gpgsign=false' merge --no-ff --no-edit -m $mergeMsg $headSha 2>&1 | Out-Null
        $mergeExit = $LASTEXITCODE
        $ErrorActionPreference = $previousErrorAction
        if ($mergeExit -ne 0) {
            $conflicts = @(& git -C $mergeWorktree diff --name-only --diff-filter=U)
            [Console]::Error.WriteLine("Merge conflict combining HEAD ($($headSha.Substring(0, 12))) into $BaseRef ($($baseSha.Substring(0, 12))):")
            foreach ($conflict in $conflicts) {
                if (-not [string]::IsNullOrWhiteSpace($conflict)) {
                    [Console]::Error.WriteLine("  $conflict")
                }
            }
            $ErrorActionPreference = 'Continue'
            & git -C $mergeWorktree merge --abort 2>$null | Out-Null
            $ErrorActionPreference = $previousErrorAction
            $script:LastCommandExitCode = 1
            return
        }

        Write-Host "Created synthetic merge worktree: HEAD ($($headSha.Substring(0, 12))) + $BaseRef ($($baseSha.Substring(0, 12)))"
        $psExe = Get-CurrentPowerShellExecutable
        $mergedInvoker = Join-Path $mergeWorktree 'eng/scripts/Invoke-SharpProof.ps1'
        $childArgs = New-Object 'System.Collections.Generic.List[string]'
        $childArgs.Add('-NoLogo')
        $childArgs.Add('-NoProfile')
        $childArgs.Add('-File')
        $childArgs.Add($mergedInvoker)
        $childArgs.Add('ci')
        $childArgs.Add('-ParallelLanes')
        $childArgs.Add([string]$ParallelLanes)
        if ($FailFast) { $childArgs.Add('-FailFast') }
        if ($SkipImageBuild) { $childArgs.Add('-SkipImageBuild') }
        foreach ($lane in $RequestedLanes) { $childArgs.Add($lane) }

        $previousLabel = [Environment]::GetEnvironmentVariable('SHARPPROOF_CI_SOURCE_LABEL', [EnvironmentVariableTarget]::Process)
        [Environment]::SetEnvironmentVariable(
            'SHARPPROOF_CI_SOURCE_LABEL',
            "synthetic merge $($headSha.Substring(0, 12)) + $BaseRef ($($baseSha.Substring(0, 12)))",
            [EnvironmentVariableTarget]::Process)
        $ErrorActionPreference = 'Continue'
        try {
            & $psExe @($childArgs.ToArray())
            $script:LastCommandExitCode = $LASTEXITCODE
        }
        finally {
            $ErrorActionPreference = $previousErrorAction
            [Environment]::SetEnvironmentVariable('SHARPPROOF_CI_SOURCE_LABEL', $previousLabel, [EnvironmentVariableTarget]::Process)
        }

        foreach ($relCopy in @(
                'artifacts/ci-run/timings.md',
                'artifacts/coverage/summary.md',
                'artifacts/coverage/uncovered-lines.txt',
                'artifacts/lint/summary.md',
                'artifacts/toolchain-vulnerabilities.json')) {
            $srcPath = Join-Path $mergeWorktree $relCopy
            if (Test-Path -LiteralPath $srcPath -PathType Leaf) {
                $dstPath = Join-Path $repositoryRoot $relCopy
                [IO.Directory]::CreateDirectory((Split-Path -Parent $dstPath)) | Out-Null
                Copy-Item -LiteralPath $srcPath -Destination $dstPath -Force
            }
        }
    }
    finally {
        $ErrorActionPreference = 'Continue'
        try {
            if (Test-Path -LiteralPath $mergeWorktree) {
                & git -C $repositoryRoot worktree remove --force $mergeWorktree 2>$null | Out-Null
            }
            if (Test-Path -LiteralPath $mergeParent) {
                Remove-Item -LiteralPath $mergeParent -Recurse -Force -ErrorAction SilentlyContinue
            }
            & git -C $repositoryRoot worktree prune 2>$null | Out-Null
        }
        finally {
            $ErrorActionPreference = $previousErrorAction
        }
    }
}

function Invoke-HostCi([string[]]$RemainingArgs) {
    $parallelLanes = Get-SharpProofDefaultCiParallelLanes
    $mergeMaster = $false
    $baseRef = 'origin/master'
    $noFetch = $false
    $failFast = $false
    $skipImageBuild = $false
    $singleLaneWorker = $false
    $requested = New-Object 'System.Collections.Generic.List[string]'

    for ($i = 0; $i -lt $RemainingArgs.Count; $i++) {
        $token = $RemainingArgs[$i]
        switch ($token) {
            '--list' {
                Write-Output (ConvertTo-Json -InputObject @(Get-SharpProofCiLanes) -Compress)
                $script:LastCommandExitCode = 0
                return
            }
            '-List' {
                Write-Output (ConvertTo-Json -InputObject @(Get-SharpProofCiLanes) -Compress)
                $script:LastCommandExitCode = 0
                return
            }
            '--jobs' {
                if ($i + 1 -ge $RemainingArgs.Count) { throw '--jobs requires an integer from 1 to 12.' }
                $i++
                $parsed = 0
                if (-not [int]::TryParse($RemainingArgs[$i], [ref]$parsed) -or $parsed -lt 1 -or $parsed -gt 12) {
                    throw '--jobs must be an integer from 1 to 12.'
                }
                $parallelLanes = $parsed
            }
            '-j' {
                if ($i + 1 -ge $RemainingArgs.Count) { throw '-j requires an integer from 1 to 12.' }
                $i++
                $parsed = 0
                if (-not [int]::TryParse($RemainingArgs[$i], [ref]$parsed) -or $parsed -lt 1 -or $parsed -gt 12) {
                    throw '-j must be an integer from 1 to 12.'
                }
                $parallelLanes = $parsed
            }
            '-ParallelLanes' {
                if ($i + 1 -ge $RemainingArgs.Count) { throw '-ParallelLanes requires an integer from 1 to 12.' }
                $i++
                $parsed = 0
                if (-not [int]::TryParse($RemainingArgs[$i], [ref]$parsed) -or $parsed -lt 1 -or $parsed -gt 12) {
                    throw '-ParallelLanes must be an integer from 1 to 12.'
                }
                $parallelLanes = $parsed
            }
            '--merge-master' { $mergeMaster = $true }
            '-MergeMaster' { $mergeMaster = $true }
            '--base' {
                if ($i + 1 -ge $RemainingArgs.Count) { throw '--base requires a Git ref.' }
                $i++
                $baseRef = $RemainingArgs[$i]
            }
            '-BaseRef' {
                if ($i + 1 -ge $RemainingArgs.Count) { throw '-BaseRef requires a Git ref.' }
                $i++
                $baseRef = $RemainingArgs[$i]
            }
            '--no-fetch' { $noFetch = $true }
            '-NoFetch' { $noFetch = $true }
            '--fail-fast' { $failFast = $true }
            '-FailFast' { $failFast = $true }
            '--skip-image-build' { $skipImageBuild = $true }
            '-SkipImageBuild' { $skipImageBuild = $true }
            '-SingleLaneWorker' { $singleLaneWorker = $true }
            default {
                if ($token.StartsWith('-')) {
                    throw "Unknown ci option '$token'. Supported: -ParallelLanes <1..12> --jobs <1..12> -MergeMaster --merge-master -BaseRef <ref> --base <ref> -NoFetch --no-fetch -FailFast --fail-fast -SkipImageBuild --skip-image-build --list"
                }
                $requested.Add($token)
            }
        }
    }

    $allLanes = @(Get-SharpProofCiLanes)
    $validLanes = @($allLanes) + @('coverage', 'coverage-merge', 'scan-image')
    foreach ($laneName in $requested) {
        if ($laneName -notin $validLanes) {
            throw "Unknown CI lane '$laneName'. Supported: $($allLanes -join ' ') coverage"
        }
    }

    if ($singleLaneWorker) {
        if ($requested.Count -ne 1) { throw '-SingleLaneWorker requires exactly one lane.' }
        $workerLane = $requested[0]
        Enable-CiParity
        Enable-CleanCache
        try {
            Invoke-CiLane -Lane $workerLane
        }
        finally {
            if ($workerLane -ceq 'gates-corpus-b') {
                $previousErrorAction = $ErrorActionPreference
                $ErrorActionPreference = 'Continue'
                try {
                    & docker image rm -f "${project}-tooling-tests:local" "${project}-consumer-baseline-tests:local" 2>$null | Out-Null
                }
                finally {
                    $ErrorActionPreference = $previousErrorAction
                }
            }
        }
        return
    }

    if ($mergeMaster) {
        Invoke-HostCiWithMergeMaster `
            -BaseRef $baseRef `
            -NoFetch $noFetch `
            -ParallelLanes $parallelLanes `
            -FailFast $failFast `
            -SkipImageBuild $skipImageBuild `
            -RequestedLanes $requested.ToArray()
        return
    }

    Enable-CiParity

    if (-not $skipImageBuild) {
        if (-not (Test-HostImageFreshness)) {
            $registry = [string]$env:SHARPPROOF_IMAGE_REGISTRY
            $pulled = $false
            if (-not [string]::IsNullOrWhiteSpace($registry) -and $env:SHARPPROOF_IMAGE_PUSH -ne '1') {
                $pulled = Invoke-VerifiedImagePull -Registry $registry -Tag (Get-ToolingTreeTag) -Destination $toolingImage
            }
            if (-not $pulled) {
                Invoke-BuildToolingImage
                if ($script:LastCommandExitCode -ne 0) { return }
            }
        }
    }
    Set-ScopedEnv -Name 'SHARPPROOF_TOOLING_IMAGE' -Value $toolingImage

    $runAll = ($requested.Count -eq 0)
    [string[]]$targetLanes = if ($runAll) { @($allLanes) } else { @($requested.ToArray()) }
    $effectiveJobs = [Math]::Min($parallelLanes, $targetLanes.Count)
    $runId = [DateTimeOffset]::UtcNow.ToUnixTimeSeconds().ToString() + '-' + $PID.ToString()
    $treeTag = Get-ToolingTreeTag
    $shortHead = (& git -C $repositoryRoot rev-parse --short=12 HEAD 2>$null | Out-String).Trim()
    if ([string]::IsNullOrWhiteSpace($shortHead)) { $shortHead = 'unknown' }
    $sourceLabel = if (-not [string]::IsNullOrWhiteSpace($env:SHARPPROOF_CI_SOURCE_LABEL)) {
        $env:SHARPPROOF_CI_SOURCE_LABEL
    }
    else {
        "workspace HEAD ($shortHead)"
    }

    Write-Host "SharpProof local CI ($($targetLanes.Count) lane(s), parallelism: $effectiveJobs, parity: 4 vCPU / 12g RAM / 4g tmpfs / clean volumes)"
    Write-Host "  Image:  $toolingImage (tree: $($treeTag.Substring(0, [Math]::Min(12, $treeTag.Length))))"
    Write-Host "  Source: $sourceLabel"

    $ciRunDir = Join-Path $repositoryRoot 'artifacts/ci-run'
    [IO.Directory]::CreateDirectory($ciRunDir) | Out-Null
    if ($runAll) {
        $coverageDir = Join-Path $repositoryRoot 'artifacts/coverage'
        if (Test-Path -LiteralPath $coverageDir) {
            Remove-Item -LiteralPath $coverageDir -Recurse -Force
        }
    }

    $originUtc = [DateTime]::UtcNow
    $records = New-Object 'System.Collections.Generic.List[object]'
    $failedLanes = New-Object 'System.Collections.Generic.List[string]'
    $failedLogs = New-Object 'System.Collections.Generic.List[string]'
    $psExe = Get-CurrentPowerShellExecutable

    function Start-LaneWorkerProcess([string]$LaneName, [bool]$CaptureOutput) {
        $laneProject = Get-SharpProofLaneComposeProjectName -BaseProjectName $project -RunId $runId -Lane $LaneName
        $startInfo = New-Object System.Diagnostics.ProcessStartInfo
        $startInfo.FileName = $psExe
        $startInfo.WorkingDirectory = $repositoryRoot
        $startInfo.UseShellExecute = $false
        $startInfo.RedirectStandardOutput = $CaptureOutput
        $startInfo.RedirectStandardError = $CaptureOutput
        $startInfo.CreateNoWindow = $CaptureOutput
        $startInfo.EnvironmentVariables['COMPOSE_PROJECT_NAME'] = $laneProject
        $startInfo.EnvironmentVariables['SHARPPROOF_TOOLING_IMAGE'] = $toolingImage
        $startInfo.Arguments = ConvertTo-ProcessArgumentString -Arguments @(
            '-NoLogo', '-NoProfile', '-File', $PSCommandPath, 'ci', '-SingleLaneWorker', $LaneName)
        $proc = [Diagnostics.Process]::Start($startInfo)
        return [pscustomobject]@{
            Lane       = $LaneName
            Process    = $proc
            StartUtc   = [DateTime]::UtcNow
            LogPath    = Join-Path $ciRunDir "$LaneName.log"
            StdoutTask = if ($CaptureOutput) { $proc.StandardOutput.ReadToEndAsync() } else { $null }
            StderrTask = if ($CaptureOutput) { $proc.StandardError.ReadToEndAsync() } else { $null }
        }
    }

    if ($targetLanes.Count -eq 1) {
        $singleLane = $targetLanes[0]
        $startUtc = [DateTime]::UtcNow
        $startRel = [int][Math]::Round(($startUtc - $originUtc).TotalSeconds)
        Write-Host ('[{0,4}s] START  {1,-16} (1/1)' -f $startRel, $singleLane)
        $worker = Start-LaneWorkerProcess -LaneName $singleLane -CaptureOutput $false
        try {
            $worker.Process.WaitForExit()
            $exitCode = $worker.Process.ExitCode
        }
        finally {
            if (-not $worker.Process.HasExited) {
                try { $worker.Process.Kill() } catch { $null = $_ }
            }
            $worker.Process.Dispose()
        }
        $finishUtc = [DateTime]::UtcNow
        $resultText = if ($exitCode -eq 0) { 'PASS' } else { 'FAIL' }
        if ($exitCode -ne 0) { $failedLanes.Add($singleLane) }
        Write-Host ('[{0,4}s] {1,-6} {2,-16} ({3}s)' -f [int][Math]::Round(($finishUtc - $originUtc).TotalSeconds), $resultText, $singleLane, [int][Math]::Round(($finishUtc - $startUtc).TotalSeconds))
        $records.Add([pscustomobject]@{ Lane = $singleLane; Result = $resultText; StartUtc = $startUtc; FinishUtc = $finishUtc })
    }
    else {
        $active = New-Object 'System.Collections.Generic.List[object]'
        $nextIndex = 0
        $startedCount = 0
        $stopLaunching = $false
        try {
            while ($nextIndex -lt $targetLanes.Count -or $active.Count -gt 0) {
                while (-not $stopLaunching -and $nextIndex -lt $targetLanes.Count -and $active.Count -lt $effectiveJobs) {
                    $laneName = $targetLanes[$nextIndex]
                    $nextIndex++
                    $startedCount++
                    $entry = Start-LaneWorkerProcess -LaneName $laneName -CaptureOutput $true
                    $active.Add($entry)
                    $relSec = [int][Math]::Round(($entry.StartUtc - $originUtc).TotalSeconds)
                    Write-Host ('[{0,4}s] START  {1,-16} ({2}/{3} active: {4}/{5})' -f $relSec, $laneName, $startedCount, $targetLanes.Count, $active.Count, $effectiveJobs)
                }

                $reaped = $false
                for ($k = $active.Count - 1; $k -ge 0; $k--) {
                    $entry = $active[$k]
                    if ($entry.Process.HasExited) {
                        $finishUtc = [DateTime]::UtcNow
                        $exitCode = $entry.Process.ExitCode
                        $stdoutText = $entry.StdoutTask.GetAwaiter().GetResult()
                        $stderrText = $entry.StderrTask.GetAwaiter().GetResult()
                        [IO.File]::WriteAllText($entry.LogPath, $stdoutText + $stderrText, (New-Object System.Text.UTF8Encoding($false)))
                        $entry.Process.Dispose()
                        $active.RemoveAt($k)

                        $relFinish = [int][Math]::Round(($finishUtc - $originUtc).TotalSeconds)
                        $durSec = [int][Math]::Round(($finishUtc - $entry.StartUtc).TotalSeconds)
                        if ($exitCode -eq 0) {
                            $resultText = 'PASS'
                            Write-Host ('[{0,4}s] PASS   {1,-16} ({2}s)' -f $relFinish, $entry.Lane, $durSec)
                        }
                        else {
                            $resultText = 'FAIL'
                            $failedLanes.Add($entry.Lane)
                            $failedLogs.Add($entry.LogPath)
                            Write-Host ('[{0,4}s] FAIL   {1,-16} ({2}s) -> artifacts/ci-run/{1}.log' -f $relFinish, $entry.Lane, $durSec)
                            if ($failFast) { $stopLaunching = $true }
                        }
                        $records.Add([pscustomobject]@{ Lane = $entry.Lane; Result = $resultText; StartUtc = $entry.StartUtc; FinishUtc = $finishUtc })
                        $reaped = $true
                    }
                }
                if (-not $reaped -and $active.Count -gt 0) {
                    Start-Sleep -Milliseconds 200
                }
            }
        }
        finally {
            foreach ($entry in $active) {
                if (-not $entry.Process.HasExited) {
                    try { $entry.Process.Kill() } catch { $null = $_ }
                }
                $entry.Process.Dispose()
            }
        }
    }

    if ($runAll) {
        if ($failedLanes.Count -eq 0) {
            $covStart = [DateTime]::UtcNow
            Write-Host ('[{0,4}s] START  {1,-16} (merge 100% floor)' -f [int][Math]::Round(($covStart - $originUtc).TotalSeconds), 'coverage')
            $covWorker = Start-LaneWorkerProcess -LaneName 'coverage' -CaptureOutput $false
            try {
                $covWorker.Process.WaitForExit()
                $covExit = $covWorker.Process.ExitCode
            }
            finally {
                if (-not $covWorker.Process.HasExited) {
                    try { $covWorker.Process.Kill() } catch { $null = $_ }
                }
                $covWorker.Process.Dispose()
            }
            $covFinish = [DateTime]::UtcNow
            $covResult = if ($covExit -eq 0) { 'PASS' } else { 'FAIL' }
            if ($covExit -ne 0) { $failedLanes.Add('coverage') }
            Write-Host ('[{0,4}s] {1,-6} {2,-16} ({3}s)' -f [int][Math]::Round(($covFinish - $originUtc).TotalSeconds), $covResult, 'coverage', [int][Math]::Round(($covFinish - $covStart).TotalSeconds))
            $records.Add([pscustomobject]@{ Lane = 'coverage'; Result = $covResult; StartUtc = $covStart; FinishUtc = $covFinish })
        }
        else {
            [Console]::Error.WriteLine("Skipping coverage merge because lane(s) failed: $($failedLanes -join ' ')")
        }
    }

    $timingsMd = Format-SharpProofLocalCiTimings -Records @($records.ToArray()) -OriginUtc $originUtc
    $timingsPath = Join-Path $ciRunDir 'timings.md'
    [IO.File]::WriteAllText($timingsPath, $timingsMd, (New-Object System.Text.UTF8Encoding($false)))
    Write-Host $timingsMd.TrimEnd()

    if ($failedLanes.Count -gt 0) {
        [Console]::Error.WriteLine("Local CI failed lanes: $($failedLanes -join ' ')")
        foreach ($logFile in $failedLogs) {
            if (Test-Path -LiteralPath $logFile -PathType Leaf) {
                [Console]::Error.WriteLine("--- tail of $logFile ---")
                foreach ($tailLine in @(Get-Content -LiteralPath $logFile -Tail 40)) {
                    [Console]::Error.WriteLine($tailLine)
                }
            }
        }
        $script:LastCommandExitCode = 1
        return
    }
    $wallSec = [int][Math]::Round(([DateTime]::UtcNow - $originUtc).TotalSeconds)
    Write-Host "Local CI passed ($($records.Count) step(s), wall: ${wallSec}s)."
    $script:LastCommandExitCode = 0
}

function Test-HostImageFreshness {
    $previousErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & docker image inspect $toolingImage 2>$null | Out-Null
        if ($LASTEXITCODE -ne 0) {
            [Console]::Error.WriteLine("Tooling image '$toolingImage' is not present locally. Run 'SHARPPROOF_IMAGE_REGISTRY=ghcr.io/alexyorke/sharpproof-tooling ./ci.sh image-pull' or '.\ci.ps1 image'.")
            return $false
        }
        $expectedTree = Get-ToolingTreeTag
        $labelsJson = (& docker image inspect --format '{{json .Config.Labels}}' $toolingImage 2>$null | Out-String).Trim()
        $actualTree = ''
        if ($LASTEXITCODE -eq 0 -and -not [string]::IsNullOrWhiteSpace($labelsJson) -and $labelsJson -ne 'null') {
            try {
                $labels = $labelsJson | ConvertFrom-Json
                if ($null -ne $labels -and ($labels.PSObject.Properties.Name -contains 'io.sharpproof.tooling.tree')) {
                    $actualTree = [string]$labels.'io.sharpproof.tooling.tree'
                }
            }
            catch {
                $actualTree = ''
            }
        }
        if (-not [string]::IsNullOrWhiteSpace($actualTree) -and $actualTree -cne $expectedTree) {
            [Console]::Error.WriteLine("Tooling image '$toolingImage' label io.sharpproof.tooling.tree ($actualTree) does not match workspace eng/container ($expectedTree). Refresh with '.\ci.ps1 image-pull' or '.\ci.ps1 image'.")
            return $false
        }
        if (-not [string]::IsNullOrWhiteSpace($actualTree)) {
            [Console]::Error.WriteLine("Host tooling image label matches workspace eng/container ($($expectedTree.Substring(0, 12))).")
        }
        return $true
    }
    finally {
        $ErrorActionPreference = $previousErrorAction
    }
}

function Invoke-HostDoctor([string[]]$RemainingArgs) {
    $baseRef = ''
    $noFetch = $false
    $strictDrift = $false
    $doctorArgs = New-Object 'System.Collections.Generic.List[string]'

    for ($i = 0; $i -lt $RemainingArgs.Count; $i++) {
        $token = $RemainingArgs[$i]
        switch ($token) {
            '--ci-parity' { Enable-CiParity }
            '-CiParity' { Enable-CiParity }
            '--clean-cache' { Enable-CleanCache }
            '-CleanCache' { Enable-CleanCache }
            '--base' {
                if ($i + 1 -ge $RemainingArgs.Count) { throw '--base requires a Git ref.' }
                $i++
                $baseRef = $RemainingArgs[$i]
            }
            '-BaseRef' {
                if ($i + 1 -ge $RemainingArgs.Count) { throw '-BaseRef requires a Git ref.' }
                $i++
                $baseRef = $RemainingArgs[$i]
            }
            '--no-fetch' { $noFetch = $true }
            '-NoFetch' { $noFetch = $true }
            '--strict-drift' { $strictDrift = $true }
            '-StrictDrift' { $strictDrift = $true }
            '--' {
                for ($j = $i + 1; $j -lt $RemainingArgs.Count; $j++) {
                    $doctorArgs.Add($RemainingArgs[$j])
                }
                break
            }
            default { $doctorArgs.Add($token) }
        }
    }

    $doctorExit = 0
    $imagePresent = Test-HostImageFreshness
    if (-not $imagePresent) {
        $doctorExit = 1
    }

    $planParams = @{
        RepositoryRoot = $repositoryRoot
        Format         = 'Json'
    }
    if (-not [string]::IsNullOrWhiteSpace($baseRef)) { $planParams['BaseRef'] = $baseRef }
    if ($noFetch) { $planParams['NoFetch'] = $true }
    try {
        $planJson = & (Join-Path $PSScriptRoot 'Get-SharpProofPreflightPlan.ps1') @planParams | Out-String
        $plan = $planJson | ConvertFrom-Json
        $severity = [string]$plan.drift.severity
        if ($severity -eq 'error' -or $severity -eq 'warning') {
            [Console]::Error.WriteLine("Upstream drift [$severity] (fetch: $($plan.drift.fetchStatus)): $($plan.drift.message)")
            if ($strictDrift -and $severity -eq 'error') { $doctorExit = 1 }
        }
        else {
            [Console]::Error.WriteLine("Upstream drift [ok] (fetch: $($plan.drift.fetchStatus)): $($plan.drift.message)")
        }
    }
    catch {
        [Console]::Error.WriteLine("Upstream drift check skipped: $($_.Exception.Message)")
    }

    $previousErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        & docker image inspect $toolingImage 2>$null | Out-Null
        $inspectExit = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorAction
    }
    if ($inspectExit -eq 0) {
        Invoke-Tooling (@('doctor') + $doctorArgs.ToArray())
        if ($script:LastCommandExitCode -ne 0) { $doctorExit = $script:LastCommandExitCode }
    }
    $script:LastCommandExitCode = $doctorExit
}

function Invoke-PreflightGate([string]$GateId, [string]$ResolvedBase) {
    switch ($GateId) {
        'layout' { Invoke-Tooling @('layout') }
        'docs' { Invoke-Tooling @('docs') }
        'format-check' { Invoke-Tooling @('format-check') }
        'lint' { Invoke-Lint }
        'tooling-regressions' {
            $bash = Find-HostBash
            Push-Location $repositoryRoot
            $previousErrorAction = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                & $bash 'tests/tooling/run.sh' '-v'
                $script:LastCommandExitCode = $LASTEXITCODE
            }
            finally {
                $ErrorActionPreference = $previousErrorAction
                Pop-Location
            }
        }
        'build-analyzers' { Invoke-Tooling @('security', '-Configuration', 'Release') }
        'coverage-changed' { Invoke-Tooling @('coverage-changed', '-ComparisonRef', $ResolvedBase) }
        'isolated-coverage' { Invoke-Tooling @('security', '-Configuration', 'Release', '-IncludeIsolatedCoverage') }
        'architecture' { Invoke-Tooling @('test', '-Configuration', 'Release', '-Target', 'src/SharpProof.Architecture.Tests/SharpProof.Architecture.Tests.csproj') }
        'fixed-semantic-edges' { Invoke-Tooling @('test', '-Configuration', 'Release', '-Target', 'tests/SharpProof.Fuzz.Tests/SharpProof.Fuzz.Tests.csproj', '-TestFilter', 'FullyQualifiedName~FrontendSemanticEdgeCaseTests') }
        'corpus' { Invoke-Tooling @('corpus', '-Configuration', 'Release') }
        'api-evidence' { Invoke-Tooling @('test', '-Configuration', 'Release', '-Target', 'SharpProof.ApiEvidence.Tests.slnf', '-TestFilter', 'FullyQualifiedName~DotnetApiInventoryTests|FullyQualifiedName~ApiSpecRuntimeOracleTests') }
        'packaging' {
            Invoke-Tooling @('test', '-Configuration', 'Release', '-Target', 'src/SharpProof.Package.IntegrationTests/SharpProof.Package.IntegrationTests.csproj', '-TestFilter', 'FullyQualifiedName~PackageLayoutSmokeTests')
            if ($script:LastCommandExitCode -ne 0) { return }
            Invoke-Tooling @('samples', '-Configuration', 'Release')
        }
        default {
            Invoke-CiLane -Lane $GateId
        }
    }
}

function Invoke-HostPreflight([string[]]$RemainingArgs) {
    $baseRef = ''
    $full = $false
    $planOnly = $false
    $noFetch = $false
    $allowStaleImage = $false
    $allowStaleBase = $false

    for ($i = 0; $i -lt $RemainingArgs.Count; $i++) {
        $token = $RemainingArgs[$i]
        switch ($token) {
            '--ci-parity' { Enable-CiParity }
            '-CiParity' { Enable-CiParity }
            '--clean-cache' { Enable-CleanCache }
            '-CleanCache' { Enable-CleanCache }
            '--base' {
                if ($i + 1 -ge $RemainingArgs.Count) { throw '--base requires a Git ref.' }
                $i++
                $baseRef = $RemainingArgs[$i]
            }
            '-BaseRef' {
                if ($i + 1 -ge $RemainingArgs.Count) { throw '-BaseRef requires a Git ref.' }
                $i++
                $baseRef = $RemainingArgs[$i]
            }
            '--full' { $full = $true }
            '-Full' { $full = $true }
            '--plan' { $planOnly = $true }
            '-PlanOnly' { $planOnly = $true }
            '--no-fetch' { $noFetch = $true }
            '-NoFetch' { $noFetch = $true }
            '--allow-stale-image' { $allowStaleImage = $true }
            '-AllowStaleImage' { $allowStaleImage = $true }
            '--allow-stale-base' { $allowStaleBase = $true }
            '-AllowStaleBase' { $allowStaleBase = $true }
            default {
                throw "Unknown preflight option '$token'. Supported: --base <ref> --full --plan --no-fetch --allow-stale-image --allow-stale-base --ci-parity --clean-cache"
            }
        }
    }

    $planParams = @{
        RepositoryRoot = $repositoryRoot
        Format         = 'Json'
    }
    if (-not [string]::IsNullOrWhiteSpace($baseRef)) { $planParams['BaseRef'] = $baseRef }
    if ($full) { $planParams['Full'] = $true }
    if ($noFetch) { $planParams['NoFetch'] = $true }

    $planJson = & (Join-Path $PSScriptRoot 'Get-SharpProofPreflightPlan.ps1') @planParams | Out-String
    $plan = $planJson | ConvertFrom-Json

    Write-Host "SharpProof preflight ($($plan.mode))"
    Write-Host "  Base ref:       $($plan.requestedBase) ($($plan.resolvedBase))"
    Write-Host "  Changed files:  $(@($plan.changedFiles).Count)"
    Write-Host "  Upstream drift: [$($plan.drift.severity)] $($plan.drift.message) (fetch: $($plan.drift.fetchStatus))"
    $selectedGates = @($plan.gates)
    if ($selectedGates.Count -eq 0) {
        Write-Host '  Selected gates: (none)'
    }
    else {
        Write-Host "  Selected gates: $($selectedGates.Count)"
        foreach ($gate in $selectedGates) {
            Write-Host "    - $($gate.id): $($gate.reason)"
        }
    }

    if ($planOnly) {
        $script:LastCommandExitCode = 0
        return
    }

    if ($plan.drift.severity -eq 'error') {
        if ($allowStaleBase) {
            [Console]::Error.WriteLine('WARNING: Proceeding past stale-base/corpus drift because --allow-stale-base was specified.')
        }
        else {
            [Console]::Error.WriteLine("Preflight blocked by upstream drift: $($plan.drift.message) (pass --allow-stale-base to override).")
            $script:LastCommandExitCode = 1
            return
        }
    }
    elseif ($plan.drift.severity -eq 'warning') {
        [Console]::Error.WriteLine("WARNING: $($plan.drift.message)")
    }

    if (-not $allowStaleImage) {
        if (-not (Test-HostImageFreshness)) {
            $script:LastCommandExitCode = 1
            return
        }
        Invoke-Tooling @('doctor')
        if ($script:LastCommandExitCode -ne 0) {
            [Console]::Error.WriteLine('Preflight blocked by tooling image freshness check (pass --allow-stale-image to override).')
            return
        }
    }

    if ($selectedGates.Count -eq 0) {
        Write-Host 'No changed files require additional gates. Pass --full to mirror all CI lanes.'
        $script:LastCommandExitCode = 0
        return
    }

    if ($full) {
        $coverageDir = Join-Path $repositoryRoot 'artifacts/coverage'
        if (Test-Path -LiteralPath $coverageDir) {
            Remove-Item -LiteralPath $coverageDir -Recurse -Force
        }
    }

    $script:UseHostPreflightManifest = $env:OS -eq 'Windows_NT' -and -not $full -and
    -not $script:CiParityEnabled -and $env:GITHUB_ACTIONS -ne 'true'
    $failedGates = New-Object 'System.Collections.Generic.List[string]'
    foreach ($gate in $selectedGates) {
        $gateId = [string]$gate.id
        Write-Host "::group::preflight:$gateId"
        Invoke-PreflightGate -GateId $gateId -ResolvedBase ([string]$plan.resolvedBase)
        Write-Host '::endgroup::'
        if ($script:LastCommandExitCode -ne 0) {
            $failedGates.Add($gateId)
        }
    }

    if ($failedGates.Count -gt 0) {
        [Console]::Error.WriteLine("Preflight failed gates: $($failedGates -join ' ')")
        $script:LastCommandExitCode = 1
        return
    }
    Write-Host "Preflight passed ($($selectedGates.Count) gate(s))."
    $script:LastCommandExitCode = 0
}

try {
    Get-Command git, docker -CommandType Application -ErrorAction Stop | Out-Null

    $position = 0
    while ($position -lt $ToolingArguments.Count) {
        $flag = $ToolingArguments[$position]
        if ($flag -eq '--ci-parity' -or $flag -eq '-CiParity') {
            Enable-CiParity
            $position++
        }
        elseif ($flag -eq '--clean-cache' -or $flag -eq '-CleanCache') {
            Enable-CleanCache
            $position++
        }
        elseif ($flag -eq '-Mode' -or $flag -eq '--mode') {
            if ($position + 1 -ge $ToolingArguments.Count) { throw "$flag requires auto, tooling, hybrid, or loop." }
            $position++
            $script:ExplicitMode = $ToolingArguments[$position]
            $position++
        }
        elseif ($flag -eq '-Storage' -or $flag -eq '--storage') {
            if ($position + 1 -ge $ToolingArguments.Count) { throw "$flag requires ext4 or ram." }
            $position++
            $script:ExplicitStorage = $ToolingArguments[$position]
            $position++
        }
        elseif ($flag -eq '-SharedNuGetCache' -or $flag -eq '--shared-nuget-cache') {
            $script:ExplicitSharedNuGetCache = $true
            $position++
        }
        elseif ($flag -eq '-NoSharedNuGetCache' -or $flag -eq '--no-shared-nuget-cache') {
            $script:ExplicitSharedNuGetCache = $false
            $position++
        }
        elseif ($flag -eq '-MsbuildMaxCpuCount' -or $flag -eq '--msbuild-max-cpu-count') {
            if ($position + 1 -ge $ToolingArguments.Count) { throw "$flag requires an integer from 0 to 256." }
            $position++
            $parsedCpu = 0
            if (-not [int]::TryParse($ToolingArguments[$position], [ref]$parsedCpu) -or $parsedCpu -lt 0 -or $parsedCpu -gt 256) {
                throw "$flag must be an integer from 0 to 256."
            }
            $script:ExplicitMsbuildMaxCpuCount = $parsedCpu
            $position++
        }
        elseif ($flag -eq '-Stop' -or $flag -eq '--stop') {
            $script:StopPersistent = $true
            $position++
        }
        else {
            break
        }
    }

    $commandArgs = @(if ($position -lt $ToolingArguments.Count) {
            $ToolingArguments[$position..($ToolingArguments.Count - 1)]
        }
        else {
            'doctor'
        })
    $command = $commandArgs[0]
    $rest = @(if ($commandArgs.Count -gt 1) { $commandArgs[1..($commandArgs.Count - 1)] })

    $workflowPlan = Get-SharpProofDevWorkflowPlan `
        -Command $command `
        -ExplicitMode $script:ExplicitMode `
        -EnvMode ([string]$env:SHARPPROOF_DEV_MODE) `
        -ExplicitStorage $script:ExplicitStorage `
        -EnvStorage ([string]$env:SHARPPROOF_DEV_STORAGE) `
        -ExplicitSharedNuGetCache $script:ExplicitSharedNuGetCache `
        -EnvSharedNuGetCache ([string]$env:SHARPPROOF_SHARED_NUGET_CACHE) `
        -ExplicitMsbuildMaxCpuCount $script:ExplicitMsbuildMaxCpuCount `
        -EnvMsbuildMaxCpuCount ([string]$env:SHARPPROOF_MSBUILD_MAX_CPU_COUNT) `
        -CiParity $script:CiParityEnabled `
        -CleanCache ($null -ne $script:CleanCacheSpec) `
        -IsGithubActions ($env:GITHUB_ACTIONS -ceq 'true') `
        -UpdateGolden ($env:SHARPPROOF_UPDATE_GOLDEN -ceq '1')

    $script:EffectiveSharedNuGetCache = [bool]$workflowPlan.SharedNuGetCache
    $script:EffectiveMsbuildMaxCpuCount = [int]$workflowPlan.MsbuildMaxCpuCount
    if ($script:EffectiveMsbuildMaxCpuCount -gt 0) {
        Set-ScopedEnv -Name 'SHARPPROOF_MSBUILD_MAX_CPU_COUNT' -Value ([string]$script:EffectiveMsbuildMaxCpuCount)
    }

    if ($script:StopPersistent) {
        [string[]]$servicesToStop = if ($script:ExplicitMode -in @('hybrid', 'loop')) {
            @($script:ExplicitMode)
        }
        elseif ($env:SHARPPROOF_DEV_MODE -in @('hybrid', 'loop')) {
            @([string]$env:SHARPPROOF_DEV_MODE)
        }
        else {
            @('loop', 'hybrid')
        }
        Stop-PersistentDevServices -Services $servicesToStop -Storage ([string]$workflowPlan.Storage) -SharedNuGet $script:EffectiveSharedNuGetCache
    }
    elseif ([string]$workflowPlan.Mode -in @('hybrid', 'loop')) {
        Invoke-PersistentDevMode `
            -Mode ([string]$workflowPlan.Mode) `
            -Storage ([string]$workflowPlan.Storage) `
            -SharedNuGet $script:EffectiveSharedNuGetCache `
            -MsbuildMaxCpuCount $script:EffectiveMsbuildMaxCpuCount `
            -CommandArgs $commandArgs
    }
    else {
        switch ($command) {
            '--list' {
                Write-Output (ConvertTo-Json -InputObject @(Get-SharpProofCiLanes) -Compress)
                $script:LastCommandExitCode = 0
            }
            '-List' {
                Write-Output (ConvertTo-Json -InputObject @(Get-SharpProofCiLanes) -Compress)
                $script:LastCommandExitCode = 0
            }
            'ci' { Invoke-HostCi -RemainingArgs $rest }
            'preflight' { Invoke-HostPreflight -RemainingArgs $rest }
            'doctor' { Invoke-HostDoctor -RemainingArgs $rest }
            'lint' { Invoke-Lint }
            'scan-image' { Invoke-ScanImage }
            'coverage-merge' {
                if ($rest.Count -eq 0) { Invoke-CoverageMerge }
                else { Invoke-Tooling (@('coverage-merge') + $rest) }
            }
            'coverage' {
                if ($rest.Count -eq 0) { Invoke-CoverageMerge }
                else { Invoke-Tooling (@('coverage') + $rest) }
            }
            { $_ -in @('worker-a4', 'worker-b', 'projects', 'gates-corpus-b', 'gates-shards', 'package-0', 'package-1', 'package-2', 'package-3', 'repository') } {
                Invoke-CiLane -Lane $command
            }
            'image' {
                $registry = [string]$env:SHARPPROOF_IMAGE_REGISTRY
                $pulled = $false
                if (-not [string]::IsNullOrWhiteSpace($registry) -and $env:SHARPPROOF_IMAGE_PUSH -ne '1') {
                    $pulled = Invoke-VerifiedImagePull -Registry $registry -Tag (Get-ToolingTreeTag) -Destination $toolingImage
                }
                if ($pulled) { $script:LastCommandExitCode = 0 } else { Invoke-BuildToolingImage }
            }
            'image-pull' {
                $registry = if (-not [string]::IsNullOrWhiteSpace($env:SHARPPROOF_IMAGE_REGISTRY)) {
                    $env:SHARPPROOF_IMAGE_REGISTRY
                }
                else {
                    'ghcr.io/alexyorke/sharpproof-tooling'
                }
                $pulled = Invoke-VerifiedImagePull -Registry $registry -Tag (Get-ToolingTreeTag) -Destination $toolingImage
                $script:LastCommandExitCode = if ($pulled) { 0 } else { 1 }
            }
            'tooling' {
                if ($rest.Count -eq 0) { throw 'tooling requires a subcommand.' }
                Invoke-Tooling -Arguments $rest
            }
            default {
                Invoke-Tooling -Arguments $commandArgs
            }
        }
    }
}
finally {
    if ($null -ne $script:CleanCacheSpec) {
        $previousErrorAction = $ErrorActionPreference
        $ErrorActionPreference = 'Continue'
        try {
            & docker volume rm -f ([string]$script:CleanCacheSpec.NuGetVolume) ([string]$script:CleanCacheSpec.DotNetVolume) 2>$null | Out-Null
        }
        finally {
            $ErrorActionPreference = $previousErrorAction
        }
    }
    Restore-ScopedEnv
}
exit $script:LastCommandExitCode
