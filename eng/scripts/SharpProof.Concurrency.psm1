Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

function Get-SharpProofConcurrencyLeaseDirectory {
    [CmdletBinding()]
    param()

    $configured = [Environment]::GetEnvironmentVariable(
        'SHARPPROOF_CONCURRENCY_LEASE_DIR',
        [EnvironmentVariableTarget]::Process)
    if (-not [string]::IsNullOrWhiteSpace($configured)) {
        return $configured
    }
    return '/run/sharpproof-leases'
}

function Test-SharpProofConcurrencyCoordinationEnabled {
    [CmdletBinding()]
    param(
        [AllowEmptyString()]
        [string]$LeaseDirectory = ''
    )

    if (-not $IsLinux) {
        return $false
    }
    if ([Environment]::GetEnvironmentVariable('GITHUB_ACTIONS', [EnvironmentVariableTarget]::Process) -ceq 'true') {
        return $false
    }
    if ([Environment]::GetEnvironmentVariable('SHARPPROOF_CONCURRENCY_LEASE', [EnvironmentVariableTarget]::Process) -ceq '0') {
        return $false
    }
    $resolvedDir = if (-not [string]::IsNullOrWhiteSpace($LeaseDirectory)) {
        $LeaseDirectory
    }
    else {
        Get-SharpProofConcurrencyLeaseDirectory
    }
    return Test-Path -LiteralPath $resolvedDir -PathType Container
}

function Initialize-SharpProofFlockLeaseProbe {
    if ($null -eq ('SharpProof.Automation.FlockLeaseProbe' -as [type])) {
        Add-Type -TypeDefinition @"
using System;
using System.IO;
using System.Runtime.InteropServices;

namespace SharpProof.Automation
{
    public static class FlockLeaseProbe
    {
        private const int O_RDONLY = 0;
        private const int LOCK_EX = 2;
        private const int LOCK_NB = 4;
        private const int LOCK_UN = 8;

        [DllImport("libc", SetLastError = true)]
        private static extern int open(string pathname, int flags);

        [DllImport("libc", SetLastError = true)]
        private static extern int close(int fd);

        [DllImport("libc", SetLastError = true)]
        private static extern int flock(int fd, int operation);

        public static int CountLockedSlots(string directory, string kind, int maxSlots)
        {
            if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory) || maxSlots < 1)
            {
                return 0;
            }
            int locked = 0;
            for (int slot = 0; slot < maxSlots; slot++)
            {
                string path = Path.Combine(directory, kind + "-" + slot.ToString("D2", System.Globalization.CultureInfo.InvariantCulture) + ".lock");
                if (!File.Exists(path))
                {
                    continue;
                }
                int fd = open(path, O_RDONLY);
                if (fd < 0)
                {
                    continue;
                }
                try
                {
                    int rc = flock(fd, LOCK_EX | LOCK_NB);
                    if (rc != 0)
                    {
                        locked++;
                    }
                    else
                    {
                        flock(fd, LOCK_UN);
                    }
                }
                finally
                {
                    close(fd);
                }
            }
            return locked;
        }
    }
}
"@
    }
}

function Get-SharpProofActiveLeaseCount {
    [CmdletBinding()]
    param(
        [ValidateSet('job', 'restore')]
        [string]$Kind = 'job',

        [AllowEmptyString()]
        [string]$LeaseDirectory = '',

        [ValidateRange(1, 256)]
        [int]$MaxSlots = 32
    )

    if (-not $IsLinux) {
        return 0
    }
    $resolvedDir = if (-not [string]::IsNullOrWhiteSpace($LeaseDirectory)) {
        $LeaseDirectory
    }
    else {
        Get-SharpProofConcurrencyLeaseDirectory
    }
    if (-not (Test-Path -LiteralPath $resolvedDir -PathType Container)) {
        return 0
    }
    Initialize-SharpProofFlockLeaseProbe
    return [SharpProof.Automation.FlockLeaseProbe]::CountLockedSlots($resolvedDir, $Kind, $MaxSlots)
}

function Get-SharpProofEffectiveProcessorCount {
    [CmdletBinding()]
    param(
        [ValidateRange(1, 1024)]
        [int]$VisibleProcessors = [Environment]::ProcessorCount,

        [AllowEmptyString()]
        [string]$LeaseDirectory = ''
    )

    if (-not (Test-SharpProofConcurrencyCoordinationEnabled -LeaseDirectory $LeaseDirectory)) {
        return $VisibleProcessors
    }
    $active = Get-SharpProofActiveLeaseCount -Kind 'job' -LeaseDirectory $LeaseDirectory
    if ($active -le 1) {
        return $VisibleProcessors
    }
    return [Math]::Max(1, [int][Math]::Floor($VisibleProcessors / [double]$active))
}

function Get-SharpProofDynamicMsBuildMaxCpuCount {
    [CmdletBinding()]
    param(
        [ValidateRange(1, 1024)]
        [int]$VisibleProcessors = [Environment]::ProcessorCount,

        [int]$ActiveLeases = -1,

        [AllowEmptyString()]
        [string]$LeaseDirectory = ''
    )

    foreach ($overrideVar in @('SHARPPROOF_MSBUILD_MAX_CPU_COUNT', 'SHARPPROOF_MSBUILD_MAXCPUCOUNT', 'SHARPPROOF_TEST_PROJECT_PARALLELISM')) {
        $rawOverride = [Environment]::GetEnvironmentVariable($overrideVar, [EnvironmentVariableTarget]::Process)
        if (-not [string]::IsNullOrWhiteSpace($rawOverride)) {
            $parsed = 0
            if ([int]::TryParse($rawOverride, [Globalization.NumberStyles]::None, [Globalization.CultureInfo]::InvariantCulture, [ref]$parsed) -and $parsed -ge 1) {
                return [Math]::Min($VisibleProcessors, $parsed)
            }
        }
    }

    if ($ActiveLeases -lt 0) {
        if (-not (Test-SharpProofConcurrencyCoordinationEnabled -LeaseDirectory $LeaseDirectory)) {
            return $null
        }
        $ActiveLeases = Get-SharpProofActiveLeaseCount -Kind 'job' -LeaseDirectory $LeaseDirectory
    }
    if ($ActiveLeases -le 1) {
        return [Math]::Min($VisibleProcessors, 16)
    }
    return [Math]::Max(1, [int][Math]::Floor($VisibleProcessors / [double]$ActiveLeases))
}

function Add-SharpProofDynamicMsBuildArguments {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [AllowEmptyCollection()]
        [string[]]$Arguments,

        [AllowEmptyString()]
        [string]$LeaseDirectory = ''
    )

    $builder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
    foreach ($argument in $Arguments) {
        $builder.Add($argument)
    }
    if ($builder.Count -eq 0) {
        return , $builder.ToImmutable()
    }
    $subcommand = $builder[0]
    if ($subcommand -notin @('build', 'pack', 'publish')) {
        return , $builder.ToImmutable()
    }
    $hasMaxCpu = $false
    foreach ($argument in $builder) {
        if ($argument -match '^[-/](?:m|maxcpucount)(?:[:=].*)?$') {
            $hasMaxCpu = $true
            break
        }
    }
    if ($hasMaxCpu) {
        return , $builder.ToImmutable()
    }
    $maxCpu = Get-SharpProofDynamicMsBuildMaxCpuCount -LeaseDirectory $LeaseDirectory
    if ($null -ne $maxCpu) {
        $builder.Add("/m:$maxCpu")
    }
    return , $builder.ToImmutable()
}

function Add-SharpProofNUnitWorkerArguments {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [AllowEmptyCollection()]
        [string[]]$Arguments,

        [ValidateRange(1, 256)]
        [int]$Workers = 1
    )

    $builder = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
    foreach ($argument in $Arguments) {
        $builder.Add($argument)
    }
    if ($builder.Count -eq 0) {
        return , $builder.ToImmutable()
    }
    $subcommand = $builder[0]
    if ($subcommand -notin @('vstest', 'test')) {
        return , $builder.ToImmutable()
    }
    foreach ($argument in $builder) {
        if ($argument -like 'NUnit.NumberOfTestWorkers=*' -or
            $argument -ieq '/ListFullyQualifiedTests' -or
            $argument -ieq '--list-tests' -or
            $argument -ieq '-t') {
            return , $builder.ToImmutable()
        }
    }
    if (-not ($builder -contains '--')) {
        $builder.Add('--')
    }
    $builder.Add("NUnit.NumberOfTestWorkers=$Workers")
    return , $builder.ToImmutable()
}

function Get-SharpProofDynamicWaveParallelism {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory = $true)]
        [ValidateRange(1, 1024)]
        [int]$BaseParallelism,

        [ValidateRange(1, 1024)]
        [int]$VisibleProcessors = [Environment]::ProcessorCount,

        [AllowEmptyString()]
        [string]$LeaseDirectory = ''
    )

    foreach ($overrideVar in @('SHARPPROOF_SEMANTIC_TEST_PARALLELISM', 'SHARPPROOF_TEST_PROJECT_PARALLELISM')) {
        $rawOverride = [Environment]::GetEnvironmentVariable($overrideVar, [EnvironmentVariableTarget]::Process)
        if (-not [string]::IsNullOrWhiteSpace($rawOverride)) {
            return $BaseParallelism
        }
    }
    if (-not (Test-SharpProofConcurrencyCoordinationEnabled -LeaseDirectory $LeaseDirectory)) {
        return $BaseParallelism
    }
    $active = Get-SharpProofActiveLeaseCount -Kind 'job' -LeaseDirectory $LeaseDirectory
    if ($active -le 1) {
        return $BaseParallelism
    }
    $fairShare = [Math]::Max(1, [int][Math]::Floor($VisibleProcessors / [double]$active))
    return [Math]::Min($BaseParallelism, $fairShare)
}

Export-ModuleMember -Function @(
    'Get-SharpProofConcurrencyLeaseDirectory',
    'Test-SharpProofConcurrencyCoordinationEnabled',
    'Get-SharpProofActiveLeaseCount',
    'Get-SharpProofEffectiveProcessorCount',
    'Get-SharpProofDynamicMsBuildMaxCpuCount',
    'Add-SharpProofDynamicMsBuildArguments',
    'Add-SharpProofNUnitWorkerArguments',
    'Get-SharpProofDynamicWaveParallelism')
