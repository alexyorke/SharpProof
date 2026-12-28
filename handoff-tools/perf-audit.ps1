param([string]$Sources = '', [int]$Workers = 6, [int]$OneFramework = 0, [string]$Tree = (Get-Location).Path, [string]$Project = 'sp-struct-field-stores', [string]$GitName = 'PurelySharp', [string[]]$ExtraEnv = @())
# The 100-repository audit, or a subset, from a linked worktree (run from its directory), with the knobs used to measure:
#   -Sources 'a,b,c'  repositories (see audit-sample.txt)   -Workers N   -OneFramework 1   -ExtraEnv 'NAME=value'
$ErrorActionPreference = 'Stop'
Set-Location $Tree
$env:COMPOSE_PROJECT_NAME = $Project
$env:SHARPPROOF_TOOLING_IMAGE = 'sp-tuple-tooling:local'
$gitDir = (git rev-parse --absolute-git-dir).Replace('\', '/')
if ($gitDir -ne "C:/w/PurelySharp/.git/worktrees/$GitName") { throw "Check the linked worktree Git path first: $gitDir" }
$pointer = Join-Path $env:TEMP "$Project.git"
[IO.File]::WriteAllText($pointer, "gitdir: /git-common/worktrees/$GitName`n", [Text.UTF8Encoding]::new($false))
$mounts = @('--volume', 'C:/w/PurelySharp/.git:/git-common:ro', '--volume', "${pointer}:/workspace/SharpProof/.git:ro")
$envs = @('--env', "SHARPPROOF_OSS_AUDIT_PARALLELISM=$Workers")
foreach ($e in $ExtraEnv) { $envs += @('--env', $e) }
if ($OneFramework -eq 1) { $envs += @('--env', 'SHARPPROOF_OSS_AUDIT_ONE_FRAMEWORK=1') }
$args2 = @('oss-audit')
if ($Sources) { $args2 += @('-OssSource', $Sources) }
$sw = [Diagnostics.Stopwatch]::StartNew()
docker compose run --rm @mounts --volume sp-oss-corpus:/workspace/SharpProof/artifacts/oss-audit:ro @envs tooling @args2
"exit=$LASTEXITCODE elapsed=$([int]$sw.Elapsed.TotalSeconds)s"
exit $LASTEXITCODE
