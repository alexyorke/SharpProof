# Developer tools

SharpProof's optional developer packages are versioned with the three product packages.
`SharpProof.Tool` supplies the `sharpproof` .NET tool, `SharpProof.Templates` supplies
`dotnet new sharpproof`, and `SharpProof.CodeFixes` supplies optional editor actions.
These additions do not change existing verification or assumption policies.

## Install and start

Install the template
with `dotnet new install SharpProof.Templates::<version>`. Create and enter a project:

```sh
dotnet new sharpproof -n MyLibrary -o MyLibrary
cd MyLibrary
dotnet build
```

The generated project targets net10.0, accepts any .NET 10 SDK from 10.0.100, and pins
C# 13 and the package versions. The default `--verification native` variant verifies
on the host in every build, which is the package default. `--verification portable`
selects advisory analysis without native verification. The starter builds cleanly;
uncomment `Counter.Broken` to see a refuted call (SP0027, and SP0051 when verifying).

For a layout that keeps tools, CI, the application, and regressions together, use the
workspace template instead:

```sh
dotnet new sharpproof-workspace -n MyLibrary -o MyLibrary
cd MyLibrary
dotnet tool restore
dotnet build src/app/MyLibrary.csproj
```

It generates `MyLibrary.slnx`, `src/app/MyLibrary.csproj`, `tests/`, the pinned SDK/local
tool manifest, and a credential-free `NuGet.config` pointing to nuget.org. C# stays
pinned to 13 for export. Both templates include the matching optional editor package
with `PrivateAssets="all"` by default; `--editor false` omits it. The core application
reference remains the `SharpProof` facade.

Choose `--verification container` when creating the project to generate strict
verification in the pinned container, retained evidence, and a comparison workflow.
Run `docker compose pull verify`,
`docker compose run --rm verify restore MyLibrary.csproj`, then
`docker compose run --rm verify build MyLibrary.csproj --no-restore`. The consumer image is pinned
by digest and derives from the canonical Linux amd64 toolchain. No SharpProof source
checkout is required. Private-feed authentication belongs in your normal NuGet secret
mechanism, never in a committed generated project.
The portable variant produces analyzer diagnostics without worker evidence; the
evidence commands below use the container variant's retained paths.

The CLI executes on a .NET 8 or newer runtime (`net8.0` with major-version
roll-forward); installing or restoring a local tool also requires a .NET SDK. The
template's pinned SDK and the consumer image provide both. Both templates already pin
the matching local tool, so use `dotnet tool restore`. For an existing project without
that entry, create a manifest with `dotnet new tool-manifest` if one does not already
exist, then run `dotnet tool install SharpProof.Tool --version <version>`. Use the
same version as the consumer packages. Teammates use `dotnet tool restore`. CLI help
and output ship localized resources for all 13 standard .NET SDK / Visual Studio
locales (`cs`, `de`, `es`, `fr`, `it`, `ja`, `ko`, `pl`, `pt-BR`, `ru`, `tr`,
`zh-Hans`, `zh-Hant`) alongside neutral English (`en`).

The container does not inherit the host's user-level NuGet configuration or package
cache. Put source URLs in a project `NuGet.config`, use container-visible paths for
local feeds, and supply private-feed credentials through your usual secret mechanism.
A local feed outside the project needs an explicit read-only bind mount. The generated
CI workflow likewise needs registry/feed access configured before its restore/build
steps. Keep credentials out of the committed configuration.
Generated configuration restores SharpProof from nuget.org without credentials. Compose
still forwards `NuGetPackageSourceCredentials_SharpProofPreview`, unset by default, for
projects that add a private feed themselves.

For the single-project container starter, restore the local tool and inspect setup through the same
service so evaluation uses its container-owned restore assets:

```sh
docker compose run --rm verify tool restore
docker compose run --rm verify sharpproof doctor --project MyLibrary.csproj --verification container
```

These commands assume the matching tool is already recorded in the local manifest.
Host explanation and comparison can read the retained reports; exporting a test can
also require source and reference files that remain inside the build container.

For the container workspace variant, run from its root with the nested app path:

```sh
docker compose pull verify
docker compose run --rm verify tool restore
docker compose run --rm verify restore src/app/MyLibrary.csproj
docker compose run --rm verify build src/app/MyLibrary.csproj --no-restore
docker compose run --rm verify tool run dotnet-sharpproof -- doctor --project src/app/MyLibrary.csproj --verification container
docker compose run --rm verify tool run dotnet-sharpproof -- explain --result artifacts/sharpproof/result.json
```

## Initialize an existing project

Use the matching local tool to preview configuration for a trusted existing C# project:

```sh
dotnet sharpproof init --project MyLibrary.csproj --verification portable
```

`init` defaults to portable mode and preview only. Review the proposed file plan, then
repeat with `--apply` to write the supported configuration. Initialization does not
establish a proof, install an SDK, authenticate a feed, or replace review of existing
project policy. Keep secret values in your normal secret mechanism.

The supported plan pins the facade, optional CodeFixes reference with `PrivateAssets="all"`, and local tool to the
installed tool's version, selects the requested profile, and names the nuget.org source,
mapping `SharpProof*` to it when package source mapping is already in use. It can reuse ancestor NuGet/tool/central-version
configuration, so inspect every listed path. Container mode also plans Compose,
isolated compiler outputs, and retained evidence paths. Conflicting versions/settings,
ambiguous imports/configuration, inline preview credentials, and linked targets are
rejected rather than silently replaced. No restore, build, or project-code execution
is part of preview or apply.

Initialization covers a simple existing project, not a new multi-project workspace.
Its container Compose/output configuration is scoped to the selected project directory.
Use the workspace template for an app-under-`src/` and regressions-under-`tests/`
topology. A flat initialized project can use standalone regression export to a sibling;
it cannot place a workspace export inside its own source root. Existing qualified
workspaces can use `export-test --workspace` independently. Initializing a nested
workspace project may decline inherited output properties or report-path conflicts
that require manual integration.

Container initialization uses `--verification container` and requires
`--consumer-image ghcr.io/alexyorke/sharpproof-preview@sha256:<qualified-digest>` unless
a compatible existing pinned Compose configuration supplies that image. Use the
immutable digest published with the release; a version tag or an
invented digest is not image authority. Preview the container plan before applying it.

## Zero-invasion verify, SARIF 2.1.0, and baseline ratchet

Run `dotnet sharpproof verify` to verify a C# project without editing its `.csproj` or
`Directory.Build.props`, optionally emitting SARIF 2.1.0 and enforcing a brownfield
baseline ratchet:

```sh
dotnet sharpproof verify --project src/MyLibrary/MyLibrary.csproj --sarif artifacts/sharpproof.sarif
dotnet sharpproof verify --project src/MyLibrary/MyLibrary.csproj --write-baseline sharpproof-baseline.json --sarif artifacts/sharpproof.sarif
dotnet sharpproof verify --project src/MyLibrary/MyLibrary.csproj --baseline sharpproof-baseline.json --sarif artifacts/sharpproof.sarif
dotnet sharpproof baseline --result obj/Release/net8.0/SharpProof/result.json --write sharpproof-baseline.json --sarif artifacts/sharpproof.sarif
dotnet sharpproof baseline --result obj/Release/net8.0/SharpProof/result.json --check sharpproof-baseline.json
```

`baseline` snapshots or evaluates an already-built `result.json` without rebuilding,
and `explain --sarif <path>` exports SARIF 2.1.0 from stored evidence. Refuted claims
can never be recorded in a baseline; `--baseline` and `baseline --check` exit `1` on
any `Refuted` claim, any new `Unknown` claim, or any `Proven` claim that regresses to
`Unknown`. See [SARIF 2.1.0 export and baseline ratchet](adoption.md#sarif-210-export-and-baseline-ratchet)
for a complete GitHub Actions workflow.

## Select a report format

Named-option `doctor --project`, `verify`, `baseline`, `explain`, `compare`,
`export-test`, and `init` accept `--format text|json|markdown` (default text),
`--option=value` syntax, and short aliases (`-p`, `-r`, `-f`, `-o`, `-c`, `-m`). Run
`<command> --help` for per-command usage and examples. For example:

```sh
dotnet sharpproof doctor -p src/MyLibrary/MyLibrary.csproj -f json
dotnet sharpproof explain --only-failures -f markdown
dotnet sharpproof compare --baseline baseline/result.json --current artifacts/sharpproof/result.json --format json
```

When `--result` is omitted, `explain` and `export-test` auto-discover a unique
`result.json` under `artifacts/sharpproof` or `obj`. `explain` also supports
`--only-failures`, `--outcome <proven|refuted|unknown>`, and `--method <name>`
filtering. `init` accepts `--local-feed <dir>` to configure a local directory NuGet
source when trying locally packed preview packages. `export-test` accepts
`--method <name>` as an alternative to `--claim <id>` when unambiguous, and
`--test-framework nunit|xunit|mstest` (default `nunit`), supporting consumer targets
`net461`-`net481`, `netstandard2.0`/`netstandard2.1`, and `net6.0`-`net10.0`.

JSON/Markdown reports are one document on stdout, including setup/regression status 1.
Invalid arguments or evidence return 2, leave stdout empty, and write the error to
stderr; cancellation returns 130. Exit 0 means command processing completed, not that
every selected contract is Proven.

## Inspect setup and evidence

`dotnet sharpproof doctor --project MyLibrary.csproj --verification portable` checks
SDK, evaluated package references, restored versions, and contract configuration.
Outside the canonical container, explicit container mode also inspects Docker and
the configured local consumer image. Inside that container, the build still validates
the container contract; doctor does not qualify it.
Doctor does not restore, build, install, pull images, or execute application code.
Project evaluation reads MSBuild imports without invoking build targets.
Run it only against a trusted project. Restore after dependency changes before using
its package checks. A passing setup check does not execute a proof or establish source
freshness. Standard project checks require SDK 8.0.400 or newer; explicit container
mode checks require SDK 10.0.100 or newer. The tool itself runs on .NET 8 or newer.

`dotnet sharpproof doctor` without `--project` is SDK discovery only. `explain --result`
can read a standalone stored result when the complete sibling request/manifest pair
is unavailable and neither companion path is explicitly supplied. With both siblings
present, or an explicit companion path, it requires the complete matching set.
See the [tool reference](../src/SharpProof.Tool/README.md).

`dotnet sharpproof explain --result artifacts/sharpproof/result.json` reads the matching
evidence set and explains outcomes, assumptions, vacuity, and Unknown reasons.
Use `--claim <id>` to focus on one claim. `--request` and `--compiler-manifest` override
the default sibling filenames. Missing or inconsistent evidence is an error.
Validation establishes consistency with recorded inputs; an archived report does not
authenticate an arbitrary worker binary or prove that today's edited source was checked.

The export snapshot records compiler options, source trees, and reference metadata,
so compiler-option or unrelated-source edits can change the artifact digest and miss
the complete worker-response cache even when the lowered verification model is equivalent.
The [cache](../src/SharpProof.Worker/VerificationCache.cs) continues to bind the
[exact artifact bytes](../src/SharpProof.Worker/ArtifactValidator.cs) with its other
existing inputs, without changing callable/claim identities or proof semantics or
promising broader reuse or a performance improvement.

When lowering retains a source abstention, Unknown evidence includes its stage, typed
detail code, and source location. Some failures expose only the broader claim reason.
The explanation never invents an unsupported operation or recommends raising a timeout
to supply missing language semantics.
Reports also retain source method/parameter labels and format string, character, and
special floating-point values as readable C# literals for counterexamples; semantic
claim IDs and positional model bindings remain unchanged.

Exit codes are 0 for a successful command, 1 for failed setup or an explicitly enabled
regression gate, and 2 for invalid arguments, unsupported export, or invalid evidence.
An explain command's exit code describes report processing; read the worker run status
and claim outcomes to determine verification success. Cancellation exits 130.

## Compare runs in CI

Run `dotnet sharpproof compare --baseline baseline/result.json --current artifacts/sharpproof/result.json`.
Add `--fail-on-regression` to reject lost proofs, new failures/incomplete coverage,
new vacuity, removed selected claims/callables, and new entry/trust assumptions.
Pass `--baseline-request` and `--baseline-compiler-manifest` when baseline companion
files do not use standard names. Both runs must identify the same assembly and framework.
Incompatible protocol/specification evidence is rejected.

Download baseline evidence from a successful base-branch CI run and archive the current
request, result, compiler manifest, and comparison output together. If no baseline exists,
establish one explicitly from the reviewed base branch; do not silently use the current run.
Contract changes appear as removals and additions. Replacing a baseline is an explicit
reviewed change. Existing Refuted build failures remain failures regardless of comparison.

The generated `.github/workflows/sharpproof.yml` caller uses the
[reusable consumer workflow](../.github/workflows/sharpproof-consumer.yml). Its `uses`
pin and `workflow-revision` are the same qualified public source SHA; do not substitute
a moving branch.

| Caller input | Meaning |
| --- | --- |
| `project` | Workspace-relative consumer project, such as `src/app/MyLibrary.csproj` |
| `image` | Exact SHA-256 image reference published with the release |
| `workflow-revision` | Qualified public source SHA, identical to the reusable workflow pin |
| `caller-workflow` | Exact caller path, generated as `.github/workflows/sharpproof.yml` |
| `registry-username` | Account name used when a registry or feed credential is supplied |
| `compose-file`, `service`, `evidence-directory` | Defaults: `compose.yaml`, `verify`, `artifacts/sharpproof` |
| `package-feed-url` | nuget.org by default; the private GitHub NuGet feed is also accepted |
| `mode` | `report` by default; `enforce` adds the comparison regression gate |
| `initialize-baseline` | Default false; explicit reviewed default-branch manual initialization only |

The `container-read-token` secret is optional: supply a read-only credential only when
the image is not public. The generated caller passes none and starts with only a manual
trigger; run it once on the default branch with `initialize-baseline`, then enable its
`push` and `pull_request` triggers. `package-read-token`
is needed only with the GitHub feed. Keep publisher/signing credentials out of consumer CI. Fork PRs and
`pull_request_target` are rejected before credential-bearing work. Reports go to
the Markdown job summary and retained evidence artifact, not PR comments.

For a PR, baseline lookup requires the exact PR base SHA, same repository/caller,
and a successful trusted base/default-branch run. It validates the numeric artifact
identity, API archive digest, complete file receipt, and actual evidence. A missing,
tampered, incompatible, or stale baseline fails; there is no fallback to the current
run. Establish the first baseline only through a reviewed `workflow_dispatch` on the
repository default branch with `initialize-baseline=true`.

`report` records comparison regressions without failing solely for those regressions.
`enforce` enables `--fail-on-regression`. Both still fail invalid evidence and the
consumer's actual build/proof policy, including strict Refuted failures. Retain the
workflow's numeric `evidence-artifact-id` with the comparison and source identities.

## Editor assistance

Reference `SharpProof.CodeFixes` privately from a C# project to enable editor actions.
Use the package version matching the consumer packages, for example
`dotnet add package SharpProof.CodeFixes --version <version>`, then set
`PrivateAssets="all"` on that reference.
Select a supported top-level interface/class and choose **Generate SharpProof contract companion**.
The preview adds ordinary editable source with explicit receivers, generic constraints,
matching parameter types, and placeholder bodies. No contracts are guessed.
The optional package also emits informational SPED0001 for eligible targets, exposing
the same generation action through diagnostic UI when the editor loads it; the
refactoring remains available. Installing the optional package enables this suggestion,
and removing it removes that suggestion without changing verifier semantics.
The package keeps its compiler-only suggestion analyzer separate from its Workspaces
code-fix assembly. It supplies `SharpProofEditorSuggestions=true` and the corresponding
compiler-visible property; an explicit `SharpProofEditorSuggestions=false` silences
SPED0001.
The suggestion admits eligible source class/interface/record types with ordinary
methods and declines generated or cross-file partial candidates; the explicit
refactoring can still handle compatible cross-file partials.
SPCF0004 offers missing-member scaffolding when the target and missing names are unambiguous.
Ambiguous companion repairs are declined, and companion repair has no Fix All. The
existing Result-type correction, clause-to-prologue move, and call-site precondition
propagation (`SP0027`/`SP0051` **Propagate callee precondition as Contract.Requires**,
which copies closed `[NonNull]`, `[Positive]`, and `[InRange]` parameter preconditions
to the caller's prologue) retain Fix All support. Two additional refactorings assist
adoption: **Add SharpProof contract prologue** and **Mirror runtime guard as
Contract.Requires** (which mirrors `ArgumentNullException.ThrowIfNull`,
`ArgumentOutOfRangeException.ThrowIf*`, `ArgumentException.ThrowIfNullOrEmpty`,
`ObjectDisposedException.ThrowIf`, or simple `if (...) throw ...` parameter guards into
`Contract.Requires(...)` while preserving the runtime guard). Code-fix titles and
diagnostics ship localized across all 13 standard .NET SDK / Visual Studio locales. See
[editor workflows](editor-workflows.md#safe-fixes).

## Author a contract and inspect its result

Start with the [complete first-proof example](getting-started.md#first-use-in-three-steps).
Keep direct `Requires` and `Ensures` clauses in a contiguous method prologue; use `Old`
for parameter-entry state and `Result` for the normal return value. Scaffolding only
creates signatures and placeholders: replace those bodies with reviewed clauses using
the [public API](public-api.md) and [companion rules](diagnostic-examples.md#contractfor-diagnostics).

Build the consumer, then review the selected claims, completed run status, assumptions,
and vacuity in its [evidence](verification-results.md). Portable diagnostic silence
does not establish a proof, and Unknown does not establish a counterexample. For a
supported replay-confirmed Refuted postcondition, export the original obligation as a
runtime regression, observe its assertion fail, fix the implementation, then require
both the regression and a fresh strict verification build to pass. Keep ordinary runtime
input validation at application boundaries; static contracts do not insert guards.

## Export an NUnit regression

Exports use a relative `ProjectReference` when the paths share a filesystem root.
Standalone Windows exports across drive roots retain an absolute reference and do
not gain the same relocation behavior. Prefer a workspace with the library under
`src/` and regressions under `tests/`, with both inside the existing canonical Compose
mount. For example, from its workspace root:

```sh
docker compose run --rm verify tool run dotnet-sharpproof -- export-test --project src/app/MyLibrary.csproj --result artifacts/sharpproof/result.json --claim <id> --output tests/MyLibrary.Regression --workspace .
```

`--workspace` requires the consumer and new output to be inside that root and a
compatible existing pinned Linux amd64 `verify` service. The root must expose the
workspace at `/workspace/consumer` with isolated compiler outputs/volumes. Export emits
a regression README with commands using that existing service; it does not create
another image definition, Compose file, or credential copy. Create the `tests` parent
first if it does not exist, and keep the output child absent until export.
Workspace mode requires the finalized root Compose/output-isolation layout; linked
paths, out-of-root project/output/remapped source files, and cross-filesystem-root
references are rejected. Multiple regression exports keep separate compiler outputs.

Move the whole workspace together to preserve the relative reference. A workspace
test does not embed a host-specific absolute project path; source/reference hash
checks still apply while exporting. Rebinding captured inputs can still require the
original build container even though the resulting test project can move.

Run `dotnet sharpproof export-test --project MyLibrary.csproj --result artifacts/sharpproof/result.json --claim <id> --output ../MyLibrary.Regression`.
Use the matching single-target project. The output directory must not already exist,
and its parent directory must exist. Export writes source without executing consumer code.
Keep the generated project outside the consumer's source tree so its test source is not
included by the consumer's default compile glob. Run
`dotnet test ../MyLibrary.Regression/SharpProof.Regression.csproj` in a canonical
container workspace that contains both projects. The starter's project-only Compose
mount needs an extra writable parent mount for container export and test. Preserve
the relative directory relationship between consumer and test; use workspace mode
above for moving the complete layout between host paths.

For the generated starter, create a writable sibling `Regressions` directory, then add
this service override in `compose.override.yaml` (merge it with any existing override):

```yaml
services:
  verify:
    volumes:
      - ../Regressions:/workspace/regressions
```

With the local tool restored in that service and the original compiler inputs still
available, export into a new child directory and run the generated project:

```sh
docker compose run --rm verify sharpproof export-test --project MyLibrary.csproj --result artifacts/sharpproof/result.json --claim <id> --output /workspace/regressions/MyLibrary
docker compose run --rm verify test /workspace/regressions/MyLibrary/SharpProof.Regression.csproj
```

If your package sources are configured only in the consumer's `NuGet.config`, first
restore the generated test with
`docker compose run --rm verify restore /workspace/regressions/MyLibrary/SharpProof.Regression.csproj --configfile /workspace/consumer/NuGet.config`,
then add `--no-restore` to its test command. A sibling test project does not inherit
the consumer directory's configuration by its location.

The mounted parent exists; `/workspace/regressions/MyLibrary` must not exist before
export. Mounting the intended output directory itself would create it and make export
fail. The test is expected to fail its original postcondition before the implementation
is fixed; run it again after the fix, then require a fresh strict consumer build.

The initial exporter supports replayed direct `Refuted` postconditions on public,
synchronous static methods without type parameters, declared on public types without
type parameters, with Boolean/integral return values and parameters passed by value.
It checks source/reference hashes and preserves scalar arithmetic, conversions,
parameter-entry Old, and Result. Unsupported expressions, companions, object graphs,
receivers, effects, and Unknown claims produce an explanation without a test.
Use the original build workspace when recorded compiler inputs are unavailable elsewhere.

The exporter rebinds source with the packaged Roslyn compiler, which supports C# through
version 13. Templates explicitly pin C# 13. Source captured with a newer language version
is rejected even when it uses older constructs; use a supported language version when
verification evidence must support regression export.

NUnit projects target net8.0 for netstandard2.0/netstandard2.1 libraries and net8.0
consumers, net9.0 for net9.0 consumers, or net10.0 for net10.0 consumers. Other runtimes
are explicitly unsupported by the initial exporter; a netstandard library is never
emitted as a test host.

The generated project builds its consumer reference in advisory portable mode so a
Refuted verifier gate does not prevent the runtime regression from compiling.
It pins the recorded preprocessor symbols, language version, overflow checking,
unsafe setting, optimization, and nullable context for that reference, including
when the test is run in a different Debug or Release configuration. Mixed source-tree
language or preprocessor settings require manual integration and are rejected.
The consumer's ordinary build policy remains unchanged. The assertion represents the
original postcondition: the generated test should fail on the defective implementation
and pass once it is fixed. It does not enable runtime contract checks.

## Pack developer packages

`docker compose run --rm tooling pack-tool -Configuration Release` packs
`SharpProof.Tool`, `SharpProof.CodeFixes`, and `SharpProof.Templates` into
`artifacts/tool-packages`. The original `tooling pack` keeps its three-package graph.
