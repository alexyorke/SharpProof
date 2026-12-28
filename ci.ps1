$ErrorActionPreference = 'Stop'
& (Join-Path $PSScriptRoot 'eng/scripts/Invoke-SharpProof.ps1') @args
exit $LASTEXITCODE
