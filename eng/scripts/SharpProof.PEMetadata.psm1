Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-SharpProofMetadataModuleVersionId {
    param(
        [Parameter(Mandatory = $true)]
        [System.Reflection.Metadata.MetadataReader]$Reader
    )

    $module = $Reader.GetModuleDefinition()
    $mvid = $Reader.GetGuid($module.Mvid)
    if ($mvid -eq [Guid]::Empty) {
        throw 'The portable executable has an empty module version ID.'
    }
    return $mvid.ToString('D')
}

function Get-SharpProofAssemblyPayloadIdentity {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path,

        [switch]$IncludeSha256
    )

    $resolved = [IO.Path]::GetFullPath($Path)
    $stream = [IO.FileStream]::new(
        $resolved,
        [IO.FileMode]::Open,
        [IO.FileAccess]::Read,
        [IO.FileShare]::ReadWrite)
    try {
        $peReader = [Reflection.PortableExecutable.PEReader]::new(
            $stream,
            [Reflection.PortableExecutable.PEStreamOptions]::LeaveOpen)
        try {
            if (-not $peReader.HasMetadata) {
                throw "The portable executable has no metadata: $resolved"
            }
            $metadata = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader(
                $peReader)
            $mvid = Get-SharpProofMetadataModuleVersionId -Reader $metadata
        }
        finally {
            $peReader.Dispose()
        }

        if (-not $IncludeSha256) {
            return $mvid
        }

        $stream.Position = 0
        $algorithm = [Security.Cryptography.SHA256]::Create()
        try {
            $hash = [Convert]::ToHexString($algorithm.ComputeHash($stream))
        }
        finally {
            $algorithm.Dispose()
        }

        return "${hash}:${mvid}"
    }
    finally {
        $stream.Dispose()
    }
}

function Get-SharpProofModuleVersionId {
    param(
        [Parameter(Mandatory = $true)]
        [string]$Path
    )

    return Get-SharpProofAssemblyPayloadIdentity -Path $Path
}

Export-ModuleMember -Function Get-SharpProofModuleVersionId,
Get-SharpProofMetadataModuleVersionId,
Get-SharpProofAssemblyPayloadIdentity
