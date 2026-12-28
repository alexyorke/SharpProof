param(
    [Parameter(Mandatory = $true)]
    [string]$Path,

    [switch]$IncludeSha256
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'SharpProof.PEMetadata.psm1') -Force
Write-Output (Get-SharpProofAssemblyPayloadIdentity -Path $Path -IncludeSha256:$IncludeSha256)
