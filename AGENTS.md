# SharpProof

- Build the solution with the .NET 10 SDK using `dotnet build SharpProof.slnx`.
- Run the relevant NUnit project with `dotnet test src/SharpProof.Attributes.Tests` or the corresponding project path.
- Keep shipping code and its tests in `src/`. The corpus, fuzz tools and test assets live under `tests/`. Shared test sources live in `tests/Shared/`.
- Declare dependencies in the projects that use them. Keep NuGet versions in `Directory.Packages.props`.
- Preserve unrelated changes and avoid simultaneous builds in the same checkout.

## Set up the local dev environment first

Read this section before building or testing. It keeps agents and humans from fighting over the host toolchain.

1. **Toolchain:** `global.json` pins the .NET 10 SDK (`10.0.100`, `rollForward: latestFeature`). Projects multi-target net8.0, net9.0 and net10.0, so the .NET 8/9 runtimes and reference packs must be present. The Linux `libz3.so` and `Microsoft.Z3.dll` used by the verifier are pinned in the `Dockerfile`.
2. **Prefer Docker over the host.** The `Dockerfile` is self-contained (SDKs, PowerShell 7, pinned Z3) and is what CI uses. Reuse an existing `sharpproof-*` image and the `sg-nuget` volume instead of rebuilding images or running `dotnet` on the host.
   - Quick start: `docker build -t sharpproof-ci .` then `docker run --rm -v "$(pwd):/workspace" sharpproof-ci bash -euo pipefail -c 'dotnet build SharpProof.slnx -c Release && dotnet test src/SharpProof.Smt.Tests -c Release --no-build'`.
   - Always pass `--rm` so containers are deleted on exit.
3. **Several worktrees or agents at once:** use `eng/scripts/Start-SharpProofLaneContainers.ps1` (see "Local parallel Docker lanes" below). Each worktree gets its own container, with its `src/` and `tests/` mounted read-only at `/source/src` and `/source/tests`. Copy changed files into `/workspace` (for example `cp -ru /source/src/. /workspace/src/`) and run `dotnet test <project> --no-restore -m:1` there. Do not edit in, or build from, another agent's checkout.
4. **Environment variables for every containerized `dotnet` call:** `MSBUILDDISABLENODEREUSE=1` and `DOTNET_CLI_DO_NOT_USE_MSBUILD_SERVER=1`, so no MSBuild nodes or servers stay resident. `Directory.Build.rsp` already sets `-nodeReuse:false`.
5. **Run the narrowest project that covers your change** (for example `dotnet test src/SharpProof.Frontend.Tests`), then the projects that depend on it. The known container-only false positives are the stale `/workspace/tests` golden `core-advisory-detached-exit` and a few CPU-load flakes (`InterpolatedStringSpliceAllocationTests`, `ConsoleInterruptCancelsOfficialExecutableEntryPoint`). Confirm a failure reproduces on the base commit before calling it a flake.
6. **Pull requests:** open them with `gh pr create --body-file <file>`. If the PR changes `src/`, start the body with the `| Metric | Value |` table that `eng/scripts/check-pr-coverage.py` reads: either `| Change class | soundness-fix |` (or `bug-fix`) with regression tests, or a verified `| Declarations newly exact | N |`, plus `| Non-comment production .cs LOC delta | <n> |`. Never invent these numbers.
## Gap fixes and CI

- Treat `GAPS.md` as a snapshot. Check the current base and open PRs before assigning a gap. Reproduce it with a focused regression test and prefer a general lowering rule over method-specific exceptions.
- For solution-wide test or CI changes, compare the test projects in `SharpProof.slnx` with those that produced results. Check both `src/` and `tests/`, including filtered and isolated runs. Explain missing projects or unexpected changes in test counts.
- Optimize PR turnaround. Separate queue time from execution time and compare similar runs. Preserve coverage and avoid adding CI jobs unless requested.
- When managing multiple PRs, batch status checks through one coordinator and back off when nothing changes. Before requesting Mergify, verify the current commit, existing queue state, and authorization. If asked to monitor through merge, confirm the merge on the target branch.

## Local parallel Docker lanes

- Reuse a pre-existing `sharpproof-*` Docker image and read-only `sg-nuget` volume instead of building on the host. Bind-mount each worktree's `src/` and `tests/` read-only at `/source/src` and `/source/tests` and sync changes into `/workspace` to preserve Linux `bin/`/`obj/`.
- Use `eng/scripts/Start-SharpProofLaneContainers.ps1` to start or retune parallel lane containers.
- Size spiky ~20-container workloads with high CPU burst and fair-share weight (`--cpus=8 --cpu-shares=1024`), but conservative memory burst (`--memory=4g --memory-swap=6g --memory-reservation=1536m` and `DOTNET_GCHeapHardLimit=1073741824`) so concurrent `dotnet test` spikes do not OOM the Docker host.
