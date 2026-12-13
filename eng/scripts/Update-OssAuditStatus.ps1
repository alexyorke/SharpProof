[CmdletBinding()]
param(
    # Read the audit summary and refresh the snapshot, then render.
    [string]$Report = 'artifacts/oss-audit-report/summary.json',
    # Render again from the committed snapshot, for example after editing the backlog.
    [switch]$Render,
    # Fail when docs/audit-status.md does not match the snapshot and the backlog.
    [switch]$Check,
    [string]$Commit = '',
    [string]$RepositoryRoot = (Split-Path (Split-Path $PSScriptRoot -Parent) -Parent)
)

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'
$RepositoryRoot = [IO.Path]::GetFullPath($RepositoryRoot)
$snapshotPath = Join-Path $RepositoryRoot 'tests/oss-corpus/audit-status.json'
$backlogPath = Join-Path $RepositoryRoot 'tests/oss-corpus/audit-backlog.json'
$outputPath = Join-Path $RepositoryRoot 'docs/audit-status.md'
$invariant = [Globalization.CultureInfo]::InvariantCulture
$maximumLabels = 400

function Format-Count([long]$Value) {
    return $Value.ToString('N0', $invariant)
}

function Format-Share([long]$Part, [long]$Whole) {
    if ($Whole -eq 0) { return '0.0%' }
    return ([math]::Round(100.0 * $Part / $Whole, 1)).ToString('F1', $invariant) + '%'
}

function Format-Delta([long]$Value) {
    if ($Value -gt 0) { return '+' + (Format-Count $Value) }
    return Format-Count $Value
}

function Get-Backlog {
    $backlog = Get-Content -LiteralPath $backlogPath -Raw | ConvertFrom-Json
    $ids = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
    foreach ($item in $backlog.items) {
        if (-not $ids.Add($item.id)) { throw "Backlog item '$($item.id)' appears twice." }
        if ($null -eq $backlog.statuses.PSObject.Properties[$item.status]) {
            throw "Backlog item '$($item.id)' has unknown status '$($item.status)'."
        }
        if ($item.patterns.Count -eq 0) { throw "Backlog item '$($item.id)' has no patterns." }
        foreach ($pattern in $item.patterns) { [void][regex]::new($pattern) }
    }
    return $backlog
}

function Get-EntryKinds($Total) {
    $kinds = [Collections.Generic.List[object]]::new()
    $kinds.Add([ordered]@{ kind = 'method'; entries = [long]$Total.Methods; exact = [long]$Total.Exact })
    foreach ($name in ($Total.NonCallable.Keys | Sort-Object)) {
        $exact = 0L
        if ($Total.NonMethodExact.ContainsKey($name)) { $exact = [long]$Total.NonMethodExact[$name] }
        $kinds.Add([ordered]@{ kind = $name; entries = [long]$Total.NonCallable[$name]; exact = $exact })
    }
    return , $kinds.ToArray()
}

function New-Snapshot([string]$ReportPath, [string]$CommitId) {
    $summary = Get-Content -LiteralPath ([IO.Path]::GetFullPath($ReportPath, $RepositoryRoot)) -Raw | ConvertFrom-Json -AsHashtable
    if ($summary.ContainsKey('OneFrameworkPerProject') -and $summary.OneFrameworkPerProject) {
        throw 'This report audited one target framework per project; the status page needs a full audit.'
    }
    $total = $summary.Total
    $kinds = Get-EntryKinds $total
    $entries = 0L
    $entriesExact = 0L
    foreach ($kind in $kinds) { $entries += $kind.entries; $entriesExact += $kind.exact }
    $sole = @($total.SoleBlockers.GetEnumerator() |
            Sort-Object -Property @{ Expression = 'Value'; Descending = $true }, @{ Expression = 'Key'; Descending = $false })
    $kept = @($sole | Select-Object -First $maximumLabels)
    $other = 0L
    foreach ($entry in ($sole | Select-Object -Skip $maximumLabels)) { $other += [long]$entry.Value }
    $previous = $null
    if (Test-Path -LiteralPath $snapshotPath) {
        $old = Get-Content -LiteralPath $snapshotPath -Raw | ConvertFrom-Json
        $previous = [ordered]@{
            generated    = $old.generated
            commit       = $old.commit
            methods      = $old.methods
            methodsExact = $old.methodsExact
            entries      = $old.entries
            entriesExact = $old.entriesExact
        }
    }
    return [ordered]@{
        generated         = (Get-Date).ToUniversalTime().ToString('yyyy-MM-dd', $invariant)
        commit            = $CommitId
        repositories      = @($summary.Repositories).Count
        methods           = [long]$total.Methods
        methodsExact      = [long]$total.Exact
        entries           = $entries
        entriesExact      = $entriesExact
        entryKinds        = $kinds
        soleBlockers      = @($kept | ForEach-Object { [ordered]@{ label = $_.Key; methods = [long]$_.Value } })
        soleBlockersOther = $other
        previous          = $previous
    }
}

function Get-ItemIndex($Backlog, [string]$Label) {
    for ($index = 0; $index -lt @($Backlog.items).Count; $index++) {
        foreach ($pattern in $Backlog.items[$index].patterns) {
            if ($Label -match $pattern) { return $index }
        }
    }
    return -1
}

function ConvertTo-StatusMarkdown($Snapshot, $Backlog) {
    $items = @($Backlog.items)
    $counts = [long[]]::new($items.Count)
    $untriaged = [Collections.Generic.List[object]]::new()
    $soleTotal = [long]$Snapshot.soleBlockersOther
    foreach ($blocker in $Snapshot.soleBlockers) {
        $soleTotal += $blocker.methods
        $index = Get-ItemIndex $Backlog $blocker.label
        if ($index -ge 0) { $counts[$index] += $blocker.methods } else { $untriaged.Add($blocker) }
    }
    $notExact = [long]$Snapshot.methods - [long]$Snapshot.methodsExact
    $lines = [Collections.Generic.List[string]]::new()
    $lines.Add('# Audit status')
    $lines.Add('')
    $lines.Add('This file is generated by `eng/scripts/Update-OssAuditStatus.ps1` from `tests/oss-corpus/audit-status.json` (the latest audit)')
    $lines.Add('and `tests/oss-corpus/audit-backlog.json` (what each blocker is and who is working on it). Do not edit it by hand.')
    $lines.Add('The loop that keeps it moving is at the end of this page. Measurements and their history are in [analyzer-audit.md](analyzer-audit.md).')
    $lines.Add('')
    $lines.Add('## Completion')
    $lines.Add('')
    $lines.Add('| Measure | Value |')
    $lines.Add('| --- | ---: |')
    $lines.Add("| Snapshot | $($Snapshot.generated), code at ``$($Snapshot.commit)`` |")
    $lines.Add("| Repositories | $(Format-Count $Snapshot.repositories) |")
    $lines.Add("| Methods that lower exactly | $(Format-Count $Snapshot.methodsExact) of $(Format-Count $Snapshot.methods) ($(Format-Share $Snapshot.methodsExact $Snapshot.methods)) |")
    $lines.Add("| All entries that lower exactly | $(Format-Count $Snapshot.entriesExact) of $(Format-Count $Snapshot.entries) ($(Format-Share $Snapshot.entriesExact $Snapshot.entries)) |")
    $lines.Add("| Methods that do not | $(Format-Count $notExact) |")
    $lines.Add("| Of those, blocked by one reason | $(Format-Count $soleTotal) ($(Format-Share $soleTotal $notExact)) |")
    if ($null -ne $Snapshot.previous) {
        $previous = $Snapshot.previous
        $lines.Add("| Since $($previous.generated) (``$($previous.commit)``), methods exact | $(Format-Delta ($Snapshot.methodsExact - $previous.methodsExact)) |")
        $lines.Add("| Since $($previous.generated) (``$($previous.commit)``), all entries exact | $(Format-Delta ($Snapshot.entriesExact - $previous.entriesExact)) |")
    }
    $lines.Add('')
    $lines.Add('| Entry kind | Entries | Exact | Share |')
    $lines.Add('| --- | ---: | ---: | ---: |')
    foreach ($kind in ($Snapshot.entryKinds | Sort-Object -Property @{ Expression = 'entries'; Descending = $true })) {
        $lines.Add("| $($kind.kind) | $(Format-Count $kind.entries) | $(Format-Count $kind.exact) | $(Format-Share $kind.exact $kind.entries) |")
    }
    $lines.Add('')
    $lines.Add('## Remaining work')
    $lines.Add('')
    $lines.Add('Methods blocked only by the item, most first. A method with several reasons is in no row, so the counts are a lower bound on what clearing an item gains.')
    $lines.Add('')
    $lines.Add('| Item | Status | Methods | Share of methods that do not lower | Where it stands |')
    $lines.Add('| --- | --- | ---: | ---: | --- |')
    $order = 0..($items.Count - 1) | Sort-Object -Property @{ Expression = { $counts[$_] }; Descending = $true }, @{ Expression = { $_ }; Descending = $false }
    foreach ($index in $order) {
        $item = $items[$index]
        if ($item.status -eq 'done' -or $item.status -eq 'not-a-gap') { continue }
        $where = [Collections.Generic.List[string]]::new()
        if ($item.PSObject.Properties['pr']) { $where.Add("PR $($item.pr).") }
        if ($item.PSObject.Properties['branch']) { $where.Add("Branch ``$($item.branch)``.") }
        if ($item.note -ne '') { $where.Add($item.note) }
        $lines.Add("| $($item.title) (``$($item.id)``) | $($item.status) | $(Format-Count $counts[$index]) | $(Format-Share $counts[$index] $notExact) | $($where -join ' ') |")
    }
    $lines.Add('')
    $settled = @(0..($items.Count - 1) | Where-Object { $items[$_].status -eq 'done' -or $items[$_].status -eq 'not-a-gap' })
    if ($settled.Count -gt 0) {
        $lines.Add('## Settled')
        $lines.Add('')
        $lines.Add('| Item | Status | Methods still blocked | Note |')
        $lines.Add('| --- | --- | ---: | --- |')
        foreach ($index in $settled) {
            $item = $items[$index]
            $note = $item.note
            if ($item.PSObject.Properties['pr']) { $note = "PR $($item.pr). $note" }
            $lines.Add("| $($item.title) (``$($item.id)``) | $($item.status) | $(Format-Count $counts[$index]) | $note |")
        }
        $lines.Add('')
    }
    $lines.Add('## Not yet triaged')
    $lines.Add('')
    $untriagedTotal = 0L
    foreach ($blocker in $untriaged) { $untriagedTotal += $blocker.methods }
    $lines.Add("$(Format-Count $untriagedTotal) methods are blocked only by a reason no backlog item claims, and $(Format-Count $Snapshot.soleBlockersOther) more by reasons below the snapshot's cutoff. The largest, to claim with a pattern in the backlog:")
    $lines.Add('')
    $lines.Add('| Reason | Methods |')
    $lines.Add('| --- | ---: |')
    foreach ($blocker in ($untriaged | Select-Object -First 25)) {
        $lines.Add("| ``$($blocker.label)`` | $(Format-Count $blocker.methods) |")
    }
    $lines.Add('')
    $lines.Add('## The loop')
    $lines.Add('')
    $lines.Add('1. Take the first row of "Remaining work" whose status is `open`. If it is `design`, write or measure the design first.')
    $lines.Add('   Set its status to `in-progress` in `tests/oss-corpus/audit-backlog.json`.')
    $lines.Add('2. Fix it on a branch, with frontend and worker tests that show what is proven, what stays unknown, and what still abstains.')
    $lines.Add('   A false proof is the worst outcome, so a lowering of an unmodeled value is an unconstrained one, never an assumed one.')
    $lines.Add('3. Audit the corpus against the previous report and require no entry that stopped being exact. The comparison is described in [analyzer-audit.md](analyzer-audit.md).')
    $lines.Add('')
    $lines.Add('   ```powershell')
    $lines.Add('   pwsh -File eng/scripts/Invoke-SharpProof.ps1 oss-audit')
    $lines.Add('   ```')
    $lines.Add('')
    $lines.Add('4. Refresh this page from the new report, then set the item to `done` once its pull request merges:')
    $lines.Add('')
    $lines.Add('   ```powershell')
    $lines.Add('   pwsh -File eng/scripts/Update-OssAuditStatus.ps1')
    $lines.Add('   ```')
    $lines.Add('')
    $lines.Add('5. After editing only the backlog, `pwsh -File eng/scripts/Update-OssAuditStatus.ps1 -Render` renders again without a report.')
    $lines.Add('   `-Check` fails when this page does not match its inputs; the documentation check runs it.')
    $lines.Add('')
    while ($lines[$lines.Count - 1] -eq '') { $lines.RemoveAt($lines.Count - 1) }
    return ($lines -join "`n") + "`n"
}

function Write-TextFile([string]$Path, [string]$Text) {
    [IO.File]::WriteAllText($Path, $Text, [Text.UTF8Encoding]::new($false))
}

$backlog = Get-Backlog
if ($Check) {
    $snapshot = Get-Content -LiteralPath $snapshotPath -Raw | ConvertFrom-Json
    $expected = ConvertTo-StatusMarkdown $snapshot $backlog
    $actual = [IO.File]::ReadAllText($outputPath).Replace("`r`n", "`n")
    if ($actual -cne $expected) {
        throw 'docs/audit-status.md does not match tests/oss-corpus/audit-status.json and audit-backlog.json. Run eng/scripts/Update-OssAuditStatus.ps1 -Render.'
    }
    Write-Output 'Audit status page matches its inputs.'
    return
}
if ($Render) {
    $snapshot = Get-Content -LiteralPath $snapshotPath -Raw | ConvertFrom-Json
}
else {
    $commitId = $Commit
    if ($commitId -eq '') { $commitId = (& git -C $RepositoryRoot rev-parse --short HEAD).Trim() }
    $snapshot = New-Snapshot $Report $commitId
    Write-TextFile $snapshotPath ((($snapshot | ConvertTo-Json -Depth 6).Replace("`r`n", "`n")) + "`n")
    $snapshot = Get-Content -LiteralPath $snapshotPath -Raw | ConvertFrom-Json
}
Write-TextFile $outputPath (ConvertTo-StatusMarkdown $snapshot $backlog)
Write-Output "Wrote $outputPath"
