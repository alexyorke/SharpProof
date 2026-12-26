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
$lintImage = "${project}-lint:local"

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
    $lsOutput = (& git -C $repositoryRoot ls-files --stage eng/container | Out-String).Replace("`r`n", "`n")
    $bytes = [Text.Encoding]::UTF8.GetBytes($lsOutput)
    $sha = [Security.Cryptography.SHA256]::Create()
    try {
        return ([BitConverter]::ToString($sha.ComputeHash($bytes))).Replace('-', '').ToLowerInvariant()
    }
    finally {
        $sha.Dispose()
    }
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

function Write-HostLoopSourceManifest([string]$RootPath, [string]$DestinationPath) {
    $manifestDirectory = Split-Path -Parent $DestinationPath
    [IO.Directory]::CreateDirectory($manifestDirectory) | Out-Null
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
        [IO.File]::WriteAllBytes($DestinationPath, $allBytes.ToArray())
    }
    finally {
        $allBytes.Dispose()
    }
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
            Write-HostLoopSourceManifest -RootPath $repositoryRoot -DestinationPath $manifestHostPath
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

function Invoke-BuildLintImage {
    $previousErrorAction = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try {
        $lintCache = [string]$env:SHARPPROOF_LINT_CACHE
        $lintContext = @()
        if (-not [string]::IsNullOrWhiteSpace($lintCache)) {
            $payloadTar = Join-Path $lintCache 'payload/lint-payload.tar'
            if (-not (Test-Path -LiteralPath $payloadTar -PathType Leaf)) {
                if (Test-Path -LiteralPath $lintCache) {
                    Remove-Item -LiteralPath $lintCache -Recurse -Force
                }
                [IO.Directory]::CreateDirectory($lintCache) | Out-Null
                $cacheHost = ConvertTo-SharpProofDockerHostPath -Path $lintCache
                & docker buildx build --platform linux/amd64 --file (Join-Path $repositoryRoot 'eng/lint/Dockerfile') --target lint-payload `
                    --output "type=local,dest=$cacheHost" --build-context "canonical_tooling=docker-image://$toolingImage" `
                    --progress plain $repositoryRoot
                if ($LASTEXITCODE -ne 0) {
                    $script:LastCommandExitCode = $LASTEXITCODE
                    return
                }
            }
            $cacheHost = ConvertTo-SharpProofDockerHostPath -Path $lintCache
            $lintContext = @('--build-context', "lint-payload=$cacheHost")
        }
        $buildArgs = @('buildx', 'build', '--platform', 'linux/amd64', '--file', (Join-Path $repositoryRoot 'eng/lint/Dockerfile'),
            '--target', 'lint', '--load', '--tag', $lintImage, '--build-context', "canonical_tooling=docker-image://$toolingImage") + $lintContext + @('--progress', 'plain', $repositoryRoot)
        & docker @buildArgs
        $script:LastCommandExitCode = $LASTEXITCODE
    }
    finally {
        $ErrorActionPreference = $previousErrorAction
    }
}

function Invoke-Lint {
    Invoke-BuildLintImage
    if ($script:LastCommandExitCode -ne 0) { return }
    $extraEnv = @()
    if (-not [string]::IsNullOrWhiteSpace($env:GITHUB_TOKEN)) {
        $extraEnv += 'GITHUB_TOKEN'
    }
    Invoke-ComposeRun -Service 'lint' -ComposeOverrides @('eng/ci/compose.prebuilt-lint.yaml') -ExtraEnvironment $extraEnv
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
            $bash = Find-HostBash
            Push-Location $repositoryRoot
            $previousErrorAction = $ErrorActionPreference
            $ErrorActionPreference = 'Continue'
            try {
                & $bash './ci.sh' $GateId
                $script:LastCommandExitCode = $LASTEXITCODE
            }
            finally {
                $ErrorActionPreference = $previousErrorAction
                Pop-Location
            }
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
        $servicesToStop = if ($script:ExplicitMode -in @('hybrid', 'loop')) {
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
            'preflight' { Invoke-HostPreflight -RemainingArgs $rest }
            'doctor' { Invoke-HostDoctor -RemainingArgs $rest }
            'lint' { Invoke-Lint }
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
            'lint-image' {
                Invoke-BuildLintImage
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
