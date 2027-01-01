# SharpProof

- Build the solution with the .NET 10 SDK using `dotnet build SharpProof.slnx`.
- Run the relevant NUnit project with `dotnet test src/SharpProof.Attributes.Tests` or the corresponding project path.
- Keep shipping code and its tests in `src/`. The corpus, fuzz tools and test assets live under `tests/`. Shared test sources live in `tests/Shared/`.
- Declare dependencies in the projects that use them. Keep NuGet versions in `Directory.Packages.props`.
- Preserve unrelated changes and avoid simultaneous builds in the same checkout.

## Gap fixes and CI

- Treat `GAPS.md` as a snapshot. Check the current base and open PRs before assigning a gap. Reproduce it with a focused regression test and prefer a general lowering rule over method-specific exceptions.
- For solution-wide test or CI changes, compare the test projects in `SharpProof.slnx` with those that produced results. Check both `src/` and `tests/`, including filtered and isolated runs. Explain missing projects or unexpected changes in test counts.
- Optimize PR turnaround. Separate queue time from execution time and compare similar runs. Preserve coverage and avoid adding CI jobs unless requested.
- When managing multiple PRs, batch status checks through one coordinator and back off when nothing changes. Before requesting Mergify, verify the current commit, existing queue state, and authorization. If asked to monitor through merge, confirm the merge on the target branch.

## Local parallel Docker lanes

- Reuse a pre-existing `sharpproof-*` Docker image and read-only `sg-nuget` volume instead of building on the host. Bind-mount each worktree's `src/` and `tests/` read-only at `/source/src` and `/source/tests` and sync changes into `/workspace` to preserve Linux `bin/`/`obj/`.
- Use `eng/scripts/Start-SharpProofLaneContainers.ps1` to start or retune parallel lane containers.
- Size spiky ~20-container workloads with high CPU burst and fair-share weight (`--cpus=8 --cpu-shares=1024`), but conservative memory burst (`--memory=4g --memory-swap=6g --memory-reservation=1536m` and `DOTNET_GCHeapHardLimit=1073741824`) so concurrent `dotnet test` spikes do not OOM the Docker host.
