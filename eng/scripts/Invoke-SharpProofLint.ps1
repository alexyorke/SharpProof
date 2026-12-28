[CmdletBinding()]
param(
    [ValidateSet('All', 'Workflows', 'Markdown', 'Spelling', 'Links', 'ToolDependencies', 'Compatibility')]
    [string]$Category = 'All'
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$selectedCategory = $Category
$repositoryRoot = (Resolve-Path (Join-Path $PSScriptRoot '../..')).Path
Set-Location $repositoryRoot
if (-not $IsLinux -or $env:SHARPPROOF_CONTAINER -cne '1') {
    throw 'Lint requires the canonical Linux amd64 tooling container.'
}
$reportRoot = Join-Path $repositoryRoot 'artifacts/lint'
[IO.Directory]::CreateDirectory($reportRoot) | Out-Null
$sourceFiles = [Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@(& git ls-files --cached --others --exclude-standard))
if ($LASTEXITCODE -ne 0 -or $sourceFiles.Length -eq 0) { throw 'Lint requires a nonempty Git source inventory.' }
$sourceFiles = [Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@($sourceFiles | Sort-Object -Unique | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf }))
# The repository lane runs `tooling layout` itself, and `tooling format-check`
# (build lane) owns PSScriptAnalyzer and ShellCheck.
$sourceFiles = [Collections.Immutable.ImmutableArray]::CreateRange[string]([string[]]@($sourceFiles | Where-Object { -not $_.StartsWith('eng/common/', [StringComparison]::Ordinal) }))
$checks = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()

function Invoke-LintNative([string]$Executable, [string[]]$Arguments) {
    & $Executable @Arguments
    if ($LASTEXITCODE -ne 0) { throw "$Executable failed with exit code $LASTEXITCODE." }
}

function Invoke-LintCheck([string]$Name, [scriptblock]$Check) {
    if ($selectedCategory -ne 'All' -and $selectedCategory -ne $Name -and
        -not ($selectedCategory -eq 'Workflows' -and $Name -eq 'WorkflowSecurity')) { return }
    $passed = $true
    try {
        & { & $Check; Write-Output "$Name passed." } *>&1 |
            Tee-Object -FilePath (Join-Path $reportRoot "$Name.log")
    }
    catch {
        $passed = $false
        $_.ToString() | Tee-Object -FilePath (Join-Path $reportRoot "$Name.log") -Append | Write-Host
    }
    $checks.Add(([ordered]@{ check = $Name; passed = $passed }).AsReadOnly())
}

$linksProcess = $null
$linksOutTask = $null
$linksErrTask = $null
if ($selectedCategory -eq 'All') {
    # External link verification is network-bound; run it alongside the local
    # and package-compatibility checks and report its result in its fixed slot.
    $linksStartInfo = [Diagnostics.ProcessStartInfo]::new('sh')
    $linksStartInfo.WorkingDirectory = $repositoryRoot
    $linksStartInfo.UseShellExecute = $false
    $linksStartInfo.RedirectStandardOutput = $true
    $linksStartInfo.RedirectStandardError = $true
    [void]$linksStartInfo.ArgumentList.Add('eng/scripts/Test-SharpProofLinks.sh')
    [void]$linksStartInfo.ArgumentList.Add((Join-Path $reportRoot 'links.md'))
    $linksProcess = [Diagnostics.Process]::Start($linksStartInfo)
    if ($null -eq $linksProcess) { throw 'Could not start the asynchronous Links check.' }
    $linksOutTask = $linksProcess.StandardOutput.ReadToEndAsync()
    $linksErrTask = $linksProcess.StandardError.ReadToEndAsync()
}

try {
    Invoke-LintCheck 'Workflows' {
        Invoke-LintNative 'actionlint' @('-oneline')
    }
    Invoke-LintCheck 'WorkflowSecurity' {
        # Plain output preserves finding exit codes; SARIF mode does not.
        Invoke-LintNative 'zizmor' @('--offline', '--format', 'plain', '--config', 'eng/lint/zizmor.yml', '.github')
    }
    Invoke-LintCheck 'Markdown' { Invoke-LintNative 'node' @('eng/lint/markdownlint.mjs') }
    Invoke-LintCheck 'Spelling' { Invoke-LintNative 'cspell' @('lint', '--config', 'cspell.json', '--no-progress', '--no-cache') }
    Invoke-LintCheck 'ToolDependencies' {
        # Every advisory fails unless eng/lint/audit-exceptions.json lists it with a
        # reason and an expiry date. An expired or unused exception fails too.
        $report = & node 'eng/lint/audit.mjs' '/opt/sharpproof/lint/package-lock.json'
        if ($LASTEXITCODE -ne 0) { throw "Lint dependency audit failed with exit code $LASTEXITCODE." }
        $audit = ($report -join "`n") | ConvertFrom-Json -AsHashtable
        if ($null -eq $audit -or -not $audit.ContainsKey('advisories') -or [int]$audit['packageCount'] -le 0) {
            throw 'Lint dependency audit produced no report.'
        }
        $found = [Collections.Generic.SortedSet[string]]::new([StringComparer]::Ordinal)
        foreach ($entry in @($audit['advisories'])) {
            $advisoryId = [string]$entry['advisory']
            $packageName = [string]$entry['package']
            if ($advisoryId -notmatch '^GHSA-[a-z0-9-]+$' -or [string]::IsNullOrWhiteSpace($packageName)) {
                throw "Unrecognized advisory entry: $($entry | ConvertTo-Json -Compress)"
            }
            $found.Add("$advisoryId|$packageName") | Out-Null
        }
        $today = [DateTime]::UtcNow.Date
        $accepted = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        foreach ($exception in @(Get-Content -Raw 'eng/lint/audit-exceptions.json' | ConvertFrom-Json)) {
            if ([string]::IsNullOrWhiteSpace($exception.reason)) { throw "Audit exception $($exception.advisory) has no reason." }
            $expires = [DateTime]::ParseExact($exception.expires, 'yyyy-MM-dd', [Globalization.CultureInfo]::InvariantCulture)
            if ($expires -lt $today) { throw "Audit exception $($exception.advisory) expired on $($exception.expires)." }
            $accepted.Add("$($exception.advisory)|$($exception.package)") | Out-Null
        }
        $unexpected = @($found | Where-Object { -not $accepted.Contains($_) })
        $unused = @($accepted | Where-Object { -not $found.Contains($_) })
        Write-Output "Audited $($audit['packageCount']) pinned lint packages."
        foreach ($entry in $found) { Write-Output "Advisory: $entry$(if ($accepted.Contains($entry)) { ' (reviewed exception)' })" }
        if ($unexpected.Count -gt 0) { throw "Unreviewed tool dependency advisories: $($unexpected -join ', ')" }
        if ($unused.Count -gt 0) { throw "Audit exceptions no longer needed: $($unused -join ', ')" }
    }
    Invoke-LintCheck 'Compatibility' { & (Join-Path $PSScriptRoot 'Test-SharpProofPackageCompatibility.ps1') }
    Invoke-LintCheck 'Links' {
        if ($null -ne $linksProcess) {
            $linksProcess.WaitForExit()
            $linksStdout = $linksOutTask.GetAwaiter().GetResult()
            $linksStderr = $linksErrTask.GetAwaiter().GetResult()
            if (-not [string]::IsNullOrEmpty($linksStdout)) { Write-Output $linksStdout.TrimEnd() }
            if (-not [string]::IsNullOrEmpty($linksStderr)) { Write-Output $linksStderr.TrimEnd() }
            if ($linksProcess.ExitCode -ne 0) { throw "sh failed with exit code $($linksProcess.ExitCode)." }
        }
        else {
            Invoke-LintNative 'sh' @('eng/scripts/Test-SharpProofLinks.sh', (Join-Path $reportRoot 'links.md'))
        }
    }
}
finally {
    if ($null -ne $linksProcess) {
        if (-not $linksProcess.HasExited) {
            try { $linksProcess.Kill($true) }
            catch { Write-Warning "Could not stop asynchronous Links check: $($_.Exception.Message)" }
        }
        $linksProcess.Dispose()
    }
}

$checkSnapshot = $checks.ToImmutable()
$checkSnapshot | ConvertTo-Json | Set-Content (Join-Path $reportRoot 'results.json')
$summary = [Collections.Immutable.ImmutableArray]::CreateBuilder[string]()
$summary.AddRange([string[]]@('# Repository quality checks', '', '| Check | Result |', '| --- | --- |'))
foreach ($check in $checkSnapshot) {
    $result = if ($check.passed) { 'PASS' } else { 'FAIL' }
    $summary.Add("| $($check.check) | $result |")
}
$summary.ToImmutable() | Set-Content (Join-Path $reportRoot 'summary.md')
if ($checkSnapshot.Length -eq 0 -or @($checkSnapshot | Where-Object { -not $_.passed }).Count -gt 0) {
    throw 'Repository quality checks failed. See artifacts/lint for individual reports.'
}
