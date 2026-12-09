# Provisions the Windows build guest once: git, Chocolatey, and the .NET SDK channels used by
# corpus repositories. Safe to re-run; installs are skipped when already present.
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12

$root = 'C:\oss'
New-Item -ItemType Directory -Force -Path "$root\sdk", "$root\repos", "$root\results" | Out-Null

if (-not (Get-Command choco -ErrorAction SilentlyContinue)) {
    Set-ExecutionPolicy Bypass -Scope Process -Force
    & ([scriptblock]::Create((New-Object System.Net.WebClient).DownloadString('https://community.chocolatey.org/install.ps1')))
}
$env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')
if (-not (Get-Command git -ErrorAction SilentlyContinue)) {
    choco install git -y --no-progress
    $env:Path = [Environment]::GetEnvironmentVariable('Path', 'Machine') + ';' + [Environment]::GetEnvironmentVariable('Path', 'User')
}

# .NET Framework targeting packs. Windows ships no reference assemblies for older frameworks, so
# .NET Framework projects (v4.5 and later) fail with MSB3644 unless a developer pack is installed.
foreach ($pack in @('netfx-4.0.3-devpack', 'netfx-4.5.1-devpack', 'netfx-4.8-devpack')) {
    choco install $pack -y --no-progress
}

Invoke-WebRequest -UseBasicParsing -Uri 'https://dot.net/v1/dotnet-install.ps1' -OutFile "$root\dotnet-install.ps1"
foreach ($channel in @('8.0', '9.0', '10.0', '11.0')) {
    try {
        & "$root\dotnet-install.ps1" -Channel $channel -InstallDir "$root\sdk" -NoPath
        Write-Output "installed .NET SDK channel $channel"
    }
    catch {
        Write-Output "could not install .NET SDK channel ${channel}: $($_.Exception.Message)"
    }
}
Write-Output 'provisioning finished'
