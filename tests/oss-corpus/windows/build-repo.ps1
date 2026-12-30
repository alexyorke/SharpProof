# Clones one corpus repository at a shallow depth and builds it with the SDK its global.json asks for.
# Writes one JSON object to stdout so the host can capture it with `vagrant winrm -c`.
#
# Example (inside the guest):
#   C:\oss\build-repo.ps1 -Name TestStack.White -Repo TestStack/White
# -Repo takes owner/name and builds the HTTPS URL. -Url can replace it for a non-GitHub source.
param(
    [Parameter(Mandatory)] [string] $Name,
    [string] $Repo = '',
    [string] $Url = '',
    [string] $Target = '',
    # Extra MSBuild properties for restore and build, for example -p:FrameworkPathOverride=<reference assemblies>.
    [string[]] $MsBuildArgs = @()
)

if (-not $Url) {
    if (-not $Repo) { throw 'Pass -Repo owner/name or -Url.' }
    $Url = 'https://' + 'github.com/' + $Repo + '.git'
}

$ErrorActionPreference = 'Continue'
$root = 'C:\oss'
$sdkRoot = "$root\sdk"
$repo = "$root\repos\$Name"
$log = "$root\results\$Name.log"
$env:DOTNET_ROOT = $sdkRoot
$env:Path = "$sdkRoot;$env:Path"
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
$env:DOTNET_NOLOGO = '1'
$started = Get-Date

function Write-Result([hashtable] $Result) {
    $Result | ConvertTo-Json -Depth 5 -Compress
}

if (Test-Path $repo) { Remove-Item -Recurse -Force $repo }
git clone --depth 1 --quiet $Url $repo 2>&1 | Out-File -FilePath $log -Encoding utf8
if ($LASTEXITCODE -ne 0) {
    Write-Result @{ name = $Name; status = 'clone_failed'; exit = $LASTEXITCODE }
    exit 0
}

$pin = $null
$globalJson = Join-Path $repo 'global.json'
if (Test-Path $globalJson) {
    $pin = (Get-Content $globalJson -Raw | ConvertFrom-Json).sdk.version
}
if ($pin) {
    & "$root\dotnet-install.ps1" -Version $pin -InstallDir $sdkRoot -NoPath 2>&1 | Out-File -FilePath $log -Append -Encoding utf8
}

if (-not $Target) {
    $candidates = @(Get-ChildItem -Path $repo -Recurse -File -Include *.slnx, *.sln -ErrorAction SilentlyContinue |
            Sort-Object { $_.FullName.Length })
    if ($candidates.Count -eq 0) {
        $candidates = @(Get-ChildItem -Path $repo -Recurse -File -Include *.csproj -ErrorAction SilentlyContinue |
                Sort-Object { $_.FullName.Length })
    }
    if ($candidates.Count -eq 0) {
        Write-Result @{ name = $Name; status = 'no_project_found'; sdk_pin = $pin }
        exit 0
    }
    $Target = $candidates[0].FullName
}
else {
    $Target = Join-Path $repo $Target
}

$sdkVersion = (& dotnet --version 2>$null)
$restore = & dotnet restore $Target @MsBuildArgs 2>&1
$restoreExit = $LASTEXITCODE
$restore | Out-File -FilePath $log -Append -Encoding utf8

$build = & dotnet build $Target -c Release --no-restore --nologo @MsBuildArgs 2>&1
$buildExit = $LASTEXITCODE
$build | Out-File -FilePath $log -Append -Encoding utf8

$errors = @($build | ForEach-Object { "$_" } | Select-String -Pattern ' error ' | Select-Object -First 5 | ForEach-Object { $_.Line.Trim() })
Write-Result @{
    name          = $Name
    target        = $Target.Replace($repo, '').TrimStart('\')
    sdk_pin       = $pin
    sdk_used      = $sdkVersion
    restore_exit  = $restoreExit
    build_exit    = $buildExit
    status        = $(if ($buildExit -eq 0) { 'built' } else { 'build_failed' })
    seconds       = [math]::Round(((Get-Date) - $started).TotalSeconds)
    sample_errors = $errors
    log           = $log
}
