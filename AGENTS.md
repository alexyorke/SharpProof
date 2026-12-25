# SharpProof Agent Notes

- Run repository .NET, PowerShell, packaging, and acceptance commands in the canonical Linux amd64 container.
- Preferred entrypoint: `docker compose run --rm tooling <command>`.
- Use `tooling test -Target <project> -TestFilter <filter>` for isolated targeted tests; task commands copy the worktree into a private container workspace.
- While iterating on a filtered run, add `-Fast` to skip build analyzers; they still run without it and in CI.
- Run `docker compose run --rm tooling coverage-changed` before pushing a change under `src/`: it runs the test project named after each changed project and fails on a changed line they did not run. Name other tests with `-Target <project> -TestFilter <filter>`. CI's merged 100% line coverage remains the gate.
- Compose normally isolates worktrees by directory name. Set a distinct `COMPOSE_PROJECT_NAME` when directory basenames collide. Never run concurrent builds against one worktree's bind-mounted `bin`, `obj`, or `artifacts` directories.
- Docker owns CPU and memory isolation. Do not add host Job Objects, cgroup readers, RSS monitors, or process-memory command-line budgets.

- Follow the pinned Arcade SDK in `global.json`; keep `eng/common` byte-for-byte identical to `eng/arcade-source.json`.
- Put shipping C# projects and their tests under `src/`; non-shipping test infrastructure (corpus gates, fuzzers, smoke projects) lives under `tests/`. The repository-only build analyzers (`ConsoleLoggingAnalyzer`, `DefensiveCodingAnalyzer`) stay in `src/`. Test project filenames end in `.Tests`, `.UnitTests`, `.IntegrationTests`, or `.PerformanceTests` and are named after the production project they test.
- Shared test helper sources live in `eng/testing/`; each test project links the helpers it uses with an explicit `<Compile Include="../../eng/testing/X.cs" Link="X.cs" />`.
- Keep dependency versions in `eng/Versions.props` and compiler output under `artifacts/bin` and `artifacts/obj`.
- Run `docker compose run --rm tooling layout` after structural changes. Finite task build outputs stay private to the container; evidence and packages are exported on completion.
