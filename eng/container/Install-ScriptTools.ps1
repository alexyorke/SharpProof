[CmdletBinding()]
param(
    [Parameter(Mandatory)]
    [string]$CatalogPath,
    [string]$DestinationRoot = '/usr/local'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$catalog = Get-Content -LiteralPath $CatalogPath -Raw | ConvertFrom-Json
$tools = $catalog.scriptTools
$temporaryRoot = Join-Path ([IO.Path]::GetTempPath()) ('sharpproof-script-tools-' + [Guid]::NewGuid().ToString('N'))
[void][IO.Directory]::CreateDirectory($temporaryRoot)
$binaryRoot = Join-Path $DestinationRoot 'bin'
[void][IO.Directory]::CreateDirectory($binaryRoot)
function Save-ToolArchive([string]$Uri, [string]$Destination) {
    # Tool hosts can return transient gateway errors during image builds. Each attempt is a new
    # request. Invoke-WebRequest's own -MaximumRetryCount resends one request message, which fails
    # on the retry with "The request message was already sent".
    for ($attempt = 1; ; $attempt++) {
        try {
            Invoke-WebRequest -Uri $Uri -OutFile $Destination -ConnectionTimeoutSeconds 30 -OperationTimeoutSeconds 300
            return
        }
        catch {
            if ($attempt -ge 4) { throw }
            Start-Sleep -Seconds 5
        }
    }
}

try {
    foreach ($name in @('psscriptAnalyzer', 'shellcheck', 'goCompiler')) {
        $tool = $tools.$name
        $download = Join-Path $temporaryRoot $name
        Save-ToolArchive -Uri $tool.url -Destination $download
        if ((Get-FileHash -LiteralPath $download -Algorithm SHA256).Hash -ine $tool.sha256) {
            throw "Downloaded $name does not match its pinned SHA256."
        }
        switch ($name) {
            'psscriptAnalyzer' {
                $moduleRoot = Join-Path $DestinationRoot "share/powershell/Modules/PSScriptAnalyzer/$($tool.version)"
                [IO.Compression.ZipFile]::ExtractToDirectory($download, $moduleRoot)
                Import-Module (Join-Path $moduleRoot 'PSScriptAnalyzer.psd1') -RequiredVersion $tool.version -Force
            }
            'shellcheck' {
                & tar -xJf $download -C $temporaryRoot
                if ($LASTEXITCODE -ne 0) { throw 'Cannot extract ShellCheck.' }
                Copy-Item -LiteralPath (Join-Path $temporaryRoot "shellcheck-v$($tool.version)/shellcheck") -Destination $binaryRoot
            }
            'goCompiler' {
                # The upstream shfmt executable embeds an older Go standard library.
                # Keep the compiler and both caches in the disposable build directory.
                & tar -xzf $download -C $temporaryRoot
                if ($LASTEXITCODE -ne 0) { throw 'Cannot extract Go.' }
                $go = Join-Path $temporaryRoot 'go/bin/go'
                $settings = @('GOTOOLCHAIN=local', 'CGO_ENABLED=0', 'GOFLAGS=-modcacherw', 'GOPROXY=https://proxy.golang.org',
                    "GOPATH=$temporaryRoot/modules", "GOCACHE=$temporaryRoot/cache", "GOBIN=$binaryRoot")
                $version = "v$($tools.shfmt.version)"
                $module = & env @settings $go mod download -json "mvdan.cc/sh/v3@$version" | ConvertFrom-Json
                if ($LASTEXITCODE -ne 0 -or (Get-FileHash -LiteralPath $module.Zip -Algorithm SHA256).Hash -ine $tools.shfmt.moduleSha256) {
                    throw 'Cannot verify the pinned shfmt module.'
                }
                & env @settings $go install -trimpath "mvdan.cc/sh/v3/cmd/shfmt@$version"
                if ($LASTEXITCODE -ne 0) { throw 'Cannot build shfmt.' }
                $builtWith = & env @settings $go version (Join-Path $binaryRoot 'shfmt')
                if ($LASTEXITCODE -ne 0 -or $builtWith -cnotlike "*: go$($tool.version)") { throw 'Unexpected Go version in shfmt.' }
            }
        }
    }
    & chmod 755 (Join-Path $binaryRoot 'shellcheck') (Join-Path $binaryRoot 'shfmt')
    if ($LASTEXITCODE -ne 0) { throw 'Cannot set script-tool executable permissions.' }
    & (Join-Path $binaryRoot 'shellcheck') --version
    if ($LASTEXITCODE -ne 0) { throw 'ShellCheck installation failed.' }
    $installed = & (Join-Path $binaryRoot 'shfmt') --version
    if ($LASTEXITCODE -ne 0 -or $installed -cne "v$($tools.shfmt.version)") { throw 'shfmt installation failed.' }
}
finally {
    # Only the explicitly created download directory is disposable.
    $resolvedTemporary = [IO.Path]::GetFullPath($temporaryRoot)
    if (-not $resolvedTemporary.StartsWith(
            (Join-Path ([IO.Path]::GetTempPath()) 'sharpproof-script-tools-'), [StringComparison]::Ordinal)) {
        throw 'Invalid script-tool temporary directory.'
    }
    Remove-Item -LiteralPath $resolvedTemporary -Recurse -Force
}
