Set-StrictMode -Version Latest

function Get-SharpProofPackageCaseMilliseconds {
    # Include short cases whose fixture runs many consumer builds serially.
    # Renamed cases may have their own measured duration; fall back to the
    # declaring method's average duration.
    param([Collections.IDictionary]$Seconds, [string]$Method, [string]$Name = '')
    if (-not [string]::IsNullOrEmpty($Name) -and $Seconds.Contains($Name)) { return [long]$Seconds[$Name] * 1000L }
    if ($Seconds.Contains($Method)) { return [long]$Seconds[$Method] * 1000L }
    if ($Seconds.Count -gt 0) { return 100L }
    return 1000L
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
                $size += Get-SharpProofPackageCaseMilliseconds $Seconds $case.method $caseName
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

function Get-SharpProofOrderedPackageShards {
    param([object[]]$Shards, [int]$Parallelism, [switch]$Partitioned)
    # Two shards that each need more than half the slots cannot overlap.
    # In a partition start them while smaller shards can still fill the gaps.
    $threshold = if ($Partitioned) { $Parallelism / 2 } else { [int]::MaxValue }
    $priority = @(
        @{ Expression = { $_.Slots -gt $threshold }; Descending = $true }
        @{ Expression = { [long]$_.EstimatedMilliseconds * $_.Slots }; Descending = $true }
        @{ Expression = { [long]$_.EstimatedMilliseconds }; Descending = $true }
        @{ Expression = { [string]$_.Name }; Descending = $false }
    )
    $Shards | Sort-Object -Property $priority
}

function Get-SharpProofPackageShardListings {
    param(
        [Parameter(Mandatory = $true)][string[]]$Names,
        [Parameter(Mandatory = $true)][object[]]$Shards,
        [string]$CategoryFilter = ''
    )

    # VSTest already applied the partition and category filters. The remaining
    # shard selectors are generated here in the repository and contain only
    # ORs of literal FullyQualifiedName substring tests.
    $terms = @{}
    $listings = @{}
    foreach ($shard in $Shards) {
        $filter = $shard.Filter
        if (-not [string]::IsNullOrWhiteSpace($CategoryFilter)) {
            $prefix = "($CategoryFilter)&("
            if (-not $filter.StartsWith($prefix, [StringComparison]::Ordinal) -or
                -not $filter.EndsWith(')', [StringComparison]::Ordinal)) {
                throw "Missing category filter on package shard $($shard.Name)."
            }
            $filter = $filter.Substring($prefix.Length, $filter.Length - $prefix.Length - 1)
        }
        $terms[$shard.Name] = @(foreach ($term in $filter -split '\|') {
                if ($term -cnotmatch '^FullyQualifiedName~(SharpProof\.[A-Za-z0-9_.+`]+)$') {
                    throw "Unsupported package shard selector: $term"
                }
                $Matches[1]
            })
        $listings.Add($shard.Name, [Collections.Generic.List[string]]::new())
    }
    foreach ($name in $Names) {
        $owner = $null
        foreach ($key in $terms.Keys) {
            foreach ($term in $terms[$key]) {
                if (-not $name.Contains($term, [StringComparison]::OrdinalIgnoreCase)) { continue }
                if ($null -ne $owner) { throw "Package case $name matches both $owner and $key." }
                $owner = $key
                break
            }
        }
        if ($null -eq $owner) { throw "No package shard matches $name." }
        $listings[$owner].Add($name)
    }
    return $listings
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
