param(
    [Parameter(Mandatory = $true)]
    [string]$Path,

    [switch]$IncludeSha256
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
Import-Module (Join-Path $PSScriptRoot 'SharpProof.PEMetadata.psm1') -Force
$mvid = Get-SharpProofModuleVersionId -Path $Path
if ($IncludeSha256) {
    $hash = (Get-FileHash -LiteralPath $Path -Algorithm SHA256).Hash
    Write-Output "${hash}:${mvid}"
}
else {
    Write-Output $mvid
}
