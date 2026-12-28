# Nightly 38113766708 allocation triage receipt

- Baseline: origin/master 5c566ca6f6836452f60dd06387fb0bb4aed155de, which is PR #226's merge commit.
- Original run: 38113766708 at 5d8e3f8f4.
- FalseProven ZeroAllocations seeds across six shards: 2008018, 2010809, 2033722, 2311332, 2544753, 2558106, 2771415, 2771957, 2777495, 3040352, 3042066, 3050634, 3284750.
- All 13 CLR witnesses are exception-object allocations. Seed 2010809 explicitly executes new ArgumentException("m") on x=0 y=0 a=[] s=null. Seed 2544753 catches an ArgumentException and reports 240 allocated bytes. No direct ordinary allocation was present among these FalseProven hits.
- Minimal native-worker regression: src/SharpProof.Worker.Tests/NightlyAllocationRegressionTests.cs (ported from SharpProof.Worker.Test/ on the current layout). The prepared Total body is effects-complete; its ZeroAllocations claim ID appears in both ValidEffectClaimIds and Entry.ClaimIds.
- Source: [ZeroAllocations] Target(int[]? values) { Contract.Requires(true || values != null); throw new ArgumentException("m"); }
- Exact baseline command from this worktree: $env:COMPOSE_PROJECT_NAME='nightly-allocation-repro'; docker compose run --rm tooling test -Target SharpProof.Worker.Test -TestFilter 'FullyQualifiedName~NightlyAllocationRegressionTests'
- Baseline native outcome: short-circuit Requires case Proven/None, expected Refuted. The paired no-Requires and Requires(true) cases Refuted. This is the same `SP-ENTRY-SHORTCIRCUIT-001` root cause owned by the throw triage agent.
- Current-layout command after porting to origin/master: docker compose run --rm tooling test -Target src/SharpProof.Worker.Tests/SharpProof.Worker.Tests.csproj -TestFilter 'FullyQualifiedName~NightlyAllocationRegressionTests'
- No production edit or PR in this worktree.
