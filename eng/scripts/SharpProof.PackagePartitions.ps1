Set-StrictMode -Version Latest

function Get-SharpProofPackageCaseSeconds {
    # Include short cases whose fixture runs many consumer builds serially.
    # Renamed cases may have their own measured duration; fall back to the
    # declaring method's average duration.
    param([Collections.IDictionary]$Seconds, [string]$Method, [string]$Name = '')
    if (-not [string]::IsNullOrEmpty($Name) -and $Seconds.Contains($Name)) { return [long]$Seconds[$Name] }
    if ($Seconds.Contains($Method)) { return [long]$Seconds[$Method] }
    return 1L
}

function Get-SharpProofPackagePartitionFilters {
    param([object[]]$Cases, [int]$Partition, [int]$Count, [Collections.IDictionary]$Seconds = @{})
    # Give each filter, heaviest classes and cases first, to the partition with
    # the least time of its class, so every partition gets an even share of each
    # class and smaller classes backfill overall partition load. Millisecond
    # weights keep fast unlisted unit tests (0.1s) from inflating a class's
    # share relative to multi-second consumer-build fixtures. The weights only
    # decide where a case runs: every filter goes to exactly one partition.
    $classLoad = @{}
    $load = [long[]]::new($Count)
    $selected = [Collections.Generic.List[string]]::new()
    $hasWeights = $Seconds.Count -gt 0
    $rawUnits = @($Cases | Group-Object { $_.filter } -CaseSensitive | ForEach-Object {
            $size = 0L
            foreach ($case in $_.Group) {
                $caseName = if ($case -is [Collections.IDictionary] -and $case.Contains('name')) {
                    [string]$case['name']
                }
                elseif ($case.PSObject.Properties.Name -contains 'name') {
                    [string]$case.name
                }
                else {
                    ''
                }
                if (-not [string]::IsNullOrEmpty($caseName) -and $Seconds.Contains($caseName)) {
                    $size += [long]$Seconds[$caseName] * 1000L
                }
                elseif ($Seconds.Contains($case.method)) {
                    $size += [long]$Seconds[$case.method] * 1000L
                }
                elseif ($hasWeights) {
                    $size += 100L
                }
                else {
                    $size += 1000L
                }
            }
            [pscustomobject]@{ filter = $_.Name; size = $size; class = $_.Group[0].method -replace '\.[^.]+$', '' }
        })
    $classTotals = @{}
    foreach ($unit in $rawUnits) {
        if (-not $classTotals.ContainsKey($unit.class)) { $classTotals[$unit.class] = 0L }
        $classTotals[$unit.class] += $unit.size
    }
    $units = @($rawUnits | Sort-Object @{ Expression = { $classTotals[$_.class] }; Descending = $true }, class, @{ Expression = 'size'; Descending = $true }, filter -CaseSensitive)
    foreach ($unit in $units) {
        if (-not $classLoad.ContainsKey($unit.class)) { $classLoad[$unit.class] = [long[]]::new($Count) }
        $target = 0
        for ($index = 1; $index -lt $Count; $index++) {
            $better = $classLoad[$unit.class][$index] -lt $classLoad[$unit.class][$target] -or
            ($classLoad[$unit.class][$index] -eq $classLoad[$unit.class][$target] -and $load[$index] -lt $load[$target])
            if ($better) { $target = $index }
        }
        $classLoad[$unit.class][$target] += $unit.size
        $load[$target] += $unit.size
        if ($target -eq $Partition) { $selected.Add($unit.filter) }
    }
    return $selected.ToArray()
}

function Read-SharpProofPackageDiscovery {
    param([string]$Dump, [string]$Filter = '')
    [xml]$document = Get-Content -LiteralPath $Dump -Raw
    $found = [Collections.Generic.List[object]]::new()
    foreach ($test in $document.SelectNodes('//*[local-name()="test-case"]')) {
        $categories = @($test.SelectNodes('ancestor-or-self::*/*[local-name()="properties"]/*[local-name()="property"][@name="Category"]') | ForEach-Object { [string]$_.value })
        if ($Filter -ne '' -and @($categories | Where-Object { $_ -in @('Performance', 'Coverage', 'Corpus') }).Count -gt 0) { continue }
        $method = [string]$test.classname + '.' + [string]$test.methodname
        if ($method -notmatch '^SharpProof\.[A-Za-z_][A-Za-z0-9_.+`]*\.[A-Za-z_][A-Za-z0-9_]*$' -or [string]::IsNullOrWhiteSpace([string]$test.fullname)) {
            throw 'Package discovery has an invalid method or case name.'
        }
        $name = [string]$test.fullname
        $found.Add([pscustomobject]@{ method = $method; name = $name; renamed = $name -ne $method -and $name -match '^SharpProof\.[A-Za-z_][A-Za-z0-9_.+`]*$' })
    }
    # Cases renamed with TestName= are partitioned one by one, along with their
    # sibling parameter cases. Multi-case parameterized methods whose cases all
    # match the safe exact-filter syntax are also partitioned individually so
    # heavy parameterized methods spread evenly across CI partitions.
    $safeCasePattern = '^SharpProof\.[A-Za-z0-9_.+`]*\([A-Za-z0-9_.,\- ]*\)$'
    $split = [Collections.Generic.HashSet[string]]::new([string[]]@($found | Where-Object renamed | ForEach-Object method), [StringComparer]::Ordinal)
    foreach ($group in @($found | Group-Object method -CaseSensitive)) {
        if ($group.Count -gt 1 -and -not $split.Contains($group.Name)) {
            $allSafe = $true
            foreach ($member in $group.Group) {
                if ($member.name -notmatch $safeCasePattern) {
                    $allSafe = $false
                    break
                }
            }
            if ($allSafe) { [void]$split.Add($group.Name) }
        }
    }
    $cases = [Collections.Immutable.ImmutableArray]::CreateBuilder[object]()
    foreach ($case in $found) {
        $filter = if ($case.renamed) {
            'FullyQualifiedName=' + $case.name
        }
        elseif ($split.Contains($case.method)) {
            if ($case.name -notmatch $safeCasePattern) {
                throw "Package case $($case.name) needs a TestName to be partitioned with its renamed siblings."
            }
            'FullyQualifiedName=' + ($case.name -replace '([()])', '\$1')
        }
        else {
            'FullyQualifiedName~' + $case.method
        }
        $cases.Add(([ordered]@{ method = $case.method; name = $case.name; filter = $filter }).AsReadOnly())
    }
    if ($cases.Count -eq 0) { throw 'Package partition discovery is empty.' }
    return $cases.ToImmutable()
}
