## What

Cuts the time of the local coverage lane and the corpus audit on a wide machine. Profiled on 28 processors, a few serial stretches dominated:

| Stretch | Before | Change |
| --- | --- | --- |
| One Frontend test analysed 4,100 lambdas to run past a 4,096-step budget | 180 s of a 230 s suite | A local function spends most of the budget and 100 lambdas spend the rest. The test now asserts that the whole body is kept, so it fails if the budget is not what stopped the scan. |
| The corpus gate tests ran alone, one after another | 232 s | A coverage run on 16 or more slots runs the two halves CI already runs as separate jobs side by side. |
| One package layout host bounded the package stage | 236 s of 244 s | Four hosts on 16 or more lanes, weighed by test case count. The verifier defaults fixture runs four NUnit children, charged to the scheduler like the other build-launching fixtures. |
| The coverage merge walked every report line by line in PowerShell, each report twice | 51 s for about 1 GB of XML | A small compiled streaming reader reads them; the identical second copies are removed, so the export does not carry them. Same 60,188 lines in 5 s. |
| The corpus audit classified at most 16 projects at once | limit 16 | Limit 32. |

CI runners have four processors, so the shard plans there are unchanged apart from the verifier defaults fixture.

## Measured

RESULTS

🤖 Generated with [Claude Code](https://claude.com/claude-code)
