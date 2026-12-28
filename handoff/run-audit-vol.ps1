# The 100-repository audit, reading the corpus from the sp-oss-corpus volume
# (fill-corpus-volume.sh).
param(
    [Parameter(Mandatory)] [string] $Worktree,
    [Parameter(Mandatory)] [string] $Tag,
    [string] $Sources = '',
    [string] $DotnetEnv = '',
    # The checkout whose artifacts\oss-audit-report is the baseline to compare with.
    [string] $Session = 'C:\w\PurelySharp\.claude\worktrees\oss-csharp-submodules'
)
$ErrorActionPreference = 'Continue'
# Put this script beside the worktree it audits, or pass the worktree's path.
$dev = if ([IO.Path]::IsPathRooted($Worktree)) { $Worktree } else { Join-Path $PSScriptRoot $Worktree }
Set-Location $dev

# Same worktree Git mounts as eng/scripts/Invoke-SharpProof.ps1, plus the
# session worktree's extractions and its master report as the baseline.
$common = (Resolve-Path -LiteralPath (git -C $dev rev-parse --path-format=absolute --git-common-dir)).Path
$gitDirectory = (Resolve-Path -LiteralPath (git -C $dev rev-parse --absolute-git-dir)).Path
$relative = $gitDirectory.Substring($common.TrimEnd('\').Length + 1).Replace('\', '/')
$pointer = [IO.Path]::GetTempFileName()
[IO.File]::WriteAllText($pointer, "gitdir: /git-common/$relative`n", [Text.UTF8Encoding]::new($false))
$samplerLog = Join-Path $PSScriptRoot "memory-$Tag.log"
$sampler = Start-Job -ScriptBlock {
    $log = $using:samplerLog
    $name = $using:Worktree
    Set-Content -LiteralPath $log -Value 'time container memory cpu'
    while ($true) {
        $stats = docker stats --no-stream --format '{{.Name}} {{.MemUsage}} {{.CPUPerc}}' 2>$null |
            Where-Object { $_ -like "$name-*" }
        foreach ($line in $stats) { Add-Content -LiteralPath $log -Value "$(Get-Date -Format HH:mm:ss) $line" }
        Start-Sleep -Seconds 60
    }
}
try {
    $environmentArguments = @(if ($DotnetEnv) { $DotnetEnv -split ';' | ForEach-Object { '--env', $_ } })
    $sourceArguments = @(if ($Sources) { '-OssSource', $Sources })
    docker compose --project-directory $dev run --rm `
        --volume "${common}:/git-common:ro" `
        --volume "${pointer}:/workspace/SharpProof/.git:ro" `
        --volume "sp-oss-corpus:/workspace/SharpProof/artifacts/oss-audit:ro" `
        --volume "$Session\artifacts\oss-audit-report:/workspace/SharpProof/artifacts/oss-audit-baseline:ro" `
        @environmentArguments `
        tooling oss-audit @sourceArguments *> "$PSScriptRoot\audit-$Tag.log"
    "oss-audit EXIT $LASTEXITCODE $(Get-Date -Format o)"
}
finally {
    Remove-Item -LiteralPath $pointer -Force
    Stop-Job $sampler
    Remove-Job $sampler
}
