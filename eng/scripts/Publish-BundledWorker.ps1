#!/usr/bin/env pwsh
<#
.SYNOPSIS
    Publishes a reproducible, compressed single-file self-contained SharpProof.Worker
    binary for zero-dependency fallback on classic Full/Mono MSBuild hosts without a
    host .NET runtime installed.
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)]
    [ValidateSet('win-x64', 'win-arm64', 'win-x86', 'linux-x64', 'linux-arm64', 'linux-musl-x64', 'linux-musl-arm64', 'osx-x64', 'osx-arm64')]
    [string]$RuntimeIdentifier,

    [string]$OutputDirectory = "artifacts/standalone/$RuntimeIdentifier",

    [ValidateSet('Debug', 'Release')]
    [string]$Configuration = 'Release'
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

$repoRoot = Split-Path -Parent (Split-Path -Parent $PSScriptRoot)
$workerProject = Join-Path $repoRoot 'src/SharpProof.Worker/SharpProof.Worker.csproj'
$resolvedOutput = [System.IO.Path]::GetFullPath($OutputDirectory)

$publishArgs = @(
    'publish', $workerProject,
    '-c', $Configuration,
    '-f', 'net8.0',
    '-r', $RuntimeIdentifier,
    '--self-contained', 'true',
    '-p:PublishSingleFile=true',
    '-p:PublishTrimmed=true',
    '-p:EnableCompressionInSingleFile=true',
    '-p:DebugType=none',
    '-p:DebugSymbols=false',
    '-p:Deterministic=true',
    '-o', $resolvedOutput
)

& dotnet @publishArgs
if ($LASTEXITCODE -ne 0) {
    throw "Publishing zero-dependency SharpProof.Worker for $RuntimeIdentifier failed with exit code $LASTEXITCODE."
}
Write-Output "Published zero-dependency SharpProof.Worker ($RuntimeIdentifier) to $resolvedOutput"
